#pragma once

#include "core/hardware.hpp"
#include <windows.h>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <mutex>
#include <optional>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

namespace nks {

enum class DevicePower { working, asleep, unknown };

/// Combines the two documented ways to learn a device's power state without sending it a request: the most recent
/// DEVICE_POWER_STATE the PnP manager recorded for the device node, and GetDevicePowerState on a handle opened
/// without access rights. A low-power answer from either wins; no usable answer is unknown.
DevicePower classifyDevicePower(std::optional<std::uint32_t> nodeState, std::optional<bool> handleOn) noexcept;

enum class DiskMedia { solidState, rotational, unknown };
enum class DiskGuardState { clear, failed, unavailable };
enum class DiskHealthAction {
    query, disabledAfterFailure, disabledByUser, usbBridge, unverifiedController, guardUnavailable, asleep, powerUnknown, idle
};

/// STORAGE_BUS_TYPE of a disk behind a USB bridge.
constexpr std::uint32_t diskBusUsb = 7;

struct DiskHealthInput {
    /// STORAGE_BUS_TYPE as the disk reports it; zero when unknown.
    std::uint32_t busType{};
    /// Service name of the driver of the disk's parent device node; empty when Windows did not report it.
    std::wstring_view controllerService;
    DevicePower power{DevicePower::unknown};
    DiskMedia media{DiskMedia::unknown};
    /// Transfers were counted on the disk since its previous reading.
    bool activity{};
    /// The setting that reads health and temperature at all.
    bool enabled{true};
    /// The setting that also queries controllers outside the verified list.
    bool unverifiedControllers{};
    DiskGuardState guard{DiskGuardState::clear};
    /// The recorded failure happened while this disk was being queried.
    bool failedHere{};
};

struct DiskHealthDecision {
    DiskHealthAction action{};
    /// Czech text shown in place of the reading; empty when the disk is queried.
    const wchar_t* text{L""};
};

/// Decides whether the health and temperature of a disk may be read now. Nothing here touches a device.
DiskHealthDecision decideDiskHealth(const DiskHealthInput& input) noexcept;

/// Age of a kept reading as "45 s", "12 min", "3 h" or "2 d".
std::wstring diskHealthAge(std::chrono::seconds age);

/// What a disk shows when it is not read. A reason that passes by itself (sleep, no activity, a record in use)
/// keeps the last reading and marks it with its age; a sleeping disk shows the reason in place of the old temperature.
/// Any other reason replaces the reading. controller is the driver service shown next to an unverified controller.
std::vector<HardwareFact> diskHealthShown(const DiskHealthDecision& decision, const std::vector<HardwareFact>& reading,
    std::chrono::seconds age, std::wstring_view controller);
/// The reading survives this reason and is shown again by diskHealthShown.
bool diskHealthKeepsReading(DiskHealthAction action) noexcept;

enum class GpuTemperatureAction { query, asleep, powerUnknown };

/// An adapter that is not known to be powered up is not asked for its temperature.
GpuTemperatureAction decideGpuTemperature(DevicePower power) noexcept;

/// The PnP instance id of a device node handle; empty when it cannot be read.
std::wstring deviceInstanceId(unsigned long node);
/// Service name of the driver of the parent of this device instance: the storage controller of a disk.
std::wstring deviceControllerService(const std::wstring& instance);
/// PD_MostRecentPowerState of the device instance, read from the PnP manager; the device itself is not contacted.
std::optional<std::uint32_t> deviceNodePowerState(const std::wstring& instance);

/// Keeps a record on disk of the device a health query is talking to. The record is flushed before the query and
/// removed after it; one that survives a system crash, or a query still out when the round's time is up, switches
/// the reading off until reset() is called. The record is created delete-on-close, so a helper that is merely
/// terminated leaves none. A caller with more rights than the owner of the folder never follows a link there and
/// accepts only records of the exact length and content it writes; whatever else it finds can only keep the reading off.
class DiskHealthGuard {
public:
    static constexpr const wchar_t* markerName = L"disk-health.marker";
    static constexpr const wchar_t* failureName = L"disk-health.off";
    static constexpr std::size_t recordBytes = 37;

    /// directory: absolute path of the product folder of the user; it is created when the first query is recorded.
    /// limit: how long one round of queries may take. It has to stay below the time after which the application gives
    /// up on the helper, so that a query that never returns is recorded before the helper is terminated.
    explicit DiskHealthGuard(std::wstring directory, std::chrono::milliseconds limit = std::chrono::seconds(3));
    ~DiskHealthGuard();
    DiskHealthGuard(const DiskHealthGuard&) = delete;
    DiskHealthGuard& operator=(const DiskHealthGuard&) = delete;

    /// Reads the records in the folder and keeps the folder pinned until finish(). Call it once before each round of queries.
    DiskGuardState refresh();
    DiskGuardState state();
    /// Key of the device a recorded failure belongs to; zero when none is recorded.
    std::uint64_t failedDevice();
    /// Records the device and flushes the record. False means the query must not run: state() is then either no longer
    /// clear, or still clear when the record is in use by another instance or the round has too little time left.
    bool begin(std::uint64_t device);
    /// The query for the device given to begin() has returned.
    void end();
    /// Ends the round: the record is marked idle, removed, and the folder is released.
    void finish();
    /// Forgets a recorded failure; false when a record cannot be removed.
    bool reset();

    /// A key for a device id that says nothing about the device; never zero.
    static std::uint64_t deviceKey(std::wstring_view id) noexcept;
    /// The exact bytes of a record: kind is 'Q' while a query runs, 'I' between queries and 'F' for a recorded failure.
    static std::string record(char kind, std::uint64_t device);

private:
    enum class Folder { held, missing, untrusted };
    Folder pin(bool create);
    void release();
    DiskGuardState evaluate();
    bool writeFailure(std::uint64_t device) const;
    void watch(std::stop_token stop);

    const std::wstring directory;
    const std::chrono::milliseconds limit;
    std::mutex mutex;
    std::condition_variable_any signal;
    DiskGuardState current{DiskGuardState::clear};
    std::uint64_t failed{};
    HANDLE folder{INVALID_HANDLE_VALUE}, marker{INVALID_HANDLE_VALUE};
    std::chrono::steady_clock::time_point deadline{};
    std::uint64_t armedDevice{}, round{};
    bool evaluated{}, tripped{}, armed{};
    std::jthread watchdog;
};

}
