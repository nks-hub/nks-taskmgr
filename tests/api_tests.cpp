#include "interop/monitor_api.h"
#include "interop/history_store_api.h"
#include "interop/process_changes_api.h"
#include <windows.h>
#include <algorithm>
#include <chrono>
#include <ctime>
#include <filesystem>
#include <iostream>
#include <memory>
#include <stdexcept>
#include <string>
#include <cmath>
#include <cwchar>
#include <thread>

extern "C" NksResult nks_test_c_version(NksMonitor** result);
extern "C" NksResult nks_test_c_history_store_version(NksHistoryStore** result);

namespace {
unsigned checks{};
void require(bool condition, const char* message)
{
    if (!condition) throw std::runtime_error(message);
    ++checks;
}
using Monitor = std::unique_ptr<NksMonitor, decltype(&nks_monitor_destroy)>;
using Frame = std::unique_ptr<NksFrame, decltype(&nks_frame_release)>;

void verify()
{
    using namespace std::chrono_literals;
    NksMonitor* raw{};
    require(nks_test_c_version(&raw) == NKS_ABI_MISMATCH && !raw, "C caller ABI mismatch was accepted");
    require(nks_monitor_create(NKS_MONITOR_ABI_VERSION, 0, 1, &raw) == NKS_INVALID_ARGUMENT && !raw, "Invalid cadence created a monitor");
    require(nks_monitor_create(NKS_MONITOR_ABI_VERSION, 250, 2, &raw) == NKS_INVALID_ARGUMENT && !raw, "Invalid pause flag created a monitor");
    require(nks_monitor_create(NKS_MONITOR_ABI_VERSION, 250, 1, nullptr) == NKS_INVALID_ARGUMENT, "Null output was accepted");
    require(nks_monitor_set_interval(nullptr, 250) == NKS_INVALID_ARGUMENT && nks_monitor_set_paused(nullptr, 1) == NKS_INVALID_ARGUMENT, "Null monitor was accepted");
    require(nks_monitor_create(NKS_MONITOR_ABI_VERSION, 250, 1, &raw) == NKS_OK && raw, "The ABI monitor did not start");
    Monitor monitor(raw, nks_monitor_destroy);
    require(nks_monitor_set_interval(raw, 0) == NKS_INVALID_ARGUMENT && nks_monitor_set_paused(raw, -1) == NKS_INVALID_ARGUMENT, "Invalid controls were accepted");
    require(nks_monitor_set_disk_health(nullptr, NKS_DISK_HEALTH_READ) == NKS_INVALID_ARGUMENT
        && nks_monitor_set_disk_health(raw, 4) == NKS_INVALID_ARGUMENT && nks_monitor_set_disk_health(raw, 0x80000001u) == NKS_INVALID_ARGUMENT,
        "Invalid disk health controls were accepted");
    // The monitor is paused, so the wider setting never reaches a disk. The reading stays on throughout: switching it
    // from off to on would clear a failure recorded on this machine.
    require(nks_monitor_set_disk_health(raw, NKS_DISK_HEALTH_READ | NKS_DISK_HEALTH_UNVERIFIED_CONTROLLERS) == NKS_OK
        && nks_monitor_set_disk_health(raw, NKS_DISK_HEALTH_READ) == NKS_OK, "Valid disk health controls were refused");
    std::this_thread::sleep_for(300ms);
    NksFrame* pending{};
    require(nks_monitor_read(raw, &pending) == NKS_NO_DATA && !pending, "Paused ABI monitor produced a frame");
    require(nks_monitor_read(nullptr, &pending) == NKS_INVALID_ARGUMENT && !pending, "Null read was accepted");
    // The wake event stays quiet while paused and is set by the first published sample after the resume.
    HANDLE wake = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    require(wake != nullptr && nks_monitor_set_wake_event(nullptr, wake) == NKS_INVALID_ARGUMENT && nks_monitor_set_wake_event(raw, wake) == NKS_OK, "The wake event was not accepted");
    require(WaitForSingleObject(wake, 0) == WAIT_TIMEOUT, "A paused monitor set the wake event");
    require(nks_monitor_set_paused(raw, 0) == NKS_OK, "ABI monitor did not resume");
    require(WaitForSingleObject(wake, 8000) == WAIT_OBJECT_0, "The wake event was not set by a published sample");
    require(nks_monitor_set_wake_event(raw, nullptr) == NKS_OK, "The wake event was not detached");
    ResetEvent(wake);
    std::this_thread::sleep_for(1500ms);
    require(WaitForSingleObject(wake, 0) == WAIT_TIMEOUT, "A detached wake event was set");
    CloseHandle(wake);
    Frame processFrame(nullptr, nks_frame_release), resourceFrame(nullptr, nks_frame_release);
    NksFrameView processes{}, resources{};
    const auto deadline = std::chrono::steady_clock::now() + 8s;
    while (std::chrono::steady_clock::now() < deadline) {
        const auto status = nks_monitor_read(raw, &pending);
        require(status == NKS_OK || status == NKS_NO_DATA, "ABI read failed");
        if (status == NKS_OK) {
            Frame frame(pending, nks_frame_release);
            NksFrameView view{};
            require(nks_frame_get_view(frame.get(), sizeof(view) - 1, &view) == NKS_ABI_MISMATCH, "A wrong view layout was accepted");
            require(nks_frame_get_view(frame.get(), sizeof(view), &view) == NKS_OK && view.abi_version == NKS_MONITOR_ABI_VERSION, "ABI view layout mismatch");
            require(view.process_error.length == 0 && view.resource_error.length == 0, "ABI live collection reported an error");
            if (!(view.flags & NKS_PROCESS_DATA)) require(view.processes.cpu_percent.state == NKS_SAMPLE_UNAVAILABLE
                && view.processes.memory.state == NKS_SAMPLE_UNAVAILABLE, "A missing process stream became measured zero");
            if ((view.flags & NKS_PROCESS_DATA) && view.processes.cpu_percent.state == NKS_SAMPLE_VALID) {
                nks_frame_retain(frame.get()); processFrame.reset(frame.get()); processes = view;
            }
            if (view.flags & NKS_RESOURCE_DATA) {
                nks_frame_retain(frame.get()); resourceFrame.reset(frame.get()); resources = view;
            }
        }
        if (processFrame && resourceFrame) break;
        std::this_thread::sleep_for(20ms);
    }
    require(processFrame && resourceFrame, "Both ABI streams did not arrive");
    NksBootData boot{};
    require(nks_frame_get_boot_data(nullptr, sizeof(boot), &boot) == NKS_INVALID_ARGUMENT, "Null boot frame was accepted");
    require(nks_frame_get_boot_data(processFrame.get(), sizeof(boot), nullptr) == NKS_INVALID_ARGUMENT, "Null boot output was accepted");
    require(nks_frame_get_boot_data(processFrame.get(), sizeof(boot) - 1, &boot) == NKS_ABI_MISMATCH, "Wrong boot layout was accepted");
    require(nks_frame_get_boot_data(processFrame.get(), sizeof(boot), &boot) == NKS_OK && boot.state == NKS_SAMPLE_VALID
        && (boot.low || boot.high), "ABI boot GUID was not available");
    const auto retainedBoot = boot;
    NksProcessLossData loss{};
    require(nks_frame_get_process_loss_data(nullptr, sizeof(loss), &loss) == NKS_INVALID_ARGUMENT, "Null loss frame was accepted");
    require(nks_frame_get_process_loss_data(processFrame.get(), sizeof(loss), nullptr) == NKS_INVALID_ARGUMENT, "Null loss output was accepted");
    require(nks_frame_get_process_loss_data(processFrame.get(), sizeof(loss) - 1, &loss) == NKS_ABI_MISMATCH, "Wrong loss layout was accepted");
    require(nks_frame_get_process_loss_data(processFrame.get(), sizeof(loss), &loss) == NKS_OK, "Process loss count was not available");
    const auto& p = processes.processes;
    require(p.process_count > 0 && p.processes && p.processor_count == p.logical_processors && p.processors, "ABI arrays were not complete");
    require(p.cpu_percent.value >= 0 && p.cpu_percent.value <= 100, "ABI CPU normalization failed");
    const NksProcess* own{};
    for (uint32_t i = 0; i < p.process_count; ++i) if (p.processes[i].pid == GetCurrentProcessId()) own = &p.processes[i];
    require(own && (own->generation_kind == NKS_GENERATION_CREATION_TIME || own->generation_kind == NKS_GENERATION_SEQUENCE_NUMBER)
        && own->generation && own->name.length && own->name.data, "ABI process identity or name was lost");
    NksProcessIdentityData ownIdentity{};
    require(nks_process_query_identity(GetCurrentProcess(), own->generation_kind, sizeof(ownIdentity), &ownIdentity) == NKS_OK
        && ownIdentity.state == NKS_SAMPLE_VALID && ownIdentity.generation_kind == own->generation_kind
        && ownIdentity.generation == own->generation, "ABI process identity differs from the held process");
    const auto name = std::wstring(own->name.data, own->name.length);
    const auto generation = own->generation;
    require(p.memory.state == NKS_SAMPLE_VALID && p.memory.available_bytes <= p.memory.physical_bytes, "ABI memory fields were misaligned");
    require(p.memory.compressed_state == NKS_SAMPLE_VALID && p.memory.compressed_bytes < p.memory.physical_bytes
        && (p.memory.list_state != NKS_SAMPLE_VALID
            || p.memory.modified_bytes + p.memory.standby_bytes + p.memory.free_bytes <= p.memory.physical_bytes),
        "ABI memory composition fields were misaligned");
    require(p.measured_at_ns <= processes.read_at_ns && processes.read_at_ns <= nks_monotonic_now_ns(), "ABI timestamps use different clocks");
    for (uint32_t i = 0; i < resources.resources.resource_count; ++i) {
        const auto& resource = resources.resources.resources[i];
        require(resource.kind <= NKS_RESOURCE_BATTERY && resource.id.length && resource.id.data, "ABI device identity was lost");
    }
    // Whether a failure is recorded depends on the machine; that the reading was requested does not.
    constexpr uint32_t resourceFlags = NKS_RESOURCE_DISK_HEALTH_REQUESTED | NKS_RESOURCE_DISK_HEALTH_FAILED;
    require((resources.resources.flags & NKS_RESOURCE_DISK_HEALTH_REQUESTED) && !(resources.resources.flags & ~resourceFlags),
        "ABI resource flags do not say that disk health was requested");
    require(nks_monitor_set_disk_health(raw, 0) == NKS_OK, "Disk health reading could not be switched off");
    bool requested = true;
    for (const auto until = std::chrono::steady_clock::now() + 8s; requested && std::chrono::steady_clock::now() < until; std::this_thread::sleep_for(20ms)) {
        if (nks_monitor_read(raw, &pending) != NKS_OK) continue;
        Frame frame(pending, nks_frame_release);
        NksFrameView view{};
        require(nks_frame_get_view(frame.get(), sizeof(view), &view) == NKS_OK, "ABI view of a later frame failed");
        if (!(view.flags & NKS_RESOURCE_DATA)) continue;
        require(!(view.resources.flags & ~resourceFlags), "ABI resource flags carry unknown bits");
        requested = (view.resources.flags & NKS_RESOURCE_DISK_HEALTH_REQUESTED) != 0;
    }
    require(!requested, "Switching disk health reading off did not reach the resource samples");
    require(nks_monitor_set_disk_health(raw, NKS_DISK_HEALTH_UNVERIFIED_CONTROLLERS) == NKS_OK, "The wider setting was refused while the reading is off");
    monitor.reset();
    require(nks_frame_get_boot_data(processFrame.get(), sizeof(boot), &boot) == NKS_OK
        && boot.low == retainedBoot.low && boot.high == retainedBoot.high && boot.state == retainedBoot.state,
        "Boot identity depended on the destroyed monitor");
    NksHardwareData hardware{};
    require(nks_frame_get_hardware_data(nullptr, sizeof(hardware), &hardware) == NKS_INVALID_ARGUMENT, "Null hardware frame was accepted");
    require(nks_frame_get_hardware_data(processFrame.get(), sizeof(hardware) - 1, &hardware) == NKS_ABI_MISMATCH, "Wrong hardware layout was accepted");
    require(nks_frame_get_hardware_data(processFrame.get(), sizeof(hardware), &hardware) == NKS_OK && hardware.fact_count > 0, "Hardware data depended on the destroyed monitor");
    for (uint32_t i = 0; i < hardware.fact_count; ++i) require(hardware.facts[i].resource_id.length && hardware.facts[i].name.length && hardware.facts[i].value.length, "Hardware strings were invalidated");
    NksGpuData gpuData{};
    require(nks_frame_get_gpu_data(nullptr, sizeof(gpuData), &gpuData) == NKS_INVALID_ARGUMENT, "Null GPU frame was accepted");
    require(nks_frame_get_gpu_data(resourceFrame.get(), sizeof(gpuData) - 1, &gpuData) == NKS_ABI_MISMATCH, "Wrong GPU layout was accepted");
    require(nks_frame_get_gpu_data(resourceFrame.get(), sizeof(gpuData), &gpuData) == NKS_OK, "GPU frame depended on the destroyed monitor");
    for (uint32_t i = 0; i < gpuData.gpu_count; ++i) {
        const auto& gpu = gpuData.gpus[i];
        require(gpu.resource_id.length > 0 && gpu.shared_capacity >= 0, "GPU capacity or identity was lost");
        for (uint32_t j = 0; j < gpu.engine_count; ++j) require(gpu.engines[j].id.length > 0 && gpu.engines[j].name.length > 0, "GPU engine string was invalidated");
    }
    NksSensorData sensors{};
    require(nks_frame_get_sensor_data(nullptr, sizeof(sensors), &sensors) == NKS_INVALID_ARGUMENT, "Null sensor frame was accepted");
    require(nks_frame_get_sensor_data(resourceFrame.get(), sizeof(sensors) - 1, &sensors) == NKS_ABI_MISMATCH, "Wrong sensor layout was accepted");
    require(nks_frame_get_sensor_data(resourceFrame.get(), sizeof(sensors), &sensors) == NKS_OK, "Sensor data depended on the destroyed monitor");
    // A value the hardware does not offer has a state other than VALID and no value; it is never a zero that reads as measured.
    const auto sane = [](const NksMetric& metric) {
        return metric.state <= NKS_SAMPLE_GAP && (metric.state == NKS_SAMPLE_VALID ? std::isfinite(metric.value) && metric.value >= 0 : metric.value == 0);
    };
    require(sane(sensors.cpu_power_watts) && sensors.cpu_power_watts.source == NKS_SOURCE_PERFORMANCE_COUNTER, "The processor power is outside its contract");
    require(sensors.gpu_count == gpuData.gpu_count, "GPU sensor entries differ from the GPUs");
    for (uint32_t i = 0; i < sensors.gpu_count; ++i) {
        const auto& gpu = sensors.gpus[i];
        require(gpu.resource_id.length == gpuData.gpus[i].resource_id.length
            && std::wmemcmp(gpu.resource_id.data, gpuData.gpus[i].resource_id.data, gpu.resource_id.length) == 0, "GPU sensors are not parallel to the GPUs");
        for (const auto* metric : {&gpu.fan_rpm, &gpu.fan_percent, &gpu.power_percent, &gpu.engine_clock_mhz, &gpu.memory_clock_mhz})
            require(sane(*metric) && metric->source == NKS_SOURCE_GPU_ADAPTER && (metric->state != NKS_SAMPLE_VALID || metric->value < 1e12), "A GPU sensor is outside its contract");
        require(gpu.fan_percent.state != NKS_SAMPLE_VALID || gpu.fan_percent.value <= 100, "A fan percentage above 100 was reported");
    }
    uint32_t batteryResources = 0;
    for (uint32_t i = 0; i < resources.resources.resource_count; ++i) batteryResources += resources.resources.resources[i].kind == NKS_RESOURCE_BATTERY;
    require(sensors.battery_count == batteryResources, "Battery entries differ from battery resources");
    for (uint32_t i = 0; i < sensors.battery_count; ++i) {
        const auto& battery = sensors.batteries[i];
        require(battery.resource_id.length > 0 && battery.state <= NKS_BATTERY_NOT_CHARGING && !(battery.flags & ~(NKS_BATTERY_ON_LINE | NKS_BATTERY_CRITICAL)),
            "A battery entry is outside its contract");
        for (const auto* metric : {&battery.remaining_seconds, &battery.wear_percent, &battery.cycle_count, &battery.full_charge_watt_hours, &battery.design_watt_hours})
            require(sane(*metric) && metric->source == NKS_SOURCE_BATTERY, "A battery value is outside its contract");
    }
    NksSensorData processorSensors{};
    require(nks_frame_get_sensor_data(processFrame.get(), sizeof(processorSensors), &processorSensors) == NKS_OK
        && processorSensors.processor_count == p.processor_count, "The efficiency classes are not parallel to the processors");
    for (uint32_t i = 0; i < processorSensors.processor_count; ++i)
        require(processorSensors.processor_efficiency[i] <= 255 || processorSensors.processor_efficiency[i] == NKS_PROCESSOR_EFFICIENCY_UNKNOWN,
            "An efficiency class is outside its contract");
    NksNetworkTransferData transfers{};
    require(nks_frame_get_network_transfer_data(nullptr, sizeof(transfers), &transfers) == NKS_INVALID_ARGUMENT, "Null network transfer frame was accepted");
    require(nks_frame_get_network_transfer_data(resourceFrame.get(), sizeof(transfers) - 1, &transfers) == NKS_ABI_MISMATCH, "Wrong network transfer layout was accepted");
    require(nks_frame_get_network_transfer_data(resourceFrame.get(), sizeof(transfers), &transfers) == NKS_OK, "Network transfers depended on the destroyed monitor");
    uint32_t networks = 0;
    for (uint32_t i = 0; i < resources.resources.resource_count; ++i) networks += resources.resources.resources[i].kind == NKS_RESOURCE_NETWORK;
    require(transfers.adapter_count == networks, "Network transfer entries differ from network resources");
    for (uint32_t i = 0; i < transfers.adapter_count; ++i) {
        const auto& adapter = transfers.adapters[i];
        require(adapter.resource_id.length > 0 && adapter.started_at_ns > 0 && adapter.started_at_ns <= resources.resources.measured_at_ns
            && adapter.started_at_unix_ns > 0, "Network transfer identity or start time was lost");
        require(adapter.state == NKS_SAMPLE_VALID || adapter.state == NKS_SAMPLE_UNAVAILABLE, "Network transfer state is outside its contract");
    }
    require((processes.flags & NKS_RESOURCE_DATA) || nks_frame_get_network_transfer_data(processFrame.get(), sizeof(transfers), &transfers) == NKS_NO_DATA,
        "A process-only frame reported network transfers");
    NksSessionData sessions{};
    require(nks_frame_get_session_data(nullptr, sizeof(sessions), &sessions) == NKS_INVALID_ARGUMENT, "Null session frame was accepted");
    require(nks_frame_get_session_data(processFrame.get(), sizeof(sessions) - 1, &sessions) == NKS_ABI_MISMATCH, "Wrong session layout was accepted");
    require((resources.flags & NKS_PROCESS_DATA) || nks_frame_get_session_data(resourceFrame.get(), sizeof(sessions), &sessions) == NKS_NO_DATA,
        "A resource-only frame reported sessions");
    require(nks_frame_get_session_data(processFrame.get(), sizeof(sessions), &sessions) == NKS_OK && sessions.state == NKS_SAMPLE_VALID
        && sessions.process_count == p.process_count, "Session data depended on the destroyed monitor");
    DWORD currentSession{};
    require(ProcessIdToSessionId(GetCurrentProcessId(), &currentSession) != FALSE
        && sessions.process_sessions[own - p.processes] == currentSession, "The process session did not survive the collector");
    NksProcessExtraData extra{};
    require(nks_frame_get_process_extra_data(nullptr, sizeof(extra), &extra) == NKS_INVALID_ARGUMENT, "Null extra frame was accepted");
    require(nks_frame_get_process_extra_data(processFrame.get(), sizeof(extra) - 1, &extra) == NKS_ABI_MISMATCH, "Wrong extra layout was accepted");
    require((resources.flags & NKS_PROCESS_DATA) || nks_frame_get_process_extra_data(resourceFrame.get(), sizeof(extra), &extra) == NKS_NO_DATA,
        "A resource-only frame reported process counters");
    require(nks_frame_get_process_extra_data(processFrame.get(), sizeof(extra), &extra) == NKS_OK && extra.process_count == p.process_count,
        "Process counters are not parallel to the processes");
    const auto& ownExtra = extra.processes[own - p.processes];
    const auto priorityClass = GetPriorityClass(GetCurrentProcess());
    const int32_t basePriority = priorityClass == IDLE_PRIORITY_CLASS ? 4 : priorityClass == BELOW_NORMAL_PRIORITY_CLASS ? 6
        : priorityClass == ABOVE_NORMAL_PRIORITY_CLASS ? 10 : priorityClass == HIGH_PRIORITY_CLASS ? 13 : priorityClass == REALTIME_PRIORITY_CLASS ? 24 : 8;
    require(ownExtra.pid == own->pid && ownExtra.generation == own->generation && ownExtra.session_id == currentSession
        && ownExtra.private_working_set_bytes > 0 && ownExtra.private_working_set_bytes <= own->working_set_bytes
        && ownExtra.peak_working_set_bytes >= own->working_set_bytes && ownExtra.page_faults > 0
        && ownExtra.base_priority == basePriority && ownExtra.paged_pool_bytes > 0, "The own process counters did not survive the collector");
    for (const uint32_t size : {NKS_PROCESS_EXTRA_DATA_SIZE_V1 - 1, NKS_PROCESS_EXTRA_DATA_SIZE_V1 + 1, static_cast<uint32_t>(sizeof(extra) + 1)})
        require(nks_frame_get_process_extra_data(processFrame.get(), size, &extra) == NKS_ABI_MISMATCH, "An unknown extra layout was accepted");
    // A caller built before the extension passes the old size; its structure ends where the new pointer begins.
    NksProcessExtraData legacy{};
    const auto* untouched = reinterpret_cast<const NksProcessExtension*>(&legacy);
    legacy.extensions = untouched;
    require(nks_frame_get_process_extra_data(processFrame.get(), NKS_PROCESS_EXTRA_DATA_SIZE_V1, &legacy) == NKS_OK
        && legacy.processes == extra.processes && legacy.process_count == extra.process_count && legacy.extensions == untouched,
        "The older extra layout was refused or written past its end");
    require(extra.extensions != nullptr, "Process extensions are not parallel to the processes");
    uint32_t extended{};
    for (uint32_t i = 0; i < extra.process_count; ++i) {
        const auto& extension = extra.extensions[i];
        const NksMetric* rates[]{&extension.disk_read_bytes_per_second, &extension.disk_write_bytes_per_second,
            &extension.network_bytes_per_second, &extension.context_switches_per_second};
        require(extension.state == NKS_SAMPLE_VALID || extension.state == NKS_SAMPLE_UNAVAILABLE, "Extension state is outside its contract");
        if (extension.state == NKS_SAMPLE_VALID) {
            ++extended;
            for (const auto* rate : rates)
                require(rate->source == NKS_SOURCE_PROCESS_EXTENSION && rate->value >= 0 && (rate->state == NKS_SAMPLE_VALID
                    || rate->state == NKS_SAMPLE_FIRST || rate->state == NKS_SAMPLE_GAP) && (rate->state == NKS_SAMPLE_VALID || rate->value == 0),
                    "An extension rate is outside its contract");
        } else {
            require(!extension.disk_read_bytes && !extension.disk_write_bytes && !extension.context_switches && !extension.network_bytes
                && !extension.sequence_number, "A missing extension block carried counters");
            for (const auto* rate : rates)
                require(rate->state == NKS_SAMPLE_UNAVAILABLE && rate->value == 0, "A missing extension block became a measured rate");
        }
    }
    // The block is all or nothing: either the system has it and the own entry passed the trust check, or no process has it.
    const auto& ownExtension = extra.extensions[own - p.processes];
    require((ownExtension.state == NKS_SAMPLE_VALID) == (extended > 0), "The own process and the other processes disagree about the block");
    if (ownExtension.state == NKS_SAMPLE_VALID) {
        require(ownExtension.context_switches > 0 && ownExtension.sequence_number > 0
            && (own->generation_kind != NKS_GENERATION_SEQUENCE_NUMBER || ownExtension.sequence_number == own->generation),
            "The own extension block differs from the held process");
        require(ownExtension.context_switches_per_second.state == NKS_SAMPLE_VALID && ownExtension.disk_write_bytes_per_second.state == NKS_SAMPLE_VALID,
            "The own extension rates were not measured between two snapshots");
    }
    const NksSession* ownSession{};
    uint32_t members{};
    for (uint32_t i = 0; i < sessions.session_count; ++i) {
        const auto& session = sessions.sessions[i];
        require(session.state <= NKS_SESSION_UNKNOWN && session.protocol <= NKS_SESSION_PROTOCOL_UNKNOWN
            && session.cpu_percent.known <= session.process_count && session.working_set_bytes.known <= session.process_count, "Session fields are outside their contract");
        members += session.process_count;
        if (session.session_id == currentSession) ownSession = &session;
    }
    uint32_t idle{}, hidden{};
    for (uint32_t i = 0; i < p.process_count; ++i) {
        const bool listed = std::any_of(sessions.sessions, sessions.sessions + sessions.session_count,
            [&](const NksSession& session) { return session.session_id == sessions.process_sessions[i]; });
        if (p.processes[i].pid == 0) ++idle; else if (!listed) ++hidden;
    }
    require(members + idle + hidden == p.process_count, "A process was not counted in exactly one session");
    require(hidden > 0 && std::none_of(sessions.sessions, sessions.sessions + sessions.session_count,
        [](const NksSession& session) { return session.session_id == 0; }), "Session 0 without a user was listed");
    wchar_t user[257]{};
    DWORD userLength = static_cast<DWORD>(std::size(user));
    require(ownSession && ownSession->info_state == NKS_SAMPLE_VALID && GetUserNameW(user, &userLength)
        && _wcsicmp(std::wstring(ownSession->user.data, ownSession->user.length).c_str(), user) == 0, "The current session lost its user");
    NksSessionData again{};
    require(nks_frame_get_session_data(processFrame.get(), sizeof(again), &again) == NKS_OK && again.sessions == sessions.sessions,
        "Session data was rebuilt for the same frame");
    require(own->generation == generation && std::wstring(own->name.data, own->name.length) == name, "A frame depended on a destroyed monitor");
    NksFrameView retained{};
    require(nks_frame_get_view(processFrame.get(), sizeof(retained), &retained) == NKS_OK && retained.processes.process_count == p.process_count, "A retained frame was invalidated");
    require(nks_frame_get_view(nullptr, sizeof(retained), &retained) == NKS_INVALID_ARGUMENT, "A null frame was accepted");
}

using Store = std::unique_ptr<NksHistoryStore, decltype(&nks_history_store_close)>;
using StoreResult = std::unique_ptr<NksHistoryStoreResult, decltype(&nks_history_store_result_release)>;

NksString16 text(const std::wstring& value) { return {value.data(), static_cast<uint32_t>(value.size()), 0}; }

NksHistoryStoreError lastStoreError()
{
    NksHistoryStoreError error{};
    require(nks_history_store_last_error(sizeof(error), &error) == NKS_OK, "The last history store error is unavailable");
    return error;
}

/// The persistent history through the C ABI, in a folder of the temporary directory that is removed at the end.
void verifyHistoryStore()
{
    using namespace std::chrono_literals;
    struct Folder {
        std::filesystem::path path;
        ~Folder() { std::error_code ignored; std::filesystem::remove_all(path, ignored); }
    } folder;
    std::wstring temporary(MAX_PATH + 1, L'\0');
    const auto length = GetTempPathW(static_cast<DWORD>(temporary.size()), temporary.data());
    require(length != 0 && length < temporary.size(), "Temporary folder is unavailable");
    temporary.resize(length);
    folder.path = std::filesystem::path(temporary) / (L"nks-history-api-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(GetTickCount64()));
    const auto directory = (folder.path / L"store").wstring();
    const auto size = static_cast<uint32_t>(directory.size());

    NksHistoryStore* raw{};
    require(nks_test_c_history_store_version(&raw) == NKS_ABI_MISMATCH && !raw, "C caller history store ABI mismatch was accepted");
    require(nks_history_store_open(NKS_HISTORY_STORE_ABI_VERSION, directory.c_str(), size, 0, nullptr) == NKS_INVALID_ARGUMENT
        && nks_history_store_open(NKS_HISTORY_STORE_ABI_VERSION, nullptr, size, 0, &raw) == NKS_INVALID_ARGUMENT && !raw
        && nks_history_store_open(NKS_HISTORY_STORE_ABI_VERSION, directory.c_str(), 0, 0, &raw) == NKS_INVALID_ARGUMENT && !raw
        && nks_history_store_open(NKS_HISTORY_STORE_ABI_VERSION, directory.c_str(), size, 2, &raw) == NKS_INVALID_ARGUMENT && !raw,
        "Invalid history store arguments were accepted");
    require(nks_history_store_open(NKS_HISTORY_STORE_ABI_VERSION, L"history", 7, NKS_HISTORY_STORE_CREATE, &raw) == NKS_INVALID_ARGUMENT && !raw
        && lastStoreError().kind == NKS_HISTORY_STORE_ERROR_INVALID_ARGUMENT, "A relative history directory was accepted");
    require(nks_history_store_open(NKS_HISTORY_STORE_ABI_VERSION, directory.c_str(), size, 0, &raw) == NKS_FAILED && !raw
        && lastStoreError().kind == NKS_HISTORY_STORE_ERROR_IO && lastStoreError().windows_error == ERROR_PATH_NOT_FOUND
        && !std::filesystem::exists(folder.path), "A missing history directory was not reported or was created");
    NksHistoryStoreError error{};
    require(nks_history_store_last_error(sizeof(error) + 1, &error) == NKS_ABI_MISMATCH && nks_history_store_last_error(sizeof(error), nullptr) == NKS_INVALID_ARGUMENT,
        "A wrong error layout was accepted");
    require(nks_history_store_open(NKS_HISTORY_STORE_ABI_VERSION, directory.c_str(), size, NKS_HISTORY_STORE_CREATE, &raw) == NKS_OK && raw,
        "The history store did not open");
    Store writer(raw, nks_history_store_close);
    require(nks_history_store_open(NKS_HISTORY_STORE_ABI_VERSION, directory.c_str(), size, 0, &raw) == NKS_OK && raw, "A second history handle did not open");
    Store reader(raw, nks_history_store_close);
    nks_history_store_close(nullptr);

    NksHistoryStoreStatus status{};
    NksHistoryStoreInfo info{};
    NksHistoryStoreConfig config{1, NKS_HISTORY_STORE_DEFAULT_RETENTION_DAYS, NKS_HISTORY_STORE_DEFAULT_RETENTION_BYTES,
        NKS_HISTORY_STORE_DEFAULT_MERGE_AFTER_DAYS, 2, {NKS_HISTORY_PROCESS_CPU_PERCENT, NKS_HISTORY_PROCESS_WORKING_SET_BYTES}};
    NksHistoryDeleteResult removed{};
    NksHistoryDay days[2]{};
    NksHistoryGap gaps[4]{};
    NksHistoryBucket bucket{};
    uint32_t count{}, truncated{};
    NksHistoryStoreResult* pending{};
    require(nks_history_store_configure(nullptr, sizeof(config), &config) == NKS_INVALID_ARGUMENT && nks_history_store_configure(writer.get(), sizeof(config), nullptr) == NKS_INVALID_ARGUMENT
        && nks_history_store_get_status(nullptr, sizeof(status), &status) == NKS_INVALID_ARGUMENT && nks_history_store_get_info(nullptr, sizeof(info), &info) == NKS_INVALID_ARGUMENT
        && nks_history_store_flush(nullptr, 0) == NKS_INVALID_ARGUMENT && nks_history_store_list_days(nullptr, sizeof(days[0]), days, 2, &count) == NKS_INVALID_ARGUMENT
        && nks_history_store_list_days(writer.get(), sizeof(days[0]), nullptr, 2, &count) == NKS_INVALID_ARGUMENT
        && nks_history_store_delete_all(nullptr, sizeof(removed), &removed) == NKS_INVALID_ARGUMENT
        && nks_history_store_query_series(nullptr, 0, 1000, &pending) == NKS_INVALID_ARGUMENT && !pending
        && nks_history_store_query_series(writer.get(), 0, 1000, nullptr) == NKS_INVALID_ARGUMENT
        && nks_monitor_set_history_store(nullptr, writer.get()) == NKS_INVALID_ARGUMENT, "A null history store argument was accepted");
    require(nks_history_store_configure(writer.get(), sizeof(config) - 1, &config) == NKS_ABI_MISMATCH
        && nks_history_store_get_status(writer.get(), sizeof(status) + 8, &status) == NKS_ABI_MISMATCH
        && nks_history_store_get_info(writer.get(), sizeof(info) - 4, &info) == NKS_ABI_MISMATCH
        && nks_history_store_list_days(writer.get(), sizeof(days[0]) + 8, days, 2, &count) == NKS_ABI_MISMATCH
        && nks_history_store_read_gaps(writer.get(), 0, 1000, 0, sizeof(gaps[0]) + 8, gaps, 4, &count, &truncated) == NKS_ABI_MISMATCH
        && nks_history_store_delete_all(writer.get(), sizeof(removed) + 8, &removed) == NKS_ABI_MISMATCH
        && nks_history_store_delete_before(writer.get(), 20310101, sizeof(removed) - 8, &removed) == NKS_ABI_MISMATCH, "A wrong history store layout was accepted");
    require(nks_history_store_get_status(writer.get(), sizeof(status), &status) == NKS_OK && status.state == NKS_HISTORY_WRITER_OFF && !status.other_writer_active
        && nks_history_store_get_info(writer.get(), sizeof(info), &info) == NKS_OK && info.days == 0 && info.first_ms == 0 && info.bytes == 0
        && nks_history_store_list_days(writer.get(), sizeof(days[0]), nullptr, 0, &count) == NKS_OK && count == 0, "An empty history store is not empty");

    auto wrong = config;
    wrong.retention_days = 0;
    require(nks_history_store_configure(writer.get(), sizeof(wrong), &wrong) == NKS_INVALID_ARGUMENT && lastStoreError().kind == NKS_HISTORY_STORE_ERROR_INVALID_ARGUMENT,
        "A retention of zero days was accepted");
    wrong = config;
    wrong.process_metric_count = NKS_HISTORY_STORE_MAX_PROCESS_METRICS + 1;
    require(nks_history_store_configure(writer.get(), sizeof(wrong), &wrong) == NKS_INVALID_ARGUMENT, "Too many process metrics were accepted");
    wrong = config;
    wrong.process_metrics[1] = wrong.process_metrics[0];
    require(nks_history_store_configure(writer.get(), sizeof(wrong), &wrong) == NKS_INVALID_ARGUMENT, "A repeated process metric was accepted");
    require(nks_history_store_configure(writer.get(), sizeof(config), &config) == NKS_OK
        && nks_history_store_get_status(writer.get(), sizeof(status), &status) == NKS_OK && status.state == NKS_HISTORY_WRITER_RUNNING, "The history writer did not start");
    require(nks_history_store_configure(reader.get(), sizeof(config), &config) == NKS_OK
        && nks_history_store_get_status(reader.get(), sizeof(status), &status) == NKS_OK && status.state == NKS_HISTORY_WRITER_OTHER_PROCESS
        && status.other_writer_active == 1 && status.retry_in_ms > 0, "A second history writer was allowed");

    const std::wstring resource = L"api-test", missing = L"api-missing", absent = L"api-absent", alpha = L"alpha.exe", beta = L"beta.exe";
    const NksHistorySeriesSample series[]{
        {0, 0, 0, 0, text(resource), {}, {}, {42.5, NKS_SAMPLE_VALID, NKS_SOURCE_PERFORMANCE_COUNTER}},
        {0, 0, 0, 0, text(missing), {}, {}, {0, NKS_SAMPLE_UNAVAILABLE, NKS_SOURCE_PERFORMANCE_COUNTER}}};
    NksHistoryProcessSample processes[2]{};
    processes[0] = {0x1111, 0x2222, 4242, NKS_GENERATION_CREATION_TIME, 77, text(alpha), 3, 0, {12.5, 1048576.0}};
    processes[1] = {0x1111, 0x2222, 4243, NKS_GENERATION_SEQUENCE_NUMBER, 78, text(beta), 1, 0, {50.0}};
    auto broken = series[0];
    broken.metric.state = NKS_SAMPLE_GAP + 1;
    auto unnamed = processes[0];
    unnamed.name = {nullptr, 4, 0};
    require(nks_history_store_submit_series(nullptr, sizeof(series[0]), series, 2) == NKS_INVALID_ARGUMENT
        && nks_history_store_submit_series(writer.get(), sizeof(series[0]), nullptr, 2) == NKS_INVALID_ARGUMENT
        && nks_history_store_submit_series(writer.get(), sizeof(series[0]) - 8, series, 2) == NKS_ABI_MISMATCH
        && nks_history_store_submit_series(writer.get(), sizeof(broken), &broken, 1) == NKS_INVALID_ARGUMENT
        && nks_history_store_submit_processes(writer.get(), sizeof(processes[0]) + 8, processes, 2, 0) == NKS_ABI_MISMATCH
        && nks_history_store_submit_processes(writer.get(), sizeof(unnamed), &unnamed, 1, 0) == NKS_INVALID_ARGUMENT
        && nks_history_store_submit_processes(writer.get(), sizeof(processes[0]), nullptr, 1, 0) == NKS_INVALID_ARGUMENT, "Invalid history samples were accepted");
    require(nks_history_store_submit_series(writer.get(), sizeof(series[0]), series, 2) == NKS_OK
        && nks_history_store_submit_processes(writer.get(), sizeof(processes[0]), processes, 2, 0) == NKS_OK
        && nks_history_store_submit_processes(reader.get(), sizeof(processes[0]), processes, 2, 0) == NKS_OK
        && nks_history_store_flush(writer.get(), 10000) == NKS_OK && nks_history_store_flush(reader.get(), 1000) == NKS_NO_DATA, "History samples were not written");
    require(nks_history_store_get_status(writer.get(), sizeof(status), &status) == NKS_OK && status.state == NKS_HISTORY_WRITER_RUNNING && status.frames_written >= 1
        && status.frames_dropped == 0 && status.bytes_written > 0 && status.flushes >= 1 && status.last_error == 0, "The history writer status is wrong");

    // Everything below reads through the second handle, as another window or process would.
    const auto now = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::system_clock::now().time_since_epoch()).count();
    require(nks_history_store_get_info(reader.get(), sizeof(info), &info) == NKS_OK && info.days >= 1 && info.first_ms % NKS_HISTORY_STORE_FRAME_MS == 0
        && info.last_ms - info.first_ms >= NKS_HISTORY_STORE_FRAME_MS && info.first_ms <= now && now - info.first_ms < 60000 && info.bytes > 64
        && info.unreadable_days == 0 && info.merged_days == 0, "The history store summary is wrong");
    const std::time_t seconds = info.first_ms / 1000;
    std::tm calendar{};
    require(gmtime_s(&calendar, &seconds) == 0, "The first frame has no calendar day");
    const auto today = static_cast<uint32_t>((calendar.tm_year + 1900) * 10000 + (calendar.tm_mon + 1) * 100 + calendar.tm_mday);
    require(nks_history_store_list_days(reader.get(), sizeof(days[0]), nullptr, 0, &count) == NKS_OK && count == info.days
        && nks_history_store_list_days(reader.get(), sizeof(days[0]), days, 2, &count) == NKS_OK && days[0].day == today && info.first_day == today
        && days[0].frame_seconds == 5 && days[0].readable == 1 && days[0].merged == 0 && days[0].bytes > 64, "The history day list is wrong");

    require(nks_history_store_query_series(reader.get(), info.first_ms, info.last_ms, &pending) == NKS_OK && pending, "History series were not listed");
    {
        StoreResult result(pending, nks_history_store_result_release);
        NksHistorySeriesView view{};
        NksHistoryProcessView empty{};
        require(nks_history_store_result_get_series(result.get(), sizeof(view) + 8, &view) == NKS_ABI_MISMATCH
            && nks_history_store_result_get_series(nullptr, sizeof(view), &view) == NKS_INVALID_ARGUMENT
            && nks_history_store_result_get_series(result.get(), sizeof(view), &view) == NKS_OK && view.count == 2, "The history series view is wrong");
        const auto found = std::find_if(view.series, view.series + view.count, [&](const NksHistorySeriesInfo& entry) {
            return std::wstring(entry.resource_id.data, entry.resource_id.length) == resource; });
        require(found != view.series + view.count && found->channel == 0 && found->detail_id.length == 0, "A submitted series is not listed");
        require(nks_history_store_result_get_processes(result.get(), sizeof(empty), &empty) == NKS_OK && empty.process_count == 0 && empty.metric_count == 0,
            "A series result holds processes");
    }
    NksHistorySeriesKey key{0, 0, 0, 0, text(resource), {}};
    require(nks_history_store_read_series(reader.get(), sizeof(key), &key, info.first_ms, info.last_ms, sizeof(bucket), &bucket, 1) == NKS_OK
        && bucket.state == NKS_HISTORY_BUCKET_VALID && bucket.average == 42.5 && bucket.minimum == 42.5 && bucket.maximum == 42.5
        && bucket.coverage_permille > 0 && bucket.coverage_permille <= 1000, "A stored series was not read back");
    NksHistoryBucket wide[4]{};
    require(nks_history_store_read_series(reader.get(), sizeof(key), &key, info.first_ms - 15000, info.first_ms + 5000, sizeof(wide[0]), wide, 4) == NKS_OK
        && wide[0].state == NKS_HISTORY_BUCKET_NO_DATA && wide[2].state == NKS_HISTORY_BUCKET_NO_DATA && wide[3].state == NKS_HISTORY_BUCKET_VALID
        && wide[3].average == 42.5, "Time before the recording is not empty");
    key.resource_id = text(missing);
    require(nks_history_store_read_series(reader.get(), sizeof(key), &key, info.first_ms, info.last_ms, sizeof(bucket), &bucket, 1) == NKS_OK
        && bucket.state == NKS_HISTORY_BUCKET_UNAVAILABLE && bucket.sample_state == NKS_SAMPLE_UNAVAILABLE, "An unavailable source was read as a value");
    key.resource_id = text(absent);
    require(nks_history_store_read_series(reader.get(), sizeof(key), &key, info.first_ms, info.last_ms, sizeof(bucket), &bucket, 1) == NKS_OK
        && bucket.state == NKS_HISTORY_BUCKET_NO_DATA, "An unknown series returned data");
    require(nks_history_store_read_series(reader.get(), sizeof(key) - 8, &key, info.first_ms, info.last_ms, sizeof(bucket), &bucket, 1) == NKS_ABI_MISMATCH
        && nks_history_store_read_series(reader.get(), sizeof(key), &key, info.first_ms, info.last_ms, sizeof(bucket) + 8, &bucket, 1) == NKS_ABI_MISMATCH
        && nks_history_store_read_series(reader.get(), sizeof(key), &key, info.first_ms, info.last_ms, sizeof(bucket), &bucket, 0) == NKS_INVALID_ARGUMENT
        && nks_history_store_read_series(reader.get(), sizeof(key), &key, info.first_ms, info.last_ms, sizeof(bucket), nullptr, 1) == NKS_INVALID_ARGUMENT
        && nks_history_store_read_series(reader.get(), sizeof(key), &key, info.last_ms, info.first_ms, sizeof(bucket), &bucket, 1) == NKS_INVALID_ARGUMENT
        && nks_history_store_read_series(reader.get(), sizeof(key), nullptr, info.first_ms, info.last_ms, sizeof(bucket), &bucket, 1) == NKS_INVALID_ARGUMENT,
        "Invalid series queries were accepted");
    // Three keys in one pass: the stored series, one that was never recorded and the stored one again.
    const NksHistorySeriesKey set[3]{{0, 0, 0, 0, text(resource), {}}, {0, 0, 0, 0, text(absent), {}}, {0, 0, 0, 0, text(resource), {}}};
    NksHistoryBucket rows[6]{};
    require(nks_history_store_read_series_set(reader.get(), sizeof(set[0]), set, 3, info.first_ms - 5000, info.first_ms + 5000, sizeof(rows[0]), rows, 2) == NKS_OK
        && rows[0].state == NKS_HISTORY_BUCKET_NO_DATA && rows[1].state == NKS_HISTORY_BUCKET_VALID && rows[1].average == 42.5
        && rows[2].state == NKS_HISTORY_BUCKET_NO_DATA && rows[3].state == NKS_HISTORY_BUCKET_NO_DATA
        && rows[4].state == NKS_HISTORY_BUCKET_NO_DATA && rows[5].state == NKS_HISTORY_BUCKET_VALID && rows[5].average == 42.5 && rows[5].maximum == 42.5,
        "Several series were not read in one pass");
    require(nks_history_store_read_series_set(reader.get(), sizeof(set[0]), set, 0, info.first_ms, info.last_ms, sizeof(rows[0]), rows, 2) == NKS_INVALID_ARGUMENT
        && nks_history_store_read_series_set(reader.get(), sizeof(set[0]), set, NKS_HISTORY_STORE_MAX_SET_SERIES + 1, info.first_ms, info.last_ms, sizeof(rows[0]), rows, 1) == NKS_INVALID_ARGUMENT
        && nks_history_store_read_series_set(reader.get(), sizeof(set[0]), set, 32, info.first_ms, info.last_ms, sizeof(rows[0]), rows, NKS_HISTORY_STORE_MAX_BUCKETS) == NKS_INVALID_ARGUMENT
        && nks_history_store_read_series_set(reader.get(), sizeof(set[0]), nullptr, 3, info.first_ms, info.last_ms, sizeof(rows[0]), rows, 2) == NKS_INVALID_ARGUMENT
        && nks_history_store_read_series_set(reader.get(), sizeof(set[0]), set, 3, info.first_ms, info.last_ms, sizeof(rows[0]), nullptr, 2) == NKS_INVALID_ARGUMENT
        && nks_history_store_read_series_set(nullptr, sizeof(set[0]), set, 3, info.first_ms, info.last_ms, sizeof(rows[0]), rows, 2) == NKS_INVALID_ARGUMENT
        && nks_history_store_read_series_set(reader.get(), sizeof(set[0]) + 8, set, 3, info.first_ms, info.last_ms, sizeof(rows[0]), rows, 2) == NKS_ABI_MISMATCH
        && nks_history_store_read_series_set(reader.get(), sizeof(set[0]), set, 3, info.first_ms, info.last_ms, sizeof(rows[0]) - 8, rows, 2) == NKS_ABI_MISMATCH,
        "Invalid queries for several series were accepted");

    require(nks_history_store_query_processes_at(reader.get(), info.first_ms - 1, 0, &pending) == NKS_NO_DATA && !pending
        && nks_history_store_query_processes_at(reader.get(), -1, 0, &pending) == NKS_INVALID_ARGUMENT && !pending
        && nks_history_store_query_processes_at(reader.get(), info.last_ms - 1, 60000, nullptr) == NKS_INVALID_ARGUMENT, "Invalid process queries were accepted");
    require(nks_history_store_query_processes_at(reader.get(), info.last_ms - 1, 60000, &pending) == NKS_OK && pending, "Processes at an instant were not found");
    {
        StoreResult result(pending, nks_history_store_result_release);
        NksHistoryProcessView view{};
        require(nks_history_store_result_get_processes(result.get(), sizeof(view) - 8, &view) == NKS_ABI_MISMATCH
            && nks_history_store_result_get_processes(result.get(), sizeof(view), &view) == NKS_OK && view.metric_count == 2
            && view.metrics[0] == NKS_HISTORY_PROCESS_CPU_PERCENT && view.metrics[1] == NKS_HISTORY_PROCESS_WORKING_SET_BYTES && view.process_count == 2
            && view.frames == 1 && view.end_ms - view.start_ms == NKS_HISTORY_STORE_FRAME_MS, "The process view is wrong");
        const auto found = std::find_if(view.processes, view.processes + view.process_count, [](const NksHistoryProcessEntry& entry) { return entry.pid == 4242; });
        require(found != view.processes + view.process_count && found->boot_low == 0x1111 && found->boot_high == 0x2222
            && found->generation_kind == NKS_GENERATION_CREATION_TIME && found->generation == 77 && std::wstring(found->name.data, found->name.length) == alpha
            && found->valid_mask == 3 && found->average[0] == 12.5 && found->maximum[0] == 12.5 && found->average[1] == 1048576.0 && found->samples == 1
            && found->presence_ms == NKS_HISTORY_STORE_FRAME_MS, "A stored process was not read back");
    }
    require(nks_history_store_query_top_processes(reader.get(), info.first_ms, info.last_ms, 0, NKS_HISTORY_ORDER_TOTAL, 1, &pending) == NKS_INVALID_ARGUMENT && !pending
        && nks_history_store_query_top_processes(reader.get(), info.first_ms, info.last_ms, NKS_HISTORY_PROCESS_CPU_PERCENT, NKS_HISTORY_ORDER_MAXIMUM + 1, 1, &pending) == NKS_INVALID_ARGUMENT
        && nks_history_store_query_top_processes(reader.get(), info.first_ms, info.last_ms, NKS_HISTORY_PROCESS_CPU_PERCENT, NKS_HISTORY_ORDER_TOTAL, 0, &pending) == NKS_INVALID_ARGUMENT
        && nks_history_store_query_top_processes(reader.get(), info.first_ms - 60000, info.first_ms, NKS_HISTORY_PROCESS_CPU_PERCENT, NKS_HISTORY_ORDER_TOTAL, 1, &pending) == NKS_NO_DATA
        && !pending, "Invalid rankings were accepted");
    require(nks_history_store_query_top_processes(reader.get(), info.first_ms, info.last_ms, NKS_HISTORY_PROCESS_CPU_PERCENT, NKS_HISTORY_ORDER_AVERAGE, 1, &pending) == NKS_OK
        && pending, "Processes were not ranked");
    {
        StoreResult result(pending, nks_history_store_result_release);
        NksHistoryProcessView view{};
        require(nks_history_store_result_get_processes(result.get(), sizeof(view), &view) == NKS_OK && view.process_count == 1 && view.processes[0].pid == 4243
            && view.processes[0].average[0] == 50.0 && view.processes[0].valid_mask == 1 && view.start_ms == info.first_ms && view.end_ms == info.last_ms
            && !view.truncated, "The ranking is wrong");
    }

    require(nks_history_store_read_gaps(reader.get(), info.first_ms - 60000, info.last_ms, 0, sizeof(gaps[0]), gaps, 4, &count, &truncated) == NKS_OK && count == 1
        && !truncated && gaps[0].start_ms == info.first_ms - 60000 && gaps[0].end_ms == info.first_ms && gaps[0].reason == NKS_HISTORY_GAP_NO_HISTORY,
        "Time before the recording is not a gap without history");
    require(nks_history_store_read_gaps(reader.get(), info.first_ms, info.last_ms, 0, sizeof(gaps[0]), gaps, 0, &count, &truncated) == NKS_INVALID_ARGUMENT
        && nks_history_store_read_gaps(reader.get(), info.first_ms, info.last_ms, 0, sizeof(gaps[0]), gaps, 4, nullptr, &truncated) == NKS_INVALID_ARGUMENT
        && nks_history_store_read_gaps(reader.get(), info.first_ms, info.last_ms, -1, sizeof(gaps[0]), gaps, 4, &count, nullptr) == NKS_INVALID_ARGUMENT,
        "Invalid gap queries were accepted");

    // The monitor feeds the store from its own threads with the series of the in-memory history.
    NksMonitor* monitorRaw{};
    require(nks_monitor_create(NKS_MONITOR_ABI_VERSION, 250, 1, &monitorRaw) == NKS_OK && monitorRaw, "The ABI monitor did not start");
    {
        std::unique_ptr<NksMonitor, decltype(&nks_monitor_destroy)> monitor(monitorRaw, nks_monitor_destroy);
        require(nks_monitor_set_history_store(monitorRaw, writer.get()) == NKS_OK && nks_monitor_set_paused(monitorRaw, 0) == NKS_OK, "The store was not attached");
        bool cpu = false, processor = false, memory = false;
        const auto deadline = std::chrono::steady_clock::now() + 8s;
        while (!(cpu && processor && memory) && std::chrono::steady_clock::now() < deadline) {
            std::this_thread::sleep_for(100ms);
            require(nks_history_store_flush(writer.get(), 10000) == NKS_OK, "The attached store did not flush");
            require(nks_history_store_query_series(reader.get(), info.first_ms, info.first_ms + 120000, &pending) == NKS_OK, "History series were not listed");
            StoreResult result(pending, nks_history_store_result_release);
            NksHistorySeriesView view{};
            require(nks_history_store_result_get_series(result.get(), sizeof(view), &view) == NKS_OK, "The history series view is wrong");
            for (uint32_t i = 0; i < view.count; ++i) {
                const std::wstring id(view.series[i].resource_id.data, view.series[i].resource_id.length);
                cpu = cpu || (id == L"cpu" && view.series[i].channel == 0);
                processor = processor || (id == L"cpu" && view.series[i].channel == 5);
                memory = memory || (id == L"memory" && view.series[i].channel == 0);
            }
        }
        require(cpu && processor && memory, "The monitor did not feed the attached history store");
        require(nks_monitor_set_history_store(monitorRaw, nullptr) == NKS_OK, "The store was not detached");
    }
    const std::wstring memoryId = L"memory";
    key.resource_id = text(memoryId);
    require(nks_history_store_flush(writer.get(), 10000) == NKS_OK
        && nks_history_store_read_series(reader.get(), sizeof(key), &key, info.first_ms, info.first_ms + 120000, sizeof(bucket), &bucket, 1) == NKS_OK
        && bucket.state == NKS_HISTORY_BUCKET_VALID && bucket.average > 1048576.0 && bucket.maximum >= bucket.average, "Memory in use was not recorded by the monitor");

    require(nks_history_store_delete_before(reader.get(), 20311340, sizeof(removed), &removed) == NKS_INVALID_ARGUMENT
        && nks_history_store_delete_before(reader.get(), today, sizeof(removed), &removed) == NKS_OK && removed.deleted_files == 0 && removed.failed_files == 0,
        "Deleting before the first day removed something");
    // The writer keeps its file open without delete sharing, so only its own handle can delete it.
    require(nks_history_store_delete_all(reader.get(), sizeof(removed), &removed) == NKS_OK && removed.deleted_files == 0 && removed.failed_files >= 1,
        "Another handle deleted the file that is being written");
    require(nks_history_store_delete_all(writer.get(), sizeof(removed), &removed) == NKS_OK && removed.deleted_files >= 1 && removed.failed_files == 0
        && removed.deleted_bytes > 64 && nks_history_store_get_info(reader.get(), sizeof(info), &info) == NKS_OK && info.days == 0 && info.bytes == 0,
        "Deleting everything left history behind");
    config.enabled = 0;
    require(nks_history_store_configure(writer.get(), sizeof(config), &config) == NKS_OK
        && nks_history_store_get_status(writer.get(), sizeof(status), &status) == NKS_OK && status.state == NKS_HISTORY_WRITER_OFF, "The history writer did not stop");
}
}

int main()
{
    try { verify(); verifyHistoryStore(); std::cout << checks << " C ABI checks passed\n"; return 0; }
    catch (const std::exception& error) { std::cerr << error.what() << '\n'; return 1; }
}
