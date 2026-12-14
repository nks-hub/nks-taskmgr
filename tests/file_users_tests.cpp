#include <windows.h>
#include "collectors/file_users.hpp"
#include "collectors/process_collector.hpp"
#include "collectors/process_identity.hpp"
#include "details_worker/protocol.hpp"

#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <iostream>
#include <mutex>
#include <span>
#include <stdexcept>
#include <string>
#include <string_view>
#include <vector>

namespace {
using namespace nks::details;

void require(bool value, const char* message) { if (!value) throw std::runtime_error(message); }

[[noreturn]] void fail(const std::string& message) { throw std::runtime_error(message); }

/// A text for a failure message; anything outside printable ASCII is shown as a question mark.
std::string plain(std::wstring_view text)
{
    std::string value;
    for (const auto unit : text) value += unit >= 0x20 && unit < 0x7f ? static_cast<char>(unit) : '?';
    return value;
}

const char* kindName(std::uint32_t kind)
{
    return kind == static_cast<std::uint32_t>(nks::GenerationKind::creationTime) ? "creation time"
        : kind == static_cast<std::uint32_t>(nks::GenerationKind::sequenceNumber) ? "sequence number" : kind ? "unknown kind" : "missing kind";
}

std::string lifetime(std::uint32_t kind, std::uint64_t generation)
{
    return std::string(kindName(kind)) + " " + std::to_string(generation);
}

std::uint64_t handleValue(HANDLE handle) { return static_cast<std::uint64_t>(reinterpret_cast<std::uintptr_t>(handle)); }

struct Handle {
    HANDLE value{};
    Handle() = default;
    explicit Handle(HANDLE handle) : value(handle == INVALID_HANDLE_VALUE ? nullptr : handle) {}
    Handle(const Handle&) = delete;
    Handle& operator=(const Handle&) = delete;
    ~Handle() { reset(); }
    void reset() { if (value) CloseHandle(value); value = nullptr; }
    explicit operator bool() const { return value != nullptr; }
};

std::filesystem::path selfPath()
{
    std::array<wchar_t, 32768> module{};
    require(GetModuleFileNameW(nullptr, module.data(), static_cast<DWORD>(module.size())) != 0, "Test path unavailable");
    return module.data();
}

/// A temporary folder of this test run; everything in it goes away with it.
struct Folder {
    std::filesystem::path root;
    Folder()
    {
        std::array<wchar_t, MAX_PATH + 1> temporary{};
        const auto length = GetTempPathW(static_cast<DWORD>(temporary.size()), temporary.data());
        require(length != 0 && length < temporary.size(), "Temporary folder unavailable");
        root = std::filesystem::path(temporary.data()) / (L"nks-file-users-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(GetTickCount64()));
        require(std::filesystem::create_directory(root), "Test folder was not created");
    }
    ~Folder() { std::error_code ignored; std::filesystem::remove_all(root, ignored); }
};

/// One details worker with its pipes, in a job that ends it with the test.
struct Worker {
    Handle input, output, job, process, thread;
    std::vector<std::byte> received;
    bool ended{};

    explicit Worker(bool suspended = false)
    {
        SECURITY_ATTRIBUTES security{sizeof(security), nullptr, TRUE};
        HANDLE childInput{}, childOutput{}, ownInput{}, ownOutput{};
        require(CreatePipe(&childInput, &ownInput, &security, 0) != FALSE, "Input pipe failed");
        input.value = ownInput;
        Handle inheritedInput(childInput);
        require(CreatePipe(&ownOutput, &childOutput, &security, 0) != FALSE, "Output pipe failed");
        output.value = ownOutput;
        Handle inheritedOutput(childOutput);
        SetHandleInformation(input.value, HANDLE_FLAG_INHERIT, 0);
        SetHandleInformation(output.value, HANDLE_FLAG_INHERIT, 0);
        job.value = CreateJobObjectW(nullptr, nullptr);
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        require(job && SetInformationJobObject(job.value, JobObjectExtendedLimitInformation, &limits, sizeof(limits)), "Job limits failed");
        const auto path = selfPath().parent_path() / L"nks-details-worker.exe";
        auto command = L"\"" + path.wstring() + L"\" --stdio";
        STARTUPINFOW startup{};
        startup.cb = sizeof(startup); startup.dwFlags = STARTF_USESTDHANDLES;
        startup.hStdInput = childInput; startup.hStdOutput = childOutput; startup.hStdError = childOutput;
        PROCESS_INFORMATION created{};
        require(CreateProcessW(path.c_str(), command.data(), nullptr, nullptr, TRUE, CREATE_NO_WINDOW | CREATE_SUSPENDED,
            nullptr, nullptr, &startup, &created) != FALSE, "Details worker did not start");
        process.value = created.hProcess; thread.value = created.hThread;
        if (!AssignProcessToJobObject(job.value, process.value)) { TerminateProcess(process.value, 1); require(false, "Worker job assignment failed"); }
        if (!suspended) resume();
    }
    ~Worker() { if (process) { TerminateProcess(process.value, 1); WaitForSingleObject(process.value, 5000); } }

    void resume() { if (thread) { ResumeThread(thread.value); thread.reset(); } }

    /// Sends the only request of a one-shot worker and closes its input, which the worker waits for.
    void send(const std::vector<std::byte>& request)
    {
        DWORD sent{};
        require(WriteFile(input.value, request.data(), static_cast<DWORD>(request.size()), &sent, nullptr) && sent == request.size(), "Request write failed");
        input.reset();
    }

    /// Moves what the worker has written so far into the buffer without waiting for more.
    void poll()
    {
        for (;;) {
            DWORD available{};
            if (!PeekNamedPipe(output.value, nullptr, 0, nullptr, &available, nullptr)) { ended = true; return; }
            if (!available) return;
            const auto size = received.size();
            received.resize(size + available);
            DWORD read{};
            if (!ReadFile(output.value, received.data() + size, available, &read, nullptr)) { received.resize(size); ended = true; return; }
            received.resize(size + read);
        }
    }

    /// Takes the next complete frame out of the buffer.
    bool frame(Response& header, std::vector<std::byte>& payload)
    {
        if (received.size() < sizeof(header)) return false;
        std::memcpy(&header, received.data(), sizeof(header));
        require(header.magicValue == magic && header.protocolVersion == version && header.payloadBytes <= maximumResponsePayload, "Invalid frame header");
        if (received.size() - sizeof(header) < header.payloadBytes) return false;
        payload.assign(received.begin() + sizeof(header), received.begin() + sizeof(header) + header.payloadBytes);
        received.erase(received.begin(), received.begin() + sizeof(header) + header.payloadBytes);
        return true;
    }

    /// Waits for one frame; no wait here comes near the limit of the whole test.
    void wait(Response& header, std::vector<std::byte>& payload, DWORD limitMs)
    {
        const auto began = GetTickCount64();
        for (;;) {
            poll();
            if (frame(header, payload)) return;
            require(!ended, "The worker ended without an answer");
            require(GetTickCount64() - began < limitMs, "The worker did not answer in time");
            Sleep(10);
        }
    }

