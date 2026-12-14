#pragma once
#include "monitor_api.h"

#ifdef __cplusplus
#define NKS_BACKUP_NOEXCEPT noexcept
extern "C" {
#else
#define NKS_BACKUP_NOEXCEPT
#endif

#define NKS_BACKUP_ABI_VERSION 1u
typedef struct NksBackupList NksBackupList;

typedef enum NksBackupKind { NKS_BACKUP_STARTUP_REGISTRY = 1, NKS_BACKUP_STARTUP_FILE = 2, NKS_BACKUP_SERVICE = 3 } NksBackupKind;
// Why a service is not deleted: a driver, one of the essential Windows services, or a program in the Windows folder.
typedef enum NksServiceRefusal { NKS_SERVICE_REFUSAL_NONE = 0, NKS_SERVICE_REFUSAL_DRIVER = 1, NKS_SERVICE_REFUSAL_ESSENTIAL = 2, NKS_SERVICE_REFUSAL_WINDOWS = 3 } NksServiceRefusal;
// Bits of the flags that the service calls return.
#define NKS_SERVICE_FLAG_RUNNING 1u         // the service was not stopped, so Windows removes it only when it stops
#define NKS_BACKUP_FLAG_NEEDS_PASSWORD 1u   // the restored service runs under an account whose password has to be entered again

#pragma pack(push, 8)
typedef struct NksBackupItem {
    // file is the bare name of the backup file; name is the value, file or service; detail is the key, folder or display name.
    NksString16 file, name, detail, created;
    uint32_t kind, reserved;
} NksBackupItem;

typedef struct NksBackupView {
    uint32_t abi_version, item_count;
    const NksBackupItem* items;
} NksBackupView;
#pragma pack(pop)

// Lists the backups of %LOCALAPPDATA%\NksTaskMgr\backup, newest first. Reads files, so call it off the UI thread.
NKS_MONITOR_API NksResult __cdecl nks_backup_list(uint32_t abi_version, NksBackupList** result) NKS_BACKUP_NOEXCEPT;
// Strings and items remain valid until the list is released.
NKS_MONITOR_API NksResult __cdecl nks_backup_get_view(const NksBackupList* list, uint32_t view_size, NksBackupView* result) NKS_BACKUP_NOEXCEPT;
NKS_MONITOR_API void __cdecl nks_backup_release(NksBackupList* list) NKS_BACKUP_NOEXCEPT;
// Puts one backup back and removes it. The Windows error is stored on NKS_FAILED; ERROR_ACCESS_DENIED means administrator rights are needed,
// ERROR_ALREADY_EXISTS that the item exists again. flags receives NKS_BACKUP_FLAG_*.
NKS_MONITOR_API NksResult __cdecl nks_backup_restore(const wchar_t* file, uint32_t length, uint32_t* flags, uint32_t* win32_error) NKS_BACKUP_NOEXCEPT;
// Writes a backup of a Run or RunOnce value or of a Startup folder item, then deletes it; scheduled tasks are not deleted.
// Machine-wide items need an elevated caller (ERROR_ACCESS_DENIED otherwise).
NKS_MONITOR_API NksResult __cdecl nks_startup_delete(uint32_t source, const wchar_t* name, uint32_t length, uint32_t* win32_error) NKS_BACKUP_NOEXCEPT;
// Writes a backup of a service, then deletes it. With dry_run nothing changes: refusal and the access to the service are only checked.
// A refused service returns NKS_OK with a refusal other than NKS_SERVICE_REFUSAL_NONE. ERROR_ACCESS_DENIED means administrator rights are needed.
NKS_MONITOR_API NksResult __cdecl nks_service_delete(const wchar_t* name, uint32_t length, int32_t dry_run, uint32_t* refusal, uint32_t* flags,
    uint32_t* win32_error) NKS_BACKUP_NOEXCEPT;

#ifdef __cplusplus
}
#endif
#undef NKS_BACKUP_NOEXCEPT
