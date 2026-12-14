#include "monitor_api.h"
#include "measurement_api.h"
#include "process_changes_api.h"
#include "core/process_delta.hpp"
#include "monitor_handle.hpp"
#include "collectors/process_identity.hpp"
#include "collectors/session_query.hpp"
#include <cstring>
#include <limits>
#include <mutex>
#include <stdexcept>

struct NksFrame {
    std::atomic<uint32_t> references{1};
    std::shared_ptr<const nks::ProcessSnapshot> processSnapshot;
    std::shared_ptr<const nks::ResourceSnapshot> resourceSnapshot;
    std::wstring processError, resourceError;
    std::vector<NksProcess> processes;
    std::vector<NksProcessCreation> processCreation;
    std::vector<NksProcessExtra> processExtra;
    std::vector<NksProcessExtension> processExtensions;
    std::vector<NksProcessor> processors;
    std::vector<NksResource> resources;
    std::vector<NksGpu> gpus;
    std::vector<std::vector<NksGpuEngine>> gpuEngines;
    std::vector<NksHardwareFact> hardware;
    std::vector<NksGpuSensors> gpuSensors;
    std::vector<NksBattery> batteries;
    std::vector<uint16_t> processorEfficiency;
    NksSensorData sensorData{};
    std::vector<NksNetworkTransfer> networkTransfers;
    NksProcessMeasurements processMeasurements{};
    std::vector<NksResourceMeasurements> resourceMeasurements;
    std::vector<NksProcessChange> processChanges;
    std::uint64_t processRevision{}, processBaseRevision{}, processDropped{};
    std::uint32_t processChangeFlags{};
    NksFrameView view{};
    std::once_flag sessionsBuilt;
    std::vector<nks::SessionRecord> sessionRecords;
    std::vector<NksSession> sessions;
    std::vector<uint32_t> processSessions;
    NksSessionData sessionData{};
    void build();
    void buildSessions();
};

namespace {
template<class Action>
NksResult invoke(Action&& action) noexcept
{
    // Exceptions must not cross the C ABI.
    try { return action(); }
    catch (const std::invalid_argument&) { return NKS_INVALID_ARGUMENT; }
    catch (const std::bad_alloc&) { return NKS_OUT_OF_MEMORY; }
    catch (...) { return NKS_FAILED; }
}

uint32_t count(std::size_t size)
{
    if (size > std::numeric_limits<uint32_t>::max()) throw std::length_error("Snapshot count exceeds the ABI limit");
    return static_cast<uint32_t>(size);
}

NksString16 string(const std::wstring& value) { return {value.data(), count(value.size()), 0}; }
NksMetric metric(nks::Metric<double> value) { return {value.value, static_cast<uint32_t>(value.state), static_cast<uint32_t>(value.source)}; }
int64_t nanos(std::chrono::steady_clock::time_point value) { return std::chrono::duration_cast<std::chrono::nanoseconds>(value.time_since_epoch()).count(); }
NksMeasurementMetadata measurement(const nks::MeasurementMetadata& value)
{
    return {static_cast<uint8_t>(value.unit), static_cast<uint8_t>(value.normalization), static_cast<uint8_t>(value.basis),
        static_cast<uint8_t>(value.intervalState), value.normalizationDivisor, value.observedAtNs, value.intervalNs, value.cadenceNs};
}
}

