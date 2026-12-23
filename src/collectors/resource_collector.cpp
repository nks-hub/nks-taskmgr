#include <winsock2.h>
#include <ws2ipdef.h>
#include "resource_collector.hpp"
#include "gpu_telemetry.hpp"
#include "disk_telemetry.hpp"
#include "network_interface.hpp"
#include <setupapi.h>
#include <winioctl.h>
#include <ntddstor.h>
#include <ntdddisk.h>
#include <iphlpapi.h>
#include <ras.h>
#include <raserror.h>
#include <wlanapi.h>
#include <netlistmgr.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <algorithm>
#include <memory>
#include <cwchar>
#include <iomanip>
#include <sstream>
#include <set>
#include <span>
#include <string_view>
#include <unordered_map>

namespace nks {
namespace {

Metric<double> find(const std::vector<NamedCounter>& values, const std::wstring& name)
{
    const auto match = std::find_if(values.begin(), values.end(), [&](const auto& item) { return item.name == name; });
    return match == values.end() ? Metric<double>{0, SampleState::unavailable, MetricSource::performanceCounter} : match->metric;
}

std::wstring luidName(LUID luid)
{
    wchar_t value[48]{};
    swprintf_s(value, L"luid_0x%08x_0x%08x", static_cast<unsigned>(luid.HighPart), luid.LowPart);
    return value;
}

std::wstring diskValue(const Metric<double>& metric, double multiplier, const wchar_t* unit)
{
    if (!metric.valid()) return L"Měření nedostupné";
    std::wostringstream text;
    text << std::fixed << std::setprecision(2) << metric.value * multiplier << unit;
    auto result = text.str();
    std::replace(result.begin(), result.end(), L'.', L',');
    return result;
}

struct WlanApi {
    decltype(&WlanOpenHandle) open{};
    decltype(&WlanCloseHandle) close{};
    decltype(&WlanEnumInterfaces) enumerate{};
    decltype(&WlanQueryInterface) query{};
    decltype(&WlanFreeMemory) release{};
};

// Systems without the WLAN feature have no wlanapi.dll; a static import would stop every module linking the collectors from loading.
const WlanApi* wlanApi()
{
    static const WlanApi api = [] {
        WlanApi value;
        const auto library = LoadLibraryExW(L"wlanapi.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!library) return value;
        value.open = reinterpret_cast<decltype(value.open)>(GetProcAddress(library, "WlanOpenHandle"));
        value.close = reinterpret_cast<decltype(value.close)>(GetProcAddress(library, "WlanCloseHandle"));
        value.enumerate = reinterpret_cast<decltype(value.enumerate)>(GetProcAddress(library, "WlanEnumInterfaces"));
        value.query = reinterpret_cast<decltype(value.query)>(GetProcAddress(library, "WlanQueryInterface"));
        value.release = reinterpret_cast<decltype(value.release)>(GetProcAddress(library, "WlanFreeMemory"));
        return value;
    }();
    return api.open && api.close && api.enumerate && api.query && api.release ? &api : nullptr;
}

std::map<std::uint64_t, std::wstring> networkProfileNames()
{
    std::map<std::uint64_t, std::wstring> names;
    struct Apartment {
        HRESULT result = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        ~Apartment() { if (SUCCEEDED(result)) CoUninitialize(); }
    } apartment;
    if (FAILED(apartment.result) && apartment.result != RPC_E_CHANGED_MODE) return names;
    Microsoft::WRL::ComPtr<INetworkListManager> manager;
    Microsoft::WRL::ComPtr<IEnumNetworkConnections> connections;
    if (FAILED(CoCreateInstance(__uuidof(NetworkListManager), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&manager)))
        || FAILED(manager->GetNetworkConnections(&connections))) return names;
    Microsoft::WRL::ComPtr<INetworkConnection> connection;
    while (connections->Next(1, connection.ReleaseAndGetAddressOf(), nullptr) == S_OK) {
        GUID adapter{};
        NET_LUID luid{};
        Microsoft::WRL::ComPtr<INetwork> network;
        BSTR raw = nullptr;
        if (FAILED(connection->GetAdapterId(&adapter)) || ConvertInterfaceGuidToLuid(&adapter, &luid) != NO_ERROR
            || FAILED(connection->GetNetwork(&network)) || FAILED(network->GetName(&raw))) continue;
        const std::unique_ptr<OLECHAR, decltype(&SysFreeString)> name(raw, SysFreeString);
        if (raw && SysStringLen(raw)) names.emplace(luid.Value, std::wstring(raw, SysStringLen(raw)));
    }
    return names;
}

std::map<std::uint64_t, NetworkDetails> readNetworkDetails()
{
    std::map<std::uint64_t, NetworkDetails> result;
    std::vector<std::byte> buffer;
    ULONG size = 16 * 1024, status = ERROR_BUFFER_OVERFLOW;
    for (int attempt = 0; attempt < 3 && status == ERROR_BUFFER_OVERFLOW; ++attempt) {
        buffer.resize(size);
        status = GetAdaptersAddresses(AF_UNSPEC, GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST | GAA_FLAG_SKIP_DNS_SERVER | GAA_FLAG_SKIP_FRIENDLY_NAME,
            nullptr, reinterpret_cast<IP_ADAPTER_ADDRESSES*>(buffer.data()), &size);
    }
    if (status == NO_ERROR)
        for (auto* adapter = reinterpret_cast<const IP_ADAPTER_ADDRESSES*>(buffer.data()); adapter; adapter = adapter->Next) {
            auto addresses = unicastAddressText(adapter->FirstUnicastAddress);
            if (!addresses.ipv4.empty() || !addresses.ipv6.empty()) result[adapter->Luid.Value] = std::move(addresses);
        }
    for (auto& [luid, name] : networkProfileNames()) result[luid].name = std::move(name);
    return result;
}

// Interfaces of the VPN connections that the Remote Access service has connected.
std::set<std::uint64_t> rasVpnConnections()
{
    std::set<std::uint64_t> result;
    DWORD bytes = sizeof(RASCONNW), count{};
    std::vector<RASCONNW> connections(1); connections[0].dwSize = sizeof(RASCONNW);
    auto rasResult = RasEnumConnectionsW(connections.data(), &bytes, &count);
    if (rasResult == ERROR_BUFFER_TOO_SMALL && bytes >= sizeof(RASCONNW) && bytes <= 1024 * sizeof(RASCONNW)) {
        connections.resize((bytes + sizeof(RASCONNW) - 1) / sizeof(RASCONNW));
        for (auto& connection : connections) connection.dwSize = sizeof(RASCONNW);
        rasResult = RasEnumConnectionsW(connections.data(), &bytes, &count);
    }
    if (rasResult != ERROR_SUCCESS || count > connections.size()) return result;
    for (DWORD i = 0; i < count; ++i) {
        const auto& connection = connections[i];
        RASCONNSTATUSW status{}; status.dwSize = sizeof(status);
        if (_wcsicmp(connection.szDeviceType, RASDT_Vpn) != 0
            || RasGetConnectStatusW(connection.hrasconn, &status) != ERROR_SUCCESS || status.rasconnstate != RASCS_Connected) continue;
        // RASCONN::luid identifies the logon session, not the network interface.
        NET_LUID luid{};
        if (ConvertInterfaceAliasToLuid(connection.szEntryName, &luid) == NO_ERROR) result.insert(luid.Value);
    }
    return result;
}

// How long a sample waits, all told, for what is read aside before it shows the last reading instead.
constexpr std::chrono::milliseconds sourceWait{200};
// How much older than the sample before it that last reading may be. With an older one the sample waits for the
// source, and the deadline of the request ends a source that hangs.
constexpr std::chrono::seconds sourceMaxAge{3};
// Samples further apart than the longest interval were paused in between, and a reading from before a pause is old.
constexpr std::chrono::seconds longestInterval{5};
// The first sample has nothing to show instead, and whoever asked for it waits for the collector to start anyway:
// names, addresses and links are waited for this long.
constexpr std::chrono::seconds firstAnswerWait{2};
// What the services told longer ago than this says nothing about the interfaces now.
constexpr std::chrono::seconds servicesKeep{30};

std::chrono::milliseconds waitLeft(std::chrono::steady_clock::time_point until)
{
    return std::max(std::chrono::milliseconds(0),
        std::chrono::duration_cast<std::chrono::milliseconds>(until - std::chrono::steady_clock::now()));
}

// One pass over the counters of the interfaces that are shown. Throws when Windows gives no interface table, which
// leaves the reading before it in place.
InterfaceReadings readInterfaces(InterfaceCounters& counters)
{
    MIB_IF_TABLE2* raw = nullptr;
    // Without statistics the table comes from what Windows keeps about the interfaces. With them the driver of every
    // interface is asked, filter layers included, and that takes hundreds of milliseconds on a busy machine.
    if (GetIfTable2Ex(MibIfTableNormalWithoutStatistics, &raw) != NO_ERROR) throw std::runtime_error("The interface table is unavailable");
    std::unique_ptr<MIB_IF_TABLE2, decltype(&FreeMibTable)> table(raw, FreeMibTable);
    InterfaceReadings result;
    result.startedAt = std::chrono::steady_clock::now();
    for (ULONG i = 0; i < raw->NumEntries; ++i) {
        const auto& row = raw->Table[i];
        if (row.InterfaceAndOperStatusFlags.FilterInterface) continue;
        result.octets.emplace(row.InterfaceLuid.Value,
            counters.sample(row.InterfaceLuid.Value, row.OperStatus == IfOperStatusUp, result.startedAt));
    }
    counters.endPass();
    return result;
}

}

CounterReadings joinReadings(const CounterReadings& missed, const CounterReadings& next)
{
    CounterReadings result = next;
    if (!missed.collected || !next.collected) return result;
    using Values = std::unordered_map<std::wstring_view, double>;
    const auto valid = [](const std::vector<NamedCounter>& list) {
        Values values;
        values.reserve(list.size());
        for (const auto& item : list) if (item.metric.valid()) values.emplace(item.name, item.metric.value);
        return values;
    };
    // The seconds one transfer, one read and one write took, and the rates of reads and writes.
    constexpr std::size_t transferTime = 6, readTime = 7, writeTime = 8, readRate = 10, writeRate = 11;
    // How many operations of each disk a reading saw: their rate times the time the reading measured over.
    const auto addOperations = [&](Values& counts, const CounterReadings& reading, std::size_t rate) {
        const auto ns = static_cast<double>(reading.measurements[rate].cadenceNs);
        if (ns <= 0) return;
        for (const auto& item : reading.values[rate])
            if (item.metric.valid() && item.metric.value > 0) counts[item.name] += item.metric.value * ns;
    };
    for (std::size_t i = 0; i < PdhCounters::count; ++i) {
        const auto missedNs = missed.measurements[i].cadenceNs, nextNs = next.measurements[i].cadenceNs;
        // Without the time each reading measured over there are no weights; the first reading has none.
        if (next.measurements[i].basis == MeasurementBasis::gauge || missedNs <= 0 || nextNs <= 0) continue;
        const bool perOperation = i >= transferTime && i <= writeTime;
        Values operationsBefore, operationsAfter;
        if (perOperation) {
            for (const auto rate : {readRate, writeRate}) {
                if ((i == readTime && rate == writeRate) || (i == writeTime && rate == readRate)) continue;
                addOperations(operationsBefore, missed, rate);
                addOperations(operationsAfter, next, rate);
            }
        }
        const auto weight = [](const Values& weights, const std::wstring& name) {
            const auto found = weights.find(name);
            return found == weights.end() ? 0.0 : found->second;
        };
        const auto before = valid(missed.values[i]);
        for (auto& item : result.values[i]) {
            const auto found = before.find(item.name);
            if (!item.metric.valid() || found == before.end()) continue;
            const double first = perOperation ? weight(operationsBefore, item.name) : static_cast<double>(missedNs);
            const double second = perOperation ? weight(operationsAfter, item.name) : static_cast<double>(nextNs);
            // A disk that did nothing during both readings, or whose operations nothing counted, keeps the later value.
            if (first + second > 0) item.metric.value = (found->second * first + item.metric.value * second) / (first + second);
        }
        result.measurements[i].cadenceNs = missedNs + nextNs;
    }
    return result;
}

InterfaceOctets readInterfaceOctets(std::uint64_t luid)
{
    MIB_IF_ROW2 row{};
    row.InterfaceLuid.Value = luid;
    InterfaceOctets result;
    result.valid = GetIfEntry2Ex(MibIfEntryNormal, &row) == NO_ERROR;
    result.readAt = std::chrono::steady_clock::now();
    if (result.valid) { result.received = row.InOctets; result.sent = row.OutOctets; }
    return result;
}

WifiLinks::~WifiLinks()
{
    if (handle) wlanApi()->close(handle, nullptr);
}

std::optional<std::vector<WifiLink>> WifiLinks::read()
{
    const auto* api = wlanApi();
    if (!api) return std::nullopt;
    const auto now = std::chrono::steady_clock::now();
    if (!handle) {
        if (now < retryAt) return std::nullopt;
        DWORD version{};
        if (api->open(2, nullptr, &version, &handle) != ERROR_SUCCESS) {
            handle = nullptr;
            retryAt = now + std::chrono::seconds(5);
            return std::nullopt;
        }
    }
    WLAN_INTERFACE_INFO_LIST* list = nullptr;
    if (api->enumerate(handle, nullptr, &list) != ERROR_SUCCESS || !list) {
        // A restarted WLAN service invalidates the handle; open a new one later.
        api->close(handle, nullptr);
        handle = nullptr;
        retryAt = now + std::chrono::seconds(5);
        return std::nullopt;
    }
    const std::unique_ptr<void, decltype(api->release)> ownedList(list, api->release);
    std::vector<WifiLink> links;
    for (DWORD i = 0; i < list->dwNumberOfItems; ++i) {
        const auto& item = list->InterfaceInfo[i];
        NET_LUID luid{};
        if (ConvertInterfaceGuidToLuid(&item.InterfaceGuid, &luid) != NO_ERROR) continue;
        WifiLink link{luid.Value};
        WLAN_CONNECTION_ATTRIBUTES* attributes = nullptr;
        DWORD size{};
        if (item.isState == wlan_interface_state_connected && api->query(handle, &item.InterfaceGuid, wlan_intf_opcode_current_connection,
            nullptr, &size, reinterpret_cast<void**>(&attributes), nullptr) == ERROR_SUCCESS && attributes) {
            const std::unique_ptr<void, decltype(api->release)> owned(attributes, api->release);
            if (size >= sizeof(*attributes)) {
                const auto& association = attributes->wlanAssociationAttributes;
                link.connected = true;
                link.signal = std::min<unsigned>(association.wlanSignalQuality, 100);
                const auto length = static_cast<int>(std::min<ULONG>(association.dot11Ssid.uSSIDLength, DOT11_SSID_MAX_LENGTH));
                const auto* bytes = reinterpret_cast<const char*>(association.dot11Ssid.ucSSID);
                if (const auto count = MultiByteToWideChar(CP_UTF8, 0, bytes, length, nullptr, 0); count > 0) {
                    link.ssid.resize(static_cast<std::size_t>(count));
                    MultiByteToWideChar(CP_UTF8, 0, bytes, length, link.ssid.data(), count);
                }
            }
        }
        links.push_back(std::move(link));
    }
    return links;
}

ResourceCollector::ResourceCollector(std::unique_ptr<DiskHealthGuard> guard) : healthGuard(std::move(guard)),
    networkServices([] { return NetworkServices{readNetworkDetails(), rasVpnConnections()}; }, std::chrono::seconds(5)),
    wifiLinks([this] { return wifi.read(); }, std::chrono::seconds(1)),
    counterReadings([this] {
        CounterReadings result;
        result.serial = ++counterSerial;
        result.collected = counters.collect();
        for (std::size_t i = 0; i < PdhCounters::count; ++i) {
            result.available[i] = counters.available(i);
            if (result.collected) result.values[i] = counters.read(i);
            result.measurements[i] = counters.measurement(i);
        }
        return result;
    }, std::chrono::milliseconds(0), joinReadings),
    interfaceReadings([this] { return readInterfaces(interfaceCounters); }, std::chrono::milliseconds(0)) {}
ResourceCollector::~ResourceCollector() = default;

ResourceSnapshot ResourceCollector::collect(bool cpuSensors)
{
    ResourceOptions options;
    options.cpuSensors = cpuSensors;
    return collect(options);
}

std::vector<std::pair<std::wstring, DevicePower>> ResourceCollector::gpuPowerStatus() const
{
    std::vector<std::pair<std::wstring, DevicePower>> result;
    for (const auto& device : devices)
        if (const auto power = gpuPower.find(device.id); device.kind == ResourceKind::gpu && power != gpuPower.end())
            result.emplace_back(device.title, power->second);
    return result;
}

std::vector<ResourceCollector::DiskHealthStatus> ResourceCollector::diskHealthStatus() const
{
    std::vector<DiskHealthStatus> result;
    for (const auto& device : devices) {
        const auto state = diskStates.find(device.id);
        if (device.kind != ResourceKind::disk || state == diskStates.end()) continue;
        const auto& disk = state->second;
        result.push_back({device.id, device.title, disk.controller, disk.busType, disk.media, disk.power, disk.action});
    }
    return result;
}

void ResourceCollector::diskHealthRound(const ResourceOptions& options, bool all, std::chrono::steady_clock::time_point now,
    std::chrono::steady_clock::time_point answerBy)
{
    // Switching the reading back on is how the user clears a recorded failure.
    if (healthGuard && options.diskHealth && options.resetDiskHealth) healthGuard->reset();
    if (healthGuard) healthGuard->refresh(answerBy);
    diskHealthPending = false;
    for (const auto& device : devices) {
        if (device.kind != ResourceKind::disk) continue;
        auto& state = diskStates[device.id];
        if (!all && state.decided) continue;
        const auto path = device.id.substr(5);
        const auto key = DiskHealthGuard::deviceKey(device.id);
        DiskHealthInput input{state.busType, state.controller, state.power, state.media, state.activity.transfers(),
            state.activity.measured(), options.diskHealth, options.unverifiedControllers};
        // A failure recorded earlier in this round counts for the disks after it.
        const auto guarded = [&] {
            input.guard = healthGuard ? healthGuard->state() : DiskGuardState::clear;
            input.failedHere = healthGuard && healthGuard->failedDevice() == key;
            return decideDiskHealth(input);
        };
        auto decision = guarded();
        if (decision.action == DiskHealthAction::query) {
            // The inventory is up to 15 s old; the power state is confirmed right before the disk is asked.
            input.power = state.power = diskPower(path, deviceNodePowerState(state.instance));
            decision = decideDiskHealth(input);
        }
        state.decided = true;
        if (decision.action == DiskHealthAction::activityUnknown && state.activity.pending()) {
            // The counters of a disk that has just appeared have no rate yet; it is looked at again in a moment.
            decision = {DiskHealthAction::idle, L"Čeká na aktivitu disku"};
            state.decided = false;
        }
        if (decision.action == DiskHealthAction::query && healthGuard && !healthGuard->begin(key)) {
            // Without a record on disk the disk is not asked. A record that is only busy, or a round that the
            // request left too little time for, is tried again shortly.
            decision = guarded();
            if (input.guard == DiskGuardState::clear) {
                input.guard = DiskGuardState::unavailable;
                decision = decideDiskHealth(input);
                state.decided = false;
            }
        }
        // Transfers count once: a disk that is held back now is not asked later because of what it did before. The
        // power state comes from an inventory that may be a few seconds old, so a disk held back as asleep keeps them.
        const bool stalePower = decision.action == DiskHealthAction::asleep || decision.action == DiskHealthAction::powerUnknown;
        if (!state.decided) diskHealthPending = true;
        else if (!stalePower) state.activity.decided();
        if (decision.action == DiskHealthAction::query) {
            state.reading = diskHealth(path, state.media != DiskMedia::solidState);
            if (healthGuard) healthGuard->end();
            state.readAt = std::chrono::steady_clock::now();
            state.shown = state.reading;
            // An answer that came after the round's time was up is shown by the failure it was recorded as.
            if (decision = guarded(); decision.action != DiskHealthAction::disabledAfterFailure) {
                state.action = DiskHealthAction::query;
                continue;
            }
        }
        state.action = decision.action;
        if (!diskHealthKeepsReading(decision.action)) state.reading.clear();
        state.shown = diskHealthShown(decision, state.reading, std::chrono::duration_cast<std::chrono::seconds>(now - state.readAt), state.controller);
    }
    if (healthGuard) healthGuard->finish();
    if (all) diskHealthAt = now;
    diskHealthRetryAt = now + std::chrono::seconds(2);
}

void ResourceCollector::inventory()
{
    std::vector<ResourceRecord> next;
    std::map<std::wstring, std::uint32_t> nextNumbers;
    std::map<std::wstring, DiskState> nextStates;
    bool diskComplete = true;
    const auto volumes = volumeLayout();
    const auto set = SetupDiGetClassDevsW(&GUID_DEVINTERFACE_DISK, nullptr, nullptr, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
    if (set != INVALID_HANDLE_VALUE) {
        for (DWORD index = 0;; ++index) {
            SP_DEVICE_INTERFACE_DATA entry{sizeof(entry)};
            if (!SetupDiEnumDeviceInterfaces(set, nullptr, &GUID_DEVINTERFACE_DISK, index, &entry)) {
                diskComplete = diskComplete && GetLastError() == ERROR_NO_MORE_ITEMS;
                break;
            }
            DWORD size = 0;
            SetupDiGetDeviceInterfaceDetailW(set, &entry, nullptr, 0, &size, nullptr);
            if (size < sizeof(SP_DEVICE_INTERFACE_DETAIL_DATA_W) || size > 64 * 1024) {
                diskComplete = false;
                continue;
            }
            std::vector<std::byte> data(size);
            auto* detail = reinterpret_cast<SP_DEVICE_INTERFACE_DETAIL_DATA_W*>(data.data());
            detail->cbSize = sizeof(*detail);
            SP_DEVINFO_DATA info{sizeof(info)};
            if (!SetupDiGetDeviceInterfaceDetailW(set, &entry, detail, size, nullptr, &info)) {
                diskComplete = false;
                continue;
            }
            wchar_t name[1024]{};
            if (!SetupDiGetDeviceRegistryPropertyW(set, &info, SPDRP_FRIENDLYNAME, nullptr,
                reinterpret_cast<BYTE*>(name), sizeof(name), nullptr))
                wcscpy_s(name, L"Diskové zařízení");
            ResourceRecord disk;
            disk.kind = ResourceKind::disk;
            disk.id = L"disk:" + std::wstring(detail->DevicePath);
            disk.title = L"Disk";
            disk.description = name;
            disk.measurements.primary = measurementMetadata(MeasurementUnit::percent, MeasurementNormalization::deviceActiveTime, MeasurementBasis::providerDefined, 0);
            disk.measurements.secondary = disk.measurements.tertiary = measurementMetadata(MeasurementUnit::bytesPerSecond,
                MeasurementNormalization::none, MeasurementBasis::providerDefined, 0);
            disk.measurements.capacity = measurementMetadata(MeasurementUnit::percent, MeasurementNormalization::deviceActiveTime, MeasurementBasis::gauge, 0);
            const auto before = diskStates.find(disk.id);
            auto state = before == diskStates.end() ? DiskState{} : before->second;
            if (before == diskStates.end()) {
                // The device tree answers these; nothing is sent to the disk.
                state.instance = deviceInstanceId(info.DevInst);
                state.controller = deviceControllerService(state.instance);
                diskHealthPending = true;
                diskHealthRetryAt = {};
            }
            const auto numbered = diskNumbers.find(disk.id);
            auto hardware = diskHardware(detail->DevicePath, deviceNodePowerState(state.instance),
                numbered == diskNumbers.end() ? std::nullopt : std::optional<std::uint32_t>(numbered->second));
            state.power = hardware.power;
            const auto known = std::find_if(devices.begin(), devices.end(), [&](const auto& item) { return item.id == disk.id; });
            // A disk that is not powered up is not asked again; what it reported while awake stays.
            const bool kept = hardware.power != DevicePower::working && state.described && known != devices.end();
            if (kept) disk.facts = known->facts;
            else disk.facts = std::move(hardware.facts);
            if (hardware.power == DevicePower::working) {
                state.described = true;
                state.busType = hardware.busType;
                state.media = hardware.media;
            }
            // The number places the disk among the volumes and the counters, also while the disk sleeps.
            if (hardware.number) {
                nextNumbers.emplace(disk.id, *hardware.number);
                disk.title = L"Disk " + std::to_wstring(*hardware.number);
                // Kept facts already carry the volumes when the number was known at the time.
                if (!kept || numbered == diskNumbers.end()) {
                    const auto placement = volumeFacts(volumes, *hardware.number);
                    disk.facts.insert(disk.facts.end(), placement.begin(), placement.end());
                }
            }
            nextStates.emplace(disk.id, std::move(state));
            next.push_back(std::move(disk));
        }
        SetupDiDestroyDeviceInfoList(set);
    } else diskComplete = false;
    if (!diskComplete) {
        next.clear();
        for (const auto& item : devices)
            if (item.kind == ResourceKind::disk) next.push_back(item);
        nextNumbers = diskNumbers;
        nextStates = diskStates;
    }
    std::map<std::wstring, std::wstring> nextLuids, nextInstances;
    std::map<std::wstring, LUID> nextLuidValues;
    Microsoft::WRL::ComPtr<IDXGIFactory1> factory;
    bool gpuComplete = true;
    if (SUCCEEDED(CreateDXGIFactory1(IID_PPV_ARGS(&factory)))) {
        Microsoft::WRL::ComPtr<IDXGIAdapter1> adapter;
        for (UINT index = 0;; ++index) {
            const auto status = factory->EnumAdapters1(index, &adapter);
            if (status != S_OK) { gpuComplete = gpuComplete && status == DXGI_ERROR_NOT_FOUND; break; }
            DXGI_ADAPTER_DESC1 description{};
            const auto described = adapter->GetDesc1(&description);
            if (FAILED(described)) gpuComplete = false;
            if (SUCCEEDED(described) && !(description.Flags & DXGI_ADAPTER_FLAG_SOFTWARE)
                && !gpuDisplayAlias(description.AdapterLuid)) {
                ResourceRecord gpu;
                gpu.kind = ResourceKind::gpu;
                gpu.id = luidName(description.AdapterLuid);
                gpu.title = L"GPU " + std::to_wstring(index);
                gpu.description = description.Description;
                gpu.capacity = static_cast<double>(description.DedicatedVideoMemory);
                gpu.sharedCapacity = static_cast<double>(description.SharedSystemMemory);
                const auto observedAt = measurementTime(std::chrono::steady_clock::now());
                const auto old = std::find_if(devices.begin(), devices.end(), [&](const auto& item) { return item.id == gpu.id; });
                gpu.measurements.capacity = gpu.measurements.sharedCapacity = measurementMetadata(MeasurementUnit::bytes,
                    MeasurementNormalization::none, MeasurementBasis::gauge, observedAt, old == devices.end() ? 0 : old->measurements.capacity.observedAtNs);
                gpu.measurements.primary = measurementMetadata(MeasurementUnit::percent, MeasurementNormalization::busiestGpuEngine, MeasurementBasis::providerDefined, 0);
                gpu.measurements.engineUtilization = measurementMetadata(MeasurementUnit::percent, MeasurementNormalization::none, MeasurementBasis::providerDefined, 0);
                gpu.measurements.secondary = gpu.measurements.tertiary = measurementMetadata(MeasurementUnit::bytes, MeasurementNormalization::none, MeasurementBasis::gauge, 0);
                gpu.measurements.temperature = measurementMetadata(MeasurementUnit::celsius, MeasurementNormalization::none, MeasurementBasis::gauge, 0);
                const auto instance = gpuInstances.find(gpu.id);
                nextInstances.emplace(gpu.id, gpuInstanceFor(old != devices.end() && instance != gpuInstances.end() ? &instance->second : nullptr,
                    description.AdapterLuid));
                if (old != devices.end()) {
                    gpu.temperature = old->temperature;
                    gpu.measurements.temperature = old->measurements.temperature;
                }
                // The driver facts come from the instance, so they are read again when it turns up late.
                const bool late = instance != gpuInstances.end() && instance->second.empty() && !nextInstances.at(gpu.id).empty();
                gpu.facts = old != devices.end() && !late ? old->facts : gpuFacts(adapter.Get(), description.AdapterLuid, nextInstances.at(gpu.id));
                nextLuids.emplace(gpu.id, gpu.id);
                nextLuidValues.emplace(gpu.id, description.AdapterLuid);
                next.push_back(std::move(gpu));
            }
            adapter.Reset();
        }
    } else gpuComplete = false;
    if (!gpuComplete) {
        std::erase_if(next, [](const auto& item) { return item.kind == ResourceKind::gpu; });
        for (const auto& item : devices)
            if (item.kind == ResourceKind::gpu) next.push_back(item);
        nextLuids = gpuLuids;
        nextLuidValues = gpuLuidValues;
        nextInstances = gpuInstances;
    }
    std::sort(next.begin(), next.end(), [&](const auto& a, const auto& b) {
        if (a.kind != b.kind) return a.kind < b.kind;
        if (a.kind == ResourceKind::disk) {
            const auto an = nextNumbers.contains(a.id) ? nextNumbers.at(a.id) : MAXDWORD;
            const auto bn = nextNumbers.contains(b.id) ? nextNumbers.at(b.id) : MAXDWORD;
            if (an != bn) return an < bn;
        }
        return a.id < b.id;
    });
    devices = std::move(next);
    diskNumbers = std::move(nextNumbers);
    diskStates = std::move(nextStates);
    gpuLuids = std::move(nextLuids);
    gpuLuidValues = std::move(nextLuidValues);
    gpuInstances = std::move(nextInstances);
    std::erase_if(gpuPower, [&](const auto& item) { return !gpuLuids.contains(item.first); });
    disksFresh = diskComplete;
    gpusFresh = gpuComplete;
    telemetryAt = {};
}

void ResourceCollector::networks(ResourceSnapshot& snapshot, std::chrono::steady_clock::time_point waitUntil,
    std::chrono::steady_clock::duration maxAge, bool first)
{
    MIB_IF_TABLE2* raw = nullptr;
    // The table without statistics asks no driver; the counters are read aside.
    if (GetIfTable2Ex(MibIfTableNormalWithoutStatistics, &raw) != NO_ERROR) {
        for (auto item : lastNetworks) {
            item.primary.state = item.secondary.state = SampleState::unavailable;
            setMeasurementInterval(item.measurements.primary, 0, false);
            setMeasurementInterval(item.measurements.secondary, 0, false);
            item.status = L"Měření nedostupné";
            item.octetsValid = false;
            snapshot.devices.push_back(std::move(item));
        }
        previousNetworks.clear();
        return;
    }
    const auto observed = std::chrono::steady_clock::now();
    const auto observedNs = measurementTime(observed);
    std::unique_ptr<MIB_IF_TABLE2, decltype(&FreeMibTable)> table(raw, FreeMibTable);
    std::map<std::uint64_t, NetworkBefore> next;
    // The first sample waits for names, addresses and links together, not for each of them in turn.
    const auto answersUntil = first ? std::chrono::steady_clock::now() + firstAnswerWait : waitUntil;
    const auto wait = [&] { return waitLeft(answersUntil); };
    // An interface that appeared or connected may be a VPN connection that the services have not told about yet.
    bool joined = false;
    for (ULONG i = 0; i < raw->NumEntries && !joined; ++i) {
        const auto& row = raw->Table[i];
        if (row.InterfaceAndOperStatusFlags.FilterInterface) continue;
        const auto before = previousNetworks.find(row.InterfaceLuid.Value);
        joined = before == previousNetworks.end() || (row.OperStatus == IfOperStatusUp
            && before->second.presentation.operStatus != static_cast<std::uint32_t>(IfOperStatusUp));
    }
    // Machines without a Wi-Fi interface never touch the WLAN service. The links are asked for before the services
    // are waited for, so that both answers come during one wait.
    wifiSeen = std::any_of(raw->Table, raw->Table + raw->NumEntries, [](const MIB_IF_ROW2& row) {
        return row.Type == IF_TYPE_IEEE80211 && !row.InterfaceAndOperStatusFlags.FilterInterface; });
    if (wifiSeen) (void)wifiLinks.latest();
    // The first sample has asked already. Later the services are asked for an answer that starts now, which is
    // waited for briefly; without it the interface shows without its name, addresses and VPN mark until it comes.
    if (joined && !first) networkServices.renew();
    static const NetworkServices noServices;
    const auto servicesAnswer = joined || first ? networkServices.soon(wait(), servicesKeep) : networkServices.latest(servicesKeep);
    const auto& services = servicesAnswer ? *servicesAnswer : noServices;
    // A link read long ago says nothing about now.
    static const std::vector<WifiLink> noLinks;
    const auto linksAnswer = wifiSeen ? wifiLinks.soon(wait(), std::chrono::seconds(10)) : nullptr;
    const auto& links = linksAnswer && *linksAnswer ? **linksAnswer : noLinks;
    static const InterfaceReadings noReadings;
    const auto readingsAnswer = interfaceReadings.answer(waitLeft(waitUntil), maxAge);
    const auto& readings = readingsAnswer ? *readingsAnswer : noReadings;
    nextNetworks.clear();
    nextNetworks.reserve(raw->NumEntries);
    try {
        for (ULONG i = 0; i < raw->NumEntries; ++i) {
            const auto& row = raw->Table[i];
            if (row.InterfaceAndOperStatusFlags.FilterInterface) continue;
            const bool connected = row.OperStatus == IfOperStatusUp;
            const bool rasVpn = services.vpnConnections.contains(row.InterfaceLuid.Value);
            const NetworkPresentationKey presentation{row.InterfaceLuid.Value, row.ReceiveLinkSpeed, row.TransmitLinkSpeed,
                row.Mtu, row.Type, static_cast<std::uint32_t>(row.TunnelType), static_cast<std::uint32_t>(row.OperStatus),
                row.InterfaceAndOperStatusFlags.HardwareInterface != 0, rasVpn};
            const auto before = previousNetworks.find(row.InterfaceLuid.Value);
            ResourceRecord network;
            const bool reused = before != previousNetworks.end() && reuseNetworkPresentation(network,
                lastNetworks.at(before->second.recordIndex), before->second.presentation, presentation,
                before->second.titlePrefixCharacters, row.Alias, row.Description);
            if (!reused) {
                const auto classification = classifyNetworkInterface({row.Type, row.TunnelType,
                    row.InterfaceAndOperStatusFlags.HardwareInterface != 0, connected, rasVpn, row.Alias, row.Description});
                network.id = L"network:" + std::to_wstring(row.InterfaceLuid.Value);
                network.kind = ResourceKind::network;
                network.title = row.Alias;
                if (classification == NetworkInterfaceClass::vpn) network.title = L"VPN · " + network.title;
                else if (classification == NetworkInterfaceClass::auxiliary) network.title = L"Virtuální · " + network.title;
                network.description = row.Description;
                network.capacity = static_cast<double>(std::max(row.TransmitLinkSpeed, row.ReceiveLinkSpeed));
                network.status = connected ? L"Připojeno" : L"Odpojeno";
                network.facts = {{L"Rychlost linky ↓", hardwareRate(row.ReceiveLinkSpeed)}, {L"Rychlost linky ↑", hardwareRate(row.TransmitLinkSpeed)},
                    {L"MTU", std::to_wstring(row.Mtu) + L" B"}, {L"Připojení", row.Type == IF_TYPE_IEEE80211 ? L"Wi-Fi" : row.Type == IF_TYPE_ETHERNET_CSMACD ? L"Ethernet"
                        : row.Type == IF_TYPE_SOFTWARE_LOOPBACK ? L"Loopback" : row.Type == IF_TYPE_TUNNEL ? L"Tunel" : row.Type == IF_TYPE_PPP ? L"PPP" : L"Jiné"},
                    {L"Druh rozhraní", networkInterfaceClassName(classification)}, {L"LUID rozhraní", std::to_wstring(row.InterfaceLuid.Value)},
                    {L"Stav rozhraní Windows", std::to_wstring(static_cast<unsigned>(row.OperStatus))},
                    {L"Typ rozhraní Windows", std::to_wstring(row.Type)}, {L"Typ tunelu Windows", std::to_wstring(static_cast<unsigned>(row.TunnelType))}};
            }
            const auto reading = readings.octets.find(row.InterfaceLuid.Value);
            const auto octets = reading == readings.octets.end() ? InterfaceOctets{} : reading->second;
            // No rate for an interface whose driver gave no counters, nor from counters read before it connected.
            const bool counted = connected && octets.valid && octets.readAt >= readings.startedAt;
            // Each interface is read at its own moment, so its rate is measured between its own two reads.
            const auto measured = counted ? octets.readAt : observed;
            const auto measuredNs = counted ? measurementTime(measured) : observedNs;
            network.receivedOctets = octets.received;
            network.sentOctets = octets.sent;
            network.octetsValid = octets.valid;
            network.primary = {0, counted ? SampleState::first : SampleState::unavailable, MetricSource::networkInterface};
            network.secondary = network.primary;
            const auto beforeNs = before == previousNetworks.end() ? 0 : measurementTime(before->second.measuredAt);
            network.measurements.primary = network.measurements.secondary = measurementMetadata(MeasurementUnit::bitsPerSecond,
                MeasurementNormalization::none, MeasurementBasis::elapsedDelta, measuredNs, beforeNs);
            network.measurements.capacity = measurementMetadata(MeasurementUnit::bitsPerSecond, MeasurementNormalization::none,
                MeasurementBasis::gauge, measuredNs, beforeNs);
            if (counted && before != previousNetworks.end() && before->second.connected) {
                const auto intervalNs = std::chrono::duration_cast<std::chrono::nanoseconds>(measured - before->second.measuredAt).count();
                if (intervalNs > 0) {
                    const auto seconds = static_cast<double>(intervalNs) / 1'000'000'000.;
                    network.primary = networkRate(octets.received, before->second.received, seconds);
                    network.secondary = networkRate(octets.sent, before->second.sent, seconds);
                    setMeasurementInterval(network.measurements.primary, intervalNs, network.primary.valid());
                    setMeasurementInterval(network.measurements.secondary, intervalNs, network.secondary.valid());
                } else {
                    // The counters of this interface were not read again since the last sample; its rates stay.
                    network.primary = before->second.receiveRate;
                    network.secondary = before->second.sendRate;
                    network.measurements.primary = before->second.receiveMeasurement;
                    network.measurements.secondary = before->second.sendMeasurement;
                }
            }
            next.emplace(row.InterfaceLuid.Value, NetworkBefore{octets.received, octets.sent, counted, measured,
                nextNetworks.size(), network.title.size() - std::wcslen(row.Alias), presentation,
                network.primary, network.secondary, network.measurements.primary, network.measurements.secondary});
            snapshot.devices.push_back(network);
            // Changing facts go only to the published copy, so the cached record keeps reusable presentation.
            if (connected) {
                auto& facts = snapshot.devices.back().facts;
                const auto details = services.details.find(row.InterfaceLuid.Value);
                const auto link = std::find_if(links.begin(), links.end(), [&](const auto& item) {
                    return item.luid == row.InterfaceLuid.Value && item.connected; });
                const auto& name = link != links.end() && !link->ssid.empty() ? link->ssid
                    : details != services.details.end() ? details->second.name : std::wstring{};
                if (!name.empty()) facts.push_back({L"Název sítě", name});
                if (details != services.details.end() && !details->second.ipv4.empty()) facts.push_back({L"Adresa IPv4", details->second.ipv4});
                if (details != services.details.end() && !details->second.ipv6.empty()) facts.push_back({L"Adresa IPv6", details->second.ipv6});
                if (link != links.end()) facts.push_back({L"Síla signálu", std::to_wstring(link->signal) + L" %"});
            }
            nextNetworks.push_back(std::move(network));
        }
    } catch (...) {
        // Reuse moves owned records; a partial loop cannot remain a fallback cache.
        lastNetworks.clear(); nextNetworks.clear(); previousNetworks.clear();
        throw;
    }
    lastNetworks.swap(nextNetworks);
    nextNetworks.clear();
    previousNetworks = std::move(next);
}

ResourceSnapshot ResourceCollector::collect(const ResourceOptions& options, std::chrono::steady_clock::time_point answerBy)
{
    const auto now = std::chrono::steady_clock::now();
    // The first sample, and the first one after a pause so long that nothing kept from before it may be shown.
    const bool first = sampledAt == std::chrono::steady_clock::time_point{} || now - sampledAt > servicesKeep;
    // The reading before stands in for one that comes late, so it may be as old as the samples are apart.
    const auto maxAge = sourceMaxAge + (first ? std::chrono::steady_clock::duration::zero()
        : std::min<std::chrono::steady_clock::duration>(now - sampledAt, longestInterval));
    sampledAt = now;
    // Asked first, so that the answers are on their way while the sample does its other work.
    (void)networkServices.latest();
    if (wifiSeen) (void)wifiLinks.latest();
    // Rounds count from where a sample began: samples begin a whole interval apart, whatever each of them took.
    if (roundDue(now - inventoryAt, std::chrono::seconds(15))) {
        inventory();
        inventoryAt = now;
    }
    // A changed setting shows at once; a disk that joined, or whose record was busy, does not wait for the next round.
    const bool healthDue = roundDue(now - diskHealthAt, std::chrono::seconds(30)) || options.diskHealth != healthOptions.diskHealth
        || options.unverifiedControllers != healthOptions.unverifiedControllers || options.resetDiskHealth;
    if (healthDue || (diskHealthPending && now >= diskHealthRetryAt)) diskHealthRound(options, healthDue, now, answerBy);
    healthOptions = options;
    // The interfaces are read while the counters below are waited for; networks() takes the reading.
    interfaceReadings.ask();
    const auto waitUntil = std::chrono::steady_clock::now() + sourceWait;
    static const CounterReadings noCounters;
    const auto countersAnswer = counterReadings.fresh(waitLeft(waitUntil), maxAge);
    const auto& readings = countersAnswer ? *countersAnswer : noCounters;
    // A reading that is shown a second time tells nothing new about the transfers of a disk.
    const bool newReading = !countersAnswer || countersAnswer->serial != shownCounters;
    shownCounters = countersAnswer ? countersAnswer->serial : 0;
    ResourceSnapshot result;
    result.diskHealthRequested = options.diskHealth;
    result.diskHealthFailed = healthGuard && healthGuard->state() == DiskGuardState::failed;
    result.cpuSensorFacts = cpuTemperature.collect(options.cpuSensors);
    if (roundDue(now - upsAt, std::chrono::seconds(5))) { upsFacts = upsHardware(); upsAt = now; }
    result.upsFacts = upsFacts;
    result.measuredAt = std::chrono::steady_clock::now();
    result.diskCountersAvailable = readings.available[0];
    result.gpuCountersAvailable = readings.available[3];
    result.devices = devices;
    const auto& idle = readings.values[0];
    const auto& reads = readings.values[1];
    const auto& writes = readings.values[2];
    const auto& engines = readings.values[3];
    const auto& dedicated = readings.values[4];
    const auto& shared = readings.values[5];
    result.cpuPower = readings.collected ? cpuPackagePower(readings.values[12])
        : Metric<double>{0, SampleState::unavailable, MetricSource::performanceCounter};
    const auto diskDetails = std::span(readings.values).subspan(6, 6);
    const bool telemetryDue = roundDue(now - telemetryAt, std::chrono::seconds(5));
    for (auto& item : result.devices) {
        if ((item.kind == ResourceKind::disk && !disksFresh) || (item.kind == ResourceKind::gpu && !gpusFresh)) {
            item.primary.state = item.secondary.state = item.tertiary.state = SampleState::unavailable;
            item.status = L"Inventář není aktuální";
            item.temperature.state = SampleState::unavailable;
            item.gpuReadings = {};
            continue;
        }
        if (item.kind == ResourceKind::gpu) {
            item.measurements.primary = item.measurements.engineUtilization = readings.measurements[3];
            item.measurements.primary.normalization = MeasurementNormalization::busiestGpuEngine;
            item.measurements.secondary = readings.measurements[4];
            item.measurements.tertiary = readings.measurements[5];
            item.engines = gpuEngines(engines, gpuLuids.at(item.id));
            item.primary = busiestGpuEngine(item.engines);
            item.secondary = gpuMemoryUsage(dedicated, item.id);
            item.tertiary = gpuMemoryUsage(shared, item.id);
            if (telemetryDue) {
                // The device node tells whether the adapter is powered down; asking the adapter itself could power it up.
                const auto instance = gpuInstances.find(item.id);
                const auto power = classifyDevicePower(instance == gpuInstances.end() ? std::nullopt
                    : deviceNodePowerState(instance->second), std::nullopt);
                gpuPower[item.id] = power;
                const bool node = instance != gpuInstances.end() && !instance->second.empty();
                const auto sensors = decideGpuTemperature(power, node) == GpuTemperatureAction::query ? gpuSensors(gpuLuidValues.at(item.id)) : GpuSensors{};
                item.temperature = sensors.temperature;
                item.gpuReadings = sensors.readings;
                item.measurements.temperature = measurementMetadata(MeasurementUnit::celsius, MeasurementNormalization::none,
                    MeasurementBasis::gauge, measurementTime(std::chrono::steady_clock::now()), item.measurements.temperature.observedAtNs);
                const auto cached = std::find_if(devices.begin(), devices.end(), [&](const auto& device) { return device.id == item.id; });
                cached->temperature = item.temperature;
                cached->gpuReadings = item.gpuReadings;
                cached->measurements.temperature = item.measurements.temperature;
            }
            if (const auto power = gpuPower.find(item.id); power != gpuPower.end() && power->second == DevicePower::asleep)
                item.facts.push_back({L"Stav napájení", L"Uspaná"});
            continue;
        }
        const auto health = diskStates.find(item.id);
        if (health != diskStates.end()) item.facts.insert(item.facts.end(), health->second.shown.begin(), health->second.shown.end());
        const auto number = diskNumbers.find(item.id);
        if (number == diskNumbers.end()) {
            // No number, no counters: the transfers of this disk cannot be measured.
            if (newReading && health != diskStates.end()) health->second.activity.sample(false, false);
            continue;
        }
        const auto prefix = std::to_wstring(number->second);
        item.facts.push_back({L"Číslo disku", prefix});
        std::wstring instance;
        const std::array<const std::vector<NamedCounter>*, 4> instances{&idle, &reads, &writes, &diskDetails[3]};
        for (const auto* values : instances) {
            const auto match = std::find_if(values->begin(), values->end(), [&](const auto& v) {
                return v.name == prefix || v.name.starts_with(prefix + L" ");
            });
            if (match != values->end()) { instance = match->name; break; }
        }
        if (!instance.empty()) item.title = L"Disk " + instance;
        item.primary = find(idle, instance);
        item.measurements.primary = readings.measurements[0];
        if (item.primary.valid()) item.primary.value = std::clamp(100 - item.primary.value, 0.0, 100.0);
        item.secondary = find(reads, instance);
        item.tertiary = find(writes, instance);
        item.measurements.secondary = readings.measurements[1];
        item.measurements.tertiary = readings.measurements[2];
        constexpr std::array labels{L"Průměrná odezva", L"Odezva čtení", L"Odezva zápisu", L"Fronta požadavků", L"Čtení IOPS", L"Zápis IOPS"};
        // Read and write rates and operations are what tells whether the disk is in use.
        bool measured = item.secondary.valid() || item.tertiary.valid();
        bool active = (item.secondary.valid() && item.secondary.value > 0) || (item.tertiary.valid() && item.tertiary.value > 0);
        for (std::size_t i = 0; i < diskDetails.size(); ++i) {
            const auto detail = find(diskDetails[i], instance);
            measured = measured || (i > 3 && detail.valid());
            active = active || (i > 3 && detail.valid() && detail.value > 0);
            item.facts.push_back({labels[i], diskValue(detail, i < 3 ? 1000 : 1, i < 3 ? L" ms" : i > 3 ? L" operací/s" : L" požadavků")});
        }
        if (newReading && health != diskStates.end()) health->second.activity.sample(measured, active);
        item.capacity = 100;
    }
    networks(result, waitUntil, maxAge, first);
    for (auto& battery : batteries.collect(now)) {
        const auto observed = measurementTime(result.measuredAt);
        battery.measurements.primary = measurementMetadata(MeasurementUnit::percent, MeasurementNormalization::none, MeasurementBasis::gauge, observed);
        battery.measurements.secondary = measurementMetadata(MeasurementUnit::watts, MeasurementNormalization::none, MeasurementBasis::gauge, observed);
        battery.measurements.capacity = measurementMetadata(MeasurementUnit::percent, MeasurementNormalization::none, MeasurementBasis::gauge, observed);
        result.devices.push_back(std::move(battery));
    }
    if (telemetryDue) telemetryAt = now;
    return result;
}

}
