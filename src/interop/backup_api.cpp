#include "backup_api.h"
#include "startup_api.h"
#include "collectors/backup_store.hpp"
#include "collectors/service_backup.hpp"
#include "collectors/startup_items.hpp"
#include <memory>
#include <new>

struct NksBackupList {
    std::vector<nks::BackupEntry> source;
    std::vector<NksBackupItem> items;
    NksBackupView view{};
};

static_assert(sizeof(NksBackupItem) == 88 && sizeof(NksBackupView) == 16);

namespace {
NksString16 string(const std::wstring& value) { return {value.data(), static_cast<uint32_t>(value.size()), 0}; }
}

NksResult __cdecl nks_backup_list(uint32_t version, NksBackupList** result) noexcept
{
    if (!result) return NKS_INVALID_ARGUMENT;
    *result = nullptr;
    if (version != NKS_BACKUP_ABI_VERSION) return NKS_ABI_MISMATCH;
    try {
        auto list = std::make_unique<NksBackupList>();
        list->source = nks::listBackups(nks::defaultBackupFolder());
        list->items.reserve(list->source.size());
        for (const auto& entry : list->source)
            list->items.push_back({string(entry.file), string(entry.name), string(entry.detail), string(entry.created), string(entry.account), static_cast<uint32_t>(entry.kind),
                entry.machineWide ? NKS_BACKUP_ITEM_MACHINE_WIDE : 0u});
        list->view = {NKS_BACKUP_ABI_VERSION, static_cast<uint32_t>(list->items.size()), list->items.data()};
        *result = list.release();
        return NKS_OK;
    } catch (const std::bad_alloc&) { return NKS_OUT_OF_MEMORY; }
    catch (...) { return NKS_FAILED; }
}

NksResult __cdecl nks_backup_get_view(const NksBackupList* list, uint32_t size, NksBackupView* result) noexcept
{
    if (!list || !result) return NKS_INVALID_ARGUMENT;
    if (size != sizeof(NksBackupView)) return NKS_ABI_MISMATCH;
    *result = list->view;
    return NKS_OK;
}

void __cdecl nks_backup_release(NksBackupList* list) noexcept { delete list; }

NksResult __cdecl nks_backup_restore(const wchar_t* file, uint32_t length, uint32_t* flags, uint32_t* win32Error) noexcept
{
    if (!flags || !win32Error) return NKS_INVALID_ARGUMENT;
    *flags = 0; *win32Error = 0;
    if (!file || !length || length > 150) return NKS_INVALID_ARGUMENT;
    try {
        const std::wstring name(file, length), folder = nks::defaultBackupFolder();
        nks::BackupKind kind{};
        std::wstring created;
        nks::BackupFields fields;
        if (!nks::readBackupFile(folder, name, kind, created, fields)) { *win32Error = ERROR_INVALID_DATA; return NKS_FAILED; }
        if (kind == nks::BackupKind::service) {
            bool needsPassword = false;
            *win32Error = nks::restoreServiceBackup(folder, name, needsPassword);
            if (needsPassword) *flags |= NKS_BACKUP_FLAG_NEEDS_PASSWORD;
        } else *win32Error = nks::restoreStartupBackup(nks::defaultStartupLocations(), folder, name);
        return *win32Error ? NKS_FAILED : NKS_OK;
    } catch (const std::bad_alloc&) { return NKS_OUT_OF_MEMORY; }
    catch (...) { return NKS_FAILED; }
}

NksResult __cdecl nks_startup_delete(uint32_t source, const wchar_t* name, uint32_t length, uint32_t* win32Error) noexcept
{
    if (!win32Error) return NKS_INVALID_ARGUMENT;
    *win32Error = 0;
    if (!name || !length || length > 16383
        || (source != NKS_STARTUP_USER_RUN && source != NKS_STARTUP_USER_RUN_ONCE && source != NKS_STARTUP_MACHINE_RUN && source != NKS_STARTUP_MACHINE_RUN_ONCE
            && source != NKS_STARTUP_MACHINE_RUN32 && source != NKS_STARTUP_MACHINE_RUN_ONCE32 && source != NKS_STARTUP_USER_FOLDER && source != NKS_STARTUP_COMMON_FOLDER)) return NKS_INVALID_ARGUMENT;
    try {
        std::wstring backup;
        *win32Error = nks::deleteStartupItem(nks::defaultStartupLocations(), static_cast<nks::StartupSource>(source), std::wstring_view(name, length), nks::defaultBackupFolder(), backup);
        return *win32Error ? NKS_FAILED : NKS_OK;
    } catch (const std::bad_alloc&) { return NKS_OUT_OF_MEMORY; }
    catch (...) { return NKS_FAILED; }
}

NksResult __cdecl nks_service_delete(const wchar_t* name, uint32_t length, int32_t dryRun, uint32_t* refusal, uint32_t* flags, uint32_t* win32Error) noexcept
{
    if (!refusal || !flags || !win32Error) return NKS_INVALID_ARGUMENT;
    *refusal = 0; *flags = 0; *win32Error = 0;
    if (!name || !length || length > 256) return NKS_INVALID_ARGUMENT;
    try {
        nks::ServiceRefusal reason{};
        bool running = false;
        std::wstring backup;
        *win32Error = nks::deleteService(std::wstring_view(name, length), nks::defaultBackupFolder(), dryRun != 0, reason, running, backup);
        *refusal = static_cast<uint32_t>(reason);
        if (running) *flags |= NKS_SERVICE_FLAG_RUNNING;
        return *win32Error ? NKS_FAILED : NKS_OK;
    } catch (const std::bad_alloc&) { return NKS_OUT_OF_MEMORY; }
    catch (...) { return NKS_FAILED; }
}
