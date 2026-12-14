#pragma once

#include "backup_store.hpp"
#include <string>
#include <string_view>
#include <vector>

namespace nks {

struct ServiceRecoveryAction {
    std::uint32_t type{}, delayMs{};
};

/// The configuration of a service that a backup keeps and a restore recreates. The password of the account is never stored.
struct ServiceConfigBackup {
    std::wstring name, display, description, path, group, account;
    std::vector<std::wstring> dependencies;
    std::uint32_t type{}, start{}, errorControl{};
    bool delayed{};
    /// Recovery: present only when the service has failure actions or a command; the reset period is in seconds.
    bool hasRecovery{};
    std::uint32_t resetSeconds{};
    std::wstring rebootMessage, recoveryCommand;
    bool recoveryOnErrorExit{};
    std::vector<ServiceRecoveryAction> actions;
};

/// Why a service is not offered for deletion.
enum class ServiceRefusal : std::uint32_t { none, driver, essential, windowsBinary };

/// True for the fixed list of Windows services that are never deleted, compared without regard to case.
bool serviceEssential(std::wstring_view name) noexcept;
/// Decides from the configuration alone: every driver, the essential services and every service whose program lies in the Windows folder are refused.
ServiceRefusal serviceDeletionRefusal(const ServiceConfigBackup& config, std::wstring_view windowsDirectory);
/// True when the account needs a password that a backup cannot hold: any account but the built-in ones, virtual accounts and managed service accounts.
bool serviceAccountNeedsPassword(std::wstring_view account) noexcept;

BackupFields serviceBackupFields(const ServiceConfigBackup& config);
/// Reads the fields written by serviceBackupFields; false when a required field is missing or a number is malformed.
bool serviceFromBackupFields(const BackupFields& fields, ServiceConfigBackup& config);

/// Reads the configuration through an open service handle that grants SERVICE_QUERY_CONFIG; returns zero or the Windows error.
DWORD readServiceConfig(SC_HANDLE service, std::wstring_view name, ServiceConfigBackup& config);
/// Writes a backup of the service and deletes it. With dryRun nothing is written or deleted: the refusal and the access to the service are
/// only checked. The result is zero or the Windows error; ERROR_ACCESS_DENIED means the caller is not elevated. running is true when
/// the service was not stopped, so Windows removes it only when it stops. Nothing is deleted when the backup cannot be written.
DWORD deleteService(std::wstring_view name, const std::wstring& backupFolder, bool dryRun, ServiceRefusal& refusal, bool& running, std::wstring& backupFile);
/// Creates the service again from a backup; the backup is removed afterwards. needsPassword is set when the account has to get its password again.
DWORD restoreServiceBackup(const std::wstring& backupFolder, const std::wstring& backupFile, bool& needsPassword);

}
