#include "history_store_format.hpp"
#include <algorithm>
#include <cfloat>
#include <intrin.h>
#include <nmmintrin.h>

namespace nks::history {

Gap classifyGap(const FrameClocks& before, const FrameClocks& after) noexcept
{
    Gap gap;
    const bool bootKnown = !before.boot.empty() && !after.boot.empty();
    if ((bootKnown && before.boot != after.boot) || after.uptimeMs < before.uptimeMs) { gap.reason = GapReason::powerOff; return gap; }
    const auto uptime = after.uptimeMs - before.uptimeMs;
    const auto wall = after.wallMs - before.wallMs;
    if (after.awakeMs < before.awakeMs) return gap;
    const auto awake = after.awakeMs - before.awakeMs;
    gap.sleptMs = uptime > awake ? uptime - awake : 0;
    if (gap.sleptMs >= 1000) gap.flags |= gapSlept;
    // The wall clock is disciplined, the tick count is not: allow them to drift apart by a thousandth.
    const auto tolerance = static_cast<std::int64_t>(2000 + uptime / 1000);
    const auto elapsed = static_cast<std::int64_t>(std::min<std::uint64_t>(uptime, INT64_MAX));
    const bool clockChanged = wall - elapsed > tolerance || elapsed - wall > tolerance;
    if (clockChanged) gap.flags |= gapClockChanged;
    // Without boot identifiers a restart that happened to reach a higher uptime looks like a clock set forward.
    if (clockChanged && !bootKnown && before.session != after.session && wall > elapsed) { gap.reason = GapReason::powerOff; return gap; }
    if (clockChanged && wall > 0 && elapsed < wall / 2) { gap.reason = GapReason::clockChange; return gap; }
    if (gap.sleptMs >= 1000 && gap.sleptMs >= uptime / 2) { gap.reason = GapReason::sleep; return gap; }
    if (!before.session || !after.session) return gap;
    gap.reason = before.session != after.session ? GapReason::notRunning : GapReason::notRecorded;
    return gap;
}

namespace format {
namespace {
constexpr std::int64_t dayMs = 86'400'000;

constexpr std::array<std::uint32_t, 256> crcTable = [] {
    std::array<std::uint32_t, 256> table{};
    for (std::uint32_t i = 0; i < 256; ++i) {
        std::uint32_t value = i;
        for (int bit = 0; bit < 8; ++bit) value = (value >> 1) ^ ((value & 1) ? 0x82F63B78u : 0u);
        table[i] = value;
    }
    return table;
}();

bool crcInstruction() noexcept
{
    int registers[4]{};
    __cpuid(registers, 1);
    return (registers[2] & (1 << 20)) != 0;
}

constexpr std::int64_t daysFromCivil(std::int64_t year, unsigned month, unsigned day) noexcept
{
    year -= month <= 2;
    const std::int64_t era = (year >= 0 ? year : year - 399) / 400;
    const auto yearOfEra = static_cast<unsigned>(year - era * 400);
    const unsigned dayOfYear = (153 * (month > 2 ? month - 3 : month + 9) + 2) / 5 + day - 1;
    const unsigned dayOfEra = yearOfEra * 365 + yearOfEra / 4 - yearOfEra / 100 + dayOfYear;
    return era * 146097 + static_cast<std::int64_t>(dayOfEra) - 719468;
}

constexpr std::uint32_t civilFromDays(std::int64_t days) noexcept
{
    days += 719468;
    const std::int64_t era = (days >= 0 ? days : days - 146096) / 146097;
    const auto dayOfEra = static_cast<unsigned>(days - era * 146097);
    const unsigned yearOfEra = (dayOfEra - dayOfEra / 1460 + dayOfEra / 36524 - dayOfEra / 146096) / 365;
    const unsigned dayOfYear = dayOfEra - (365 * yearOfEra + yearOfEra / 4 - yearOfEra / 100);
    const unsigned shifted = (5 * dayOfYear + 2) / 153;
    const unsigned day = dayOfYear - (153 * shifted + 2) / 5 + 1;
    const unsigned month = shifted < 10 ? shifted + 3 : shifted - 9;
    const auto year = static_cast<std::int64_t>(yearOfEra) + era * 400 + (month <= 2);
    return static_cast<std::uint32_t>(year * 10000 + month * 100 + day);
}

struct Packed {
    std::uint8_t kind{};
    std::uint16_t fixed{};
    float real{};
    bool operator==(const Packed& other) const noexcept { return kind == other.kind && fixed == other.fixed && real == other.real; }
};

Packed pack(double value) noexcept
{
    if (!std::isfinite(value)) value = 0;
    if (value >= 0 && value <= 655.35) {
        const auto hundredths = static_cast<std::uint16_t>(std::lround(value * 100));
        return hundredths ? Packed{1, hundredths, 0} : Packed{};
    }
    return {2, 0, value > FLT_MAX ? FLT_MAX : value < -FLT_MAX ? -FLT_MAX : static_cast<float>(value)};
}

void put(Writer& writer, const Packed& value)
{
    if (value.kind == 1) writer.u16(value.fixed);
    else if (value.kind == 2) writer.raw(value.real);
}

double take(Cursor& cursor, unsigned kind) noexcept
{
    if (kind == 1) return cursor.u16() / 100.0;
    const double value = cursor.raw<float>();
    if (!std::isfinite(value)) cursor.fail();
    return value;
}

bool validZero(const SeriesValue& value, std::uint16_t nominal) noexcept
{
    return value.state == SampleState::valid && value.count == nominal && pack(value.average).kind == 0 && pack(value.maximum).kind == 0;
}

void encodeSeriesStream(Writer& writer, std::span<const SeriesValue> series, std::uint16_t nominal)
{
    for (std::size_t i = 0; i < series.size();) {
        const auto& value = series[i];
        std::size_t run = 1;
        if (value.state != SampleState::valid) {
            while (i + run < series.size() && run < 32 && series[i + run].state == value.state) ++run;
            writer.u8(static_cast<std::uint8_t>(static_cast<unsigned>(value.state) | (run - 1) << 3));
            i += run;
            continue;
        }
        if (validZero(value, nominal)) {
            while (i + run < series.size() && run < 9 && validZero(series[i + run], nominal)) ++run;
            if (run >= 2) {
                writer.u8(static_cast<std::uint8_t>(3u << 3 | (run - 2) << 5));
                i += run;
                continue;
            }
        }
        const auto average = pack(value.average);
        auto maximum = pack(value.maximum);
        if (maximum.kind == 0 && average.kind != 0) maximum = average;
        const unsigned maximumKind = maximum == average ? 0 : maximum.kind;
        const auto count = std::clamp<std::uint32_t>(value.count, 1, maximumCount);
        const bool counted = count != nominal;
        writer.u8(static_cast<std::uint8_t>(average.kind << 3 | maximumKind << 5 | (counted ? 0x80 : 0)));
        if (counted) writer.varint(count);
        put(writer, average);
        if (maximumKind) put(writer, maximum);
        ++i;
    }
}

void encodeProcessValue(Writer& writer, const ProcessValue& process, std::size_t metricCount)
{
    writer.varint(process.process);
    writer.varint(std::clamp<std::uint32_t>(process.samples, 1, maximumCount));
    std::array<Packed, maximumProcessMetrics> average{}, maximum{};
    std::array<std::uint8_t, maximumProcessMetrics> maximumKind{};
    std::array<std::uint8_t, maximumProcessMetrics / 2> nibbles{};
    for (std::size_t metric = 0; metric < metricCount; ++metric) {
        if (!(process.validMask >> metric & 1)) continue;
        average[metric] = pack(process.average[metric]);
        maximum[metric] = pack(process.maximum[metric]);
        if (maximum[metric].kind == 0 && average[metric].kind != 0) maximum[metric] = average[metric];
        maximumKind[metric] = maximum[metric] == average[metric] ? std::uint8_t{} : maximum[metric].kind;
        const auto nibble = static_cast<std::uint8_t>((average[metric].kind + 1) | maximumKind[metric] << 2);
        nibbles[metric / 2] |= static_cast<std::uint8_t>(nibble << (metric % 2 ? 4 : 0));
    }
    for (std::size_t i = 0; i < (metricCount + 1) / 2; ++i) writer.u8(nibbles[i]);
    for (std::size_t metric = 0; metric < metricCount; ++metric) {
        if (!(process.validMask >> metric & 1)) continue;
        put(writer, average[metric]);
        if (maximumKind[metric]) put(writer, maximum[metric]);
    }
}
}

std::uint32_t crc32cPortable(std::span<const std::byte> data, std::uint32_t seed) noexcept
{
    std::uint32_t crc = ~seed;
    for (const auto byte : data) crc = crcTable[(crc ^ static_cast<std::uint8_t>(byte)) & 0xff] ^ (crc >> 8);
    return ~crc;
}

std::uint32_t crc32c(std::span<const std::byte> data, std::uint32_t seed) noexcept
{
    static const bool instruction = crcInstruction();
    if (!instruction) return crc32cPortable(data, seed);
    std::uint64_t crc = static_cast<std::uint32_t>(~seed);
    const auto* bytes = reinterpret_cast<const unsigned char*>(data.data());
    auto left = data.size();
    for (; left >= 8; bytes += 8, left -= 8) {
        std::uint64_t chunk;
        std::memcpy(&chunk, bytes, sizeof(chunk));
        crc = _mm_crc32_u64(crc, chunk);
    }
    auto narrow = static_cast<std::uint32_t>(crc);
    for (; left; ++bytes, --left) narrow = _mm_crc32_u8(narrow, *bytes);
    return ~narrow;
}

std::optional<std::uint32_t> dayOf(std::int64_t wallMs) noexcept
{
    if (wallMs < 0 || wallMs > maximumWallMs) return {};
    return civilFromDays(wallMs / dayMs);
}

std::optional<std::int64_t> dayStart(std::uint32_t day) noexcept
{
    const unsigned year = day / 10000, month = day / 100 % 100, date = day % 100;
    if (year < 1970 || year > 9999 || month < 1 || month > 12 || date < 1 || date > 31) return {};
    const auto days = daysFromCivil(year, month, date);
    if (civilFromDays(days) != day) return {};
    return days * dayMs;
}

std::optional<std::uint32_t> dayAdd(std::uint32_t day, std::int64_t days) noexcept
{
    const auto start = dayStart(day);
    if (!start || days > 4'000'000 || days < -4'000'000) return {};
    return dayOf(*start + days * dayMs);
}

std::size_t Writer::begin(RecordType type)
{
    const auto position = out.size();
    out.resize(position + recordHeaderSize);
    out[position] = static_cast<std::byte>(type);
    return position;
}

void Writer::end(std::size_t position)
{
    const auto length = out.size() - position - recordHeaderSize;
    if (length > maximumRecord) throw std::length_error("History record exceeds its limit");
    const std::uint32_t head = static_cast<std::uint32_t>(out[position]) | static_cast<std::uint32_t>(length) << 8;
    std::memcpy(out.data() + position, &head, sizeof(head));
    const auto crc = crc32c({out.data() + position + recordHeaderSize, length}, crc32c({out.data() + position, sizeof(head)}));
    std::memcpy(out.data() + position + sizeof(head), &crc, sizeof(crc));
}

std::uint32_t Cursor::varint() noexcept
{
    std::uint32_t value{};
    for (unsigned shift = 0; shift < 35; shift += 7) {
        const auto byte = u8();
        if (failed) return 0;
        if (shift == 28 && byte > 0x0f) break;
        value |= static_cast<std::uint32_t>(byte & 0x7f) << shift;
        if (!(byte & 0x80)) return value;
    }
    failed = true;
    return 0;
}

bool Cursor::text(std::size_t units, std::wstring& result)
{
    const auto bytes = take(units * sizeof(wchar_t));
    if (failed) return false;
    result.resize(units);
    if (units) std::memcpy(result.data(), bytes.data(), bytes.size());
    return true;
}

void encodeHeader(const Header& header, std::span<std::byte, headerSize> out) noexcept
{
    std::memset(out.data(), 0, out.size());
    std::memcpy(out.data(), magic.data(), magic.size());
    const std::uint16_t fileVersion = version, size = static_cast<std::uint16_t>(headerSize);
    std::memcpy(out.data() + 8, &fileVersion, 2);
    std::memcpy(out.data() + 10, &size, 2);
    std::memcpy(out.data() + 12, &header.flags, 4);
    std::memcpy(out.data() + 16, &header.day, 4);
    std::memcpy(out.data() + 20, &header.frameSeconds, 4);
    const auto count = static_cast<std::uint8_t>(std::min<std::size_t>(header.metricCount, maximumProcessMetrics));
    out[24] = static_cast<std::byte>(count);
    for (std::size_t i = 0; i < count; ++i) std::memcpy(out.data() + 28 + i * 2, &header.metrics[i], 2);
    const auto crc = crc32c(out.first(headerSize - 4));
    std::memcpy(out.data() + headerSize - 4, &crc, 4);
}

HeaderCheck decodeHeader(std::span<const std::byte> bytes, Header& out) noexcept
{
    out = {};
    if (bytes.size() < headerSize || std::memcmp(bytes.data(), magic.data(), magic.size()) != 0) return HeaderCheck::invalid;
    Cursor cursor(bytes.subspan(magic.size(), headerSize - magic.size()));
    const auto fileVersion = cursor.u16(), size = cursor.u16();
    // A newer layout cannot be checked here; it is left alone instead of being taken for damage.
    if (fileVersion != version) return fileVersion > version ? HeaderCheck::unsupported : HeaderCheck::invalid;
    std::uint32_t stored;
    std::memcpy(&stored, bytes.data() + headerSize - 4, 4);
    if (size != headerSize || stored != crc32c(bytes.first(headerSize - 4))) return HeaderCheck::invalid;
    out.flags = cursor.u32(); out.day = cursor.u32(); out.frameSeconds = cursor.u32();
    out.metricCount = cursor.u8();
    if (cursor.u8() || cursor.u8() || cursor.u8()) return HeaderCheck::invalid;
    for (auto& metric : out.metrics) metric = cursor.u16();
    if (!cursor.ok() || out.metricCount > maximumProcessMetrics || (out.flags & ~headerMerged) || !dayStart(out.day)
        || out.frameSeconds == 0 || out.frameSeconds > maximumDuration / 1000) return HeaderCheck::invalid;
    for (std::size_t i = out.metricCount; i < out.metrics.size(); ++i) if (out.metrics[i]) return HeaderCheck::invalid;
    return HeaderCheck::valid;
}

void encodeSession(Writer& writer, const Session& session)
{
    const auto record = writer.begin(RecordType::session);
    writer.u64(session.id); writer.u64(session.boot.low); writer.u64(session.boot.high);
    writer.i64(session.clocks.wallMs); writer.u64(session.clocks.uptimeMs); writer.u64(session.clocks.awakeMs);
    writer.end(record);
}

void encodeSeries(Writer& writer, std::uint16_t index, const SeriesInfo& series)
{
    const auto record = writer.begin(RecordType::series);
    writer.u16(index); writer.u8(static_cast<std::uint8_t>(series.key.channel)); writer.u8(0);
    writer.u32(series.key.group); writer.u32(series.key.index);
    writer.u16(static_cast<std::uint16_t>(series.key.resourceId.size()));
    writer.u16(static_cast<std::uint16_t>(series.key.detailId.size()));
    writer.u16(static_cast<std::uint16_t>(series.name.size()));
    writer.text(series.key.resourceId); writer.text(series.key.detailId); writer.text(series.name);
    writer.end(record);
}

void encodeString(Writer& writer, std::uint32_t index, std::wstring_view text)
{
    const auto record = writer.begin(RecordType::string);
    writer.u32(index); writer.text(text.substr(0, maximumName));
    writer.end(record);
}

void encodeProcess(Writer& writer, std::uint32_t index, const ProcessDefinition& process)
{
    const auto record = writer.begin(RecordType::process);
    writer.u32(index); writer.u32(process.name);
    writer.u64(process.identity.boot.low); writer.u64(process.identity.boot.high);
    writer.u32(process.identity.pid);
    writer.u8(static_cast<std::uint8_t>(process.identity.generationKind)); writer.u8(0); writer.u16(0);
    writer.u64(process.identity.generation);
    writer.end(record);
}

void encodeFrame(Writer& writer, FrameHeader header, std::span<const SeriesValue> series,
    std::span<const ProcessValue> processes, std::size_t metricCount)
{
    const auto record = writer.begin(RecordType::frame);
    writer.i64(header.startMs); writer.u32(header.durationMs); writer.u32(header.offsetMs);
    writer.u64(header.uptimeMs); writer.u64(header.awakeMs);
    writer.u16(header.nominalCount);
    writer.u16(static_cast<std::uint16_t>(series.size()));
    writer.u16(static_cast<std::uint16_t>(processes.size()));
    writer.u16(header.processSubmissions);
    const auto lengthAt = writer.size();
    writer.u16(0); writer.u16(0);
    const auto streamAt = writer.size();
    encodeSeriesStream(writer, series, header.nominalCount);
    const auto seriesBytes = static_cast<std::uint16_t>(writer.size() - streamAt);
    std::memcpy(writer.at(lengthAt), &seriesBytes, sizeof(seriesBytes));
    for (const auto& process : processes) encodeProcessValue(writer, process, metricCount);
    writer.end(record);
}

bool parseFrame(std::span<const std::byte> payload, FrameView& view) noexcept
{
    Cursor cursor(payload);
    auto& header = view.header;
    header.startMs = cursor.i64(); header.durationMs = cursor.u32(); header.offsetMs = cursor.u32();
    header.uptimeMs = cursor.u64(); header.awakeMs = cursor.u64();
    header.nominalCount = cursor.u16(); header.seriesCount = cursor.u16(); header.processCount = cursor.u16();
    header.processSubmissions = cursor.u16(); header.seriesBytes = cursor.u16();
    const auto reserved = cursor.u16();
    if (!cursor.ok() || reserved || header.startMs < 0 || header.startMs > maximumWallMs
        || header.durationMs < minimumDuration || header.durationMs > maximumDuration || header.offsetMs >= header.durationMs
        || header.nominalCount == 0 || header.seriesCount > maximumSeries || header.processCount > maximumStoredFrameProcesses
        || header.seriesBytes > payload.size() - frameHeaderSize) return false;
    view.series = payload.subspan(frameHeaderSize, header.seriesBytes);
    view.processes = payload.subspan(frameHeaderSize + header.seriesBytes);
    return true;
}

bool SeriesDecoder::next(SeriesValue& value) noexcept
{
    if (index == total || !cursor.ok()) return false;
    if (run) { --run; ++index; value = repeated; return true; }
    const auto tag = cursor.u8();
    const unsigned state = tag & 7;
    if (state) {
        value = {static_cast<SampleState>(state), 0, 0, 0};
        run = tag >> 3;
    } else if (const unsigned kind = tag >> 3 & 3; kind == 3) {
        value = {SampleState::valid, 0, 0, nominal};
        run = (tag >> 5) + 1u;
    } else {
        const unsigned maximumKind = tag >> 5 & 3;
        const auto count = (tag & 0x80) ? cursor.varint() : nominal;
        const double average = kind ? take(cursor, kind) : 0;
        const double maximum = maximumKind ? take(cursor, maximumKind) : average;
        if (maximumKind == 3 || count == 0 || count > maximumCount) cursor.fail();
        value = {SampleState::valid, average, maximum, count};
    }
    if (!cursor.ok() || run > total - index - 1) { cursor.fail(); run = 0; return false; }
    repeated = value;
    ++index;
    return true;
}

bool decodeProcessValue(Cursor& cursor, std::size_t metricCount, ProcessValue& value) noexcept
{
    value = {};
    value.process = cursor.varint();
    value.samples = cursor.varint();
    const auto nibbles = cursor.take((metricCount + 1) / 2);
    if (!cursor.ok() || value.samples == 0 || value.samples > maximumCount) return false;
    if (metricCount % 2 && (static_cast<std::uint8_t>(nibbles.back()) >> 4)) return false;
    for (std::size_t metric = 0; metric < metricCount; ++metric) {
        const unsigned nibble = static_cast<std::uint8_t>(nibbles[metric / 2]) >> (metric % 2 ? 4 : 0) & 15;
        const unsigned kind = nibble & 3, maximumKind = nibble >> 2;
        if (maximumKind == 3 || (kind == 0 && maximumKind != 0)) return false;
        if (kind == 0) continue;
        value.average[metric] = kind == 1 ? 0 : take(cursor, kind - 1);
        value.maximum[metric] = maximumKind ? take(cursor, maximumKind) : value.average[metric];
        value.validMask |= 1u << metric;
    }
    return cursor.ok();
}

bool Tables::define(RecordType type, std::span<const std::byte> payload)
{
    Cursor cursor(payload);
    switch (type) {
    case RecordType::session: {
        Session next;
        next.id = cursor.u64(); next.boot.low = cursor.u64(); next.boot.high = cursor.u64();
        next.clocks.wallMs = cursor.i64(); next.clocks.uptimeMs = cursor.u64(); next.clocks.awakeMs = cursor.u64();
        if (!cursor.done()) return false;
        session = next; hasSession = true;
        return true;
    }
    case RecordType::series: {
        SeriesInfo next;
        const auto index = cursor.u16();
        next.key.channel = static_cast<HistoryChannel>(cursor.u8());
        const auto reserved = cursor.u8();
        next.key.group = cursor.u32(); next.key.index = cursor.u32();
        const std::size_t resource = cursor.u16(), detail = cursor.u16(), name = cursor.u16();
        if (!cursor.ok() || reserved || index != series.size() || series.size() >= maximumSeries
            || resource > maximumText || detail > maximumText || name > maximumText) return false;
        if (!cursor.text(resource, next.key.resourceId) || !cursor.text(detail, next.key.detailId) || !cursor.text(name, next.name)
            || !cursor.done()) return false;
        series.push_back(std::move(next));
        return true;
    }
    case RecordType::string: {
        const auto index = cursor.u32();
        const auto units = (payload.size() - std::min<std::size_t>(payload.size(), 4)) / sizeof(wchar_t);
        std::wstring text;
        if (!cursor.ok() || payload.size() % sizeof(wchar_t) || index != strings.size() || strings.size() >= maximumStrings
            || units > maximumName || units > maximumStringUnits - stringUnits || !cursor.text(units, text) || !cursor.done()) return false;
        stringUnits += units;
        strings.push_back(std::move(text));
        return true;
    }
    case RecordType::process: {
        ProcessDefinition next;
        const auto index = cursor.u32();
        next.name = cursor.u32();
        next.identity.boot.low = cursor.u64(); next.identity.boot.high = cursor.u64();
        next.identity.pid = cursor.u32();
        const auto kind = cursor.u8();
        unsigned reserved = cursor.u8();
        reserved |= cursor.u16();
        next.identity.generation = cursor.u64();
        if (!cursor.done() || reserved || kind > static_cast<unsigned>(GenerationKind::sequenceNumber) || index != processes.size()
            || processes.size() >= maximumProcessDefinitions || next.name >= strings.size()) return false;
        next.identity.generationKind = static_cast<GenerationKind>(kind);
        processes.push_back(next);
        return true;
    }
    default: return false;
    }
}

bool Tables::validate(const FrameView& frame) const noexcept
{
    // A frame lies whole inside the day of its file.
    const auto day = dayStart(header.day);
    if (!day || frame.header.startMs < *day || frame.endMs() > *day + dayMs || frame.header.seriesCount > series.size()) return false;
    SeriesDecoder decoder(frame);
    for (SeriesValue value; decoder.next(value);) {}
    if (!decoder.finished()) return false;
    Cursor cursor(frame.processes);
    ProcessValue process;
    for (unsigned i = 0; i < frame.header.processCount; ++i)
        if (!decodeProcessValue(cursor, header.metricCount, process) || process.process >= processes.size()) return false;
    return cursor.done();
}

std::size_t Tables::memory() const noexcept
{
    std::size_t bytes = sizeof(*this) + processes.capacity() * sizeof(ProcessDefinition) + strings.capacity() * sizeof(std::wstring)
        + stringUnits * sizeof(wchar_t) + series.capacity() * sizeof(SeriesInfo);
    for (const auto& entry : series) bytes += (entry.key.resourceId.size() + entry.key.detailId.size() + entry.name.size()) * sizeof(wchar_t);
    return bytes;
}

}
}
