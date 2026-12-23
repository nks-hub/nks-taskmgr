#include <phnt_windows.h>
#include <phnt.h>
#include <psapi.h>
#include "process_collector.hpp"
#include "process_parser.hpp"
#include "process_query.h"
#include "processor_query.hpp"
#include "memory_query.hpp"
#include "boot_identity.hpp"

#include <algorithm>
#include <stdexcept>
#include <vector>
#include <intrin.h>
#include <array>
#include <cstring>
#include <limits>
#include <map>

namespace nks {
namespace {

// How long a sample waits for the speed of the processor before it shows the last one. The first sample has none to
// show and waits longer, once.
constexpr std::chrono::milliseconds speedWait{15}, firstSpeedWait{200};

LONG NTAPI queryProcesses(ULONG informationClass, void* buffer, ULONG size, ULONG* returned)
{
    return NtQuerySystemInformation(static_cast<SYSTEM_INFORMATION_CLASS>(informationClass), buffer, size, returned);
}

LONG NTAPI queryGroup(USHORT group, void* buffer, ULONG size, ULONG* returned)
{
    return NtQuerySystemInformationEx(SystemProcessorPerformanceInformation, &group, sizeof(group), buffer, size, returned);
}

bool unsupportedProcessQuery(LONG status)
{
    return status == STATUS_INVALID_INFO_CLASS || status == STATUS_NOT_IMPLEMENTED || status == STATUS_NOT_SUPPORTED;
}

void requireProcessQuery(LONG status, const char* stage, ULONG remaining)
{
    if (!NT_SUCCESS(status))
        throw std::runtime_error("NtQuerySystemInformation process query failed: " + std::to_string(static_cast<unsigned long>(status))
            + "; stage=" + stage + "; remaining=" + std::to_string(remaining));
}

std::wstring processorName()
{
    int registers[4]{};
    __cpuid(registers, static_cast<int>(0x80000000));
    if (static_cast<unsigned>(registers[0]) < 0x80000004) return L"Procesor";
    std::array<char, 49> name{};
    for (unsigned i = 0; i < 3; ++i) {
        __cpuid(registers, static_cast<int>(0x80000002 + i));
        std::memcpy(name.data() + i * 16, registers, 16);
    }
    const std::string text(name.data());
    return {text.begin(), text.end()};
}

BOOL CALLBACK pageFiles(void* context, PENUM_PAGE_FILE_INFORMATION info, LPCWSTR)
{
    auto& memory = *static_cast<SystemMemory*>(context);
    SYSTEM_INFO system{}; GetSystemInfo(&system);
    const auto page = static_cast<std::uint64_t>(system.dwPageSize);
    memory.pageFileBytes += info->TotalSize * page;
    memory.pageFileUsedBytes += info->TotalInUse * page;
    memory.pageFilePeakBytes += info->PeakUsage * page;
    return TRUE;
}

/// The I/O priority hint and the memory priority of a process as the flag bits of ProcessCounters; a value that cannot be read stays zero.
std::uint32_t readPriorityBits(HANDLE process)
{
    std::uint32_t bits = 0;
    ULONG hint = 0, size = 0;
    if (NT_SUCCESS(NtQueryInformationProcess(process, ProcessIoPriority, &hint, sizeof(hint), &size)) && size == sizeof(hint) && hint <= IoPriorityCritical)
        bits |= (hint + 1) << processIoPriorityShift;
    MEMORY_PRIORITY_INFORMATION memory{};
    if (GetProcessInformation(process, ProcessMemoryPriority, &memory, sizeof(memory)) && memory.MemoryPriority <= 7)
        bits |= (memory.MemoryPriority + 1) << processMemoryPriorityShift;
    return bits;
}

HANDLE openVerified(const ProcessRecord& process)
{
    const HANDLE handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, process.identity.pid);
    if (!handle) return nullptr;
    FILETIME created{}, exited{}, kernel{}, user{};
    if (GetProcessTimes(handle, &created, &exited, &kernel, &user)
        && (static_cast<std::uint64_t>(created.dwHighDateTime) << 32 | created.dwLowDateTime) == process.created100ns)
        return handle;
    CloseHandle(handle);
    return nullptr;
}

}

ProcessCollector::ProcessCollector(ProcessIdentityPreference preference)
    : speedFacts([this] { if (!speed) speed = std::make_unique<ProcessorSpeed>(); return speed->collect(); }, std::chrono::seconds(1))
{
    boot = queryBootIdentity(queryProcesses);
    sequenceChecked = preference == ProcessIdentityPreference::creationTime || boot.state != SampleState::valid || boot.id.empty();
    SYSTEM_TIMEOFDAY_INFORMATION time{};
    const auto status = NtQuerySystemInformation(SystemTimeOfDayInformation, &time, sizeof(time), nullptr);
    if (NT_SUCCESS(status) && time.BootTime.QuadPart > 0) bootTime = static_cast<std::uint64_t>(time.BootTime.QuadPart);
    RTL_OSVERSIONINFOW version{sizeof(version)};
    if (NT_SUCCESS(RtlGetVersion(&version))) extensionBuild = version.dwBuildNumber;
}

