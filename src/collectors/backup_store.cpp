#include "backup_store.hpp"
#include <shlobj.h>
#include <algorithm>

namespace nks {
namespace {

constexpr char titleLine[] = "NKS Task Manager backup";
constexpr std::size_t maximumBackupBytes = 16u << 20, maximumBackups = 2000, headBytes = 64u << 10;

struct Handle {
    HANDLE value{INVALID_HANDLE_VALUE};
    explicit Handle(HANDLE handle = INVALID_HANDLE_VALUE) : value(handle) {}
    Handle(const Handle&) = delete;
    Handle& operator=(const Handle&) = delete;
    ~Handle() { if (value != INVALID_HANDLE_VALUE) CloseHandle(value); }
    bool valid() const noexcept { return value != INVALID_HANDLE_VALUE; }
};

const wchar_t* kindName(BackupKind kind)
{
    return kind == BackupKind::startupRegistry ? L"startup-registry" : kind == BackupKind::startupFile ? L"startup-file" : L"service";
}

bool kindOf(std::wstring_view name, BackupKind& kind)
{
    for (const auto candidate : {BackupKind::startupRegistry, BackupKind::startupFile, BackupKind::service})
        if (name == kindName(candidate)) { kind = candidate; return true; }
    return false;
}

std::string utf8(std::wstring_view text, bool& ok)
{
    ok = true;
    if (text.empty()) return {};
    const int size = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text.data(), static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
    if (size <= 0) { ok = false; return {}; }
    std::string result(static_cast<std::size_t>(size), '\0');
    WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text.data(), static_cast<int>(text.size()), result.data(), size, nullptr, nullptr);
    return result;
}

std::wstring wide(std::string_view text, bool& ok)
{
    ok = true;
    if (text.empty()) return {};
    const int size = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text.data(), static_cast<int>(text.size()), nullptr, 0);
    if (size <= 0) { ok = false; return {}; }
    std::wstring result(static_cast<std::size_t>(size), L'\0');
    MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, text.data(), static_cast<int>(text.size()), result.data(), size);
    return result;
}

std::wstring escape(std::wstring_view value)
{
    std::wstring result;
    for (const auto character : value) {
        if (character == L'\\') result += L"\\\\";
        else if (character == L'\n') result += L"\\n";
        else if (character == L'\r') result += L"\\r";
        else result += character;
    }
    return result;
}

bool unescape(std::wstring_view value, std::wstring& result)
{
    result.clear();
    for (std::size_t i = 0; i < value.size(); ++i) {
        if (value[i] != L'\\') { result += value[i]; continue; }
        if (++i == value.size()) return false;
        if (value[i] == L'\\') result += L'\\';
        else if (value[i] == L'n') result += L'\n';
        else if (value[i] == L'r') result += L'\r';
        else return false;
    }
    return true;
}

bool keyValid(std::wstring_view key)
{
    return !key.empty() && std::all_of(key.begin(), key.end(), [](wchar_t c) { return (c >= L'a' && c <= L'z') || (c >= L'0' && c <= L'9') || c == L'.' || c == L'-'; });
}

std::wstring sanitize(std::wstring_view stem)
{
    std::wstring result;
    for (const auto character : stem) {
        if (result.size() >= 64) break;
        const bool keep = (character >= L'a' && character <= L'z') || (character >= L'A' && character <= L'Z') || (character >= L'0' && character <= L'9')
            || character == L'.' || character == L'-' || character == L'_';
        result += keep ? character : L'_';
    }
    while (!result.empty() && result.back() == L'.') result.pop_back();
    return result.empty() ? L"item" : result;
}

/// The first headBytes of a file cut at its last whole line, for a list that needs only the first fields.
bool readHead(const std::wstring& path, std::string& text)
{
    Handle file(CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr));
    if (!file.valid()) return false;
    LARGE_INTEGER size{};
    if (!GetFileSizeEx(file.value, &size) || size.QuadPart < 0 || static_cast<std::uint64_t>(size.QuadPart) > maximumBackupBytes) return false;
    text.resize(static_cast<std::size_t>(std::min<std::uint64_t>(size.QuadPart, headBytes)));
    DWORD read = 0;
    if (!text.empty() && (!ReadFile(file.value, text.data(), static_cast<DWORD>(text.size()), &read, nullptr) || read != text.size())) return false;
    if (static_cast<std::uint64_t>(size.QuadPart) > headBytes) {
        const auto last = text.rfind('\n');
        if (last == std::string::npos) return false;
        text.resize(last + 1);
    }
    return true;
}

bool readAll(const std::wstring& path, std::string& text)
{
    Handle file(CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr));
    if (!file.valid()) return false;
    LARGE_INTEGER size{};
    if (!GetFileSizeEx(file.value, &size) || size.QuadPart < 0 || static_cast<std::uint64_t>(size.QuadPart) > maximumBackupBytes) return false;
    text.resize(static_cast<std::size_t>(size.QuadPart));
    DWORD read = 0;
    return text.empty() || (ReadFile(file.value, text.data(), static_cast<DWORD>(text.size()), &read, nullptr) && read == text.size());
}

}

