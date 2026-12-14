#include "collectors/device_guard.hpp"
#include <cfgmgr32.h>
#include <tlhelp32.h>
#include <winioctl.h>
#include <cstring>
#include <iostream>
#include <stdexcept>

namespace {

using nks::DevicePower;
using nks::DiskGuardState;
using nks::DiskHealthAction;
using nks::DiskHealthGuard;
using nks::DiskMedia;

void require(bool value, const char* message) { if (!value) throw std::runtime_error(message); }

constexpr std::uint32_t busSata = 11, busNvme = 17, busRaid = 8;

nks::DiskHealthInput ssd(std::wstring_view service = L"stornvme")
{
    nks::DiskHealthInput input;
    input.busType = busNvme;
    input.controllerService = service;
    input.power = DevicePower::working;
    input.media = DiskMedia::solidState;
    return input;
}

bool decides(const nks::DiskHealthInput& input, DiskHealthAction action, const wchar_t* text)
{
    const auto decision = nks::decideDiskHealth(input);
    return decision.action == action && std::wstring_view(decision.text) == text;
}

void powerStates()
{
    using nks::classifyDevicePower;
    require(classifyDevicePower(std::nullopt, std::nullopt) == DevicePower::unknown, "No answer became a power state");
    require(classifyDevicePower(0, std::nullopt) == DevicePower::unknown && classifyDevicePower(5, std::nullopt) == DevicePower::unknown,
        "An unspecified device node state became a power state");
    require(classifyDevicePower(1, std::nullopt) == DevicePower::working, "D0 was not working");
    for (std::uint32_t state = 2; state <= 4; ++state) {
        require(classifyDevicePower(state, std::nullopt) == DevicePower::asleep, "A low-power device node state was not asleep");
        require(classifyDevicePower(state, true) == DevicePower::asleep, "A handle overruled a sleeping device node");
    }
    require(classifyDevicePower(1, false) == DevicePower::asleep && classifyDevicePower(std::nullopt, false) == DevicePower::asleep,
        "A handle that reports the device off was not asleep");
    require(classifyDevicePower(std::nullopt, true) == DevicePower::working && classifyDevicePower(0, true) == DevicePower::working,
        "A handle that reports the device on was not working");
    require(nks::decideGpuTemperature(DevicePower::working, true) == nks::GpuTemperatureAction::query
        && nks::decideGpuTemperature(DevicePower::working, false) == nks::GpuTemperatureAction::query, "A powered adapter was not asked");
    require(nks::decideGpuTemperature(DevicePower::asleep, true) == nks::GpuTemperatureAction::asleep
        && nks::decideGpuTemperature(DevicePower::asleep, false) == nks::GpuTemperatureAction::asleep, "A sleeping adapter was asked");
    // An adapter without a device node cannot report sleep at all and keeps its temperature.
    require(nks::decideGpuTemperature(DevicePower::unknown, false) == nks::GpuTemperatureAction::query,
        "An adapter without a device node lost its temperature");
    require(nks::decideGpuTemperature(DevicePower::unknown, true) == nks::GpuTemperatureAction::powerUnknown,
        "An adapter whose device node does not tell its power state was asked");
}

void diskDecisions()
{
    require(decides(ssd(), DiskHealthAction::query, L""), "A powered SSD on a verified driver was not read");
    for (const auto* service : {L"stornvme", L"storahci", L"atapi", L"StorNVMe", L"STORAHCI", L"Atapi"})
        require(decides(ssd(service), DiskHealthAction::query, L""), "A verified controller driver was refused");

    auto input = ssd();
    input.power = DevicePower::asleep;
    require(decides(input, DiskHealthAction::asleep, L"Uspaný"), "A sleeping disk was asked");
    input.activity = true;
    require(decides(input, DiskHealthAction::asleep, L"Uspaný"), "Activity let a sleeping disk be asked");
    input.power = DevicePower::unknown;
    require(decides(input, DiskHealthAction::powerUnknown, L"Stav napájení nezjištěn"), "A disk of unknown power was asked");

    auto hdd = ssd(L"storahci");
    hdd.busType = busSata;
    hdd.media = DiskMedia::rotational;
    require(decides(hdd, DiskHealthAction::idle, L"Čeká na aktivitu disku"), "A hard disk without activity was asked");
    hdd.activity = true;
    require(decides(hdd, DiskHealthAction::query, L""), "A hard disk with activity was not read");
    hdd.power = DevicePower::asleep;
    require(decides(hdd, DiskHealthAction::asleep, L"Uspaný"), "Sleep did not come before the activity rule");
    auto unknownMedia = ssd(L"storahci");
    unknownMedia.media = DiskMedia::unknown;
    require(decides(unknownMedia, DiskHealthAction::idle, L"Čeká na aktivitu disku"), "A disk of unknown kind was treated as an SSD");
    unknownMedia.activity = true;
    require(decides(unknownMedia, DiskHealthAction::query, L""), "A disk of unknown kind was not read after activity");

    // Without a value from the transfer counters nothing tells whether a hard disk spins.
    auto unmeasured = ssd(L"storahci");
    unmeasured.media = DiskMedia::rotational;
    unmeasured.activityKnown = false;
    require(decides(unmeasured, DiskHealthAction::activityUnknown, L"Aktivitu disku nelze změřit"),
        "A hard disk whose activity cannot be measured was asked, or is said to wait for activity");
    unmeasured.media = DiskMedia::unknown;
    require(decides(unmeasured, DiskHealthAction::activityUnknown, L"Aktivitu disku nelze změřit"), "A disk of unknown kind was asked without a measured activity");
    unmeasured.power = DevicePower::asleep;
    require(decides(unmeasured, DiskHealthAction::asleep, L"Uspaný"), "Sleep did not come before the missing activity measurement");
    unmeasured.power = DevicePower::working;
    unmeasured.media = DiskMedia::solidState;
    require(decides(unmeasured, DiskHealthAction::query, L""), "An SSD was held back for an activity it does not need");

    auto usb = ssd(L"storahci");
    usb.busType = nks::diskBusUsb;
    require(decides(usb, DiskHealthAction::usbBridge, L"Nepodporováno přes USB"), "A disk on the USB bus was asked");
    usb.unverifiedControllers = true;
    require(decides(usb, DiskHealthAction::usbBridge, L"Nepodporováno přes USB"), "The unverified setting reached a USB disk");
    for (const auto* service : {L"USBSTOR", L"usbstor", L"UASPStor", L"uaspstor"}) {
        auto bridge = ssd(service);
        bridge.busType = busSata;
        require(decides(bridge, DiskHealthAction::usbBridge, L"Nepodporováno přes USB"), "A USB bridge driver was asked");
        bridge.unverifiedControllers = true;
        require(decides(bridge, DiskHealthAction::usbBridge, L"Nepodporováno přes USB"), "The unverified setting reached a USB bridge");
    }

    for (const auto* service : {L"vendorraid", L"", L"stornvme2", L"stor", L"atapi "}) {
        auto other = ssd(service);
        other.busType = busRaid;
        require(decides(other, DiskHealthAction::unverifiedController, L"Nepodporováno na tomto řadiči"), "An unverified controller driver was asked");
        other.unverifiedControllers = true;
        require(decides(other, DiskHealthAction::query, L""), "The unverified setting did not allow the controller");
        other.power = DevicePower::asleep;
        require(decides(other, DiskHealthAction::asleep, L"Uspaný"), "The unverified setting woke a sleeping disk");
    }

    auto failed = ssd();
    failed.guard = DiskGuardState::failed;
    require(decides(failed, DiskHealthAction::disabledAfterFailure, L"Čtení vypnuto po selhání na jiném disku"), "A recorded failure did not stop the reading");
    failed.failedHere = true;
    require(decides(failed, DiskHealthAction::disabledAfterFailure, L"Čtení vypnuto po selhání na tomto disku"), "The failed disk was not named");
    failed.unverifiedControllers = true;
    failed.activity = true;
    failed.enabled = false;
    require(decides(failed, DiskHealthAction::disabledAfterFailure, L"Čtení vypnuto po selhání na tomto disku"), "A recorded failure was hidden by a setting");

    auto off = ssd();
    off.enabled = false;
    require(decides(off, DiskHealthAction::disabledByUser, L"Vypnuto v nastavení"), "A disk was read with the reading switched off");
    off.unverifiedControllers = true;
    off.controllerService = L"vendorraid";
    require(decides(off, DiskHealthAction::disabledByUser, L"Vypnuto v nastavení"), "The unverified setting overruled the main one");

    auto unguarded = ssd();
    unguarded.guard = DiskGuardState::unavailable;
    require(decides(unguarded, DiskHealthAction::guardUnavailable, L"Měření nedostupné"), "A disk was read without a usable record");
    unguarded.busType = nks::diskBusUsb;
    require(decides(unguarded, DiskHealthAction::usbBridge, L"Nepodporováno přes USB"), "A missing record hid the reason a USB disk is not read");
}

std::wstring value(const std::vector<nks::HardwareFact>& facts, std::wstring_view name)
{
    for (const auto& fact : facts) if (fact.name == name) return fact.value;
    return L"<missing>";
}

void shownFacts()
{
    using namespace std::chrono_literals;
    require(nks::diskHealthAge(-5s) == L"0 s" && nks::diskHealthAge(0s) == L"0 s" && nks::diskHealthAge(59s) == L"59 s", "Age in seconds is wrong");
    require(nks::diskHealthAge(60s) == L"1 min" && nks::diskHealthAge(3599s) == L"59 min", "Age in minutes is wrong");
    require(nks::diskHealthAge(3600s) == L"1 h" && nks::diskHealthAge(172799s) == L"47 h", "Age in hours is wrong");
    require(nks::diskHealthAge(172800s) == L"2 d" && nks::diskHealthAge(864000s) == L"10 d", "Age in days is wrong");

    const std::vector<nks::HardwareFact> reading{{L"SMART", L"Selhání není hlášeno"}, {L"Teplota", L"31,0 °C"}, {L"Aktualizace SMART / teploty", L"30 s"}};
    const auto asleep = nks::diskHealthShown({DiskHealthAction::asleep, L"Uspaný"}, reading, 120s, L"storahci");
    require(asleep.size() == 4 && value(asleep, L"SMART") == L"Selhání není hlášeno" && value(asleep, L"Teplota") == L"Uspaný"
        && value(asleep, L"Stáří údajů SMART") == L"2 min", "A sleeping disk did not keep its last health with its age");
    const auto idle = nks::diskHealthShown({DiskHealthAction::idle, L"Čeká na aktivitu disku"}, reading, 45s, L"storahci");
    require(value(idle, L"Teplota") == L"31,0 °C · stáří 45 s" && value(idle, L"Stáří údajů SMART") == L"45 s"
        && value(idle, L"SMART") == L"Selhání není hlášeno", "An idle hard disk did not keep its reading marked with its age");
    const std::vector<nks::HardwareFact> noTemperature{{L"SMART", L"Selhání není hlášeno"}, {L"Teplota", L"Měření nedostupné"}};
    require(value(nks::diskHealthShown({DiskHealthAction::idle, L"Čeká na aktivitu disku"}, noTemperature, 45s, L""), L"Teplota") == L"Měření nedostupné",
        "An age was attached to a temperature that was never read");
    const auto first = nks::diskHealthShown({DiskHealthAction::asleep, L"Uspaný"}, {}, 0s, L"storahci");
    require(first.size() == 2 && value(first, L"SMART") == L"Uspaný" && value(first, L"Teplota") == L"Uspaný", "A disk never read did not show why");

    const auto unverified = nks::diskHealthShown({DiskHealthAction::unverifiedController, L"Nepodporováno na tomto řadiči"}, reading, 30s, L"vendorraid");
    require(unverified.size() == 3 && value(unverified, L"SMART") == L"Nepodporováno na tomto řadiči" && value(unverified, L"Teplota") == L"Nepodporováno na tomto řadiči"
        && value(unverified, L"Ovladač řadiče") == L"vendorraid", "An unverified controller did not show its driver");
    require(value(nks::diskHealthShown({DiskHealthAction::unverifiedController, L"Nepodporováno na tomto řadiči"}, {}, 0s, L""), L"Ovladač řadiče") == L"Windows nehlásí",
        "A controller without a driver name showed an empty fact");
    const auto usb = nks::diskHealthShown({DiskHealthAction::usbBridge, L"Nepodporováno přes USB"}, reading, 30s, L"USBSTOR");
    require(usb.size() == 2 && value(usb, L"SMART") == L"Nepodporováno přes USB", "A USB disk kept an old reading");
    const auto failure = nks::diskHealthShown({DiskHealthAction::disabledAfterFailure, L"Čtení vypnuto po selhání na tomto disku"}, reading, 30s, L"stornvme");
    require(failure.size() == 3 && value(failure, L"SMART") == L"Čtení vypnuto po selhání na tomto disku"
        && value(failure, L"Obnovení čtení") == L"Nastavení → Číst zdraví a teplotu disků", "A recorded failure did not say how to switch the reading back on");
    for (const auto action : {DiskHealthAction::asleep, DiskHealthAction::powerUnknown, DiskHealthAction::idle, DiskHealthAction::activityUnknown,
        DiskHealthAction::guardUnavailable})
        require(nks::diskHealthKeepsReading(action), "A passing reason dropped the last reading");
    for (const auto action : {DiskHealthAction::query, DiskHealthAction::disabledAfterFailure, DiskHealthAction::disabledByUser,
        DiskHealthAction::usbBridge, DiskHealthAction::unverifiedController})
        require(!nks::diskHealthKeepsReading(action), "A lasting reason kept an old reading");
}

// Transfers let a hard disk be asked once, in the round that follows them; counters without a value say nothing.
void activityBetweenRounds()
{
    nks::DiskActivity fresh;
    require(fresh.pending() && !fresh.measured() && !fresh.transfers(), "A disk that has just appeared already has an activity");
    fresh.sample(false, false); fresh.sample(false, false);
    require(fresh.pending(), "The counters were given up on before they could have a rate");
    fresh.sample(false, false);
    require(!fresh.pending() && !fresh.measured() && !fresh.transfers(), "Counters that never had a value still count as measuring");
    fresh.sample(false, true);
    require(!fresh.transfers() && !fresh.measured(), "Transfers were taken from counters without a value");

    nks::DiskActivity disk;
    disk.sample(true, false);
    require(!disk.pending() && disk.measured() && !disk.transfers(), "An idle disk with working counters is not measured as idle");
    disk.sample(true, true); disk.sample(true, false);
    require(disk.transfers(), "Transfers were forgotten before a round used them");
    disk.decided();
    require(!disk.transfers() && disk.measured(), "Transfers counted for more than one round");
    // Held back for a long time after a single write: every round uses up what it saw, so nothing is left to ask for.
    for (int round = 0; round < 100; ++round) { disk.sample(true, false); disk.decided(); }
    require(!disk.transfers() && disk.measured(), "A disk held back for long is asked for a transfer from long ago");
    disk.sample(true, true);
    require(disk.transfers(), "A new transfer after a long pause was not seen");

    // One sample without a value between two rounds does not make the activity unmeasurable; losing the counters does.
    nks::DiskActivity flapping;
    flapping.sample(true, true); flapping.sample(true, false); flapping.sample(false, false);
    require(flapping.measured() && flapping.transfers(), "A single sample without a value hid the measured activity");
    flapping.decided();
    require(!flapping.measured() && !flapping.pending(), "Counters that stopped giving values still count as measuring");
    flapping.sample(false, false); flapping.decided();
    require(!flapping.measured(), "Lost counters came back without a sample");
}

void recordFormat()
{
    require(DiskHealthGuard::record('Q', 0x0123456789abcdefull) == "NKS-DISK-HEALTH 1 Q 0123456789abcdef\n", "The record text changed");
    require(DiskHealthGuard::record('I', 0).size() == DiskHealthGuard::recordBytes && DiskHealthGuard::record('F', ~0ull).size() == DiskHealthGuard::recordBytes,
        "The record length changed");
    const auto first = DiskHealthGuard::deviceKey(L"disk:example-a"), second = DiskHealthGuard::deviceKey(L"disk:example-b");
    require(first && second && first != second && first == DiskHealthGuard::deviceKey(L"disk:example-a") && DiskHealthGuard::deviceKey(L""),
        "Device keys are not stable, distinct and non-zero");
}

void deviceTree()
{
    require(nks::deviceControllerService(L"").empty() && !nks::deviceNodePowerState(L""), "An empty instance produced an answer");
    require(nks::deviceControllerService(L"ROOT\\NKS_EXAMPLE\\9999").empty() && !nks::deviceNodePowerState(L"ROOT\\NKS_EXAMPLE\\9999"),
        "A missing device instance produced an answer");
    DEVINST root{}, child{};
    require(CM_Locate_DevNodeW(&root, nullptr, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS && !nks::deviceInstanceId(root).empty(),
        "The root of the device tree has no instance id");
    if (CM_Get_Child(&child, root, 0) == CR_SUCCESS) {
        const auto instance = nks::deviceInstanceId(child);
        require(!instance.empty(), "A device node has no instance id");
        if (const auto state = nks::deviceNodePowerState(instance)) require(*state <= 5, "A device node reported an impossible power state");
        (void)nks::deviceControllerService(instance);
    }
}

std::wstring temporaryRoot(DWORD process)
{
    wchar_t path[MAX_PATH + 2]{};
    const auto length = GetTempPathW(MAX_PATH + 1, path);
    require(length > 0 && length <= MAX_PATH, "The temporary folder is not available");
    return std::wstring(path) + L"nks-device-guard-tests-" + std::to_wstring(process);
}

bool exists(const std::wstring& path) { return GetFileAttributesW(path.c_str()) != INVALID_FILE_ATTRIBUTES; }

void write(const std::wstring& path, std::string_view bytes)
{
    const auto file = CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    require(file != INVALID_HANDLE_VALUE, "A test file could not be created");
    DWORD written = 0;
    const bool complete = WriteFile(file, bytes.data(), static_cast<DWORD>(bytes.size()), &written, nullptr) && written == bytes.size();
    CloseHandle(file);
    require(complete, "A test file could not be written");
}

HANDLE openShared(const std::wstring& path)
{
    return CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr);
}

std::string read(HANDLE file)
{
    std::string bytes(4096, '\0');
    DWORD used = 0;
    LARGE_INTEGER start{};
    require(SetFilePointerEx(file, start, nullptr, FILE_BEGIN) && ReadFile(file, bytes.data(), static_cast<DWORD>(bytes.size()), &used, nullptr),
        "A test file could not be read");
    bytes.resize(used);
    return bytes;
}

std::string read(const std::wstring& path)
{
    const auto file = openShared(path);
    require(file != INVALID_HANDLE_VALUE, "A test file could not be opened");
    const auto bytes = read(file);
    CloseHandle(file);
    return bytes;
}

// Removes a tree without following links: a link is removed itself and what it points to stays.
void removeTree(const std::wstring& path)
{
    WIN32_FIND_DATAW entry{};
    const auto search = FindFirstFileW((path + L"\\*").c_str(), &entry);
    if (search != INVALID_HANDLE_VALUE) {
        do {
            const std::wstring name = entry.cFileName;
            if (name == L"." || name == L"..") continue;
            const auto item = path + L'\\' + name;
            if (!(entry.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)) DeleteFileW(item.c_str());
            else if (entry.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) RemoveDirectoryW(item.c_str());
            else removeTree(item);
        } while (FindNextFileW(search, &entry));
        FindClose(search);
    }
    RemoveDirectoryW(path.c_str());
}

// One folder per case under the temporary folder of the user; everything in it is removed when the case ends.
struct Case {
    explicit Case(const wchar_t* name) : path(temporaryRoot(GetCurrentProcessId()) + L'\\' + name), state(path + L"\\state")
    {
        CreateDirectoryW(temporaryRoot(GetCurrentProcessId()).c_str(), nullptr);
        removeTree(path);
        require(CreateDirectoryW(path.c_str(), nullptr) != FALSE, "A test folder could not be created");
    }
    ~Case() { removeTree(path); }
    void createState() const { require(CreateDirectoryW(state.c_str(), nullptr) != FALSE, "The state folder could not be created"); }
    std::wstring marker() const { return state + L'\\' + DiskHealthGuard::markerName; }
    std::wstring failure() const { return state + L'\\' + DiskHealthGuard::failureName; }
    const std::wstring path, state;
};

void junction(const std::wstring& link, const std::wstring& target)
{
    require(CreateDirectoryW(link.c_str(), nullptr) != FALSE, "The junction folder could not be created");
    const std::wstring substitute = L"\\??\\" + target;
    const auto substituteBytes = static_cast<USHORT>(substitute.size() * sizeof(wchar_t)), printBytes = static_cast<USHORT>(target.size() * sizeof(wchar_t));
    // REPARSE_DATA_BUFFER for a mount point: tag, data length, reserved, four name offsets and lengths, then both names.
    std::vector<std::byte> buffer(8 + 8 + substituteBytes + printBytes + 2 * sizeof(wchar_t));
    const ULONG tag = IO_REPARSE_TAG_MOUNT_POINT;
    const USHORT header[]{static_cast<USHORT>(buffer.size() - 8), 0, 0, substituteBytes, static_cast<USHORT>(substituteBytes + sizeof(wchar_t)), printBytes};
    std::memcpy(buffer.data(), &tag, sizeof(tag));
    std::memcpy(buffer.data() + 4, header, sizeof(header));
    std::memcpy(buffer.data() + 16, substitute.data(), substituteBytes);
    std::memcpy(buffer.data() + 16 + substituteBytes + sizeof(wchar_t), target.data(), printBytes);
    const auto handle = CreateFileW(link.c_str(), GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    require(handle != INVALID_HANDLE_VALUE, "The junction folder could not be opened");
    DWORD used = 0;
    const bool set = DeviceIoControl(handle, FSCTL_SET_REPARSE_POINT, buffer.data(), static_cast<DWORD>(buffer.size()), nullptr, 0, &used, nullptr) != FALSE;
    CloseHandle(handle);
    require(set, "The junction could not be created");
}

constexpr std::uint64_t firstDisk = 0x1111222233334444ull, secondDisk = 0xaaaabbbbccccddddull;

void writtenBeforeRemovedAfter()
{
    const Case test(L"lifecycle");
    DiskHealthGuard guard(test.state);
    require(guard.refresh() == DiskGuardState::clear && !exists(test.state), "Looking for records created the state folder");
    require(guard.begin(firstDisk) && exists(test.marker()), "The record was not on disk before the query");
    const auto observer = openShared(test.marker());
    require(observer != INVALID_HANDLE_VALUE && read(observer) == DiskHealthGuard::record('Q', firstDisk), "The record does not name the disk being queried");
    guard.end();
    require(guard.begin(secondDisk) && read(observer) == DiskHealthGuard::record('Q', secondDisk), "The record did not move to the next disk");
    guard.end();
    guard.finish();
    // The observer keeps the removed file readable: it has to say that no query was running.
    require(read(observer) == DiskHealthGuard::record('I', 0), "The record was not marked idle before it was removed");
    CloseHandle(observer);
    require(!exists(test.marker()) && !exists(test.failure()) && exists(test.state), "The record stayed after the round");
    require(guard.state() == DiskGuardState::clear && !guard.failedDevice(), "A clean round left a failure behind");

    {
        DiskHealthGuard dropped(test.state);
        require(dropped.refresh() == DiskGuardState::clear && dropped.begin(firstDisk) && exists(test.marker()), "The second guard did not record its query");
    }
    require(!exists(test.marker()), "A guard destroyed during a query left its record");
    DiskHealthGuard after(test.state);
    require(after.refresh() == DiskGuardState::clear, "A guard destroyed during a query was taken for a failure");
    after.finish();
}

void foundAtStart()
{
    const Case test(L"found");
    test.createState();
    write(test.marker(), DiskHealthGuard::record('Q', firstDisk));
    {
        DiskHealthGuard guard(test.state);
        require(guard.refresh() == DiskGuardState::failed && guard.failedDevice() == firstDisk, "A record left by a crash did not switch the reading off");
        require(!guard.begin(firstDisk) && !guard.begin(secondDisk), "A query ran after a recorded failure");
        guard.finish();
        require(!exists(test.marker()) && read(test.failure()) == DiskHealthGuard::record('F', firstDisk), "The failure was not kept in its own record");
    }
    {
        DiskHealthGuard restarted(test.state);
        require(restarted.state() == DiskGuardState::failed && restarted.failedDevice() == firstDisk, "The failure did not survive a restart");
        require(restarted.refresh() == DiskGuardState::failed && !restarted.begin(secondDisk), "A restart let a query run");
        restarted.finish();
        require(restarted.reset() && restarted.state() == DiskGuardState::clear && !restarted.failedDevice() && !exists(test.failure()),
            "Reset did not forget the failure");
        require(restarted.refresh() == DiskGuardState::clear && restarted.begin(secondDisk), "The reading did not resume after reset");
        restarted.end();
        restarted.finish();
    }
    DiskHealthGuard later(test.state);
    require(later.refresh() == DiskGuardState::clear, "The failure returned after reset");
    later.finish();

    // A planted failure record is honoured: it can only keep the reading off.
    write(test.failure(), DiskHealthGuard::record('F', secondDisk));
    DiskHealthGuard planted(test.state);
    require(planted.refresh() == DiskGuardState::failed && planted.failedDevice() == secondDisk && !planted.begin(secondDisk), "A failure record was not honoured");
    planted.finish();
    // A failure record wins over a stale query record, which is then dropped.
    write(test.marker(), DiskHealthGuard::record('Q', firstDisk));
    require(planted.refresh() == DiskGuardState::failed && planted.failedDevice() == secondDisk && !exists(test.marker()), "A stale record replaced the recorded failure");
    planted.finish();
    require(planted.reset() && !exists(test.failure()) && !exists(test.marker()), "Reset left records behind");
}

void malformedIgnored()
{
    const Case test(L"malformed");
    test.createState();
    const auto valid = DiskHealthGuard::record('Q', firstDisk);
    auto prefix = valid; prefix[16] = '2';
    auto upper = valid; upper[25] = 'A';
    auto kind = valid; kind[18] = 'X';
    auto ending = valid; ending.back() = ' ';
    auto separator = valid; separator[19] = '-';
    std::string oversized = valid;
    oversized.resize(1024 * 1024, 'Q');
    const std::string cases[]{"", valid.substr(0, valid.size() - 1), valid + "\n", prefix, upper, kind, ending, separator, oversized,
        DiskHealthGuard::record('I', firstDisk), DiskHealthGuard::record('F', firstDisk)};
    for (const auto& content : cases) {
        write(test.marker(), content);
        DiskHealthGuard guard(test.state);
        require(guard.refresh() == DiskGuardState::clear && !guard.failedDevice(), "A malformed record switched the reading off");
        require(!exists(test.marker()) && !exists(test.failure()), "A malformed record was kept or turned into a failure");
        require(guard.begin(secondDisk), "A malformed record blocked the next query");
        guard.end();
        guard.finish();
    }
    const std::string failures[]{"", valid.substr(0, valid.size() - 1), valid + "\n", prefix, upper, kind, ending, separator, oversized,
        valid, DiskHealthGuard::record('I', firstDisk)};
    for (const auto& content : failures) {
        write(test.failure(), content);
        DiskHealthGuard guard(test.state);
        require(guard.refresh() == DiskGuardState::clear && !guard.failedDevice() && !exists(test.failure()), "A malformed failure record switched the reading off");
        guard.finish();
    }
}

unsigned linksNotFollowed()
{
    const Case test(L"links");
    test.createState();
    const auto outside = test.path + L"\\outside";
    require(CreateDirectoryW(outside.c_str(), nullptr) != FALSE, "The folder outside the state folder could not be created");
    const auto victim = outside + L"\\victim.txt";
    const auto query = DiskHealthGuard::record('Q', firstDisk), failure = DiskHealthGuard::record('F', firstDisk);
    const auto blocked = [&](const char* message) {
        DiskHealthGuard guard(test.state);
        require(guard.refresh() == DiskGuardState::unavailable && !guard.begin(firstDisk) && guard.state() == DiskGuardState::unavailable, message);
        guard.finish();
        // Switching the reading back on must not remove what is not a record either.
        require(!guard.reset() && guard.state() == DiskGuardState::unavailable, message);
    };

    // A folder in place of a record, with content that must stay.
    for (const auto& name : {test.marker(), test.failure()}) {
        require(CreateDirectoryW(name.c_str(), nullptr) != FALSE, "The folder in place of a record could not be created");
        write(name + L"\\kept.txt", "kept");
        blocked("A folder in place of a record did not stop the reading");
        require(read(name + L"\\kept.txt") == "kept", "A folder in place of a record was emptied");
        removeTree(name);
    }
    // A junction in place of a record.
    write(victim, query);
    for (const auto& name : {test.marker(), test.failure()}) {
        junction(name, outside);
        blocked("A junction in place of a record did not stop the reading");
        require(read(victim) == query && (GetFileAttributesW(name.c_str()) & FILE_ATTRIBUTE_REPARSE_POINT), "A junction in place of a record was followed or removed");
        require(RemoveDirectoryW(name.c_str()) != FALSE, "The junction could not be removed");
    }
    // A second name of a file elsewhere: neither read as a record nor written or removed.
    for (const auto& [name, content] : {std::pair{test.marker(), query}, std::pair{test.failure(), failure}}) {
        write(victim, content);
        require(CreateHardLinkW(name.c_str(), victim.c_str(), nullptr) != FALSE, "The hard link could not be created");
        blocked("A hard link in place of a record did not stop the reading");
        require(read(victim) == content && exists(name) && !(name == test.marker() && exists(test.failure())), "A hard link in place of a record was used");
        require(DeleteFileW(name.c_str()) != FALSE, "The hard link could not be removed");
    }
    // A symbolic link to a file; creating one needs a privilege or developer mode, so the case may not run.
    unsigned symbolic = 0;
    for (const auto& [name, content] : {std::pair{test.marker(), query}, std::pair{test.failure(), failure}}) {
        write(victim, content);
        if (!CreateSymbolicLinkW(name.c_str(), victim.c_str(), SYMBOLIC_LINK_FLAG_ALLOW_UNPRIVILEGED_CREATE)) continue;
        ++symbolic;
        blocked("A symbolic link in place of a record did not stop the reading");
        require(read(victim) == content && exists(name) && !(name == test.marker() && exists(test.failure())), "A symbolic link in place of a record was followed");
        require(DeleteFileW(name.c_str()) != FALSE, "The symbolic link could not be removed");
    }

    // The state folder itself is a junction, a file, or not an absolute path.
    const auto linked = test.path + L"\\linked";
    junction(linked, outside);
    DeleteFileW(victim.c_str());
    for (const auto& folder : {linked, victim + L".folder", std::wstring(L"relative\\state"), std::wstring()}) {
        if (folder.ends_with(L".folder")) write(folder, "file");
        DiskHealthGuard guard(folder);
        require(guard.refresh() == DiskGuardState::unavailable && !guard.begin(firstDisk) && guard.state() == DiskGuardState::unavailable,
            "An unusable state folder did not stop the reading");
        guard.finish();
    }
    require(!exists(outside + L'\\' + DiskHealthGuard::markerName) && !exists(outside + L'\\' + DiskHealthGuard::failureName)
        && !exists(L"relative"), "A record was written through a linked or relative state folder");
    require(RemoveDirectoryW(linked.c_str()) != FALSE, "The linked state folder could not be removed");
    return symbolic;
}

void busyInstance()
{
    const Case test(L"busy");
    DiskHealthGuard first(test.state), second(test.state);
    require(first.refresh() == DiskGuardState::clear && first.begin(firstDisk), "The first instance did not start its round");
    require(second.refresh() == DiskGuardState::clear, "A record held by a running instance was taken for a failure");
    require(!second.begin(secondDisk) && second.state() == DiskGuardState::clear, "Two instances queried at the same time");
    second.finish();
    require(read(test.marker()) == DiskHealthGuard::record('Q', firstDisk) && !exists(test.failure()), "The waiting instance changed the record of the running one");
    first.end();
    first.finish();
    require(second.refresh() == DiskGuardState::clear && second.begin(secondDisk), "The waiting instance did not get its turn");
    second.end();
    second.finish();
    require(!exists(test.marker()) && !exists(test.failure()), "Two instances left a record behind");
}

void watchdog()
{
    using namespace std::chrono_literals;
    const Case test(L"watchdog");
    {
        DiskHealthGuard guard(test.state, 1000ms);
        require(guard.refresh() == DiskGuardState::clear && guard.begin(firstDisk), "The round did not start");
        require(guard.state() == DiskGuardState::clear, "The round failed before its time was up");
        Sleep(1600);
        require(guard.state() == DiskGuardState::failed && guard.failedDevice() == firstDisk, "A query that did not return was not recorded");
        require(read(test.failure()) == DiskHealthGuard::record('F', firstDisk), "The failure record of a late query is missing");
        guard.end();
        require(!guard.begin(secondDisk) && guard.refresh() == DiskGuardState::failed, "A query ran after the round failed");
        guard.finish();
        require(!exists(test.marker()), "The record of the failed round stayed");
    }
    DiskHealthGuard restarted(test.state, 1000ms);
    require(restarted.refresh() == DiskGuardState::failed && restarted.failedDevice() == firstDisk, "The failure of a late query did not survive a restart");
    restarted.finish();
    require(restarted.reset() && restarted.state() == DiskGuardState::clear, "Reset did not clear the failure of a late query");

    // A round that is merely running out of time is not a failure: the next disk waits for the next round.
    require(restarted.refresh() == DiskGuardState::clear && restarted.begin(firstDisk), "The round after reset did not start");
    restarted.end();
    Sleep(650);
    require(!restarted.begin(secondDisk) && restarted.state() == DiskGuardState::clear, "A query started with too little of the round left");
    restarted.finish();
    Sleep(600);
    require(restarted.state() == DiskGuardState::clear && !exists(test.failure()), "A finished round was recorded as failed");
    require(restarted.refresh() == DiskGuardState::clear && restarted.begin(secondDisk), "The postponed disk was not read in the next round");
    restarted.end();
    restarted.finish();
}

// The round ends early enough before the helper's answer is due that a query which never returns is on record by then.
void answerDeadline()
{
    using namespace std::chrono_literals;
    using Clock = DiskHealthGuard::Clock;
    const Case test(L"answer");
    DiskHealthGuard guard(test.state, 2000ms);
    // What is left of the request does not hold a query and the time kept for the record: nothing starts.
    require(guard.refresh(Clock::now() + 1900ms) == DiskGuardState::clear && !guard.begin(firstDisk)
        && guard.state() == DiskGuardState::clear && !exists(test.marker()), "A query started that could not be recorded in time");
    guard.finish();
    const auto answerBy = Clock::now() + 2300ms;
    require(guard.refresh(answerBy) == DiskGuardState::clear && guard.begin(firstDisk), "A query with enough of the request left did not start");
    while (Clock::now() < answerBy - 400ms && guard.state() != DiskGuardState::failed) Sleep(20);
    const bool recorded = guard.state() == DiskGuardState::failed && exists(test.failure()) && read(test.failure()) == DiskHealthGuard::record('F', firstDisk);
    require(recorded && Clock::now() < answerBy, "A query that never returns was not on record before the helper would be terminated");
    guard.end();
    guard.finish();
    require(guard.reset() && guard.state() == DiskGuardState::clear, "The recorded failure could not be reset");
}

std::string readIfFree(const std::wstring& path)
{
    const auto file = openShared(path);
    if (file == INVALID_HANDLE_VALUE) return {};
    const auto bytes = read(file);
    CloseHandle(file);
    return bytes;
}

// The failure has to reach the disk even when its file is held by something else at the moment the round runs out.
void failureRetried()
{
    using namespace std::chrono_literals;
    const Case test(L"retried");
    DiskHealthGuard guard(test.state, 1000ms);
    require(guard.refresh() == DiskGuardState::clear && guard.begin(firstDisk), "The round did not start");
    const auto held = CreateFileW(test.failure().c_str(), GENERIC_READ, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    require(held != INVALID_HANDLE_VALUE, "The failure record could not be held");
    Sleep(1500);
    const bool tripped = guard.state() == DiskGuardState::failed && guard.failedDevice() == firstDisk;
    CloseHandle(held);
    require(tripped, "A query that did not return was not noticed while its record was held");
    bool recorded = false;
    for (int attempt = 0; attempt < 200 && !recorded; ++attempt) { Sleep(20); recorded = readIfFree(test.failure()) == DiskHealthGuard::record('F', firstDisk); }
    require(recorded, "A failure that could not be written at once was never put on record");
    guard.end();
    guard.finish();
    DiskHealthGuard restarted(test.state);
    require(restarted.refresh() == DiskGuardState::failed && restarted.failedDevice() == firstDisk, "The late record did not survive a restart");
    restarted.finish();
}

std::wstring frozenFolder(DWORD process) { return temporaryRoot(process) + L"\\frozen"; }

// Suspends or resumes every thread of a process, the way a debugger or the system freezes it.
void freezeProcess(DWORD process, bool freeze)
{
    const auto snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
    require(snapshot != INVALID_HANDLE_VALUE, "The threads of the helper could not be listed");
    THREADENTRY32 entry{sizeof(entry)};
    unsigned changed = 0;
    for (BOOL more = Thread32First(snapshot, &entry); more; more = Thread32Next(snapshot, &entry)) {
        if (entry.th32OwnerProcessID != process) continue;
        if (const auto thread = OpenThread(THREAD_SUSPEND_RESUME, FALSE, entry.th32ThreadID)) {
            if ((freeze ? SuspendThread(thread) : ResumeThread(thread)) != static_cast<DWORD>(-1)) ++changed;
            CloseHandle(thread);
        }
    }
    CloseHandle(snapshot);
    require(changed >= 2, "The threads of the helper could not be suspended or resumed");
}

PROCESS_INFORMATION startSelf(const wchar_t* mode)
{
    wchar_t executable[MAX_PATH + 1]{};
    const auto length = GetModuleFileNameW(nullptr, executable, MAX_PATH);
    require(length > 0 && length < MAX_PATH, "The test executable has no path");
    std::wstring command = L"\"" + std::wstring(executable) + L"\" " + mode + L" " + std::to_wstring(GetCurrentProcessId());
    STARTUPINFOW startup{sizeof(startup)};
    PROCESS_INFORMATION child{};
    require(CreateProcessW(executable, command.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &startup, &child) != FALSE,
        "The helper process did not start");
    return child;
}

bool waitForQuery(HANDLE process, const std::wstring& marker)
{
    for (unsigned attempt = 0; attempt < 500 && WaitForSingleObject(process, 20) == WAIT_TIMEOUT; ++attempt)
        if (readIfFree(marker) == DiskHealthGuard::record('Q', firstDisk)) return true;
    return false;
}

// A helper that stands still with a query out, because the computer slept or the process was suspended, comes back
// with the round's time long over. That is not a query that failed to return.
void frozenHelper()
{
    const Case test(L"frozen");
    auto child = startSelf(L"--freeze");
    const bool recorded = waitForQuery(child.hProcess, test.marker());
    DWORD code = 99;
    bool ended = false;
    if (recorded) {
        // The watchdog thread starts with the query; a moment later every thread of the helper exists.
        Sleep(150);
        freezeProcess(child.dwProcessId, true);
        Sleep(3000);
        freezeProcess(child.dwProcessId, false);
        // The helper runs again and its query is still out for a while.
        Sleep(400);
        write(test.path + L"\\release", "go");
        ended = WaitForSingleObject(child.hProcess, 15000) == WAIT_OBJECT_0 && GetExitCodeProcess(child.hProcess, &code);
    }
    if (!ended) TerminateProcess(child.hProcess, 9);
    WaitForSingleObject(child.hProcess, 10000);
    CloseHandle(child.hThread);
    CloseHandle(child.hProcess);
    require(recorded && ended, "The helper with a query out did not run to its end");
    require(code == 0 && !exists(test.failure()) && !exists(test.marker()), "A helper that stood still was recorded as a query that did not return");
}

int freeze(DWORD parent)
{
    using namespace std::chrono_literals;
    DiskHealthGuard guard(frozenFolder(parent) + L"\\state", 2000ms);
    if (guard.refresh() != DiskGuardState::clear || !guard.begin(firstDisk)) return 3;
    // The query: it returns when the parent says so.
    for (unsigned waited = 0; !exists(frozenFolder(parent) + L"\\release") && waited < 1500; ++waited) Sleep(20);
    guard.end();
    const auto state = guard.state();
    guard.finish();
    return state == DiskGuardState::clear ? 0 : 5;
}

std::wstring heldFolder(DWORD process) { return temporaryRoot(process) + L"\\terminated\\state"; }

// The helper is terminated by the application whenever a request is cancelled; that must not read as a failure.
void terminatedLeavesNothing()
{
    const Case test(L"terminated");
    auto child = startSelf(L"--hold");
    const bool recorded = waitForQuery(child.hProcess, test.marker());
    TerminateProcess(child.hProcess, 9);
    const bool ended = WaitForSingleObject(child.hProcess, 10000) == WAIT_OBJECT_0;
    CloseHandle(child.hThread);
    CloseHandle(child.hProcess);
    require(recorded && ended, "The holding process did not record its query");
    require(!exists(test.marker()) && !exists(test.failure()), "A terminated process left its record");
    DiskHealthGuard guard(test.state);
    require(guard.refresh() == DiskGuardState::clear && guard.begin(secondDisk), "A terminated process was taken for a failure");
    guard.end();
    guard.finish();
}

int hold(DWORD parent)
{
    DiskHealthGuard guard(heldFolder(parent));
    if (guard.refresh() != DiskGuardState::clear || !guard.begin(firstDisk)) return 3;
    Sleep(60000);
    return 4;
}

}

int main(int argc, char** argv)
{
    try {
        if (argc == 3 && std::string_view(argv[1]) == "--hold") return hold(std::stoul(argv[2]));
        if (argc == 3 && std::string_view(argv[1]) == "--freeze") return freeze(std::stoul(argv[2]));
        powerStates(); diskDecisions(); activityBetweenRounds(); shownFacts(); recordFormat(); deviceTree();
        writtenBeforeRemovedAfter(); foundAtStart(); malformedIgnored();
        const auto symbolic = linksNotFollowed();
        busyInstance(); watchdog(); answerDeadline(); failureRetried(); frozenHelper(); terminatedLeavesNothing();
        const auto root = temporaryRoot(GetCurrentProcessId());
        RemoveDirectoryW(root.c_str());
        require(!exists(root), "The tests left files in the temporary folder");
        std::cout << "Device guard checks passed: 16 cases, symbolic link cases run: " << symbolic << " of 2\n";
        return 0;
    } catch (const std::exception& error) {
        std::cerr << "Device guard checks failed: " << error.what() << '\n';
        removeTree(temporaryRoot(GetCurrentProcessId()));
        return 1;
    }
}
