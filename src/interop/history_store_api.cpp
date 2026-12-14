#include "history_store_api.h"
#include "monitor_handle.hpp"
#include "core/history_store.hpp"
#include <windows.h>
#include <algorithm>

using namespace nks::history;

struct NksHistoryStore {
    std::shared_ptr<HistoryStore> store;
};

struct NksHistoryStoreResult {
    std::vector<SeriesInfo> seriesData;
    std::vector<NksHistorySeriesInfo> series;
    ProcessResult processData;
    std::vector<NksHistoryProcessEntry> processes;
};

namespace {
constexpr std::uint32_t maximumSubmitted = 4096, maximumTextUnits = 32767;

static_assert(sizeof(NksHistoryStoreError) == 8 && sizeof(NksHistoryStoreConfig) == 56 && sizeof(NksHistoryStoreStatus) == 88
    && sizeof(NksHistoryStoreInfo) == 48 && sizeof(NksHistoryDay) == 24 && sizeof(NksHistoryGap) == 32 && sizeof(NksHistoryDeleteResult) == 16);
static_assert(sizeof(NksHistorySeriesKey) == 48 && sizeof(NksHistorySeriesInfo) == 64 && sizeof(NksHistorySeriesView) == 16
    && sizeof(NksHistorySeriesSample) == 80 && sizeof(NksHistoryBucket) == 40);
static_assert(sizeof(NksHistoryProcessSample) == 184 && sizeof(NksHistoryProcessEntry) == 320 && sizeof(NksHistoryProcessView) == 48);
static_assert(NKS_HISTORY_STORE_FRAME_MS == frameMilliseconds && NKS_HISTORY_STORE_MERGED_FRAME_MS == mergedFrameMilliseconds
    && NKS_HISTORY_STORE_MAX_PROCESS_METRICS == maximumProcessMetrics && NKS_HISTORY_STORE_MAX_FRAME_PROCESSES == maximumFrameProcesses
    && NKS_HISTORY_STORE_MAX_BUCKETS == maximumBuckets && NKS_HISTORY_STORE_MAX_RANKED_PROCESSES == maximumRankedProcesses
    && NKS_HISTORY_STORE_MAX_SET_SERIES == maximumSeries && NKS_HISTORY_STORE_MAX_SET_BUCKETS == maximumSetBuckets);
static_assert(NKS_HISTORY_STORE_DEFAULT_RETENTION_DAYS == Settings{}.retentionDays && NKS_HISTORY_STORE_DEFAULT_RETENTION_BYTES == Settings{}.retentionBytes
    && NKS_HISTORY_STORE_DEFAULT_MERGE_AFTER_DAYS == Settings{}.mergeAfterDays);
static_assert(NKS_HISTORY_STORE_ERROR_IO == static_cast<int>(ErrorKind::io) + 1 && NKS_HISTORY_STORE_ERROR_BUSY == static_cast<int>(ErrorKind::busy) + 1);
static_assert(NKS_HISTORY_WRITER_OFF == static_cast<int>(WriterState::off) && NKS_HISTORY_WRITER_REFUSED == static_cast<int>(WriterState::refused)
    && NKS_HISTORY_BUCKET_UNAVAILABLE == static_cast<int>(BucketState::unavailable) && NKS_HISTORY_GAP_NO_HISTORY == static_cast<int>(GapReason::noHistory)
    && NKS_HISTORY_GAP_CLOCK_CHANGED == gapClockChanged && NKS_HISTORY_GAP_SLEPT == gapSlept
    && NKS_HISTORY_ORDER_MAXIMUM == static_cast<int>(ProcessOrder::maximum));

thread_local NksHistoryStoreError lastError{};

NksResult invalid() noexcept
{
    lastError = {NKS_HISTORY_STORE_ERROR_INVALID_ARGUMENT, ERROR_INVALID_PARAMETER};
    return NKS_INVALID_ARGUMENT;
}

template<class Call> NksResult guarded(Call&& call) noexcept
{
    try { return call(); }
    catch (const StoreError& error) {
        lastError = {static_cast<std::uint32_t>(error.kind) + 1, error.windows};
        return error.kind == ErrorKind::invalidArgument ? NKS_INVALID_ARGUMENT : NKS_FAILED;
    }
    catch (const std::bad_alloc&) { lastError = {NKS_HISTORY_STORE_ERROR_IO, ERROR_OUTOFMEMORY}; return NKS_OUT_OF_MEMORY; }
    catch (...) { lastError = {NKS_HISTORY_STORE_ERROR_IO, ERROR_GEN_FAILURE}; return NKS_FAILED; }
}

bool readable(const NksString16& text) noexcept
{
    return text.length <= maximumTextUnits && (text.data || text.length == 0);
}

std::wstring_view view(const NksString16& text) noexcept
{
    return text.length ? std::wstring_view(text.data, text.length) : std::wstring_view();
}

NksString16 text(const std::wstring& value) noexcept
{
    return {value.data(), static_cast<std::uint32_t>(value.size()), 0};
}

NksResult deleted(const DeleteResult& from, NksHistoryDeleteResult* result) noexcept
{
    *result = {from.deletedFiles, from.failedFiles, from.deletedBytes};
    return NKS_OK;
}

NksResult processes(ProcessResult&& data, NksHistoryStoreResult** result)
{
    if (!data.found) return NKS_NO_DATA;
    auto built = std::make_unique<NksHistoryStoreResult>();
    built->processData = std::move(data);
    built->processes.reserve(built->processData.processes.size());
    for (const auto& entry : built->processData.processes) {
        NksHistoryProcessEntry item{};
        item.boot_low = entry.identity.boot.low; item.boot_high = entry.identity.boot.high;
        item.pid = entry.identity.pid; item.generation_kind = static_cast<std::uint32_t>(entry.identity.generationKind);
        item.generation = entry.identity.generation;
        item.name = text(entry.name);
        item.presence_ms = entry.presenceMs; item.samples = entry.samples; item.valid_mask = entry.validMask;
        std::copy(entry.average.begin(), entry.average.end(), item.average);
        std::copy(entry.maximum.begin(), entry.maximum.end(), item.maximum);
        built->processes.push_back(item);
    }
    *result = built.release();
    return NKS_OK;
}
}

