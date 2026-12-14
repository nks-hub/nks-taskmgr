#include "collectors/resource_collector.hpp"
#include "collectors/processor_query.hpp"
#include <algorithm>
#include "core/helper_policy.hpp"
#include <iostream>
#include <set>
#include <thread>

namespace {
bool elevated()
{
    HANDLE token = nullptr;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)) throw std::runtime_error("Cannot query the sample process token");
    TOKEN_ELEVATION elevation{};
    DWORD used = 0;
    const auto success = GetTokenInformation(token, TokenElevation, &elevation, sizeof(elevation), &used);
    CloseHandle(token);
    if (!success || used < sizeof(elevation)) throw std::runtime_error("Cannot read the sample elevation state");
    return elevation.TokenIsElevated != 0;
}

std::string utf8(const std::wstring& text)
{
    const auto count = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text.data(), static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
    if (!count) throw std::runtime_error("Disk facts contain invalid UTF-16");
    std::string output(static_cast<std::size_t>(count), '\0');
    if (!WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text.data(), static_cast<int>(text.size()), output.data(), count, nullptr, nullptr))
        throw std::runtime_error("Disk facts could not be encoded");
    return output;
}

const char* name(nks::DevicePower power)
{
    return power == nks::DevicePower::working ? "working" : power == nks::DevicePower::asleep ? "asleep" : "unknown";
}

const char* name(nks::DiskMedia media)
{
    return media == nks::DiskMedia::solidState ? "ssd" : media == nks::DiskMedia::rotational ? "hdd" : "unknown";
}

const char* name(nks::DiskHealthAction action)
{
    constexpr const char* names[]{"query", "disabledAfterFailure", "disabledByUser", "usbBridge", "unverifiedController",
        "guardUnavailable", "asleep", "powerUnknown", "idle", "activityUnknown"};
    return names[static_cast<std::size_t>(action)];
}

// A folder for the records of the health guard that only this run uses; the product folder of the user stays untouched.
std::wstring guardFolder()
{
    wchar_t path[MAX_PATH + 2]{};
    const auto length = GetTempPathW(MAX_PATH + 1, path);
    if (!length || length > MAX_PATH) throw std::runtime_error("The temporary folder is not available");
    return std::wstring(path) + L"nks-resource-sample-" + std::to_wstring(GetCurrentProcessId());
}

unsigned entries(const std::wstring& folder)
{
    WIN32_FIND_DATAW entry{};
    const auto search = FindFirstFileW((folder + L"\\*").c_str(), &entry);
    if (search == INVALID_HANDLE_VALUE) return 0;
    unsigned count = 0;
    do { if (std::wstring_view(entry.cFileName) != L"." && std::wstring_view(entry.cFileName) != L"..") ++count; } while (FindNextFileW(search, &entry));
    FindClose(search);
    return count;
}

const char* stateName(nks::SampleState state)
{
    constexpr const char* names[]{"valid", "first", "unavailable", "accessDenied", "unsupported", "stale", "error", "gap"};
    return names[static_cast<std::size_t>(state)];
}

void print(const char* label, const nks::Metric<double>& metric)
{
    std::cout << '\t' << label << '=' << stateName(metric.state);
    if (metric.valid()) std::cout << ':' << metric.value;
}

