#include "startup_items.hpp"
#include <shlobj.h>
#include <shobjidl.h>
#include <taskschd.h>
#include <sddl.h>
#include <wrl/client.h>
#include <algorithm>
#include <utility>

namespace nks {
namespace {

constexpr std::size_t maximumItems = 4096;
constexpr wchar_t approvedPath[] = L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\StartupApproved\\";

struct RegistrySource {
    StartupSource source;
    bool machine;
    const wchar_t* path;
    const wchar_t* approved;
};
constexpr RegistrySource registrySources[] = {
    {StartupSource::userRun, false, L"Software\\Microsoft\\Windows\\CurrentVersion\\Run", L"Run"},
    {StartupSource::userRunOnce, false, L"Software\\Microsoft\\Windows\\CurrentVersion\\RunOnce", nullptr},
    {StartupSource::machineRun, true, L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run", L"Run"},
    {StartupSource::machineRunOnce, true, L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\RunOnce", nullptr},
    {StartupSource::machineRun32, true, L"SOFTWARE\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\Run", L"Run32"},
    {StartupSource::machineRunOnce32, true, L"SOFTWARE\\WOW6432Node\\Microsoft\\Windows\\CurrentVersion\\RunOnce", nullptr},
};

struct Key {
    HKEY value{};
    ~Key() { if (value) RegCloseKey(value); }
};

using Values = std::vector<std::pair<std::wstring, std::vector<std::uint8_t>>>;

bool same(std::wstring_view left, std::wstring_view right)
{
    return CompareStringOrdinal(left.data(), static_cast<int>(left.size()), right.data(), static_cast<int>(right.size()), TRUE) == CSTR_EQUAL;
}

bool isFile(const std::wstring& path)
{
    const auto attributes = GetFileAttributesW(path.c_str());
    return attributes != INVALID_FILE_ATTRIBUTES && !(attributes & FILE_ATTRIBUTE_DIRECTORY);
}

Values readValues(HKEY root, const std::wstring& path, bool text)
{
    Values result;
    Key key;
    if (RegOpenKeyExW(root, path.c_str(), 0, KEY_QUERY_VALUE | KEY_WOW64_64KEY, &key.value) != ERROR_SUCCESS) return result;
    DWORD count{}, nameMax{}, dataMax{};
    if (RegQueryInfoKeyW(key.value, nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, &count, &nameMax, &dataMax, nullptr, nullptr) != ERROR_SUCCESS)
        return result;
    std::wstring name(nameMax + 1, L'\0');
    std::vector<std::uint8_t> data(dataMax);
    for (DWORD i = 0; i < count && result.size() < maximumItems; ++i) {
        DWORD nameLength = nameMax + 1, type{}, size = dataMax;
        // A value changed during enumeration reports ERROR_MORE_DATA and is skipped until the next read.
        if (RegEnumValueW(key.value, i, name.data(), &nameLength, nullptr, &type, data.data(), &size) != ERROR_SUCCESS) continue;
        if (text ? type != REG_SZ && type != REG_EXPAND_SZ : type != REG_BINARY) continue;
        result.emplace_back(std::wstring(name.data(), nameLength), std::vector<std::uint8_t>(data.begin(), data.begin() + size));
    }
    return result;
}

std::wstring text(const std::vector<std::uint8_t>& data)
{
    std::wstring value(data.size() / sizeof(wchar_t), L'\0');
    std::copy(data.begin(), data.begin() + value.size() * sizeof(wchar_t), reinterpret_cast<std::uint8_t*>(value.data()));
    value.resize(std::wcslen(value.c_str()));
    return value;
}

std::wstring expand(const std::wstring& source)
{
    const auto size = ExpandEnvironmentStringsW(source.c_str(), nullptr, 0);
    if (!size || size > 32768) return source;
    std::wstring result(size, L'\0');
    const auto written = ExpandEnvironmentStringsW(source.c_str(), result.data(), size);
    if (!written || written > size) return source;
    result.resize(written - 1);
    return result;
}

void approve(StartupItem& item, const Values& approvals)
{
    const auto found = std::find_if(approvals.begin(), approvals.end(), [&](const auto& value) { return same(value.first, item.name); });
    if (found == approvals.end()) return;
    const auto approval = parseStartupApproved(found->second);
    item.state = approval.disabled ? StartupState::disabled : StartupState::enabled;
    item.changed = approval.changed;
}

void resolveLink(const std::wstring& path, StartupItem& item)
{
    Microsoft::WRL::ComPtr<IShellLinkW> link;
    Microsoft::WRL::ComPtr<IPersistFile> file;
    if (FAILED(CoCreateInstance(CLSID_ShellLink, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&link)))
        || FAILED(link.As(&file)) || FAILED(file->Load(path.c_str(), STGM_READ))) return;
    std::wstring target(32768, L'\0'), arguments(32768, L'\0');
    // Resolve() could search the disk or network for a moved target, so only the stored path is read.
    if (link->GetPath(target.data(), static_cast<int>(target.size()), nullptr, 0) != S_OK) return;
    target.resize(std::wcslen(target.c_str()));
    if (FAILED(link->GetArguments(arguments.data(), static_cast<int>(arguments.size())))) arguments.clear();
    arguments.resize(std::wcslen(arguments.c_str()));
    if (target.empty()) return;
    item.target = target;
    item.command = L"\"" + target + L"\"" + (arguments.empty() ? L"" : L" " + arguments);
}

void readFolder(const std::wstring& folder, StartupSource source, HKEY approvalRoot, std::vector<StartupItem>& items)
{
    if (folder.empty()) return;
    WIN32_FIND_DATAW data{};
    const HANDLE find = FindFirstFileExW((folder + L"\\*").c_str(), FindExInfoBasic, &data, FindExSearchNameMatch, nullptr, 0);
    if (find == INVALID_HANDLE_VALUE) return;
    const auto approvals = readValues(approvalRoot, std::wstring(approvedPath) + L"StartupFolder", false);
    do {
        if ((data.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) || same(data.cFileName, L"desktop.ini")) continue;
        StartupItem item{source, StartupState::enabled, 0, data.cFileName, {}, folder, {}};
        item.command = item.target = folder + L"\\" + item.name;
        if (item.name.size() > 4 && same(std::wstring_view(item.name).substr(item.name.size() - 4), L".lnk")) resolveLink(folder + L"\\" + item.name, item);
        approve(item, approvals);
        items.push_back(std::move(item));
    } while (items.size() < maximumItems && FindNextFileW(find, &data));
    FindClose(find);
}

class Bstr {
public:
    explicit Bstr(const wchar_t* value = nullptr) : text(value ? SysAllocString(value) : nullptr) {}
    ~Bstr() { SysFreeString(text); }
    Bstr(const Bstr&) = delete;
    Bstr& operator=(const Bstr&) = delete;
    BSTR* out() { SysFreeString(text); text = nullptr; return &text; }
    operator BSTR() const { return text; }
    std::wstring value() const { return text ? std::wstring(text, SysStringLen(text)) : std::wstring(); }
private:
    BSTR text{};
};

Microsoft::WRL::ComPtr<ITaskService> taskService()
{
    Microsoft::WRL::ComPtr<ITaskService> service;
    VARIANT empty{};
    if (FAILED(CoCreateInstance(CLSID_TaskScheduler, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&service)))
        || FAILED(service->Connect(empty, empty, empty, empty))) return nullptr;
    return service;
}

/// A task belongs to the startup list when one of its triggers fires at logon or at boot.
/// A logon trigger may name one account as "DOMAIN\user", "user" or a SID string; empty means any user.
bool logonOfCurrentUser(ITrigger* trigger)
{
    Microsoft::WRL::ComPtr<ILogonTrigger> logon;
    Bstr user;
    if (FAILED(trigger->QueryInterface(IID_PPV_ARGS(&logon))) || FAILED(logon->get_UserId(user.out())) || user.value().empty()) return true;
    static const std::array<std::wstring, 3> names = [] {
        std::array<std::wstring, 3> result;
        HANDLE token{};
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)) return result;
        alignas(TOKEN_USER) std::byte buffer[256]{}; DWORD size = 0;
        if (GetTokenInformation(token, TokenUser, buffer, sizeof(buffer), &size)) {
            const auto sid = reinterpret_cast<TOKEN_USER*>(buffer)->User.Sid;
            wchar_t* text{};
            if (ConvertSidToStringSidW(sid, &text)) { result[0] = text; LocalFree(text); }
            wchar_t name[256]{}, domain[256]{}; DWORD nameSize = 256, domainSize = 256; SID_NAME_USE use{};
            if (LookupAccountSidW(nullptr, sid, name, &nameSize, domain, &domainSize, &use)) { result[1] = name; result[2] = std::wstring(domain) + L"\\" + name; }
        }
        CloseHandle(token);
        return result;
    }();
    const auto id = user.value();
    return std::any_of(names.begin(), names.end(), [&](const std::wstring& name) { return !name.empty() && same(id, name); });
}