extern "C" NksResult __cdecl nks_history_store_last_error(uint32_t data_size, NksHistoryStoreError* result) noexcept
{
    if (!result) return NKS_INVALID_ARGUMENT;
    if (data_size != sizeof(NksHistoryStoreError)) return NKS_ABI_MISMATCH;
    *result = lastError;
    return NKS_OK;
}

extern "C" NksResult __cdecl nks_history_store_open(uint32_t abi_version, const wchar_t* directory, uint32_t directory_length,
    uint32_t flags, NksHistoryStore** result) noexcept
{
    if (!result) return invalid();
    *result = nullptr;
    if (abi_version != NKS_HISTORY_STORE_ABI_VERSION) return NKS_ABI_MISMATCH;
    if (!directory || directory_length == 0 || directory_length > maximumTextUnits || (flags & ~static_cast<std::uint32_t>(NKS_HISTORY_STORE_CREATE))) return invalid();
    return guarded([&] {
        OpenOptions options;
        options.directory.assign(directory, directory_length);
        options.create = (flags & NKS_HISTORY_STORE_CREATE) != 0;
        auto handle = std::make_unique<NksHistoryStore>();
        handle->store = HistoryStore::open(std::move(options));
        *result = handle.release();
        return NKS_OK;
    });
}

extern "C" void __cdecl nks_history_store_close(NksHistoryStore* store) noexcept
{
    try { delete store; } catch (...) {}
}

extern "C" NksResult __cdecl nks_history_store_configure(NksHistoryStore* store, uint32_t data_size, const NksHistoryStoreConfig* config) noexcept
{
    if (!store || !config) return invalid();
    if (data_size != sizeof(NksHistoryStoreConfig)) return NKS_ABI_MISMATCH;
    if (config->process_metric_count > NKS_HISTORY_STORE_MAX_PROCESS_METRICS) return invalid();
    return guarded([&] {
        Settings settings;
        settings.enabled = config->enabled != 0;
        settings.retentionDays = config->retention_days;
        settings.retentionBytes = config->retention_bytes;
        settings.mergeAfterDays = config->merge_after_days;
        settings.processMetrics.assign(config->process_metrics, config->process_metrics + config->process_metric_count);
        store->store->configure(settings);
        return NKS_OK;
    });
}

