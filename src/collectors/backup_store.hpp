#pragma once

#include <windows.h>
#include <cstdint>
#include <span>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

namespace nks {

/// What a backup file holds: a registry startup value, a file of a Startup folder, or the configuration of a service.
enum class BackupKind : std::uint32_t { startupRegistry = 1, startupFile = 2, service = 3 };

/// The fields of one backup file in the order they were written; a key may repeat or carry an index such as "dependency.1".
struct BackupFields {
    std::vector<std::pair<std::wstring, std::wstring>> list;
    void add(std::wstring key, std::wstring value) { list.emplace_back(std::move(key), std::move(value)); }
    /// The first value of the key, or null.
    const std::wstring* find(std::wstring_view key) const noexcept;
    /// The value of the key, or empty when it is missing.
    std::wstring get(std::wstring_view key) const;
};

/// One backup in the folder as the restore list shows it.
/// detail is what restoring would start or put in place: the command line of a service, the data of a registry item, the folder of a file.
/// account is the account of a service. machineWide marks a service and everything that runs for all users.
struct BackupEntry {
    std::wstring file, name, detail, created, account;
    BackupKind kind{};
    bool machineWide{};
};

/// "%LOCALAPPDATA%\NksTaskMgr\backup"; empty when the profile folder is unknown.
std::wstring defaultBackupFolder();
/// Backup files end in this extension.
inline constexpr wchar_t backupExtension[] = L".nksbackup";

/// Creates the folder with its parents when it is missing and proves that a folder is there; returns zero or the Windows error.
DWORD ensureDirectory(const std::wstring& folder);

/// Lower-case hexadecimal text of the bytes, and back; unhex fails on an odd length or a non-hex character.
std::wstring toHex(std::span<const std::uint8_t> bytes);
bool fromHex(std::wstring_view text, std::vector<std::uint8_t>& bytes);

/// The UTF-8 text of a backup: a title line, "format=1", the kind, the UTC time "created" and the fields. Backslash, CR and LF in a value are escaped.
/// Fails (empty result) when a text cannot be written as UTF-8, for example a lone surrogate.
std::string serializeBackup(BackupKind kind, std::wstring_view created, const BackupFields& fields);
/// The reverse; false for a text of another format, a missing kind or a malformed line.
bool parseBackup(std::string_view text, BackupKind& kind, std::wstring& created, BackupFields& fields);
/// "2026-12-14T10:15:30Z" and the same without separators for the file name.
std::wstring backupTimestamp(const SYSTEMTIME& time, bool forFile);
/// True for a bare file name of a backup: no path, no stream, the right extension.
bool backupFileNameValid(std::wstring_view file);

/// Writes the text as a new file of the folder, named from the time and the stem, and reads it back to prove it is intact.
/// The file is written under a temporary name and renamed, so a file with the final name is always complete. Never replaces a file.
DWORD writeBackupFile(const std::wstring& folder, std::wstring_view stem, const SYSTEMTIME& time, const std::string& text, std::wstring& file);
/// Reads and parses one backup file of the folder; false when the name is not a bare backup name, the file is missing, too large or malformed.
bool readBackupFile(const std::wstring& folder, const std::wstring& file, BackupKind& kind, std::wstring& created, BackupFields& fields);
/// The valid backups of the folder, newest first; damaged or foreign files are skipped.
std::vector<BackupEntry> listBackups(const std::wstring& folder);
/// Removes a backup file and the file copy that belongs to it, if any.
void removeBackup(const std::wstring& folder, const std::wstring& file);

}
