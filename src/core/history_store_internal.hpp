#pragma once

#include "history_store_files.hpp"
#include <atomic>
#include <condition_variable>
#include <deque>
#include <thread>
#include <unordered_map>
#include <unordered_set>

namespace nks::history {

inline constexpr std::uint16_t noSlot = 0xffff;
inline constexpr std::uint32_t noIndex = 0xffffffff;

struct SeriesKeyView {
    HistoryChannel channel{};
    std::uint32_t group{}, index{};
    std::wstring_view resourceId, detailId;
};

struct SeriesKeyHash {
    using is_transparent = void;
    std::size_t operator()(const SeriesKeyView& key) const noexcept;
    std::size_t operator()(const SeriesKey& key) const noexcept
    {
        return (*this)(SeriesKeyView{key.channel, key.group, key.index, key.resourceId, key.detailId});
    }
};

struct SeriesKeyEqual {
    using is_transparent = void;
    static bool same(const SeriesKeyView& view, const SeriesKey& key) noexcept
    {
        return view.channel == key.channel && view.group == key.group && view.index == key.index
            && view.resourceId == key.resourceId && view.detailId == key.detailId;
    }
    bool operator()(const SeriesKey& left, const SeriesKey& right) const noexcept { return left == right; }
    bool operator()(const SeriesKeyView& left, const SeriesKey& right) const noexcept { return same(left, right); }
    bool operator()(const SeriesKey& left, const SeriesKeyView& right) const noexcept { return same(right, left); }
};

struct IdentityHash {
    std::size_t operator()(const ProcessIdentity& identity) const noexcept
    {
        std::uint64_t value = identity.generation * 0x9e3779b97f4a7c15ull ^ identity.pid;
        value ^= identity.boot.low + 0x9e3779b97f4a7c15ull + (value << 6) + (value >> 2);
        return static_cast<std::size_t>(value ^ value >> 29);
    }
};

struct TextHash {
    using is_transparent = void;
    std::size_t operator()(std::wstring_view text) const noexcept { return std::hash<std::wstring_view>{}(text); }
};

/// One frame while it collects samples and while it waits for the writer.
struct PendingFrame {
    struct Series {
        double sum{}, maximum{};
        std::uint32_t count{};
        SampleState state{SampleState::gap};
        bool touched{};
    };
    struct Process {
        ProcessIdentity identity;
        std::uint32_t nameOffset{}, nameLength{}, samples{};
        std::array<double, maximumProcessMetrics> sum{}, maximum{};
        std::array<std::uint16_t, maximumProcessMetrics> valid{};
    };

    PendingFrame();
    void reset() noexcept;
    /// The entry of a process in this frame, added on first sight; null once the frame holds its maximum.
    Process* process(const ProcessIdentity& identity, std::wstring_view name);

    bool active{};
    std::int64_t slot{};
    Clocks first;
    std::uint32_t submissions{};
    std::vector<Series> series;
    std::vector<Process> processes;
    std::vector<wchar_t> names;
    std::array<std::uint16_t, 512> buckets{};
};

/// The day file the writer appends to, with the lookups needed to continue its numbering.
struct OpenDay {
    files::Handle handle;
    std::uint32_t day{};
    std::uint64_t size{};
    format::Tables tables;
    std::unordered_map<SeriesKey, std::uint16_t, SeriesKeyHash, SeriesKeyEqual> seriesIndex;
    std::unordered_map<std::wstring, std::uint32_t, TextHash, std::equal_to<>> stringIndex;
    std::unordered_map<ProcessIdentity, std::uint32_t, IdentityHash> processIndex;
    std::vector<std::uint16_t> liveToFile;
    std::array<std::int8_t, maximumProcessMetrics> metricMap{};
    bool sessionWritten{}, dirty{};
};

/// Rewrites one day at one frame per minute into a temporary file and puts it in place of the day file at the end.
/// Dropping the job at any point leaves the day file as it was.
class MergeJob {
public:
    MergeJob(const files::Directory& directory, std::uint32_t day);
    bool skipped() const noexcept { return skip; }
    std::uint32_t day() const noexcept { return dayNumber; }
    /// Reads up to the given number of source records; false once the merged file has replaced the day file.
    bool step(std::size_t records);

private:
    struct Series {
        double sum{}, maximum{};
        std::uint64_t count{};
        SampleState state{SampleState::gap};
        bool seen{};
    };
    struct Process {
        std::uint32_t source{};
        std::uint64_t samples{};
        std::array<double, maximumProcessMetrics> sum{}, maximum{};
        std::array<std::uint64_t, maximumProcessMetrics> weight{};
    };
    void fold(const format::FrameView& frame);
    void emit();
    void drain();
    void finish();