static_assert(sizeof(wchar_t) == 2 && sizeof(void*) == 8);
static_assert(sizeof(NksString16) == 16 && sizeof(NksMetric) == 16);
static_assert(sizeof(NksProcess) == 152 && sizeof(NksProcessor) == 48);
static_assert(sizeof(NksMemory) == 136 && sizeof(NksProcessData) == 248);
static_assert(sizeof(NksResource) == 128 && sizeof(NksResourceData) == 32 && sizeof(NksFrameView) == 328);
static_assert(sizeof(NksGpuEngine) == 48 && sizeof(NksGpu) == 56 && sizeof(NksGpuData) == 16);
static_assert(sizeof(NksHardwareFact) == 48 && sizeof(NksHardwareData) == 16);
static_assert(sizeof(NksGpuSensors) == 96 && sizeof(NksBattery) == 104 && sizeof(NksSensorData) == 64);
static_assert(static_cast<unsigned>(nks::ResourceKind::battery) == NKS_RESOURCE_BATTERY && static_cast<unsigned>(nks::MetricSource::battery) == NKS_SOURCE_BATTERY);
static_assert(static_cast<unsigned>(nks::MeasurementUnit::watts) == NKS_UNIT_WATTS);
static_assert(static_cast<unsigned>(nks::BatteryState::notCharging) == NKS_BATTERY_NOT_CHARGING);
static_assert(sizeof(NksNetworkTransfer) == 56 && sizeof(NksNetworkTransferData) == 16);
static_assert(sizeof(NksSessionSum) == 16 && sizeof(NksSession) == 152 && sizeof(NksSessionData) == 32);
static_assert(static_cast<unsigned>(nks::SessionState::init) == NKS_SESSION_INIT && static_cast<unsigned>(nks::SessionState::unknown) == NKS_SESSION_UNKNOWN);
static_assert(static_cast<unsigned>(nks::SessionProtocol::rdp) == NKS_SESSION_RDP && static_cast<unsigned>(nks::SessionProtocol::unknown) == NKS_SESSION_PROTOCOL_UNKNOWN);
static_assert(sizeof(NksProcessCreation) == 32 && sizeof(NksProcessCreationData) == 16 && sizeof(NksProcessIdentityData) == 40);
static_assert(sizeof(NksProcessExtra) == 88 && sizeof(NksProcessExtraData) == 24 && sizeof(NksProcessExtension) == 112);
static_assert(offsetof(NksProcessExtraData, extensions) == NKS_PROCESS_EXTRA_DATA_SIZE_V1);
static_assert(sizeof(NksMeasurementMetadata) == 32 && offsetof(NksMeasurementMetadata, observed_at_ns) == 8);
static_assert(sizeof(NksProcessChange) == 24 && sizeof(NksProcessChangesData) == 40 && sizeof(NksProcessLossData) == 8);
static_assert(sizeof(NksProcessMeasurements) == 192 && sizeof(NksResourceMeasurements) == 240 && sizeof(NksMeasurementData) == 216);
static_assert(static_cast<unsigned>(nks::MeasurementUnit::operationsPerSecond) == NKS_UNIT_OPERATIONS_PER_SECOND);
static_assert(static_cast<unsigned>(nks::MeasurementNormalization::deviceActiveTime) == NKS_NORMALIZATION_DEVICE_ACTIVE_TIME);
static_assert(static_cast<unsigned>(nks::MeasurementBasis::providerDefined) == NKS_BASIS_PROVIDER_DEFINED);
static_assert(static_cast<unsigned>(nks::MeasurementIntervalState::unavailable) == NKS_INTERVAL_UNAVAILABLE);
static_assert(static_cast<unsigned>(nks::SampleState::valid) == NKS_SAMPLE_VALID && static_cast<unsigned>(nks::SampleState::gap) == NKS_SAMPLE_GAP);
static_assert(static_cast<unsigned>(nks::GenerationKind::creationTime) == NKS_GENERATION_CREATION_TIME && static_cast<unsigned>(nks::GenerationKind::sequenceNumber) == NKS_GENERATION_SEQUENCE_NUMBER);
static_assert(static_cast<unsigned>(nks::ResourceKind::cpu) == NKS_RESOURCE_CPU && static_cast<unsigned>(nks::ResourceKind::network) == NKS_RESOURCE_NETWORK);
static_assert(static_cast<unsigned>(nks::MetricSource::nativeProcess) == NKS_SOURCE_NATIVE_PROCESS && static_cast<unsigned>(nks::MetricSource::dxgi) == NKS_SOURCE_DXGI);
static_assert(static_cast<unsigned>(nks::MetricSource::processExtension) == NKS_SOURCE_PROCESS_EXTENSION);