// What the hardware of this machine offers beyond the counters: the readings of each adapter, the processor power, the batteries
// and the efficiency classes of the cores, one line each; unavailable readings print their state.
void printHardwareSensors(const nks::ResourceSnapshot& snapshot)
{
    std::cout << "cpu"; print("power", snapshot.cpuPower); std::cout << '\n';
    unsigned batteries = 0;
    for (const auto& resource : snapshot.devices) {
        if (resource.kind == nks::ResourceKind::gpu) {
            const auto& r = resource.gpuReadings;
            std::cout << "gpu"; print("temperature", resource.temperature); print("fanRpm", r.fanRpm); print("fanPercent", r.fanPercent);
            print("power", r.power); print("engineClock", r.engineClock); print("memoryClock", r.memoryClock); std::cout << '\n';
        }
        if (resource.kind == nks::ResourceKind::battery) {
            ++batteries;
            const auto& b = resource.battery;
            std::cout << "battery" << '\t' << "state=" << static_cast<int>(b.state); print("charge", resource.primary); print("rate", resource.secondary);
            print("remaining", b.remainingSeconds); print("wear", b.wearPercent); print("cycles", b.cycleCount); print("fullWh", b.fullChargeWattHours);
            print("designWh", b.designWattHours); std::cout << '\n';
        }
    }
    std::cout << "batteries\t" << batteries << '\n';
    const auto cores = nks::queryCoreEfficiency();
    std::set<unsigned> classes;
    for (const auto& core : cores) classes.insert(core.efficiencyClass);
    std::cout << "cores\t" << cores.size() << "\tclasses=" << classes.size() << '\n';
}
}