bool startsWithWindows(IRegisteredTask* task, std::wstring& command)
{
    Microsoft::WRL::ComPtr<ITaskDefinition> definition;
    Microsoft::WRL::ComPtr<ITriggerCollection> triggers;
    LONG count{};
    if (FAILED(task->get_Definition(&definition)) || FAILED(definition->get_Triggers(&triggers)) || FAILED(triggers->get_Count(&count))) return false;
    bool startup = false;
    for (LONG i = 1; i <= count && !startup; ++i) {
        Microsoft::WRL::ComPtr<ITrigger> trigger;
        TASK_TRIGGER_TYPE2 type{};
        VARIANT_BOOL on = VARIANT_TRUE;
        // A disabled trigger or a logon trigger of another account does not start the task for this user.
        if (SUCCEEDED(triggers->get_Item(i, &trigger)) && SUCCEEDED(trigger->get_Type(&type)) && SUCCEEDED(trigger->get_Enabled(&on)) && on == VARIANT_TRUE)
            startup = type == TASK_TRIGGER_BOOT || type == TASK_TRIGGER_LOGON && logonOfCurrentUser(trigger.Get());
    }
    if (!startup) return false;
    Microsoft::WRL::ComPtr<IActionCollection> actions;
    if (FAILED(definition->get_Actions(&actions)) || FAILED(actions->get_Count(&count))) return true;
    for (LONG i = 1; i <= count && command.empty(); ++i) {
        Microsoft::WRL::ComPtr<IAction> action;
        Microsoft::WRL::ComPtr<IExecAction> exec;
        TASK_ACTION_TYPE type{};
        if (FAILED(actions->get_Item(i, &action)) || FAILED(action->get_Type(&type)) || type != TASK_ACTION_EXEC || FAILED(action.As(&exec))) continue;
        Bstr path, arguments;
        exec->get_Path(path.out()); exec->get_Arguments(arguments.out());
        const auto image = path.value(), extra = arguments.value();
        if (!image.empty()) command = (image.front() == L'"' ? image : L"\"" + image + L"\"") + (extra.empty() ? L"" : L" " + extra);
    }
    return true;
}

