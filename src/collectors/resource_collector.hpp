#pragma once

#include "pdh_counters.hpp"
#include "cpu_sensors.hpp"
#include "resource_reuse.hpp"
#include "network_interface.hpp"
#include "device_guard.hpp"
#include "battery_collector.hpp"
#include <array>
#include <map>
#include <memory>
#include <set>

namespace nks {

/// What the system services tell about the network interfaces, by interface LUID.
struct NetworkServices {
    std::map<std::uint64_t, NetworkDetails> details;
    std::set<std::uint64_t> vpnConnections;
};

/// One reading of the performance counters of the disks, the graphics adapters and the processor power. The serial
/// tells one reading from the next.
struct CounterReadings {
    std::uint64_t serial{};
    bool collected{};
    std::array<bool, PdhCounters::count> available{};
    std::array<std::vector<NamedCounter>, PdhCounters::count> values;
    std::array<MeasurementMetadata, PdhCounters::count> measurements;
};

/// A reading that no sample showed, joined with the one after it, so that what the first one measured still shows.
/// A rate is averaged over the time both measured, the seconds one disk operation took over the operations both saw;
/// amounts, and everything else, are those of the later reading.
CounterReadings joinReadings(const CounterReadings& missed, const CounterReadings& next);

/// The byte counters of the interfaces as one pass over them read them.
struct InterfaceReadings {
    std::chrono::steady_clock::time_point startedAt{};
    std::map<std::uint64_t, InterfaceOctets> octets;
};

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
    /// answerBy: when the one waiting for this sample gives up and terminates the helper; health queries leave the
    /// guard enough of that time to record one that never returns.
    ResourceSnapshot collect(const ResourceOptions& options,
        std::chrono::steady_clock::time_point answerBy = std::chrono::steady_clock::time_point::max());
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
        // described: the disk has reported its hardware while it was powered up.
        bool decided{}, described{};
        DiskActivity activity;
        std::vector<HardwareFact> reading, shown;
        std::chrono::steady_clock::time_point readAt{};
    };
    void inventory();
    /// waitUntil: until when this sample waits for what is read aside. maxAge: how old the counters it shows may be.
    void networks(ResourceSnapshot& snapshot, std::chrono::steady_clock::time_point waitUntil,
        std::chrono::steady_clock::duration maxAge, bool first);
    void diskHealthRound(const ResourceOptions& options, bool all, std::chrono::steady_clock::time_point now,
        std::chrono::steady_clock::time_point answerBy);
    struct NetworkBefore {
        std::uint64_t received{}, sent{};
        bool connected{};
        std::chrono::steady_clock::time_point measuredAt;
        std::size_t recordIndex{}, titlePrefixCharacters{};
        NetworkPresentationKey presentation;
        // The rates last shown, for a sample that comes before the counters were read again.
        Metric<double> receiveRate, sendRate;
        MeasurementMetadata receiveMeasurement, sendMeasurement;
    };
    // Only the thread behind counterReadings touches these once they are built.
    PdhCounters counters;
    std::uint64_t counterSerial{};
    // The reading the last sample showed.
    std::uint64_t shownCounters{};
    CpuSensors cpuTemperature;
    BatteryCollector batteries;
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
    // Only the thread behind interfaceReadings touches this.
    InterfaceCounters interfaceCounters;
    // Only the thread behind wifiLinks touches this.
    WifiLinks wifi;
    std::vector<HardwareFact> upsFacts;
    std::chrono::steady_clock::time_point upsAt{};
    std::chrono::steady_clock::time_point inventoryAt{};
    std::chrono::steady_clock::time_point telemetryAt{};
    // When the last sample began; unset before the first one.
    std::chrono::steady_clock::time_point sampledAt{};
    bool disksFresh{}, gpusFresh{}, wifiSeen{};
    // What follows is read on threads of its own, which end here before the members above go away.
    // Names, addresses and links come from system services, which answer late on a busy machine; a sample shows the
    // last answer.
    Refreshed<NetworkServices> networkServices;
    Refreshed<std::optional<std::vector<WifiLink>>> wifiLinks;
    // Counters come from drivers. A busy graphics adapter or network driver can take a second over them, so a sample
    // waits for them only briefly and otherwise shows the last reading. A counter reading that no sample showed is
    // joined with the next one.
    Refreshed<CounterReadings> counterReadings;
    Refreshed<InterfaceReadings> interfaceReadings;
};

}
