#pragma once

#include "history_stream.hpp"
#include <array>
#include <chrono>
#include <functional>
#include <memory>
#include <optional>
#include <span>
#include <stdexcept>
#include <string>
#include <string_view>
#include <vector>

/// Persistent history: resource series and selected processes kept on disk across runs of the application.
///
/// FILES
///   <directory>\nkh-YYYYMMDD.dat   one file per UTC day; a day never has more than this one file
///   <directory>\nkh-YYYYMMDD.tmp   exists only while that day is being merged down; leftovers are removed
///   <directory>\writer.lock        empty; held open by the one process that writes
///   Everything else in the directory is ignored: never opened, never deleted.
///
/// FILE FORMAT (little-endian, version 1)
///   header, 64 bytes:
///     0  magic "NKSHIST\x1a"       8  u16 version        10 u16 header size (64)
///     12 u32 flags (1 = merged)    16 u32 day YYYYMMDD   20 u32 nominal frame seconds (5, 60 when merged)
///     24 u8 process metric count n 25 3 zero bytes       28 u16[16] process metric ids, n used
///     60 u32 CRC-32C of bytes 0..59
///   then records until the end of the file, append only:
///     u32 type | payload length << 8     (length <= 128 KiB)
///     u32 CRC-32C of those four bytes followed by the payload
///     payload
///   record types:
///     1 session   u64 id, u64 boot low, u64 boot high, i64 wall ms, u64 uptime ms, u64 awake ms
///                 Written by a writer before its first frame in a file. Frames belong to the last session before them.
///     2 series    u16 index (sequential from 0), u8 channel, u8 zero, u32 group, u32 index,
///                 u16 resource length, u16 detail length, u16 name length, then the three UTF-16 strings.
///                 The identity is the one HistoryStream uses: channel, group, index, resource id, detail id.
///     3 string    u32 index (sequential), UTF-16 process name (at most 260 units)
///     4 process   u32 index (sequential), u32 string index, u64 boot low, u64 boot high, u32 pid,
///                 u8 generation kind, 3 zero bytes, u64 generation: the lifetime key of the product
///     5 frame     i64 start ms (UTC, multiple of 5000), u32 duration ms, u32 offset of the first sample from start,
///                 u64 uptime ms, u64 awake ms (both read with the first sample), u16 nominal sample count,
///                 u16 series count, u16 process count, u16 process submissions, u16 series bytes, u16 zero,
///                 series stream (series bytes long, covers series 0..count-1), process entries.
///       series stream, one tag byte per series or run:
///         bits 0-2 state: 0 valid, otherwise the SampleState value and bits 3-7 hold run length - 1
///         valid: bits 3-4 average kind (0 zero, 1 u16 hundredths, 2 float32, 3 run of zero series with bits 5-7 = run - 2)
///                bits 5-6 maximum kind (0 same as average, 1 u16 hundredths, 2 float32), bit 7 explicit sample count
///                followed by [varint count] [average] [maximum]
///       process entry: varint process index, varint samples, one nibble per metric of the header (low nibble first,
///         bits 0-1 average kind 0 unavailable / 1 zero / 2 u16 hundredths / 3 float32, bits 2-3 maximum kind as above),
///         then the values in metric order.
///   Definitions precede every frame that uses them and are stored once per file. Values between 0 and 655.35 are
///   stored in hundredths, everything else as float32.
///
/// SEEKING
///   Frames are variable in size, because series appear during a day and the process list changes every frame; fixed
///   frames would have to reserve the worst case (about 45 KiB) for content that averages under 2 KiB. A reader instead
///   validates a file once in 256 KiB blocks and keeps a sparse index in memory (one entry per 64 frames with the time
///   range it covers), then extends it when the file has grown. No structure on disk repeats what the records say, so
///   there is nothing that can disagree with them, and the rule "everything before the first bad record is valid"
///   holds for every query. The cost is one sequential pass per file and reader.
///
/// FAILED READS
///   A read that Windows fails is not the end of a file and not a bad record. The writer leaves such a day file as it
///   is, reports the error in its state and returns to the file after its pause, as after a failed write. A merge is
///   dropped with the day unchanged and starts again at the next pass. A query changes nothing on disk: it answers
///   from what it could read, keeps no trace of the failure and reads the rest again the next time.
///
/// TIME
///   A frame covers [start, start + duration) on the UTC wall clock and carries two monotonic clocks read with its
///   first sample: uptime counts through sleep, awake does not. From two neighbouring frames classifyGap() tells whether
///   the machine slept, was off or restarted, the application was not running, or only the wall clock was set.
///   A wall clock that jumps closes the frame in progress and continues in the frame, and file, of the new time.
///
/// TRUST (the directory is in the user's profile; an elevated instance must not be led elsewhere through it)
///   - The directory is opened component by component. In an elevated process no component may be a link or junction;
///     in a standard process only the directory itself is checked, as nothing can be gained there. The folders above it
///     are asked only for the right to pass through and to read their attributes, the directory itself also for
///     listing. The handle stays open without delete sharing, and every file is opened relative to it by its leaf
///     name, so the path is never resolved again.
///   - Files are opened without following links and must be regular files with exactly one hard link. An existing file
///     is never truncated or replaced before that has been checked.
///   - Only names of the three forms above are opened or deleted.
///   - Every length, count, index and size read from a file is checked against the limits in history_store_format.hpp
///     before use. A reader works in bounded blocks and stops at the first record that fails a check.
///   - A file with a newer format version is left alone: not read, not appended to, not merged.
namespace nks::history {

inline constexpr std::uint32_t frameMilliseconds = 5000;
inline constexpr std::uint32_t mergedFrameMilliseconds = 60000;
inline constexpr std::size_t maximumSeries = HistoryStream::maximumSeries;
inline constexpr std::size_t maximumProcessMetrics = 16;
/// Distinct processes accepted into one frame; the rest are counted in Status::processesDropped.
inline constexpr std::size_t maximumFrameProcesses = 128;
/// Closed frames waiting for the writer; further frames are counted in Status::framesDropped.
inline constexpr std::size_t maximumQueuedFrames = 64;
inline constexpr std::size_t maximumBuckets = 65536;
/// Buckets of all series of one readSeries call over several series.
inline constexpr std::size_t maximumSetBuckets = 1u << 20;
inline constexpr std::size_t maximumRankedProcesses = 4096;
inline constexpr std::int64_t maximumRangeMilliseconds = 3660ll * 86'400'000;

struct Clocks {
    std::int64_t wallMs{};       ///< UTC, milliseconds since 1970
    std::uint64_t uptimeMs{};    ///< monotonic, counts through sleep
    std::uint64_t awakeMs{};     ///< monotonic, stops during sleep
};
using ClockSource = std::function<Clocks()>;
Clocks systemClocks() noexcept;

enum class ErrorKind { io, untrusted, unsupported, invalidArgument, busy };

class StoreError : public std::runtime_error {
public:
    StoreError(ErrorKind kind, std::uint32_t windows, const char* message) : std::runtime_error(message), kind(kind), windows(windows) {}
    ErrorKind kind;
    std::uint32_t windows;
};

struct Settings {
    bool enabled{};
    std::uint32_t retentionDays{30};
    std::uint64_t retentionBytes{2ull << 30};
    /// Days older than this many days are reduced to one frame per minute; 0 keeps full resolution.
    std::uint32_t mergeAfterDays{7};
    /// Metric ids of ProcessSample::values, in order. A day file keeps the set it was created with.
    std::vector<std::uint16_t> processMetrics;
};

enum class AncestorPolicy { automatic, strict, relaxed };

struct OpenOptions {
    std::wstring directory;
    bool create{};
    /// false: no thread is started and the caller drives pump() and maintain().
    bool background{true};
    ClockSource clock;
    AncestorPolicy ancestors{AncestorPolicy::automatic};
    std::optional<BootIdentifier> boot;
};

struct SeriesKey {
    HistoryChannel channel{};
    std::uint32_t group{}, index{};
    std::wstring resourceId, detailId;
    bool operator==(const SeriesKey&) const = default;
};
struct SeriesInfo { SeriesKey key; std::wstring name; };

struct SeriesSample {
    HistoryChannel channel{};
    std::uint32_t group{}, index{};
    std::wstring_view resourceId, detailId, name;
    Metric<double> metric;
};

struct ProcessSample {
    ProcessIdentity identity;
    std::wstring_view name;
    std::uint32_t validMask{};
    std::array<double, maximumProcessMetrics> values{};
};

enum class WriterState : std::uint32_t { off, running, failed, otherProcess, refused };

struct Status {
    WriterState state{WriterState::off};
    std::uint32_t lastError{};
    std::int64_t retryInMs{};
    std::uint64_t framesWritten{}, framesDropped{}, processesDropped{}, seriesDropped{}, bytesWritten{}, flushes{};
    std::uint32_t queuedFrames{}, daysMerged{}, daysDeleted{};
    std::int64_t lastWriteMs{};
    bool otherWriterActive{};
};

struct DayInfo {
    std::uint32_t day{};
    std::uint64_t bytes{};
    std::uint32_t frameSeconds{};
    bool merged{}, readable{};
};

struct Info {
    std::int64_t firstMs{}, lastMs{};
    std::uint32_t days{}, firstDay{}, lastDay{}, mergedDays{}, unreadableDays{};
    std::uint64_t bytes{};
};

enum class BucketState : std::uint32_t { valid, noData, unavailable };

struct Bucket {
    /// minimum is the lowest frame average in the bucket, maximum the highest sample; both and average hold only when valid.
    double minimum{}, maximum{}, average{};
    BucketState state{BucketState::noData};
    SampleState sampleState{SampleState::gap};
    std::uint32_t coveragePermille{};
};

struct ProcessEntry {
    ProcessIdentity identity;
    std::wstring name;
    std::uint64_t presenceMs{};
    std::uint32_t samples{}, validMask{};
    std::array<double, maximumProcessMetrics> average{}, maximum{};
};

struct ProcessResult {
    bool found{}, truncated{};
    std::int64_t startMs{}, endMs{};
    std::uint32_t frames{};
    std::vector<std::uint16_t> metrics;
    std::vector<ProcessEntry> processes;
};

enum class ProcessOrder : std::uint32_t { total, average, maximum };

enum class GapReason : std::uint32_t { unknown, sleep, powerOff, notRunning, notRecorded, clockChange, noHistory };
inline constexpr std::uint32_t gapClockChanged = 1, gapSlept = 2;

struct Gap {
    std::int64_t startMs{}, endMs{};
    GapReason reason{GapReason::unknown};
    std::uint32_t flags{};
    std::uint64_t sleptMs{};
};

struct FrameClocks {
    std::int64_t wallMs{};
    std::uint64_t uptimeMs{}, awakeMs{};
    std::uint64_t session{};
    BootIdentifier boot;
};

/// Explains the time between two frames from their clocks; startMs and endMs of the result are left zero.
Gap classifyGap(const FrameClocks& before, const FrameClocks& after) noexcept;

struct DeleteResult {
    std::uint32_t deletedFiles{}, failedFiles{};
    std::uint64_t deletedBytes{};
};

class HistoryStore {
public:
    /// Throws StoreError; with create == false a missing directory is ErrorKind::io with ERROR_PATH_NOT_FOUND.
    static std::shared_ptr<HistoryStore> open(OpenOptions options);
    ~HistoryStore();
    HistoryStore(const HistoryStore&) = delete;
    HistoryStore& operator=(const HistoryStore&) = delete;