extern "C" NksResult __cdecl nks_monitor_set_history_store(NksMonitor* monitor, NksHistoryStore* store) noexcept
{
    if (!monitor) return invalid();
    monitor->monitor.setHistoryStore(store ? store->store : nullptr);
    return NKS_OK;
}

extern "C" NksResult __cdecl nks_history_store_submit_processes(NksHistoryStore* store, uint32_t item_size,
    const NksHistoryProcessSample* items, uint32_t count, uint32_t covered_ms) noexcept
{
    if (!store || (count && !items) || count > maximumSubmitted) return invalid();
    if (item_size != sizeof(NksHistoryProcessSample)) return NKS_ABI_MISMATCH;
    return guarded([&] {
        // Kept per thread, so that a refresh does not allocate.
        thread_local std::vector<ProcessSample> samples;
        samples.clear();
        for (std::uint32_t i = 0; i < count; ++i) {
            const auto& item = items[i];
            if (!readable(item.name)) return invalid();
            ProcessSample sample;
            // A generation kind this library does not know is refused by the store and counted as dropped.
            sample.identity = {{item.boot_low, item.boot_high}, item.pid,
                static_cast<nks::GenerationKind>(static_cast<std::uint8_t>(std::min<std::uint32_t>(item.generation_kind, 0xff))), item.generation};
            sample.name = view(item.name);
            sample.validMask = item.valid_mask;
            std::copy(std::begin(item.values), std::end(item.values), sample.values.begin());
            samples.push_back(sample);
        }
        store->store->submitProcesses(samples, covered_ms);
        return NKS_OK;
    });
}

extern "C" NksResult __cdecl nks_history_store_submit_series(NksHistoryStore* store, uint32_t item_size,
    const NksHistorySeriesSample* items, uint32_t count) noexcept
{
    if (!store || (count && !items) || count > maximumSubmitted) return invalid();
    if (item_size != sizeof(NksHistorySeriesSample)) return NKS_ABI_MISMATCH;
    return guarded([&] {
        thread_local std::vector<SeriesSample> samples;
        samples.clear();
        for (std::uint32_t i = 0; i < count; ++i) {
            const auto& item = items[i];
            if (!readable(item.resource_id) || !readable(item.detail_id) || !readable(item.name) || item.metric.state > NKS_SAMPLE_GAP
                || item.metric.source > NKS_SOURCE_GPU_ADAPTER) return invalid();
            samples.push_back({static_cast<nks::HistoryChannel>(item.channel), item.group, item.index, view(item.resource_id), view(item.detail_id),
                view(item.name), {item.metric.value, static_cast<nks::SampleState>(item.metric.state), static_cast<nks::MetricSource>(item.metric.source)}});
        }
        store->store->submitSeries(samples);
        return NKS_OK;
    });
}

extern "C" NksResult __cdecl nks_history_store_flush(NksHistoryStore* store, uint32_t timeout_ms) noexcept
{
    if (!store) return invalid();
    return guarded([&] { return store->store->flush(std::chrono::milliseconds(timeout_ms)) ? NKS_OK : NKS_NO_DATA; });
}

extern "C" NksResult __cdecl nks_history_store_get_status(NksHistoryStore* store, uint32_t data_size, NksHistoryStoreStatus* result) noexcept
{
    if (!store || !result) return invalid();
    if (data_size != sizeof(NksHistoryStoreStatus)) return NKS_ABI_MISMATCH;
    return guarded([&] {
        const auto status = store->store->status();
        *result = {static_cast<std::uint32_t>(status.state), status.lastError, status.retryInMs, status.framesWritten, status.framesDropped,
            status.processesDropped, status.seriesDropped, status.bytesWritten, status.flushes, status.queuedFrames, status.daysMerged,
            status.daysDeleted, status.otherWriterActive ? 1u : 0u, status.lastWriteMs};
        return NKS_OK;
    });
}

extern "C" NksResult __cdecl nks_history_store_get_info(NksHistoryStore* store, uint32_t data_size, NksHistoryStoreInfo* result) noexcept
{
    if (!store || !result) return invalid();
    if (data_size != sizeof(NksHistoryStoreInfo)) return NKS_ABI_MISMATCH;
    return guarded([&] {
        const auto info = store->store->info();
        *result = {info.firstMs, info.lastMs, info.bytes, info.days, info.firstDay, info.lastDay, info.mergedDays, info.unreadableDays, 0};
        return NKS_OK;
    });
}

