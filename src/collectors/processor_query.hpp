#pragma once

#include "core/process.hpp"
#include <span>
#include <windows.h>

namespace nks {

struct ProcessorGroup {
    USHORT number{};
    ULONG activeProcessors{};
};

struct ProcessorTimes {
    std::uint64_t kernel100ns{};
    std::uint64_t user100ns{};
    std::uint64_t idle100ns{};
    SampleState state{SampleState::unavailable};
    std::vector<LogicalProcessor> processors;
};

using ProcessorGroupQuery = LONG (NTAPI*)(USHORT, void*, ULONG, ULONG*);
ProcessorTimes queryProcessorTimes(std::span<const ProcessorGroup> groups, ProcessorGroupQuery query);

/// The processors of one core and its EfficiencyClass: processors are the bits of mask in processor group group.
struct CoreEfficiency {
    std::uint16_t group{};
    std::uint64_t mask{};
    std::uint8_t efficiencyClass{};
};

/// Reads the processor core records of a GetLogicalProcessorInformationEx(RelationAll) buffer. A record that does not fit
/// the buffer, or a buffer whose records do not add up to its size, gives an empty list: the kind of a core is then unknown.
std::vector<CoreEfficiency> parseCoreEfficiency(std::span<const std::byte> buffer);
std::vector<CoreEfficiency> queryCoreEfficiency();
/// Sets the efficiency class of each processor that belongs to a listed core; the others stay unknown.
void applyCoreEfficiency(std::span<LogicalProcessor> processors, std::span<const CoreEfficiency> cores);
/// True when the known processors fall into more than one efficiency class, that is a performance/efficiency hybrid.
bool hasEfficiencyClasses(std::span<const LogicalProcessor> processors) noexcept;

/// "Rychlost" and "Základní rychlost" in whole MHz; the current speed is the nominal frequency scaled by
/// the processor performance percentage (above 100 % in turbo), as Windows Task Manager reports it.
std::vector<HardwareFact> processorSpeedFacts(double nominalMhz, double performancePercent);

/// Reads the _Total Processor Information frequency counters; the first call after construction has no rate yet.
class ProcessorSpeed {
public:
    ProcessorSpeed();
    ~ProcessorSpeed();
    ProcessorSpeed(const ProcessorSpeed&) = delete;
    ProcessorSpeed& operator=(const ProcessorSpeed&) = delete;
    std::vector<HardwareFact> collect();
private:
    void* query{};
    void* performance{};
    void* nominal{};
    std::vector<HardwareFact> last;
};

}
