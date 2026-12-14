#pragma once
#include "hardware.hpp"
#include "measurement.hpp"

#include <chrono>
#include <cstdint>
#include <string>
#include <vector>

namespace nks {

enum class SampleState : std::uint8_t {
    valid, first, unavailable, accessDenied, unsupported, stale, error, gap
};

enum class MetricSource : std::uint8_t {
    nativeProcess, processorTime, performanceInfo, performanceCounter, networkInterface, dxgi, gpuAdapter,
    /// The block that Windows 11 24H2 and later append to each entry of the process list.
    processExtension,
    /// The battery class driver of the machine.
    battery
};

template<class T>
struct Metric {
    T value{};
    SampleState state{SampleState::first};
    MetricSource source{MetricSource::nativeProcess};

    bool valid() const noexcept { return state == SampleState::valid; }
};

enum class GenerationKind : std::uint8_t { missing, creationTime, sequenceNumber };

struct BootIdentifier {
    std::uint64_t low{}, high{};
    bool empty() const noexcept { return low == 0 && high == 0; }
    bool operator==(const BootIdentifier&) const = default;
};

struct BootIdentity {
    BootIdentifier id;
    SampleState state{SampleState::unavailable};
};

struct ProcessIdentity {
    BootIdentifier boot;
    std::uint32_t pid{};
    GenerationKind generationKind{GenerationKind::missing};
    std::uint64_t generation{};
    bool operator==(const ProcessIdentity&) const = default;
};

struct ProcessCounters {
    std::uint64_t kernel100ns{};
    std::uint64_t user100ns{};
    std::uint64_t readIoBytes{};
    std::uint64_t writeIoBytes{};
    std::uint64_t workingSetBytes{};
    std::uint64_t privateBytes{};
    std::uint32_t threads{};
    std::uint32_t handles{};
    /// processSuspended when every thread waits with the Suspended reason, as Task Manager shows it.
    std::uint32_t flags{};
    /// Private working set, the Memory column of Task Manager's Processes tab.
    std::uint64_t privateWorkingSetBytes{};
    std::uint64_t peakWorkingSetBytes{}, pagedPoolBytes{}, nonpagedPoolBytes{};
    std::uint64_t readOperations{}, writeOperations{}, otherOperations{};
    std::uint32_t pageFaults{};
    std::int32_t basePriority{};
    bool operator==(const ProcessCounters&) const = default;
};

constexpr std::uint32_t processSuspended = 1;
/// The process runs with throttled execution speed (EcoQoS), set by Task Manager or by the process itself.
constexpr std::uint32_t processEfficiency = 2;
/// Bits 4 to 6 of the flags hold the I/O priority hint plus one (0 when it could not be read, then 1 very low to 3 normal, 4 high, 5 critical);
/// bits 8 to 11 hold the memory priority plus one (0 when it could not be read). Both are refreshed every few collections.
constexpr std::uint32_t processIoPriorityShift = 4, processIoPriorityBits = 7u << processIoPriorityShift;
constexpr std::uint32_t processMemoryPriorityShift = 8, processMemoryPriorityBits = 15u << processMemoryPriorityShift;
/// True when the flags use only the defined bits and the priority fields stay in their ranges.
constexpr bool processFlagsValid(std::uint32_t flags) noexcept
{
    return (flags & ~(processSuspended | processEfficiency | processIoPriorityBits | processMemoryPriorityBits)) == 0
        && ((flags & processIoPriorityBits) >> processIoPriorityShift) <= 5 && ((flags & processMemoryPriorityBits) >> processMemoryPriorityShift) <= 8;
}

/// Cumulative values from the block that Windows 11 24H2 and later append to each entry of the process list.
/// They carry a value only while state is valid: a missing or untrusted block is unavailable, never zero.
struct ProcessExtension {
    /// Bytes the process read from and wrote to storage devices, without pipes, network and other device I/O.
    std::uint64_t diskReadBytes{}, diskWriteBytes{};
    std::uint64_t contextSwitches{};
    /// Received and sent bytes together, as the kernel's energy accounting keeps them.
    std::uint64_t networkBytes{};
    std::uint64_t sequenceNumber{};
    SampleState state{SampleState::unavailable};
    bool valid() const noexcept { return state == SampleState::valid; }
    bool operator==(const ProcessExtension&) const = default;
};

struct ProcessRecord {
    ProcessIdentity identity;
    std::uint32_t parentPid{};
    std::wstring name;
    ProcessCounters counters;
    Metric<double> cpuPercent;
    Metric<double> readIoBytesPerSecond;
    Metric<double> writeIoBytesPerSecond;
    std::uint64_t created100ns{};
    std::uint32_t sessionId{};
    ProcessExtension extension;
    /// Rates of the extension counters; unavailable whenever the extension is.
    Metric<double> diskReadBytesPerSecond{0, SampleState::unavailable, MetricSource::processExtension};
    Metric<double> diskWriteBytesPerSecond{0, SampleState::unavailable, MetricSource::processExtension};
    Metric<double> networkBytesPerSecond{0, SampleState::unavailable, MetricSource::processExtension};
    Metric<double> contextSwitchesPerSecond{0, SampleState::unavailable, MetricSource::processExtension};
};

struct SystemMemory {
    std::uint64_t physicalBytes{};
    std::uint64_t availableBytes{};
    std::uint64_t committedBytes{};
    std::uint64_t commitLimitBytes{};
    std::uint64_t systemCacheBytes{};
    std::uint64_t pagedPoolBytes{};
    std::uint64_t nonpagedPoolBytes{};
    SampleState state{SampleState::unavailable};
    std::uint64_t pageFileBytes{}, pageFileUsedBytes{}, pageFilePeakBytes{};
    SampleState pageFileState{SampleState::unavailable};
    std::uint64_t installedBytes{};
    /// Physical page lists of the memory composition; the rest of physical memory is in use.
    std::uint64_t modifiedBytes{}, standbyBytes{}, freeBytes{};
    SampleState listState{SampleState::unavailable};
    /// Working set of the Memory Compression process, which holds the compressed pages.
    std::uint64_t compressedBytes{};
    SampleState compressedState{SampleState::unavailable};
};

struct LogicalProcessor {
    std::uint16_t group{}, index{};
    std::uint64_t kernel100ns{}, user100ns{}, idle100ns{};
    Metric<double> cpuPercent{0, SampleState::first, MetricSource::processorTime};
    /// EfficiencyClass of the core this processor belongs to; higher is faster. Meaningful only when efficiencyKnown.
    std::uint8_t efficiencyClass{};
    bool efficiencyKnown{};
};

struct ProcessSnapshot {
    BootIdentity boot;
    std::uint64_t bootTime{};
    std::vector<HardwareFact> memoryFacts, cpuFacts, boardFacts;
    std::chrono::steady_clock::time_point measuredAt;
    std::chrono::system_clock::time_point wallTime;
    std::chrono::nanoseconds collectionTime{};
    std::chrono::nanoseconds queryTime{}, parseTime{}, systemTime{};
    std::uint32_t logicalProcessors{};
    std::wstring cpuModel;
    std::vector<LogicalProcessor> processors;
    std::uint64_t systemKernel100ns{};
    std::uint64_t systemUser100ns{};
    std::uint64_t systemIdle100ns{};
    SampleState processorState{SampleState::unavailable};
    Metric<double> systemCpuPercent{0, SampleState::first, MetricSource::processorTime};
    /// Share of all processor time spent in kernel mode, as Task Manager's kernel times show it.
    Metric<double> systemKernelPercent{0, SampleState::first, MetricSource::processorTime};
    SystemMemory memory;
    std::vector<ProcessRecord> processes;
    ProcessMeasurements measurements;
};

}
