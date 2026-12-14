#include "device_guard.hpp"
#include <cfgmgr32.h>
#include <initguid.h>
#include <devpkey.h>
#include <algorithm>
#include <cstddef>
#include <span>
#include <utility>

namespace nks {
namespace {

// Lower-case service names of the storage drivers whose health queries are known to behave.
constexpr std::wstring_view verifiedControllers[]{L"stornvme", L"storahci", L"atapi"};
constexpr std::wstring_view usbControllers[]{L"usbstor", L"uaspstor"};
constexpr std::string_view recordPrefix = "NKS-DISK-HEALTH 1 ";
static_assert(recordPrefix.size() + 19 == DiskHealthGuard::recordBytes);

bool listed(std::wstring_view service, std::span<const std::wstring_view> names) noexcept
{
    return std::any_of(names.begin(), names.end(), [&](std::wstring_view name) {
        return service.size() == name.size() && std::equal(service.begin(), service.end(), name.begin(),
            [](wchar_t a, wchar_t b) { return (a >= L'A' && a <= L'Z' ? static_cast<wchar_t>(a + 32) : a) == b; });
    });
}

struct Record {
    char kind{};
    std::uint64_t device{};
};

std::optional<Record> parse(std::string_view text) noexcept
{
    if (text.size() != DiskHealthGuard::recordBytes || !text.starts_with(recordPrefix) || text.back() != '\n'
        || text[recordPrefix.size() + 1] != ' ') return std::nullopt;
    const char kind = text[recordPrefix.size()];
    if (kind != 'Q' && kind != 'I' && kind != 'F') return std::nullopt;
    std::uint64_t device = 0;
    for (const char digit : text.substr(recordPrefix.size() + 2, 16)) {
        const int value = digit >= '0' && digit <= '9' ? digit - '0' : digit >= 'a' && digit <= 'f' ? digit - 'a' + 10 : -1;
        if (value < 0) return std::nullopt;
        device = device << 4 | static_cast<unsigned>(value);
    }
    return Record{kind, device};
}

enum class Found { missing, busy, regular, foreign };

// Opens the name itself, never what a link there points to, and accepts only a plain file with a single name.
// A directory is opened as well, so that it is told apart from a file that is merely in use or being removed.
class File {
public:
    File(const std::wstring& path, DWORD access, DWORD share, DWORD disposition, DWORD flags = 0)
        : handle(CreateFileW(path.c_str(), access, share, nullptr, disposition, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT
            | (disposition == CREATE_NEW ? 0 : FILE_FLAG_BACKUP_SEMANTICS) | flags, nullptr))
    {
        if (handle == INVALID_HANDLE_VALUE) {
            const auto error = GetLastError();
            found = error == ERROR_FILE_NOT_FOUND || error == ERROR_PATH_NOT_FOUND ? Found::missing
                : error == ERROR_SHARING_VIOLATION || error == ERROR_FILE_EXISTS || error == ERROR_ALREADY_EXISTS
                    || error == ERROR_ACCESS_DENIED ? Found::busy : Found::foreign;
            return;
        }
        BY_HANDLE_FILE_INFORMATION information{};
        if (GetFileInformationByHandle(handle, &information) && information.nNumberOfLinks == 1
            && !(information.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT))) found = Found::regular;
        else { CloseHandle(handle); handle = INVALID_HANDLE_VALUE; }
    }
    ~File() { if (handle != INVALID_HANDLE_VALUE) CloseHandle(handle); }
    File(const File&) = delete;
    File& operator=(const File&) = delete;
    HANDLE release() noexcept { return std::exchange(handle, INVALID_HANDLE_VALUE); }