void readTaskFolder(ITaskFolder* folder, std::vector<StartupItem>& items, int depth)
{
    Microsoft::WRL::ComPtr<IRegisteredTaskCollection> tasks;
    LONG count{};
    if (SUCCEEDED(folder->GetTasks(TASK_ENUM_HIDDEN, &tasks)) && SUCCEEDED(tasks->get_Count(&count))) {
        for (LONG i = 1; i <= count && items.size() < maximumItems; ++i) {
            Microsoft::WRL::ComPtr<IRegisteredTask> task;
            VARIANT index{}; index.vt = VT_I4; index.lVal = i;
            Bstr path;
            VARIANT_BOOL enabled{};
            std::wstring command;
            if (FAILED(tasks->get_Item(index, &task)) || FAILED(task->get_Path(path.out())) || FAILED(task->get_Enabled(&enabled))
                || !startsWithWindows(task.Get(), command)) continue;
            StartupItem item{StartupSource::scheduledTask, enabled ? StartupState::enabled : StartupState::disabled, 0, path.value(), command,
                L"Task Scheduler", {}};
            item.target = command.empty() ? std::wstring() : startupTarget(command);
            items.push_back(std::move(item));
        }
    }
    Microsoft::WRL::ComPtr<ITaskFolderCollection> folders;
    if (depth > 16 || FAILED(folder->GetFolders(0, &folders)) || FAILED(folders->get_Count(&count))) return;
    for (LONG i = 1; i <= count && items.size() < maximumItems; ++i) {
        Microsoft::WRL::ComPtr<ITaskFolder> child;
        VARIANT index{}; index.vt = VT_I4; index.lVal = i;
        Bstr path;
        if (FAILED(folders->get_Item(index, &child)) || FAILED(child->get_Path(path.out()))) continue;
        // Windows' own maintenance tasks are not startup apps; Task Manager and Autoruns hide them as well.
        if (same(path.value(), L"\\Microsoft")) continue;
        readTaskFolder(child.Get(), items, depth + 1);
    }
}

void readScheduledTasks(std::vector<StartupItem>& items)
{
    const auto service = taskService();
    Microsoft::WRL::ComPtr<ITaskFolder> root;
    Bstr rootPath(L"\\");
    if (service && SUCCEEDED(service->GetFolder(rootPath, &root))) readTaskFolder(root.Get(), items, 0);
}

DWORD win32(HRESULT result)
{
    if (SUCCEEDED(result)) return ERROR_SUCCESS;
    return HRESULT_FACILITY(result) == FACILITY_WIN32 ? HRESULT_CODE(result) : result == E_ACCESSDENIED ? ERROR_ACCESS_DENIED : ERROR_GEN_FAILURE;
}

