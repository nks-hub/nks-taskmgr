#pragma once

#include "process.hpp"
#include <array>
#include <map>
#include <span>

namespace nks {

enum class ResourceKind { cpu, memory, disk, gpu, network, battery };

struct GpuEngine {
    std::wstring id, name;
    Metric<double> utilization{0, SampleState::unavailable, MetricSource::performanceCounter};
};

/// What the graphics driver reports beside the temperature. power is the draw in percent of the board power limit,
/// the unit D3DKMT adapter performance data uses; the clocks are in MHz. A value the driver does not offer carries its reason.
struct GpuReadings {
    Metric<double> fanRpm{0, SampleState::unavailable, MetricSource::gpuAdapter};
    Metric<double> fanPercent{0, SampleState::unavailable, MetricSource::gpuAdapter};
    Metric<double> power{0, SampleState::unavailable, MetricSource::gpuAdapter};
    Metric<double> engineClock{0, SampleState::unavailable, MetricSource::gpuAdapter};
    Metric<double> memoryClock{0, SampleState::unavailable, MetricSource::gpuAdapter};
};

enum class BatteryState : std::uint8_t { unknown, charging, discharging, notCharging };

/// One battery as the battery class driver reports it. The charge in percent is the primary metric of the record and
/// the rate in watts, always positive, the secondary one; state tells the direction. remainingSeconds is the time to empty
/// while discharging and the time to full while charging. Capacities are in watt-hours.
struct BatteryReading {
    BatteryState state{BatteryState::unknown};
    bool onLine{}, critical{};
    Metric<double> remainingSeconds{0, SampleState::unavailable, MetricSource::battery};
    Metric<double> wearPercent{0, SampleState::unavailable, MetricSource::battery};
    Metric<double> cycleCount{0, SampleState::unavailable, MetricSource::battery};
    Metric<double> fullChargeWattHours{0, SampleState::unavailable, MetricSource::battery};
    Metric<double> designWattHours{0, SampleState::unavailable, MetricSource::battery};
};

struct NetworkTransfer {
    std::uint64_t receivedBytes{}, sentBytes{};
    std::int64_t startedAtNs{}, startedAtUnixNs{};
    SampleState state{SampleState::unavailable};
};

struct ResourceRecord {
    std::vector<HardwareFact> facts;
    std::wstring id;
    ResourceKind kind{};
    std::wstring title;
    std::wstring description;
    std::wstring status;
    Metric<double> primary{0, SampleState::unavailable, MetricSource::performanceCounter};
    Metric<double> secondary{0, SampleState::unavailable, MetricSource::performanceCounter};
    Metric<double> tertiary{0, SampleState::unavailable, MetricSource::performanceCounter};
    double capacity{};
    double sharedCapacity{};
    std::vector<GpuEngine> engines;
    Metric<double> temperature{0, SampleState::unavailable, MetricSource::gpuAdapter};
    GpuReadings gpuReadings;
    BatteryReading battery;
    ResourceMeasurements measurements;
    // Raw interface octet counters from the collector; octetsValid is false when this sample has none.
    std::uint64_t receivedOctets{}, sentOctets{};
    bool octetsValid{};
    NetworkTransfer transfer;
};

/// What a resource sample is asked to include beyond the counters.
struct ResourceOptions {
    bool cpuSensors{};
    /// Read the health and temperature of disks; off leaves the disks alone.
    bool diskHealth{true};
    /// Also query disks whose controller driver is not on the verified list.
    bool unverifiedControllers{};
    /// Forget a recorded failure of a health query before this sample; it is the user switching the reading back on.
    bool resetDiskHealth{};
};

/// Whether the next sample has to ask the collector to forget a recorded failure: pending is a request not sent yet,
/// reading the switch before the change and read the switch after it. Only the reading going from off to on asks,
/// and switching it off again withdraws a request that was not sent.
constexpr bool diskHealthResetPending(bool pending, bool reading, bool read) noexcept { return read && (pending || !reading); }

struct ResourceSnapshot {
    /// Power of the processor package in watts from the Windows Energy Meter counters; unavailable where there are none.
    Metric<double> cpuPower{0, SampleState::unavailable, MetricSource::performanceCounter};
    std::vector<HardwareFact> upsFacts;
    std::vector<HardwareFact> cpuSensorFacts;
    std::chrono::steady_clock::time_point measuredAt;
    std::vector<ResourceRecord> devices;
    bool diskCountersAvailable{};
    bool gpuCountersAvailable{};
    /// The sample was collected with ResourceOptions::diskHealth on.
    bool diskHealthRequested{};
    /// Disk health reading is off because an earlier query did not return or took the system down.
    bool diskHealthFailed{};
};

struct NamedCounter {
    std::wstring name;
    Metric<double> metric;
};

// Totals since the first observation of each network adapter. A counter decrease, an unavailable sample or
// a missing adapter restarts that adapter's baseline, so totals never decrease or jump across the gap.
class NetworkTransferTotals {
public:
    void apply(ResourceSnapshot& snapshot, std::int64_t wallTimeUnixNs);
private:
    struct Adapter {
        std::uint64_t received{}, sent{};
        bool continuous{};
        NetworkTransfer totals;
    };
    std::map<std::wstring, Adapter> adapters;
};

Metric<double> networkRate(std::uint64_t current, std::uint64_t previous, double seconds);
Metric<double> busiestGpuEngine(std::span<const NamedCounter> counters, const std::wstring& luid);
std::vector<GpuEngine> gpuEngines(std::span<const NamedCounter> counters, const std::wstring& luid);
Metric<double> gpuMemoryUsage(std::span<const NamedCounter> counters, const std::wstring& luid);
/// Sums the package instances ("..._PKG") of the Energy Meter power counter, which reports milliwatts. No package
/// instance is unavailable, a reading of zero or a negative one is unavailable too, one above 2000 W is an error.
Metric<double> cpuPackagePower(std::span<const NamedCounter> counters);
std::vector<ResourceRecord> systemResources(const ProcessSnapshot& snapshot);

}