const std::wstring* BackupFields::find(std::wstring_view key) const noexcept
{
    for (const auto& field : list) if (field.first == key) return &field.second;
    return nullptr;
}

std::wstring BackupFields::get(std::wstring_view key) const
{
    const auto* value = find(key);
    return value ? *value : std::wstring();
}

std::wstring defaultBackupFolder()
{
    PWSTR path{};
    std::wstring result;
    if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_LocalAppData, KF_FLAG_DONT_VERIFY, nullptr, &path)) && path) result = std::wstring(path) + L"\\NksTaskMgr\\backup";
    CoTaskMemFree(path);
    return result;
}

DWORD ensureDirectory(const std::wstring& folder)
{
    if (folder.empty()) return ERROR_INVALID_PARAMETER;
    const auto error = SHCreateDirectoryExW(nullptr, folder.c_str(), nullptr);
    if (error != ERROR_SUCCESS && error != ERROR_ALREADY_EXISTS && error != ERROR_FILE_EXISTS) return static_cast<DWORD>(error);
    const auto attributes = GetFileAttributesW(folder.c_str());
    return attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY) ? ERROR_SUCCESS : ERROR_DIRECTORY;
}

std::wstring toHex(std::span<const std::uint8_t> bytes)
{
    constexpr wchar_t digits[] = L"0123456789abcdef";
    std::wstring result;
    result.reserve(bytes.size() * 2);
    for (const auto byte : bytes) { result += digits[byte >> 4]; result += digits[byte & 15]; }
    return result;
}

bool fromHex(std::wstring_view text, std::vector<std::uint8_t>& bytes)
{
    bytes.clear();
    if (text.size() % 2) return false;
    const auto digit = [](wchar_t c) { return c >= L'0' && c <= L'9' ? c - L'0' : c >= L'a' && c <= L'f' ? c - L'a' + 10 : c >= L'A' && c <= L'F' ? c - L'A' + 10 : -1; };
    for (std::size_t i = 0; i < text.size(); i += 2) {
        const int high = digit(text[i]), low = digit(text[i + 1]);
        if (high < 0 || low < 0) { bytes.clear(); return false; }
        bytes.push_back(static_cast<std::uint8_t>(high << 4 | low));
    }
    return true;
}

std::string serializeBackup(BackupKind kind, std::wstring_view created, const BackupFields& fields)
{
    std::wstring text = std::wstring(L"NKS Task Manager backup\nformat=1\nkind=") + kindName(kind) + L"\ncreated=" + std::wstring(created) + L"\n";
    for (const auto& [key, value] : fields.list) {
        if (!keyValid(key) || key == L"format" || key == L"kind" || key == L"created") return {};
        text += key + L"=" + escape(value) + L"\n";
    }
    bool ok = false;
    auto result = utf8(text, ok);
    return ok ? result : std::string();
}

bool parseBackup(std::string_view text, BackupKind& kind, std::wstring& created, BackupFields& fields)
{
    bool ok = false;
    const auto all = wide(text, ok);
    if (!ok) return false;
    fields.list.clear(); created.clear();
    std::wstring_view rest = all;
    bool first = true, format = false, hasKind = false;
    while (!rest.empty()) {
        const auto end = rest.find(L'\n');
        auto line = rest.substr(0, end);
        rest = end == std::wstring_view::npos ? std::wstring_view() : rest.substr(end + 1);
        if (first) {
            first = false;
            if (line != L"NKS Task Manager backup") return false;
            continue;
        }
        if (line.empty()) continue;
        const auto equals = line.find(L'=');
        if (equals == std::wstring_view::npos || !keyValid(line.substr(0, equals))) return false;
        const auto key = line.substr(0, equals);
        std::wstring value;
        if (!unescape(line.substr(equals + 1), value)) return false;
        if (key == L"format") { if (value != L"1") return false; format = true; }
        else if (key == L"kind") { if (!kindOf(value, kind)) return false; hasKind = true; }
        else if (key == L"created") created = value;
        else fields.add(std::wstring(key), std::move(value));
    }
    return !first && format && hasKind && !created.empty();
}

std::wstring backupTimestamp(const SYSTEMTIME& time, bool forFile)
{
    wchar_t text[40]{};
    if (forFile) swprintf_s(text, L"%04u%02u%02uT%02u%02u%02uZ", time.wYear, time.wMonth, time.wDay, time.wHour, time.wMinute, time.wSecond);
    else swprintf_s(text, L"%04u-%02u-%02uT%02u:%02u:%02uZ", time.wYear, time.wMonth, time.wDay, time.wHour, time.wMinute, time.wSecond);
    return text;
}