    HANDLE handle;
    Found found{Found::foreign};
};

std::optional<Record> read(HANDLE file)
{
    LARGE_INTEGER size{};
    char bytes[DiskHealthGuard::recordBytes]{};
    DWORD used = 0;
    if (!GetFileSizeEx(file, &size) || size.QuadPart != static_cast<LONGLONG>(sizeof(bytes))
        || !ReadFile(file, bytes, sizeof(bytes), &used, nullptr) || used != sizeof(bytes)) return std::nullopt;
    return parse({bytes, sizeof(bytes)});
}

bool write(HANDLE file, char kind, std::uint64_t device)
{
    const auto text = DiskHealthGuard::record(kind, device);
    LARGE_INTEGER start{};
    DWORD written = 0;
    return SetFilePointerEx(file, start, nullptr, FILE_BEGIN) && WriteFile(file, text.data(), static_cast<DWORD>(text.size()), &written, nullptr)
        && written == text.size() && SetEndOfFile(file) && FlushFileBuffers(file);
}

bool remove(HANDLE file)
{
    FILE_DISPOSITION_INFO disposition{TRUE};
    return SetFileInformationByHandle(file, FileDispositionInfo, &disposition, sizeof(disposition)) != FALSE;
}

bool locate(const std::wstring& instance, DEVINST& node)
{
    return !instance.empty() && CM_Locate_DevNodeW(&node, const_cast<DEVINSTID_W>(instance.c_str()), CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS;
}

}

DevicePower classifyDevicePower(std::optional<std::uint32_t> nodeState, std::optional<bool> handleOn) noexcept
{
    // DEVICE_POWER_STATE: 1 is D0, 2 to 4 are D1 to D3; anything else says nothing.
    if ((nodeState && *nodeState >= 2 && *nodeState <= 4) || handleOn == false) return DevicePower::asleep;
    return nodeState == 1u || handleOn == true ? DevicePower::working : DevicePower::unknown;
}

DiskHealthDecision decideDiskHealth(const DiskHealthInput& input) noexcept
{
    if (input.guard == DiskGuardState::failed)
        return {DiskHealthAction::disabledAfterFailure, input.failedHere ? L"Čtení vypnuto po selhání na tomto disku" : L"Čtení vypnuto po selhání na jiném disku"};
    if (!input.enabled) return {DiskHealthAction::disabledByUser, L"Vypnuto v nastavení"};
    // A bridge is never asked, whatever the settings say: its pass-through commands are the ones that upset devices.
    if (input.busType == diskBusUsb || listed(input.controllerService, usbControllers))
        return {DiskHealthAction::usbBridge, L"Nepodporováno přes USB"};
    if (!input.unverifiedControllers && !listed(input.controllerService, verifiedControllers))
        return {DiskHealthAction::unverifiedController, L"Nepodporováno na tomto řadiči"};
    if (input.guard == DiskGuardState::unavailable) return {DiskHealthAction::guardUnavailable, L"Měření nedostupné"};
    if (input.power == DevicePower::asleep) return {DiskHealthAction::asleep, L"Uspaný"};
    if (input.power == DevicePower::unknown) return {DiskHealthAction::powerUnknown, L"Stav napájení nezjištěn"};
    if (input.media != DiskMedia::solidState) {
        // A disk that may have spun down on its own is left alone until something else has used it. When its
        // transfers cannot be counted, nothing tells whether it spins, and it is left alone as well.
        if (!input.activityKnown) return {DiskHealthAction::activityUnknown, L"Aktivitu disku nelze změřit"};
        if (!input.activity) return {DiskHealthAction::idle, L"Čeká na aktivitu disku"};
    }
    return {DiskHealthAction::query, L""};
}

std::wstring diskHealthAge(std::chrono::seconds age)
{
    const auto seconds = std::max<long long>(age.count(), 0);
    if (seconds < 60) return std::to_wstring(seconds) + L" s";
    if (seconds < 3600) return std::to_wstring(seconds / 60) + L" min";
    if (seconds < 172800) return std::to_wstring(seconds / 3600) + L" h";
    return std::to_wstring(seconds / 86400) + L" d";
}

bool diskHealthKeepsReading(DiskHealthAction action) noexcept
{
    return action == DiskHealthAction::asleep || action == DiskHealthAction::powerUnknown || action == DiskHealthAction::idle
        || action == DiskHealthAction::activityUnknown || action == DiskHealthAction::guardUnavailable;
}

std::vector<HardwareFact> diskHealthShown(const DiskHealthDecision& decision, const std::vector<HardwareFact>& reading,
    std::chrono::seconds age, std::wstring_view controller)
{
    if (diskHealthKeepsReading(decision.action) && !reading.empty()) {
        const bool asleep = decision.action == DiskHealthAction::asleep || decision.action == DiskHealthAction::powerUnknown;
        const auto old = diskHealthAge(age);
        auto shown = reading;
        for (auto& fact : shown) {
            if (fact.name != L"Teplota") continue;
            // The temperature of a disk that has gone to sleep since says nothing about it now.
            if (asleep) fact.value = decision.text;
            else if (fact.value.ends_with(L" °C")) fact.value += L" · stáří " + old;
        }
        shown.push_back({L"Stáří údajů SMART", old});
        return shown;
    }
    std::vector<HardwareFact> shown{{L"SMART", decision.text}, {L"Teplota", decision.text}};
    if (decision.action == DiskHealthAction::unverifiedController)
        shown.push_back({L"Ovladač řadiče", controller.empty() ? std::wstring(L"Windows nehlásí") : std::wstring(controller)});
    if (decision.action == DiskHealthAction::disabledAfterFailure)
        shown.push_back({L"Obnovení čtení", L"Nastavení → Číst zdraví a teplotu disků"});
    return shown;
}

GpuTemperatureAction decideGpuTemperature(DevicePower power, bool node) noexcept
{
    if (power == DevicePower::asleep) return GpuTemperatureAction::asleep;
    return power == DevicePower::unknown && node ? GpuTemperatureAction::powerUnknown : GpuTemperatureAction::query;
}

std::wstring deviceInstanceId(unsigned long node)
{
    wchar_t id[MAX_DEVICE_ID_LEN + 1]{};
    return CM_Get_Device_IDW(node, id, MAX_DEVICE_ID_LEN, 0) == CR_SUCCESS ? id : L"";
}

std::wstring deviceControllerService(const std::wstring& instance)
{
    DEVINST node{}, parent{};
    wchar_t name[256]{};
    ULONG bytes = sizeof(name) - sizeof(wchar_t);
    DEVPROPTYPE type{};
    if (!locate(instance, node) || CM_Get_Parent(&parent, node, 0) != CR_SUCCESS
        || CM_Get_DevNode_PropertyW(parent, &DEVPKEY_Device_Service, &type, reinterpret_cast<PBYTE>(name), &bytes, 0) != CR_SUCCESS
        || type != DEVPROP_TYPE_STRING) return {};
    return name;
}

std::optional<std::uint32_t> deviceNodePowerState(const std::wstring& instance)
{
    DEVINST node{};
    CM_POWER_DATA data{};
    ULONG bytes = sizeof(data);
    DEVPROPTYPE type{};
    if (!locate(instance, node)
        || CM_Get_DevNode_PropertyW(node, &DEVPKEY_Device_PowerData, &type, reinterpret_cast<PBYTE>(&data), &bytes, 0) != CR_SUCCESS
        || type != DEVPROP_TYPE_BINARY || bytes < offsetof(CM_POWER_DATA, PD_Capabilities)) return std::nullopt;
    return static_cast<std::uint32_t>(data.PD_MostRecentPowerState);
}

DiskHealthGuard::DiskHealthGuard(std::wstring directory, std::chrono::milliseconds limit) : directory(std::move(directory)), limit(limit) {}

DiskHealthGuard::~DiskHealthGuard()
{
    if (watchdog.joinable()) {
        watchdog.request_stop();
        signal.notify_all();
        watchdog.join();
    }
    if (marker != INVALID_HANDLE_VALUE) CloseHandle(marker);
    release();
}

std::uint64_t DiskHealthGuard::deviceKey(std::wstring_view id) noexcept
{
    std::uint64_t hash = 14695981039346656037ull;
    for (const wchar_t unit : id)
        for (const auto byte : {static_cast<unsigned>(unit) & 0xffu, (static_cast<unsigned>(unit) >> 8) & 0xffu}) {
            hash ^= byte;
            hash *= 1099511628211ull;
        }
    return hash ? hash : 1;
}

std::string DiskHealthGuard::record(char kind, std::uint64_t device)
{
    static constexpr char digits[] = "0123456789abcdef";
    std::string text(recordPrefix);
    text += kind;
    text += ' ';
    for (int shift = 60; shift >= 0; shift -= 4) text += digits[(device >> shift) & 15];
    text += '\n';
    return text;
}

// Holding the folder open without delete sharing keeps it and its parents from being renamed or swapped for a link
// while records in it change.
DiskHealthGuard::Folder DiskHealthGuard::pin(bool create)
{
    if (folder != INVALID_HANDLE_VALUE) return Folder::held;
    if (directory.size() < 4 || !((directory[1] == L':' && directory[2] == L'\\') || directory.starts_with(L"\\\\"))) return Folder::untrusted;
    if (create && !CreateDirectoryW(directory.c_str(), nullptr) && GetLastError() != ERROR_ALREADY_EXISTS) return Folder::untrusted;
    const HANDLE handle = CreateFileW(directory.c_str(), FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES | SYNCHRONIZE, FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (handle == INVALID_HANDLE_VALUE) {
        const auto error = GetLastError();
        return error == ERROR_FILE_NOT_FOUND || error == ERROR_PATH_NOT_FOUND ? Folder::missing : Folder::untrusted;
    }
    FILE_ATTRIBUTE_TAG_INFO attributes{};
    if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfo, &attributes, sizeof(attributes))
        || !(attributes.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) || (attributes.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)) {
        CloseHandle(handle);
        return Folder::untrusted;
    }
    folder = handle;
    return Folder::held;
}