    std::uint32_t dayNumber;
    bool skip{};
    files::Handle source, target;
    std::unique_ptr<files::RecordReader> reader;
    format::Tables tables;
    std::uint64_t written{};
    std::vector<std::byte> buffer;
    std::vector<std::uint32_t> stringMap, processMap;
    std::uint32_t strings{}, processes{};
    bool active{};
    format::FrameHeader head;
    std::int64_t end{};
    std::uint64_t nominal{}, submissions{};
    std::vector<Series> series;
    std::vector<Process> entries;
    std::unordered_map<std::uint32_t, std::size_t> entryIndex;
    std::vector<format::SeriesValue> values;
    std::vector<format::ProcessValue> processValues;
};

/// What a reader knows about one day file after validating it.
struct FileIndex {
    struct Segment {
        std::uint64_t offset{};
        std::uint32_t frames{};
        std::int64_t minStart{}, maxEnd{};
    };
    struct Hole {
        std::int64_t startMs{}, endMs{};
        FrameClocks before, after;
    };
    static constexpr std::uint32_t segmentFrames = 64;
    static constexpr std::size_t maximumHoles = 8192;

    std::size_t memory() const noexcept
    {
        return sizeof(*this) + tables.memory() + segments.capacity() * sizeof(Segment) + holes.capacity() * sizeof(Hole);
    }

    files::FileIdentity identity;
    format::HeaderCheck header{format::HeaderCheck::invalid};
    std::uint64_t validEnd{};
    format::Tables tables;
    std::vector<Segment> segments;
    std::vector<Hole> holes;
    bool holesTruncated{};
    std::uint64_t frames{}, used{};
    std::int64_t firstStart{}, lastEnd{};
    std::uint32_t firstDuration{}, lastDuration{};
    FrameClocks first, last;
};

BootIdentifier currentBoot() noexcept;

struct HistoryStore::Implementation {
    explicit Implementation(OpenOptions&& options);
    ~Implementation();

    void configure(const Settings& next);
    void append(const ProcessSnapshot& snapshot);
    void append(const ResourceSnapshot& snapshot);
    void submitSeries(std::span<const SeriesSample> samples);
    void submitProcesses(std::span<const ProcessSample> processes, std::uint32_t coveredMs);
    bool flush(std::chrono::milliseconds timeout);
    void pump();
    bool maintain(std::size_t steps);
    Status status();
    DeleteResult remove(std::uint32_t before);

    Info info();
    std::vector<DayInfo> days();
    std::vector<SeriesInfo> series(std::int64_t fromMs, std::int64_t toMs);
    void readSeries(std::span<const SeriesKey> keys, std::int64_t fromMs, std::int64_t toMs, std::span<Bucket> buckets);
    ProcessResult processesAt(std::int64_t atMs, std::int64_t toleranceMs);
    ProcessResult topProcesses(std::int64_t fromMs, std::int64_t toMs, std::uint16_t metric, ProcessOrder order, std::size_t limit);
    std::vector<Gap> gaps(std::int64_t fromMs, std::int64_t toMs, std::int64_t minimumMs, std::size_t limit, bool* truncated);

    // Frames: sampling threads, the caller's thread and the writer meet here, never around disk access.
    PendingFrame& frameFor(const Clocks& now);
    void closeCurrent();
    void enqueue(std::unique_ptr<PendingFrame>& frame);
    void roll(std::int64_t slot);
    void discardFrames();
    std::uint16_t seriesSlot(const SeriesKeyView& key, std::wstring_view name);
    static void add(PendingFrame& frame, std::uint16_t slot, const Metric<double>& metric);
    void signal();