DWORD setScheduledTaskEnabled(const std::wstring& path, bool enabled)
{
    if (path.size() < 2 || path.front() != L'\\') return ERROR_INVALID_PARAMETER;
    const HRESULT com = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    DWORD error = ERROR_GEN_FAILURE;
    {
        const auto service = taskService();
        Microsoft::WRL::ComPtr<ITaskFolder> root;
        Microsoft::WRL::ComPtr<IRegisteredTask> task;
        Bstr rootPath(L"\\"), taskPath(path.c_str());
        if (!service) error = ERROR_SERVICE_NOT_ACTIVE;
        else if (const auto found = service->GetFolder(rootPath, &root); FAILED(found)) error = win32(found);
        else if (const auto opened = root->GetTask(taskPath, &task); FAILED(opened)) error = win32(opened);
        else error = win32(task->put_Enabled(enabled ? VARIANT_TRUE : VARIANT_FALSE));
    }
    if (SUCCEEDED(com)) CoUninitialize();
    return error;
}

std::wstring knownFolder(REFKNOWNFOLDERID id)
{
    PWSTR path{};
    std::wstring result;
    if (SUCCEEDED(SHGetKnownFolderPath(id, KF_FLAG_DONT_VERIFY, nullptr, &path)) && path) result = path;
    CoTaskMemFree(path);
    return result;
}

}

StartupLocations defaultStartupLocations()
{
    StartupLocations locations;
    locations.userFolder = knownFolder(FOLDERID_Startup);
    locations.commonFolder = knownFolder(FOLDERID_CommonStartup);
    locations.scheduledTasks = true;
    return locations;
}

StartupApproval parseStartupApproved(std::span<const std::uint8_t> value)
{
    StartupApproval result;
    if (value.empty()) return result;
    result.disabled = (value[0] & 1) != 0;
    if (value.size() >= 12)
        for (int i = 0; i < 8; ++i) result.changed |= static_cast<std::uint64_t>(value[4 + i]) << (8 * i);
    return result;
}

std::array<std::uint8_t, 12> startupApprovedValue(std::span<const std::uint8_t> previous, bool enabled, std::uint64_t now)
{
    std::array<std::uint8_t, 12> value{};
    const std::uint8_t flavor = !previous.empty() && (previous[0] & 0xfe) == 0x06 ? 0x06 : 0x02;
    value[0] = static_cast<std::uint8_t>(flavor | (enabled ? 0 : 1));
    if (!enabled)
        for (int i = 0; i < 8; ++i) value[4 + i] = static_cast<std::uint8_t>(now >> (8 * i));
    return value;
}

std::wstring startupTarget(std::wstring_view command)
{
    const auto expanded = expand(std::wstring(command));
    std::wstring_view rest = expanded;
    while (!rest.empty() && (rest.front() == L' ' || rest.front() == L'\t')) rest.remove_prefix(1);
    std::wstring path;
    if (!rest.empty() && rest.front() == L'"') {
        rest.remove_prefix(1);
        path = rest.substr(0, rest.find(L'"'));
    } else {
        // Unquoted paths with spaces resolve to the shortest existing prefix, as CreateProcess does.
        if (rest.substr(0, rest.find(L' ')).find_first_of(L"\\/") != std::wstring_view::npos) {
            for (auto end = rest.find(L' ');; end = rest.find(L' ', end + 1)) {
                const std::wstring candidate(rest.substr(0, end));
                if (isFile(candidate)) { path = candidate; break; }
                if (isFile(candidate + L".exe")) { path = candidate + L".exe"; break; }
                if (end == std::wstring_view::npos) break;
            }
        }
        if (path.empty()) path = rest.substr(0, rest.find(L' '));
    }
    if (!path.empty() && path.find_first_of(L"\\/") == std::wstring::npos) {
        std::wstring found(32768, L'\0');
        const auto length = SearchPathW(nullptr, path.c_str(), L".exe", static_cast<DWORD>(found.size()), found.data(), nullptr);
        if (length && length < found.size()) path.assign(found.data(), length);
    }
    return path;
}

