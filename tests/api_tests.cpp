#include "interop/monitor_api.h"
#include "interop/process_changes_api.h"
#include <windows.h>
#include <algorithm>
#include <chrono>
#include <iostream>
#include <memory>
#include <stdexcept>
#include <string>
#include <thread>

extern "C" NksResult nks_test_c_version(NksMonitor** result);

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
    require(nks_monitor_set_paused(raw, 0) == NKS_OK, "ABI monitor did not resume");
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
        require(resource.kind <= NKS_RESOURCE_NETWORK && resource.id.length && resource.id.data, "ABI device identity was lost");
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
}

int main()
{
    try { verify(); std::cout << checks << " C ABI checks passed\n"; return 0; }
    catch (const std::exception& error) { std::cerr << error.what() << '\n'; return 1; }
}
