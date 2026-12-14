#include <phnt_windows.h>
#include <phnt.h>
#include <RestartManager.h>
#include "file_users.hpp"
#include <algorithm>
#include <chrono>
#include <cstring>
#include <iterator>
#include <limits>
#include <mutex>
#include <stdexcept>
#include <system_error>
#include <thread>

namespace nks {
namespace {

constexpr ULONG maximumNameBytes = 256 * 1024;
constexpr DWORD beatMs = 100;
// A frame takes rows until it holds this much; the largest row is two full-length texts, so a frame stays far below the payload limit.
constexpr std::size_t frameRowBytes = 512 * 1024;
constexpr std::uint64_t skipProcess = std::numeric_limits<std::uint64_t>::max();

details::ResultState errorState(DWORD error)
{
    if (error == ERROR_ACCESS_DENIED || error == ERROR_PRIVILEGE_NOT_HELD) return details::ResultState::accessDenied;
    if (error == ERROR_NOT_SUPPORTED || error == ERROR_CALL_NOT_IMPLEMENTED || error == ERROR_PROC_NOT_FOUND || error == ERROR_MOD_NOT_FOUND)
        return details::ResultState::unsupported;
    if (error == ERROR_FILE_NOT_FOUND || error == ERROR_PATH_NOT_FOUND || error == ERROR_INVALID_NAME || error == ERROR_BAD_PATHNAME)
        return details::ResultState::unavailable;
    return details::ResultState::error;
}

void fail(ProcessDetailsResult& result, DWORD error)
{
    result.state = errorState(error); result.win32Error = error;
}

/// Replaces UTF-16 units that cannot travel in a frame: NUL and surrogates without their pair.
void sanitize(std::wstring& text)
{
    if (text.size() > details::maximumStringChars) text.resize(details::maximumStringChars);
    for (std::size_t i = 0; i < text.size(); ++i) {
        const auto unit = static_cast<std::uint16_t>(text[i]);
        if (unit >= 0xd800 && unit <= 0xdbff && i + 1 < text.size() && text[i + 1] >= 0xdc00 && text[i + 1] <= 0xdfff) { ++i; continue; }
        if (!unit || (unit >= 0xd800 && unit <= 0xdfff)) text[i] = L'\xfffd';
    }
}

template<std::size_t Size>
std::wstring boundedText(const wchar_t (&text)[Size])
{
    std::wstring value(text, std::find(text, text + Size, L'\0'));
    sanitize(value);
    return value;
}

std::uint64_t ticks(FILETIME value)
{
    return (static_cast<std::uint64_t>(value.dwHighDateTime) << 32) | value.dwLowDateTime;
}

struct RestartManagerApi {
    HMODULE library{};
    decltype(&RmStartSession) start{};
    decltype(&RmRegisterResources) registerResources{};
    decltype(&RmGetList) list{};
    decltype(&RmEndSession) end{};