extern "C" NksResult __cdecl nks_history_store_list_days(NksHistoryStore* store, uint32_t item_size, NksHistoryDay* items,
    uint32_t capacity, uint32_t* count) noexcept
{
    if (count) *count = 0;
    if (!store || !count || (capacity && !items)) return invalid();
    if (item_size != sizeof(NksHistoryDay)) return NKS_ABI_MISMATCH;
    return guarded([&] {
        const auto days = store->store->days();
        for (std::size_t i = 0; i < days.size() && i < capacity; ++i)
            items[i] = {days[i].day, days[i].frameSeconds, days[i].bytes, days[i].merged ? 1u : 0u, days[i].readable ? 1u : 0u};
        *count = static_cast<std::uint32_t>(days.size());
        return NKS_OK;
    });
}

extern "C" NksResult __cdecl nks_history_store_query_series(NksHistoryStore* store, int64_t from_ms, int64_t to_ms,
    NksHistoryStoreResult** result) noexcept
{
    if (!result) return invalid();
    *result = nullptr;
    if (!store) return invalid();
    return guarded([&] {
        auto built = std::make_unique<NksHistoryStoreResult>();
        built->seriesData = store->store->series(from_ms, to_ms);
        built->series.reserve(built->seriesData.size());
        for (const auto& entry : built->seriesData)
            built->series.push_back({static_cast<std::uint32_t>(entry.key.channel), entry.key.group, entry.key.index, 0,
                text(entry.key.resourceId), text(entry.key.detailId), text(entry.name)});
        *result = built.release();
        return NKS_OK;
    });
}

extern "C" NksResult __cdecl nks_history_store_read_series(NksHistoryStore* store, uint32_t key_size, const NksHistorySeriesKey* key,
    int64_t from_ms, int64_t to_ms, uint32_t bucket_size, NksHistoryBucket* buckets, uint32_t bucket_count) noexcept
{
    return nks_history_store_read_series_set(store, key_size, key, 1, from_ms, to_ms, bucket_size, buckets, bucket_count);
}

extern "C" NksResult __cdecl nks_history_store_read_series_set(NksHistoryStore* store, uint32_t key_size, const NksHistorySeriesKey* keys,
    uint32_t key_count, int64_t from_ms, int64_t to_ms, uint32_t bucket_size, NksHistoryBucket* buckets, uint32_t bucket_count) noexcept
{
    if (!store || !keys || !buckets || key_count == 0 || key_count > NKS_HISTORY_STORE_MAX_SET_SERIES || bucket_count == 0
        || bucket_count > NKS_HISTORY_STORE_MAX_BUCKETS || static_cast<std::uint64_t>(key_count) * bucket_count > NKS_HISTORY_STORE_MAX_SET_BUCKETS) return invalid();
    if (key_size != sizeof(NksHistorySeriesKey) || bucket_size != sizeof(NksHistoryBucket)) return NKS_ABI_MISMATCH;
    for (std::uint32_t i = 0; i < key_count; ++i) if (!readable(keys[i].resource_id) || !readable(keys[i].detail_id)) return invalid();
    return guarded([&] {
        std::vector<SeriesKey> series;
        series.reserve(key_count);
        for (std::uint32_t i = 0; i < key_count; ++i)
            series.push_back({static_cast<nks::HistoryChannel>(keys[i].channel), keys[i].group, keys[i].index,
                std::wstring(view(keys[i].resource_id)), std::wstring(view(keys[i].detail_id))});
        std::vector<Bucket> read(static_cast<std::size_t>(key_count) * bucket_count);
        store->store->readSeries(series, from_ms, to_ms, read);
        for (std::size_t i = 0; i < read.size(); ++i)
            buckets[i] = {read[i].minimum, read[i].maximum, read[i].average, static_cast<std::uint32_t>(read[i].state),
                static_cast<std::uint32_t>(read[i].sampleState), read[i].coveragePermille, 0};
        return NKS_OK;
    });
}