void DiskHealthGuard::release()
{
    if (folder != INVALID_HANDLE_VALUE) CloseHandle(folder);
    folder = INVALID_HANDLE_VALUE;
}

bool DiskHealthGuard::writeFailure(std::uint64_t device) const
{
    File file(directory + L'\\' + failureName, GENERIC_READ | GENERIC_WRITE, 0, OPEN_ALWAYS);
    return file.found == Found::regular && write(file.handle, 'F', device);
}

DiskGuardState DiskHealthGuard::evaluate()
{
    failed = 0;
    bool recorded = false;
    {
        File file(directory + L'\\' + failureName, GENERIC_READ | DELETE, FILE_SHARE_READ, OPEN_EXISTING);
        if (file.found == Found::foreign || file.found == Found::busy) return DiskGuardState::unavailable;
        if (file.found == Found::regular) {
            const auto record = read(file.handle);
            if (record && record->kind == 'F') { failed = record->device; recorded = true; }
            else remove(file.handle);
        }
    }
    if (marker == INVALID_HANDLE_VALUE) {
        // Asking for delete access fails while another instance holds its record open, so only an abandoned one is read.
        File file(directory + L'\\' + markerName, GENERIC_READ | DELETE, FILE_SHARE_READ, OPEN_EXISTING);
        if (file.found == Found::foreign) return DiskGuardState::unavailable;
        if (file.found == Found::regular) {
            const auto record = read(file.handle);
            if (!record || record->kind != 'Q' || recorded) remove(file.handle);
            else {
                // Nothing holds the record and it still names a running query: the system went down during it.
                failed = record->device;
                recorded = true;
                // When the failure cannot be written to its own file, the record stays as the only trace of it.
                if (writeFailure(failed)) remove(file.handle);
            }
        }
    }
    return recorded ? DiskGuardState::failed : DiskGuardState::clear;
}