void NksFrame::build()
{
    const auto facts = [&](const std::wstring& id, const std::vector<nks::HardwareFact>& values) {
        for (const auto& fact : values) hardware.push_back({string(id), string(fact.name), string(fact.value)});
    };
    static const std::wstring memoryId = L"memory", cpuId = L"cpu", boardId = L"board", upsId = L"ups", cpuSensorsId = L"cpu-sensors";
    view.abi_version = NKS_MONITOR_ABI_VERSION;
    view.read_at_ns = nks_monotonic_now_ns();
    view.process_error = string(processError);
    view.resource_error = string(resourceError);
    view.processes.processor_state = NKS_SAMPLE_UNAVAILABLE;
    view.processes.cpu_percent = {0, NKS_SAMPLE_UNAVAILABLE, NKS_SOURCE_PROCESSOR_TIME};
    sensorData.cpu_power_watts = {0, NKS_SAMPLE_UNAVAILABLE, NKS_SOURCE_PERFORMANCE_COUNTER};
    view.processes.memory.state = view.processes.memory.page_file_state = view.processes.memory.list_state
        = view.processes.memory.compressed_state = NKS_SAMPLE_UNAVAILABLE;
    if (processSnapshot) {
        const auto& source = *processSnapshot;
        const auto& measured = source.measurements;
        processMeasurements = {measurement(measured.processCpu), measurement(measured.processIo), measurement(measured.processMemory),
            measurement(measured.systemCpu), measurement(measured.logicalCpu), measurement(measured.systemMemory)};
        facts(memoryId, source.memoryFacts); facts(cpuId, source.cpuFacts); facts(boardId, source.boardFacts);
        processes.reserve(source.processes.size());
        processCreation.reserve(source.processes.size());
        processExtra.reserve(source.processes.size());
        processExtensions.reserve(source.processes.size());
        for (const auto& item : source.processes) {
            const auto& c = item.counters;
            processes.push_back({source.bootTime, item.identity.pid, item.parentPid, item.identity.generation,
                static_cast<uint32_t>(item.identity.generationKind), c.threads, c.handles, c.flags,
                c.workingSetBytes, c.privateBytes, c.kernel100ns, c.user100ns, c.readIoBytes, c.writeIoBytes,
                metric(item.cpuPercent), metric(item.readIoBytesPerSecond), metric(item.writeIoBytesPerSecond), string(item.name)});
            processCreation.push_back({item.identity.pid, static_cast<uint32_t>(item.identity.generationKind), item.identity.generation,
                item.created100ns, static_cast<uint32_t>(item.created100ns ? NKS_SAMPLE_VALID : NKS_SAMPLE_UNAVAILABLE), 0});
            processExtra.push_back({item.identity.pid, static_cast<uint32_t>(item.identity.generationKind), item.identity.generation,
                c.privateWorkingSetBytes, c.peakWorkingSetBytes, c.pagedPoolBytes, c.nonpagedPoolBytes, c.readOperations,
                c.writeOperations, c.otherOperations, c.pageFaults, item.sessionId, c.basePriority, 0});
            const auto& e = item.extension;
            processExtensions.push_back({e.diskReadBytes, e.diskWriteBytes, e.contextSwitches, e.networkBytes, e.sequenceNumber,
                metric(item.diskReadBytesPerSecond), metric(item.diskWriteBytesPerSecond), metric(item.networkBytesPerSecond),
                metric(item.contextSwitchesPerSecond), static_cast<uint32_t>(e.state), 0});
        }
        processors.reserve(source.processors.size());
        processorEfficiency.reserve(source.processors.size());
        for (const auto& item : source.processors) {
            processors.push_back({item.group, item.index, item.kernel100ns, item.user100ns, item.idle100ns, metric(item.cpuPercent)});
            processorEfficiency.push_back(item.efficiencyKnown ? item.efficiencyClass : NKS_PROCESSOR_EFFICIENCY_UNKNOWN);
        }
        sensorData.processor_efficiency = processorEfficiency.data(); sensorData.processor_count = count(processorEfficiency.size());
        const auto& m = source.memory;
        view.processes = {nanos(source.measuredAt), std::chrono::duration_cast<std::chrono::nanoseconds>(source.wallTime.time_since_epoch()).count(),
            source.collectionTime.count(), source.queryTime.count(), source.parseTime.count(), source.systemTime.count(),
            source.logicalProcessors, static_cast<uint32_t>(source.processorState), metric(source.systemCpuPercent), string(source.cpuModel),
            {m.physicalBytes, m.availableBytes, m.committedBytes, m.commitLimitBytes, m.systemCacheBytes, m.pagedPoolBytes, m.nonpagedPoolBytes,
             m.pageFileBytes, m.pageFileUsedBytes, m.pageFilePeakBytes, m.installedBytes, static_cast<uint32_t>(m.state), static_cast<uint32_t>(m.pageFileState),
             m.modifiedBytes, m.standbyBytes, m.freeBytes, m.compressedBytes, static_cast<uint32_t>(m.listState), static_cast<uint32_t>(m.compressedState)},
            processes.data(), count(processes.size()), count(processors.size()), processors.data()};
    }
    if (resourceSnapshot) {
        const auto& source = *resourceSnapshot;
        resourceMeasurements.reserve(source.devices.size());
        for (const auto& item : source.devices) {
            const auto& measured = item.measurements;
            resourceMeasurements.push_back({string(item.id), measurement(measured.primary), measurement(measured.secondary), measurement(measured.tertiary),
                measurement(measured.temperature), measurement(measured.capacity), measurement(measured.sharedCapacity), measurement(measured.engineUtilization)});
        }
        facts(upsId, source.upsFacts);
        facts(cpuSensorsId, source.cpuSensorFacts);
        sensorData.cpu_power_watts = metric(source.cpuPower);
        resources.reserve(source.devices.size());
        gpuEngines.reserve(source.devices.size());
        for (const auto& item : source.devices) {
            facts(item.id, item.facts);
            resources.push_back({static_cast<uint32_t>(item.kind), 0, string(item.id), string(item.title), string(item.description), string(item.status),
                metric(item.primary), metric(item.secondary), metric(item.tertiary), item.capacity});
            if (item.kind == nks::ResourceKind::battery) {
                const auto& b = item.battery;
                batteries.push_back({string(item.id), static_cast<uint32_t>(b.state), (b.onLine ? NKS_BATTERY_ON_LINE : 0u) | (b.critical ? NKS_BATTERY_CRITICAL : 0u),
                    metric(b.remainingSeconds), metric(b.wearPercent), metric(b.cycleCount), metric(b.fullChargeWattHours), metric(b.designWattHours)});
            }
            if (item.kind == nks::ResourceKind::gpu) {
                const auto& r = item.gpuReadings;
                gpuSensors.push_back({string(item.id), metric(r.fanRpm), metric(r.fanPercent), metric(r.power), metric(r.engineClock), metric(r.memoryClock)});
                auto& engines = gpuEngines.emplace_back();
                for (const auto& engine : item.engines) engines.push_back({string(engine.id), string(engine.name), metric(engine.utilization)});
                gpus.push_back({string(item.id), item.sharedCapacity, metric(item.temperature), engines.data(), count(engines.size()), 0});
            }
            if (item.kind == nks::ResourceKind::network) {
                const auto& t = item.transfer;
                networkTransfers.push_back({string(item.id), t.receivedBytes, t.sentBytes, t.startedAtNs, t.startedAtUnixNs,
                    static_cast<uint32_t>(t.state), 0});
            }
        }
        sensorData.gpus = gpuSensors.data(); sensorData.gpu_count = count(gpuSensors.size());
        sensorData.batteries = batteries.data(); sensorData.battery_count = count(batteries.size());
        view.resources = {nanos(source.measuredAt), source.diskCountersAvailable ? 1u : 0u, source.gpuCountersAvailable ? 1u : 0u,
            resources.data(), count(resources.size()), (source.diskHealthRequested ? NKS_RESOURCE_DISK_HEALTH_REQUESTED : 0u)
                | (source.diskHealthFailed ? NKS_RESOURCE_DISK_HEALTH_FAILED : 0u)};
    }
}