std::vector<StartupItem> readStartupItems(const StartupLocations& locations)
{
    std::vector<StartupItem> items;
    for (const auto& source : registrySources) {
        const HKEY root = source.machine ? locations.machine : locations.user;
        const auto approvals = source.approved ? readValues(root, std::wstring(approvedPath) + source.approved, false) : Values{};
        const std::wstring location = std::wstring(source.machine ? L"HKLM\\" : L"HKCU\\") + source.path;
        for (const auto& [name, data] : readValues(root, source.path, true)) {
            if (items.size() >= maximumItems) return items;
            StartupItem item{source.source, source.approved ? StartupState::enabled : StartupState::runOnce, 0, name, text(data), location, {}};
            item.target = startupTarget(item.command);
            if (source.approved) approve(item, approvals);
            items.push_back(std::move(item));
        }
    }
    const HRESULT com = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    readFolder(locations.userFolder, StartupSource::userFolder, locations.user, items);
    readFolder(locations.commonFolder, StartupSource::commonFolder, locations.machine, items);
    if (locations.scheduledTasks && items.size() < maximumItems) readScheduledTasks(items);
    if (SUCCEEDED(com)) CoUninitialize();
    return items;
}

bool startupRegistryPlace(const StartupLocations& locations, StartupSource source, StartupRegistryPlace& place)
{
    for (const auto& entry : registrySources) {
        if (entry.source != source) continue;
        place.root = entry.machine ? locations.machine : locations.user;
        place.path = entry.path;
        place.approved = entry.approved ? entry.approved : L"";
        place.label = std::wstring(entry.machine ? L"HKLM\\" : L"HKCU\\") + entry.path;
        return true;
    }
    return false;
}

DWORD setStartupItemEnabled(const StartupLocations& locations, StartupSource source, std::wstring_view name, bool enabled)
{
    if (name.empty() || name.size() > 16383 || name.find(L'\0') != std::wstring_view::npos) return ERROR_INVALID_PARAMETER;
    const std::wstring value(name);
    // Tasks of other users or of the machine need an elevated caller; Task Scheduler then answers ERROR_ACCESS_DENIED.
    if (source == StartupSource::scheduledTask) return locations.scheduledTasks ? setScheduledTaskEnabled(value, enabled) : ERROR_NOT_SUPPORTED;
    const wchar_t* subkey{};
    // Machine-wide items use the same StartupApproved values under HKLM; writing them needs an elevated token,
    // so a standard user gets ERROR_ACCESS_DENIED and the UI offers to restart as administrator.
    HKEY root = locations.user;
    const RegistrySource* registry = source == StartupSource::userRun ? &registrySources[0]
        : source == StartupSource::machineRun ? &registrySources[2] : source == StartupSource::machineRun32 ? &registrySources[4] : nullptr;
    if (registry) {
        root = registry->machine ? locations.machine : locations.user;
        Key run;
        if (const auto error = RegOpenKeyExW(root, registry->path, 0, KEY_QUERY_VALUE, &run.value)) return error;
        DWORD type{};
        if (const auto error = RegQueryValueExW(run.value, value.c_str(), nullptr, &type, nullptr, nullptr)) return error;
        if (type != REG_SZ && type != REG_EXPAND_SZ) return ERROR_INVALID_DATA;
        subkey = registry->approved;
    } else if (source == StartupSource::userFolder || source == StartupSource::commonFolder) {
        const auto& folder = source == StartupSource::userFolder ? locations.userFolder : locations.commonFolder;
        if (value.find_first_of(L"\\/:") != std::wstring::npos || value == L"." || value == L".."
            || folder.empty() || !isFile(folder + L"\\" + value)) return ERROR_FILE_NOT_FOUND;
        root = source == StartupSource::userFolder ? locations.user : locations.machine;
        subkey = L"StartupFolder";
    } else return ERROR_NOT_SUPPORTED;
    Key approved;
    if (const auto error = RegCreateKeyExW(root, (std::wstring(approvedPath) + subkey).c_str(), 0, nullptr, 0,
        KEY_QUERY_VALUE | KEY_SET_VALUE, nullptr, &approved.value, nullptr)) return error;
    std::array<std::uint8_t, 64> previous{};
    DWORD size = static_cast<DWORD>(previous.size()), type{};
    std::span<const std::uint8_t> old;
    if (RegQueryValueExW(approved.value, value.c_str(), nullptr, &type, previous.data(), &size) == ERROR_SUCCESS && type == REG_BINARY)
        old = std::span<const std::uint8_t>(previous.data(), size);
    // Repeating the current state keeps the original FILETIME of disabling.
    if (!old.empty() && parseStartupApproved(old).disabled == !enabled) return ERROR_SUCCESS;
    FILETIME now{};
    GetSystemTimeAsFileTime(&now);
    const auto bytes = startupApprovedValue(old, enabled, (static_cast<std::uint64_t>(now.dwHighDateTime) << 32) | now.dwLowDateTime);
    return RegSetValueExW(approved.value, value.c_str(), 0, REG_BINARY, bytes.data(), static_cast<DWORD>(bytes.size()));
}

}