    // Writer: everything below runs with ioMutex held.
    void run(std::stop_token stop);
    void iterate(bool final, bool force);
    void acquire(const Clocks& now);
    void observe(const Clocks& now);
    /// False for an hour after the wall clock was set: until then neither deleting by age nor merging trusts the date.
    /// The hour is counted on the awake clock, so sleep does not use it up, and a clock that is set again, also back to
    /// where it was, starts it anew. A process that was suspended meanwhile compares the clocks when it runs again. The
    /// state lives in memory only: a process started under a wrong date has nothing to compare the date with.
    bool clockSettled(const Clocks& now) const noexcept;
    void write(PendingFrame& frame, const Clocks& now);
    void openDay(std::uint32_t day);
    void build(PendingFrame& frame, const Clocks& now);
    void closeDay(bool flushFirst);
    void failed(const StoreError& error, const Clocks& now);
    void setState(WriterState state, std::uint32_t error, std::uint64_t retryAt = 0);
    bool maintainStep(const Clocks& now);
    bool removeFile(const std::wstring& name, std::uint64_t* bytes = nullptr);
    bool guarded(std::uint32_t day) const noexcept;

    // Reader: with readerMutex held.
    FileIndex* index(std::uint32_t day, files::Handle& file);
    void forget(std::uint32_t day);
    template<class Visit> void frames(void* file, const FileIndex& entry, std::int64_t fromMs, std::int64_t toMs, Visit&& visit);

    struct ProcessorSlot { std::uint32_t group{}, index{}; std::uint16_t slot{noSlot}; };
    struct EngineSlot { std::wstring id; std::uint16_t slot{noSlot}; };
    struct DeviceSlot {
        bool known{};
        std::wstring id;
        ResourceKind kind{};
        std::uint16_t primary{noSlot}, second{noSlot}, third{noSlot}, power{noSlot};
        std::vector<EngineSlot> engines;
    };
    struct Maintenance {
        enum class Phase { idle, expire, merge } phase{Phase::idle};
        bool requested{true};
        std::uint64_t dueAwakeMs{};
        std::uint32_t today{}, passDay{};
        std::vector<files::DayEntry> entries;
        std::vector<std::uint32_t> doomed;
        std::size_t at{};
        std::unique_ptr<MergeJob> job;
        std::unordered_set<std::uint32_t> settled;
        // Read failures of each day while merging; a block that stays unreadable must not be read again every pass.
        std::unordered_map<std::uint32_t, unsigned> unread;
    };

    const bool manual;
    const ClockSource clock;
    files::Directory directory;
    BootIdentifier boot;
    std::uint64_t sessionId{};

    std::mutex frameMutex;
    std::atomic<bool> recording{}, lockHeld{};
    std::vector<SeriesInfo> liveSeries;
    std::unordered_map<SeriesKey, std::uint16_t, SeriesKeyHash, SeriesKeyEqual> liveIndex;
    std::unique_ptr<PendingFrame> current;
    /// The finished frame before the current one, kept while the processes measured during it can still arrive. Processes
    /// are sampled every few seconds while the window rests, so their values come after the frame they describe has ended.
    std::unique_ptr<PendingFrame> ended;
    std::uint32_t lastCoveredMs{};
    std::deque<std::unique_ptr<PendingFrame>> queue;
    std::vector<std::unique_ptr<PendingFrame>> pool;
    std::size_t metricCount{};
    std::uint16_t cpuSlot{noSlot}, kernelSlot{noSlot}, memorySlot{noSlot}, pageFileSlot{noSlot}, cpuPowerSlot{noSlot};
    std::vector<ProcessorSlot> processorSlots;
    std::vector<DeviceSlot> deviceSlots;
    std::atomic<std::uint64_t> framesDropped{}, processesDropped{}, seriesDropped{};

    std::mutex ioMutex;
    Settings settings;
    files::Handle lock;
    std::optional<OpenDay> file;
    std::vector<std::byte> buffer;
    std::vector<format::SeriesValue> values;
    std::vector<format::ProcessValue> processValues;
    std::uint64_t retryAwakeMs{}, backoffMs{}, lockRetryAwakeMs{}, lastFlushAwakeMs{}, clockJumpAwakeMs{};
    bool clockJumped{}, hasLastClocks{};
    Clocks lastClocks;
    Maintenance maintenance;

    std::mutex statusMutex;
    Status progress;

    std::mutex wakeMutex;
    std::condition_variable_any wakeSignal;
    std::condition_variable flushSignal;
    bool wakePending{};
    std::uint64_t flushRequested{}, flushCompleted{};
    std::jthread thread;

    std::mutex readerMutex;
    std::unordered_map<std::uint32_t, std::unique_ptr<FileIndex>> cache;
    std::uint64_t cacheClock{};
};

}
