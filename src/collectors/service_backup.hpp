#pragma once

#include "backup_store.hpp"
#include <string>
#include <string_view>
#include <vector>

namespace nks {

/// One value of a registry key as it is stored: its name (empty for the default value), type and raw data.
struct RegistryValueCopy {
    std::uint32_t key{};
    std::wstring name;
    std::uint32_t type{};
    std::vector<std::uint8_t> data;
    bool operator==(const RegistryValueCopy&) const = default;
};
/// A registry key with all its subkeys and values. keys[0] is the key itself (relative path empty), the others are relative paths with
/// backslashes; a value names the index of its key.
struct RegistryTree {
    std::vector<std::wstring> keys;
    std::vector<RegistryValueCopy> values;
    bool operator==(const RegistryTree&) const = default;
};
/// What a copy of a key tree may hold; a key with more is not copied at all.
struct RegistryTreeLimits {
    std::size_t keys{2000}, values{20000}, bytes{2u << 20};
    unsigned depth{24};
};
/// Copies the key at path below root with everything in it; returns zero, ERROR_FILE_TOO_LARGE when a limit is passed, or the Windows error
/// of whatever could not be read. A tree that is not read whole is never returned as success.
DWORD captureRegistryTree(HKEY root, const std::wstring& path, RegistryTree& tree, const RegistryTreeLimits& limits = {});
/// Writes the keys and values of a tree below path of root, creating what is missing. With serviceKey the values and subkeys that the service
/// manager owns are left out; see serviceOwnedValue. Returns zero or the Windows error.
DWORD writeRegistryTree(HKEY root, const std::wstring& path, const RegistryTree& tree, bool serviceKey);
/// True for the values of a service key that CreateService and ChangeServiceConfig own, and for the subkeys the service manager keeps (Security, TriggerInfo).
bool serviceOwnedValue(std::wstring_view name) noexcept;
bool serviceOwnedSubkey(std::wstring_view name) noexcept;

struct ServiceTriggerItem {
    std::uint32_t type{};
    std::vector<std::uint8_t> data;
    bool operator==(const ServiceTriggerItem&) const = default;
};
/// One trigger of a service: type, action, the subtype GUID in text form (empty for none) and its data items.
struct ServiceTrigger {
    std::uint32_t type{}, action{};
    std::wstring subtype;
    std::vector<ServiceTriggerItem> items;
    bool operator==(const ServiceTrigger&) const = default;
};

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
    /// The rest of what the service manager keeps: the service SID type, the required privileges, the pre-shutdown time in milliseconds,
    /// the triggers and the owner, group and discretionary access list in SDDL form.
    std::uint32_t sidType{}, preshutdownMs{};
    std::vector<std::wstring> privileges;
    std::vector<ServiceTrigger> triggers;
    std::wstring security;
    /// Everything below the service key in the registry.
    RegistryTree tree;
};

/// Why a service is not offered for deletion.
/// userService: a per-user service or one of its instances, which Windows makes for each sign-in. unreadable: the configuration could not be
/// read whole. tooLarge: the key of the service holds more than a backup keeps.
enum class ServiceRefusal : std::uint32_t { none, driver, essential, windowsBinary, userService, unreadable, tooLarge };

/// True for the fixed list of Windows services that are never deleted, compared without regard to case.
bool serviceEssential(std::wstring_view name) noexcept;
/// Decides from the configuration alone: every driver, the essential services and every service whose program lies in the Windows folder are refused.
ServiceRefusal serviceDeletionRefusal(const ServiceConfigBackup& config, std::wstring_view windowsDirectory);
/// True when the account needs a password that a backup cannot hold: any account but the built-in ones, virtual accounts and managed service accounts.
bool serviceAccountNeedsPassword(std::wstring_view account) noexcept;

BackupFields serviceBackupFields(const ServiceConfigBackup& config);
/// Reads the fields written by serviceBackupFields; false when a required field is missing or a number is malformed.
bool serviceFromBackupFields(const BackupFields& fields, ServiceConfigBackup& config);

/// Reads the configuration through an open service handle that grants SERVICE_QUERY_CONFIG and READ_CONTROL; returns zero or the Windows
/// error. With complete the service SID type, privileges, pre-shutdown time, triggers and security descriptor are read too, and a part that
/// cannot be read fails the call; without it only what the rules of deletion need is read. The registry tree is read by captureRegistryTree.
DWORD readServiceConfig(SC_HANDLE service, std::wstring_view name, ServiceConfigBackup& config, bool complete = true);
/// Writes a backup of the service and deletes it. With dryRun nothing is written or deleted: the refusal and the access to the service are
/// only checked. The result is zero or the Windows error; ERROR_ACCESS_DENIED means the caller is not elevated. running is true when
/// the service was not stopped, so Windows removes it only when it stops. Nothing is deleted when the backup cannot be written.
DWORD deleteService(std::wstring_view name, const std::wstring& backupFolder, bool dryRun, ServiceRefusal& refusal, bool& running, std::wstring& backupFile);
/// Creates the service again from a backup; the backup is removed afterwards. needsPassword is set when the account has to get its password again.
DWORD restoreServiceBackup(const std::wstring& backupFolder, const std::wstring& backupFile, bool& needsPassword);

}
