#pragma once

#include <windows.h>
#include <array>
#include <cstdint>
#include <span>
#include <string>
#include <string_view>
#include <vector>

namespace nks {

enum class StartupSource : std::uint32_t {
    userRun, userRunOnce, machineRun, machineRunOnce, machineRun32, machineRunOnce32, userFolder, commonFolder, scheduledTask
};
enum class StartupState : std::uint32_t { enabled, disabled, runOnce };

struct StartupApproval {
    bool disabled{};
    std::uint64_t changed{};
};

struct StartupItem {
    StartupSource source{};
    StartupState state{};
    std::uint64_t changed{};
    std::wstring name, command, location, target;
};

/// Registry roots and startup folders read by the inventory; tests substitute a temporary HKCU subkey and folders.
struct StartupLocations {
    HKEY user{HKEY_CURRENT_USER}, machine{HKEY_LOCAL_MACHINE};
    std::wstring userFolder, commonFolder;
    /// Task Scheduler tasks with a logon or boot trigger outside \Microsoft; tests leave it off.
    bool scheduledTasks{};
};

StartupLocations defaultStartupLocations();
/// Windows treats a missing or short StartupApproved value as enabled and an odd first byte as disabled.
StartupApproval parseStartupApproved(std::span<const std::uint8_t> value);
/// Builds the 12-byte value Windows writes: flag byte, three zero bytes, FILETIME of disabling (zero when enabled).
std::array<std::uint8_t, 12> startupApprovedValue(std::span<const std::uint8_t> previous, bool enabled, std::uint64_t now);
/// Extracts the executable from a Run command the way CreateProcess resolves an unquoted image path.
std::wstring startupTarget(std::wstring_view command);
std::vector<StartupItem> readStartupItems(const StartupLocations& locations);
/// Changes Run values and Startup folder items through StartupApproved and scheduled tasks through Task Scheduler; never deletes anything.
DWORD setStartupItemEnabled(const StartupLocations& locations, StartupSource source, std::wstring_view name, bool enabled);

/// Where a registry startup source keeps its values: the root key, the path below it, the name of its StartupApproved value
/// (empty for RunOnce) and the readable key such as "HKCU\\Software\\...\\Run".
struct StartupRegistryPlace {
    HKEY root{};
    std::wstring path, approved, label;
};
bool startupRegistryPlace(const StartupLocations& locations, StartupSource source, StartupRegistryPlace& place);
/// Deletes a Run or RunOnce value, or a file of a Startup folder (also its StartupApproved mark), after a backup file with everything
/// needed to put it back was written to the folder and read back. Nothing is deleted when the backup cannot be written; a deletion Windows
/// refuses removes the backup again. Machine-wide items need an elevated caller (ERROR_ACCESS_DENIED otherwise); tasks are not deleted
/// (ERROR_NOT_SUPPORTED). Returns zero or the Windows error; the name of the backup file is stored on success.
DWORD deleteStartupItem(const StartupLocations& locations, StartupSource source, std::wstring_view name, const std::wstring& backupFolder, std::wstring& backupFile);
/// Puts a startup backup back: the value with its type and data, or the file, and its StartupApproved mark; removes the backup afterwards.
/// An item that exists again is not replaced (ERROR_ALREADY_EXISTS). Returns zero or the Windows error.
DWORD restoreStartupBackup(const StartupLocations& locations, const std::wstring& backupFolder, const std::wstring& backupFile);

}