DiskGuardState DiskHealthGuard::refresh(Clock::time_point answerBy)
{
    std::lock_guard lock(mutex);
    evaluated = true;
    answerLimit = answerBy;
    if (tripped) return current = DiskGuardState::failed;
    if (marker != INVALID_HANDLE_VALUE) return current;
    const auto pinned = pin(false);
    if (pinned == Folder::missing) { failed = 0; return current = DiskGuardState::clear; }
    return current = pinned == Folder::held ? evaluate() : DiskGuardState::unavailable;
}

DiskGuardState DiskHealthGuard::state()
{
    std::unique_lock lock(mutex);
    if (evaluated) return current;
    lock.unlock();
    const auto result = refresh();
    finish();
    return result;
}

std::uint64_t DiskHealthGuard::failedDevice()
{
    std::lock_guard lock(mutex);
    return current == DiskGuardState::failed ? failed : 0;
}

bool DiskHealthGuard::begin(std::uint64_t device)
{
    std::unique_lock lock(mutex);
    if (!evaluated || tripped || current != DiskGuardState::clear) return false;
    // A query starts with at least half of the round ahead of it; one that would not is left to the next round.
    const auto enough = [&](Clock::time_point end) { return end - Clock::now() >= limit / 2; };
    if (marker == INVALID_HANDLE_VALUE) {
        // The round ends early enough for the watchdog to put a query that never returns on record before the
        // helper is terminated. What came before the round in the same request has used up part of that time.
        const auto roundEnd = [&] { return (std::min)(Clock::now() + limit, answerLimit - answerReserve); };
        if (!enough(roundEnd())) return false;
        if (folder == INVALID_HANDLE_VALUE) {
            if (pin(true) != Folder::held) { current = DiskGuardState::unavailable; return false; }
            if ((current = evaluate()) != DiskGuardState::clear) return false;
        }
        File file(directory + L'\\' + markerName, GENERIC_READ | GENERIC_WRITE | DELETE, FILE_SHARE_READ, CREATE_NEW, FILE_FLAG_DELETE_ON_CLOSE);
        // Another instance is in its own round, or the name is taken: no record, so no query this time.
        if (file.found != Found::regular) return false;
        marker = file.release();
        deadline = roundEnd();
        ++round;
    } else if (!enough(deadline)) return false;
    if (!write(marker, 'Q', device)) {
        CloseHandle(marker);
        marker = INVALID_HANDLE_VALUE;
        return false;
    }
    // Flushing the record to a slow disk can use up the round by itself.
    if (!enough(deadline)) return false;
    armedDevice = device;
    watched = Clock::now();
    armed = true;
    if (!watchdog.joinable()) watchdog = std::jthread([this](std::stop_token stop) { watch(stop); });
    lock.unlock();
    signal.notify_all();
    return true;
}