ProcessCollector::~ProcessCollector()
{
    NksFreeProcessBuffer(buffer); NksFreeProcessBuffer(basicBuffer);
    for (const auto& entry : efficiencyHandles) if (entry.second.handle) CloseHandle(entry.second.handle);
}

/// Task Manager marks processes whose execution speed Windows throttles (EcoQoS); the creation time guards against a reused PID.
void ProcessCollector::markEfficiency(std::vector<ProcessRecord>& processes)
{
    std::map<std::pair<std::uint32_t, std::uint64_t>, HeldProcess> current;
    for (auto& process : processes) {
        if (process.identity.pid <= 4 || !process.created100ns) continue;
        const auto key = std::make_pair(process.identity.pid, process.created100ns);
        HeldProcess held;
        if (const auto known = efficiencyHandles.find(key); known != efficiencyHandles.end()) {
            held = known->second;
            efficiencyHandles.erase(known);
        }
        else held.handle = openVerified(process);
        const HANDLE handle = held.handle;
        // The I/O and memory priority change rarely, so they are read on first sight and then every fifth to seventh collection.
        if (handle && held.countdown == 0) { held.priorityBits = readPriorityBits(handle); held.countdown = 4 + process.identity.pid % 3; }
        else if (held.countdown) --held.countdown;
        // A failed open is retried on the next collection: it can be transient for a process caught while starting.
        if (handle) current.emplace(key, held);
        process.counters.flags |= held.priorityBits;
        PROCESS_POWER_THROTTLING_STATE throttling{PROCESS_POWER_THROTTLING_CURRENT_VERSION, 0, 0};
        if (handle && GetProcessInformation(handle, ProcessPowerThrottling, &throttling, sizeof(throttling))
            && (throttling.ControlMask & throttling.StateMask & PROCESS_POWER_THROTTLING_EXECUTION_SPEED))
            process.counters.flags |= processEfficiency;
    }
    // What is left belongs to processes that have ended.
    for (const auto& entry : efficiencyHandles) if (entry.second.handle) endedProcesses.add(entry.second.handle);
    efficiencyHandles = std::move(current);
}

std::vector<ProcessRecord> ProcessCollector::collectProcesses(std::chrono::steady_clock::time_point& measuredAt,
    std::chrono::system_clock::time_point& wallTime)
{
    NksProcessQueryBudget budget{NKS_PROCESS_QUERY_ATTEMPTS, capacity + basicCapacity};
    std::vector<BasicProcessIdentity> before;
    if (!sequenceChecked || sequenceEnabled) {
        ULONG used = 0;
        const auto status = NksQueryProcessBufferBudgeted(queryProcesses, SystemBasicProcessInformation,
            &basicBuffer, &basicCapacity, &used, &budget);
        if (!sequenceChecked && unsupportedProcessQuery(status)) {
            sequenceChecked = true; sequenceEnabled = false;
            NksFreeProcessBuffer(basicBuffer); basicBuffer = nullptr;
            budget.allocated_bytes -= basicCapacity; basicCapacity = 0;
        }
        else {
            requireProcessQuery(status, "identity before", budget.remaining_attempts);
            before = parseBasicProcesses({static_cast<const std::byte*>(basicBuffer), used});
            sequenceChecked = sequenceEnabled = true;
        }
    }
    ULONG used = 0;
    const auto processStatus = NksQueryProcessBufferBudgeted(queryProcesses, SystemProcessInformation, &buffer, &capacity, &used, &budget);
    requireProcessQuery(processStatus, "process counters", budget.remaining_attempts);
    measuredAt = std::chrono::steady_clock::now();
    wallTime = std::chrono::system_clock::now();
    auto processes = parseProcesses({static_cast<const std::byte*>(buffer), used}, boot.id, extensionBuild);
    if (!extensionChecked) {
        // One comparison with a value the kernel reports another way decides for the whole life of this collector.
        extensionChecked = true;
        ULONGLONG own = 0; ULONG ownSize = 0;
        if (!NT_SUCCESS(NtQueryInformationProcess(GetCurrentProcess(), ProcessSequenceNumber, &own, sizeof(own), &ownSize))
            || ownSize != sizeof(own)) own = 0;
        if (!processExtensionTrusted(processes, GetCurrentProcessId(), own)) {
            extensionBuild = 0;
            discardProcessExtensions(processes);
        }
    }
    // The handle queries run after the identity reads so they do not widen the window between them.
    if (!sequenceEnabled) { markEfficiency(processes); return processes; }
    const auto afterStatus = NksQueryProcessBufferBudgeted(queryProcesses, SystemBasicProcessInformation,
        &basicBuffer, &basicCapacity, &used, &budget);
    requireProcessQuery(afterStatus, "identity after", budget.remaining_attempts);
    const auto after = parseBasicProcesses({static_cast<const std::byte*>(basicBuffer), used});
    if (!applySequenceIdentities(processes, before, after))
        throw std::runtime_error("Invalid process identity snapshot");
    markEfficiency(processes);
    return processes;
}

