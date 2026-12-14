#include "core/history_store_files.hpp"
#include <windows.h>
#include <aclapi.h>
#include <winioctl.h>
#include <algorithm>
#include <atomic>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <random>
#include <set>
#include <thread>
#include <tuple>

namespace {
using namespace nks;
using namespace nks::history;
using namespace std::chrono_literals;
namespace fs = std::filesystem;

unsigned checks = 0;

void require(bool value, const char* message)
{
    ++checks;
    if (!value) throw std::runtime_error(message);
}

constexpr std::uint32_t baseDay = 20310310;
constexpr std::int64_t dayMs = 86'400'000;

std::int64_t at(std::uint32_t day, int hour = 0, int minute = 0, int second = 0)
{
    return *format::dayStart(day) + (hour * 3600ll + minute * 60 + second) * 1000;
}

const std::int64_t base = at(baseDay, 10);
const BootIdentifier bootA{0x1111, 0x2222}, bootB{0x3333, 0x4444};

bool about(double value, double expected, double tolerance = 0.006)
{
    return std::isfinite(value) && std::abs(value - expected) <= tolerance;
}

template<class Call> bool fails(ErrorKind kind, Call&& call)
{
    try { call(); } catch (const StoreError& error) { return error.kind == kind; }
    return false;
}

/// The three clocks of a machine that the test moves by hand.
struct FakeClock {
    std::shared_ptr<Clocks> now = std::make_shared<Clocks>();
    explicit FakeClock(std::int64_t wall, std::uint64_t uptime = 10'000'000) { *now = {wall, uptime, uptime}; }
    ClockSource source() const { return [now = now] { return *now; }; }
    void run(std::int64_t ms) { now->wallMs += ms; now->uptimeMs += ms; now->awakeMs += ms; }
    void sleep(std::int64_t ms) { now->wallMs += ms; now->uptimeMs += ms; }
};

/// Everything the tests write lives under one folder of the temporary directory, removed at the end.
struct TempRoot {
    fs::path path;
    TempRoot()
    {
        std::wstring buffer(MAX_PATH + 1, L'\0');
        const auto length = GetTempPathW(static_cast<DWORD>(buffer.size()), buffer.data());
        if (!length || length >= buffer.size()) throw std::runtime_error("Temporary folder is unavailable");
        buffer.resize(length);
        path = fs::path(buffer) / (L"nks-history-tests-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(GetTickCount64()));
        fs::create_directories(path);
    }
    ~TempRoot() { std::error_code ignored; fs::remove_all(path, ignored); }
    fs::path make(const wchar_t* name) const { const auto made = path / name; fs::create_directories(made); return made; }
};

void clear(const fs::path& directory)
{
    for (const auto& entry : fs::directory_iterator(directory)) fs::remove_all(entry.path());
}

fs::path dayPath(const fs::path& directory, std::uint32_t day, bool temporary = false)
{
    return directory / files::dayName(day, temporary);
}

std::vector<std::byte> readBytes(const fs::path& path)
{
    std::ifstream stream(path, std::ios::binary);
    if (!stream) throw std::runtime_error("Test file cannot be read");
    const std::vector<char> text((std::istreambuf_iterator<char>(stream)), std::istreambuf_iterator<char>());
    std::vector<std::byte> bytes(text.size());
    if (!text.empty()) std::memcpy(bytes.data(), text.data(), text.size());
    return bytes;
}

void writeBytes(const fs::path& path, std::span<const std::byte> bytes)
{
    std::ofstream stream(path, std::ios::binary | std::ios::trunc);
    stream.write(reinterpret_cast<const char*>(bytes.data()), static_cast<std::streamsize>(bytes.size()));
    if (!stream) throw std::runtime_error("Test file cannot be written");
}

Settings settingsFor(bool enabled, std::vector<std::uint16_t> metrics = {1, 2})
{
    Settings settings;
    settings.enabled = enabled;
    settings.processMetrics = std::move(metrics);
    return settings;
}

std::shared_ptr<HistoryStore> openStore(const fs::path& directory, const FakeClock& clock, const Settings& settings, BootIdentifier boot = bootA)
{
    OpenOptions options;
    options.directory = directory.wstring();
    options.create = true;
    options.background = false;
    options.clock = clock.source();
    options.ancestors = AncestorPolicy::relaxed;
    options.boot = boot;
    auto store = HistoryStore::open(std::move(options));
    store->configure(settings);
    return store;
}

std::shared_ptr<HistoryStore> openStore(const fs::path& directory, const FakeClock& clock, bool enabled, BootIdentifier boot = bootA)
{
    return openStore(directory, clock, settingsFor(enabled), boot);
}

SeriesSample value(HistoryChannel channel, std::wstring_view resource, double number, SampleState state = SampleState::valid,
    std::wstring_view detail = {}, std::wstring_view name = {}, std::uint32_t group = 0, std::uint32_t index = 0)
{
    return {channel, group, index, resource, detail, name, {number, state, MetricSource::performanceCounter}};
}

SeriesKey key(HistoryChannel channel, std::wstring resource, std::wstring detail = {}, std::uint32_t group = 0, std::uint32_t index = 0)
{
    return {channel, group, index, std::move(resource), std::move(detail)};
}

const SeriesKey cpuKey = key(HistoryChannel::primary, L"cpu");

void cpu(HistoryStore& store, double number)
{
    const SeriesSample samples[]{value(HistoryChannel::primary, L"cpu", number)};
    store.submitSeries(samples);
}

ProcessIdentity identity(std::uint32_t pid) { return {bootA, pid, GenerationKind::creationTime, 1000ull + pid}; }

ProcessSample process(std::uint32_t pid, std::wstring_view name, double first, double second)
{
    ProcessSample sample;
    sample.identity = identity(pid);
    sample.name = name;
    sample.validMask = 3;
    sample.values[0] = first;
    sample.values[1] = second;
    return sample;
}

const ProcessEntry& entryOf(const ProcessResult& result, std::uint32_t pid)
{
    const auto found = std::find_if(result.processes.begin(), result.processes.end(), [pid](const ProcessEntry& entry) { return entry.identity.pid == pid; });
    require(found != result.processes.end(), "A stored process is absent from the result");
    return *found;
}

std::vector<Bucket> read(HistoryStore& store, const SeriesKey& series, std::int64_t fromMs, std::int64_t toMs, std::size_t count)
{
    std::vector<Bucket> buckets(count);
    store.readSeries(series, fromMs, toMs, buckets);
    return buckets;
}

/// One cpu sample a second, with the writer run after each second as the background thread would.
template<class Number> void feed(HistoryStore& store, FakeClock& clock, int seconds, Number&& number)
{
    for (int second = 0; second < seconds; ++second) {
        cpu(store, number(second));
        clock.run(1000);
        store.pump();
    }
}

/// One frame holding a single cpu sample.
void frame(HistoryStore& store, FakeClock& clock, double number)
{
    cpu(store, number);
    clock.run(frameMilliseconds);
    store.pump();
}

struct RawFrame {
    std::uint64_t offset{}, end{};
    format::FrameHeader header;
    std::uint64_t session{};
};

/// A day file as its records say, read through the same checked layer as the store uses.
struct RawFile {
    format::HeaderCheck check{format::HeaderCheck::invalid};
    format::Tables tables;
    std::vector<RawFrame> frames;
    std::vector<std::uint64_t> recordEnds;
    std::uint64_t validEnd{}, size{};
    unsigned sessions{};
};

RawFile inspect(const fs::path& directory, std::uint32_t day)
{
    const files::Directory opened(directory.wstring(), false, false);
    const auto handle = opened.open(files::dayName(day), files::Access::read, files::Create::existing);
    require(static_cast<bool>(handle), "Day file is absent");
    RawFile raw;
    raw.size = files::size(handle.get());
    std::array<std::byte, format::headerSize> bytes{};
    if (files::readAt(handle.get(), 0, bytes) == bytes.size()) raw.check = format::decodeHeader(bytes, raw.tables.header);
    if (raw.check != format::HeaderCheck::valid) return raw;
    files::RecordReader reader(handle.get(), format::headerSize, raw.size);
    format::RecordType type{};
    std::span<const std::byte> payload;
    std::uint64_t offset = format::headerSize;
    raw.validEnd = offset;
    while (reader.next(type, payload)) {
        if (type == format::RecordType::frame) {
            format::FrameView view;
            if (!format::parseFrame(payload, view) || !raw.tables.validate(view)) break;
            raw.frames.push_back({offset, reader.offset(), view.header, raw.tables.session.id});
        } else if (!raw.tables.define(type, payload)) break;
        else if (type == format::RecordType::session) ++raw.sessions;
        offset = reader.offset();
        raw.recordEnds.push_back(offset);
        raw.validEnd = offset;
    }
    return raw;
}

bool createJunction(const fs::path& link, const fs::path& target)
{
    if (!CreateDirectoryW(link.c_str(), nullptr)) return false;
    const HANDLE handle = CreateFileW(link.c_str(), GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
        FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (handle == INVALID_HANDLE_VALUE) return false;
    const std::wstring substitute = L"\\??\\" + target.wstring(), print = target.wstring();
    const auto substituteBytes = static_cast<std::uint16_t>(substitute.size() * sizeof(wchar_t));
    const auto printBytes = static_cast<std::uint16_t>(print.size() * sizeof(wchar_t));
    // Mount point reparse data: tag, data length, reserved, four name fields, then both names with their terminators.
    std::vector<std::byte> buffer;
    format::Writer writer(buffer);
    writer.u32(IO_REPARSE_TAG_MOUNT_POINT);
    writer.u16(static_cast<std::uint16_t>(8 + substituteBytes + 2 + printBytes + 2));
    writer.u16(0);
    writer.u16(0); writer.u16(substituteBytes);
    writer.u16(static_cast<std::uint16_t>(substituteBytes + 2)); writer.u16(printBytes);
    writer.text(substitute); writer.u16(0);
    writer.text(print); writer.u16(0);
    DWORD returned = 0;
    const bool made = DeviceIoControl(handle, FSCTL_SET_REPARSE_POINT, buffer.data(), static_cast<DWORD>(buffer.size()), nullptr, 0, &returned, nullptr) != FALSE;
    CloseHandle(handle);
    return made;
}

/// True when no component of the path is a link or a short name, so that a strict open has nothing to refuse.
bool plainPath(const fs::path& path)
{
    const HANDLE handle = CreateFileW(path.c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
        OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, nullptr);
    if (handle == INVALID_HANDLE_VALUE) return false;
    std::wstring resolved(32768, L'\0');
    const auto length = GetFinalPathNameByHandleW(handle, resolved.data(), static_cast<DWORD>(resolved.size()), FILE_NAME_NORMALIZED | VOLUME_NAME_DOS);
    CloseHandle(handle);
    if (!length || length >= resolved.size()) return false;
    resolved.resize(length);
    return CompareStringOrdinal(resolved.c_str(), -1, (L"\\\\?\\" + path.wstring()).c_str(), -1, TRUE) == CSTR_EQUAL;
}

/// Takes the right to list a folder from the account of the test for as long as this lives. Passing through the folder
/// and everything else stays allowed, and the folder gets its own permissions back at the end.
struct DeniedListing {
    fs::path path;
    PSECURITY_DESCRIPTOR descriptor{};
    PACL original{};
    bool applied{};

    explicit DeniedListing(const fs::path& folder) : path(folder)
    {
        HANDLE token = nullptr;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)) return;
        std::vector<std::byte> user(sizeof(TOKEN_USER) + SECURITY_MAX_SID_SIZE);
        DWORD size = 0;
        const bool known = GetTokenInformation(token, TokenUser, user.data(), static_cast<DWORD>(user.size()), &size) != FALSE;
        CloseHandle(token);
        if (!known || GetNamedSecurityInfoW(path.c_str(), SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, nullptr, nullptr, &original, nullptr, &descriptor) != ERROR_SUCCESS) return;
        EXPLICIT_ACCESS_W deny{};
        deny.grfAccessPermissions = FILE_LIST_DIRECTORY;
        deny.grfAccessMode = DENY_ACCESS;
        deny.grfInheritance = NO_INHERITANCE;
        deny.Trustee.TrusteeForm = TRUSTEE_IS_SID;
        deny.Trustee.TrusteeType = TRUSTEE_IS_USER;
        deny.Trustee.ptstrName = static_cast<LPWSTR>(reinterpret_cast<const TOKEN_USER*>(user.data())->User.Sid);
        PACL changed = nullptr;
        if (SetEntriesInAclW(1, &deny, original, &changed) != ERROR_SUCCESS) return;
        applied = SetNamedSecurityInfoW(const_cast<LPWSTR>(path.c_str()), SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, nullptr, nullptr, changed, nullptr) == ERROR_SUCCESS;
        LocalFree(changed);
    }
    DeniedListing(const DeniedListing&) = delete;
    DeniedListing& operator=(const DeniedListing&) = delete;
    ~DeniedListing()
    {
        if (applied) SetNamedSecurityInfoW(const_cast<LPWSTR>(path.c_str()), SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, nullptr, nullptr, original, nullptr);
        if (descriptor) LocalFree(descriptor);
    }

