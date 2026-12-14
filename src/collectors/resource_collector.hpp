#pragma once

#include "pdh_counters.hpp"
#include "cpu_sensors.hpp"
#include "resource_reuse.hpp"
#include "network_interface.hpp"
#include "device_guard.hpp"
#include <map>
#include <memory>

namespace nks {

class ResourceCollector {
public:
    /// What decided the last health round of one disk; for diagnostics.
    struct DiskHealthStatus {
        std::wstring id, title, controller;
        std::uint32_t busType{};
        DiskMedia media{DiskMedia::unknown};
        DevicePower power{DevicePower::unknown};
        DiskHealthAction action{};
    };

    /// The guard records each health query on disk. Without one the queries run unrecorded, which suits tools and
    /// tests that keep no state; the product always passes one.
    explicit ResourceCollector(std::unique_ptr<DiskHealthGuard> guard = nullptr);
    ~ResourceCollector();
    ResourceSnapshot collect(bool cpuSensors = false);
    ResourceSnapshot collect(const ResourceOptions& options);
    std::vector<DiskHealthStatus> diskHealthStatus() const;
    /// Title and power state of each adapter as the last temperature round saw it; for diagnostics.
    std::vector<std::pair<std::wstring, DevicePower>> gpuPowerStatus() const;
private:
    struct DiskState {
        std::wstring instance, controller;
        std::uint32_t busType{};
        DiskMedia media{DiskMedia::unknown};
        DevicePower power{DevicePower::unknown};
        DiskHealthAction action{};
        bool decided{}, activity{};
        std::vector<HardwareFact> reading, shown;
        std::chrono::steady_clock::time_point readAt{};
    };
    void inventory();
    void networks(ResourceSnapshot& snapshot);
    void diskHealthRound(const ResourceOptions& options, bool all, std::chrono::steady_clock::time_point now);
    struct NetworkBefore {
        std::uint64_t received{}, sent{};
        bool connected{};
        std::chrono::steady_clock::time_point measuredAt;
        std::size_t recordIndex{}, titlePrefixCharacters{};
        NetworkPresentationKey presentation;
    };
    PdhCounters counters;
    CpuSensors cpuTemperature;
    std::vector<ResourceRecord> devices;
    std::map<std::wstring, std::uint32_t> diskNumbers;
    std::map<std::wstring, DiskState> diskStates;
    std::unique_ptr<DiskHealthGuard> healthGuard;
    ResourceOptions healthOptions;
    std::chrono::steady_clock::time_point diskHealthAt{}, diskHealthRetryAt{};
    bool diskHealthPending{};
    std::map<std::wstring, std::wstring> gpuLuids;
    std::map<std::wstring, LUID> gpuLuidValues;
    std::map<std::wstring, std::wstring> gpuInstances;
    std::map<std::wstring, DevicePower> gpuPower;
    std::map<std::uint64_t, NetworkBefore> previousNetworks;
    std::vector<ResourceRecord> lastNetworks, nextNetworks;
    std::map<std::uint64_t, NetworkDetails> networkDetails;
    std::chrono::steady_clock::time_point networkDetailsAt{};
    WifiLinks wifi;
    std::vector<HardwareFact> upsFacts;
    std::chrono::steady_clock::time_point upsAt{};
    std::chrono::steady_clock::time_point inventoryAt{};
    std::chrono::steady_clock::time_point telemetryAt{};
    bool disksFresh{}, gpusFresh{};
};

}