ProcessSnapshot ProcessCollector::collect(bool includeProcesses)
{
    const auto began = std::chrono::steady_clock::now();
    ProcessSnapshot result;
    result.boot = boot;
    result.bootTime = bootTime;
    if (includeProcesses) result.processes = collectProcesses(result.measuredAt, result.wallTime);
    else { result.measuredAt = std::chrono::steady_clock::now(); result.wallTime = std::chrono::system_clock::now(); }
    result.measurements.processCpu = measurementMetadata(MeasurementUnit::percent, MeasurementNormalization::wholeMachine,
        MeasurementBasis::elapsedDelta, measurementTime(result.measuredAt));
    result.measurements.processIo = measurementMetadata(MeasurementUnit::bytesPerSecond, MeasurementNormalization::none,
        MeasurementBasis::elapsedDelta, measurementTime(result.measuredAt));
    result.measurements.processMemory = measurementMetadata(MeasurementUnit::bytes, MeasurementNormalization::none,
        MeasurementBasis::gauge, measurementTime(result.measuredAt));
    const auto parsedAt = std::chrono::steady_clock::now();
    static const auto memoryFacts = memoryHardware(), cpuFacts = processorHardware(), boardFacts = boardHardware();
    result.memoryFacts = memoryFacts; result.boardFacts = boardFacts;
    // The first sample has no speed to show instead; later ones show the last one when the source is late.
    if (const auto speedAnswer = speedFacts.soon(std::exchange(speedShown, true) ? speedWait : firstSpeedWait)) result.cpuFacts = *speedAnswer;
    result.cpuFacts.insert(result.cpuFacts.end(), cpuFacts.begin(), cpuFacts.end());
    result.logicalProcessors = GetActiveProcessorCount(ALL_PROCESSOR_GROUPS);
    result.measurements.processCpu.normalizationDivisor = result.logicalProcessors;
    static const auto model = processorName();
    result.cpuModel = model;
    if (!result.logicalProcessors)
        throw std::runtime_error("No active logical processors");
    result.queryTime = result.measuredAt - began;
    result.parseTime = parsedAt - result.measuredAt;

    std::vector<ProcessorGroup> groups;
    const auto groupCount = GetActiveProcessorGroupCount();
    for (USHORT number = 0; number < groupCount; ++number)
        groups.push_back({number, GetActiveProcessorCount(number)});
    const auto times = queryProcessorTimes(groups, queryGroup);
    const auto processorObserved = measurementTime(std::chrono::steady_clock::now());
    result.measurements.systemCpu = measurementMetadata(MeasurementUnit::percent, MeasurementNormalization::wholeMachine,
        MeasurementBasis::counterRatio, processorObserved);
    result.measurements.logicalCpu = measurementMetadata(MeasurementUnit::percent, MeasurementNormalization::logicalProcessor,
        MeasurementBasis::counterRatio, processorObserved);
    result.processorState = times.state;
    result.systemIdle100ns = times.idle100ns;
    result.systemKernel100ns = times.kernel100ns;
    result.systemUser100ns = times.user100ns;
    result.processors = times.processors;
    static const auto cores = queryCoreEfficiency();
    applyCoreEfficiency(result.processors, cores);

    result.memory = querySystemMemory(queryProcesses);
    result.measurements.systemMemory = measurementMetadata(MeasurementUnit::bytes, MeasurementNormalization::none,
        MeasurementBasis::gauge, measurementTime(std::chrono::steady_clock::now()));
    if (EnumPageFilesW(pageFiles, &result.memory)) result.memory.pageFileState = SampleState::valid;
    if (includeProcesses) {
        // The store is a minimal process under System; without it (compression turned off) nothing is compressed.
        const auto store = std::find_if(result.processes.begin(), result.processes.end(), [](const ProcessRecord& item) {
            return item.parentPid == 4 && item.name == L"Memory Compression";
        });
        result.memory.compressedBytes = store == result.processes.end() ? 0 : store->counters.workingSetBytes;
        result.memory.compressedState = SampleState::valid;
    }
    static const auto installed = [] { ULONGLONG kilobytes = 0; GetPhysicallyInstalledSystemMemory(&kilobytes); return kilobytes * 1024; }();
    result.memory.installedBytes = installed;
    result.collectionTime = std::chrono::steady_clock::now() - began;
    result.systemTime = std::chrono::steady_clock::now() - parsedAt;
    return result;
}

}