    /// True when Windows now refuses to open the folder for listing; a privilege of the account can make it allow that.
    bool refused() const
    {
        if (!applied) return false;
        const HANDLE handle = CreateFileW(path.c_str(), FILE_LIST_DIRECTORY, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
            OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, nullptr);
        if (handle == INVALID_HANDLE_VALUE) return GetLastError() == ERROR_ACCESS_DENIED;
        CloseHandle(handle);
        return false;
    }
};

int runChild(const std::wstring& arguments)
{
    std::wstring executable(32768, L'\0');
    const auto length = GetModuleFileNameW(nullptr, executable.data(), static_cast<DWORD>(executable.size()));
    if (!length || length >= executable.size()) return -1;
    executable.resize(length);
    std::wstring command = L"\"" + executable + L"\" " + arguments;
    STARTUPINFOW startup{};
    startup.cb = sizeof(startup);
    PROCESS_INFORMATION child{};
    if (!CreateProcessW(executable.c_str(), command.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &startup, &child)) return -1;
    DWORD code = 1;
    if (WaitForSingleObject(child.hProcess, 60'000) != WAIT_OBJECT_0) TerminateProcess(child.hProcess, 99);
    GetExitCodeProcess(child.hProcess, &code);
    CloseHandle(child.hThread);
    CloseHandle(child.hProcess);
    return static_cast<int>(code);
}

void roundTrip(const TempRoot& root)
{
    const auto directory = root.make(L"roundtrip");
    FakeClock clock(base);
    const auto memoryKey = key(HistoryChannel::primary, L"memory"), coreKey = key(HistoryChannel::processor, L"cpu", {}, 1, 3),
        engineKey = key(HistoryChannel::engine, L"gpu-0", L"engine-3d");
    const auto verify = [&](HistoryStore& store, std::uint64_t bytes) {
        const auto info = store.info();
        require(info.days == 1 && info.firstDay == baseDay && info.lastDay == baseDay && info.firstMs == base && info.lastMs == base + 60'000
            && info.mergedDays == 0 && info.unreadableDays == 0 && info.bytes == bytes, "Store summary does not match what was written");
        const auto days = store.days();
        require(days.size() == 1 && days[0].day == baseDay && days[0].readable && !days[0].merged && days[0].frameSeconds == 5 && days[0].bytes == bytes,
            "Day list does not match what was written");
        const auto listed = store.series(base, base + 60'000);
        const auto engine = std::find_if(listed.begin(), listed.end(), [&](const SeriesInfo& entry) { return entry.key == engineKey; });
        require(listed.size() == 4 && engine != listed.end() && engine->name == L"3D", "Series definitions were not read back");

        auto buckets = read(store, cpuKey, base, base + 60'000, 12);
        for (int index = 0; index < 12; ++index) {
            const auto& bucket = buckets[index];
            require(bucket.state == BucketState::valid && bucket.sampleState == SampleState::valid && bucket.coveragePermille == 1000
                && about(bucket.average, 20 + index) && about(bucket.maximum, 40 + index) && about(bucket.minimum, 20 + index),
                "Frame average or maximum was not read back");
        }
        buckets = read(store, cpuKey, base, base + 60'000, 3);
        require(about(buckets[0].average, 21.5) && about(buckets[0].minimum, 20) && about(buckets[0].maximum, 43) && about(buckets[2].average, 29.5),
            "Buckets wider than a frame do not combine frames");
        buckets = read(store, cpuKey, base - 30'000, base + 30'000, 12);
        require(buckets[5].state == BucketState::noData && buckets[5].coveragePermille == 0 && buckets[6].state == BucketState::valid && about(buckets[6].average, 20),
            "Time before the first frame was not left empty");
        buckets = read(store, memoryKey, base, base + 60'000, 12);
        require(about(buckets[3].average, 8'000'000'000.0 + 17 * 1'000'000.0, 1024) && about(buckets[3].maximum, 8'000'000'000.0 + 19 * 1'000'000.0, 1024),
            "Large values lost more than single precision allows");
        require(about(read(store, coreKey, base, base + 60'000, 1)[0].average, 12.34, 1e-9) && read(store, engineKey, base, base + 60'000, 1)[0].maximum == 99.99,
            "Percentages are not kept to two decimals");
        require(read(store, key(HistoryChannel::primary, L"absent"), base, base + 60'000, 2)[1].state == BucketState::noData, "An unknown series returned data");

        auto instant = store.processesAt(base + 32'000, 10'000);
        require(instant.found && instant.startMs == base + 30'000 && instant.endMs == base + 35'000 && instant.frames == 1
            && instant.metrics == std::vector<std::uint16_t>{1, 2} && instant.processes.size() == 3, "Processes at an instant came from the wrong frame");
        const auto& alpha = entryOf(instant, 100);
        require(alpha.name == L"alpha.exe" && alpha.identity == identity(100) && alpha.samples == 5 && alpha.presenceMs == 5000 && alpha.validMask == 3
            && alpha.average[0] == 50 && alpha.maximum[0] == 50 && alpha.average[1] == 1e9, "Process identity or values were not read back");
        const auto& beta = entryOf(instant, 200);
        require(about(beta.average[0], 7) && about(beta.maximum[0], 9) && beta.average[1] == 2.5e8, "Process average or maximum is wrong");
        const auto& gamma = entryOf(instant, 300);
        require(gamma.validMask == 3 && gamma.average[0] == 0 && gamma.average[1] == 4096, "A measured zero was read as missing");
        require(store.processesAt(base + 35'000, 0).startMs == base + 35'000, "An instant on a frame boundary belongs to the frame that starts there");
        require(!store.processesAt(base - 1, 3'600'000).found && !store.processesAt(base + 80'000, 10'000).found, "A frame outside the tolerance was returned");
        require(store.processesAt(base + 80'000, 30'000).startMs == base + 55'000, "The nearest earlier frame within the tolerance was not found");

        auto top = store.topProcesses(base, base + 60'000, 1, ProcessOrder::total, 2);
        require(top.found && top.frames == 12 && !top.truncated && top.processes.size() == 2 && top.processes[0].identity.pid == 100
            && top.processes[1].identity.pid == 200 && top.processes[0].presenceMs == 60'000 && top.processes[0].samples == 60
            && about(top.processes[0].average[0], 50) && about(top.processes[1].average[0], 7) && about(top.processes[1].maximum[0], 9),
            "Ranking over a range is wrong");
        top = store.topProcesses(base, base + 60'000, 2, ProcessOrder::maximum, 10);
        require(top.processes.size() == 3 && top.processes[0].identity.pid == 100 && top.processes[1].identity.pid == 200 && top.processes[2].identity.pid == 300,
            "Ranking by another metric is wrong");
        top = store.topProcesses(base, base + 60'000, 9, ProcessOrder::average, 10);
        require(top.found && top.processes.empty(), "A metric that was never stored produced a ranking");
        require(store.topProcesses(base + 30'000, base + 32'500, 1, ProcessOrder::average, 1).processes[0].presenceMs == 2500, "Presence ignores the part of a frame in the range");

        bool truncated = true;
        require(store.gaps(base, base + 60'000, 0, 16, &truncated).empty() && !truncated, "A continuous recording reported a gap");
        const auto edges = store.gaps(base - 60'000, base + 120'000, 0, 16);
        require(edges.size() == 2 && edges[0].startMs == base - 60'000 && edges[0].endMs == base && edges[0].reason == GapReason::noHistory
            && edges[1].startMs == base + 60'000 && edges[1].endMs == base + 120'000 && edges[1].reason == GapReason::noHistory,
            "Time outside the recording is not reported as having no history");
    };
    {
        const auto store = openStore(directory, clock, true);
        require(store->status().state == WriterState::running, "Writer did not start");
        for (int second = 0; second < 60; ++second) {
            const SeriesSample samples[]{
                value(HistoryChannel::primary, L"cpu", second % 5 * 10.0 + second / 5),
                value(HistoryChannel::primary, L"memory", 8'000'000'000.0 + second * 1'000'000.0),
                value(HistoryChannel::processor, L"cpu", 12.34, SampleState::valid, {}, {}, 1, 3),
                value(HistoryChannel::engine, L"gpu-0", 99.99, SampleState::valid, L"engine-3d", L"3D"),
            };
            store->submitSeries(samples);
            const ProcessSample processes[]{process(100, L"alpha.exe", 50, 1e9), process(200, L"beta.exe", 5 + second % 5, 2.5e8), process(300, L"gamma.exe", 0, 4096)};
            store->submitProcesses(processes);
            clock.run(1000);
            store->pump();
        }
        require(store->flush(0ms), "Flush failed");
        const auto status = store->status();
        require(status.framesWritten == 12 && status.framesDropped == 0 && status.processesDropped == 0 && status.seriesDropped == 0 && status.queuedFrames == 0
            && status.lastError == 0 && status.lastWriteMs == base + 60'000 && !status.otherWriterActive, "Writer counters are wrong");
        verify(*store, format::headerSize + status.bytesWritten);
        require(fails(ErrorKind::invalidArgument, [&] { read(*store, cpuKey, base, base, 4); })
            && fails(ErrorKind::invalidArgument, [&] { read(*store, cpuKey, base, base + 3, 4); })
            && fails(ErrorKind::invalidArgument, [&] { read(*store, cpuKey, base, base + 1000, 0); })
            && fails(ErrorKind::invalidArgument, [&] { store->topProcesses(base, base + 1000, 0, ProcessOrder::total, 1); })
            && fails(ErrorKind::invalidArgument, [&] { store->topProcesses(base, base + 1000, 1, ProcessOrder::total, 0); })
            && fails(ErrorKind::invalidArgument, [&] { store->processesAt(-1, 0); })
            && fails(ErrorKind::invalidArgument, [&] { store->gaps(base, base + 1000, -1, 4); })
            && fails(ErrorKind::invalidArgument, [&] { store->deleteBefore(20311340); }), "Invalid arguments were accepted");
    }
    const auto reader = openStore(directory, clock, false);
    require(reader->status().state == WriterState::off && !reader->status().otherWriterActive, "A handle that only reads claims to write");
    verify(*reader, fs::file_size(dayPath(directory, baseDay)));
    cpu(*reader, 1);
    reader->pump();
    require(reader->info().lastMs == base + 60'000, "A handle that does not record wrote a frame");
    std::cout << "PASS history store: write, read back, processes, ranking, range edges\n";
}

void aggregation(const TempRoot& root)
{
    const auto directory = root.make(L"aggregate");
    FakeClock clock(base);
    const auto store = openStore(directory, clock, true);
    const auto series = [](const wchar_t* name) { return key(HistoryChannel::primary, name); };
    for (int second = 0; second < 5; ++second) {
        std::vector<SeriesSample> samples{value(HistoryChannel::primary, L"a", 10.0 * (second + 1)),
            value(HistoryChannel::primary, L"c", 0, SampleState::unavailable),
            value(HistoryChannel::primary, L"d", second, second ? SampleState::valid : SampleState::accessDenied),
            value(HistoryChannel::primary, L"e", second % 2 ? 700 : 600),
            value(HistoryChannel::primary, L"f", std::numeric_limits<double>::quiet_NaN()),
            value(HistoryChannel::primary, L"g", -5.5), value(HistoryChannel::primary, L"h", 12.345), value(HistoryChannel::primary, L"i", 655.36)};
        if (second == 1 || second == 3) samples.push_back(value(HistoryChannel::primary, L"b", second == 1 ? 7 : 9));
        store->submitSeries(samples);
        clock.run(1000);
    }
    for (int second = 0; second < 5; ++second) {
        const SeriesSample samples[]{value(HistoryChannel::primary, L"a", 0), value(HistoryChannel::primary, L"g", 1099511627776.0)};
        store->submitSeries(samples);
        clock.run(1000);
    }
    require(store->flush(0ms) && store->status().framesWritten == 2, "Two frames were expected");
    const auto read2 = [&](const wchar_t* name) { return read(*store, series(name), base, base + 10'000, 2); };
    auto buckets = read2(L"a");
    require(about(buckets[0].average, 30) && about(buckets[0].maximum, 50) && about(buckets[0].minimum, 30) && buckets[0].coveragePermille == 1000,
        "A frame does not hold the average and the maximum of its samples");
    require(buckets[1].state == BucketState::valid && buckets[1].average == 0 && buckets[1].maximum == 0 && buckets[1].coveragePermille == 1000,
        "A measured zero became missing data");
    buckets = read2(L"b");
    require(about(buckets[0].average, 8) && about(buckets[0].maximum, 9) && buckets[0].coveragePermille == 400 && buckets[1].state == BucketState::noData,
        "A series sampled in part of a frame is not weighted by its samples");
    buckets = read2(L"c");
    require(buckets[0].state == BucketState::unavailable && buckets[0].sampleState == SampleState::unavailable && buckets[1].state == BucketState::noData,
        "An unavailable source became a value or a hole");
    buckets = read2(L"d");
    require(about(buckets[0].average, 2.5) && about(buckets[0].maximum, 4) && buckets[0].coveragePermille == 800, "Failed samples were averaged in");
    buckets = read2(L"e");
    require(about(buckets[0].average, 640) && buckets[0].maximum == 700, "A maximum above the two-decimal range was not kept");
    require(read2(L"f")[0].state == BucketState::unavailable && read2(L"f")[0].sampleState == SampleState::error, "A value that is not a number was stored");
    buckets = read2(L"g");
    require(buckets[0].average == -5.5 && buckets[1].average == 1099511627776.0 && buckets[1].maximum == 1099511627776.0, "Negative or large values were not kept");
    require(about(read2(L"h")[0].average, 12.345, 0.0051) && about(read2(L"i")[0].average, 655.36, 0.0001), "Rounding exceeds a hundredth");
    buckets = read(*store, series(L"a"), base, base + 10'000, 1);
    require(about(buckets[0].average, 15) && buckets[0].minimum == 0 && about(buckets[0].maximum, 50), "Minimum, maximum and average of a wide bucket are wrong");
    buckets = read(*store, series(L"a"), base, base + 10'000, 4);
    require(about(buckets[0].average, 30) && about(buckets[1].average, 30) && buckets[2].average == 0 && buckets[3].coveragePermille == 1000,
        "Buckets narrower than a frame do not repeat it");

    // Several series in one pass give, row by row, what each gives alone; the order in the file does not matter.
    const std::vector<SeriesKey> set{series(L"i"), series(L"b"), series(L"absent"), series(L"a"), series(L"c"), series(L"b"), series(L"g")};
    for (const std::size_t width : {std::size_t{1}, std::size_t{2}, std::size_t{4}, std::size_t{7}}) {
        std::vector<Bucket> rows(set.size() * width);
        store->readSeries(set, base - 5000, base + 15'000, rows);
        for (std::size_t row = 0; row < set.size(); ++row) {
            const auto alone = read(*store, set[row], base - 5000, base + 15'000, width);
            for (std::size_t i = 0; i < width; ++i) {
                const auto& got = rows[row * width + i];
                require(got.state == alone[i].state && got.sampleState == alone[i].sampleState && got.coveragePermille == alone[i].coveragePermille
                    && (got.state != BucketState::valid || (got.average == alone[i].average && got.minimum == alone[i].minimum && got.maximum == alone[i].maximum)),
                    "A series read with others differs from the same series read alone");
            }
        }
        require(rows[2 * width].state == BucketState::noData && rows[2 * width + width - 1].state == BucketState::noData, "A series that was never recorded returned data");
    }
    std::vector<Bucket> few(6);
    const std::vector<SeriesKey> none, many(maximumSeries + 1, series(L"a"));
    require(fails(ErrorKind::invalidArgument, [&] { store->readSeries(none, base, base + 10'000, few); })
        && fails(ErrorKind::invalidArgument, [&] { store->readSeries(std::span(set).first(4), base, base + 10'000, few); })
        && fails(ErrorKind::invalidArgument, [&] { store->readSeries(std::span(set).first(3), base, base + 10'000, std::span<Bucket>()); })
        && fails(ErrorKind::invalidArgument, [&] { store->readSeries(std::span(set).first(3), base + 10'000, base, few); })
        && fails(ErrorKind::invalidArgument, [&] { store->readSeries(std::span(set).first(2), base, base + 2, few); }),
        "A malformed request for several series was accepted");
    {
        std::vector<Bucket> wide(many.size());
        require(fails(ErrorKind::invalidArgument, [&] { store->readSeries(many, base, base + 10'000, wide); }), "More series than a file can hold were accepted");
        std::vector<Bucket> large(maximumSetBuckets + 2);
        require(fails(ErrorKind::invalidArgument, [&] { store->readSeries(std::span(set).first(2), base, base + 86'400'000, large); }),
            "More buckets than one request may hold were accepted");
    }
    std::cout << "PASS history store: frame average and maximum, partial frames, states, value ranges, several series in one pass\n";
}

void dayChange(const TempRoot& root)
{
    const auto directory = root.make(L"daychange");
    const std::uint32_t nextDay = 20310311;
    const auto midnight = at(nextDay);
    FakeClock clock(midnight - 10'000);
    const auto store = openStore(directory, clock, true);
    for (int second = 0; second < 20; ++second) {
        cpu(*store, second);
        const ProcessSample processes[]{process(100, L"alpha.exe", second, 1)};
        store->submitProcesses(processes);
        clock.run(1000);
        store->pump();
    }
    require(store->flush(0ms) && store->status().framesWritten == 4, "Four frames were expected around midnight");
    const auto first = inspect(directory, baseDay), second = inspect(directory, nextDay);
    require(first.frames.size() == 2 && second.frames.size() == 2 && first.validEnd == first.size && second.validEnd == second.size
        && first.frames.back().header.startMs + first.frames.back().header.durationMs == midnight && second.frames.front().header.startMs == midnight,
        "Frames were not split at the day boundary");
    require(first.sessions == 1 && second.sessions == 1 && first.frames[0].session == second.frames[0].session && first.frames[0].session != 0
        && second.tables.series.size() == 1 && second.tables.processes.size() == 1, "The new day file does not repeat its session and definitions");
    const auto info = store->info();
    require(info.days == 2 && info.firstDay == baseDay && info.lastDay == nextDay && info.firstMs == midnight - 10'000 && info.lastMs == midnight + 10'000,
        "Two day files were expected");
    const auto buckets = read(*store, cpuKey, midnight - 10'000, midnight + 10'000, 4);
    for (int index = 0; index < 4; ++index)
        require(buckets[index].state == BucketState::valid && about(buckets[index].average, index * 5 + 2), "A series does not continue across midnight");
    require(store->gaps(midnight - 10'000, midnight + 10'000, 0, 8).empty(), "Midnight was reported as a gap");
    require(store->processesAt(midnight + 1000, 0).startMs == midnight && store->processesAt(midnight - 1, 0).startMs == midnight - 5000,
        "Processes around midnight came from the wrong day");
    require(store->topProcesses(midnight - 10'000, midnight + 10'000, 1, ProcessOrder::total, 4).processes[0].presenceMs == 20'000,
        "A process was not joined across two day files");
    std::cout << "PASS history store: day change\n";
}

FrameClocks clocks(std::int64_t wall, std::uint64_t uptime, std::uint64_t awake, std::uint64_t session, BootIdentifier boot)
{
    return {wall, uptime, awake, session, boot};
}

void clocksAndGaps(const TempRoot& root)
{
    const auto hour = 3'600'000;
    const auto before = clocks(base, 5'000'000, 4'000'000, 7, bootA);
    auto gap = classifyGap(before, clocks(base + hour, 5'000'000 + hour, 4'010'000, 7, bootA));
    require(gap.reason == GapReason::sleep && gap.flags == gapSlept && gap.sleptMs == hour - 10'000, "Sleep was not recognised");
    gap = classifyGap(before, clocks(base + hour, 60'000, 60'000, 8, bootB));
    require(gap.reason == GapReason::powerOff, "A restart was not recognised by its boot identifier");
    gap = classifyGap(clocks(base, 5'000'000, 4'000'000, 7, {}), clocks(base + hour, 60'000, 60'000, 8, {}));
    require(gap.reason == GapReason::powerOff, "A restart was not recognised by the uptime starting again");
    gap = classifyGap(clocks(base, 60'000, 60'000, 7, {}), clocks(base + 10 * hour, 90'000, 90'000, 8, {}));
    require(gap.reason == GapReason::powerOff, "A restart that reached a higher uptime was taken for a set clock");
    gap = classifyGap(before, clocks(base + hour, 5'000'000 + hour, 4'000'000 + hour, 8, bootA));
    require(gap.reason == GapReason::notRunning && gap.flags == 0 && gap.sleptMs == 0, "A stopped application was not recognised");
    gap = classifyGap(before, clocks(base + hour, 5'000'000 + hour, 4'000'000 + hour, 7, bootA));
    require(gap.reason == GapReason::notRecorded, "A pause within one run was not recognised");
    gap = classifyGap(before, clocks(base + 2 * hour, 5'010'000, 4'010'000, 7, bootA));
    require(gap.reason == GapReason::clockChange && (gap.flags & gapClockChanged), "A clock set forward was not recognised");
    gap = classifyGap(before, clocks(base + hour + 10 * 60'000, 5'000'000 + hour, 4'010'000, 7, bootA));
    require(gap.reason == GapReason::sleep && (gap.flags & gapClockChanged) && (gap.flags & gapSlept), "Sleep with a corrected clock lost one of its marks");
    gap = classifyGap(clocks(base, 5'000'000, 4'000'000, 0, bootA), clocks(base + hour, 5'000'000 + hour, 4'000'000 + hour, 0, bootA));
    require(gap.reason == GapReason::unknown, "A gap without sessions was given a reason");

    const auto directory = root.make(L"gaps");
    FakeClock clock(base + 2000, 10'000'000);
    const auto five = [](int) { return 5.0; };
    std::int64_t sleepStart, sleepEnd, pauseStart, pauseEnd, stopStart, stopEnd, offStart, offEnd;
    {
        const auto store = openStore(directory, clock, true);
        feed(*store, clock, 13, five);
        require(store->flush(0ms), "Flush failed");
        sleepStart = base + 15'000;
        clock.sleep(hour);
        sleepEnd = clock.now->wallMs;
        feed(*store, clock, 15, five);
        require(store->flush(0ms), "Flush failed");
        pauseStart = clock.now->wallMs;
        clock.run(40'000);
        pauseEnd = clock.now->wallMs;
        feed(*store, clock, 10, five);
        require(store->flush(0ms), "Flush failed");
        stopStart = clock.now->wallMs;
    }
    clock.run(600'000);
    stopEnd = clock.now->wallMs;
    {
        const auto store = openStore(directory, clock, true);
        feed(*store, clock, 10, five);
        require(store->flush(0ms), "Flush failed");
        offStart = clock.now->wallMs;
    }
    clock.now->wallMs += 300'000;
    clock.now->uptimeMs = clock.now->awakeMs = 50'000;
    offEnd = clock.now->wallMs;
    const auto store = openStore(directory, clock, true, bootB);
    feed(*store, clock, 10, five);
    require(store->flush(0ms), "Flush failed");

    const auto raw = inspect(directory, baseDay);
    require(raw.sessions == 3 && raw.frames.size() == 12 && raw.frames[0].header.startMs == base && raw.frames[0].header.offsetMs == 2000
        && raw.frames[0].header.uptimeMs == 10'000'000 && raw.frames[0].header.awakeMs == 10'000'000 && raw.frames[1].header.offsetMs == 0
        && raw.frames[3].header.uptimeMs == 10'013'000 + hour && raw.frames[3].header.awakeMs == 10'013'000 && raw.frames[3].header.startMs == sleepEnd,
        "Frames do not carry the wall clock and both monotonic clocks of their first sample");
    bool truncated = true;
    const auto gaps = store->gaps(base, clock.now->wallMs, 0, 16, &truncated);
    require(gaps.size() == 4 && !truncated, "Four gaps were expected");
    require(gaps[0].startMs == sleepStart && gaps[0].endMs == sleepEnd && gaps[0].reason == GapReason::sleep && gaps[0].sleptMs == hour
        && (gaps[0].flags & gapSlept), "The sleep was not reported with its length");
    require(gaps[1].startMs == pauseStart && gaps[1].endMs == pauseEnd && gaps[1].reason == GapReason::notRecorded, "The pause was not reported");
    require(gaps[2].startMs == stopStart && gaps[2].endMs == stopEnd && gaps[2].reason == GapReason::notRunning, "The stopped application was not reported");
    require(gaps[3].startMs == offStart && gaps[3].endMs == offEnd && gaps[3].reason == GapReason::powerOff, "The restart was not reported");
    require(store->gaps(base, clock.now->wallMs, 60'000, 16).size() == 3, "The minimum length does not filter gaps");
    require(store->gaps(base, clock.now->wallMs, 0, 2, &truncated).size() == 2 && truncated, "A cut list of gaps is not marked");
    const auto clipped = store->gaps(sleepStart + 60'000, sleepStart + 120'000, 0, 4);
    require(clipped.size() == 1 && clipped[0].startMs == sleepStart + 60'000 && clipped[0].endMs == sleepStart + 120'000 && clipped[0].reason == GapReason::sleep,
        "A gap around the whole range is not clipped to it");
    const auto buckets = read(*store, cpuKey, sleepStart - 5000, sleepStart + 10'000, 3);
    require(buckets[0].state == BucketState::valid && buckets[1].state == BucketState::noData && buckets[2].state == BucketState::noData,
        "A gap was read as values");

    // One missing frame is bridged, two are a gap.
    const auto bridged = root.make(L"bridge");
    FakeClock second(base);
    const auto other = openStore(bridged, second, true);
    frame(*other, second, 10);
    frame(*other, second, 20);
    second.run(5000);
    frame(*other, second, 40);
    second.run(10'000);
    frame(*other, second, 50);
    require(other->flush(0ms), "Flush failed");
    const auto line = read(*other, cpuKey, base, base + 35'000, 7);
    require(line[2].state == BucketState::valid && line[2].coveragePermille == 0 && about(line[2].average, 30) && line[3].coveragePermille == 1000
        && line[4].state == BucketState::noData && line[5].state == BucketState::noData && line[6].state == BucketState::valid,
        "A single missing frame is not drawn through or a longer hole is");
    const auto holes = other->gaps(base, base + 35'000, 0, 8);
    require(holes.size() == 1 && holes[0].startMs == base + 20'000 && holes[0].endMs == base + 30'000 && holes[0].reason == GapReason::notRecorded,
        "A single missing frame was reported or a longer hole was not");
    std::cout << "PASS history store: three clocks, sleep, restart, stopped application, pause, bridged frame\n";
}

/// Writes a small day and returns its bytes; used as the starting point of the damage tests.
std::vector<std::byte> sampleDay(const fs::path& directory, int frames)
{
    clear(directory);
    FakeClock clock(base);
    {
        const auto store = openStore(directory, clock, true);
        for (int index = 0; index < frames; ++index) {
            const ProcessSample processes[]{process(100, L"alpha.exe", index, 1e6), process(200 + index, L"short.exe", 1, 2)};
            store->submitProcesses(processes);
            frame(*store, clock, 100 + index);
        }
        require(store->flush(0ms), "Flush failed");
    }
    fs::remove(directory / files::lockName);
    return readBytes(dayPath(directory, baseDay));
}

/// What a reader must see of a day whose valid part ends after the given number of frames.
void requireFrames(const fs::path& directory, std::size_t frames, const char* message)
{
    FakeClock clock(base);
    const auto reader = openStore(directory, clock, false);
    const auto info = reader->info();
    require(info.days == 1 && info.lastMs == (frames ? base + static_cast<std::int64_t>(frames) * 5000 : 0), message);
    const auto buckets = read(*reader, cpuKey, base, base + 60'000, 12);
    for (std::size_t index = 0; index < 12; ++index)
        require(index < frames ? buckets[index].state == BucketState::valid && buckets[index].average == 100.0 + static_cast<double>(index)
            : buckets[index].state == BucketState::noData, message);
    if (frames) {
        const auto last = reader->processesAt(base + static_cast<std::int64_t>(frames) * 5000 - 1, 0);
        require(last.found && entryOf(last, 100).average[0] == static_cast<double>(frames - 1), message);
    }
}

/// A writer that starts later the same day must leave a file in which every record is valid.
std::size_t appendAfter(const fs::path& directory, WriterState expected, const char* message)
{
    FakeClock clock(base + 3'600'000);
    {
        const auto writer = openStore(directory, clock, true);
        frame(*writer, clock, 77);
        writer->flush(0ms);
        require(writer->status().state == expected, message);
    }
    fs::remove(directory / files::lockName);
    const auto raw = inspect(directory, baseDay);
    if (expected != WriterState::running) return 0;
    require(raw.check == format::HeaderCheck::valid && raw.validEnd == raw.size && !raw.frames.empty() && raw.frames.back().header.startMs == base + 3'600'000, message);
    return raw.frames.size();
}

void killRecovery(const TempRoot& root)
{
    const auto directory = root.make(L"kill");
    const auto bytes = sampleDay(directory, 6);
    const auto original = inspect(directory, baseDay);
    require(original.frames.size() == 6 && original.validEnd == bytes.size(), "The sample day is not what the test expects");
    std::size_t cuts = 0;
    const auto run = [&](std::size_t cut) {
        clear(directory);
        writeBytes(dayPath(directory, baseDay), std::span(bytes).first(cut));
        std::size_t frames = 0;
        std::uint64_t valid = cut >= format::headerSize ? format::headerSize : 0;
        for (const auto& entry : original.frames) if (entry.end <= cut) ++frames;
        for (const auto end : original.recordEnds) if (end <= cut) valid = end;
        requireFrames(directory, frames, "A file cut at an arbitrary byte lost complete frames or returned a partial one");
        require(appendAfter(directory, WriterState::running, "A writer could not continue a file cut at an arbitrary byte") == frames + 1,
            "Reopening a cut file lost complete frames");
        const auto after = readBytes(dayPath(directory, baseDay));
        require(after.size() > valid && std::equal(bytes.begin(), bytes.begin() + static_cast<std::ptrdiff_t>(valid), after.begin()),
            "Reopening a cut file changed the records before the cut");
        ++cuts;
    };
    for (std::size_t cut = 0; cut <= format::headerSize + 8; ++cut) run(cut);
    for (auto cut = static_cast<std::size_t>(original.frames[3].end); cut <= bytes.size(); ++cut) run(cut);
    std::cout << "PASS history store: reopening after a kill at " << cuts << " byte offsets, truncated tail\n";
}

void flippedBytes(const TempRoot& root)
{
    const auto directory = root.make(L"flip");
    const auto bytes = sampleDay(directory, 6);
    const auto original = inspect(directory, baseDay);
    std::size_t unsupported = 0;
    for (std::size_t offset = 0; offset < bytes.size(); ++offset) {
        auto damaged = bytes;
        damaged[offset] ^= std::byte{0xA5};
        clear(directory);
        writeBytes(dayPath(directory, baseDay), damaged);
        std::size_t frames = 0;
        if (offset >= format::headerSize) for (const auto& entry : original.frames) if (entry.end <= offset) ++frames;
        requireFrames(directory, frames, "A changed byte was not confined to the record that holds it");
        // Reopening for writing is checked on every byte of the header and on every fifth byte after it.
        if (offset >= format::headerSize && offset % 5) continue;
        // A version above the known one is left alone; every other header damage starts the file again.
        if (offset == 8 || offset == 9) {
            appendAfter(directory, WriterState::failed, "A file of a newer format was written to");
            require(readBytes(dayPath(directory, baseDay)) == damaged, "A file of a newer format was changed");
            ++unsupported;
        } else require(appendAfter(directory, WriterState::running, "A writer could not continue a damaged file") == frames + 1,
            "Reopening a damaged file kept a record after the damage or lost one before it");
    }
    require(unsupported == 2, "The version field was not exercised");
    std::cout << "PASS history store: one changed byte at each of " << bytes.size() << " offsets\n";
}

/// A day file assembled record by record, so that a test can place a hostile record with a correct checksum.
struct Crafted {
    std::vector<std::byte> bytes;
    format::Writer writer{bytes};
    int frames{};

    explicit Crafted(const format::Header& header = defaultHeader())
    {
        std::array<std::byte, format::headerSize> encoded{};
        format::encodeHeader(header, encoded);
        bytes.assign(encoded.begin(), encoded.end());
        format::encodeSession(writer, {42, bootA, {base, 1000, 1000}});
        format::encodeSeries(writer, 0, {cpuKey, L""});
        format::encodeString(writer, 0, L"alpha.exe");
        format::encodeProcess(writer, 0, {0, identity(100)});
    }
    static format::Header defaultHeader()
    {
        format::Header header;
        header.day = baseDay;
        header.metricCount = 2;
        header.metrics[0] = 1; header.metrics[1] = 2;
        return header;
    }
    format::FrameHeader nextHeader() const
    {
        format::FrameHeader header;
        header.startMs = base + frames * 5000ll;
        header.durationMs = 5000;
        header.uptimeMs = header.awakeMs = 1000 + frames * 5000ull;
        header.nominalCount = 1;
        header.processSubmissions = 1;
        return header;
    }
    void good()
    {
        const format::SeriesValue series[]{{SampleState::valid, 100.0 + frames, 100.0 + frames, 1}};
        format::ProcessValue entry;
        entry.samples = 1; entry.validMask = 3;
        entry.average[0] = entry.maximum[0] = frames;
        format::encodeFrame(writer, nextHeader(), series, std::span(&entry, 1), 2);
        ++frames;
    }
    /// A frame record whose fixed part is the given header and whose streams are the given bytes.
    void rawFrame(const format::FrameHeader& header, std::span<const std::byte> series, std::span<const std::byte> processes, std::uint16_t reserved = 0)
    {
        const auto record = writer.begin(format::RecordType::frame);
        writer.i64(header.startMs); writer.u32(header.durationMs); writer.u32(header.offsetMs);
        writer.u64(header.uptimeMs); writer.u64(header.awakeMs);
        writer.u16(header.nominalCount); writer.u16(header.seriesCount); writer.u16(header.processCount);
        writer.u16(header.processSubmissions); writer.u16(header.seriesBytes); writer.u16(reserved);
        writer.bytes(series); writer.bytes(processes);
        writer.end(record);
    }
    template<class Fill> void record(format::RecordType type, Fill&& fill)
    {
        const auto started = writer.begin(type);
        fill(writer);
        writer.end(started);
    }
};

std::vector<std::byte> stream(std::initializer_list<unsigned> values)
{
    std::vector<std::byte> bytes;
    for (const auto item : values) bytes.push_back(static_cast<std::byte>(item));
    return bytes;
}

void hostileRecords(const TempRoot& root)
{
    const auto directory = root.make(L"hostile");
    unsigned cases = 0;
    // Two good frames, the hostile record, one more good frame: only the first two may be read.
    const auto expect = [&](const char* message, const std::function<void(Crafted&)>& hostile) {
        Crafted file;
        file.good(); file.good();
        hostile(file);
        file.good();
        clear(directory);
        writeBytes(dayPath(directory, baseDay), file.bytes);
        requireFrames(directory, 2, message);
        require(appendAfter(directory, WriterState::running, message) == 3, message);
        ++cases;
    };
    const auto oneSeries = stream({0x08, 0x10, 0x27}), oneProcess = stream({0x00, 0x01, 0x11});
    const auto frameWith = [&](const std::function<void(format::FrameHeader&)>& change, std::span<const std::byte> series, std::span<const std::byte> processes) {
        return [=](Crafted& file) {
            auto header = file.nextHeader();
            header.seriesCount = 1; header.processCount = 1; header.seriesBytes = static_cast<std::uint16_t>(series.size());
            change(header);
            file.rawFrame(header, series, processes);
        };
    };
    {
        // The raw frame builder itself must produce a frame that is accepted, or the cases below prove nothing.
        Crafted file;
        file.good();
        frameWith([](format::FrameHeader&) {}, oneSeries, oneProcess)(file);
        clear(directory);
        writeBytes(dayPath(directory, baseDay), file.bytes);
        const auto raw = inspect(directory, baseDay);
        require(raw.frames.size() == 2 && raw.validEnd == raw.size, "The hand-built frame is not valid, so the hostile cases would prove nothing");
    }
    expect("A frame claiming 60000 series was accepted", frameWith([](format::FrameHeader& header) { header.seriesCount = 60000; }, oneSeries, oneProcess));
    expect("A frame claiming more series than are defined was accepted", frameWith([](format::FrameHeader& header) { header.seriesCount = 2; }, stream({0x08, 0x10, 0x27, 0x08, 0x10, 0x27}), oneProcess));
    expect("A frame claiming 65535 processes was accepted", frameWith([](format::FrameHeader& header) { header.processCount = 65535; }, oneSeries, oneProcess));
    expect("A frame with fewer process entries than it claims was accepted", frameWith([](format::FrameHeader& header) { header.processCount = 2; }, oneSeries, oneProcess));
    expect("A series stream longer than the frame was accepted", frameWith([](format::FrameHeader& header) { header.seriesBytes = 60000; }, oneSeries, oneProcess));
    expect("A frame without a duration was accepted", frameWith([](format::FrameHeader& header) { header.durationMs = 0; }, oneSeries, oneProcess));
    expect("A frame lasting weeks was accepted", frameWith([](format::FrameHeader& header) { header.durationMs = 4'000'000'000u; }, oneSeries, oneProcess));
    expect("A frame before 1970 was accepted", frameWith([](format::FrameHeader& header) { header.startMs = -5000; }, oneSeries, oneProcess));
    expect("A frame of another day was accepted", frameWith([](format::FrameHeader& header) { header.startMs += dayMs; }, oneSeries, oneProcess));
    expect("A frame that runs past midnight was accepted", frameWith([](format::FrameHeader& header) { header.startMs = at(baseDay + 1) - 1000; }, oneSeries, oneProcess));
    expect("A first sample outside its frame was accepted", frameWith([](format::FrameHeader& header) { header.offsetMs = 5000; }, oneSeries, oneProcess));
    expect("A frame without samples was accepted", frameWith([](format::FrameHeader& header) { header.nominalCount = 0; }, oneSeries, oneProcess));
    expect("A run past the last series was accepted", frameWith([](format::FrameHeader&) {}, stream({0x0f}), oneProcess));
    expect("A value cut off in the series stream was accepted", frameWith([](format::FrameHeader&) {}, stream({0x10, 0x00}), oneProcess));
    expect("Bytes after the last series were accepted", frameWith([](format::FrameHeader&) {}, stream({0x08, 0x10, 0x27, 0x00}), oneProcess));
    expect("A sample count of zero was accepted", frameWith([](format::FrameHeader&) {}, stream({0x88, 0x00, 0x10, 0x27}), oneProcess));
    expect("A number that is not finite was accepted", frameWith([](format::FrameHeader&) {}, stream({0x10, 0x00, 0x00, 0x80, 0x7f}), oneProcess));
    expect("An unknown maximum encoding was accepted", frameWith([](format::FrameHeader&) {}, stream({0x68, 0x10, 0x27}), oneProcess));
    expect("An undefined process was accepted", frameWith([](format::FrameHeader&) {}, oneSeries, stream({0xc0, 0x84, 0x3d, 0x01, 0x11})));
    expect("A process without samples was accepted", frameWith([](format::FrameHeader&) {}, oneSeries, stream({0x00, 0x00, 0x11})));
    expect("A number longer than 32 bits was accepted", frameWith([](format::FrameHeader&) {}, oneSeries, stream({0x80, 0x80, 0x80, 0x80, 0x80, 0x01, 0x01, 0x11})));
    expect("An unknown process value encoding was accepted", frameWith([](format::FrameHeader&) {}, oneSeries, stream({0x00, 0x01, 0x1d})));
    expect("Bytes after the last process were accepted", frameWith([](format::FrameHeader&) {}, oneSeries, stream({0x00, 0x01, 0x11, 0x00})));
    expect("A frame with its reserved field set was accepted", [&](Crafted& file) {
        auto header = file.nextHeader();
        header.seriesCount = 1; header.processCount = 1; header.seriesBytes = 3;
        file.rawFrame(header, oneSeries, oneProcess, 1);
    });
    const auto series = [](std::uint16_t index, std::uint8_t reserved, std::uint16_t resource, std::size_t actual) {
        return [=](Crafted& file) {
            file.record(format::RecordType::series, [&](format::Writer& writer) {
                writer.u16(index); writer.u8(0); writer.u8(reserved); writer.u32(0); writer.u32(0);
                writer.u16(resource); writer.u16(0); writer.u16(0);
                writer.text(std::wstring(actual, L'x'));
            });
        };
    };
    expect("A series out of sequence was accepted", series(5, 0, 1, 1));
    expect("A series with its reserved byte set was accepted", series(1, 1, 1, 1));
    expect("A series claiming a 60000 unit name was accepted", series(1, 0, 60000, 4));
    expect("A series name longer than the limit was accepted", series(1, 0, 1025, 1025));
    expect("A series record longer than its fields was accepted", series(1, 0, 1, 3));
    const auto text = [](std::uint32_t index, std::size_t units, bool odd) {
        return [=](Crafted& file) {
            file.record(format::RecordType::string, [&](format::Writer& writer) {
                writer.u32(index); writer.text(std::wstring(units, L'n'));
                if (odd) writer.u8(0);
            });
        };
    };
    expect("A string out of sequence was accepted", text(7, 3, false));
    expect("A name of 261 units was accepted", text(1, 261, false));
    expect("A string of an odd number of bytes was accepted", text(1, 3, true));
    const auto definition = [](std::uint32_t index, std::uint32_t name, std::uint8_t kind, std::uint8_t reserved) {
        return [=](Crafted& file) {
            file.record(format::RecordType::process, [&](format::Writer& writer) {
                writer.u32(index); writer.u32(name); writer.u64(1); writer.u64(2); writer.u32(300);
                writer.u8(kind); writer.u8(reserved); writer.u16(0); writer.u64(9);
            });
        };
    };
    expect("A process out of sequence was accepted", definition(3, 0, 1, 0));
    expect("A process naming an undefined string was accepted", definition(1, 4'000'000'000u, 1, 0));
    expect("An unknown generation kind was accepted", definition(1, 0, 9, 0));
    expect("A process with its reserved bytes set was accepted", definition(1, 0, 1, 1));
    expect("A session of the wrong size was accepted", [](Crafted& file) {
        file.record(format::RecordType::session, [](format::Writer& writer) { writer.u64(1); writer.u64(2); });
    });
    const auto head = [](std::uint32_t value, std::size_t payload) {
        return [=](Crafted& file) {
            // The checksum is right for the bytes that follow; the type or the length is what must be refused.
            const std::vector<std::byte> body(payload, std::byte{0x5a});
            const auto crc = format::crc32c(body, format::crc32c(std::as_bytes(std::span(&value, 1))));
            file.writer.u32(value); file.writer.u32(crc); file.writer.bytes(body);
        };
    };
    expect("Record type 0 was accepted", head(16u << 8, 16));
    expect("Record type 6 was accepted", head(6u | 16u << 8, 16));
    expect("Record type 255 was accepted", head(255u | 16u << 8, 16));
    expect("A record claiming 16 MiB was accepted", head(5u | 0xffffffu << 8, 64));
    expect("A record one byte over the limit was accepted", head(5u | (format::maximumRecord + 1) << 8, format::maximumRecord + 1));
    expect("A record with a wrong checksum was accepted", [](Crafted& file) {
        file.good();
        file.bytes[file.bytes.size() - 1] ^= std::byte{1};
        --file.frames;
    });

    // Limits that only a long run of valid records reaches.
    const auto flood = [&](const char* message, std::size_t accepted, const std::function<void(Crafted&, std::uint32_t)>& one, const std::function<std::size_t(const RawFile&)>& count) {
        Crafted file;
        file.good(); file.good();
        for (std::uint32_t index = 1; index <= accepted + 2; ++index) one(file, index);
        file.good();
        clear(directory);
        writeBytes(dayPath(directory, baseDay), file.bytes);
        const auto raw = inspect(directory, baseDay);
        require(count(raw) == accepted && raw.frames.size() == 2, message);
        requireFrames(directory, 2, message);
        ++cases;
    };
    flood("More series than the limit were accepted", maximumSeries, [](Crafted& file, std::uint32_t index) {
        format::encodeSeries(file.writer, static_cast<std::uint16_t>(index), {key(HistoryChannel::primary, L"s" + std::to_wstring(index)), L""});
    }, [](const RawFile& raw) { return raw.tables.series.size(); });
    flood("More strings than the limit were accepted", format::maximumStrings, [](Crafted& file, std::uint32_t index) {
        format::encodeString(file.writer, index, L"p");
    }, [](const RawFile& raw) { return raw.tables.strings.size(); });

    // Headers that are well formed in their checksum and wrong in their content.
    const auto header = [&](const char* message, const std::function<void(format::Header&)>& change, std::size_t patch = SIZE_MAX, unsigned patched = 0) {
        auto fields = Crafted::defaultHeader();
        change(fields);
        Crafted file(fields);
        if (patch != SIZE_MAX) {
            file.bytes[patch] = static_cast<std::byte>(patched);
            const auto crc = format::crc32c(std::span(file.bytes).first(format::headerSize - 4));
            std::memcpy(file.bytes.data() + format::headerSize - 4, &crc, sizeof(crc));
        }
        file.good();
        clear(directory);
        writeBytes(dayPath(directory, baseDay), file.bytes);
        FakeClock clock(base);
        const auto reader = openStore(directory, clock, false);
        const auto info = reader->info();
        require(info.days == 1 && info.unreadableDays == 1 && info.lastMs == 0 && !reader->days()[0].readable
            && read(*reader, cpuKey, base, base + 5000, 1)[0].state == BucketState::noData, message);
        ++cases;
    };
    header("A header of another day was read", [](format::Header& fields) { fields.day = baseDay + 1; });
    header("A header with a date that does not exist was read", [](format::Header& fields) { fields.day = 20311340; });
    header("A header with unknown flags was read", [](format::Header& fields) { fields.flags = 0x80; });
    header("A header without a frame length was read", [](format::Header& fields) { fields.frameSeconds = 0; });
    header("A header claiming 17 process metrics was read", [](format::Header&) {}, 24, 17);
    header("A header with its reserved bytes set was read", [](format::Header&) {}, 25, 1);
    header("A header of another size was read", [](format::Header&) {}, 10, 128);
    header("A header with metric ids past its count was read", [](format::Header&) {}, 28 + 2 * 5, 9);
    std::cout << "PASS history store: " << cases << " records and headers with hostile counts, lengths and indexes\n";
}

void randomDamage(const TempRoot& root)
{
    const auto source = root.make(L"random-source"), directory = root.make(L"random");
    FakeClock clock(base);
    {
        const auto store = openStore(source, clock, true);
        for (int index = 0; index < 40; ++index) {
            std::vector<SeriesSample> samples;
            static const std::wstring names[]{L"cpu", L"memory", L"disk-0", L"disk-1", L"net-0", L"gpu-0"};
            for (std::size_t item = 0; item < std::size(names); ++item) samples.push_back(value(HistoryChannel::primary, names[item], index * 3.5 + static_cast<double>(item) * 1000));
            store->submitSeries(samples);
            const ProcessSample processes[]{process(100, L"alpha.exe", index, 1e6), process(200 + index % 7, L"worker.exe", 1, 2), process(300, L"gamma.exe", 3, 4)};
            store->submitProcesses(processes);
            clock.run(frameMilliseconds);
            store->pump();
        }
        require(store->flush(0ms), "Flush failed");
    }
    const auto original = readBytes(dayPath(source, baseDay));
    std::mt19937 random(20310310);
    const auto below = [&](std::size_t limit) { return static_cast<std::size_t>(random() % std::max<std::size_t>(limit, 1)); };
    unsigned readable = 0, unreadable = 0, appended = 0;
    for (int round = 0; round < 600; ++round) {
        auto bytes = original;
        for (auto changes = 1 + below(4); changes; --changes) {
            const auto position = below(bytes.size()), length = std::min(1 + below(64), bytes.size() - position);
            switch (below(7)) {
            case 0: if (!bytes.empty()) bytes[position] ^= static_cast<std::byte>(1u << below(8)); break;
            case 1: for (std::size_t i = 0; i < length; ++i) bytes[position + i] = static_cast<std::byte>(random()); break;
            case 2: bytes.resize(position); break;
            case 3: for (auto extra = 1 + below(300); extra; --extra) bytes.push_back(static_cast<std::byte>(random())); break;
            case 4: std::fill_n(bytes.begin() + static_cast<std::ptrdiff_t>(position), length, std::byte{}); break;
            case 5: {
                const std::vector<std::byte> slice(bytes.begin() + static_cast<std::ptrdiff_t>(position), bytes.begin() + static_cast<std::ptrdiff_t>(position + length));
                bytes.insert(bytes.begin() + static_cast<std::ptrdiff_t>(below(bytes.size() + 1)), slice.begin(), slice.end());
                break;
            }
            default: if (!bytes.empty()) bytes[position] = std::byte{0xff}; break;
            }
        }
        clear(directory);
        writeBytes(dayPath(directory, baseDay), bytes);
        {
            FakeClock later(base + 400'000);
            const auto reader = openStore(directory, later, false);
            const auto info = reader->info();
            require(info.days == 1 && info.lastMs <= base + 200'000 && (info.lastMs == 0 || info.firstMs >= base), "A damaged file produced a time that was never written");
            info.lastMs ? ++readable : ++unreadable;
            for (const auto& series : reader->series(base, base + 200'000)) {
                for (const auto& bucket : read(*reader, series.key, base, base + 200'000, 40)) {
                    require(bucket.state != BucketState::valid || (std::isfinite(bucket.average) && bucket.minimum <= bucket.average + 1e-6
                        && bucket.average <= bucket.maximum + 1e-6 && bucket.maximum <= 5000 + 40 * 3.5 && bucket.coveragePermille <= 1000),
                        "A damaged file produced a value that was never written");
                }
            }
            for (const auto time : {base + 1000, base + 99'000, base + 199'000}) {
                const auto instant = reader->processesAt(time, 30'000);
                for (const auto& entry : instant.processes)
                    require(entry.name.size() <= format::maximumName && entry.average[0] <= 40 && entry.average[1] <= 1e6, "A damaged file produced a process that was never written");
            }
            const auto top = reader->topProcesses(base, base + 200'000, 1, ProcessOrder::total, 16);
            require(top.processes.size() <= 16 && reader->gaps(base, base + 200'000, 0, 64).size() <= 64, "A damaged file produced more results than were asked for");
        }
        if (round % 3) continue;
        FakeClock later(base + 3'600'000);
        const auto writer = openStore(directory, later, true);
        frame(*writer, later, 77);
        writer->flush(0ms);
        const auto state = writer->status().state;
        require(state == WriterState::running || state == WriterState::failed, "A damaged file put the writer into an unexpected state");
        if (state != WriterState::running) continue;
        const auto raw = inspect(directory, baseDay);
        require(raw.check == format::HeaderCheck::valid && raw.validEnd == raw.size && !raw.frames.empty(), "A writer left invalid records in a damaged file");
        ++appended;
    }
    require(readable > 100 && unreadable > 20 && appended > 150, "Random damage did not cover both readable and unreadable files");
    std::cout << "PASS history store: 600 randomly damaged files (" << readable << " partly readable, " << unreadable << " unreadable, "
        << appended << " continued by a writer)\n";
}

void clockJumps(const TempRoot& root)
{
    const auto directory = root.make(L"jumps");
    FakeClock clock(base);
    const auto store = openStore(directory, clock, true);
    const auto ramp = [](int second) { return static_cast<double>(second); };
    feed(*store, clock, 12, ramp);
    // Forward by two hours in the middle of a frame: the frame in progress is written under its own time.
    clock.now->wallMs += 2 * 3'600'000;
    const auto forward = clock.now->wallMs;
    feed(*store, clock, 10, ramp);
    require(store->flush(0ms), "Flush failed");
    auto status = store->status();
    require(status.framesWritten == 6 && status.framesDropped == 0, "A clock set forward lost a frame");
    auto buckets = read(*store, cpuKey, base, base + 15'000, 3);
    require(about(buckets[2].average, 10.5) && about(buckets[2].maximum, 11), "The frame in progress at the jump was not kept");
    const auto gaps = store->gaps(base, forward + 10'000, 0, 8);
    require(gaps.size() == 1 && gaps[0].startMs == base + 15'000 && gaps[0].endMs == format::floorDivide(forward, 5000) * 5000
        && gaps[0].reason == GapReason::clockChange && (gaps[0].flags & gapClockChanged), "A clock set forward is not reported as such");

    // Back by an hour: frames continue at the earlier time in the same file, nothing is overwritten.
    clock.now->wallMs -= 3'600'000;
    const auto back = clock.now->wallMs;
    feed(*store, clock, 10, ramp);
    require(store->flush(0ms), "Flush failed");
    status = store->status();
    const auto raw = inspect(directory, baseDay);
    require(status.framesWritten == 9 && raw.frames.size() == 9 && raw.validEnd == raw.size && raw.frames[6].header.startMs < raw.frames[5].header.startMs,
        "A clock set back lost or damaged frames");
    buckets = read(*store, cpuKey, format::floorDivide(back, 5000) * 5000, format::floorDivide(back, 5000) * 5000 + 5000, 1);
    require(buckets[0].state == BucketState::valid, "Frames written after the clock was set back cannot be read");
    buckets = read(*store, cpuKey, format::floorDivide(forward, 5000) * 5000 + 5000, format::floorDivide(forward, 5000) * 5000 + 10'000, 1);
    require(buckets[0].state == BucketState::valid, "Frames written before the clock was set back cannot be read");

    // Back across midnight: the earlier day gets its own file.
    clock.now->wallMs -= dayMs;
    feed(*store, clock, 10, ramp);
    require(store->flush(0ms), "Flush failed");
    const auto earlier = inspect(directory, 20310309);
    require(earlier.frames.size() >= 2 && earlier.validEnd == earlier.size && store->status().framesDropped == 0 && store->info().days == 2,
        "A clock set back across midnight did not continue in the earlier day");
    // And forward again into the first day: its file is continued, not replaced.
    clock.now->wallMs += dayMs;
    feed(*store, clock, 10, ramp);
    require(store->flush(0ms), "Flush failed");
    const auto again = inspect(directory, baseDay);
    require(again.frames.size() >= raw.frames.size() + 2 && again.validEnd == again.size && again.sessions == 2
        && std::equal(raw.frames.begin(), raw.frames.end(), again.frames.begin(), [](const RawFrame& left, const RawFrame& right) {
            return left.offset == right.offset && left.header.startMs == right.header.startMs; }),
        "Returning to a day replaced what it already held");
    std::cout << "PASS history store: clock set forward, back, across midnight\n";
}

std::vector<SeriesSample> wide(std::vector<std::wstring>& names, int count, double number)
{
    if (names.empty()) for (int index = 0; index < count; ++index) names.push_back(L"series-" + std::to_wstring(index));
    std::vector<SeriesSample> samples;
    for (int index = 0; index < count; ++index) samples.push_back(value(HistoryChannel::primary, names[index], number + index * 1000.5));
    return samples;
}

void retention(const TempRoot& root)
{
    {
        const auto directory = root.make(L"retention-days");
        FakeClock clock(at(20310101, 12));
        auto settings = settingsFor(true);
        settings.mergeAfterDays = 0;
        const auto store = openStore(directory, clock, settings);
        for (int day = 0; day <= 40; ++day) {
            frame(*store, clock, day);
            frame(*store, clock, day);
            if (day < 40) clock.run(dayMs - 10'000);
        }
        require(store->flush(0ms) && store->info().days == 41, "41 days were expected");
        require(store->maintain(), "Maintenance did not finish");
        const auto info = store->info();
        require(info.days == 31 && info.firstDay == 20310111 && info.lastDay == 20310210 && store->status().daysDeleted == 10, "Days older than the limit were not deleted");
        require(read(*store, cpuKey, at(20310111, 12), at(20310111, 12) + 10'000, 1)[0].average == 10, "The oldest kept day cannot be read");
        settings.retentionDays = 3;
        store->configure(settings);
        require(store->maintain() && store->info().days == 4 && store->info().firstDay == 20310207, "A shorter limit was not applied");
        require(store->deleteBefore(20310209).deletedFiles == 2 && store->info().firstDay == 20310209, "Deleting before a day removed the wrong files");
        frame(*store, clock, 1);
        require(store->flush(0ms) && store->status().state == WriterState::running, "The writer stopped after days were deleted");
        std::ofstream(directory / L"notes.txt") << "keep";
        std::ofstream(directory / L"nkh-2031021.dat") << "keep";
        std::ofstream(directory / L"nkh-20310209.dat.bak") << "keep";
        const auto removed = store->deleteAll();
        require(removed.deletedFiles == 2 && removed.failedFiles == 0 && removed.deletedBytes > 0 && store->info().days == 0, "Deleting everything left day files behind");
        require(fs::exists(directory / L"notes.txt") && fs::exists(directory / L"nkh-2031021.dat") && fs::exists(directory / L"nkh-20310209.dat.bak"),
            "Deleting everything removed a file that is not the store's");
        frame(*store, clock, 2);
        require(store->flush(0ms) && store->info().days == 1 && read(*store, cpuKey, clock.now->wallMs - 5000, clock.now->wallMs, 1)[0].average == 2,
            "The writer did not start a new file after everything was deleted");
    }
    {
        const auto directory = root.make(L"retention-size");
        FakeClock clock(at(20310101, 12));
        auto settings = settingsFor(true);
        settings.mergeAfterDays = 0;
        settings.retentionBytes = 1u << 20;
        const auto store = openStore(directory, clock, settings);
        std::vector<std::wstring> names;
        for (int day = 0; day < 12; ++day) {
            for (int index = 0; index < 100; ++index) {
                store->submitSeries(wide(names, 300, day));
                clock.run(frameMilliseconds);
                store->pump();
            }
            if (day < 11) clock.run(dayMs - 100 * frameMilliseconds);
        }
        require(store->flush(0ms), "Flush failed");
        const auto before = store->days();
        require(before.size() == 12 && store->info().bytes > (3u << 19), "The size test needs more than the limit on disk");
        require(store->maintain(), "Maintenance did not finish");
        const auto after = store->days();
        // The oldest days go, one at a time, until the rest fits.
        std::size_t kept = before.size();
        std::uint64_t total = 0;
        for (const auto& entry : before) total += entry.bytes;
        while (kept > 1 && total > settings.retentionBytes) total -= before[before.size() - kept--].bytes;
        require(kept > 1 && kept < before.size() && after.size() == kept && store->info().bytes == total
            && std::equal(after.rbegin(), after.rend(), before.rbegin(), [](const DayInfo& left, const DayInfo& right) { return left.day == right.day && left.bytes == right.bytes; }),
            "The size limit did not delete exactly the oldest days");
        // Today alone above the limit stays.
        for (int index = 0; index < 800; ++index) {
            store->submitSeries(wide(names, 300, index));
            clock.run(frameMilliseconds);
            store->pump();
        }
        require(store->flush(0ms) && store->maintain(), "Maintenance did not finish");
        const auto last = store->days();
        require(last.size() == 1 && last[0].day == before.back().day && last[0].bytes > settings.retentionBytes, "Today was deleted or older days were kept above the limit");
    }
    {
        const auto directory = root.make(L"retention-jump");
        FakeClock clock(at(20310101, 12));
        auto settings = settingsFor(true);
        settings.mergeAfterDays = 0;
        const auto store = openStore(directory, clock, settings);
        for (int day = 0; day < 5; ++day) {
            frame(*store, clock, day);
            clock.run(dayMs - frameMilliseconds);
        }
        // The date jumps two months ahead: nothing may be aged out on the word of a clock that was just set.
        clock.now->wallMs += 60 * dayMs;
        frame(*store, clock, 9);
        require(store->flush(0ms) && store->maintain() && store->info().days == 6 && store->status().daysDeleted == 0, "A clock set ahead deleted history at once");
        clock.now->wallMs -= 60 * dayMs;
        clock.run(3'700'000);
        store->pump();
        require(store->maintain() && store->info().days == 6, "History was deleted although the clock was put right");
        clock.now->wallMs += 60 * dayMs;
        store->pump();
        clock.run(3'700'000);
        store->pump();
        require(store->maintain() && store->info().days == 1 && store->status().daysDeleted == 5, "A date that stayed changed for an hour was not applied");
    }
    std::cout << "PASS history store: retention by days and by size, today kept, set clock, delete before and all\n";
}

void merging(const TempRoot& root)
{
    const std::uint32_t day = 20310301;
    const auto start = at(day, 8);
    const auto memoryKey = key(HistoryChannel::primary, L"memory"), shortKey = key(HistoryChannel::primary, L"short"), deadKey = key(HistoryChannel::primary, L"dead");
    const auto record = [&](HistoryStore& store, FakeClock& clock, int firstMinute, int minutes) {
        for (int second = 0; second < minutes * 60; ++second) {
            const int minute = firstMinute + second / 60;
            std::vector<SeriesSample> samples{value(HistoryChannel::primary, L"cpu", 10.0 * minute + second % 5),
                value(HistoryChannel::primary, L"memory", 1e9 + minute * 1e6), value(HistoryChannel::primary, L"dead", 0, SampleState::unsupported)};
            if (minute < 5) samples.push_back(value(HistoryChannel::primary, L"short", 1));
            store.submitSeries(samples);
            std::vector<ProcessSample> processes{process(100, L"alpha.exe", 20 + minute, 1e8)};
            if (second % 2) processes.push_back(process(200, L"beta.exe", 5, 1));
            store.submitProcesses(processes);
            clock.run(1000);
            store.pump();
        }
    };
    {
        const auto directory = root.make(L"merge");
        FakeClock clock(start);
        const auto store = openStore(directory, clock, true);
        record(*store, clock, 0, 10);
        require(store->flush(0ms), "Flush failed");
        clock.sleep(30 * 60'000);
        record(*store, clock, 10, 5);
        require(store->flush(0ms), "Flush failed");
        const auto size = fs::file_size(dayPath(directory, day));
        const auto topBefore = store->topProcesses(start, start + 3'600'000, 1, ProcessOrder::total, 4);
        clock.run(8 * dayMs);
        frame(*store, clock, 1);
        require(store->flush(0ms) && store->maintain() && store->status().daysMerged == 1, "An old day was not merged");
        require(!fs::exists(dayPath(directory, day, true)), "The temporary file of a merge was left behind");
        const auto raw = inspect(directory, day);
        require(raw.check == format::HeaderCheck::valid && (raw.tables.header.flags & format::headerMerged) && raw.tables.header.frameSeconds == 60
            && raw.frames.size() == 15 && raw.validEnd == raw.size && raw.size * 5 < size && raw.sessions == 1, "The merged day is not one frame a minute");
        for (std::size_t index = 0; index < raw.frames.size(); ++index) {
            const auto& header = raw.frames[index].header;
            const auto expected = start + static_cast<std::int64_t>(index) * 60'000 + (index >= 10 ? 30 * 60'000 : 0);
            require(header.startMs == expected && header.durationMs == 60'000 && header.nominalCount == 60 && header.processSubmissions == 60
                && header.uptimeMs == 10'000'000 + static_cast<std::uint64_t>(expected - start)
                && header.awakeMs == 10'000'000 + index * 60'000ull, "A merged frame does not keep the time and clocks of its first frame");
        }
        const auto days = store->days();
        require(days[0].merged && days[0].frameSeconds == 60 && store->info().mergedDays == 1, "The day is not listed as merged");
        auto buckets = read(*store, cpuKey, start, start + 600'000, 10);
        for (int minute = 0; minute < 10; ++minute)
            require(buckets[minute].state == BucketState::valid && about(buckets[minute].average, 10.0 * minute + 2) && about(buckets[minute].maximum, 10.0 * minute + 4)
                && buckets[minute].coveragePermille == 1000, "A merged minute does not hold the average and maximum of its samples");
        buckets = read(*store, cpuKey, start, start + 600'000, 30);
        require(about(buckets[4].average, 12) && about(buckets[5].average, 12) && about(buckets[6].average, 22), "Narrow buckets over a merged day are wrong");
        require(about(read(*store, memoryKey, start, start + 600'000, 10)[7].average, 1e9 + 7e6, 64), "Large values did not survive merging");
        buckets = read(*store, shortKey, start, start + 600'000, 10);
        require(buckets[4].state == BucketState::valid && buckets[5].state == BucketState::noData, "A series that ended was extended by merging");
        buckets = read(*store, deadKey, start, start + 600'000, 2);
        require(buckets[0].state == BucketState::unavailable && buckets[0].sampleState == SampleState::unsupported, "An unavailable series changed state in merging");
        const auto gaps = store->gaps(start, start + 3'600'000, 0, 8);
        require(gaps.size() == 2 && gaps[0].startMs == start + 600'000 && gaps[0].endMs == start + 2'400'000 && gaps[0].reason == GapReason::sleep
            && gaps[0].sleptMs == 30 * 60'000, "The gap inside the day did not survive merging");
        require(gaps[1].startMs == start + 2'700'000 && gaps[1].endMs == start + 3'600'000 && gaps[1].reason == GapReason::notRecorded,
            "The time up to the next recorded day is not explained from that day's first frame");
        const auto instant = store->processesAt(start + 210'000, 0);
        require(instant.found && instant.startMs == start + 180'000 && instant.endMs == start + 240'000 && entryOf(instant, 100).average[0] == 23
            && entryOf(instant, 200).presenceMs == 30'000 && entryOf(instant, 200).samples == 30, "Processes of a merged minute are wrong");
        const auto topAfter = store->topProcesses(start, start + 3'600'000, 1, ProcessOrder::total, 4);
        require(topAfter.processes.size() == topBefore.processes.size() && topAfter.processes[0].identity.pid == 100
            && about(topAfter.processes[0].average[0], topBefore.processes[0].average[0], 0.02) && about(topAfter.processes[0].average[0], 27)
            && topAfter.processes[0].presenceMs == topBefore.processes[0].presenceMs && topAfter.processes[1].presenceMs == topBefore.processes[1].presenceMs,
            "Ranking changed when the day was merged");
        require(store->maintain() && store->status().daysMerged == 1, "A merged day was merged again");
    }
    {
        // Killed at every stage of the pass: the day file is whole before, and merged after the next run.
        const auto source = root.make(L"merge-source"), directory = root.make(L"merge-kill");
        FakeClock clock(start);
        {
            const auto store = openStore(source, clock, true);
            for (int index = 0; index < 2000; ++index) frame(*store, clock, index % 50);
            require(store->flush(0ms), "Flush failed");
        }
        const auto original = readBytes(dayPath(source, day));
        clock.run(8 * dayMs);
        unsigned interrupted = 0, leftovers = 0;
        for (std::size_t steps = 1; steps <= 12; ++steps) {
            clear(directory);
            writeBytes(dayPath(directory, day), original);
            {
                const auto store = openStore(directory, clock, true);
                if (!store->maintain(steps)) ++interrupted;
            }
            const auto bytes = readBytes(dayPath(directory, day));
            const auto raw = inspect(directory, day);
            require(bytes == original || ((raw.tables.header.flags & format::headerMerged) && raw.validEnd == raw.size), "An interrupted merge left a day file that is neither the old nor the new one");
            if (bytes == original && fs::exists(dayPath(directory, day, true))) ++leftovers;
            const auto store = openStore(directory, clock, true);
            require(store->maintain(), "Maintenance did not finish");
            const auto merged = inspect(directory, day);
            require((merged.tables.header.flags & format::headerMerged) && merged.validEnd == merged.size && merged.frames.size() == 167
                && !fs::exists(dayPath(directory, day, true)), "A merge did not complete after it had been interrupted");
            require(about(read(*store, cpuKey, start, start + 60'000, 1)[0].average, 5.5) && read(*store, cpuKey, start, start + 60'000, 1)[0].maximum == 11,
                "A day merged after an interruption holds wrong values");
        }
        require(interrupted >= 4 && leftovers >= 2, "The merge was never interrupted while its temporary file existed");

        // A temporary file left by a crash is not trusted to be complete.
        clear(directory);
        writeBytes(dayPath(directory, day), original);
        writeBytes(dayPath(directory, day, true), std::span(original).first(original.size() / 3));
        {
            const auto store = openStore(directory, clock, true);
            require(store->maintain() && inspect(directory, day).frames.size() == 167 && !fs::exists(dayPath(directory, day, true)), "A stale temporary file was used or kept");
        }

        // Another program holds the day file open and forbids replacing it: the day stays as it is and is merged later.
        clear(directory);
        writeBytes(dayPath(directory, day), original);
        const auto store = openStore(directory, clock, true);
        HANDLE blocker = CreateFileW(dayPath(directory, day).c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
        require(blocker != INVALID_HANDLE_VALUE, "The day file could not be held open");
        require(store->maintain() && store->status().daysMerged == 0, "A day held open by another program was reported as merged");
        CloseHandle(blocker);
        require(readBytes(dayPath(directory, day)) == original, "A merge that could not finish changed the day file");
        // A reader that allows replacing does not stand in the way and keeps reading the file it opened.
        blocker = CreateFileW(dayPath(directory, day).c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr);
        require(blocker != INVALID_HANDLE_VALUE, "The day file could not be held open");
        require(store->maintain() && store->status().daysMerged == 1, "A day held open by a reader was not merged");
        LARGE_INTEGER held{};
        require(GetFileSizeEx(blocker, &held) && static_cast<std::size_t>(held.QuadPart) == original.size(), "The reader's open file changed under it");
        CloseHandle(blocker);
        require(inspect(directory, day).frames.size() == 167, "The day was not replaced by its merged form");
    }
    {
        // The date jumps three weeks ahead: no day may be merged on the word of a clock that was just set.
        const auto directory = root.make(L"merge-jump");
        FakeClock clock(start);
        const auto store = openStore(directory, clock, true);
        for (int index = 0; index < 3; ++index) {
            for (int count = 0; count < 24; ++count) frame(*store, clock, index);
            clock.run(dayMs - 24 * frameMilliseconds);
        }
        require(store->flush(0ms) && store->maintain() && store->status().daysMerged == 0 && store->info().days == 3, "Three days at full resolution were expected");
        const std::vector<std::byte> recorded[]{readBytes(dayPath(directory, day)), readBytes(dayPath(directory, day + 1)), readBytes(dayPath(directory, day + 2))};
        const auto untouched = [&] {
            for (std::uint32_t index = 0; index < 3; ++index) if (readBytes(dayPath(directory, day + index)) != recorded[index]) return false;
            return true;
        };
        clock.now->wallMs += 21 * dayMs;
        // Asked before the writer has run again: the pass has to notice the jump by itself.
        require(store->maintain() && store->status().daysMerged == 0 && untouched(), "A clock set ahead merged history at once");
        frame(*store, clock, 9);
        require(store->flush(0ms) && store->maintain() && store->status().daysMerged == 0 && store->status().daysDeleted == 0 && untouched(),
            "A clock set ahead merged history after the next frame");
        // Two hours of sleep are not the hour the date has to last: that one is counted while the machine is awake.
        clock.sleep(2 * 3'600'000);
        store->pump();
        require(store->maintain() && store->status().daysMerged == 0 && untouched(), "Sleep was counted as time in which a changed date had lasted");
        clock.now->wallMs -= 21 * dayMs;
        clock.run(300'000);
        store->pump();
        require(store->maintain() && store->status().daysMerged == 0 && untouched(), "History was merged although the clock was put right");
        clock.now->wallMs += 21 * dayMs;
        store->pump();
        clock.run(3'700'000);
        store->pump();
        require(store->maintain() && store->status().daysMerged == 3 && store->status().daysDeleted == 0 && store->info().mergedDays == 3,
            "A date that stayed changed for an hour was not applied to merging");
    }
    std::cout << "PASS history store: merging old days, interrupted at every stage, stale temporary file, blocked replace, set clock\n";
}

double expectedAt(std::int64_t slot) { return static_cast<double>(slot % 100) + 0.25; }

void concurrency(const TempRoot& root)
{
    const auto directory = root.make(L"concurrent");
    const auto origin = at(baseDay);
    FakeClock clock(origin);
    auto writer = openStore(directory, clock, true);
    std::atomic<bool> stop{false};
    std::atomic<int> failures{0};
    std::atomic<unsigned> reads[2]{};
    std::string firstFailure;
    std::mutex failureMutex;
    const auto body = [&](int id) {
        try {
            FakeClock own(origin);
            const auto reader = openStore(directory, own, false);
            std::int64_t seen = 0;
            while (!stop.load()) {
                const auto info = reader->info();
                if (info.lastMs < seen) throw std::runtime_error("The end of the recording moved backwards");
                seen = info.lastMs;
                if (seen <= origin) continue;
                const auto frames = std::min<std::int64_t>((seen - origin) / 5000, 200);
                const auto from = seen - frames * 5000;
                const auto buckets = read(*reader, cpuKey, from, seen, static_cast<std::size_t>(frames));
                for (std::int64_t index = 0; index < frames; ++index) {
                    const auto& bucket = buckets[static_cast<std::size_t>(index)];
                    if (bucket.state != BucketState::valid || bucket.average != expectedAt((from - origin) / 5000 + index))
                        throw std::runtime_error("A reader saw a frame that the writer did not write");
                }
                const auto instant = reader->processesAt(seen - 1, 0);
                if (!instant.found || instant.processes.size() != 1 || instant.processes[0].average[0] != expectedAt((seen - origin) / 5000 - 1))
                    throw std::runtime_error("A reader saw a process list that the writer did not write");
                if (!reader->status().otherWriterActive) throw std::runtime_error("A reader does not see that a writer is active");
                reads[id].fetch_add(1);
            }
        } catch (const std::exception& error) {
            std::lock_guard lock(failureMutex);
            if (!failures.fetch_add(1)) firstFailure = error.what();
        }
    };
    std::thread first(body, 0), second(body, 1);
    std::int64_t slot = 0;
    for (; slot < 15'000 && (slot < 3000 || reads[0].load() < 20 || reads[1].load() < 20) && !failures.load(); ++slot) {
        cpu(*writer, expectedAt(slot));
        const ProcessSample processes[]{process(100, L"alpha.exe", expectedAt(slot), 1)};
        writer->submitProcesses(processes);
        clock.run(frameMilliseconds);
        writer->pump();
        if (slot % 64 == 0) std::this_thread::yield();
    }
    stop.store(true);
    first.join();
    second.join();
    if (failures.load()) throw std::runtime_error(firstFailure);
    require(reads[0].load() >= 20 && reads[1].load() >= 20 && writer->status().framesWritten == static_cast<std::uint64_t>(slot) && writer->status().framesDropped == 0,
        "Two readers did not run alongside the writer");
    const auto readCount = reads[0].load() + reads[1].load();

    // Only one handle writes; a second one waits and takes over when the first is gone.
    FakeClock other(clock.now->wallMs);
    const auto waiting = openStore(directory, other, true);
    require(waiting->status().state == WriterState::otherProcess && waiting->status().otherWriterActive && waiting->status().retryInMs > 0, "A second writer was allowed");
    frame(*waiting, other, 1);
    require(!waiting->flush(0ms) && waiting->status().framesWritten == 0, "A handle without the writer's lock wrote a frame");
    const auto quoted = L"\"" + directory.wstring() + L"\"";
    require(runChild(L"--child-read " + quoted + L" " + std::to_wstring(slot)) == 0, "Another process could not read while this one writes");
    require(runChild(L"--child-write " + quoted) == 0, "Another process was allowed to write as well");
    require(writer->flush(0ms) && writer->status().state == WriterState::running, "The writer was disturbed by the other handles");
    writer.reset();
    other.run(31'000);
    waiting->pump();
    require(waiting->status().state == WriterState::running, "The waiting handle did not take over");
    frame(*waiting, other, 5);
    require(waiting->flush(0ms) && waiting->status().framesWritten == 1, "The handle that took over does not write");
    std::cout << "PASS history store: " << readCount << " reads by two handles during " << slot << " writes, single writer, second process\n";
}

int childRead(const fs::path& directory, std::int64_t frames)
{
    OpenOptions options;
    options.directory = directory.wstring();
    options.background = false;
    const auto store = HistoryStore::open(std::move(options));
    const auto origin = at(baseDay);
    const auto info = store->info();
    if (!store->status().otherWriterActive || info.lastMs != origin + frames * 5000) return 2;
    const auto count = std::min<std::int64_t>(frames, 500);
    const auto buckets = read(*store, cpuKey, info.lastMs - count * 5000, info.lastMs, static_cast<std::size_t>(count));
    for (std::int64_t index = 0; index < count; ++index)
        if (buckets[static_cast<std::size_t>(index)].state != BucketState::valid || buckets[static_cast<std::size_t>(index)].average != expectedAt(frames - count + index)) return 3;
    return store->processesAt(info.lastMs - 1, 0).found ? 0 : 4;
}

int childWrite(const fs::path& directory)
{
    OpenOptions options;
    options.directory = directory.wstring();
    options.background = false;
    const auto store = HistoryStore::open(std::move(options));
    store->configure(settingsFor(true));
    cpu(*store, 1);
    store->flush(0ms);
    const auto status = store->status();
    return status.state == WriterState::otherProcess && status.otherWriterActive && status.framesWritten == 0 ? 0 : 2;
}

void writerLimits(const TempRoot& root)
{
    {
        // The day file cannot be opened: frames are dropped and counted, sampling goes on, writing resumes after a pause.
        const auto directory = root.make(L"disk-error");
        FakeClock clock(base);
        const auto store = openStore(directory, clock, true);
        const HANDLE blocker = CreateFileW(dayPath(directory, baseDay).c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, CREATE_NEW, 0, nullptr);
        require(blocker != INVALID_HANDLE_VALUE, "The day file could not be held open");
        frame(*store, clock, 1);
        auto status = store->status();
        require(status.state == WriterState::failed && status.lastError == ERROR_SHARING_VIOLATION && status.retryInMs > 0 && status.retryInMs <= 30'000
            && status.framesDropped == 1 && status.framesWritten == 0, "A disk error is not visible in the writer's state");
        require(!store->flush(0ms), "Flush reported success while writing is disabled");
        frame(*store, clock, 2);
        require(store->status().framesDropped == 2 && store->status().retryInMs <= 25'000, "Writing was retried before its pause ended");
        clock.run(30'000);
        frame(*store, clock, 3);
        status = store->status();
        require(status.state == WriterState::failed && status.framesDropped == 3 && status.retryInMs > 30'000 && status.retryInMs <= 60'000, "The pause does not grow after a second failure");
        CloseHandle(blocker);
        clock.run(60'000);
        frame(*store, clock, 4);
        status = store->status();
        require(status.state == WriterState::running && status.lastError == 0 && status.retryInMs == 0 && status.framesWritten == 1 && store->flush(0ms),
            "Writing did not resume after the disk error went away");
        require(read(*store, cpuKey, clock.now->wallMs - 5000, clock.now->wallMs, 1)[0].average == 4, "The frame written after recovery cannot be read");
    }
    {
        // Nobody drains the queue: it holds a fixed number of frames and counts the rest.
        const auto directory = root.make(L"queue");
        FakeClock clock(base);
        const auto store = openStore(directory, clock, true);
        for (int index = 0; index < 81; ++index) {
            cpu(*store, index);
            clock.run(frameMilliseconds);
        }
        auto status = store->status();
        require(status.queuedFrames == maximumQueuedFrames && status.framesDropped == 80 - maximumQueuedFrames, "The queue is not bounded");
        store->pump();
        status = store->status();
        require(status.framesWritten == maximumQueuedFrames + 1 && status.framesWritten + status.framesDropped == 81 && status.queuedFrames == 0, "Queued frames were not written");

        std::vector<std::wstring> names;
        std::vector<ProcessSample> processes;
        for (int index = 0; index < 200; ++index) names.push_back(L"p" + std::to_wstring(index) + L".exe");
        for (int index = 0; index < 200; ++index) processes.push_back(process(1000 + index, names[index], index, 1));
        store->submitProcesses(processes);
        std::vector<std::wstring> seriesNames;
        store->submitSeries(wide(seriesNames, 600, 1));
        clock.run(frameMilliseconds);
        require(store->flush(0ms), "Flush failed");
        status = store->status();
        require(status.processesDropped == 200 - maximumFrameProcesses && status.seriesDropped == 601 - maximumSeries, "Processes or series above the limits were not counted");
        require(store->processesAt(clock.now->wallMs - 1, 0).processes.size() == maximumFrameProcesses
            && store->series(base, clock.now->wallMs).size() == maximumSeries, "More processes or series than the limits were stored");
        const std::wstring longName(1000, L'n'), tooLong(2000, L'r');
        const ProcessSample named[]{process(5000, longName, 1, 1)};
        store->submitProcesses(named);
        const SeriesSample refused[]{value(HistoryChannel::primary, tooLong, 1)};
        store->submitSeries(refused);
        clock.run(frameMilliseconds);
        require(store->flush(0ms) && entryOf(store->processesAt(clock.now->wallMs - 1, 0), 5000).name.size() == format::maximumName,
            "A long process name was not cut to its limit");
    }
    {
        // Rates describe the time before they arrive: samples measured over five seconds belong to the frame that just ended.
        const auto directory = root.make(L"covered");
        FakeClock clock(base);
        const auto store = openStore(directory, clock, true);
        const auto load = [&](double number) { const SeriesSample now[]{value(HistoryChannel::primary, L"cpu", number)}; store->submitSeries(now); };
        const auto busy = [&](double number, std::uint32_t covered) { const ProcessSample now[]{process(100, L"busy.exe", number, 1)}; store->submitProcesses(now, covered); };
        const auto held = [&](int index) {
            const auto found = store->processesAt(base + index * frameMilliseconds + 100, 0);
            return found.processes.empty() ? -1.0 : entryOf(found, 100).average[0];
        };
        load(5); busy(5, 5000);
        clock.run(frameMilliseconds + 400); load(90); busy(6, 5000);
        clock.run(frameMilliseconds); load(7); busy(80, 5000);
        clock.run(frameMilliseconds); load(8); busy(9, 5000);
        clock.run(2 * frameMilliseconds);
        require(store->flush(0ms), "Flush failed");
        require(held(0) == 5.5 && held(1) == 80 && held(2) == 9 && held(3) == -1.0, "The processes of a frame are not the ones measured during it");
        // At one sample a second only the first sample of a frame looks back; a frame without one is not held for long.
        const auto start = clock.now->wallMs - clock.now->wallMs % frameMilliseconds + frameMilliseconds;
        clock.run(start - clock.now->wallMs + 200); load(1); busy(1, 1000);
        for (int second = 1; second < 5; ++second) { clock.run(1000); load(1); busy(1, 1000); }
        clock.run(1000); load(2); busy(3, 1000);
        clock.run(1000); load(2); busy(4, 1000);
        clock.run(2 * frameMilliseconds);
        require(store->flush(0ms), "Flush failed");
        const auto first = store->processesAt(start + 100, 0), second = store->processesAt(start + frameMilliseconds + 100, 0);
        require(entryOf(first, 100).maximum[0] == 3 && entryOf(first, 100).average[0] > 1 && entryOf(second, 100).average[0] == 4, "A sample a second was put into the wrong frame");
    }
    {
        // The file is flushed to the disk once a minute, not after every frame.
        const auto directory = root.make(L"flush");
        FakeClock clock(base);
        const auto store = openStore(directory, clock, true);
        feed(*store, clock, 185, [](int) { return 1.0; });
        const auto flushes = store->status().flushes;
        require(flushes >= 2 && flushes <= 3, "The file is not flushed about once a minute");
        require(store->flush(0ms) && store->status().flushes == flushes + 1, "An explicit flush did not reach the disk");
    }
    {
        // Settings: the process metrics of a day file stay as it was created; a new day takes the new set.
        const auto directory = root.make(L"settings");
        FakeClock clock(base);
        auto settings = settingsFor(true, {1, 2});
        const auto store = openStore(directory, clock, settings);
        const ProcessSample before[]{process(100, L"alpha.exe", 11, 22)};
        store->submitProcesses(before);
        frame(*store, clock, 1);
        settings.processMetrics = {2, 3};
        store->configure(settings);
        const ProcessSample after[]{process(100, L"alpha.exe", 77, 88)};
        store->submitProcesses(after);
        frame(*store, clock, 2);
        require(store->flush(0ms), "Flush failed");
        auto instant = store->processesAt(clock.now->wallMs - 1, 0);
        require(instant.metrics == std::vector<std::uint16_t>{1, 2} && entryOf(instant, 100).validMask == 2 && entryOf(instant, 100).average[1] == 77,
            "A changed metric set was written into the layout of the existing file");
        clock.run(dayMs);
        store->submitProcesses(after);
        frame(*store, clock, 3);
        require(store->flush(0ms), "Flush failed");
        instant = store->processesAt(clock.now->wallMs - 1, 0);
        require(instant.metrics == std::vector<std::uint16_t>{2, 3} && entryOf(instant, 100).validMask == 3 && entryOf(instant, 100).average[0] == 77
            && entryOf(instant, 100).average[1] == 88, "A new day did not take the new metric set");
        const auto top = store->topProcesses(base, clock.now->wallMs, 2, ProcessOrder::maximum, 4);
        require(top.metrics == std::vector<std::uint16_t>{1, 2, 3} && top.processes.size() == 1 && top.processes[0].maximum[1] == 77 && top.processes[0].maximum[0] == 11
            && top.processes[0].maximum[2] == 88, "Days with different metric sets are not combined by metric id");

        void (*const spoil[])(Settings&){[](Settings& wrong) { wrong.retentionDays = 0; }, [](Settings& wrong) { wrong.retentionBytes = 1000; },
            [](Settings& wrong) { wrong.processMetrics.assign(17, 1); }, [](Settings& wrong) { wrong.processMetrics = {4, 4}; },
            [](Settings& wrong) { wrong.processMetrics = {0}; }};
        for (const auto bad : spoil) {
            auto wrong = settings;
            bad(wrong);
            require(fails(ErrorKind::invalidArgument, [&] { store->configure(wrong); }), "Settings out of range were accepted");
        }
        // Switching off releases the writer's lock for another handle.
        settings.enabled = false;
        store->configure(settings);
        require(store->status().state == WriterState::off, "Switching off left the writer on");
        cpu(*store, 5);
        clock.run(frameMilliseconds);
        store->pump();
        const auto frames = inspect(directory, *format::dayOf(clock.now->wallMs)).frames.size();
        const auto other = openStore(directory, clock, true);
        require(other->status().state == WriterState::running && frames == 1, "A switched off store kept writing or kept its lock");
    }
    std::cout << "PASS history store: disk error and resume, bounded queue, limits, flush once a minute, settings\n";
}

/// Keeps one byte of a file locked through a handle of its own. Reading that byte through any other handle then fails
/// with ERROR_LOCK_VIOLATION, while the file can still be opened, written, cut and replaced.
struct LockedByte {
    HANDLE handle;
    LockedByte(const fs::path& path, std::uint64_t offset)
        : handle(CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr))
    {
        OVERLAPPED range{};
        range.Offset = static_cast<DWORD>(offset);
        range.OffsetHigh = static_cast<DWORD>(offset >> 32);
        if (handle != INVALID_HANDLE_VALUE && LockFileEx(handle, LOCKFILE_EXCLUSIVE_LOCK | LOCKFILE_FAIL_IMMEDIATELY, 0, 1, 0, &range)) return;
        if (handle != INVALID_HANDLE_VALUE) CloseHandle(handle);
        throw std::runtime_error("A byte of a day file could not be locked");
    }
    LockedByte(const LockedByte&) = delete;
    LockedByte& operator=(const LockedByte&) = delete;
    ~LockedByte() { CloseHandle(handle); }
};

void readErrors(const TempRoot& root)
{
    // A day of several blocks, so that a read can fail after the blocks before it were read and accepted.
    const auto directory = root.make(L"read-error");
    const auto path = dayPath(directory, baseDay);
    const auto first = key(HistoryChannel::primary, L"series-0");
    constexpr std::size_t frames = 500;
    {
        FakeClock clock(base);
        std::vector<std::wstring> names;
        const auto store = openStore(directory, clock, true);
        for (std::size_t index = 0; index < frames; ++index) {
            store->submitSeries(wide(names, 300, static_cast<double>(index)));
            clock.run(frameMilliseconds);
            store->pump();
        }
        require(store->flush(0ms), "Flush failed");
    }
    const auto original = readBytes(path);
    require(original.size() > 2 * files::blockBytes && inspect(directory, baseDay).frames.size() == frames, "The day of the read test does not span several blocks");
    const std::uint64_t places[]{0, original.size() - 1};
    const auto end = base + static_cast<std::int64_t>(frames) * frameMilliseconds;
    const auto restore = [&] {
        clear(directory);
        writeBytes(path, original);
    };

    // The writer returns to the day while the header, or a block behind the first, cannot be read.
    for (const auto place : places) {
        restore();
        FakeClock clock(base + 3'600'000);
        const auto store = openStore(directory, clock, true);
        {
            const LockedByte locked(path, place);
            frame(*store, clock, 1);
            const auto status = store->status();
            require(status.state == WriterState::failed && status.lastError == ERROR_LOCK_VIOLATION && status.retryInMs > 0 && status.retryInMs <= 30'000
                && status.framesDropped == 1 && status.framesWritten == 0, "A read that failed is not visible in the writer's state");
            require(fs::file_size(path) == original.size(), "A day file was cut where a read failed");
            // A query takes what it can read: all before the block that fails, nothing of a day without its header.
            const auto info = store->info();
            require(info.days == 1 && info.bytes == original.size() && info.lastMs < end, "The summary of the store does not stand on what could be read");
            require((read(*store, first, base, base + 5000, 1)[0].state == BucketState::valid) == (place != 0)
                && read(*store, first, end - 5000, end, 1)[0].state == BucketState::noData, "A query did not answer from what could be read of the day");
        }
        require(readBytes(path) == original, "A read that failed changed the day file");
        require(store->info().lastMs == end && read(*store, first, base, base + 5000, 1)[0].state == BucketState::valid
            && read(*store, first, end - 5000, end, 1)[0].state == BucketState::valid, "A query remembered a read that failed");
        clock.run(30'000);
        frame(*store, clock, 2);
        const auto status = store->status();
        require(status.state == WriterState::running && status.lastError == 0 && status.framesWritten == 1 && store->flush(0ms),
            "The writer did not return to the day after the read error went away");
        const auto raw = inspect(directory, baseDay);
        const auto after = readBytes(path);
        require(raw.frames.size() == frames + 1 && raw.validEnd == raw.size && after.size() > original.size()
            && std::equal(original.begin(), original.end(), after.begin()), "The day lost frames to a read that failed");
    }

    // A merge that cannot read the day to its end leaves it alone and takes it at a later pass.
    for (const auto place : places) {
        restore();
        FakeClock clock(base + 9 * dayMs);
        const auto store = openStore(directory, clock, true);
        {
            const LockedByte locked(path, place);
            require(store->maintain() && store->status().daysMerged == 0, "A day that could not be read to its end was reported as merged");
            require(fs::file_size(path) == original.size(), "A merge replaced a day it could not read to its end");
        }
        require(readBytes(path) == original, "A merge changed a day it could not read to its end");
        require(store->maintain() && store->status().daysMerged == 1 && !fs::exists(dayPath(directory, baseDay, true)), "A day was not merged after its read error went away");
        const auto merged = inspect(directory, baseDay);
        require((merged.tables.header.flags & format::headerMerged) && merged.validEnd == merged.size && merged.frames.size() == (frames * 5 + 59) / 60,
            "A day merged after a read error does not hold all its minutes");
    }
    std::cout << "PASS history store: failed read of the header and of a later block: writer and merge leave the day, queries read on\n";
}

void trust(const TempRoot& root)
{
    const auto real = root.make(L"trust-real");
    const auto link = root.path / L"trust-link";
    FakeClock clock(base);
    const auto open = [&](const fs::path& directory, AncestorPolicy policy, bool create = true) {
        OpenOptions options;
        options.directory = directory.wstring();
        options.create = create;
        options.background = false;
        options.clock = clock.source();
        options.ancestors = policy;
        options.boot = bootA;
        return HistoryStore::open(std::move(options));
    };
    require(createJunction(link, real), "A junction could not be created in the temporary folder");
    require(fails(ErrorKind::untrusted, [&] { open(link, AncestorPolicy::relaxed); }) && fails(ErrorKind::untrusted, [&] { open(link, AncestorPolicy::strict); }),
        "A directory that is a junction was opened");
    require(fails(ErrorKind::untrusted, [&] { open(link / L"store", AncestorPolicy::strict); }) && !fs::exists(real / L"store"),
        "A strict open went through a junction above the directory");
    require(open(link / L"store", AncestorPolicy::relaxed) != nullptr && fs::exists(real / L"store"), "A standard open refused a redirected parent folder");
    require(RemoveDirectoryW(link.c_str()) != FALSE, "The junction could not be removed");
    if (plainPath(real)) require(open(real, AncestorPolicy::strict) != nullptr, "A strict open refused a path without links");
    else std::cout << "NOTE history store: the temporary folder is reached through a link or short name, the strict open of a plain path was not checked\n";
    require(fails(ErrorKind::io, [&] { open(root.path / L"absent", AncestorPolicy::relaxed, false); }) && !fs::exists(root.path / L"absent"), "A missing directory was created without being asked");
    const std::wstring drive = root.path.root_name().wstring();
    for (const auto& bad : {std::wstring(L"history"), std::wstring(L"\\\\server\\share\\history"), drive, drive + L"\\", drive + L"\\a\\..\\b", drive + L"\\a\\.\\b",
            drive + L"\\a:stream\\b", drive + L"\\a\\b ", drive + L"\\a/b", drive + L"history", std::wstring(L"\\\\?\\") + drive + L"\\a", std::wstring()})
        require(fails(ErrorKind::invalidArgument, [&] { open(bad, AncestorPolicy::relaxed, false); }), "A path that is not a plain absolute local path was accepted");

    {
        // Folders above the store may be passed through but not listed, as the folder of all profiles is on some machines.
        const auto parent = root.make(L"trust-parent"), inside = parent / L"store", made = parent / L"made" / L"store";
        fs::create_directories(inside);
        {
            const DeniedListing denied(parent);
            if (denied.refused()) {
                require(fails(ErrorKind::io, [&] { open(parent, AncestorPolicy::relaxed, false); }), "A folder that may not be listed was opened as a store");
                auto store = open(inside, AncestorPolicy::relaxed, false);
                store->configure(settingsFor(true));
                frame(*store, clock, 5);
                require(store->flush(0ms) && store->status().state == WriterState::running && store->info().days == 1
                    && read(*store, cpuKey, clock.now->wallMs - 5000, clock.now->wallMs, 1)[0].average == 5,
                    "A store below a folder that may only be passed through does not record");
                store.reset();
                require(open(made, AncestorPolicy::relaxed) != nullptr, "A store could not be made below a folder that may only be passed through");
                if (plainPath(inside)) require(open(inside, AncestorPolicy::strict, false) != nullptr, "A strict open asked a folder above the store for more than passing through");
            } else std::cout << "NOTE history store: listing a folder could not be denied to this account, the open below such a folder was not checked\n";
        }
        require(!fs::exists(made.parent_path()) || fs::is_directory(made), "The folders of a new store were not made");
    }

    const auto victim = root.make(L"trust-victim") / L"victim.bin";
    const std::vector<std::byte> content(4096, std::byte{0x42});
    writeBytes(victim, content);
    const auto intact = [&] { return readBytes(victim) == content; };
    {
        // A day file that is a second name of a file elsewhere.
        const auto directory = root.make(L"trust-day");
        require(CreateHardLinkW(dayPath(directory, baseDay).c_str(), victim.c_str(), nullptr) != FALSE, "A hard link could not be created");
        auto store = openStore(directory, clock, true);
        frame(*store, clock, 1);
        store->flush(0ms);
        const auto status = store->status();
        require(status.state == WriterState::refused && status.lastError == ERROR_CANT_ACCESS_FILE && status.framesDropped == 1 && intact(), "A hard linked day file was written to");
        const auto info = store->info();
        require(info.days == 1 && info.unreadableDays == 1 && !store->days()[0].readable && read(*store, cpuKey, base, base + 5000, 1)[0].state == BucketState::noData
            && intact(), "A hard linked day file was read");
        const auto removed = store->deleteAll();
        require(removed.deletedFiles == 0 && removed.failedFiles == 1 && fs::exists(dayPath(directory, baseDay)) && intact(), "A hard linked day file was deleted");
        store.reset();
        FakeClock later(base + 100 * dayMs);
        const auto aged = openStore(directory, later, true);
        frame(*aged, later, 1);
        require(aged->flush(0ms) && aged->maintain() && fs::exists(dayPath(directory, baseDay)) && intact(), "Retention deleted a hard linked file");
    }
    {
        // The lock file.
        const auto directory = root.make(L"trust-lock");
        require(CreateHardLinkW((directory / files::lockName).c_str(), victim.c_str(), nullptr) != FALSE, "A hard link could not be created");
        const auto store = openStore(directory, clock, true);
        frame(*store, clock, 1);
        store->flush(0ms);
        require(store->status().state == WriterState::refused && store->info().days == 0 && intact(), "A hard linked lock file was accepted");
    }
    {
        // The temporary file of a merge.
        const auto directory = root.make(L"trust-merge");
        FakeClock early(base);
        {
            const auto store = openStore(directory, early, true);
            for (int index = 0; index < 30; ++index) frame(*store, early, index);
            require(store->flush(0ms), "Flush failed");
        }
        const auto original = readBytes(dayPath(directory, baseDay));
        require(CreateHardLinkW(dayPath(directory, baseDay, true).c_str(), victim.c_str(), nullptr) != FALSE, "A hard link could not be created");
        early.run(9 * dayMs);
        const auto store = openStore(directory, early, true);
        require(store->maintain() && store->status().daysMerged == 0 && readBytes(dayPath(directory, baseDay)) == original && intact()
            && fs::exists(dayPath(directory, baseDay, true)), "A merge wrote through or removed a hard linked temporary file");
    }
    {
        // A directory where a day file belongs.
        const auto directory = root.make(L"trust-folder");
        fs::create_directories(dayPath(directory, baseDay) / L"inside");
        const auto store = openStore(directory, clock, true);
        frame(*store, clock, 1);
        store->flush(0ms);
        require(store->status().state == WriterState::refused && store->info().days == 0 && fs::exists(dayPath(directory, baseDay) / L"inside"),
            "A directory with the name of a day file was not refused");
    }
    std::cout << "PASS history store: junction, redirected parent, parent that may not be listed, hard linked day, lock and temporary files, directory in place of a file, path forms\n";
}

void mapping(const TempRoot& root)
{
    ProcessSnapshot system;
    system.measuredAt = std::chrono::steady_clock::time_point(1s);
    system.systemCpuPercent = {12.5, SampleState::valid, MetricSource::processorTime};
    system.systemKernelPercent = {3.25, SampleState::valid, MetricSource::processorTime};
    system.memory.physicalBytes = 16ull << 30;
    system.memory.availableBytes = 6ull << 30;
    system.memory.state = SampleState::valid;
    system.memory.pageFileUsedBytes = 1ull << 30;
    system.memory.pageFileState = SampleState::valid;
    for (std::uint16_t group = 0; group < 2; ++group)
        for (std::uint16_t index = 0; index < 3; ++index) {
            LogicalProcessor processor;
            processor.group = group; processor.index = index;
            processor.cpuPercent = {group * 10.0 + index, SampleState::valid, MetricSource::processorTime};
            system.processors.push_back(processor);
        }
    ResourceSnapshot resources;
    resources.measuredAt = system.measuredAt;
    const auto device = [&](const wchar_t* id, ResourceKind kind) -> ResourceRecord& {
        ResourceRecord record;
        record.id = id; record.kind = kind;
        record.primary = {1, SampleState::valid, MetricSource::performanceCounter};
        record.secondary = {2, SampleState::valid, MetricSource::performanceCounter};
        record.tertiary = {3, SampleState::valid, MetricSource::performanceCounter};
        resources.devices.push_back(record);
        return resources.devices.back();
    };
    device(L"disk-0", ResourceKind::disk);
    device(L"net-0", ResourceKind::network);
    device(L"cpu-pack", ResourceKind::cpu);
    device(L"mem-0", ResourceKind::memory);
    device(L"bat-0", ResourceKind::battery);
    resources.cpuPower = {65.5, SampleState::valid, MetricSource::performanceCounter};
    auto& gpu = device(L"gpu-0", ResourceKind::gpu);
    gpu.gpuReadings.power = {85.5, SampleState::valid, MetricSource::gpuAdapter};
    gpu.engines.push_back({L"engine-3d", L"3D", {40, SampleState::valid, MetricSource::performanceCounter}});
    gpu.engines.push_back({L"engine-copy", L"Copy", {5, SampleState::valid, MetricSource::performanceCounter}});

    HistoryStream inMemory;
    inMemory.append(system);
    inMemory.append(resources);
    const auto batch = inMemory.take();
    require(batch != nullptr, "The in-memory history produced nothing");
    using Identity = std::tuple<HistoryChannel, std::uint32_t, std::uint32_t, std::wstring, std::wstring, std::wstring>;
    std::set<Identity> live, stored;
    for (const auto& definition : batch->definitions)
        live.emplace(definition.channel, definition.group, definition.index, definition.resourceId, definition.detailId, definition.name);

    const auto directory = root.make(L"mapping");
    FakeClock clock(base);
    const auto store = openStore(directory, clock, true);
    store->append(system);
    store->append(resources);
    clock.run(frameMilliseconds);
    require(store->flush(0ms), "Flush failed");
    for (const auto& series : store->series(base, base + 5000))
        stored.emplace(series.key.channel, series.key.group, series.key.index, series.key.resourceId, series.key.detailId, series.name);
    require(live == stored && stored.size() == 26, "The stored series are not the ones of the in-memory history");
    const auto one = [&](const SeriesKey& series) { return read(*store, series, base, base + 5000, 1)[0].average; };
    require(one(cpuKey) == 12.5 && one(key(HistoryChannel::kernel, L"cpu")) == 3.25 && one(key(HistoryChannel::primary, L"memory")) == static_cast<double>(10ull << 30)
        && one(key(HistoryChannel::pageFile, L"memory")) == static_cast<double>(1ull << 30) && one(key(HistoryChannel::processor, L"cpu", {}, 1, 2)) == 12
        && one(key(HistoryChannel::diskRead, L"disk-0")) == 2 && one(key(HistoryChannel::diskWrite, L"disk-0")) == 3 && one(key(HistoryChannel::upload, L"net-0")) == 2
        && one(key(HistoryChannel::dedicated, L"gpu-0")) == 2 && one(key(HistoryChannel::shared, L"gpu-0")) == 3
        && one(key(HistoryChannel::engine, L"gpu-0", L"engine-copy")) == 5, "Snapshot values were stored under the wrong series");
    require(one(key(HistoryChannel::power, L"cpu")) == 65.5 && one(key(HistoryChannel::power, L"gpu-0")) == 85.5 && one(key(HistoryChannel::power, L"bat-0")) == 2
        && one(key(HistoryChannel::primary, L"bat-0")) == 1, "Power or battery values were stored under the wrong series");
    // The device list changes its order and loses a device: positions must not carry values over.
    std::swap(resources.devices[0], resources.devices[1]);
    resources.devices.pop_back();
    resources.devices[0].primary.value = 9;
    store->append(resources);
    clock.run(frameMilliseconds);
    require(store->flush(0ms) && read(*store, key(HistoryChannel::primary, L"net-0"), base + 5000, base + 10'000, 1)[0].average == 9
        && read(*store, key(HistoryChannel::primary, L"disk-0"), base + 5000, base + 10'000, 1)[0].average == 1
        && read(*store, key(HistoryChannel::shared, L"gpu-0"), base + 5000, base + 10'000, 1)[0].state == BucketState::noData,
        "A reordered device list wrote values to the wrong series");
    std::cout << "PASS history store: series match the in-memory history\n";
}

void backgroundThread(const TempRoot& root)
{
    const auto now = systemClocks();
    const auto system = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::system_clock::now().time_since_epoch()).count();
    require(std::abs(now.wallMs - system) < 60'000 && now.awakeMs > 0 && now.uptimeMs >= now.awakeMs, "The system clocks are not plausible");
    const auto directory = root.make(L"background");
    OpenOptions options;
    options.directory = directory.wstring();
    options.create = true;
    options.ancestors = AncestorPolicy::relaxed;
    auto store = HistoryStore::open(std::move(options));
    store->configure(settingsFor(true));
    cpu(*store, 42);
    const ProcessSample processes[]{process(100, L"alpha.exe", 1, 2)};
    store->submitProcesses(processes);
    require(store->flush(10s), "The writer thread did not flush in time");
    const auto status = store->status();
    const auto info = store->info();
    require(status.state == WriterState::running && status.framesWritten >= 1 && status.flushes >= 1 && info.days >= 1 && std::abs(info.lastMs - now.wallMs) < 60'000,
        "The writer thread did not write the frame");
    const auto session = inspect(directory, info.lastDay);
    require(session.sessions == 1 && session.tables.session.id != 0, "A session without an identifier was written");
    for (int index = 0; index < 50; ++index) cpu(*store, index);
    store.reset();
    const auto raw = inspect(directory, info.lastDay);
    require(raw.frames.size() >= 2 && raw.validEnd == raw.size, "Closing the store lost the frame in progress");
    std::cout << "PASS history store: writer thread, flush on request, frame in progress written on close\n";
}

/// Numbers for the report: sizes and times at 300 series and 20 processes in every frame of one whole day.
void measure(const TempRoot& root)
{
    using Timer = std::chrono::steady_clock;
    const auto micro = [](Timer::duration value) { return std::chrono::duration<double, std::micro>(value).count(); };
    const std::uint32_t day = 20310301;
    const auto start = at(day);
    const auto directory = root.make(L"measure");
    std::mt19937 random(1);
    const auto walk = [&](double& number, double step, double low, double high) {
        number = std::clamp(number + (static_cast<double>(random() % 2001) / 1000.0 - 1.0) * step, low, high);
        return number;
    };
    ProcessSnapshot system;
    system.memory.physicalBytes = 32ull << 30;
    system.memory.state = system.memory.pageFileState = SampleState::valid;
    system.processors.resize(16);
    for (std::uint16_t index = 0; index < 16; ++index) system.processors[index].index = index;
    ResourceSnapshot resources;
    const auto device = [&](const std::wstring& id, ResourceKind kind, int engines) {
        ResourceRecord record;
        record.id = id; record.kind = kind;
        record.primary = record.secondary = record.tertiary = {0, SampleState::valid, MetricSource::performanceCounter};
        for (int index = 0; index < engines; ++index)
            record.engines.push_back({L"engine-" + std::to_wstring(index), L"Engine " + std::to_wstring(index), {0, SampleState::valid, MetricSource::performanceCounter}});
        resources.devices.push_back(std::move(record));
    };
    for (int index = 0; index < 20; ++index) device(L"disk-" + std::to_wstring(index), ResourceKind::disk, 0);
    for (int index = 0; index < 10; ++index) device(L"net-" + std::to_wstring(index), ResourceKind::network, 0);
    for (int index = 0; index < 4; ++index) device(L"gpu-" + std::to_wstring(index), ResourceKind::gpu, 47);
    std::vector<double> state(400, 20.0);
    std::vector<std::wstring> names;
    for (int index = 0; index < 20; ++index) names.push_back(L"process-" + std::to_wstring(index) + L".exe");
    std::vector<ProcessSample> processes(20);
    const auto fill = [&](std::int64_t second) {
        std::size_t next = 0;
        system.systemCpuPercent = {walk(state[next++], 3, 0, 100), SampleState::valid, MetricSource::processorTime};
        system.systemKernelPercent = {walk(state[next++], 1, 0, 100), SampleState::valid, MetricSource::processorTime};
        system.memory.availableBytes = static_cast<std::uint64_t>(walk(state[next++], 0.2, 5, 30) * (1ull << 30));
        system.memory.pageFileUsedBytes = static_cast<std::uint64_t>(walk(state[next++], 0.01, 1, 8) * (1ull << 30));
        for (auto& processor : system.processors) processor.cpuPercent = {walk(state[next++], 8, 0, 100), SampleState::valid, MetricSource::processorTime};
        for (auto& record : resources.devices) {
            const bool percent = record.kind != ResourceKind::network;
            record.primary.value = percent ? walk(state[next++], 4, 0, 100) : walk(state[next++], 50, 0, 100) * 125'000;
            record.secondary.value = walk(state[next++], 30, 0, 100) * (record.kind == ResourceKind::gpu ? 1e8 : 60'000);
            record.tertiary.value = walk(state[next++], 30, 0, 100) * (record.kind == ResourceKind::gpu ? 1e8 : 60'000);
            // Most engines of a graphics adapter idle at zero, as they do on a desktop.
            for (std::size_t engine = 0; engine < record.engines.size(); ++engine)
                record.engines[engine].utilization.value = engine < 6 ? walk(state[next++], 5, 0, 100) : 0;
        }
        for (std::size_t index = 0; index < processes.size(); ++index) {
            auto& sample = processes[index];
            // A slot of the top list changes hands now and then.
            const auto generation = static_cast<std::uint32_t>(second / (600 + 37 * static_cast<std::int64_t>(index)));
            sample.identity = {bootA, 1000 + static_cast<std::uint32_t>(index) * 4 + generation * 400, GenerationKind::creationTime, 1000ull + generation};
            sample.name = names[index];
            sample.validMask = 0x3f;
            sample.values[0] = walk(state[300 + index], 2, 0, 100);
            sample.values[1] = 5e7 + static_cast<double>(index) * 3e7 + walk(state[330 + index], 1, 0, 100) * 1e5;
            sample.values[2] = sample.values[1] * 0.8;
            sample.values[3] = index % 3 ? 0 : walk(state[360 + index], 20, 0, 100) * 4000;
            sample.values[4] = index % 4 ? 0 : sample.values[3] / 2;
            sample.values[5] = index % 5 ? 0 : walk(state[380 + index], 20, 0, 100) * 9000;
        }
    };
    FakeClock clock(start);
    auto settings = settingsFor(true, {1, 2, 3, 4, 5, 6});
    Timer::duration handOver{}, handOverWorst{}, sample{}, writer{};
    std::uint64_t seriesCount = 0;
    // Processor time is counted in cycles of this thread, which a timer tick of 15 ms cannot do for calls of microseconds.
    const auto cycles = [] { ULONG64 spent = 0; QueryThreadCycleTime(GetCurrentThread(), &spent); return spent; };
    double cyclesPerMs = 0;
    {
        const auto began = Timer::now();
        const auto before = cycles();
        while (Timer::now() - began < 200ms) {}
        cyclesPerMs = static_cast<double>(cycles() - before) / 200.0;
    }
    {
        const auto store = openStore(directory, clock, settings);
        Timer::duration writerHour{};
        ULONG64 writerCycles = 0, samplingCycles = 0;
        for (std::int64_t second = 0; second < 86'400; ++second) {
            fill(second);
            const bool boundary = second % 5 == 0 && second != 0;
            auto mark = cycles();
            const auto before = Timer::now();
            store->append(system);
            store->append(resources);
            store->submitProcesses(processes);
            const auto spent = Timer::now() - before;
            if (second < 3600) samplingCycles += cycles() - mark;
            if (boundary) { handOver += spent; handOverWorst = std::max(handOverWorst, spent); } else sample += spent;
            clock.run(1000);
            // The writer's share is measured apart from the sampling side, as it runs on its own thread in the application.
            mark = cycles();
            const auto pumped = Timer::now();
            store->pump();
            const auto took = Timer::now() - pumped;
            writer += took;
            if (second < 3600) { writerHour += took; writerCycles += cycles() - mark; }
            if (second == 3599) std::cout << "MEASURE one hour of recording: writer " << static_cast<double>(writerCycles) / cyclesPerMs << " ms of processor time ("
                << micro(writerHour) / 1000 << " ms elapsed, 720 frames, " << store->status().flushes << " flushes to disk), sampling side "
                << static_cast<double>(samplingCycles) / cyclesPerMs << " ms of processor time (3600 samples)\n";
        }
        require(store->flush(0ms), "Flush failed");
        const auto status = store->status();
        seriesCount = store->series(start, start + dayMs).size();
        require(status.framesWritten == 17'280 && status.framesDropped == 0 && status.processesDropped == 0, "The measured day is incomplete");
        std::cout << "MEASURE load: " << seriesCount << " series and " << processes.size() << " processes with 6 metrics per frame, one sample a second\n";
        std::cout << "MEASURE one day at 5 s: " << fs::file_size(dayPath(directory, day)) << " bytes in " << status.framesWritten << " frames ("
            << fs::file_size(dayPath(directory, day)) / status.framesWritten << " bytes a frame), " << status.flushes << " flushes\n";
        std::cout << "MEASURE sampling thread: " << micro(sample) / (86'400 - 17'279) << " us for a sample that stays in its frame, "
            << micro(handOver) / 17'279 << " us for the sample that hands a frame over (worst " << micro(handOverWorst) << " us)\n";
        std::cout << "MEASURE writer for the whole day: " << micro(writer) / 1000 << " ms elapsed\n";
    }
    const SeriesKey core = key(HistoryChannel::processor, L"cpu", {}, 0, 15), engine = key(HistoryChannel::engine, L"gpu-3", L"engine-5");
    const auto timed = [&](const char* label, const std::function<void(HistoryStore&)>& query) {
        const auto reader = openStore(directory, clock, false);
        auto before = Timer::now();
        query(*reader);
        const auto first = Timer::now() - before;
        before = Timer::now();
        for (int repeat = 0; repeat < 5; ++repeat) query(*reader);
        std::cout << "MEASURE " << label << ": " << micro(first) / 1000 << " ms on a new handle, " << micro(Timer::now() - before) / 5000 << " ms repeated\n";
    };
    const auto queries = [&](const char* form) {
        const std::string suffix = std::string(" (") + form + ")";
        timed(("one series over 24 hours in 1000 buckets, first series of the frame" + suffix).c_str(), [&](HistoryStore& store) {
            require(read(store, cpuKey, start, start + dayMs, 1000)[500].state == BucketState::valid, "The measured query returned nothing"); });
        timed(("one series over 24 hours in 1000 buckets, series 20 of the frame" + suffix).c_str(), [&](HistoryStore& store) {
            require(read(store, core, start, start + dayMs, 1000)[500].state == BucketState::valid, "The measured query returned nothing"); });
        timed(("one series over 24 hours in 1000 buckets, last series of the frame" + suffix).c_str(), [&](HistoryStore& store) {
            require(read(store, engine, start, start + dayMs, 1000)[500].state == BucketState::valid, "The measured query returned nothing"); });
        std::vector<SeriesKey> cores;
        for (std::uint32_t index = 0; index < 16; ++index) cores.push_back(key(HistoryChannel::processor, L"cpu", {}, 0, index));
        timed(("16 series over 24 hours in 1000 buckets, one by one" + suffix).c_str(), [&](HistoryStore& store) {
            for (const auto& each : cores) require(read(store, each, start, start + dayMs, 1000)[500].state == BucketState::valid, "The measured query returned nothing"); });
        timed(("16 series over 24 hours in 1000 buckets, in one pass" + suffix).c_str(), [&](HistoryStore& store) {
            std::vector<Bucket> rows(cores.size() * 1000);
            store.readSeries(cores, start, start + dayMs, rows);
            require(rows[500].state == BucketState::valid && rows[15'500].state == BucketState::valid, "The measured query returned nothing"); });
        timed(("processes at an instant" + suffix).c_str(), [&](HistoryStore& store) {
            require(store.processesAt(start + 13 * 3'600'000 + 1234, 60'000).processes.size() >= 20, "The measured query returned nothing"); });
        timed(("top 10 processes over 24 hours" + suffix).c_str(), [&](HistoryStore& store) {
            require(store.topProcesses(start, start + dayMs, 1, ProcessOrder::total, 10).processes.size() == 10, "The measured query returned nothing"); });
        timed(("gaps over 24 hours" + suffix).c_str(), [&](HistoryStore& store) { require(store.gaps(start, start + dayMs, 0, 100).empty(), "The measured day has a gap"); });
    };
    queries("day at 5 s");
    clock.run(8 * dayMs);
    {
        const auto store = openStore(directory, clock, settings);
        const auto before = Timer::now();
        std::size_t steps = 0;
        Timer::duration worst{};
        for (bool finished = false; !finished; ++steps) {
            const auto stepped = Timer::now();
            finished = store->maintain(1);
            worst = std::max(worst, Timer::now() - stepped);
        }
        require(store->status().daysMerged == 1, "The measured day was not merged");
        std::cout << "MEASURE merging the day: " << micro(Timer::now() - before) / 1000 << " ms in " << steps << " steps (longest " << micro(worst) / 1000 << " ms)\n";
        std::cout << "MEASURE one day at 60 s: " << fs::file_size(dayPath(directory, day)) << " bytes in " << inspect(directory, day).frames.size() << " frames\n";
    }
    queries("day at 60 s");
}

std::int64_t number(const wchar_t* text) { return std::wcstoll(text, nullptr, 10); }
}

int wmain(int count, wchar_t** arguments)
{
    try {
        if (count >= 4 && std::wstring_view(arguments[1]) == L"--child-read") return childRead(arguments[2], number(arguments[3]));
        if (count >= 3 && std::wstring_view(arguments[1]) == L"--child-write") return childWrite(arguments[2]);
        const TempRoot root;
        if (count >= 2 && std::wstring_view(arguments[1]) == L"--measure") { measure(root); return 0; }
        void (*const cases[])(const TempRoot&){roundTrip, aggregation, dayChange, clocksAndGaps, killRecovery, flippedBytes, hostileRecords, randomDamage,
            clockJumps, retention, merging, concurrency, writerLimits, readErrors, trust, mapping, backgroundThread};
        for (const auto run : cases) run(root);
        std::cout << "PASS history store: " << checks << " checks\n";
        return 0;
    } catch (const std::exception& error) {
        std::cerr << "FAIL history store: " << error.what() << '\n';
        return 1;
    }
}