void DiskHealthGuard::end()
{
    { std::lock_guard lock(mutex); armed = false; }
    signal.notify_all();
}

void DiskHealthGuard::finish()
{
    {
        std::lock_guard lock(mutex);
        armed = false;
        if (marker != INVALID_HANDLE_VALUE) {
            // The removal is not on disk yet. Should a crash bring the file back, it says that no query was running.
            write(marker, 'I', 0);
            CloseHandle(marker);
            marker = INVALID_HANDLE_VALUE;
        }
        release();
    }
    signal.notify_all();
}

bool DiskHealthGuard::reset()
{
    std::lock_guard lock(mutex);
    const bool held = folder != INVALID_HANDLE_VALUE;
    tripped = false;
    failed = 0;
    evaluated = true;
    // A watchdog that is still trying to write the failure gives up on it.
    signal.notify_all();
    const auto pinned = pin(false);
    if (pinned != Folder::held) {
        current = pinned == Folder::missing ? DiskGuardState::clear : DiskGuardState::unavailable;
        return pinned == Folder::missing;
    }
    {
        File file(directory + L'\\' + failureName, DELETE, FILE_SHARE_READ, OPEN_EXISTING);
        if (file.found == Found::regular) remove(file.handle);
    }
    if (marker == INVALID_HANDLE_VALUE) {
        File file(directory + L'\\' + markerName, DELETE, FILE_SHARE_READ, OPEN_EXISTING);
        if (file.found == Found::regular) remove(file.handle);
    }
    current = evaluate();
    if (!held) release();
    return current == DiskGuardState::clear;
}

void DiskHealthGuard::watch(std::stop_token stop)
{
    using namespace std::chrono_literals;
    constexpr auto slice = 200ms;
    // A late look that still fits into the reserve is an overloaded computer and moves nothing: the round has to end
    // before the helper is terminated. Only a longer standstill is one the query stood through as well.
    constexpr auto frozen = answerReserve;
    std::unique_lock lock(mutex);
    while (!stop.stop_requested()) {
        if (!armed) {
            signal.wait(lock, stop, [&] { return armed; });
            continue;
        }
        // The round is watched in short steps, each measured from the previous look at the clock.
        const auto seen = round;
        const auto due = (std::min)(watched + slice, deadline);
        if (signal.wait_until(lock, stop, due, [&] { return !armed || round != seen; }) || stop.stop_requested()) continue;
        const auto now = Clock::now();
        // A look that comes long after it was due means the helper itself stood still: the computer slept or the
        // process was suspended. The query did not have that time either, so the round is extended by it.
        const auto late = now - due;
        watched = now;
        if (late > frozen) {
            deadline += late;
            continue;
        }
        if (now < deadline) continue;
        // The round ran out of time with a query still out: it is recorded as failed while the helper is still alive.
        const auto device = armedDevice;
        armed = false;
        tripped = true;
        failed = device;
        current = DiskGuardState::failed;
        // Without the record on disk the next helper would ask the same disk again. A file that a scanner or another
        // instance holds for a moment is tried again until the record is written or the failure is reset.
        for (auto pause = 25ms; !writeFailure(device); pause = (std::min)(pause * 2, 1000ms))
            if (signal.wait_for(lock, stop, pause, [&] { return !tripped; }) || stop.stop_requested()) break;
    }
}

}
