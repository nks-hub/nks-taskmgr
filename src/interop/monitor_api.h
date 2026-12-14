#pragma once

#include <stddef.h>
#include <stdint.h>

#ifdef NKS_MONITOR_EXPORTS
#define NKS_MONITOR_API __declspec(dllexport)
#else
#define NKS_MONITOR_API __declspec(dllimport)
#endif
#ifdef __cplusplus
#define NKS_NOEXCEPT noexcept
extern "C" {
#else
#define NKS_NOEXCEPT
#endif

#define NKS_MONITOR_ABI_VERSION 1u

typedef struct NksMonitor NksMonitor;
typedef struct NksFrame NksFrame;

typedef enum NksResult {
    NKS_OK = 0, NKS_NO_DATA = 1, NKS_INVALID_ARGUMENT = 2,
    NKS_ABI_MISMATCH = 3, NKS_OUT_OF_MEMORY = 4, NKS_FAILED = 5
} NksResult;

typedef enum NksSampleState {
    NKS_SAMPLE_VALID = 0, NKS_SAMPLE_FIRST = 1, NKS_SAMPLE_UNAVAILABLE = 2,
    NKS_SAMPLE_ACCESS_DENIED = 3, NKS_SAMPLE_UNSUPPORTED = 4, NKS_SAMPLE_STALE = 5,
    NKS_SAMPLE_ERROR = 6, NKS_SAMPLE_GAP = 7
} NksSampleState;

typedef enum NksFrameFlag {
    NKS_PROCESS_DATA = 1, NKS_RESOURCE_DATA = 2,
    NKS_PROCESS_ERROR_CHANGED = 4, NKS_RESOURCE_ERROR_CHANGED = 8
} NksFrameFlag;

typedef enum NksGenerationKind {
    NKS_GENERATION_MISSING = 0, NKS_GENERATION_CREATION_TIME = 1, NKS_GENERATION_SEQUENCE_NUMBER = 2
} NksGenerationKind;

typedef enum NksResourceKind {
    NKS_RESOURCE_CPU = 0, NKS_RESOURCE_MEMORY = 1, NKS_RESOURCE_DISK = 2,
    NKS_RESOURCE_GPU = 3, NKS_RESOURCE_NETWORK = 4, NKS_RESOURCE_BATTERY = 5
} NksResourceKind;

typedef enum NksMetricSource {
    NKS_SOURCE_NATIVE_PROCESS = 0, NKS_SOURCE_PROCESSOR_TIME = 1, NKS_SOURCE_PERFORMANCE_INFO = 2,
    NKS_SOURCE_PERFORMANCE_COUNTER = 3, NKS_SOURCE_NETWORK_INTERFACE = 4, NKS_SOURCE_DXGI = 5, NKS_SOURCE_GPU_ADAPTER = 6,
    NKS_SOURCE_PROCESS_EXTENSION = 7, NKS_SOURCE_BATTERY = 8
} NksMetricSource;

// Values match WTS_CONNECTSTATE_CLASS. UNKNOWN marks a session known only from its processes.
typedef enum NksSessionState {
    NKS_SESSION_ACTIVE = 0, NKS_SESSION_CONNECTED = 1, NKS_SESSION_CONNECT_QUERY = 2, NKS_SESSION_SHADOW = 3,
    NKS_SESSION_DISCONNECTED = 4, NKS_SESSION_IDLE = 5, NKS_SESSION_LISTEN = 6, NKS_SESSION_RESET = 7,
    NKS_SESSION_DOWN = 8, NKS_SESSION_INIT = 9, NKS_SESSION_UNKNOWN = 10
} NksSessionState;

typedef enum NksSessionProtocol {
    NKS_SESSION_CONSOLE = 0, NKS_SESSION_ICA = 1, NKS_SESSION_RDP = 2, NKS_SESSION_PROTOCOL_UNKNOWN = 3
} NksSessionProtocol;

#pragma pack(push, 8)
typedef struct NksString16 {
    const wchar_t* data;
    uint32_t length;
    uint32_t reserved;
} NksString16;

typedef struct NksMetric {
    double value;
    uint32_t state;
    uint32_t source;
} NksMetric;

#define NKS_PROCESS_SUSPENDED 1u
#define NKS_PROCESS_EFFICIENCY 2u

typedef struct NksProcess {
    // Legacy wall-clock metadata. Use nks_frame_get_boot_data for identity.
    uint64_t boot_time;
    uint32_t pid, parent_pid;
    uint64_t generation;
    // flags: NKS_PROCESS_SUSPENDED when every thread of the process waits suspended.
    uint32_t generation_kind, threads, handles, flags;
    uint64_t working_set_bytes, private_bytes;
    uint64_t kernel_100ns, user_100ns, read_io_bytes, write_io_bytes;
    NksMetric cpu_percent, read_io_bytes_per_second, write_io_bytes_per_second;
    NksString16 name;
} NksProcess;

typedef struct NksProcessor {
    uint32_t group, index;
    uint64_t kernel_100ns, user_100ns, idle_100ns;
    NksMetric cpu_percent;
} NksProcessor;

typedef struct NksMemory {
    uint64_t physical_bytes, available_bytes, committed_bytes, commit_limit_bytes;
    uint64_t cache_bytes, paged_pool_bytes, nonpaged_pool_bytes;
    uint64_t page_file_bytes, page_file_used_bytes, page_file_peak_bytes, installed_bytes;
    uint32_t state, page_file_state;
    // Memory composition: modified, standby and free page lists (list_state); in use is the rest of physical_bytes.
    uint64_t modified_bytes, standby_bytes, free_bytes, compressed_bytes;
    uint32_t list_state, compressed_state;
} NksMemory;

typedef struct NksProcessData {
    int64_t measured_at_ns, wall_time_unix_ns;
    int64_t collection_ns, query_ns, parse_ns, system_ns;
    uint32_t logical_processors, processor_state;
    NksMetric cpu_percent;
    NksString16 cpu_model;
    NksMemory memory;
    const NksProcess* processes;
    uint32_t process_count, processor_count;
    const NksProcessor* processors;
} NksProcessData;

typedef struct NksResource {
    uint32_t kind, reserved;
    NksString16 id, title, description, status;
    NksMetric primary, secondary, tertiary;
    double capacity;
} NksResource;

// NksResourceData.flags. REQUESTED: the sample was collected with disk health reading switched on.
// FAILED: the reading is off because an earlier query did not return or took the system down; it stays off until
// nks_monitor_set_disk_health turns NKS_DISK_HEALTH_READ off and on again.
#define NKS_RESOURCE_DISK_HEALTH_REQUESTED 1u
#define NKS_RESOURCE_DISK_HEALTH_FAILED 2u

typedef struct NksResourceData {
    int64_t measured_at_ns;
    uint32_t disk_counters_available, gpu_counters_available;
    const NksResource* resources;
    // flags took the place of a reserved field that was always zero.
    uint32_t resource_count, flags;
} NksResourceData;

typedef struct NksFrameView {
    uint32_t abi_version, flags;
    int64_t read_at_ns;
    NksString16 process_error, resource_error;
    NksProcessData processes;
    NksResourceData resources;
} NksFrameView;

typedef struct NksGpuEngine {
    NksString16 id, name;
    NksMetric utilization;
} NksGpuEngine;

typedef struct NksGpu {
    NksString16 resource_id;
    double shared_capacity;
    NksMetric temperature;
    const NksGpuEngine* engines;
    uint32_t engine_count, reserved;
} NksGpu;

typedef struct NksGpuData {
    const NksGpu* gpus;
    uint32_t gpu_count, reserved;
} NksGpuData;

// Sensors beyond the temperature that nks_frame_get_gpu_data carries, one entry per adapter in the order of the GPU data.
// power_percent is the draw in percent of the board power limit; the clocks are in MHz. A value the driver does not offer has
// a state other than VALID and no value: unavailable is not zero.
typedef struct NksGpuSensors {
    NksString16 resource_id;
    NksMetric fan_rpm, fan_percent, power_percent, engine_clock_mhz, memory_clock_mhz;
} NksGpuSensors;

typedef enum NksBatteryState {
    NKS_BATTERY_UNKNOWN = 0, NKS_BATTERY_CHARGING = 1, NKS_BATTERY_DISCHARGING = 2, NKS_BATTERY_NOT_CHARGING = 3
} NksBatteryState;
#define NKS_BATTERY_ON_LINE 1u
#define NKS_BATTERY_CRITICAL 2u

// One entry per resource of kind NKS_RESOURCE_BATTERY, with the same resource_id. The charge in percent is the primary metric
// of the resource and the rate in watts (always positive, the direction is state) the secondary one. remaining_seconds is the
// time to empty while discharging and to full while charging. Capacities are in watt-hours; flags are NKS_BATTERY_*.
typedef struct NksBattery {
    NksString16 resource_id;
    uint32_t state, flags;
    NksMetric remaining_seconds, wear_percent, cycle_count, full_charge_watt_hours, design_watt_hours;
} NksBattery;

#define NKS_PROCESSOR_EFFICIENCY_UNKNOWN 0xffffu

// cpu_power_watts: package power from the Windows Energy Meter counters, unavailable where Windows has none.
// processor_efficiency is parallel to NksProcessData.processors: the EfficiencyClass of the core of each processor, higher is
// faster, or NKS_PROCESSOR_EFFICIENCY_UNKNOWN. More than one distinct class among the known ones is a hybrid processor.
typedef struct NksSensorData {
    NksMetric cpu_power_watts;
    const NksGpuSensors* gpus;
    uint32_t gpu_count, reserved;
    const NksBattery* batteries;
    uint32_t battery_count, reserved2;
    const uint16_t* processor_efficiency;
    uint32_t processor_count, reserved3;
} NksSensorData;

typedef struct NksHardwareFact {
    NksString16 resource_id, name, value;
} NksHardwareFact;

typedef struct NksHardwareData {
    const NksHardwareFact* facts;
    uint32_t fact_count, reserved;
} NksHardwareData;

// Bytes since the monitor first observed the adapter, from cumulative interface counters.
// started_at_ns uses the frame's monotonic clock; started_at_unix_ns uses the Unix epoch.
typedef struct NksNetworkTransfer {
    NksString16 resource_id;
    uint64_t received_bytes, sent_bytes;
    int64_t started_at_ns, started_at_unix_ns;
    uint32_t state, reserved;
} NksNetworkTransfer;

typedef struct NksNetworkTransferData {
    const NksNetworkTransfer* adapters;
    uint32_t adapter_count, reserved;
} NksNetworkTransferData;

typedef struct NksBootData {
    uint64_t low, high;
    uint32_t state, reserved;
} NksBootData;

typedef struct NksProcessCreation {
    uint32_t pid, generation_kind;
    uint64_t generation, created_100ns;
    uint32_t state, reserved;
} NksProcessCreation;

typedef struct NksProcessCreationData {
    const NksProcessCreation* processes;
    uint32_t process_count, reserved;
} NksProcessCreationData;

// Counters of the Details tab from the same SystemProcessInformation pass, parallel to NksProcessData.processes.
// base_priority is the KPRIORITY of the process (4 idle, 6 below normal, 8 normal, 10 above normal, 13 high, 24 realtime class).
typedef struct NksProcessExtra {
    uint32_t pid, generation_kind;
    uint64_t generation;
    uint64_t private_working_set_bytes, peak_working_set_bytes, paged_pool_bytes, nonpaged_pool_bytes;
    uint64_t read_operations, write_operations, other_operations;
    uint32_t page_faults, session_id;
    int32_t base_priority, reserved;
} NksProcessExtra;

// Counters of the block that Windows 11 24H2 and later append to each process entry, parallel to NksProcessData.processes.
// Unless state is VALID the block was missing or not trusted and no field carries a value: unavailable is not zero.
// disk_* count storage devices only, without pipes and the network; network_bytes sums received and sent bytes.
// The rates come from two snapshots: FIRST for a process seen for the first time, GAP after a counter went backwards.
typedef struct NksProcessExtension {
    uint64_t disk_read_bytes, disk_write_bytes, context_switches, network_bytes, sequence_number;
    NksMetric disk_read_bytes_per_second, disk_write_bytes_per_second, network_bytes_per_second, context_switches_per_second;
    uint32_t state, reserved;
} NksProcessExtension;

// extensions was appended later. A caller that passes NKS_PROCESS_EXTRA_DATA_SIZE_V1 gets the fields before it and no more.
typedef struct NksProcessExtraData {
    const NksProcessExtra* processes;
    uint32_t process_count, reserved;
    const NksProcessExtension* extensions;
} NksProcessExtraData;
#define NKS_PROCESS_EXTRA_DATA_SIZE_V1 16u

typedef struct NksProcessIdentityData {
    uint64_t boot_low, boot_high;
    uint32_t pid, generation_kind;
    uint64_t generation;
    uint32_t state, reserved;
} NksProcessIdentityData;

// Sum over a session's processes. known counts members with a current sample; known < process_count is a lower bound.
typedef struct NksSessionSum {
    double value;
    uint32_t known, overflow;
} NksSessionSum;

// info_state covers user, domain and protocol (first failure wins); ACCESS_DENIED means the caller may not query that session.
// station is the window station name (Console, RDP-Tcp#N); client is the remote client name, empty for the console.
typedef struct NksSession {
    uint32_t session_id, state, protocol, info_state;
    NksString16 user, domain, station, client;
    uint32_t process_count, reserved;
    NksSessionSum cpu_percent, working_set_bytes, private_bytes, io_bytes_per_second;
} NksSession;

// process_sessions is parallel to NksProcessData.processes. state reports the WTS enumeration itself.
typedef struct NksSessionData {
    const NksSession* sessions;
    const uint32_t* process_sessions;
    uint32_t session_count, process_count;
    uint32_t state, reserved;
} NksSessionData;
#pragma pack(pop)

// String lengths count UTF-16 code units. Arrays and strings live until the final frame release.
// A frame retains its snapshots even after its monitor has been destroyed.
NKS_MONITOR_API NksResult __cdecl nks_monitor_create(uint32_t abi_version, uint32_t interval_ms, int32_t paused, NksMonitor** result) NKS_NOEXCEPT;
NKS_MONITOR_API void __cdecl nks_monitor_destroy(NksMonitor* monitor) NKS_NOEXCEPT;
NKS_MONITOR_API NksResult __cdecl nks_monitor_set_paused(NksMonitor* monitor, int32_t paused) NKS_NOEXCEPT;
NKS_MONITOR_API NksResult __cdecl nks_monitor_set_interval(NksMonitor* monitor, uint32_t interval_ms) NKS_NOEXCEPT;
NKS_MONITOR_API NksResult __cdecl nks_monitor_set_cpu_sensors(NksMonitor* monitor, uint32_t enabled) NKS_NOEXCEPT;
// flags: NKS_DISK_HEALTH_READ reads the health and temperature of disks, NKS_DISK_HEALTH_UNVERIFIED_CONTROLLERS also on
// storage controller drivers outside the verified list. A new monitor starts with NKS_DISK_HEALTH_READ alone.
// A call that turns NKS_DISK_HEALTH_READ from off to on also clears a recorded failure. Call it from one thread.
#define NKS_DISK_HEALTH_READ 1u
#define NKS_DISK_HEALTH_UNVERIFIED_CONTROLLERS 2u
NKS_MONITOR_API NksResult __cdecl nks_monitor_set_disk_health(NksMonitor* monitor, uint32_t flags) NKS_NOEXCEPT;
NKS_MONITOR_API NksResult __cdecl nks_monitor_set_background(NksMonitor* monitor, uint32_t background) NKS_NOEXCEPT;
// event is a Win32 event handle that the caller owns. The monitor sets it after every published process or resource sample,
// so a reader can wait for data instead of polling nks_monitor_read. NULL detaches the event; once the call returns, no
// thread of the monitor uses the old handle, so the caller may close it. The monitor never resets the event.
NKS_MONITOR_API NksResult __cdecl nks_monitor_set_wake_event(NksMonitor* monitor, void* event) NKS_NOEXCEPT;
NKS_MONITOR_API NksResult __cdecl nks_monitor_read(NksMonitor* monitor, NksFrame** result) NKS_NOEXCEPT;
NKS_MONITOR_API NksResult __cdecl nks_frame_get_view(const NksFrame* frame, uint32_t view_size, NksFrameView* result) NKS_NOEXCEPT;
NKS_MONITOR_API NksResult __cdecl nks_frame_get_gpu_data(const NksFrame* frame, uint32_t data_size, NksGpuData* result) NKS_NOEXCEPT;
NKS_MONITOR_API NksResult __cdecl nks_frame_get_sensor_data(const NksFrame* frame, uint32_t data_size, NksSensorData* result) NKS_NOEXCEPT;
NKS_MONITOR_API NksResult __cdecl nks_frame_get_hardware_data(const NksFrame* frame, uint32_t data_size, NksHardwareData* result) NKS_NOEXCEPT;
// A state other than VALID means this frame has no counter for the adapter; the byte fields then keep the last known totals.
NKS_MONITOR_API NksResult __cdecl nks_frame_get_network_transfer_data(const NksFrame* frame, uint32_t data_size, NksNetworkTransferData* result) NKS_NOEXCEPT;
NKS_MONITOR_API NksResult __cdecl nks_frame_get_boot_data(const NksFrame* frame, uint32_t data_size, NksBootData* result) NKS_NOEXCEPT;
// Creation times are independent of generation_kind. A missing time has state UNAVAILABLE and value zero.
NKS_MONITOR_API NksResult __cdecl nks_frame_get_process_creation_data(const NksFrame* frame, uint32_t data_size, NksProcessCreationData* result) NKS_NOEXCEPT;
NKS_MONITOR_API NksResult __cdecl nks_frame_get_process_extra_data(const NksFrame* frame, uint32_t data_size, NksProcessExtraData* result) NKS_NOEXCEPT;
// Builds the session list on the first call for a frame from a process-wide WTS cache; the idle process (PID 0) is not part
// of any session sum. Sessions without a logged-on user (session 0, listeners) and their processes are left out.
NKS_MONITOR_API NksResult __cdecl nks_frame_get_session_data(const NksFrame* frame, uint32_t data_size, NksSessionData* result) NKS_NOEXCEPT;
// Drops the cached WTS session list, for example on WM_WTSSESSION_CHANGE; the next frame queries WTS again.
NKS_MONITOR_API void __cdecl nks_sessions_invalidate(void) NKS_NOEXCEPT;
// The caller retains ownership of the process HANDLE. VALID verifies that held object, not action permissions or continued liveness.
NKS_MONITOR_API NksResult __cdecl nks_process_query_identity(void* process_handle, uint32_t generation_kind, uint32_t data_size, NksProcessIdentityData* result) NKS_NOEXCEPT;
NKS_MONITOR_API void __cdecl nks_frame_retain(NksFrame* frame) NKS_NOEXCEPT;
NKS_MONITOR_API void __cdecl nks_frame_release(NksFrame* frame) NKS_NOEXCEPT;
// measured_at_ns and read_at_ns use this clock; wall_time_unix_ns uses the Unix epoch.
NKS_MONITOR_API int64_t __cdecl nks_monotonic_now_ns(void) NKS_NOEXCEPT;

#ifdef __cplusplus
}
#endif
#undef NKS_NOEXCEPT
