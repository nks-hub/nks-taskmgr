#pragma once

#include "core/process.hpp"
#include "process_identity.hpp"
#include "processor_query.hpp"
#include <windows.h>
#include <map>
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
    ProcessorSpeed speed;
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
    std::map<std::pair<std::uint32_t, std::uint64_t>, HANDLE> efficiencyHandles;
    void markEfficiency(std::vector<ProcessRecord>& processes);
    std::vector<ProcessRecord> collectProcesses(std::chrono::steady_clock::time_point& measuredAt,
        std::chrono::system_clock::time_point& wallTime);
};

}