void NksFrame::buildSessions()
{
    const auto& processRecords = processSnapshot->processes;
    nks::SampleState state{};
    sessionRecords = nks::cachedSessions(state);
    nks::aggregateSessions(sessionRecords, processRecords);
    const auto sum = [](const nks::SessionSum& value) { return NksSessionSum{value.value, value.known, value.overflow ? 1u : 0u}; };
    sessions.clear(); processSessions.clear();
    sessions.reserve(sessionRecords.size());
    for (const auto& item : sessionRecords)
        sessions.push_back({item.id, static_cast<uint32_t>(item.state), static_cast<uint32_t>(item.protocol), static_cast<uint32_t>(item.infoState),
            string(item.user), string(item.domain), string(item.station), string(item.client), item.processes, 0,
            sum(item.cpuPercent), sum(item.workingSetBytes), sum(item.privateBytes), sum(item.ioBytesPerSecond)});
    processSessions.reserve(processRecords.size());
    for (const auto& item : processRecords) processSessions.push_back(item.sessionId);
    sessionData = {sessions.data(), processSessions.data(), count(sessions.size()), count(processSessions.size()), static_cast<uint32_t>(state), 0};
}

NksResult __cdecl nks_monitor_create(uint32_t abiVersion, uint32_t interval, int32_t paused, NksMonitor** result) noexcept
{
    if (!result) return NKS_INVALID_ARGUMENT;
    *result = nullptr;
    if (abiVersion != NKS_MONITOR_ABI_VERSION) return NKS_ABI_MISMATCH;
    if (paused != 0 && paused != 1) return NKS_INVALID_ARGUMENT;
    return invoke([&] {
        auto instance = std::make_unique<NksMonitor>();
        instance->monitor.setInterval(interval);
        instance->monitor.setPaused(paused != 0);
        instance->monitor.start();
        *result = instance.release();
        return NKS_OK;
    });
}