    bool exited(DWORD limitMs) { return WaitForSingleObject(process.value, limitMs) == WAIT_OBJECT_0; }
};

/// How the application knows this process, and the kind it asks the worker with.
struct Identity {
    nks::ProcessIdentity own;
    std::uint64_t created100ns{};
    // The application asks every census for sequence numbers; the worker answers in the kind its system has.
    nks::GenerationKind asked{nks::GenerationKind::sequenceNumber};
};

/// Takes the identity from a process snapshot, as the application does. A snapshot carries sequence numbers on
/// Windows 11 24H2 and later and creation times before that. The query on a process handle answers with a sequence
/// number on older systems too, so on its own it names a key the application never holds there.
Identity ownIdentity()
{
    nks::ProcessCollector collector(nks::ProcessIdentityPreference::sequenceNumberWhenSupported);
    const auto snapshot = collector.collect();
    const auto own = std::find_if(snapshot.processes.begin(), snapshot.processes.end(),
        [](const auto& process) { return process.identity.pid == GetCurrentProcessId(); });
    require(own != snapshot.processes.end(), "The process snapshot does not list this process");
    const auto kind = own->identity.generationKind;
    if (own->identity.boot.empty() || !own->identity.generation || !own->created100ns
        || (kind != nks::GenerationKind::creationTime && kind != nks::GenerationKind::sequenceNumber))
        fail("The process snapshot has no usable identity of this process: " + lifetime(static_cast<std::uint32_t>(kind), own->identity.generation)
            + ", creation time " + std::to_string(own->created100ns));
    const auto handle = nks::queryProcessIdentity(GetCurrentProcess(), kind);
    if (handle.state != nks::SampleState::valid || handle.identity != own->identity)
        fail("The snapshot and the process handle name different lifetimes: snapshot " + lifetime(static_cast<std::uint32_t>(kind), own->identity.generation)
            + ", handle " + lifetime(static_cast<std::uint32_t>(handle.identity.generationKind), handle.identity.generation)
            + " in state " + std::to_string(static_cast<int>(handle.state)));
    return {own->identity, own->created100ns};
}

/// The same process as the worker names it when its census has no sequence numbers, which is every census of a
/// system before Windows 11 24H2.
Identity byCreationTime(const Identity& identity)
{
    return {{identity.own.boot, identity.own.pid, nks::GenerationKind::creationTime, identity.created100ns}, identity.created100ns,
        nks::GenerationKind::creationTime};
}

/// Fails with the values that differ when a row does not name this process the way the application knows it.
void requireOwnLifetime(const char* what, const Identity& identity, std::uint32_t kind, std::uint64_t generation, std::wstring_view name)
{
    const auto expected = selfPath().filename().wstring();
    const bool sameName = name.size() >= expected.size() && CompareStringOrdinal(name.data() + name.size() - expected.size(),
        static_cast<int>(expected.size()), expected.data(), static_cast<int>(expected.size()), TRUE) == CSTR_EQUAL;
    if (kind == static_cast<std::uint32_t>(identity.own.generationKind) && generation == identity.own.generation && sameName) return;
    fail(std::string(what) + ": the row has " + lifetime(kind, generation) + " and the name \"" + plain(name) + "\"; the application knows this process as "
        + lifetime(static_cast<std::uint32_t>(identity.own.generationKind), identity.own.generation) + " with the creation time "
        + std::to_string(identity.created100ns) + " and the name \"" + plain(expected) + "\"; the request asked for a census by "
        + kindName(static_cast<std::uint32_t>(identity.asked)));
}

template<class T> void append(std::vector<std::byte>& bytes, const T& value)
{
    const auto* at = reinterpret_cast<const std::byte*>(&value);
    bytes.insert(bytes.end(), at, at + sizeof(value));
}

void appendPath(std::vector<std::byte>& bytes, std::wstring_view path)
{
    append(bytes, static_cast<std::uint32_t>(path.size()));
    const auto* at = reinterpret_cast<const std::byte*>(path.data());
    bytes.insert(bytes.end(), at, at + path.size() * sizeof(wchar_t));
}

std::vector<std::byte> framed(const Identity& identity, Command command, const std::vector<std::byte>& payload)
{
    Request header;
    header.command = command; header.payloadBytes = static_cast<std::uint32_t>(payload.size()); header.requestId = 7;
    header.bootLow = identity.own.boot.low; header.bootHigh = identity.own.boot.high;
    header.generationKind = static_cast<std::uint32_t>(identity.asked);
    std::vector<std::byte> bytes;
    append(bytes, header);
    bytes.insert(bytes.end(), payload.begin(), payload.end());
    return bytes;
}

std::vector<std::byte> restartManagerRequest(const Identity& identity, const std::vector<std::wstring>& files)
{
    std::vector<std::byte> payload;
    append(payload, static_cast<std::uint32_t>(files.size()));
    for (const auto& file : files) appendPath(payload, file);
    return framed(identity, Command::restartManager, payload);
}

std::vector<std::byte> fileUsersRequest(const Identity& identity, const std::vector<std::wstring>& targets, std::uint32_t scope,
    std::uint32_t resumePid = 0, std::uint64_t resumeHandle = 0)
{
    std::vector<std::byte> payload;
    FileUsersRequest options;
    options.targetCount = static_cast<std::uint32_t>(targets.size()); options.scopePid = scope;
    options.resumePid = resumePid; options.resumeHandle = resumeHandle;
    append(payload, options);
    for (const auto& target : targets) appendPath(payload, target);
    return framed(identity, Command::fileUsers, payload);
}

std::wstring text(const std::vector<std::byte>& payload, std::size_t& offset, std::uint32_t chars)
{
    require(chars <= maximumStringChars && (payload.size() - offset) / sizeof(wchar_t) >= chars, "A text runs past its frame");
    std::wstring value(chars, L'\0');
    std::memcpy(value.data(), payload.data() + offset, chars * sizeof(wchar_t));
    offset += chars * sizeof(wchar_t);
    return value;
}

struct RestartRow { RestartManagerProcess row; std::wstring name, application, service; };

struct RestartAnswer {
    ResultState state{};
    std::uint32_t error{};
    std::vector<RestartRow> rows;
};

RestartAnswer restartManager(const Identity& identity, const std::vector<std::wstring>& files)
{
    Worker worker;
    const auto request = restartManagerRequest(identity, files);
    worker.send(request);
    Response header; std::vector<std::byte> payload;
    worker.wait(header, payload, 15'000);
    require(header.command == Command::restartManager && header.requestId == 7 && (header.flags & ~partialMetrics) == 0, "Restart Manager answer has another shape");
    RestartAnswer answer{header.state, header.win32Error, {}};
    if (header.state != ResultState::ok) { require(!header.payloadBytes && !header.rowCount, "A failed answer carries data"); return answer; }
    std::size_t offset = 0;
    for (std::uint32_t i = 0; i < header.rowCount; ++i) {
        RestartRow found;
        require(payload.size() - offset >= sizeof(found.row), "A Restart Manager row runs past its frame");
        std::memcpy(&found.row, payload.data() + offset, sizeof(found.row)); offset += sizeof(found.row);
        found.name = text(payload, offset, found.row.nameChars); found.application = text(payload, offset, found.row.applicationChars);
        found.service = text(payload, offset, found.row.serviceChars);
        require(!found.row.reserved && found.row.generationKind <= 2 && (found.row.generationKind != 0) == (found.row.generation != 0), "A Restart Manager row is malformed");
        answer.rows.push_back(std::move(found));
    }
    require(offset == payload.size(), "The Restart Manager answer has trailing data");
    require(worker.exited(5000), "The one-shot worker stayed after its answer");
    return answer;
}

struct UserRow { FileUserRow row; std::wstring name, path; };

struct Scan {
    ResultState state{ResultState::ok};
    std::vector<UserRow> rows;
    std::vector<std::pair<std::uint32_t, std::uint64_t>> skipped;
    FileUsersProgress last;
    unsigned frames{}, runs{};
    bool finished{}, capped{};
};

constexpr std::uint64_t skipProcess = ~std::uint64_t{};
constexpr std::uint64_t stallMs = 500, largestBeatMs = 250;

/// Runs a scan the way the application does: a position that stands still for 500 ms of the worker's own time ends that
/// worker and the next one continues behind it. A worker that is silent is not counted as standing still.
Scan scan(const Identity& identity, const std::vector<std::wstring>& targets, std::uint32_t scope, std::uint64_t budgetMs,
    DWORD suspendedMs = 0)
{
    Scan result;
    std::uint32_t resumePid = 0; std::uint64_t resumeHandle = 0;
    const auto began = GetTickCount64();
    for (;;) {
        Worker worker(suspendedMs != 0);
        ++result.runs;
        worker.send(fileUsersRequest(identity, targets, scope, resumePid, resumeHandle));
        if (suspendedMs) {
            Sleep(suspendedMs);
            worker.poll();
            require(worker.received.empty() && !worker.ended, "A suspended worker sent a frame");
            worker.resume(); suspendedMs = 0;
        }
        bool any = false, restart = false;
        std::uint32_t positionPid = 0; std::uint64_t positionHandle = 0, positionMs = 0, stalled = 0;
        while (!restart) {
            worker.poll();
            Response header; std::vector<std::byte> payload;
            while (worker.frame(header, payload)) {
                ++result.frames;
                require(header.command == Command::fileUsers && header.requestId == 7 && (header.flags & ~moreFrames) == 0, "A scan frame has another shape");
                if (header.state != ResultState::ok) {
                    require(!header.payloadBytes && !header.rowCount && !header.flags, "A failed scan frame carries data");
                    result.state = header.state; result.finished = true; return result;
                }
                FileUsersProgress progress;
                require(payload.size() >= sizeof(progress), "A scan frame has no progress");
                std::memcpy(&progress, payload.data(), sizeof(progress));
                std::size_t offset = sizeof(progress);
                for (std::uint32_t i = 0; i < header.rowCount; ++i) {
                    UserRow found;
                    require(payload.size() - offset >= sizeof(found.row), "A scan row runs past its frame");
                    std::memcpy(&found.row, payload.data() + offset, sizeof(found.row)); offset += sizeof(found.row);
                    found.name = text(payload, offset, found.row.nameChars); found.path = text(payload, offset, found.row.pathChars);
                    require(found.row.pid && found.row.generation && (found.row.generationKind == 1 || found.row.generationKind == 2)
                        && found.row.handle && found.row.match && (found.row.match & ~15u) == 0 && found.row.target < targets.size(), "A scan row is malformed");
                    result.rows.push_back(std::move(found));
                }
                require(offset == payload.size(), "A scan frame has trailing data");
                require(progress.phase >= 1 && progress.phase <= 3 && progress.helperMs >= positionMs, "The progress of a scan went backwards");
                // One meaning on both sides of the pipe: the reader takes a frame that says finished for the last one.
                require((progress.phase == static_cast<std::uint32_t>(FileUsersPhase::finished)) == !(header.flags & moreFrames),
                    "A frame says finished and is not the last one, or the last one does not say so");
                // Within one worker the scan only moves forward through the processes and their handles.
                require(!any || progress.positionPid > positionPid || (progress.positionPid == positionPid && progress.positionHandle >= positionHandle),
                    "The position of a scan went backwards");
                const bool moved = !any || progress.positionPid != positionPid || progress.positionHandle != positionHandle;
                if (moved || !progress.positionPid) stalled = 0;
                else stalled += std::min<std::uint64_t>(progress.helperMs - positionMs, largestBeatMs);
                any = true; positionPid = progress.positionPid; positionHandle = progress.positionHandle; positionMs = progress.helperMs;
                result.last = progress;
                if (!(header.flags & moreFrames)) {
                    require(worker.exited(5000), "The worker stayed after its last frame");
                    result.finished = true; return result;
                }
            }
            if (stalled >= stallMs) {
                require(TerminateProcess(worker.process.value, 9) != FALSE && worker.exited(3000), "A worker blocked on a handle did not end");
                result.skipped.emplace_back(positionPid, positionHandle);
                resumePid = positionPid; resumeHandle = positionHandle ? positionHandle : skipProcess;
                restart = true;
            } else if (GetTickCount64() - began >= budgetMs) {
                require(TerminateProcess(worker.process.value, 9) != FALSE && worker.exited(3000), "A worker over the caller's limit did not end");
                result.capped = true; return result;
            } else {
                require(!worker.ended, "The worker ended without a last frame");
                Sleep(10);
            }
        }
    }
}

bool endsWith(std::wstring_view value, std::wstring_view tail);
const UserRow* rowOf(const Scan& found, std::uint32_t pid, std::uint64_t handle);

/// The row of this process in a Restart Manager answer, which must name the lifetime the application knows.
void requireManagerRow(const RestartAnswer& answer, const Identity& identity)
{
    const auto reported = std::find_if(answer.rows.begin(), answer.rows.end(), [](const auto& row) { return row.row.pid == GetCurrentProcessId(); });
    if (reported == answer.rows.end())
        fail("The Restart Manager did not report the process that holds the file: rows " + std::to_string(answer.rows.size()));
    requireOwnLifetime("The Restart Manager row names another process lifetime", identity, reported->row.generationKind, reported->row.generation, reported->name);
    if (reported->row.started100ns != identity.created100ns)
        fail("The Restart Manager row has the start time " + std::to_string(reported->row.started100ns) + ", the process was created at "
            + std::to_string(identity.created100ns));
}

/// The finding for a handle of this process on the held file, which must name the lifetime the application knows.
const UserRow* requireHeldRow(const Scan& found, const Identity& identity, std::uint64_t handle)
{
    const auto row = rowOf(found, GetCurrentProcessId(), handle);
    if (!found.finished || found.state != ResultState::ok || !row)
        fail("The handle scan did not find the held file: finished " + std::to_string(found.finished) + ", state "
            + std::to_string(static_cast<std::uint32_t>(found.state)) + ", rows " + std::to_string(found.rows.size()) + ", handles examined "
            + std::to_string(found.last.handlesExamined) + ", unreadable handles " + std::to_string(found.last.handlesUnread) + ", unreadable processes "
            + std::to_string(found.last.processesDenied));
    requireOwnLifetime("The finding of the handle scan names another process lifetime", identity, row->row.generationKind, row->row.generation, row->name);
    if (row->row.match != fileUserMatchPath || !endsWith(row->path, L"\\held.txt"))
        fail("The finding of the handle scan is not the held file itself: match " + std::to_string(row->row.match) + ", path \"" + plain(row->path) + "\"");
    return row;
}

bool endsWith(std::wstring_view value, std::wstring_view tail)
{
    return value.size() >= tail.size()
        && CompareStringOrdinal(value.data() + value.size() - tail.size(), static_cast<int>(tail.size()), tail.data(), static_cast<int>(tail.size()), TRUE) == CSTR_EQUAL;
}

const UserRow* rowOf(const Scan& found, std::uint32_t pid, std::uint64_t handle)
{
    const auto at = std::find_if(found.rows.begin(), found.rows.end(), [&](const auto& row) { return row.row.pid == pid && row.row.handle == handle; });
    return at == found.rows.end() ? nullptr : &*at;
}

Handle openShared(const std::filesystem::path& path, DWORD disposition, DWORD flags = FILE_ATTRIBUTE_NORMAL)
{
    return Handle(CreateFileW(path.c_str(), GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr, disposition, flags, nullptr));
}

void names()
{
    const std::wstring_view file = L"\\Device\\HarddiskVolume9\\data\\report.txt", folder = L"\\Device\\HarddiskVolume9\\data";
    require(nks::matchFileUserName(file, file, false) == fileUserMatchPath, "A file does not match its own name");
    require(nks::matchFileUserName(L"\\DEVICE\\harddiskvolume9\\DATA\\Report.TXT", file, false) == fileUserMatchPath, "Names are compared with their case");
    require(nks::matchFileUserName(L"\\Device\\HarddiskVolume9\\data\\report.txt:notes:$DATA", file, false) == fileUserMatchPath, "A stream is not part of its file");
    require(nks::matchFileUserName(L"\\Device\\HarddiskVolume9\\data\\report.txt.bak", file, false) == 0, "A longer file name matched");
    require(nks::matchFileUserName(L"\\Device\\HarddiskVolume9\\data\\report.txt\\x", file, false) == 0, "Something below a file matched");
    require(nks::matchFileUserName(file, folder, true) == fileUserMatchUnder, "A file below a folder is not found");
    require(nks::matchFileUserName(folder, folder, true) == fileUserMatchPath, "A folder does not match its own name");
    require(nks::matchFileUserName(L"\\Device\\HarddiskVolume9\\database\\x", folder, true) == 0, "A folder with a longer name matched");
    require(nks::matchFileUserName(L"\\Device\\HarddiskVolume9\\dat", folder, true) == 0 && nks::matchFileUserName(file, L"", true) == 0, "A shorter or empty name matched");
    require(nks::fileUserVolume(file) == L"\\Device\\HarddiskVolume9" && nks::fileUserVolume(L"\\Device\\HarddiskVolume9") == L"\\Device\\HarddiskVolume9"
        && nks::fileUserVolume(L"\\Device\\Mup\\server\\share\\x") == L"\\Device\\Mup", "The device of a path is cut at the wrong place");
    require(nks::fileUserVolume(L"X:\\data").empty() && nks::fileUserVolume(L"\\Device\\").empty() && nks::fileUserVolume(L"\\Device\\\\x").empty(),
        "A path without a device has one");

    // A file on a share is named after the way it was opened; every such name meets the others in one form.
    std::wstring storage;
    const auto comparable = [&](std::wstring_view name) { return std::wstring(nks::comparableFileUserName(name, storage)); };
    const std::wstring shared = L"\\Device\\Mup\\server\\share\\dir\\a.txt";
    require(comparable(L"\\Device\\Mup\\;LanmanRedirector\\;Z:0000000000012345\\server\\share\\dir\\a.txt") == shared
        && comparable(L"\\Device\\Mup\\;OtherRedirector\\;Y:00000000000abcde\\server\\share\\dir\\a.txt") == shared
        && comparable(L"\\Device\\Mup\\;LanmanRedirector\\server\\share\\dir\\a.txt") == shared
        && comparable(L"\\device\\mup\\;lanmanredirector\\;z:01\\server\\share\\dir\\a.txt") == shared,
        "The redirector and the connection stayed in the name of a file opened through a mapped drive");
    require(comparable(L"\\Device\\LanmanRedirector\\;Z:0000000000012345\\server\\share\\dir\\a.txt") == shared
        && comparable(L"\\Device\\OtherRedirector\\;y:1\\server\\share\\dir\\a.txt") == shared,
        "The mapping of a network drive was not brought to the form of its files");
    require(comparable(shared) == shared && comparable(L"\\Device\\Mup") == L"\\Device\\Mup" && comparable(L"\\Device\\Mup\\;LanmanRedirector") == L"\\Device\\Mup"
        && comparable(L"X:\\data").size() == 7 && comparable(L"").empty(), "A name without a redirector part was changed");
    // On a disk a name may start with a semicolon, and a colon in the last part names a stream.
    for (const std::wstring_view local : {L"\\Device\\HarddiskVolume9\\;data\\a.txt", L"\\Device\\HarddiskVolume9\\;Z:notes",
        L"\\Device\\HarddiskVolume9\\data\\;Z:01\\a.txt", L"\\Device\\HarddiskVolume9\\;Z\\a.txt", L"\\Device\\HarddiskVolume9\\;9:01\\a.txt"})
        require(comparable(local) == local, "A local name that only looks like a network connection was changed");
    require(nks::matchFileUserName(comparable(L"\\Device\\Mup\\;LanmanRedirector\\;Z:0000000000012345\\server\\share\\dir\\a.txt"), shared, false) == fileUserMatchPath
        && nks::matchFileUserName(comparable(L"\\Device\\Mup\\;LanmanRedirector\\;Z:0000000000012345\\server\\share\\dir\\a.txt"),
            comparable(L"\\Device\\LanmanRedirector\\;Z:0000000000012345\\server\\share\\dir"), true) == fileUserMatchUnder
        && nks::matchFileUserName(comparable(L"\\Device\\Mup\\;LanmanRedirector\\;Z:0000000000012345\\server\\other\\dir\\a.txt"), shared, false) == 0,
        "A file opened through a mapped drive does not match its target, or matches another share");

    // The path of a target that cannot be opened is translated by the mapping of its drive.
    const auto mapping = [](wchar_t letter) -> std::wstring {
        switch (towupper(letter)) {
        case L'C': return L"\\Device\\HarddiskVolume9";
        case L'R': return L"\\??\\C:\\";
        case L'S': return L"\\??\\C:\\data\\sub";
        case L'T': return L"\\??\\S:\\deeper";
        case L'U': return L"\\??\\UNC\\server\\share\\dir";
        case L'Z': return L"\\Device\\LanmanRedirector\\;Z:0000000000012345\\server\\share";
        case L'L': return L"\\??\\M:\\one";
        case L'M': return L"\\??\\L:\\two";
        default: return {};
        }
    };
    const auto device = [&](std::wstring_view path) { std::wstring native; return nks::fileUserDevicePath(path, mapping, native) ? native : std::wstring(L"?"); };
    require(device(L"C:\\data\\a.txt") == L"\\Device\\HarddiskVolume9\\data\\a.txt" && device(L"c:\\") == L"\\Device\\HarddiskVolume9\\",
        "A path on a plain drive was not translated by the mapping of the drive");
    require(device(L"S:\\a.txt") == L"\\Device\\HarddiskVolume9\\data\\sub\\a.txt" && device(L"T:\\a.txt") == L"\\Device\\HarddiskVolume9\\data\\sub\\deeper\\a.txt"
        && device(L"R:\\a.txt") == L"\\Device\\HarddiskVolume9\\a.txt" && device(L"U:\\a.txt") == shared,
        "A drive made by subst was not followed to the device of its folder");
    require(device(L"Z:\\dir\\a.txt") == shared && device(L"\\\\server\\share\\dir\\a.txt") == shared,
        "A path on a network drive and its UNC path do not name the same device path");
    require(device(L"L:\\a.txt") == L"?" && device(L"Q:\\a.txt") == L"?" && device(L"relative\\a.txt") == L"?" && device(L"C:") == L"?",
        "A drive without a mapping, a loop of drives or a relative path was translated");
}

void rejectedRequests(const Identity& identity, const std::wstring& file)
{
    const auto answer = [&](std::vector<std::byte> request) {
        Worker worker;
        worker.send(request);
        Response header; std::vector<std::byte> payload;
        worker.wait(header, payload, 10'000);
        require(payload.empty() && !header.rowCount && !header.flags, "A refused request was answered with data");
        return header.state;
    };
    const auto patched = [](std::vector<std::byte> request, std::size_t offset, std::uint32_t value) {
        std::memcpy(request.data() + sizeof(Request) + offset, &value, sizeof(value)); return request;
    };
    const auto users = fileUsersRequest(identity, {file}, GetCurrentProcessId());
    require(answer(patched(users, offsetof(FileUsersRequest, targetCount), 0)) == ResultState::invalidRequest, "A scan without targets was accepted");
    require(answer(patched(users, offsetof(FileUsersRequest, targetCount), 2)) == ResultState::invalidRequest, "A scan with a missing target was accepted");
    require(answer(patched(users, offsetof(FileUsersRequest, reserved), 1)) == ResultState::invalidRequest, "Reserved scan data was accepted");
    require(answer(patched(users, sizeof(FileUsersRequest), static_cast<std::uint32_t>(file.size() + 1))) == ResultState::invalidRequest, "A path past the request was accepted");
    auto broken = users; broken[sizeof(Request) + sizeof(FileUsersRequest) + 4] = std::byte{}; broken[sizeof(Request) + sizeof(FileUsersRequest) + 5] = std::byte{};
    require(answer(broken) == ResultState::invalidRequest, "A path with a NUL was accepted");
    const auto missing = scan(identity, {L"relative\\name.txt"}, GetCurrentProcessId(), 8000);
    require(missing.finished && missing.state == ResultState::ok && missing.rows.empty() && missing.last.targetsMissing == 1, "A relative path was searched");
    const auto manager = restartManagerRequest(identity, {file});
    require(answer(patched(manager, 0, 0)) == ResultState::invalidRequest, "A Restart Manager request without files was accepted");
    require(answer(patched(manager, 0, maximumRestartManagerFiles + 1)) == ResultState::invalidRequest, "Too many Restart Manager files were accepted");
    auto trailing = manager; trailing.push_back(std::byte{}); trailing.push_back(std::byte{});
    const std::uint32_t longer = static_cast<std::uint32_t>(trailing.size() - sizeof(Request));
    std::memcpy(trailing.data() + offsetof(Request, payloadBytes), &longer, sizeof(longer));
    require(answer(trailing) == ResultState::invalidRequest, "Data after the last path was accepted");
}

/// The file a holder opens many times. Its long name makes every finding large, so they outgrow one frame soon.
std::wstring floodName() { return std::wstring(100, L'f') + L".bin"; }

int hold(std::size_t opens, HANDLE ready)
{
    // The handles stay open until the process ends.
    const auto name = floodName();
    for (std::size_t i = 0; i < opens; ++i)
        if (CreateFileW(name.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_ALWAYS,
            FILE_ATTRIBUTE_NORMAL, nullptr) == INVALID_HANDLE_VALUE) return 2;
    if (ready && !SetEvent(ready)) return 2;
    // The parent closes its end of the pipe when the test is over.
    char byte{}; DWORD read{};
    while (ReadFile(GetStdHandle(STD_INPUT_HANDLE), &byte, 1, &read, nullptr) && read) {}
    return 0;
}

/// A copy of this test that waits in a folder as its current directory, with opens handles on the flood file there.
struct Holder {
    Handle input, job, process;
    explicit Holder(const std::filesystem::path& directory, std::size_t opens = 0)
    {
        SECURITY_ATTRIBUTES security{sizeof(security), nullptr, TRUE};
        HANDLE childInput{}, ownInput{};
        require(CreatePipe(&childInput, &ownInput, &security, 0) != FALSE, "Holder pipe failed");
        input.value = ownInput;
        Handle inherited(childInput);
        SetHandleInformation(input.value, HANDLE_FLAG_INHERIT, 0);
        job.value = CreateJobObjectW(nullptr, nullptr);
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        require(job && SetInformationJobObject(job.value, JobObjectExtendedLimitInformation, &limits, sizeof(limits)), "Holder job failed");
        // The child inherits the event and sets it once its files are open.
        Handle ready(CreateEventW(&security, TRUE, FALSE, nullptr));
        require(static_cast<bool>(ready), "Holder event failed");
        const auto path = selfPath();
        auto command = L"\"" + path.wstring() + L"\" --hold " + std::to_wstring(opens) + L" " + std::to_wstring(handleValue(ready.value));
        STARTUPINFOW startup{};
        startup.cb = sizeof(startup); startup.dwFlags = STARTF_USESTDHANDLES; startup.hStdInput = childInput;
        PROCESS_INFORMATION created{};
        require(CreateProcessW(path.c_str(), command.data(), nullptr, nullptr, TRUE, CREATE_NO_WINDOW | CREATE_SUSPENDED,
            nullptr, directory.c_str(), &startup, &created) != FALSE, "Holder did not start");
        process.value = created.hProcess;
        Handle thread(created.hThread);
        if (!AssignProcessToJobObject(job.value, process.value)) { TerminateProcess(process.value, 1); require(false, "Holder job assignment failed"); }
        ResumeThread(thread.value);
        const HANDLE either[]{ready.value, process.value};
        require(WaitForMultipleObjects(2, either, FALSE, 20'000) == WAIT_OBJECT_0, "The holder did not open its files");
    }
    ~Holder() { input.reset(); if (process && WaitForSingleObject(process.value, 3000) != WAIT_OBJECT_0) { TerminateProcess(process.value, 1); WaitForSingleObject(process.value, 3000); } }
    std::uint32_t pid() const { return GetProcessId(process.value); }
};

/// Takes the frames of a scan that runs in this process. A frame of the reporter thread is held back like one written
/// to a reader that is slow, so the findings made meanwhile wait in the scan until its end.
class HeldSink final : public nks::FileUsersSink {
public:
    struct Frame {
        bool caller{}, last{};
        FileUsersProgress progress;
        std::vector<std::pair<std::uint32_t, std::uint64_t>> rows;
    };
    explicit HeldSink(DWORD holdMs) : holdMs(holdMs) {}
    bool frame(const FileUsersProgress& progress, std::span<const nks::FileUserFinding> rows, bool last) override
    {
        Frame taken{GetCurrentThreadId() == caller, last, progress, {}};
        for (const auto& row : rows) taken.rows.emplace_back(row.identity.pid, row.handle);
        const bool beat = !taken.caller;
        { std::scoped_lock guard(lock); frames.push_back(std::move(taken)); }
        if (beat) Sleep(holdMs);
        return true;
    }
    std::vector<Frame> frames;
private:
    std::mutex lock;
    const DWORD caller{GetCurrentThreadId()}, holdMs;
};

/// A scan ends with more findings waiting than one frame holds, as it does behind a reader that is slow. Every finding
/// must arrive once and in the order of the scan, only the final frame may say that the scan is finished, and no frame
/// may name a position behind a finding that a later frame brings: a reader continues at that position after a loss.
void waitingFindings(const Identity& identity, const std::filesystem::path& root)
{
    constexpr std::size_t opens = 3600;
    static_assert(opens < maximumFileUserRows);
    const auto folder = root / L"flood";
    require(std::filesystem::create_directory(folder), "The flood folder was not created");
    {
        Holder holder(folder, opens);
        // The hold has to outlast the scan of the child; a machine too slow for the first one gets a longer one.
        for (const DWORD holdMs : {1500u, 6000u}) {
            HeldSink sink(holdMs);
            nks::ProcessDetailsRequest request;
            request.command = Command::fileUsers;
            request.target = {identity.own.boot, 0, identity.asked, 0};
            request.paths = {(folder / floodName()).wstring()};
            request.fileUsers.targetCount = 1; request.fileUsers.scopePid = holder.pid();
            nks::ProcessDetailsResult failure;
            const auto state = nks::scanFileUsers(request, sink, failure);
            if (state != ResultState::ok) fail("The scan in this process failed: state " + std::to_string(static_cast<std::uint32_t>(state))
                + ", Windows error " + std::to_string(failure.win32Error));
            const auto& frames = sink.frames;
            require(frames.size() >= 2 && frames.front().caller && frames.front().rows.empty(), "The scan did not start with a frame of its own");
            std::size_t rows = 0, flushed = 0, beats = 0;
            std::pair<std::uint32_t, std::uint64_t> previous{}, position{};
            for (std::size_t i = 0; i < frames.size(); ++i) {
                const auto& frame = frames[i];
                const bool finished = frame.progress.phase == static_cast<std::uint32_t>(FileUsersPhase::finished);
                if (finished != frame.last || frame.last != (i + 1 == frames.size()))
                    fail("Frame " + std::to_string(i + 1) + " of " + std::to_string(frames.size()) + " has the phase " + std::to_string(frame.progress.phase)
                        + " and is" + (frame.last ? "" : " not") + " handed over as the last one, with " + std::to_string(frame.rows.size()) + " findings");
                if (!frame.caller) ++beats;
                else if (i && !frame.rows.empty()) ++flushed;
                for (const auto& row : frame.rows) {
                    if (row.first != holder.pid() || row <= previous) fail("Finding " + std::to_string(rows + 1) + " arrived twice or out of the order of the scan");
                    if (row < position)
                        fail("Frame " + std::to_string(i + 1) + " brings handle " + std::to_string(row.second) + " of process " + std::to_string(row.first)
                            + " after an earlier frame named the position " + std::to_string(position.second) + " in process " + std::to_string(position.first));
                    previous = row; ++rows;
                }
                position = std::max(position, std::pair{frame.progress.positionPid, frame.progress.positionHandle});
            }
            if (rows != opens) fail("The scan delivered " + std::to_string(rows) + " of " + std::to_string(opens) + " findings in " + std::to_string(frames.size()) + " frames");
            require(frames.back().progress.processesDone == frames.back().progress.processesTotal, "The final frame does not count every process");
            if (flushed >= 2) {
                std::cout << "waiting findings: " << rows << " in " << frames.size() << " frames, " << flushed << " of them at the end of the scan, beats " << beats << '\n';
                break;
            }
            if (holdMs == 6000u) fail("The findings never outgrew one frame at the end of the scan: frames " + std::to_string(frames.size()) + ", beats " + std::to_string(beats));
        }
    }
    std::error_code ignored;
    require(std::filesystem::remove_all(folder, ignored) != static_cast<std::uintmax_t>(-1), "The flood folder stayed in use after the child ended");
}

/// A drive letter of this session that stands for a folder, as subst makes one. It goes away with this object.
struct SubstDrive {
    std::wstring name, folder;
    explicit SubstDrive(const std::filesystem::path& target)
    {
        const auto taken = GetLogicalDrives();
        for (wchar_t letter = L'Z'; letter >= L'D'; --letter) {
            if (taken & (1u << (letter - L'A'))) continue;
            const wchar_t drive[3]{letter, L':', L'\0'};
            wchar_t mapped[4]{};
            // A letter without a drive can still be defined, for example by a network drive that is not connected.
            if (QueryDosDeviceW(drive, mapped, 4) || GetLastError() != ERROR_FILE_NOT_FOUND) continue;
            // Nothing is broadcast, so no other program is told about a drive that lasts a second.
            if (!DefineDosDeviceW(DDD_NO_BROADCAST_SYSTEM, drive, target.c_str())) continue;
            name = drive; folder = target.wstring();
            return;
        }
    }
    SubstDrive(const SubstDrive&) = delete;
    SubstDrive& operator=(const SubstDrive&) = delete;
    ~SubstDrive()
    {
        if (!name.empty()) DefineDosDeviceW(DDD_REMOVE_DEFINITION | DDD_EXACT_MATCH_ON_REMOVE | DDD_NO_BROADCAST_SYSTEM, name.c_str(), folder.c_str());
    }
    explicit operator bool() const { return !name.empty(); }
};

std::wstring finalName(HANDLE handle)
{
    std::array<wchar_t, 32768> name{};
    const auto length = GetFinalPathNameByHandleW(handle, name.data(), static_cast<DWORD>(name.size()), FILE_NAME_NORMALIZED | VOLUME_NAME_NT);
    return std::wstring(name.data(), length < name.size() ? length : 0);
}

/// A folder reached through a drive made by subst: the target and the handle may name it either way. The last part
/// is a target that cannot be opened, whose path is translated without the help of the system.
void substDrive(const Identity& identity, const std::filesystem::path& root, HANDLE held)
{
    const auto own = GetCurrentProcessId();
    const SubstDrive drive(root);
    if (!drive) { std::cout << "subst drive: no free drive letter, or the system refused to define one; check skipped\n"; return; }
    const auto through = drive.name + L"\\held.txt";
    auto found = scan(identity, {through}, own, 8000);
    auto row = rowOf(found, own, handleValue(held));
    require(found.finished && found.last.targetsMissing == 0 && row && row->row.match == fileUserMatchPath,
        "A file searched through a subst drive was not found by the handle that was opened by its real path");
    {
        const auto second = openShared(through, OPEN_EXISTING);
        require(static_cast<bool>(second), "The held file could not be opened through the subst drive");
        found = scan(identity, {(root / L"held.txt").wstring()}, own, 8000);
        row = rowOf(found, own, handleValue(second.value));
        require(found.finished && row && row->row.match == fileUserMatchPath, "A handle opened through a subst drive was not found for the real path");
    }
    // The translation keeps the spelling of the folder the drive stands for, which can hold short names, so it is told
    // by the file it opens and not by its text.
    std::wstring translated;
    const bool known = nks::fileUserDevicePath(through, translated) && translated.rfind(L"\\Device\\", 0) == 0;
    const Handle reopened(known ? CreateFileW((L"\\\\?\\GLOBALROOT" + translated).c_str(), FILE_READ_ATTRIBUTES,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr) : INVALID_HANDLE_VALUE);
    if (!reopened || finalName(reopened.value) != finalName(held))
        fail("A path on a subst drive was translated to \"" + plain(translated) + "\", the system names the file \"" + plain(finalName(held)) + "\"");

    // A file whose deletion waits for its last handle exists but cannot be opened again, not even for its attributes.
    const auto pending = root / L"pending.txt";
    Handle last(CreateFileW(pending.c_str(), GENERIC_READ | DELETE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, CREATE_NEW,
        FILE_ATTRIBUTE_NORMAL, nullptr));
    require(static_cast<bool>(last), "The pending file was not created");
    FILE_DISPOSITION_INFO disposition{TRUE};
    require(SetFileInformationByHandle(last.value, FileDispositionInfo, &disposition, sizeof(disposition)) != FALSE, "The pending file was not marked for deletion");
    const Handle again(CreateFileW(pending.c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr));
    const auto refused = again ? ERROR_SUCCESS : GetLastError();
    if (refused != ERROR_ACCESS_DENIED) {
        // A file system that removes the name at once, or still opens the file, has no target here that cannot be opened.
        std::cout << "subst drive: found both ways; a file with a pending deletion answers " << refused << " here, the unopened target was not exercised\n";
        return;
    }
    found = scan(identity, {drive.name + L"\\pending.txt"}, own, 8000);
    row = rowOf(found, own, handleValue(last.value));
    if (!found.finished || found.last.targetsUnopened != 1 || !row || !(row->row.match & fileUserMatchPath))
        fail("A target on a subst drive that cannot be opened was not found by its handle: finished " + std::to_string(found.finished) + ", unopened targets "
            + std::to_string(found.last.targetsUnopened) + ", missing targets " + std::to_string(found.last.targetsMissing) + ", rows " + std::to_string(found.rows.size()));
    std::cout << "subst drive " << plain(drive.name) << " found both ways and for a target that cannot be opened\n";
}

DWORD WINAPI waitForRange(void* file)
{
    OVERLAPPED range{};
    return LockFileEx(static_cast<HANDLE>(file), LOCKFILE_EXCLUSIVE_LOCK, 0, 1, 0, &range) ? 0u : 1u;
}

void run()
{
    names();
    const auto identity = ownIdentity();
    const auto own = GetCurrentProcessId();
    std::cout << "own identity in the snapshot: " << lifetime(static_cast<std::uint32_t>(identity.own.generationKind), identity.own.generation) << '\n';
    Folder folder;
    const auto held = folder.root / L"held.txt", link = folder.root / L"link.txt", absent = folder.root / L"absent.bin";
    const auto work = folder.root / L"work", busy = folder.root / L"busy.bin";
    auto file = openShared(held, CREATE_NEW);
    require(static_cast<bool>(file), "The held file was not created");
    rejectedRequests(identity, held.wstring());

    // A file this process holds open is found by both sources.
    auto began = GetTickCount64();
    const auto manager = restartManager(identity, {held.wstring()});
    const auto managerMs = GetTickCount64() - began;
    if (manager.state == ResultState::unsupported) std::cout << "Restart Manager: not available on this system, check skipped\n";
    else {
        if (manager.state != ResultState::ok)
            fail("The Restart Manager refused a plain file: state " + std::to_string(static_cast<std::uint32_t>(manager.state)) + ", Windows error " + std::to_string(manager.error));
        requireManagerRow(manager, identity);
        // The census of a system without sequence numbers in its snapshot; asked for by its kind, it runs everywhere.
        const auto older = byCreationTime(identity);
        const auto plainCensus = restartManager(older, {held.wstring()});
        require(plainCensus.state == ResultState::ok, "The Restart Manager refused a plain file for a census by creation time");
        requireManagerRow(plainCensus, older);
    }
    auto found = scan(identity, {held.wstring()}, own, 8000);
    require(found.finished && found.state == ResultState::ok && found.skipped.empty(), "The scan of the own process did not finish");
    auto row = requireHeldRow(found, identity, handleValue(file.value));
    requireHeldRow(scan(byCreationTime(identity), {held.wstring()}, own, 8000), byCreationTime(identity), handleValue(file.value));
    require(row->row.fingerprint.kind == static_cast<std::uint32_t>(FingerprintKind::file) || row->row.fingerprint == HandleFingerprint{},
        "The finding carries a fingerprint of another kind");
    require(found.rows.size() == 1 && found.last.processesDenied == 0 && found.last.targetsMissing == 0 && found.last.handlesExamined > 0,
        "The scan of the own process reported something else as well");
    std::cout << "held file: Restart Manager rows " << manager.rows.size() << " in " << managerMs << " ms, handles examined "
        << found.last.handlesExamined << ", frames " << found.frames << '\n';

    // A hard link is another name of the same file, so only the file ID ties the open handle to it.
    if (CreateHardLinkW(link.c_str(), held.c_str(), nullptr)) {
        found = scan(identity, {link.wstring()}, own, 8000);
        row = rowOf(found, own, handleValue(file.value));
        if (row) {
            require(found.finished && row->row.match == fileUserMatchFileId && endsWith(row->path, L"\\held.txt")
                && row->row.fingerprint.kind == static_cast<std::uint32_t>(FingerprintKind::file), "The hard link was matched by something else than the file ID");
            std::cout << "hard link: found by file ID\n";
        } else {
            // A file system without file IDs cannot tell; the scan must still end cleanly.
            require(found.finished && found.state == ResultState::ok && found.rows.empty(), "The hard link scan failed");
            std::cout << "hard link: this volume gives no file ID, check skipped\n";
        }
        require(DeleteFileW(link.c_str()) != FALSE, "The hard link was not removed");
    } else std::cout << "hard link: this volume has no hard links (" << GetLastError() << "), check skipped\n";

    substDrive(identity, folder.root, file.value);

    // A path that does not exist is answered at once, without looking at any process.
    found = scan(identity, {absent.wstring()}, 0, 8000);
    require(found.finished && found.state == ResultState::ok && found.rows.empty() && found.skipped.empty() && found.last.targetsMissing == 1
        && found.last.handlesExamined == 0 && found.last.processesDenied == 0, "A missing path was not answered with a clean empty result");
    const auto nobody = restartManager(identity, {absent.wstring()});
    require(nobody.rows.empty(), "The Restart Manager reported a user of a missing file");

    // A folder that a child process uses as its current directory.
    require(std::filesystem::create_directory(work), "The work folder was not created");
    {
        Holder holder(work);
        const auto inDirectory = [&](const auto& item) { return item.row.pid == holder.pid() && (item.row.match & fileUserMatchWorkingDirectory) != 0; };
        // The loader opens the directory while the child starts; a child that is not that far yet is asked again.
        for (unsigned attempt = 0; attempt < 15; ++attempt) {
            found = scan(identity, {work.wstring()}, holder.pid(), 8000);
            require(found.finished && found.state == ResultState::ok, "The scan of the child did not finish");
            if (std::any_of(found.rows.begin(), found.rows.end(), inDirectory)) break;
            Sleep(200);
        }
        const auto directory = std::find_if(found.rows.begin(), found.rows.end(), inDirectory);
        require(directory != found.rows.end() && (directory->row.match & fileUserMatchPath) != 0 && endsWith(directory->path, L"\\work"),
            "The working directory of the child was not found");
        found = scan(identity, {folder.root.wstring()}, holder.pid(), 8000);
        require(found.finished && std::any_of(found.rows.begin(), found.rows.end(), [&](const auto& item) {
            return item.row.pid == holder.pid() && item.row.match == (fileUserMatchUnder | fileUserMatchWorkingDirectory); }),
            "A working directory below the searched folder was not found");
        found = scan(identity, {folder.root.wstring()}, own, 8000);
        require(found.finished && rowOf(found, own, handleValue(file.value)) && rowOf(found, own, handleValue(file.value))->row.match == fileUserMatchUnder,
            "A file below the searched folder was not found");
        std::cout << "working directory: found in child " << holder.pid() << '\n';
    }
    require(std::filesystem::remove(work), "The work folder stayed in use after the child ended");
    waitingFindings(identity, folder.root);

    // A handle busy with a blocked synchronous request never answers a question about its name. The scan must lose that
    // one handle only: the worker is ended, the next one continues behind it and the other findings stay.
    auto first = openShared(busy, CREATE_NEW), second = openShared(busy, OPEN_EXISTING);
    require(first && second, "The busy file was not created");
    OVERLAPPED range{};
    require(LockFileEx(first.value, LOCKFILE_EXCLUSIVE_LOCK | LOCKFILE_FAIL_IMMEDIATELY, 0, 1, 0, &range) != FALSE, "The byte range was not locked");
    Handle waiter(CreateThread(nullptr, 0, waitForRange, second.value, 0, nullptr));
    require(static_cast<bool>(waiter), "The waiting thread did not start");
    Sleep(300);
    const auto release = [&] {
        OVERLAPPED unlocked{};
        UnlockFileEx(first.value, 0, 1, 0, &unlocked);
        require(WaitForSingleObject(waiter.value, 5000) == WAIT_OBJECT_0, "The waiting thread did not end");
    };
    try {
        found = scan(identity, {held.wstring(), busy.wstring()}, own, 8000);
        require(found.finished && found.state == ResultState::ok, "The scan with a busy handle did not finish");
        require(rowOf(found, own, handleValue(file.value)) && rowOf(found, own, handleValue(first.value)), "A busy handle cost the other findings");
        if (found.skipped.empty()) std::cout << "busy handle: this system answered it, the restart was not exercised\n";
        else {
            require(found.skipped.size() == 1 && found.skipped[0].first == own && found.skipped[0].second == handleValue(second.value) && found.runs == 2,
                "The scan skipped something else than the busy handle");
            require(!rowOf(found, own, handleValue(second.value)), "The skipped handle was reported");
            std::cout << "busy handle: skipped 0x" << std::hex << found.skipped[0].second << std::dec << " after " << found.runs << " workers\n";
        }

        // A suspended worker sends nothing; silence is not a position that stands still, so nothing is skipped for it.
        found = scan(identity, {held.wstring()}, own, 8000, 700);
        require(found.finished && rowOf(found, own, handleValue(file.value)) && found.skipped.size() <= 1, "A suspended worker lost the scan");

        // The caller's own limit ends before the position has stood still for 500 ms: the worker is ended at once and
        // nothing is started again.
        found = scan(identity, {busy.wstring()}, own, 200);
        require((found.capped && found.runs == 1 && found.skipped.empty()) || found.finished, "The caller's limit did not end the scan");

        // The reader goes away while the worker is blocked: it cannot write its next frame and ends by itself.
        Worker abandoned;
        abandoned.send(fileUsersRequest(identity, {busy.wstring()}, own));
        Response header; std::vector<std::byte> payload;
        abandoned.wait(header, payload, 10'000);
        abandoned.output.reset();
        require(abandoned.exited(5000), "A worker nobody reads did not end");
    } catch (...) { release(); throw; }
    release();
    waiter.reset(); second.reset(); first.reset();

    // The whole system, with the caller's own limit as the upper bound; where it ends in time the held file is in the result.
    began = GetTickCount64();
    found = scan(identity, {held.wstring()}, 0, 6000);
    require(found.capped || (found.finished && found.state == ResultState::ok && rowOf(found, own, handleValue(file.value))), "The scan of all processes lost the held file");
    std::cout << "all processes: " << (found.capped ? "stopped at the caller's limit" : "finished") << ", workers " << found.runs << ", skipped " << found.skipped.size()
        << ", processes " << found.last.processesDone << "/" << found.last.processesTotal << ", unreadable " << found.last.processesDenied
        << ", handles examined in the last worker " << found.last.handlesExamined << ", " << GetTickCount64() - began << " ms\n";

    // The handle read from the process parameters refers to the directory the system reports as the current one.
    const auto directory = reinterpret_cast<HANDLE>(static_cast<std::uintptr_t>(nks::readCurrentDirectoryHandle(GetCurrentProcess())));
    require(directory && GetFileType(directory) == FILE_TYPE_DISK, "The own current directory handle was not read");
    Handle current(CreateFileW(L".", FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, nullptr));
    require(static_cast<bool>(current), "The current directory could not be opened");
    const auto expected = finalName(current.value);
    require(!expected.empty() && endsWith(finalName(directory), expected) && finalName(directory).size() == expected.size(),
        "The own current directory handle refers to another directory");
    file.reset();
}
}

int wmain(int count, wchar_t** arguments)
{
    try {
        if (count == 4 && std::wstring_view(arguments[1]) == L"--hold")
            return hold(std::stoul(arguments[2]), reinterpret_cast<HANDLE>(static_cast<std::uintptr_t>(std::stoull(arguments[3]))));
        run();
        std::cout << "File users tests passed\n";
        return 0;
    } catch (const std::exception& error) {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