    void configure(const Settings& settings);

    /// Sampling side: these never touch the disk and never throw. They do nothing while the store does not record.
    void append(const ProcessSnapshot& snapshot) noexcept;
    void append(const ResourceSnapshot& snapshot) noexcept;
    void submitSeries(std::span<const SeriesSample> samples) noexcept;
    /// coveredMs is the time before this call that the rates of the samples were measured over. The samples go to the
    /// frame that holds the middle of it, the one before the present frame at the earliest; 0 means the present one.
    void submitProcesses(std::span<const ProcessSample> processes, std::uint32_t coveredMs = 0) noexcept;

    /// Closes the frame in progress, writes everything queued and flushes the file. May block on the disk.
    bool flush(std::chrono::milliseconds timeout);
    /// Manual mode: one round of the writer (queued frames, due flush).
    void pump();
    /// Manual mode: retention and merging. Runs at most the given number of steps; true when the pass has finished.
    bool maintain(std::size_t steps = static_cast<std::size_t>(-1));

    Status status();
    Info info();
    std::vector<DayInfo> days();
    std::vector<SeriesInfo> series(std::int64_t fromMs, std::int64_t toMs);
    void readSeries(const SeriesKey& key, std::int64_t fromMs, std::int64_t toMs, std::span<Bucket> buckets);
    /// Several series over one range in a single pass over the files: buckets holds one row per key, all of the same
    /// length, in the order of the keys. A key that repeats gets the same row again.
    void readSeries(std::span<const SeriesKey> keys, std::int64_t fromMs, std::int64_t toMs, std::span<Bucket> buckets);
    /// The newest frame with a process list that starts at or before atMs and ends no more than toleranceMs before it.
    ProcessResult processesAt(std::int64_t atMs, std::int64_t toleranceMs);
    ProcessResult topProcesses(std::int64_t fromMs, std::int64_t toMs, std::uint16_t metric, ProcessOrder order, std::size_t limit);
    /// Stretches without frames of at least minimumMs. A missing single frame is bridged and never reported.
    std::vector<Gap> gaps(std::int64_t fromMs, std::int64_t toMs, std::int64_t minimumMs, std::size_t limit, bool* truncated = nullptr);
    DeleteResult deleteAll();
    /// Deletes the days before the given day (YYYYMMDD).
    DeleteResult deleteBefore(std::uint32_t day);

    struct Implementation;

private:
    HistoryStore() = default;
    std::unique_ptr<Implementation> state;
};

}