void __cdecl nks_monitor_destroy(NksMonitor* monitor) noexcept { delete monitor; }

NksResult __cdecl nks_monitor_set_paused(NksMonitor* monitor, int32_t paused) noexcept
{
    if (!monitor || (paused != 0 && paused != 1)) return NKS_INVALID_ARGUMENT;
    monitor->monitor.setPaused(paused != 0);
    return NKS_OK;
}

NksResult __cdecl nks_monitor_set_interval(NksMonitor* monitor, uint32_t interval) noexcept
{
    if (!monitor) return NKS_INVALID_ARGUMENT;
    return invoke([&] { monitor->monitor.setInterval(interval); return NKS_OK; });
}

NksResult __cdecl nks_monitor_set_cpu_sensors(NksMonitor* monitor, uint32_t enabled) noexcept
{
    if (!monitor || enabled > 1) return NKS_INVALID_ARGUMENT;
    monitor->monitor.setCpuSensors(enabled != 0);
    return NKS_OK;
}

NksResult __cdecl nks_monitor_set_disk_health(NksMonitor* monitor, uint32_t flags) noexcept
{
    if (!monitor || (flags & ~(NKS_DISK_HEALTH_READ | NKS_DISK_HEALTH_UNVERIFIED_CONTROLLERS))) return NKS_INVALID_ARGUMENT;
    monitor->monitor.setDiskHealth((flags & NKS_DISK_HEALTH_READ) != 0, (flags & NKS_DISK_HEALTH_UNVERIFIED_CONTROLLERS) != 0);
    return NKS_OK;
}

NksResult __cdecl nks_monitor_set_background(NksMonitor* monitor, uint32_t background) noexcept
{
    if (!monitor || background > 1) return NKS_INVALID_ARGUMENT;
    try { monitor->monitor.setBackground(background != 0); } catch (...) { return NKS_FAILED; }
    return NKS_OK;
}

NksResult __cdecl nks_monitor_set_wake_event(NksMonitor* monitor, void* event) noexcept
{
    if (!monitor) return NKS_INVALID_ARGUMENT;
    monitor->monitor.setWakeEvent(event);
    return NKS_OK;
}

NksResult __cdecl nks_monitor_read(NksMonitor* monitor, NksFrame** result) noexcept
{
    if (!result) return NKS_INVALID_ARGUMENT;
    *result = nullptr;
    if (!monitor) return NKS_INVALID_ARGUMENT;
    return invoke([&] {
        std::lock_guard lock(monitor->readMutex);
        std::wstring pendingProcessError, pendingResourceError;
        std::uint64_t processDropped{};
        auto processSnapshot = monitor->monitor.takeProcesses(pendingProcessError, &processDropped);
        auto resourceSnapshot = monitor->monitor.takeResources(pendingResourceError);
        uint32_t flags = 0;
        if (processSnapshot) flags |= NKS_PROCESS_DATA;
        if (resourceSnapshot) flags |= NKS_RESOURCE_DATA;
        if (pendingProcessError != monitor->processError) flags |= NKS_PROCESS_ERROR_CHANGED;
        if (pendingResourceError != monitor->resourceError) flags |= NKS_RESOURCE_ERROR_CHANGED;
        if (!flags) return NKS_NO_DATA;
        auto frame = std::make_unique<NksFrame>();
        frame->processSnapshot = std::move(processSnapshot);
        frame->resourceSnapshot = std::move(resourceSnapshot);
        frame->processDropped = processDropped;
        frame->processError = std::move(pendingProcessError);
        frame->resourceError = std::move(pendingResourceError);
        frame->view.flags = flags;
        frame->build();
        if (frame->processSnapshot) {
            const auto changes = nks::processChanges(monitor->previousProcesses.get(), *frame->processSnapshot);
            frame->processBaseRevision = monitor->processRevision;
            frame->processRevision = monitor->processRevision + 1;
            frame->processChangeFlags = changes.reset ? NKS_PROCESS_CHANGES_RESET : 0;
            if (!frame->processRevision) { frame->processRevision = 1; frame->processChangeFlags |= NKS_PROCESS_CHANGES_RESET; }
            frame->processChanges.reserve(changes.entries.size());
            for (const auto& entry : changes.entries) frame->processChanges.push_back({static_cast<uint32_t>(entry.kind), entry.index,
                entry.pid, static_cast<uint32_t>(entry.generationKind), entry.generation});
        }
        auto processError = frame->processError, resourceError = frame->resourceError;
        monitor->processError.swap(processError);
        monitor->resourceError.swap(resourceError);
        if (frame->processSnapshot) {
            monitor->previousProcesses = frame->processSnapshot;
            monitor->processRevision = frame->processRevision;
        }
        *result = frame.release();
        return NKS_OK;
    });
}