int main(int argc, char** argv)
{
    try {
        const bool details = argc == 2 && std::string(argv[1]) == "--disk-details";
        const bool sensors = argc == 2 && std::string(argv[1]) == "--cpu-sensors";
        const bool networkDetails = argc == 2 && std::string(argv[1]) == "--network-details";
        const bool gpuDetails = argc == 2 && std::string(argv[1]) == "--gpu-details";
        const bool diskHealth = argc == 2 && std::string(argv[1]) == "--disk-health";
        const bool hardwareSensors = argc == 2 && std::string(argv[1]) == "--hardware-sensors";
        if (argc > 1 && !details && !sensors && !networkDetails && !gpuDetails && !diskHealth && !hardwareSensors)
            throw std::runtime_error("Usage: nks-resource-sample [--disk-details|--disk-health|--cpu-sensors|--network-details|--gpu-details|--hardware-sensors]");
        // The collector worker loads DLLs under this policy, and the GPU facts load the Direct3D runtime and driver.
        if ((gpuDetails || hardwareSensors) && !nks::initializeHelperProcess()) throw std::runtime_error("Cannot apply the helper DLL search policy");
        if (networkDetails) {
            nks::WifiLinks wifi;
            const auto links = wifi.read();
            unsigned connected = 0;
            if (links) for (const auto& link : *links) if (link.connected) ++connected;
            std::cout << "wlan\t" << (links ? "available" : "unavailable") << '\t' << (links ? links->size() : 0) << '\t' << connected << '\n';
        }
        // The decisions are those of the product: default settings and a real record on disk around each query.
        const auto guarded = diskHealth ? guardFolder() : std::wstring();
        auto owned = std::make_unique<nks::ResourceCollector>(diskHealth ? std::make_unique<nks::DiskHealthGuard>(guarded) : nullptr);
        auto& collector = *owned;
        auto before = collector.collect(sensors);
        const bool guardUsed = diskHealth && GetFileAttributesW(guarded.c_str()) != INVALID_FILE_ATTRIBUTES;
        // Waiting past the address refresh period makes the timed sample include it.
        std::this_thread::sleep_for(std::chrono::seconds(networkDetails ? 6 : 1));
        const auto began = std::chrono::steady_clock::now();
        auto after = collector.collect(sensors);
        if (sensors) for (const auto& fact : after.cpuSensorFacts) std::cout << utf8(fact.name + L"\t" + fact.value + L"\n");
        if (hardwareSensors) printHardwareSensors(after);
        std::set<std::wstring> identities;
        unsigned disks = 0, gpus = 0, networks = 0, validDisks = 0, validGpus = 0, disconnected = 0;
        unsigned gpuEngines = 0, validGpuMemory = 0;
        for (const auto& resource : after.devices) {
            if (resource.id.empty() || !identities.insert(resource.id).second)
                throw std::runtime_error("Device identity is empty or duplicated");
            if (resource.kind == nks::ResourceKind::disk) {
                ++disks; if (resource.primary.valid()) ++validDisks;
                if (details) for (const auto& fact : resource.facts)
                    std::cout << utf8(resource.title + L"\t" + fact.name + L"\t" + fact.value + L"\n");
            }
            if (resource.kind == nks::ResourceKind::gpu) {
                ++gpus; if (resource.primary.valid()) ++validGpus;
                gpuEngines += static_cast<unsigned>(resource.engines.size());
                if (gpuDetails) for (const auto& fact : resource.facts)
                    std::cout << utf8(resource.description + L"\t" + fact.name + L"\t" + fact.value + L"\n");
                if (resource.secondary.valid() && resource.tertiary.valid()) ++validGpuMemory;
            }
            if (resource.kind == nks::ResourceKind::network) { ++networks; if (resource.status == L"Odpojeno") ++disconnected; }
            if (resource.kind == nks::ResourceKind::network && networkDetails) for (const auto& fact : resource.facts)
                if (fact.name == L"Připojení" || fact.name == L"Název sítě" || fact.name.starts_with(L"Adresa IPv") || fact.name == L"Síla signálu") {
                    auto value = fact.value;
                    std::replace(value.begin(), value.end(), L'\n', L' ');
                    std::cout << utf8(resource.title + L"\t" + fact.name + L"\t" + value + L"\n");
                }
            if (resource.status == L"Odpojeno" && resource.primary.valid())
                throw std::runtime_error("Disconnected network has a valid utilization");
        }
        if (after.measuredAt <= before.measuredAt)
            throw std::runtime_error("Device timestamp did not advance");
        const auto measured = std::chrono::steady_clock::now();
        if (diskHealth) {
            for (const auto& status : collector.diskHealthStatus()) {
                const auto disk = std::find_if(after.devices.begin(), after.devices.end(), [&](const auto& item) { return item.id == status.id; });
                if (disk == after.devices.end()) throw std::runtime_error("A health decision belongs to no published disk");
                const auto fact = [&](const wchar_t* label) {
                    const auto found = std::find_if(disk->facts.begin(), disk->facts.end(), [&](const auto& item) { return item.name == label; });
                    return found == disk->facts.end() ? std::wstring(L"-") : found->value;
                };
                std::cout << utf8(status.title + L"\tbus=" + fact(L"Rozhraní") + L"\tcontroller=" + (status.controller.empty() ? L"-" : status.controller))
                    << "\tpower=" << name(status.power) << "\tmedia=" << name(status.media) << "\tdecision=" << name(status.action)
                    << utf8(L"\tSMART=" + fact(L"SMART") + L"\tTeplota=" + fact(L"Teplota") + L"\n");
            }
            for (const auto& [title, power] : collector.gpuPowerStatus()) std::cout << utf8(title) << "\tpower=" << name(power) << '\n';
            const bool failed = after.diskHealthFailed;
            owned.reset();
            // The guard leaves nothing behind: its record is gone with the round and its folder is empty.
            const auto left = entries(guarded);
            const bool removed = !guardUsed || RemoveDirectoryW(guarded.c_str()) != FALSE;
            std::cout << "guard\tused=" << (guardUsed ? "yes" : "no") << "\tfailed=" << (failed ? "yes" : "no") << "\tleft=" << left
                << "\tremoved=" << (removed ? "yes" : "no") << '\n';
            if (left || !removed) throw std::runtime_error("The health guard left files behind");
        }
        std::cout << "{\"elevated\":" << (elevated() ? "true" : "false") << ",\"disks\":" << disks << ",\"validDisks\":" << validDisks
            << ",\"gpus\":" << gpus << ",\"validGpus\":" << validGpus
            << ",\"gpuEngines\":" << gpuEngines << ",\"validGpuMemory\":" << validGpuMemory
            << ",\"networks\":" << networks << ",\"disconnected\":" << disconnected
            << ",\"collectionMs\":" << std::chrono::duration<double, std::milli>(measured - began).count() << "}\n";
        return 0;
    } catch (const std::exception& error) {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
