#pragma once

#include "history_store.hpp"
#include <cmath>
#include <cstring>

/// Encoding of history store files. See history_store.hpp for the layout.
namespace nks::history::format {

inline constexpr std::array<std::uint8_t, 8> magic{'N', 'K', 'S', 'H', 'I', 'S', 'T', 0x1a};
inline constexpr std::uint16_t version = 1;
inline constexpr std::size_t headerSize = 64, recordHeaderSize = 8, frameHeaderSize = 44, sessionSize = 48, processSize = 40;
inline constexpr std::uint32_t headerMerged = 1;

/// Limits applied to everything read from a file.
inline constexpr std::uint32_t maximumRecord = 128 * 1024;
inline constexpr std::uint64_t maximumFileSize = 1ull << 30;
inline constexpr std::size_t maximumText = 1024, maximumName = 260;
inline constexpr std::size_t maximumStrings = 65536, maximumStringUnits = 2 * 1024 * 1024;
inline constexpr std::size_t maximumProcessDefinitions = 262144;
inline constexpr std::size_t maximumStoredFrameProcesses = 256;
inline constexpr std::uint32_t minimumDuration = 1000, maximumDuration = 3'600'000;
inline constexpr std::uint32_t maximumCount = 65535;
/// 9999-12-31T23:59:59.999Z
inline constexpr std::int64_t maximumWallMs = 253'402'300'799'999;

enum class RecordType : std::uint8_t { session = 1, series, string, process, frame };

std::uint32_t crc32c(std::span<const std::byte> data, std::uint32_t seed = 0) noexcept;
/// The table implementation used on processors without the CRC32 instruction.
std::uint32_t crc32cPortable(std::span<const std::byte> data, std::uint32_t seed = 0) noexcept;

constexpr std::int64_t floorDivide(std::int64_t value, std::int64_t divisor) noexcept
{
    return value / divisor - (value % divisor < 0 ? 1 : 0);
}

/// YYYYMMDD of a UTC time, empty outside 1970..9999.
std::optional<std::uint32_t> dayOf(std::int64_t wallMs) noexcept;
/// Start of a day in ms, empty when the number is not a calendar day in 1970..9999.
std::optional<std::int64_t> dayStart(std::uint32_t day) noexcept;
std::optional<std::uint32_t> dayAdd(std::uint32_t day, std::int64_t days) noexcept;

class Writer {
public:
    explicit Writer(std::vector<std::byte>& target) noexcept : out(target) {}
    template<class T> void raw(T value)
    {
        const auto at = out.size();
        out.resize(at + sizeof(T));
        std::memcpy(out.data() + at, &value, sizeof(T));
    }
    void u8(std::uint8_t value) { out.push_back(static_cast<std::byte>(value)); }
    void u16(std::uint16_t value) { raw(value); }
    void u32(std::uint32_t value) { raw(value); }
    void u64(std::uint64_t value) { raw(value); }
    void i64(std::int64_t value) { raw(value); }
    void varint(std::uint32_t value)
    {
        for (; value >= 0x80; value >>= 7) u8(static_cast<std::uint8_t>(value | 0x80));
        u8(static_cast<std::uint8_t>(value));
    }
    void bytes(std::span<const std::byte> value) { out.insert(out.end(), value.begin(), value.end()); }
    void text(std::wstring_view value)
    {
        const auto at = out.size();
        out.resize(at + value.size() * sizeof(wchar_t));
        if (!value.empty()) std::memcpy(out.data() + at, value.data(), value.size() * sizeof(wchar_t));
    }
    std::size_t size() const noexcept { return out.size(); }
    std::byte* at(std::size_t position) noexcept { return out.data() + position; }
    std::size_t begin(RecordType type);
    /// Fills in the length and checksum of the record started at the position.
    void end(std::size_t position);

private:
    std::vector<std::byte>& out;
};

/// Reads from a span; a read past the end returns zero and makes ok() false for good.
class Cursor {
public:
    Cursor() = default;
    explicit Cursor(std::span<const std::byte> bytes) noexcept : data(bytes) {}
    template<class T> T raw() noexcept
    {
        T value{};
        if (failed || data.size() - offset < sizeof(T)) { failed = true; return value; }
        std::memcpy(&value, data.data() + offset, sizeof(T));
        offset += sizeof(T);
        return value;
    }
    std::uint8_t u8() noexcept { return raw<std::uint8_t>(); }
    std::uint16_t u16() noexcept { return raw<std::uint16_t>(); }
    std::uint32_t u32() noexcept { return raw<std::uint32_t>(); }
    std::uint64_t u64() noexcept { return raw<std::uint64_t>(); }
    std::int64_t i64() noexcept { return raw<std::int64_t>(); }
    std::uint32_t varint() noexcept;
    std::span<const std::byte> take(std::size_t count) noexcept
    {
        if (failed || data.size() - offset < count) { failed = true; return {}; }
        const auto result = data.subspan(offset, count);
        offset += count;
        return result;
    }
    bool text(std::size_t units, std::wstring& out);
    void fail() noexcept { failed = true; }
    bool ok() const noexcept { return !failed; }
    bool done() const noexcept { return !failed && offset == data.size(); }
    std::size_t position() const noexcept { return offset; }

private:
    std::span<const std::byte> data;
    std::size_t offset{};
    bool failed{};
};

struct Header {
    std::uint32_t flags{}, day{}, frameSeconds{frameMilliseconds / 1000};
    std::uint8_t metricCount{};
    std::array<std::uint16_t, maximumProcessMetrics> metrics{};
};
enum class HeaderCheck { valid, invalid, unsupported };
void encodeHeader(const Header& header, std::span<std::byte, headerSize> out) noexcept;
HeaderCheck decodeHeader(std::span<const std::byte> bytes, Header& out) noexcept;

struct Session {
    std::uint64_t id{};
    BootIdentifier boot;
    Clocks clocks;
};

struct ProcessDefinition {
    std::uint32_t name{};
    ProcessIdentity identity;
};

struct FrameHeader {
    std::int64_t startMs{};
    std::uint32_t durationMs{}, offsetMs{};
    std::uint64_t uptimeMs{}, awakeMs{};
    std::uint16_t nominalCount{}, seriesCount{}, processCount{}, processSubmissions{}, seriesBytes{};
};

struct SeriesValue {
    SampleState state{SampleState::gap};
    double average{}, maximum{};
    std::uint32_t count{};
};

struct ProcessValue {
    std::uint32_t process{}, samples{}, validMask{};
    std::array<double, maximumProcessMetrics> average{}, maximum{};
};

struct FrameView {
    FrameHeader header;
    std::span<const std::byte> series, processes;
    std::int64_t endMs() const noexcept { return header.startMs + header.durationMs; }
};

void encodeSession(Writer& writer, const Session& session);
void encodeSeries(Writer& writer, std::uint16_t index, const SeriesInfo& series);
void encodeString(Writer& writer, std::uint32_t index, std::wstring_view text);
void encodeProcess(Writer& writer, std::uint32_t index, const ProcessDefinition& process);
/// The header's seriesCount, processCount and seriesBytes are taken from the spans.
void encodeFrame(Writer& writer, FrameHeader header, std::span<const SeriesValue> series,
    std::span<const ProcessValue> processes, std::size_t metricCount);

/// Checks the fixed part of a frame and splits the rest; the streams are not walked.
bool parseFrame(std::span<const std::byte> payload, FrameView& view) noexcept;

class SeriesDecoder {
public:
    SeriesDecoder(const FrameView& frame) noexcept
        : cursor(frame.series), total(frame.header.seriesCount), nominal(frame.header.nominalCount) {}
    /// false at the end of the stream and on a malformed stream; finished() tells which.
    bool next(SeriesValue& value) noexcept;
    bool finished() const noexcept { return cursor.done() && index == total && run == 0; }

private:
    Cursor cursor;
    std::uint32_t total, nominal, index{}, run{};
    SeriesValue repeated;
};

bool decodeProcessValue(Cursor& cursor, std::size_t metricCount, ProcessValue& value) noexcept;

/// Definitions of one file, grown record by record.
struct Tables {
    Header header;
    std::vector<SeriesInfo> series;
    std::vector<std::wstring> strings;
    std::size_t stringUnits{};
    std::vector<ProcessDefinition> processes;
    Session session;
    bool hasSession{};

    /// Applies a session or definition record; false when it breaks a rule of the format.
    bool define(RecordType type, std::span<const std::byte> payload);
    /// Walks a whole frame against the definitions so far.
    bool validate(const FrameView& frame) const noexcept;
    std::size_t memory() const noexcept;
};

}