NksResult __cdecl nks_frame_get_view(const NksFrame* frame, uint32_t size, NksFrameView* result) noexcept
{
    if (!frame || !result) return NKS_INVALID_ARGUMENT;
    if (size != sizeof(NksFrameView)) return NKS_ABI_MISMATCH;
    *result = frame->view;
    return NKS_OK;
}

NksResult __cdecl nks_frame_get_measurement_data(const NksFrame* frame, uint32_t size, NksMeasurementData* result) noexcept
{
    if (!frame || !result) return NKS_INVALID_ARGUMENT;
    if (size != sizeof(NksMeasurementData)) return NKS_ABI_MISMATCH;
    *result = {NKS_MEASUREMENT_ABI_VERSION, frame->view.flags & (NKS_PROCESS_DATA | NKS_RESOURCE_DATA), frame->processMeasurements,
        frame->resourceMeasurements.data(), count(frame->resourceMeasurements.size()), 0};
    return NKS_OK;
}

NksResult __cdecl nks_frame_get_process_changes(const NksFrame* frame, uint32_t size, NksProcessChangesData* result) noexcept
{
    if (!frame || !result) return NKS_INVALID_ARGUMENT;
    if (size != sizeof(NksProcessChangesData)) return NKS_ABI_MISMATCH;
    if (!frame->processSnapshot) return NKS_NO_DATA;
    *result = {NKS_PROCESS_CHANGES_ABI_VERSION, frame->processChangeFlags, frame->processRevision, frame->processBaseRevision,
        frame->processChanges.data(), count(frame->processChanges.size()), count(frame->processes.size())};
    return NKS_OK;
}

NksResult __cdecl nks_frame_get_process_loss_data(const NksFrame* frame, uint32_t size, NksProcessLossData* result) noexcept
{
    if (!frame || !result) return NKS_INVALID_ARGUMENT;
    if (size != sizeof(NksProcessLossData)) return NKS_ABI_MISMATCH;
    if (!frame->processSnapshot) return NKS_NO_DATA;
    *result = {frame->processDropped};
    return NKS_OK;
}

