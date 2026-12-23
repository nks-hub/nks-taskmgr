#pragma once

#include "core/process.hpp"
#include "process_identity.hpp"
#include "processor_query.hpp"
#include "background.hpp"
#include <windows.h>
#include <map>
#include <memory>
#include <utility>

namespace nks {

class ProcessCollector {
public:
    explicit ProcessCollector(ProcessIdentityPreference preference = ProcessIdentityPreference::creationTime);
    ~ProcessCollector();
    ProcessCollector(const ProcessCollector&) = delete;
    ProcessCollector& operator=(const ProcessCollector&) = delete;
    /// Without processes only processor times and memory are read; the snapshot's process list stays empty.
    ProcessSnapshot collect(bool includeProcesses = true);

private:
    // The frequency counters come through PDH. Loading its counter names takes seconds on a busy machine and each read
    // can wait as well, so they are read aside and the processor times of a sample never wait for them.
    // Only the thread behind speedFacts touches speed.
    std::unique_ptr<ProcessorSpeed> speed;
    Refreshed<std::vector<HardwareFact>> speedFacts;
    bool speedShown{};
    void* buffer{};
    ULONG capacity{};
    void* basicBuffer{};
    ULONG basicCapacity{};
    bool sequenceChecked{}, sequenceEnabled{};
    /// Build number handed to the parser; zero once the extension block failed its check, which then holds for this collector.
    std::uint32_t extensionBuild{};
    bool extensionChecked{};
    std::uint64_t bootTime{};
    BootIdentity boot;
    /// A query handle kept per process generation, with the priority flag bits last read through it and the collections until the next read.
    struct HeldProcess { HANDLE handle{}; std::uint32_t priorityBits{}, countdown{}; };
    std::map<std::pair<std::uint32_t, std::uint64_t>, HeldProcess> efficiencyHandles;
    DeferredClose endedProcesses;
    void markEfficiency(std::vector<ProcessRecord>& processes);
    std::vector<ProcessRecord> collectProcesses(std::chrono::steady_clock::time_point& measuredAt,
        std::chrono::system_clock::time_point& wallTime);
};

}
