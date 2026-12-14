#include "startup_items.hpp"
#include "backup_store.hpp"
#include <algorithm>
#include <cwchar>
#include <cwctype>

namespace nks {
namespace {

constexpr wchar_t approvedPath[] = L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\StartupApproved\\";
constexpr std::uint64_t maximumCopyBytes = 64ull << 20;

struct Key {
    HKEY value{};
    ~Key() { if (value) RegCloseKey(value); }
};

struct Token { StartupSource source; const wchar_t* text; };
constexpr Token tokens[] = {
    {StartupSource::userRun, L"user-run"}, {StartupSource::userRunOnce, L"user-run-once"}, {StartupSource::machineRun, L"machine-run"},
    {StartupSource::machineRunOnce, L"machine-run-once"}, {StartupSource::machineRun32, L"machine-run-32"},
    {StartupSource::machineRunOnce32, L"machine-run-once-32"}, {StartupSource::userFolder, L"user-folder"}, {StartupSource::commonFolder, L"common-folder"},
};

const wchar_t* tokenOf(StartupSource source)
{
    for (const auto& token : tokens) if (token.source == source) return token.text;
    return L"";
}

bool sourceOf(std::wstring_view text, StartupSource& source)
{
    for (const auto& token : tokens) if (text == token.text) { source = token.source; return true; }
    return false;
}

bool nameValid(std::wstring_view name) { return !name.empty() && name.size() <= 16383 && name.find(L'\0') == std::wstring_view::npos; }

bool folderNameValid(std::wstring_view name)
{
    return nameValid(name) && name.find_first_of(L"\\/:") == std::wstring_view::npos && name != L"." && name != L"..";
}

bool isFile(const std::wstring& path)
{
    const auto attributes = GetFileAttributesW(path.c_str());
    return attributes != INVALID_FILE_ATTRIBUTES && !(attributes & FILE_ATTRIBUTE_DIRECTORY);
}

bool exists(const std::wstring& path) { return GetFileAttributesW(path.c_str()) != INVALID_FILE_ATTRIBUTES; }

/// Reads a file whole; zero, ERROR_FILE_TOO_LARGE for one past the limit, or the Windows error of the failed step.
DWORD readFile(const std::wstring& path, std::vector<std::uint8_t>& bytes)
{
    const HANDLE file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return GetLastError();
    DWORD error = ERROR_SUCCESS;
    LARGE_INTEGER size{};
    if (!GetFileSizeEx(file, &size) || size.QuadPart < 0) error = GetLastError();
    else if (static_cast<std::uint64_t>(size.QuadPart) > maximumCopyBytes) error = ERROR_FILE_TOO_LARGE;
    else {
        bytes.resize(static_cast<std::size_t>(size.QuadPart));
        DWORD read = 0;
        if (!bytes.empty() && (!ReadFile(file, bytes.data(), static_cast<DWORD>(bytes.size()), &read, nullptr) || read != bytes.size())) error = GetLastError() ? GetLastError() : ERROR_READ_FAULT;
    }
    CloseHandle(file);
    return error;
}

bool sameFiles(const std::wstring& left, const std::wstring& right)
{
    std::vector<std::uint8_t> a, b;
    return readFile(left, a) == ERROR_SUCCESS && readFile(right, b) == ERROR_SUCCESS && a == b;
}

/// The StartupApproved value of the item as stored, empty when there is none.
std::vector<std::uint8_t> readApproval(HKEY root, const std::wstring& subkey, const std::wstring& name)
{
    std::vector<std::uint8_t> value;
    Key key;
    if (RegOpenKeyExW(root, (std::wstring(approvedPath) + subkey).c_str(), 0, KEY_QUERY_VALUE | KEY_WOW64_64KEY, &key.value) != ERROR_SUCCESS) return value;
    DWORD type{}, size{};
    if (RegQueryValueExW(key.value, name.c_str(), nullptr, &type, nullptr, &size) != ERROR_SUCCESS || type != REG_BINARY || size > 4096) return value;
    value.resize(size);
    if (RegQueryValueExW(key.value, name.c_str(), nullptr, &type, value.data(), &size) != ERROR_SUCCESS || type != REG_BINARY) value.clear();
    else value.resize(size);
    return value;
}

void deleteApproval(HKEY root, const std::wstring& subkey, const std::wstring& name)
{
    Key key;
    if (RegOpenKeyExW(root, (std::wstring(approvedPath) + subkey).c_str(), 0, KEY_SET_VALUE | KEY_WOW64_64KEY, &key.value) == ERROR_SUCCESS)
        RegDeleteValueW(key.value, name.c_str());
}

DWORD writeApproval(HKEY root, const std::wstring& subkey, const std::wstring& name, const std::vector<std::uint8_t>& value)
{
    Key key;
    if (const auto error = RegCreateKeyExW(root, (std::wstring(approvedPath) + subkey).c_str(), 0, nullptr, 0, KEY_SET_VALUE | KEY_WOW64_64KEY, nullptr, &key.value, nullptr))
        return static_cast<DWORD>(error);
    return static_cast<DWORD>(RegSetValueExW(key.value, name.c_str(), 0, REG_BINARY, value.data(), static_cast<DWORD>(value.size())));
}

const std::wstring& folderOf(const StartupLocations& locations, StartupSource source)
{
    return source == StartupSource::userFolder ? locations.userFolder : locations.commonFolder;
}

DWORD deleteRegistryValue(const StartupLocations& locations, StartupSource source, const std::wstring& name, const std::wstring& folder, std::wstring& backupFile)
{
    StartupRegistryPlace place;
    if (!startupRegistryPlace(locations, source, place)) return ERROR_NOT_SUPPORTED;
    Key key;
    if (const auto error = RegOpenKeyExW(place.root, place.path.c_str(), 0, KEY_QUERY_VALUE | KEY_SET_VALUE | KEY_WOW64_64KEY, &key.value)) return static_cast<DWORD>(error);
    DWORD type{}, size{};
    if (const auto error = RegQueryValueExW(key.value, name.c_str(), nullptr, &type, nullptr, &size)) return static_cast<DWORD>(error);
    if ((type != REG_SZ && type != REG_EXPAND_SZ) || size > 1u << 20) return ERROR_INVALID_DATA;
    std::vector<std::uint8_t> data(size);
    DWORD read = size;
    if (const auto error = RegQueryValueExW(key.value, name.c_str(), nullptr, &type, data.data(), &read)) return static_cast<DWORD>(error);
    data.resize(read);
    std::wstring text(data.size() / sizeof(wchar_t), L'\0');
    std::copy_n(data.begin(), text.size() * sizeof(wchar_t), reinterpret_cast<std::uint8_t*>(text.data()));
    text.resize(wcsnlen(text.c_str(), text.size()));
    const auto approval = place.approved.empty() ? std::vector<std::uint8_t>() : readApproval(place.root, place.approved, name);

    BackupFields fields;
    fields.add(L"source", tokenOf(source)); fields.add(L"location", place.label); fields.add(L"name", name);
    fields.add(L"type", type == REG_SZ ? L"REG_SZ" : L"REG_EXPAND_SZ"); fields.add(L"data", text); fields.add(L"datahex", toHex(data));
    if (!approval.empty()) fields.add(L"approved", toHex(approval));
    SYSTEMTIME now{};
    GetSystemTime(&now);
    const auto content = serializeBackup(BackupKind::startupRegistry, backupTimestamp(now, false), fields);
    if (content.empty()) return ERROR_NO_UNICODE_TRANSLATION;
    std::wstring file;
    if (const auto error = writeBackupFile(folder, L"startup-" + name, now, content, file)) return error;
    BackupKind kind{};
    std::wstring created;
    BackupFields check;
    std::vector<std::uint8_t> stored;
    if (!readBackupFile(folder, file, kind, created, check) || kind != BackupKind::startupRegistry || !fromHex(check.get(L"datahex"), stored) || stored != data || check.get(L"name") != name) {
        removeBackup(folder, file);
        return ERROR_WRITE_FAULT;
    }
    if (const auto error = RegDeleteValueW(key.value, name.c_str())) { removeBackup(folder, file); return static_cast<DWORD>(error); }
    if (!place.approved.empty()) deleteApproval(place.root, place.approved, name);
    backupFile = file;
    return ERROR_SUCCESS;
}

DWORD deleteFolderItem(const StartupLocations& locations, StartupSource source, const std::wstring& name, const std::wstring& folder, std::wstring& backupFile)
{
    const auto& directory = folderOf(locations, source);
    if (!folderNameValid(name) || directory.empty() || !isFile(directory + L"\\" + name)) return ERROR_FILE_NOT_FOUND;
    const HKEY root = source == StartupSource::userFolder ? locations.user : locations.machine;
    const auto original = directory + L"\\" + name;
    SYSTEMTIME now{};
    GetSystemTime(&now);
    if (const auto error = ensureDirectory(folder)) return error;
    std::wstring stem;
    for (const auto character : name) stem += (iswalnum(character) || character == L'.' || character == L'-' || character == L'_') && stem.size() < 48 ? character : L'_';
    std::wstring copy;
    for (int attempt = 0; attempt < 100; ++attempt) {
        copy = backupTimestamp(now, true) + L"-" + stem + (attempt ? L"-" + std::to_wstring(attempt + 1) : std::wstring()) + L".nksfile";
        if (!exists(folder + L"\\" + copy)) break;
        copy.clear();
    }
    if (copy.empty()) return ERROR_ALREADY_EXISTS;
    const auto copyPath = folder + L"\\" + copy;
    std::vector<std::uint8_t> bytes;
    if (const auto error = readFile(original, bytes)) return error;
    if (!CopyFileW(original.c_str(), copyPath.c_str(), TRUE)) return GetLastError();
    if (!sameFiles(original, copyPath)) { DeleteFileW(copyPath.c_str()); return ERROR_WRITE_FAULT; }
    const auto approval = readApproval(root, L"StartupFolder", name);
    BackupFields fields;
    fields.add(L"source", tokenOf(source)); fields.add(L"location", directory); fields.add(L"name", name); fields.add(L"file", copy);
    fields.add(L"size", std::to_wstring(bytes.size()));
    if (!approval.empty()) fields.add(L"approved", toHex(approval));
    const auto content = serializeBackup(BackupKind::startupFile, backupTimestamp(now, false), fields);
    std::wstring file;
    if (content.empty()) { DeleteFileW(copyPath.c_str()); return ERROR_NO_UNICODE_TRANSLATION; }
    if (const auto error = writeBackupFile(folder, L"startup-" + name, now, content, file)) { DeleteFileW(copyPath.c_str()); return error; }
    if (!DeleteFileW(original.c_str())) {
        const auto error = GetLastError();
        removeBackup(folder, file);
        return error;
    }
    deleteApproval(root, L"StartupFolder", name);
    backupFile = file;
    return ERROR_SUCCESS;
}

DWORD restoreRegistryValue(const StartupLocations& locations, const std::wstring& folder, const std::wstring& file, const BackupFields& fields)
{
    StartupSource source{};
    StartupRegistryPlace place;
    const auto name = fields.get(L"name"), typeText = fields.get(L"type");
    std::vector<std::uint8_t> data, approval;
    if (!sourceOf(fields.get(L"source"), source) || !startupRegistryPlace(locations, source, place) || !nameValid(name)
        || (typeText != L"REG_SZ" && typeText != L"REG_EXPAND_SZ") || !fromHex(fields.get(L"datahex"), data) || data.size() % sizeof(wchar_t) || data.size() > 1u << 20
        || (fields.find(L"approved") && (!fromHex(fields.get(L"approved"), approval) || approval.empty() || approval.size() > 4096))) return ERROR_INVALID_DATA;
    Key key;
    if (const auto error = RegCreateKeyExW(place.root, place.path.c_str(), 0, nullptr, 0, KEY_QUERY_VALUE | KEY_SET_VALUE | KEY_WOW64_64KEY, nullptr, &key.value, nullptr))
        return static_cast<DWORD>(error);
    if (RegQueryValueExW(key.value, name.c_str(), nullptr, nullptr, nullptr, nullptr) == ERROR_SUCCESS) return ERROR_ALREADY_EXISTS;
    if (const auto error = RegSetValueExW(key.value, name.c_str(), 0, typeText == L"REG_SZ" ? REG_SZ : REG_EXPAND_SZ, data.data(), static_cast<DWORD>(data.size())))
        return static_cast<DWORD>(error);
    if (!approval.empty() && !place.approved.empty()) writeApproval(place.root, place.approved, name, approval);
    removeBackup(folder, file);
    return ERROR_SUCCESS;
}

DWORD restoreFolderItem(const StartupLocations& locations, const std::wstring& folder, const std::wstring& file, const BackupFields& fields)
{
    StartupSource source{};
    const auto name = fields.get(L"name"), copy = fields.get(L"file");
    std::vector<std::uint8_t> approval;
    if (!sourceOf(fields.get(L"source"), source) || (source != StartupSource::userFolder && source != StartupSource::commonFolder) || !folderNameValid(name)
        || !folderNameValid(copy) || (fields.find(L"approved") && (!fromHex(fields.get(L"approved"), approval) || approval.empty() || approval.size() > 4096))) return ERROR_INVALID_DATA;
    const auto& directory = folderOf(locations, source);
    if (directory.empty()) return ERROR_PATH_NOT_FOUND;
    const auto copyPath = folder + L"\\" + copy, target = directory + L"\\" + name;
    if (!isFile(copyPath)) return ERROR_FILE_NOT_FOUND;
    if (exists(target)) return ERROR_ALREADY_EXISTS;
    if (const auto error = ensureDirectory(directory)) return error;
    if (!CopyFileW(copyPath.c_str(), target.c_str(), TRUE)) return GetLastError();
    if (!sameFiles(copyPath, target)) { DeleteFileW(target.c_str()); return ERROR_WRITE_FAULT; }
    if (!approval.empty()) writeApproval(source == StartupSource::userFolder ? locations.user : locations.machine, L"StartupFolder", name, approval);
    removeBackup(folder, file);
    return ERROR_SUCCESS;
}

}

DWORD deleteStartupItem(const StartupLocations& locations, StartupSource source, std::wstring_view name, const std::wstring& backupFolder, std::wstring& backupFile)
{
    backupFile.clear();
    if (!nameValid(name) || backupFolder.empty()) return ERROR_INVALID_PARAMETER;
    const std::wstring value(name);
    if (source == StartupSource::userFolder || source == StartupSource::commonFolder) return deleteFolderItem(locations, source, value, backupFolder, backupFile);
    return deleteRegistryValue(locations, source, value, backupFolder, backupFile);
}

DWORD restoreStartupBackup(const StartupLocations& locations, const std::wstring& backupFolder, const std::wstring& backupFile)
{
    BackupKind kind{};
    std::wstring created;
    BackupFields fields;
    if (!readBackupFile(backupFolder, backupFile, kind, created, fields)) return ERROR_INVALID_DATA;
    if (kind == BackupKind::startupRegistry) return restoreRegistryValue(locations, backupFolder, backupFile, fields);
    if (kind == BackupKind::startupFile) return restoreFolderItem(locations, backupFolder, backupFile, fields);
    return ERROR_NOT_SUPPORTED;
}

}