bool backupFileNameValid(std::wstring_view file)
{
    constexpr std::wstring_view extension = backupExtension;
    return file.size() > extension.size() && file.size() <= 150 && file.size() > 0 && file.substr(file.size() - extension.size()) == extension
        && file.find_first_of(L"\\/:*?\"<>|") == std::wstring_view::npos && file != L"." && file != L".."
        && std::all_of(file.begin(), file.end(), [](wchar_t c) { return c >= L' '; });
}

DWORD writeBackupFile(const std::wstring& folder, std::wstring_view stem, const SYSTEMTIME& time, const std::string& text, std::wstring& file)
{
    file.clear();
    if (folder.empty() || text.empty() || text.size() > maximumBackupBytes) return ERROR_INVALID_PARAMETER;
    if (const auto error = ensureDirectory(folder)) return error;
    const auto prefix = backupTimestamp(time, true) + L"-" + sanitize(stem);
    for (int attempt = 0; attempt < 100; ++attempt) {
        const auto name = prefix + (attempt ? L"-" + std::to_wstring(attempt + 1) : std::wstring()) + backupExtension;
        const auto path = folder + L"\\" + name, temporary = path + L".tmp";
        if (GetFileAttributesW(path.c_str()) != INVALID_FILE_ATTRIBUTES) continue;
        const auto writeTemporary = [&]() -> DWORD {
            Handle out(CreateFileW(temporary.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr));
            if (!out.valid()) return GetLastError();
            DWORD written = 0;
            if (!WriteFile(out.value, text.data(), static_cast<DWORD>(text.size()), &written, nullptr) || written != text.size() || !FlushFileBuffers(out.value)) {
                const auto error = GetLastError();
                return error ? error : ERROR_WRITE_FAULT;
            }
            return ERROR_SUCCESS;
        };
        if (const auto error = writeTemporary()) { DeleteFileW(temporary.c_str()); return error; }
        if (!MoveFileExW(temporary.c_str(), path.c_str(), MOVEFILE_WRITE_THROUGH)) {
            const auto error = GetLastError();
            DeleteFileW(temporary.c_str());
            if (error == ERROR_ALREADY_EXISTS || error == ERROR_FILE_EXISTS) continue;
            return error;
        }
        std::string again;
        if (!readAll(path, again) || again != text) { DeleteFileW(path.c_str()); return ERROR_WRITE_FAULT; }
        file = name;
        return ERROR_SUCCESS;
    }
    return ERROR_ALREADY_EXISTS;
}

bool readBackupFile(const std::wstring& folder, const std::wstring& file, BackupKind& kind, std::wstring& created, BackupFields& fields)
{
    if (folder.empty() || !backupFileNameValid(file)) return false;
    std::string text;
    return readAll(folder + L"\\" + file, text) && parseBackup(text, kind, created, fields);
}

std::vector<BackupEntry> listBackups(const std::wstring& folder)
{
    std::vector<BackupEntry> result;
    if (folder.empty()) return result;
    WIN32_FIND_DATAW data{};
    Handle find(FindFirstFileExW((folder + L"\\*" + backupExtension).c_str(), FindExInfoBasic, &data, FindExSearchNameMatch, nullptr, 0));
    if (!find.valid()) return result;
    do {
        if ((data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) || !backupFileNameValid(data.cFileName)) continue;
        BackupKind kind{};
        std::wstring created;
        BackupFields fields;
        std::string head;
        if (!readHead(folder + L"\\" + data.cFileName, head) || !parseBackup(head, kind, created, fields)) continue;
        BackupEntry entry{data.cFileName, fields.get(L"name"), {}, created, {}, kind, false};
        if (kind == BackupKind::service) { entry.detail = fields.get(L"path"); entry.account = fields.get(L"account"); entry.machineWide = true; }
        else if (kind == BackupKind::startupRegistry) { entry.detail = fields.get(L"data"); entry.machineWide = fields.get(L"source").starts_with(L"machine-"); }
        else { entry.detail = fields.get(L"location"); entry.machineWide = fields.get(L"source") == L"common-folder"; }
        result.push_back(std::move(entry));
    } while (result.size() < maximumBackups && FindNextFileW(find.value, &data));
    std::sort(result.begin(), result.end(), [](const BackupEntry& a, const BackupEntry& b) { return a.created != b.created ? a.created > b.created : a.file > b.file; });
    return result;
}

void removeBackup(const std::wstring& folder, const std::wstring& file)
{
    BackupKind kind{};
    std::wstring created;
    BackupFields fields;
    if (!readBackupFile(folder, file, kind, created, fields)) return;
    const auto copy = fields.get(L"file");
    if (kind == BackupKind::startupFile && !copy.empty() && copy.find_first_of(L"\\/:") == std::wstring::npos && copy != L"." && copy != L"..") DeleteFileW((folder + L"\\" + copy).c_str());
    DeleteFileW((folder + L"\\" + file).c_str());
}

}
