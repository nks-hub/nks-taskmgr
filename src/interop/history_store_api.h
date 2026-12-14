#pragma once
#include "monitor_api.h"

#ifdef __cplusplus
#define NKS_HISTORY_STORE_NOEXCEPT noexcept
extern "C" {
#else
#define NKS_HISTORY_STORE_NOEXCEPT
#endif

// Persistent history: resource series and selected processes kept on disk across runs, in one directory.
//
// One handle writes (the first that is configured with enabled != 0 and gets the writer's lock); any number of handles,
// in this or another process, read at the same time. A handle that does not write needs no configuration.
// Every instant is UTC in milliseconds since 1970; a day is a number YYYYMMDD of the UTC calendar.
// Data is kept in frames of 5 seconds, each holding the average and the maximum of the samples that fell into it;
// days older than merge_after_days are reduced to frames of 60 seconds.
// All functions may be called from any thread. Reading functions block on the disk: call them off the UI thread.
// The submit functions and nks_monitor_set_history_store never touch the disk.
#define NKS_HISTORY_STORE_ABI_VERSION 1u
#define NKS_HISTORY_STORE_FRAME_MS 5000u
#define NKS_HISTORY_STORE_MERGED_FRAME_MS 60000u
#define NKS_HISTORY_STORE_DEFAULT_RETENTION_DAYS 30u
#define NKS_HISTORY_STORE_DEFAULT_RETENTION_BYTES 2147483648ull
#define NKS_HISTORY_STORE_DEFAULT_MERGE_AFTER_DAYS 7u
#define NKS_HISTORY_STORE_MAX_PROCESS_METRICS 16u
// Distinct processes kept per frame; further ones are counted in processes_dropped.
#define NKS_HISTORY_STORE_MAX_FRAME_PROCESSES 128u
#define NKS_HISTORY_STORE_MAX_BUCKETS 65536u
// Series of one nks_history_store_read_series_set call, and the buckets of all of them together.
#define NKS_HISTORY_STORE_MAX_SET_SERIES 512u
#define NKS_HISTORY_STORE_MAX_SET_BUCKETS 1048576u
#define NKS_HISTORY_STORE_MAX_RANKED_PROCESSES 4096u
#define NKS_HISTORY_STORE_MAX_GAPS 4096u
#define NKS_HISTORY_STORE_MAX_DAYS 4096u

typedef struct NksHistoryStore NksHistoryStore;
typedef struct NksHistoryStoreResult NksHistoryStoreResult;

typedef enum NksHistoryStoreOpenFlag {
    // Create the directory, and missing folders above it, when it does not exist.
    NKS_HISTORY_STORE_CREATE = 1
} NksHistoryStoreOpenFlag;

typedef enum NksHistoryStoreErrorKind {
    NKS_HISTORY_STORE_ERROR_NONE = 0,
    // The disk or the file system refused; windows_error tells why.
    NKS_HISTORY_STORE_ERROR_IO = 1,
    // The directory or a file is a link, a junction, has more than one hard link or is not a regular file.
    NKS_HISTORY_STORE_ERROR_UNTRUSTED = 2,
    // Written by a newer version of the format.
    NKS_HISTORY_STORE_ERROR_UNSUPPORTED = 3,
    NKS_HISTORY_STORE_ERROR_INVALID_ARGUMENT = 4,
    // In use by another program in a way that excludes the operation.
    NKS_HISTORY_STORE_ERROR_BUSY = 5
} NksHistoryStoreErrorKind;

typedef enum NksHistoryWriterState {
    // This handle does not write: not configured, or configured with enabled == 0.
    NKS_HISTORY_WRITER_OFF = 0,
    NKS_HISTORY_WRITER_RUNNING = 1,
    // A write failed. Frames are dropped and counted until the retry in retry_in_ms; last_error holds the Windows error.
    NKS_HISTORY_WRITER_FAILED = 2,
    // Another handle, usually another instance of the application, is the writer. This one keeps asking twice a minute.
    NKS_HISTORY_WRITER_OTHER_PROCESS = 3,
    // A file of the store is not a regular file of its own (see NKS_HISTORY_STORE_ERROR_UNTRUSTED). Retried like FAILED.
    NKS_HISTORY_WRITER_REFUSED = 4
} NksHistoryWriterState;

typedef enum NksHistoryBucketState {
    NKS_HISTORY_BUCKET_VALID = 0,
    // Nothing was recorded in the bucket: draw a gap, never a zero.
    NKS_HISTORY_BUCKET_NO_DATA = 1,
    // The recorder ran but the source had no value; sample_state holds the NksSampleState it reported.
    NKS_HISTORY_BUCKET_UNAVAILABLE = 2
} NksHistoryBucketState;

typedef enum NksHistoryGapReason {
    NKS_HISTORY_GAP_UNKNOWN = 0,
    // The computer slept or hibernated; slept_ms is the time asleep.
    NKS_HISTORY_GAP_SLEEP = 1,
    // The computer was off or restarted.
    NKS_HISTORY_GAP_POWER_OFF = 2,
    // The computer ran, the application did not.
    NKS_HISTORY_GAP_NOT_RUNNING = 3,
    // The application ran and did not record: recording was off, or writing failed.
    NKS_HISTORY_GAP_NOT_RECORDED = 4,
    // The clock was set forward; no time actually passed without recording.
    NKS_HISTORY_GAP_CLOCK_CHANGE = 5,
    // Before the first or after the last frame of the store.
    NKS_HISTORY_GAP_NO_HISTORY = 6
} NksHistoryGapReason;

typedef enum NksHistoryGapFlag {
    // The wall clock moved by a different amount than the monotonic clock.
    NKS_HISTORY_GAP_CLOCK_CHANGED = 1,
    // The computer slept for at least a second during the gap, whatever its main reason.
    NKS_HISTORY_GAP_SLEPT = 2
} NksHistoryGapFlag;

typedef enum NksHistoryProcessOrder {
    // Average multiplied by the time present: the total over the range (processor time, bytes transferred).
    NKS_HISTORY_ORDER_TOTAL = 0,
    // Average over the time the process was present.
    NKS_HISTORY_ORDER_AVERAGE = 1,
    // Highest single sample.
    NKS_HISTORY_ORDER_MAXIMUM = 2
} NksHistoryProcessOrder;

// Identifiers of process metrics. The store keeps them as numbers; these are the meanings every writer agrees on.
// Values up to 655.35 are kept to two decimals, larger and negative ones with single precision.
typedef enum NksHistoryProcessMetric {
    NKS_HISTORY_PROCESS_CPU_PERCENT = 1,
    NKS_HISTORY_PROCESS_WORKING_SET_BYTES = 2,
    NKS_HISTORY_PROCESS_PRIVATE_BYTES = 3,
    NKS_HISTORY_PROCESS_READ_BYTES_PER_SECOND = 4,
    NKS_HISTORY_PROCESS_WRITE_BYTES_PER_SECOND = 5,
    NKS_HISTORY_PROCESS_NETWORK_BYTES_PER_SECOND = 6,
    NKS_HISTORY_PROCESS_GPU_PERCENT = 7
} NksHistoryProcessMetric;

#pragma pack(push, 8)
typedef struct NksHistoryStoreError {
    uint32_t kind;            // NksHistoryStoreErrorKind
    uint32_t windows_error;
} NksHistoryStoreError;

typedef struct NksHistoryStoreConfig {
    uint32_t enabled;         // 0 stops writing and releases the writer's lock
    uint32_t retention_days;  // 1..3660; older days are deleted, today never
    uint64_t retention_bytes; // at least 1 MiB; the oldest days are deleted while the store is larger, today never
    uint32_t merge_after_days; // 0 keeps full resolution; otherwise 1..3660
    // Metrics of NksHistoryProcessSample::values, in order: distinct, not zero. A day file keeps the set it was created
    // with; a changed set takes full effect in the next day's file.
    uint32_t process_metric_count;
    uint16_t process_metrics[NKS_HISTORY_STORE_MAX_PROCESS_METRICS];
} NksHistoryStoreConfig;

typedef struct NksHistoryStoreStatus {
    uint32_t state;           // NksHistoryWriterState
    uint32_t last_error;      // Windows error of the last failure, 0 when running
    int64_t retry_in_ms;      // time to the next attempt in FAILED, REFUSED and OTHER_PROCESS
    uint64_t frames_written, frames_dropped, processes_dropped, series_dropped, bytes_written, flushes;
    uint32_t queued_frames, days_merged, days_deleted;
    uint32_t other_writer_active; // for a handle that does not write: another handle holds the writer's lock now
    int64_t last_write_ms;
} NksHistoryStoreStatus;

typedef struct NksHistoryStoreInfo {
    int64_t first_ms, last_ms; // start of the oldest and end of the newest frame; both 0 when there is none
    uint64_t bytes;
    uint32_t days, first_day, last_day, merged_days;
    uint32_t unreadable_days; // damaged at the start, of a newer format, or not regular files
    uint32_t reserved;
} NksHistoryStoreInfo;

typedef struct NksHistoryDay {
    uint32_t day, frame_seconds; // 5, 60 once merged, 0 when unreadable
    uint64_t bytes;
    uint32_t merged, readable;
} NksHistoryDay;

// The identity of a series is the one of NksHistoryDefinition: channel, group, index, resource_id, detail_id.
typedef struct NksHistorySeriesKey {
    uint32_t channel, group, index, reserved;
    NksString16 resource_id, detail_id;
} NksHistorySeriesKey;

typedef struct NksHistorySeriesInfo {
    uint32_t channel, group, index, reserved;
    NksString16 resource_id, detail_id, name;
} NksHistorySeriesInfo;

typedef struct NksHistorySeriesView {
    const NksHistorySeriesInfo* series;
    uint32_t count, reserved;
} NksHistorySeriesView;

typedef struct NksHistorySeriesSample {
    uint32_t channel, group, index, reserved;
    NksString16 resource_id, detail_id, name; // each at most 1024 units
    NksMetric metric;                         // a state other than NKS_SAMPLE_VALID records that the source had no value
} NksHistorySeriesSample;

typedef struct NksHistoryBucket {
    // minimum is the lowest 5-second (or 60-second) average in the bucket, maximum the highest single sample,
    // average is weighted by time. All three hold only in a VALID bucket.
    double minimum, maximum, average;
    uint32_t state;             // NksHistoryBucketState
    uint32_t sample_state;      // NksSampleState, meaningful in an UNAVAILABLE bucket
    // Share of the bucket covered by samples, 0..1000. A VALID bucket with 0 lies in a single missing frame and holds
    // the mean of its neighbours, so that one lost frame does not break a line.
    uint32_t coverage_permille;
    uint32_t reserved;
} NksHistoryBucket;

// The lifetime key of a process: boot identifier, PID and generation, as in NksProcessIdentityData.
typedef struct NksHistoryProcessSample {
    uint64_t boot_low, boot_high;
    uint32_t pid, generation_kind;
    uint64_t generation;
    NksString16 name;           // cut to 260 units
    uint32_t valid_mask;        // bit i set: values[i] holds the metric process_metrics[i] of the configuration
    uint32_t reserved;
    double values[NKS_HISTORY_STORE_MAX_PROCESS_METRICS];
} NksHistoryProcessSample;

typedef struct NksHistoryProcessEntry {
    uint64_t boot_low, boot_high;
    uint32_t pid, generation_kind;
    uint64_t generation;
    NksString16 name;
    uint64_t presence_ms;       // time the process was among the submitted ones
    uint32_t samples;
    uint32_t valid_mask;        // bit i set: average[i] and maximum[i] hold the metric metrics[i] of the view
    double average[NKS_HISTORY_STORE_MAX_PROCESS_METRICS], maximum[NKS_HISTORY_STORE_MAX_PROCESS_METRICS];
} NksHistoryProcessEntry;

typedef struct NksHistoryProcessView {
    int64_t start_ms, end_ms;   // the frame found, or the range asked for
    uint32_t frames;            // frames with a process list that contributed
    uint32_t truncated;         // more distinct processes in the range than the query holds; the ranking is incomplete
    const uint16_t* metrics;
    uint32_t metric_count, process_count;
    const NksHistoryProcessEntry* processes;
} NksHistoryProcessView;

typedef struct NksHistoryGap {
    int64_t start_ms, end_ms;
    uint64_t slept_ms;
    uint32_t reason;            // NksHistoryGapReason
    uint32_t flags;             // NksHistoryGapFlag
} NksHistoryGap;

typedef struct NksHistoryDeleteResult {
    uint32_t deleted_files, failed_files;
    uint64_t deleted_bytes;
} NksHistoryDeleteResult;
#pragma pack(pop)

// Result codes of every function below: NKS_INVALID_ARGUMENT for a null pointer or a value out of range,
// NKS_ABI_MISMATCH for a structure size this library does not know, NKS_OUT_OF_MEMORY, and NKS_FAILED for everything
// the disk or the trust checks refuse. After NKS_FAILED or NKS_INVALID_ARGUMENT this returns the cause of the last such
// result on the calling thread; kind is NONE when there is nothing to tell.
NKS_MONITOR_API NksResult __cdecl nks_history_store_last_error(uint32_t data_size, NksHistoryStoreError* result) NKS_HISTORY_STORE_NOEXCEPT;

// Opens the store in a directory given as an absolute path on a local drive (X:\...; no UNC, no \\?\ prefix,
// no relative parts). Without NKS_HISTORY_STORE_CREATE a missing directory fails with ERROR_PATH_NOT_FOUND.
// The directory itself must not be a link or junction; in an elevated process no folder above it may be one either.
// The handle keeps the directory open, so that it cannot be renamed or replaced while in use.
// Opening does not write and does not record; see nks_history_store_configure.
NKS_MONITOR_API NksResult __cdecl nks_history_store_open(uint32_t abi_version, const wchar_t* directory, uint32_t directory_length,
    uint32_t flags, NksHistoryStore** result) NKS_HISTORY_STORE_NOEXCEPT;
// Writes the frame in progress and what is queued, then releases the handle. A store attached to a monitor stays alive,
// and keeps recording, until it is detached or the monitor is destroyed.
NKS_MONITOR_API void __cdecl nks_history_store_close(NksHistoryStore* store) NKS_HISTORY_STORE_NOEXCEPT;

// Applies the settings. With enabled != 0 the handle becomes the writer if no other handle is: it starts its writer
// thread, records what is submitted, deletes days past the limits and merges old days in the background.
// With enabled == 0 it stops recording and releases the writer's lock; reading stays possible.
// May be called again at any time; limits take effect at the next maintenance pass, which this call requests.
NKS_MONITOR_API NksResult __cdecl nks_history_store_configure(NksHistoryStore* store, uint32_t data_size,
    const NksHistoryStoreConfig* config) NKS_HISTORY_STORE_NOEXCEPT;

// Feeds the store from the monitor's own sampling threads with the series of nks_monitor_read_history (system CPU and
// kernel share, memory in use, page file, every logical processor, and per device the channels of its kind).
// A null store detaches. One store per monitor; setting another replaces it.
NKS_MONITOR_API NksResult __cdecl nks_monitor_set_history_store(NksMonitor* monitor, NksHistoryStore* store) NKS_HISTORY_STORE_NOEXCEPT;

// Adds one sample of each given process to the frame in progress. Call it once per refresh with the processes worth
// keeping (the caller ranks them); a call with count 0 still counts as a refresh, which is what presence is measured
// against. Does nothing, and returns NKS_OK, while the handle does not record. covered_ms is the time before the call
// that the rates were measured over: the samples belong to the frame that holds the middle of it. 0 is the present frame.
NKS_MONITOR_API NksResult __cdecl nks_history_store_submit_processes(NksHistoryStore* store, uint32_t item_size,
    const NksHistoryProcessSample* items, uint32_t count, uint32_t covered_ms) NKS_HISTORY_STORE_NOEXCEPT;
// Adds samples of series that the monitor does not produce. At most 512 distinct series are kept per handle.
NKS_MONITOR_API NksResult __cdecl nks_history_store_submit_series(NksHistoryStore* store, uint32_t item_size,
    const NksHistorySeriesSample* items, uint32_t count) NKS_HISTORY_STORE_NOEXCEPT;

// Closes the frame in progress, writes everything queued and flushes the file to the disk. NKS_OK when that is done
// (or the handle does not write), NKS_NO_DATA when the time ran out or the writer is not writing; see the status.
// Without this the writer flushes once a minute and when the store is closed.
NKS_MONITOR_API NksResult __cdecl nks_history_store_flush(NksHistoryStore* store, uint32_t timeout_ms) NKS_HISTORY_STORE_NOEXCEPT;

NKS_MONITOR_API NksResult __cdecl nks_history_store_get_status(NksHistoryStore* store, uint32_t data_size,
    NksHistoryStoreStatus* result) NKS_HISTORY_STORE_NOEXCEPT;
// What the directory holds: time range, number of days, size.
NKS_MONITOR_API NksResult __cdecl nks_history_store_get_info(NksHistoryStore* store, uint32_t data_size,
    NksHistoryStoreInfo* result) NKS_HISTORY_STORE_NOEXCEPT;
// Days, oldest first. count receives the number of days there are; at most capacity of them are written.
NKS_MONITOR_API NksResult __cdecl nks_history_store_list_days(NksHistoryStore* store, uint32_t item_size, NksHistoryDay* items,
    uint32_t capacity, uint32_t* count) NKS_HISTORY_STORE_NOEXCEPT;

// Series recorded on the days that the range touches. Read the list with nks_history_store_result_get_series.
NKS_MONITOR_API NksResult __cdecl nks_history_store_query_series(NksHistoryStore* store, int64_t from_ms, int64_t to_ms,
    NksHistoryStoreResult** result) NKS_HISTORY_STORE_NOEXCEPT;
// One series over [from_ms, to_ms) reduced to bucket_count equal buckets (1..65536, none shorter than a millisecond).
// The range may be up to 3660 days. Time without frames gives NO_DATA buckets, not zeros.
NKS_MONITOR_API NksResult __cdecl nks_history_store_read_series(NksHistoryStore* store, uint32_t key_size, const NksHistorySeriesKey* key,
    int64_t from_ms, int64_t to_ms, uint32_t bucket_size, NksHistoryBucket* buckets, uint32_t bucket_count) NKS_HISTORY_STORE_NOEXCEPT;
// key_count series (1..512) over the same range in one pass over the files, each reduced as above. buckets receives
// key_count rows of bucket_count buckets, the row of keys[i] at i * bucket_count; all rows together hold at most
// 1048576 buckets. A series that was not recorded gives a row of NO_DATA; a key that repeats gets the same row again.
// The pass costs about as much as reading one series, so a page of graphs reads its series with one call.
NKS_MONITOR_API NksResult __cdecl nks_history_store_read_series_set(NksHistoryStore* store, uint32_t key_size, const NksHistorySeriesKey* keys,
    uint32_t key_count, int64_t from_ms, int64_t to_ms, uint32_t bucket_size, NksHistoryBucket* buckets, uint32_t bucket_count) NKS_HISTORY_STORE_NOEXCEPT;

// The processes of the newest frame that starts at or before at_ms and ends no more than tolerance_ms before it.
// NKS_NO_DATA, and a null result, when there is no such frame.
NKS_MONITOR_API NksResult __cdecl nks_history_store_query_processes_at(NksHistoryStore* store, int64_t at_ms, int64_t tolerance_ms,
    NksHistoryStoreResult** result) NKS_HISTORY_STORE_NOEXCEPT;
// The processes of [from_ms, to_ms) ranked by one metric (an NksHistoryProcessMetric or another configured number),
// at most limit of them (1..4096), each with the average and the maximum of every metric recorded in the range.
// NKS_NO_DATA, and a null result, when no frame in the range has a process list.
NKS_MONITOR_API NksResult __cdecl nks_history_store_query_top_processes(NksHistoryStore* store, int64_t from_ms, int64_t to_ms,
    uint32_t metric, uint32_t order, uint32_t limit, NksHistoryStoreResult** result) NKS_HISTORY_STORE_NOEXCEPT;

// Views stay valid until the result is released. A result holds either series or processes; the other view is empty.
NKS_MONITOR_API NksResult __cdecl nks_history_store_result_get_series(const NksHistoryStoreResult* result, uint32_t data_size,
    NksHistorySeriesView* view) NKS_HISTORY_STORE_NOEXCEPT;
NKS_MONITOR_API NksResult __cdecl nks_history_store_result_get_processes(const NksHistoryStoreResult* result, uint32_t data_size,
    NksHistoryProcessView* view) NKS_HISTORY_STORE_NOEXCEPT;
NKS_MONITOR_API void __cdecl nks_history_store_result_release(NksHistoryStoreResult* result) NKS_HISTORY_STORE_NOEXCEPT;

// Stretches of [from_ms, to_ms) without frames that last at least minimum_ms, oldest first, each with its reason.
// A single missing frame is never reported. count receives the number written (at most capacity and 4096);
// truncated is set when there were more.
NKS_MONITOR_API NksResult __cdecl nks_history_store_read_gaps(NksHistoryStore* store, int64_t from_ms, int64_t to_ms, int64_t minimum_ms,
    uint32_t item_size, NksHistoryGap* items, uint32_t capacity, uint32_t* count, uint32_t* truncated) NKS_HISTORY_STORE_NOEXCEPT;

// Deletes every day file. Only files the store itself names are touched; a writer continues in a new file.
// Works from any handle; a file that another process holds open without delete sharing is counted in failed_files.
NKS_MONITOR_API NksResult __cdecl nks_history_store_delete_all(NksHistoryStore* store, uint32_t data_size,
    NksHistoryDeleteResult* result) NKS_HISTORY_STORE_NOEXCEPT;
// Deletes the days before the given day (YYYYMMDD); that day and later ones stay.
NKS_MONITOR_API NksResult __cdecl nks_history_store_delete_before(NksHistoryStore* store, uint32_t day, uint32_t data_size,
    NksHistoryDeleteResult* result) NKS_HISTORY_STORE_NOEXCEPT;

#ifdef __cplusplus
}
#endif
#undef NKS_HISTORY_STORE_NOEXCEPT