extern "C" NksResult __cdecl nks_history_store_query_processes_at(NksHistoryStore* store, int64_t at_ms, int64_t tolerance_ms,
    NksHistoryStoreResult** result) noexcept
{
    if (!result) return invalid();
    *result = nullptr;
    if (!store) return invalid();
    return guarded([&] { return processes(store->store->processesAt(at_ms, tolerance_ms), result); });
}

extern "C" NksResult __cdecl nks_history_store_query_top_processes(NksHistoryStore* store, int64_t from_ms, int64_t to_ms,
    uint32_t metric, uint32_t order, uint32_t limit, NksHistoryStoreResult** result) noexcept
{
    if (!result) return invalid();
    *result = nullptr;
    if (!store || metric == 0 || metric > 0xffff || order > NKS_HISTORY_ORDER_MAXIMUM) return invalid();
    return guarded([&] {
        return processes(store->store->topProcesses(from_ms, to_ms, static_cast<std::uint16_t>(metric), static_cast<ProcessOrder>(order), limit), result);
    });
}

extern "C" NksResult __cdecl nks_history_store_result_get_series(const NksHistoryStoreResult* result, uint32_t data_size,
    NksHistorySeriesView* view) noexcept
{
    if (!result || !view) return invalid();
    if (data_size != sizeof(NksHistorySeriesView)) return NKS_ABI_MISMATCH;
    *view = {result->series.data(), static_cast<std::uint32_t>(result->series.size()), 0};
    return NKS_OK;
}

extern "C" NksResult __cdecl nks_history_store_result_get_processes(const NksHistoryStoreResult* result, uint32_t data_size,
    NksHistoryProcessView* view) noexcept
{
    if (!result || !view) return invalid();
    if (data_size != sizeof(NksHistoryProcessView)) return NKS_ABI_MISMATCH;
    const auto& data = result->processData;
    *view = {data.startMs, data.endMs, data.frames, data.truncated ? 1u : 0u, data.metrics.data(),
        static_cast<std::uint32_t>(data.metrics.size()), static_cast<std::uint32_t>(result->processes.size()), result->processes.data()};
    return NKS_OK;
}

extern "C" void __cdecl nks_history_store_result_release(NksHistoryStoreResult* result) noexcept
{
    delete result;
}

extern "C" NksResult __cdecl nks_history_store_read_gaps(NksHistoryStore* store, int64_t from_ms, int64_t to_ms, int64_t minimum_ms,
    uint32_t item_size, NksHistoryGap* items, uint32_t capacity, uint32_t* count, uint32_t* truncated) noexcept
{
    if (count) *count = 0;
    if (truncated) *truncated = 0;
    if (!store || !items || !count || capacity == 0) return invalid();
    if (item_size != sizeof(NksHistoryGap)) return NKS_ABI_MISMATCH;
    return guarded([&] {
        bool cut = false;
        const auto gaps = store->store->gaps(from_ms, to_ms, minimum_ms, std::min<std::size_t>(capacity, NKS_HISTORY_STORE_MAX_GAPS), &cut);
        for (std::size_t i = 0; i < gaps.size(); ++i)
            items[i] = {gaps[i].startMs, gaps[i].endMs, gaps[i].sleptMs, static_cast<std::uint32_t>(gaps[i].reason), gaps[i].flags};
        *count = static_cast<std::uint32_t>(gaps.size());
        if (truncated) *truncated = cut ? 1u : 0u;
        return NKS_OK;
    });
}

extern "C" NksResult __cdecl nks_history_store_delete_all(NksHistoryStore* store, uint32_t data_size, NksHistoryDeleteResult* result) noexcept
{
    if (!store || !result) return invalid();
    if (data_size != sizeof(NksHistoryDeleteResult)) return NKS_ABI_MISMATCH;
    return guarded([&] { return deleted(store->store->deleteAll(), result); });
}

extern "C" NksResult __cdecl nks_history_store_delete_before(NksHistoryStore* store, uint32_t day, uint32_t data_size,
    NksHistoryDeleteResult* result) noexcept
{
    if (!store || !result) return invalid();
    if (data_size != sizeof(NksHistoryDeleteResult)) return NKS_ABI_MISMATCH;
    return guarded([&] { return deleted(store->store->deleteBefore(day), result); });
}