void __cdecl nks_frame_retain(NksFrame* frame) noexcept { if (frame) frame->references.fetch_add(1, std::memory_order_relaxed); }
NksResult __cdecl nks_frame_get_gpu_data(const NksFrame* frame, uint32_t size, NksGpuData* result) noexcept
{
    if (!frame || !result) return NKS_INVALID_ARGUMENT;
    if (size != sizeof(NksGpuData)) return NKS_ABI_MISMATCH;
    *result = {frame->gpus.data(), count(frame->gpus.size()), 0};
    return NKS_OK;
}
NksResult __cdecl nks_frame_get_sensor_data(const NksFrame* frame, uint32_t size, NksSensorData* result) noexcept
{
    if (!frame || !result) return NKS_INVALID_ARGUMENT;
    if (size != sizeof(NksSensorData)) return NKS_ABI_MISMATCH;
    *result = frame->sensorData;
    return NKS_OK;
}
NksResult __cdecl nks_frame_get_hardware_data(const NksFrame* frame, uint32_t size, NksHardwareData* result) noexcept
{
    if (!frame || !result) return NKS_INVALID_ARGUMENT;
    if (size != sizeof(NksHardwareData)) return NKS_ABI_MISMATCH;
    *result = {frame->hardware.data(), count(frame->hardware.size()), 0};
    return NKS_OK;
}
NksResult __cdecl nks_frame_get_network_transfer_data(const NksFrame* frame, uint32_t size, NksNetworkTransferData* result) noexcept
{
    if (!frame || !result) return NKS_INVALID_ARGUMENT;
    if (size != sizeof(NksNetworkTransferData)) return NKS_ABI_MISMATCH;
    *result = {frame->networkTransfers.data(), count(frame->networkTransfers.size()), 0};
    return frame->resourceSnapshot ? NKS_OK : NKS_NO_DATA;
}
NksResult __cdecl nks_frame_get_boot_data(const NksFrame* frame, uint32_t size, NksBootData* result) noexcept
{
    if (!frame || !result) return NKS_INVALID_ARGUMENT;
    if (size != sizeof(NksBootData)) return NKS_ABI_MISMATCH;
    *result = {0, 0, NKS_SAMPLE_UNAVAILABLE, 0};
    if (!frame->processSnapshot) return NKS_NO_DATA;
    const auto& boot = frame->processSnapshot->boot;
    *result = {boot.id.low, boot.id.high, static_cast<uint32_t>(boot.state), 0};
    return NKS_OK;
}
void __cdecl nks_frame_release(NksFrame* frame) noexcept
{
    if (frame && frame->references.fetch_sub(1, std::memory_order_acq_rel) == 1) delete frame;
}
NksResult __cdecl nks_frame_get_process_creation_data(const NksFrame* frame, uint32_t size, NksProcessCreationData* result) noexcept
{
    if (!frame || !result) return NKS_INVALID_ARGUMENT;
    if (size != sizeof(NksProcessCreationData)) return NKS_ABI_MISMATCH;
    *result = {frame->processCreation.data(), count(frame->processCreation.size()), 0};
    return frame->processSnapshot ? NKS_OK : NKS_NO_DATA;
}
NksResult __cdecl nks_frame_get_process_extra_data(const NksFrame* frame, uint32_t size, NksProcessExtraData* result) noexcept
{
    if (!frame || !result) return NKS_INVALID_ARGUMENT;
    if (size != NKS_PROCESS_EXTRA_DATA_SIZE_V1 && size != sizeof(NksProcessExtraData)) return NKS_ABI_MISMATCH;
    // An older caller's structure ends before the appended fields, so only the bytes it declared are written.
    const NksProcessExtraData data{frame->processExtra.data(), count(frame->processExtra.size()), 0, frame->processExtensions.data()};
    std::memcpy(result, &data, size);
    return frame->processSnapshot ? NKS_OK : NKS_NO_DATA;
}
NksResult __cdecl nks_process_query_identity(void* process, uint32_t kind, uint32_t size, NksProcessIdentityData* result) noexcept
{
    if (!process || !result
        || (kind != NKS_GENERATION_CREATION_TIME && kind != NKS_GENERATION_SEQUENCE_NUMBER)) return NKS_INVALID_ARGUMENT;
    if (size != sizeof(NksProcessIdentityData)) return NKS_ABI_MISMATCH;
    *result = {0, 0, 0, kind, 0, NKS_SAMPLE_UNAVAILABLE, 0};
    return invoke([&] {
        const auto queried = nks::queryProcessIdentity(process, static_cast<nks::GenerationKind>(kind));
        const auto& identity = queried.identity;
        *result = {identity.boot.low, identity.boot.high, identity.pid, static_cast<uint32_t>(identity.generationKind),
            identity.generation, static_cast<uint32_t>(queried.state), 0};
        return NKS_OK;
    });
}
int64_t __cdecl nks_monotonic_now_ns() noexcept { return nanos(std::chrono::steady_clock::now()); }
void __cdecl nks_sessions_invalidate() noexcept { nks::invalidateSessions(); }

NksResult __cdecl nks_frame_get_session_data(const NksFrame* frame, uint32_t size, NksSessionData* result) noexcept
{
    if (!frame || !result) return NKS_INVALID_ARGUMENT;
    if (size != sizeof(NksSessionData)) return NKS_ABI_MISMATCH;
    *result = {};
    if (!frame->processSnapshot) return NKS_NO_DATA;
    return invoke([&] {
        // Frames are shared read-only; the lazily built session view is their only mutable part.
        auto& owned = const_cast<NksFrame&>(*frame);
        std::call_once(owned.sessionsBuilt, [&] { owned.buildSessions(); });
        *result = frame->sessionData;
        return NKS_OK;
    });
}
