#include "history_store_internal.hpp"
#include <windows.h>
#include <algorithm>

namespace nks::history {
namespace {
constexpr std::size_t cachedFiles = 40, cacheBytes = 64u << 20, maximumAggregates = 65536, maximumGaps = 4096, maximumListedSeries = 4096;
/// Queries look this far past their range, so that a single missing frame at its edge is still bridged.
constexpr std::int64_t edgeMs = 2 * mergedFrameMilliseconds;
constexpr std::uint32_t skipped = noIndex - 1;

[[noreturn]] void invalid(const char* message)
{
    throw StoreError(ErrorKind::invalidArgument, ERROR_INVALID_PARAMETER, message);
}

void requireRange(std::int64_t fromMs, std::int64_t toMs)
{
    if (fromMs < 0 || toMs <= fromMs || toMs > format::maximumWallMs || toMs - fromMs > maximumRangeMilliseconds) invalid("History range is invalid");
}

FrameClocks clocksOf(const format::Tables& tables, const format::FrameHeader& header) noexcept
{
    FrameClocks clocks{header.startMs + header.offsetMs, header.uptimeMs, header.awakeMs, 0, {}};
    if (tables.hasSession) { clocks.session = tables.session.id; clocks.boot = tables.session.boot; }
    return clocks;
}

/// Day files whose day lies in the range of instants, oldest first.
std::vector<files::DayEntry> dayFiles(const files::Directory& directory, std::int64_t fromMs, std::int64_t toMs)
{
    const auto first = format::dayOf(std::clamp<std::int64_t>(fromMs, 0, format::maximumWallMs));
    const auto last = format::dayOf(std::clamp<std::int64_t>(toMs, 0, format::maximumWallMs));
    auto entries = directory.list();
    std::erase_if(entries, [&](const files::DayEntry& entry) { return entry.temporary || entry.day < *first || entry.day > *last; });
    return entries;
}

struct Peek {
    format::HeaderCheck check{format::HeaderCheck::invalid};
    format::Header header;
    std::uint64_t size{};
};

/// Header and size of a day file. The size listed by the directory lags behind for a file that is being written.
Peek peek(const files::Directory& directory, const files::DayEntry& listed)
{
    Peek result;
    result.size = listed.size;
    const auto day = listed.day;
    try {
        const auto file = directory.open(files::dayName(day), files::Access::read, files::Create::existing);
        if (!file) return result;
        result.size = files::size(file.get());
        std::array<std::byte, format::headerSize> bytes{};
        if (files::readAt(file.get(), 0, bytes) != bytes.size()) return result;
        result.check = format::decodeHeader(bytes, result.header);
        if (result.check == format::HeaderCheck::valid && result.header.day != day) result.check = format::HeaderCheck::invalid;
    } catch (const StoreError&) {}
    return result;
}

void extend(FileIndex& entry, void* file, std::uint64_t size)
{
    const auto scanned = files::scan(file, entry.tables, entry.validEnd, size, [&](std::uint64_t offset, const format::FrameView& view) {
        const auto& header = view.header;
        const auto clocks = clocksOf(entry.tables, header);
        if (!entry.frames) { entry.firstStart = header.startMs; entry.firstDuration = header.durationMs; entry.first = clocks; }
        else if (header.startMs - entry.lastEnd > static_cast<std::int64_t>(std::max(entry.lastDuration, header.durationMs))) {
            if (entry.holes.size() < FileIndex::maximumHoles) entry.holes.push_back({entry.lastEnd, header.startMs, entry.last, clocks});
            else entry.holesTruncated = true;
        }
        if (entry.segments.empty() || entry.segments.back().frames == FileIndex::segmentFrames)
            entry.segments.push_back({offset, 0, header.startMs, view.endMs()});
        auto& segment = entry.segments.back();
        ++segment.frames;
        segment.minStart = std::min(segment.minStart, header.startMs);
        segment.maxEnd = std::max(segment.maxEnd, view.endMs());
        entry.lastEnd = view.endMs(); entry.lastDuration = header.durationMs; entry.last = clocks;
        ++entry.frames;
        return true;
    });
    entry.validEnd = scanned.validEnd;
}

/// The next record for a query. A read that fails ends the stretch at hand as a record that fails its checks does: the
/// answer leaves out what could not be read now, nothing is remembered of it, and the next query reads again.
bool nextRecord(files::RecordReader& reader, format::RecordType& type, std::span<const std::byte>& payload)
{
    try { return reader.next(type, payload); } catch (const files::ReadError&) { return false; }
}

ProcessEntry entryOf(const format::Tables& tables, const format::ProcessValue& value)
{
    const auto& definition = tables.processes[value.process];
    ProcessEntry entry;
    entry.identity = definition.identity;
    entry.name = tables.strings[definition.name];
    entry.samples = value.samples;
    entry.validMask = value.validMask;
    entry.average = value.average;
    entry.maximum = value.maximum;
    return entry;
}
}

FileIndex* HistoryStore::Implementation::index(std::uint32_t day, files::Handle& source)
{
    try {
        source = directory.open(files::dayName(day), files::Access::read, files::Create::existing);
        if (!source) { cache.erase(day); return nullptr; }
        const auto identity = files::identity(source.get());
        const auto size = std::min(files::size(source.get()), format::maximumFileSize);
        auto& slot = cache[day];
        // Another file under the name (merged, or deleted and started again) or a shorter one invalidates what is known.
        if (slot && (slot->identity != identity || size < slot->validEnd)) slot.reset();
        if (!slot) { slot = std::make_unique<FileIndex>(); slot->identity = identity; }
        auto& entry = *slot;
        entry.used = ++cacheClock;
        if (entry.header != format::HeaderCheck::valid) {
            // Asked again every time: a writer may be between creating the file and writing its header.
            std::array<std::byte, format::headerSize> bytes{};
            entry.tables = {};
            entry.header = size >= format::headerSize && files::readAt(source.get(), 0, bytes) == bytes.size()
                ? format::decodeHeader(bytes, entry.tables.header) : format::HeaderCheck::invalid;
            if (entry.header == format::HeaderCheck::valid && entry.tables.header.day != day) entry.header = format::HeaderCheck::invalid;
            if (entry.header != format::HeaderCheck::valid) return &entry;
            entry.validEnd = format::headerSize;
        }
        // The tail a writer is appending can look invalid for a moment, so the scan resumes on every access.
        if (size > entry.validEnd) extend(entry, source.get(), size);
        for (;;) {
            std::size_t bytes = 0;
            std::uint32_t oldest = 0;
            std::uint64_t oldestUse = UINT64_MAX;
            for (const auto& [cachedDay, cached] : cache) {
                bytes += cached->memory();
                if (cachedDay != day && cached->used < oldestUse) { oldestUse = cached->used; oldest = cachedDay; }
            }
            if (!oldest || (cache.size() <= cachedFiles && bytes <= cacheBytes)) break;
            cache.erase(oldest);
        }
        return &entry;
    } catch (const StoreError&) {
        cache.erase(day);
        source.reset();
        return nullptr;
    } catch (...) {
        // A scan cut short by an allocation failure leaves definitions without their frames: start over next time.
        cache.erase(day);
        throw;
    }
}

void HistoryStore::Implementation::forget(std::uint32_t day)
{
    std::lock_guard reader(readerMutex);
    cache.erase(day);
}

template<class Visit>
void HistoryStore::Implementation::frames(void* source, const FileIndex& entry, std::int64_t fromMs, std::int64_t toMs, Visit&& visit)
{
    const auto& segments = entry.segments;
    const auto wanted = [&](std::size_t i) { return segments[i].maxEnd > fromMs && segments[i].minStart < toMs; };
    for (std::size_t first = 0; first < segments.size();) {
        if (!wanted(first)) { ++first; continue; }
        auto last = first;
        while (last + 1 < segments.size() && wanted(last + 1)) ++last;
        files::RecordReader reader(source, segments[first].offset, last + 1 < segments.size() ? segments[last + 1].offset : entry.validEnd);
        format::RecordType type{};
        std::span<const std::byte> payload;
        while (nextRecord(reader, type, payload)) {
            if (type != format::RecordType::frame) continue;
            format::FrameView view;
            if (!format::parseFrame(payload, view)) break;
            if (view.endMs() > fromMs && view.header.startMs < toMs) visit(view);
        }
        first = last + 1;
    }
}

std::vector<DayInfo> HistoryStore::Implementation::days()
{
    std::vector<DayInfo> result;
    for (const auto& entry : dayFiles(directory, 0, format::maximumWallMs)) {
        const auto seen = peek(directory, entry);
        const bool readable = seen.check == format::HeaderCheck::valid;
        result.push_back({entry.day, seen.size, readable ? seen.header.frameSeconds : 0, readable && (seen.header.flags & format::headerMerged), readable});
    }
    return result;
}

Info HistoryStore::Implementation::info()
{
    Info result;
    const auto entries = dayFiles(directory, 0, format::maximumWallMs);
    std::vector<std::uint32_t> readable;
    for (const auto& entry : entries) {
        ++result.days;
        const auto seen = peek(directory, entry);
        result.bytes += seen.size;
        if (seen.check != format::HeaderCheck::valid) { ++result.unreadableDays; continue; }
        if (seen.header.flags & format::headerMerged) ++result.mergedDays;
        readable.push_back(entry.day);
    }
    if (entries.empty()) return result;
    result.firstDay = entries.front().day;
    result.lastDay = entries.back().day;
    std::lock_guard reader(readerMutex);
    const auto edge = [&](std::uint32_t day, bool oldest, std::int64_t& out) {
        files::Handle source;
        const auto* entry = index(day, source);
        if (!entry || entry->header != format::HeaderCheck::valid || !entry->frames) return false;
        out = oldest ? entry->segments.front().minStart : entry->segments.front().maxEnd;
        for (const auto& segment : entry->segments) out = oldest ? std::min(out, segment.minStart) : std::max(out, segment.maxEnd);
        return true;
    };
    for (auto day = readable.begin(); day != readable.end() && !edge(*day, true, result.firstMs); ++day) {}
    for (auto day = readable.rbegin(); day != readable.rend() && !edge(*day, false, result.lastMs); ++day) {}
    return result;
}

std::vector<SeriesInfo> HistoryStore::Implementation::series(std::int64_t fromMs, std::int64_t toMs)
{
    requireRange(fromMs, toMs);
    std::vector<SeriesInfo> result;
    std::unordered_map<SeriesKey, std::size_t, SeriesKeyHash, SeriesKeyEqual> known;
    std::lock_guard reader(readerMutex);
    for (const auto& listed : dayFiles(directory, fromMs, toMs - 1)) {
        files::Handle source;
        const auto* entry = index(listed.day, source);
        if (!entry || entry->header != format::HeaderCheck::valid) continue;
        for (const auto& series : entry->tables.series) {
            if (const auto found = known.find(series.key); found != known.end()) {
                if (!series.name.empty()) result[found->second].name = series.name;
            } else if (result.size() < maximumListedSeries) {
                known.emplace(series.key, result.size());
                result.push_back(series);
            }
        }
    }
    return result;
}

void HistoryStore::Implementation::readSeries(std::span<const SeriesKey> keys, std::int64_t fromMs, std::int64_t toMs, std::span<Bucket> buckets)
{
    requireRange(fromMs, toMs);
    if (keys.empty() || keys.size() > maximumSeries || buckets.empty() || buckets.size() % keys.size() != 0 || buckets.size() > maximumSetBuckets)
        invalid("History buckets do not fit the series");
    const auto perSeries = buckets.size() / keys.size();
    const auto count = static_cast<std::int64_t>(perSeries);
    const auto span = toMs - fromMs;
    if (perSeries > maximumBuckets || span < count) invalid("History buckets do not fit the range");
    struct Sum {
        double sum{}, weight{}, minimum{}, maximum{}, other{}, bridge{}, bridgeWeight{};
        SampleState state{SampleState::gap};
    };
    struct Previous { bool valid{}; std::int64_t end{}; std::uint32_t duration{}; double average{}; };
    std::vector<Sum> sums(buckets.size());
    std::vector<Previous> last(keys.size());
    // A key that repeats is read once, as the row of its first occurrence.
    std::vector<std::uint32_t> first(keys.size());
    for (std::size_t row = 0; row < keys.size(); ++row) {
        const auto same = std::find(keys.begin(), keys.begin() + static_cast<std::ptrdiff_t>(row), keys[row]);
        first[row] = static_cast<std::uint32_t>(same - keys.begin());
    }
    const auto edge = [&](std::int64_t i) { return fromMs + span * i / count; };
    const auto spread = [&](std::size_t row, std::int64_t start, std::int64_t end, auto&& apply) {
        start = std::max(start, fromMs); end = std::min(end, toMs);
        if (end <= start) return;
        auto i = (start - fromMs) * count / span;
        while (i > 0 && edge(i) > start) --i;
        while (i + 1 < count && edge(i + 1) <= start) ++i;
        for (; i < count && edge(i) < end; ++i) {
            const auto overlap = std::min(end, edge(i + 1)) - std::max(start, edge(i));
            if (overlap > 0) apply(sums[row * perSeries + static_cast<std::size_t>(i)], static_cast<double>(overlap));
        }
    };
    // For the file at hand: the row that wants the series at a position, and how far a frame has to be decoded.
    std::vector<std::uint32_t> wanted;

    std::lock_guard reader(readerMutex);
    for (const auto& listed : dayFiles(directory, fromMs - edgeMs, toMs + edgeMs)) {
        files::Handle source;
        const auto* entry = index(listed.day, source);
        if (!entry || entry->header != format::HeaderCheck::valid) continue;
        const auto& known = entry->tables.series;
        wanted.assign(known.size(), noIndex);
        std::size_t needed = 0;
        for (std::size_t row = 0; row < keys.size(); ++row) {
            if (first[row] != row) continue;
            const auto found = std::find_if(known.begin(), known.end(), [&](const SeriesInfo& info) { return info.key == keys[row]; });
            if (found == known.end()) continue;
            const auto position = static_cast<std::size_t>(found - known.begin());
            wanted[position] = static_cast<std::uint32_t>(row);
            needed = std::max(needed, position + 1);
        }
        if (!needed) continue;
        frames(source.get(), *entry, fromMs - edgeMs, toMs + edgeMs, [&](const format::FrameView& view) {
            const auto& header = view.header;
            format::SeriesDecoder decoder(view);
            format::SeriesValue value;
            const auto stop = std::min<std::size_t>(header.seriesCount, needed);
            for (std::size_t position = 0; position < stop; ++position) {
                if (!decoder.next(value)) return;
                const std::size_t row = wanted[position];
                if (row == noIndex) continue;
                auto& previous = last[row];
                if (value.state == SampleState::valid) {
                    // One missing frame between two values is drawn through, not shown as a break in the line.
                    if (previous.valid && header.startMs > previous.end
                        && header.startMs - previous.end <= static_cast<std::int64_t>(std::max(previous.duration, header.durationMs))) {
                        const double middle = (previous.average + value.average) / 2;
                        spread(row, previous.end, header.startMs, [&](Sum& sum, double overlap) { sum.bridge += middle * overlap; sum.bridgeWeight += overlap; });
                    }
                    const double share = std::min(1.0, static_cast<double>(value.count) / header.nominalCount);
                    spread(row, header.startMs, view.endMs(), [&](Sum& sum, double overlap) {
                        const double weight = overlap * share;
                        if (sum.weight == 0 || value.average < sum.minimum) sum.minimum = value.average;
                        if (sum.weight == 0 || value.maximum > sum.maximum) sum.maximum = value.maximum;
                        sum.sum += value.average * weight;
                        sum.weight += weight;
                    });
                    previous = {true, view.endMs(), header.durationMs, value.average};
                } else if (value.state != SampleState::gap) {
                    spread(row, header.startMs, view.endMs(), [&](Sum& sum, double overlap) { sum.other += overlap; sum.state = value.state; });
                }
            }
        });
    }
    for (std::size_t row = 0; row < keys.size(); ++row) {
        if (first[row] != row) {
            std::copy_n(buckets.begin() + static_cast<std::ptrdiff_t>(first[row] * perSeries), perSeries, buckets.begin() + static_cast<std::ptrdiff_t>(row * perSeries));
            continue;
        }
        for (std::int64_t i = 0; i < count; ++i) {
            const auto& sum = sums[row * perSeries + static_cast<std::size_t>(i)];
            auto& bucket = buckets[row * perSeries + static_cast<std::size_t>(i)];
            bucket = {};
            if (sum.weight > 0) {
                const double width = static_cast<double>(edge(i + 1) - edge(i));
                bucket = {sum.minimum, sum.maximum, sum.sum / sum.weight, BucketState::valid, SampleState::valid,
                    static_cast<std::uint32_t>(std::clamp<long long>(std::llround(1000 * sum.weight / width), 1, 1000))};
            } else if (sum.other > 0) {
                bucket.state = BucketState::unavailable;
                bucket.sampleState = sum.state;
            } else if (sum.bridgeWeight > 0) {
                const double value = sum.bridge / sum.bridgeWeight;
                bucket = {value, value, value, BucketState::valid, SampleState::valid, 0};
            }
        }
    }
}

ProcessResult HistoryStore::Implementation::processesAt(std::int64_t atMs, std::int64_t toleranceMs)
{
    if (atMs < 0 || atMs > format::maximumWallMs || toleranceMs < 0) invalid("History instant is invalid");
    const auto fromMs = std::max<std::int64_t>(atMs - std::min(toleranceMs, maximumRangeMilliseconds), 0);
    ProcessResult result;
    std::vector<std::byte> chosen;
    std::lock_guard reader(readerMutex);
    const auto entries = dayFiles(directory, fromMs - format::maximumDuration, atMs);
    for (auto listed = entries.rbegin(); listed != entries.rend() && !result.found; ++listed) {
        files::Handle source;
        const auto* entry = index(listed->day, source);
        if (!entry || entry->header != format::HeaderCheck::valid) continue;
        const auto& segments = entry->segments;
        // Newest segment first: the answer is nearly always in the first one that reaches the instant.
        for (std::size_t i = segments.size(); i-- > 0 && !result.found;) {
            if (segments[i].minStart > atMs || segments[i].maxEnd < fromMs) continue;
            files::RecordReader records(source.get(), segments[i].offset, i + 1 < segments.size() ? segments[i + 1].offset : entry->validEnd);
            format::RecordType type{};
            std::span<const std::byte> payload;
            std::int64_t best = -1;
            while (nextRecord(records, type, payload)) {
                if (type != format::RecordType::frame) continue;
                format::FrameView view;
                if (!format::parseFrame(payload, view)) break;
                const auto& header = view.header;
                if (!header.processSubmissions || header.startMs > atMs || view.endMs() < fromMs || header.startMs < best) continue;
                best = header.startMs;
                chosen.assign(payload.begin(), payload.end());
            }
            format::FrameView view;
            if (best < 0 || !format::parseFrame(chosen, view)) continue;
            const auto& header = view.header;
            const auto& tables = entry->tables;
            result.found = true;
            result.startMs = header.startMs;
            result.endMs = view.endMs();
            result.frames = 1;
            result.metrics.assign(tables.header.metrics.begin(), tables.header.metrics.begin() + tables.header.metricCount);
            format::Cursor cursor(view.processes);
            format::ProcessValue value;
            for (unsigned process = 0; process < header.processCount && format::decodeProcessValue(cursor, tables.header.metricCount, value); ++process) {
                if (value.process >= tables.processes.size()) break;
                auto item = entryOf(tables, value);
                item.presenceMs = static_cast<std::uint64_t>(header.durationMs) * std::min<std::uint32_t>(value.samples, header.processSubmissions)
                    / header.processSubmissions;
                result.processes.push_back(std::move(item));
            }
        }
    }
    return result;
}

ProcessResult HistoryStore::Implementation::topProcesses(std::int64_t fromMs, std::int64_t toMs, std::uint16_t metric, ProcessOrder order, std::size_t limit)
{
    requireRange(fromMs, toMs);
    if (!metric || !limit || limit > maximumRankedProcesses || static_cast<std::uint32_t>(order) > static_cast<std::uint32_t>(ProcessOrder::maximum))
        invalid("History ranking is invalid");
    struct Total {
        ProcessIdentity identity;
        std::wstring name;
        double presence{}, score{};
        std::uint64_t samples{};
        std::array<double, maximumProcessMetrics> sum{}, weight{}, maximum{};
    };
    ProcessResult result;
    std::vector<Total> totals;
    std::unordered_map<ProcessIdentity, std::uint32_t, IdentityHash> lookup;
    std::vector<std::uint32_t> local;

    std::lock_guard reader(readerMutex);
    for (const auto& listed : dayFiles(directory, fromMs, toMs - 1)) {
        files::Handle source;
        const auto* entry = index(listed.day, source);
        if (!entry || entry->header != format::HeaderCheck::valid) continue;
        const auto& tables = entry->tables;
        const std::size_t stored = tables.header.metricCount;
        // Days can differ in the metrics they hold; the result lists every metric met, in the order of first sight.
        std::array<int, maximumProcessMetrics> position{};
        for (std::size_t i = 0; i < stored; ++i) {
            auto found = std::find(result.metrics.begin(), result.metrics.end(), tables.header.metrics[i]);
            if (found == result.metrics.end() && result.metrics.size() < maximumProcessMetrics) {
                result.metrics.push_back(tables.header.metrics[i]);
                found = result.metrics.end() - 1;
            }
            position[i] = found == result.metrics.end() ? -1 : static_cast<int>(found - result.metrics.begin());
        }
        local.assign(tables.processes.size(), noIndex);
        frames(source.get(), *entry, fromMs, toMs, [&](const format::FrameView& view) {
            const auto& header = view.header;
            if (!header.processSubmissions) return;
            result.found = true;
            ++result.frames;
            const double overlap = static_cast<double>(std::min(view.endMs(), toMs) - std::max(header.startMs, fromMs));
            const double fraction = overlap / header.durationMs;
            format::Cursor cursor(view.processes);
            format::ProcessValue value;
            for (unsigned i = 0; i < header.processCount && format::decodeProcessValue(cursor, stored, value); ++i) {
                if (value.process >= local.size()) break;
                auto& slot = local[value.process];
                if (slot == noIndex) {
                    const auto& definition = tables.processes[value.process];
                    if (const auto known = lookup.find(definition.identity); known != lookup.end()) slot = known->second;
                    else if (totals.size() >= maximumAggregates) { slot = skipped; result.truncated = true; }
                    else {
                        slot = static_cast<std::uint32_t>(totals.size());
                        lookup.emplace(definition.identity, slot);
                        totals.push_back({definition.identity, tables.strings[definition.name]});
                    }
                }
                if (slot == skipped) continue;
                auto& total = totals[slot];
                total.presence += overlap * std::min<std::uint32_t>(value.samples, header.processSubmissions) / header.processSubmissions;
                total.samples += value.samples;
                const double weight = value.samples * fraction;
                for (std::size_t item = 0; item < stored; ++item) {
                    if (!(value.validMask >> item & 1) || position[item] < 0) continue;
                    const auto target = static_cast<std::size_t>(position[item]);
                    if (total.weight[target] == 0 || value.maximum[item] > total.maximum[target]) total.maximum[target] = value.maximum[item];
                    total.sum[target] += value.average[item] * weight;
                    total.weight[target] += weight;
                }
            }
        });
    }
    const auto ranked = std::find(result.metrics.begin(), result.metrics.end(), metric);
    if (ranked == result.metrics.end()) return result;
    const auto rank = static_cast<std::size_t>(ranked - result.metrics.begin());
    std::vector<Total*> ranking;
    for (auto& total : totals) {
        if (total.weight[rank] == 0) continue;
        const double average = total.sum[rank] / total.weight[rank];
        total.score = order == ProcessOrder::total ? average * total.presence : order == ProcessOrder::average ? average : total.maximum[rank];
        ranking.push_back(&total);
    }
    const auto kept = std::min(limit, ranking.size());
    std::partial_sort(ranking.begin(), ranking.begin() + static_cast<std::ptrdiff_t>(kept), ranking.end(), [](const Total* left, const Total* right) {
        return left->score != right->score ? left->score > right->score
            : left->identity.pid != right->identity.pid ? left->identity.pid < right->identity.pid : left->identity.generation < right->identity.generation;
    });
    result.startMs = fromMs;
    result.endMs = toMs;
    for (std::size_t i = 0; i < kept; ++i) {
        auto& total = *ranking[i];
        ProcessEntry item;
        item.identity = total.identity;
        item.name = std::move(total.name);
        item.presenceMs = static_cast<std::uint64_t>(std::llround(total.presence));
        item.samples = static_cast<std::uint32_t>(std::min<std::uint64_t>(total.samples, UINT32_MAX));
        for (std::size_t target = 0; target < result.metrics.size(); ++target) {
            if (total.weight[target] == 0) continue;
            item.validMask |= 1u << target;
            item.average[target] = total.sum[target] / total.weight[target];
            item.maximum[target] = total.maximum[target];
        }
        result.processes.push_back(std::move(item));
    }
    return result;
}

std::vector<Gap> HistoryStore::Implementation::gaps(std::int64_t fromMs, std::int64_t toMs, std::int64_t minimumMs, std::size_t limit, bool* truncated)
{
    requireRange(fromMs, toMs);
    if (minimumMs < 0 || !limit) invalid("History gap query is invalid");
    limit = std::min(limit, maximumGaps);
    bool cut = false;
    std::vector<Gap> result;
    const auto push = [&](std::int64_t start, std::int64_t end, const FrameClocks* before, const FrameClocks* after) {
        if (end - start < std::max<std::int64_t>(minimumMs, 1)) return;
        start = std::max(start, fromMs); end = std::min(end, toMs);
        if (end <= start) return;
        if (result.size() >= limit) { cut = true; return; }
        Gap gap;
        if (before && after) gap = classifyGap(*before, *after);
        else gap.reason = GapReason::noHistory;
        gap.startMs = start; gap.endMs = end;
        result.push_back(gap);
    };
    struct { bool known{}; std::int64_t end{}; std::uint32_t duration{}; FrameClocks clocks; } previous;

    std::lock_guard reader(readerMutex);
    // The nearest day on each side of the range tells what the stretch at its edge is.
    auto entries = dayFiles(directory, 0, format::maximumWallMs);
    const auto firstDay = *format::dayOf(fromMs), lastDay = *format::dayOf(toMs - 1);
    auto lower = std::find_if(entries.begin(), entries.end(), [&](const files::DayEntry& entry) { return entry.day >= firstDay; });
    auto upper = std::find_if(lower, entries.end(), [&](const files::DayEntry& entry) { return entry.day > lastDay; });
    if (lower != entries.begin()) --lower;
    if (upper != entries.end()) ++upper;
    for (auto listed = lower; listed != upper; ++listed) {
        files::Handle source;
        const auto* entry = index(listed->day, source);
        if (!entry || entry->header != format::HeaderCheck::valid || !entry->frames) continue;
        if (previous.known) {
            if (entry->firstStart - previous.end > static_cast<std::int64_t>(std::max(previous.duration, entry->firstDuration)))
                push(previous.end, entry->firstStart, &previous.clocks, &entry->first);
        } else if (entry->firstStart > fromMs) push(fromMs, entry->firstStart, nullptr, nullptr);
        if (listed->day >= firstDay && listed->day <= lastDay) {
            for (const auto& hole : entry->holes)
                if (hole.endMs > fromMs && hole.startMs < toMs) push(hole.startMs, hole.endMs, &hole.before, &hole.after);
            cut = cut || entry->holesTruncated;
        }
        previous = {true, entry->lastEnd, entry->lastDuration, entry->last};
    }
    if (!previous.known) push(fromMs, toMs, nullptr, nullptr);
    else if (previous.end < toMs) push(previous.end, toMs, nullptr, nullptr);
    if (truncated) *truncated = cut;
    return result;
}

}