    /// The library is loaded on demand so that a worker that never asks the Restart Manager does not map it.
    bool load()
    {
        library = LoadLibraryExW(L"rstrtmgr.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!library) return false;
        start = reinterpret_cast<decltype(start)>(GetProcAddress(library, "RmStartSession"));
        registerResources = reinterpret_cast<decltype(registerResources)>(GetProcAddress(library, "RmRegisterResources"));
        list = reinterpret_cast<decltype(list)>(GetProcAddress(library, "RmGetList"));
        end = reinterpret_cast<decltype(end)>(GetProcAddress(library, "RmEndSession"));
        return start && registerResources && list && end;
    }
    ~RestartManagerApi() { if (library) FreeLibrary(library); }
};

ProcessDetailsRequest censusRequest(const ProcessDetailsRequest& request)
{
    ProcessDetailsRequest census;
    census.command = details::Command::owners;
    census.target = {request.target.boot, 0, request.target.generationKind, 0};
    return census;
}

bool orderedCensus(ProcessDetailsResult& census)
{
    std::sort(census.owners.begin(), census.owners.end(), [](const auto& a, const auto& b) { return a.identity.pid < b.identity.pid; });
    return std::adjacent_find(census.owners.begin(), census.owners.end(),
        [](const auto& a, const auto& b) { return a.identity.pid == b.identity.pid; }) == census.owners.end();
}

const ProcessOwnerDetail* censusProcess(const ProcessDetailsResult& census, std::uint32_t pid)
{
    const auto found = std::lower_bound(census.owners.begin(), census.owners.end(), pid,
        [](const auto& owner, auto id) { return owner.identity.pid < id; });
    return found != census.owners.end() && found->identity.pid == pid ? &*found : nullptr;
}

/// Reads the name of an object into a buffer the caller keeps between calls; the view points into that buffer.
LONG objectName(HANDLE object, std::vector<std::byte>& buffer, std::wstring_view& name)
{
    name = {};
    for (unsigned attempt = 0; attempt < 4; ++attempt) {
        ULONG used = 0;
        const auto status = NtQueryObject(object, ObjectNameInformation, buffer.data(), static_cast<ULONG>(buffer.size()), &used);
        if (NT_SUCCESS(status)) {
            if (used < sizeof(OBJECT_NAME_INFORMATION) || used > buffer.size()) return STATUS_DATA_ERROR;
            UNICODE_STRING text{}; std::memcpy(&text, buffer.data(), sizeof(text));
            if (text.Length % sizeof(wchar_t) || text.Length > text.MaximumLength) return STATUS_DATA_ERROR;
            if (!text.Length) return STATUS_SUCCESS;
            const auto begin = reinterpret_cast<std::uintptr_t>(buffer.data());
            const auto at = reinterpret_cast<std::uintptr_t>(text.Buffer);
            if (at < begin || at - begin < sizeof(OBJECT_NAME_INFORMATION) || at - begin > used || text.Length > used - (at - begin)
                || at % alignof(wchar_t)) return STATUS_DATA_ERROR;
            name = {text.Buffer, text.Length / sizeof(wchar_t)};
            return STATUS_SUCCESS;
        }
        if (status != STATUS_INFO_LENGTH_MISMATCH && status != STATUS_BUFFER_TOO_SMALL && status != STATUS_BUFFER_OVERFLOW) return status;
        const auto next = std::max<std::uint64_t>(used, buffer.size() * 2);
        if (next > maximumNameBytes) return STATUS_BUFFER_TOO_SMALL;
        buffer.resize(static_cast<std::size_t>(next));
    }
    return STATUS_BUFFER_TOO_SMALL;
}

/// The name with every component in its long form, as the file system keeps it. A file object otherwise carries the
/// name it was opened by, which can hold short (8.3) components that no comparison with another name survives.
bool normalizedName(HANDLE file, std::vector<wchar_t>& text, std::wstring_view& name)
{
    for (unsigned attempt = 0; attempt < 3; ++attempt) {
        const auto length = GetFinalPathNameByHandleW(file, text.data(), static_cast<DWORD>(text.size()), FILE_NAME_NORMALIZED | VOLUME_NAME_NT);
        if (!length || length > details::maximumStringChars) return false;
        if (length < text.size()) { name = {text.data(), length}; return true; }
        // A buffer that is too small is answered with the size that is needed.
        text.resize(std::size_t{length} + 1);
    }
    return false;
}

bool fileIdentity(HANDLE file, details::HandleFingerprint& fingerprint)
{
    FILE_ID_INFO id{};
    if (!GetFileInformationByHandleEx(file, FileIdInfo, &id, sizeof(id))) return false;
    details::HandleFingerprint read{static_cast<std::uint32_t>(details::FingerprintKind::file)};
    read.value0 = id.VolumeSerialNumber;
    std::memcpy(&read.value1, id.FileId.Identifier, sizeof(read.value1));
    std::memcpy(&read.value2, id.FileId.Identifier + sizeof(read.value1), sizeof(read.value2));
    if (!read.value0 && !read.value1 && !read.value2) return false;
    fingerprint = read;
    return true;
}

struct Target {
    std::wstring native;
    std::uint32_t index{};
    bool directory{};
    details::HandleFingerprint id;
};

enum class TargetState { resolved, unopened, missing };

bool missingError(DWORD error)
{
    return error == ERROR_FILE_NOT_FOUND || error == ERROR_PATH_NOT_FOUND || error == ERROR_INVALID_NAME || error == ERROR_BAD_PATHNAME
        || error == ERROR_BAD_NETPATH || error == ERROR_BAD_NET_NAME || error == ERROR_INVALID_DRIVE || error == ERROR_NOT_READY
        || error == ERROR_DIRECTORY;
}

bool drivePath(std::wstring_view path)
{
    return path.size() >= 3 && ((path[0] >= L'A' && path[0] <= L'Z') || (path[0] >= L'a' && path[0] <= L'z')) && path[1] == L':' && path[2] == L'\\';
}

bool uncPath(std::wstring_view path)
{
    return path.size() > 2 && path[0] == L'\\' && path[1] == L'\\' && path[2] != L'?' && path[2] != L'.' && path[2] != L'\\';
}

bool startsWith(std::wstring_view text, std::wstring_view prefix)
{
    return text.size() >= prefix.size()
        && CompareStringOrdinal(text.data(), static_cast<int>(prefix.size()), prefix.data(), static_cast<int>(prefix.size()), TRUE) == CSTR_EQUAL;
}

void trimSeparators(std::wstring& native)
{
    while (native.size() > 1 && native.back() == L'\\') native.pop_back();
}

TargetState resolveTarget(const std::wstring& path, std::vector<std::byte>& buffer, std::vector<wchar_t>& wide, Target& target)
{
    const bool drive = drivePath(path), unc = uncPath(path);
    if (!drive && !unc) return TargetState::missing;
    // The prefix lifts the MAX_PATH limit; the caller sends full paths, so nothing is left to normalize.
    const auto extended = unc ? L"\\\\?\\UNC" + path.substr(1) : L"\\\\?\\" + path;
    // Reading attributes takes part in no sharing check, so a file that somebody opened exclusively still opens here.
    DetailHandle file(CreateFileW(extended.c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, nullptr));
    if (file.get() == INVALID_HANDLE_VALUE) {
        // Only the drive letter or the UNC prefix is translated for a path that cannot be opened; links stay unresolved.
        if (missingError(GetLastError()) || !fileUserDevicePath(path, target.native)) return TargetState::missing;
        // Whether it is a directory is unknown, so everything below the path counts as well.
        target.directory = true; trimSeparators(target.native);
        return TargetState::unopened;
    }
    std::wstring_view name;
    // The caller's path can hold short components; handles of other processes are compared in the long form as well.
    if (!normalizedName(file.get(), wide, name) && (!NT_SUCCESS(objectName(file.get(), buffer, name)) || name.empty())) {
        if (!fileUserDevicePath(path, target.native)) return TargetState::missing;
        target.directory = true; trimSeparators(target.native);
        return TargetState::unopened;
    }
    // The system names the target the way it names the handles of other processes; both go through the same form.
    std::wstring storage;
    target.native.assign(comparableFileUserName(name, storage)); trimSeparators(target.native);
    FILE_BASIC_INFO basic{};
    // Without the attributes the target is taken for a directory, which only widens the comparison.
    target.directory = !GetFileInformationByHandleEx(file.get(), FileBasicInfo, &basic, sizeof(basic))
        || (basic.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
    if (!fileIdentity(file.get(), target.id)) target.id = {};
    return TargetState::resolved;
}

/// The object type index of file handles on this system, 0 when it cannot be learnt from a handle of this process.
std::uint32_t fileTypeIndex()
{
    DetailHandle probe(CreateFileW(L"NUL", 0, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0, nullptr));
    if (probe.get() == INVALID_HANDLE_VALUE) return 0;
    ProcessDetailsResult own;
    readProcessHandles(GetCurrentProcess(), own);
    if (own.state != details::ResultState::ok) return 0;
    const auto value = static_cast<std::uint64_t>(reinterpret_cast<std::uintptr_t>(probe.get()));
    const auto found = std::find_if(own.handles.begin(), own.handles.end(), [&](const auto& entry) { return entry.value == value; });
    return found == own.handles.end() ? 0 : found->typeIndex;
}

bool readRemote(HANDLE process, std::uint64_t address, void* to, std::size_t size)
{
    SIZE_T read = 0;
    return address && ReadProcessMemory(process, reinterpret_cast<const void*>(static_cast<std::uintptr_t>(address)), to, size, &read) && read == size;
}

std::size_t rowBytes(const FileUserFinding& row)
{
    return sizeof(details::FileUserRow) + (row.name.size() + row.path.size()) * sizeof(wchar_t);
}

struct Shared {
    std::mutex lock;
    details::FileUsersProgress progress;
    std::vector<FileUserFinding> pending;
    std::size_t rows{};
    const std::chrono::steady_clock::time_point began{std::chrono::steady_clock::now()};
};

/// Sends the current position and the findings that fit one frame; with last set, as many frames as the findings need.
///
/// Only the frame that ends the scan says finished: the phase is set here and never kept where a beat could read it.
/// A frame that leaves findings behind names the first of them as its position instead of the handle the scan has
/// reached, so a reader that continues at the position of the last frame it read has every finding in front of it.
bool sendFrames(Shared& shared, FileUsersSink& sink, bool last)
{
    for (;;) {
        details::FileUsersProgress progress;
        std::vector<FileUserFinding> rows;
        bool more = false;
        {
            std::scoped_lock guard(shared.lock);
            progress = shared.progress;
            std::size_t bytes = 0, count = 0;
            while (count < shared.pending.size() && bytes < frameRowBytes) bytes += rowBytes(shared.pending[count++]);
            const auto end = shared.pending.begin() + static_cast<std::ptrdiff_t>(count);
            rows.assign(std::make_move_iterator(shared.pending.begin()), std::make_move_iterator(end));
            shared.pending.erase(shared.pending.begin(), end);
            more = !shared.pending.empty();
            if (more) { progress.positionPid = shared.pending.front().identity.pid; progress.positionHandle = shared.pending.front().handle; }
        }
        const bool ending = last && !more;
        if (ending) progress.phase = static_cast<std::uint32_t>(details::FileUsersPhase::finished);
        progress.helperMs = static_cast<std::uint64_t>(std::chrono::duration_cast<std::chrono::milliseconds>(
            std::chrono::steady_clock::now() - shared.began).count());
        if (!sink.frame(progress, rows, ending)) return false;
        if (ending || !last) return true;
    }
}

/// Sends a frame every 100 ms until it is stopped; the scan thread may be blocked in the system the whole time.
class Reporter {
public:
    Reporter(Shared& shared, FileUsersSink& sink) : stop(CreateEventW(nullptr, TRUE, FALSE, nullptr))
    {
        if (!stop) throw std::runtime_error("Reporter event unavailable");
        try {
            thread = std::thread([this, &shared, &sink] {
                try {
                    while (WaitForSingleObject(stop.get(), beatMs) == WAIT_TIMEOUT)
                        if (!sendFrames(shared, sink, false)) { refused = true; return; }
                } catch (...) { refused = true; }
            });
        } catch (const std::system_error&) { throw std::runtime_error("Reporter thread unavailable"); }
    }
    ~Reporter() { finish(); }
    /// Stops the frames; false when one of them could not be delivered.
    bool finish()
    {
        if (thread.joinable()) { SetEvent(stop.get()); thread.join(); }
        return !refused;
    }
private:
    DetailHandle stop;
    std::thread thread;
    bool refused{};
};

}

std::uint32_t matchFileUserName(std::wstring_view name, std::wstring_view target, bool directory) noexcept
{
    if (target.empty() || name.size() < target.size()
        || CompareStringOrdinal(name.data(), static_cast<int>(target.size()), target.data(), static_cast<int>(target.size()), TRUE) != CSTR_EQUAL) return 0;
    if (name.size() == target.size()) return details::fileUserMatchPath;
    const auto next = name[target.size()];
    // A named stream belongs to the file or directory in front of the colon.
    if (next == L':') return details::fileUserMatchPath;
    return directory && next == L'\\' ? details::fileUserMatchUnder : 0;
}

std::wstring_view fileUserVolume(std::wstring_view name) noexcept
{
    constexpr std::wstring_view device = L"\\Device\\";
    if (name.size() <= device.size() || name.substr(0, device.size()) != device) return {};
    const auto end = name.find(L'\\', device.size());
    return end == device.size() ? std::wstring_view{} : name.substr(0, end);
}

std::wstring_view comparableFileUserName(std::wstring_view name, std::wstring& storage)
{
    constexpr std::wstring_view device = L"\\Device\\", provider = L"\\Device\\Mup";
    if (!startsWith(name, device)) return name;
    const auto end = name.find(L'\\', device.size());
    if (end == std::wstring_view::npos || end == device.size()) return name;
    const bool network = end == provider.size() && startsWith(name, provider);
    auto rest = name.substr(end);
    bool dropped = false;
    while (rest.size() > 1 && rest[1] == L';') {
        const auto next = rest.find(L'\\', 1);
        // Below the network provider every part that starts with a semicolon names how the file was reached. Below any
        // other device only the connection of a drive (";Z:…") in front of more parts is one: no file name holds a colon
        // there, while ";Z:notes" at the end is a stream of a file.
        if (!network && (dropped || next == std::wstring_view::npos || rest.size() < 4 || rest[3] != L':'
            || !((rest[2] >= L'A' && rest[2] <= L'Z') || (rest[2] >= L'a' && rest[2] <= L'z')))) break;
        rest = next == std::wstring_view::npos ? std::wstring_view{} : rest.substr(next);
        dropped = true;
    }
    if (!dropped) return name;
    storage.assign(provider).append(rest);
    return storage;
}

bool fileUserDevicePath(std::wstring_view path, const std::function<std::wstring(wchar_t)>& mapping, std::wstring& native)
{
    constexpr std::wstring_view dos = L"\\??\\", dosNetwork = L"\\??\\UNC\\";
    std::wstring current(path), storage;
    // A drive made by subst can point at another one; eight steps are more than any real chain and end a loop.
    for (unsigned step = 0; step < 8; ++step) {
        if (uncPath(current)) { native.assign(comparableFileUserName(L"\\Device\\Mup" + current.substr(1), storage)); return true; }
        if (!drivePath(current)) return false;
        auto target = mapping(current[0]);
        while (target.size() > 1 && target.back() == L'\\') target.pop_back();
        if (target.empty()) return false;
        const auto rest = current.substr(2);
        if (startsWith(target, dosNetwork)) current = L"\\\\" + target.substr(dosNetwork.size()) + rest;
        else if (startsWith(target, dos)) current = target.substr(dos.size()) + rest;
        else { native.assign(comparableFileUserName(target + rest, storage)); return true; }
    }
    return false;
}

bool fileUserDevicePath(std::wstring_view path, std::wstring& native)
{
    return fileUserDevicePath(path, [](wchar_t letter) {
        const wchar_t drive[3]{letter, L':', L'\0'};
        std::vector<wchar_t> device(details::maximumStringChars + 1);
        const auto length = QueryDosDeviceW(drive, device.data(), static_cast<DWORD>(device.size()));
        // Only the first string is the current mapping.
        return length && length <= device.size() ? std::wstring(device.data(), std::find(device.data(), device.data() + length, L'\0')) : std::wstring();
    }, native);
}

std::uint64_t readCurrentDirectoryHandle(HANDLE process) noexcept
{
    static_assert(offsetof(PEB, ProcessParameters) == 0x20 && offsetof(RTL_USER_PROCESS_PARAMETERS, CurrentDirectory) == 0x38
        && offsetof(CURDIR, Handle) == 0x10 && sizeof(CURDIR) == 0x18);
    static_assert(offsetof(PEB32, ProcessParameters) == 0x10 && offsetof(RTL_USER_PROCESS_PARAMETERS32, CurrentDirectory) == 0x24
        && offsetof(CURDIR32, Handle) == 8 && sizeof(CURDIR32) == 12);
    // The layout was checked on Windows 10 and 11 (builds 10240 to 26300); an older system is not asked.
    static const bool known = [] {
        RTL_OSVERSIONINFOW version{}; version.dwOSVersionInfoSize = sizeof(version);
        return NT_SUCCESS(RtlGetVersion(&version)) && version.dwBuildNumber >= 10240;
    }();
    ULONG_PTR wow64{};
    if (!known || !NT_SUCCESS(NtQueryInformationProcess(process, ProcessWow64Information, &wow64, sizeof(wow64), nullptr))) return 0;
    // The block starts with its own sizes; a current directory that lies outside the size it states is not read.
    struct Sizes { ULONG maximumLength, length; };
    if (wow64) {
        // A 32-bit process changes its directory in its 32-bit parameters only.
        constexpr std::size_t end = offsetof(RTL_USER_PROCESS_PARAMETERS32, CurrentDirectory) + sizeof(CURDIR32);
        ULONG parameters{}; std::byte block[end]{};
        if (!readRemote(process, wow64 + offsetof(PEB32, ProcessParameters), &parameters, sizeof(parameters))
            || !readRemote(process, parameters, block, sizeof(block))) return 0;
        Sizes sizes{}; CURDIR32 directory{};
        std::memcpy(&sizes, block, sizeof(sizes)); std::memcpy(&directory, block + offsetof(RTL_USER_PROCESS_PARAMETERS32, CurrentDirectory), sizeof(directory));
        return sizes.length >= end && sizes.length <= sizes.maximumLength ? directory.Handle : 0;
    }
    constexpr std::size_t end = offsetof(RTL_USER_PROCESS_PARAMETERS, CurrentDirectory) + sizeof(CURDIR);
    PROCESS_BASIC_INFORMATION basic{}; ULONG used{};
    std::uint64_t parameters{}; std::byte block[end]{};
    if (!NT_SUCCESS(NtQueryInformationProcess(process, ProcessBasicInformation, &basic, sizeof(basic), &used)) || used != sizeof(basic)
        || !readRemote(process, reinterpret_cast<std::uintptr_t>(basic.PebBaseAddress) + offsetof(PEB, ProcessParameters), &parameters, sizeof(parameters))
        || !readRemote(process, parameters, block, sizeof(block))) return 0;
    Sizes sizes{}; CURDIR directory{};
    std::memcpy(&sizes, block, sizeof(sizes)); std::memcpy(&directory, block + offsetof(RTL_USER_PROCESS_PARAMETERS, CurrentDirectory), sizeof(directory));
    return sizes.length >= end && sizes.length <= sizes.maximumLength ? static_cast<std::uint64_t>(reinterpret_cast<std::uintptr_t>(directory.Handle)) : 0;
}

void readRestartManager(const ProcessDetailsRequest& request, ProcessDetailsResult& result)
{
    if (request.paths.empty() || request.paths.size() > details::maximumRestartManagerFiles) { result.state = details::ResultState::invalidRequest; return; }
    RestartManagerApi api;
    if (!api.load()) { fail(result, GetLastError() ? GetLastError() : ERROR_MOD_NOT_FOUND); return; }
    DWORD session{};
    wchar_t key[CCH_RM_SESSION_KEY + 1]{};
    if (const auto error = api.start(&session, 0, key)) { fail(result, error); return; }
    struct Session { RestartManagerApi& api; DWORD value; ~Session() { api.end(value); } } owned{api, session};
    std::vector<const wchar_t*> files;
    files.reserve(request.paths.size());
    for (const auto& path : request.paths) files.push_back(path.c_str());
    if (const auto error = api.registerResources(session, static_cast<UINT>(files.size()), files.data(), 0, nullptr, 0, nullptr)) { fail(result, error); return; }
    std::vector<RM_PROCESS_INFO> found;
    UINT count = 0;
    for (unsigned attempt = 0;; ++attempt) {
        UINT needed = 0; DWORD reasons = 0;
        count = static_cast<UINT>(found.size());
        const auto error = api.list(session, &needed, &count, found.empty() ? nullptr : found.data(), &reasons);
        if (!error) break;
        if (error != ERROR_MORE_DATA) { fail(result, error); return; }
        // The list can grow between the two calls.
        if (needed > details::maximumRestartManagerProcesses || attempt == 4) { result.state = details::ResultState::limitExceeded; return; }
        found.assign(std::size_t{needed} + 8, RM_PROCESS_INFO{});
    }
    if (count > found.size()) { fail(result, ERROR_INVALID_DATA); return; }
    ProcessDetailsResult census;
    readProcessOwners(censusRequest(request), census);
    if (census.state != details::ResultState::ok || !orderedCensus(census)) {
        result.state = census.state != details::ResultState::ok ? census.state : details::ResultState::error;
        result.win32Error = census.win32Error; result.ntStatus = census.ntStatus; return;
    }
    if (census.ownersUnverified) result.flags |= details::partialMetrics;
    result.restartManager.reserve(count);
    for (UINT i = 0; i < count; ++i) {
        const auto& info = found[i];
        RestartManagerDetail row;
        row.started100ns = ticks(info.Process.ProcessStartTime);
        row.applicationType = static_cast<std::uint32_t>(info.ApplicationType); row.status = info.AppStatus;
        row.session = info.TSSessionId; row.restartable = info.bRestartable != FALSE;
        row.application = boundedText(info.strAppName); row.service = boundedText(info.strServiceShortName);
        const auto* owner = censusProcess(census, info.Process.dwProcessId);
        // A PID that started at another time belongs to a later process, which the Restart Manager did not report.
        if (owner && owner->created100ns == row.started100ns) { row.identity = owner->identity; row.name = owner->name; }
        else {
            row.identity = {request.target.boot, info.Process.dwProcessId, GenerationKind::missing, 0};
            result.flags |= details::partialMetrics;
        }
        result.restartManager.push_back(std::move(row));
    }
    result.state = details::ResultState::ok;
}

details::ResultState scanFileUsers(const ProcessDetailsRequest& request, FileUsersSink& sink, ProcessDetailsResult& failure)
{
    const auto& options = request.fileUsers;
    if (request.target.boot.empty() || request.target.pid || request.target.generation
        || (request.target.generationKind != GenerationKind::creationTime && request.target.generationKind != GenerationKind::sequenceNumber)
        || request.paths.empty() || request.paths.size() > details::maximumFileUserTargets || options.reserved
        || options.targetCount != request.paths.size()) return details::ResultState::invalidRequest;

    Shared shared;
    shared.progress.phase = static_cast<std::uint32_t>(details::FileUsersPhase::preparing);
    // The first frame tells the reader that the worker runs before anything here can take long.
    if (!sendFrames(shared, sink, false)) return details::ResultState::error;
    Reporter reporter(shared, sink);

    ProcessDetailsResult census;
    readProcessOwners(censusRequest(request), census);
    if (census.state != details::ResultState::ok || !orderedCensus(census)) {
        reporter.finish();
        failure.win32Error = census.win32Error; failure.ntStatus = census.ntStatus;
        return census.state != details::ResultState::ok ? census.state : details::ResultState::error;
    }

    std::vector<std::byte> buffer(2048);
    std::vector<wchar_t> wide(1024);
    std::vector<Target> targets;
    std::uint32_t missing = 0, unopened = 0;
    bool identities = false;
    for (std::size_t i = 0; i < request.paths.size(); ++i) {
        Target target; target.index = static_cast<std::uint32_t>(i);
        const auto state = resolveTarget(request.paths[i], buffer, wide, target);
        if (state == TargetState::missing) { ++missing; continue; }
        if (state == TargetState::unopened) ++unopened;
        identities |= target.id.kind != 0;
        targets.push_back(std::move(target));
    }
    const auto fileType = targets.empty() ? 0 : fileTypeIndex();
    {
        std::scoped_lock guard(shared.lock);
        auto& progress = shared.progress;
        progress.targetsMissing = missing; progress.targetsUnopened = unopened;
        progress.processesTotal = static_cast<std::uint32_t>(census.owners.size());
        if (census.ownersUnverified) progress.flags |= details::fileUsersCensusPartial;
        if (!targets.empty() && !fileType) progress.flags |= details::fileUsersTypeUnknown;
        if (!targets.empty()) progress.phase = static_cast<std::uint32_t>(details::FileUsersPhase::scanning);
    }

    const auto self = GetCurrentProcessId();
    bool limited = false;
    std::wstring type, comparable;
    ProcessDetailsResult table;
    for (std::size_t at = 0; at < census.owners.size() && !targets.empty() && !limited; ++at) {
        const auto& owner = census.owners[at];
        const auto pid = owner.identity.pid;
        const bool resumed = pid == options.resumePid;
        if (pid == self || (options.scopePid && pid != options.scopePid) || pid < options.resumePid
            || (resumed && options.resumeHandle == skipProcess)) continue;
        {
            std::scoped_lock guard(shared.lock);
            auto& progress = shared.progress;
            progress.positionPid = pid; progress.positionHandle = 0; progress.processesDone = static_cast<std::uint32_t>(at);
            progress.processHandles = progress.processHandleIndex = 0;
        }
        constexpr DWORD access = PROCESS_QUERY_INFORMATION | PROCESS_DUP_HANDLE | SYNCHRONIZE;
        DetailHandle process(OpenProcess(access | PROCESS_VM_READ, FALSE, pid));
        if (!process && GetLastError() == ERROR_ACCESS_DENIED) process.reset(OpenProcess(access, FALSE, pid));
        if (!process) {
            // Anything but a refusal means that the process has ended since the census.
            if (GetLastError() == ERROR_ACCESS_DENIED) { std::scoped_lock guard(shared.lock); ++shared.progress.processesDenied; }
            continue;
        }
        const auto identity = queryProcessIdentity(process.get(), owner.identity.generationKind);
        if (identity.state != SampleState::valid || identity.identity != owner.identity) continue;
        const auto directory = readCurrentDirectoryHandle(process.get());
        table.handles.clear(); table.state = details::ResultState::unavailable;
        readProcessHandles(process.get(), table);
        if (table.state != details::ResultState::ok) { std::scoped_lock guard(shared.lock); ++shared.progress.processesDenied; continue; }
        auto& handles = table.handles;
        std::erase_if(handles, [&](const auto& entry) {
            return (fileType && entry.typeIndex != fileType) || (resumed && entry.value <= options.resumeHandle);
        });
        std::sort(handles.begin(), handles.end(), [](const auto& a, const auto& b) { return a.value < b.value; });
        { std::scoped_lock guard(shared.lock); shared.progress.processHandles = static_cast<std::uint32_t>(handles.size()); }
        for (const auto& entry : handles) {
            {
                // Published before the first question about the handle: a query that never returns leaves this position standing.
                std::scoped_lock guard(shared.lock);
                auto& progress = shared.progress;
                progress.positionHandle = entry.value; ++progress.processHandleIndex; ++progress.handlesExamined;
            }
            HANDLE raw = nullptr;
            if (!DuplicateHandle(process.get(), reinterpret_cast<HANDLE>(static_cast<std::uintptr_t>(entry.value)), GetCurrentProcess(),
                &raw, 0, FALSE, DUPLICATE_SAME_ACCESS)) {
                // A handle closed since the snapshot holds nothing any more.
                if (GetLastError() != ERROR_INVALID_HANDLE) { std::scoped_lock guard(shared.lock); ++shared.progress.handlesUnread; }
                continue;
            }
            DetailHandle copy(raw);
            if (!fileType && (!NT_SUCCESS(queryObjectText(copy.get(), false, type)) || type != L"File")) continue;
            // The device type is answered without waiting for the file object, unlike the name and the file ID below;
            // pipes and consoles, the usual objects busy with synchronous I/O, end here.
            if (GetFileType(copy.get()) != FILE_TYPE_DISK) continue;
            std::wstring_view name;
            const bool named = NT_SUCCESS(objectName(copy.get(), buffer, name)) && !name.empty();
            std::uint32_t match = 0, matched = 0;
            bool sameVolume = false;
            const auto compare = [&](std::wstring_view candidate) {
                const auto volume = fileUserVolume(candidate);
                for (const auto& target : targets) {
                    const auto found = matchFileUserName(candidate, target.native, target.directory);
                    // The target itself wins over a directory above it.
                    if (found && (!match || found == details::fileUserMatchPath)) { match = found; matched = target.index; }
                    if (found == details::fileUserMatchPath) break;
                    sameVolume |= target.id.kind != 0 && !volume.empty() && fileUserVolume(target.native) == volume;
                }
            };
            if (named) {
                compare(comparableFileUserName(name, comparable));
                // Only a name with a tilde can hold a short component; its long form costs one more query.
                std::wstring_view full;
                if (!match && name.find(L'~') != std::wstring_view::npos && normalizedName(copy.get(), wide, full)) {
                    compare(comparableFileUserName(full, comparable));
                    if (match) name = full;
                }
            }
            details::HandleFingerprint fingerprint{};
            if (!match && identities && (!named || sameVolume)) {
                // A hard link has another name; on the same volume the file ID tells that it is the same file.
                if (fileIdentity(copy.get(), fingerprint)) {
                    for (const auto& target : targets)
                        if (target.id == fingerprint) { match = details::fileUserMatchFileId; matched = target.index; break; }
                } else if (!named) { std::scoped_lock guard(shared.lock); ++shared.progress.handlesUnread; }
            } else if (!named) { std::scoped_lock guard(shared.lock); ++shared.progress.handlesUnread; }
            if (!match) continue;
            if (directory && entry.value == directory) match |= details::fileUserMatchWorkingDirectory;
            FileUserFinding row;
            row.identity = owner.identity; row.name = owner.name; row.path.assign(name);
            sanitize(row.name); sanitize(row.path);
            row.handle = entry.value; row.grantedAccess = entry.grantedAccess; row.typeIndex = entry.typeIndex;
            row.match = match; row.target = matched;
            if (fingerprint.kind || fileIdentity(copy.get(), fingerprint)) row.fingerprint = fingerprint;
            std::scoped_lock guard(shared.lock);
            if (shared.rows == details::maximumFileUserRows) { shared.progress.flags |= details::fileUsersRowLimit; limited = true; break; }
            ++shared.rows; shared.pending.push_back(std::move(row));
        }
    }
    if (!limited) {
        std::scoped_lock guard(shared.lock);
        shared.progress.processesDone = shared.progress.processesTotal;
    }
    // The beats end before the frames that finish the scan, so nothing follows the frame that says so.
    if (!reporter.finish() || !sendFrames(shared, sink, true)) return details::ResultState::error;
    return details::ResultState::ok;
}

}
