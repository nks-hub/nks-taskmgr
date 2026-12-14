#include "service_backup.hpp"
#include <algorithm>
#include <iterator>
#include <cwchar>
#include <memory>

namespace nks {
namespace {

struct ScHandle {
    SC_HANDLE value{};
    explicit ScHandle(SC_HANDLE handle = nullptr) : value(handle) {}
    ScHandle(const ScHandle&) = delete;
    ScHandle& operator=(const ScHandle&) = delete;
    ~ScHandle() { if (value) CloseServiceHandle(value); }
};

constexpr std::wstring_view essentialServices[] = {
    L"AudioEndpointBuilder", L"Audiosrv", L"BFE", L"BITS", L"BrokerInfrastructure", L"CDPSvc", L"CoreMessagingRegistrar", L"CryptSvc", L"DcomLaunch",
    L"Dhcp", L"DispBrokerDesktopSvc", L"Dnscache", L"DPS", L"DsmSvc", L"EventLog", L"EventSystem", L"gpsvc", L"iphlpsvc", L"KeyIso", L"LanmanServer",
    L"LanmanWorkstation", L"lmhosts", L"LSM", L"mpssvc", L"MpsSvc", L"msiserver", L"Netlogon", L"netprofm", L"NlaSvc", L"nsi", L"PlugPlay", L"Power",
    L"ProfSvc", L"RpcEptMapper", L"RpcSs", L"SamSs", L"Schedule", L"seclogon", L"SecurityHealthService", L"SENS", L"Sense", L"SgrmBroker",
    L"StateRepository", L"SystemEventsBroker", L"TermService", L"Themes", L"TimeBrokerSvc", L"TrustedInstaller", L"UserManager", L"UsoSvc",
    L"W32Time", L"WaaSMedicSvc", L"Wcmsvc", L"WdNisSvc", L"WinDefend", L"Winmgmt", L"WlanSvc", L"WpnService", L"wscsvc", L"wuauserv", L"CertPropSvc",
    L"Spooler"};

bool sameText(std::wstring_view left, std::wstring_view right)
{
    return CompareStringOrdinal(left.data(), static_cast<int>(left.size()), right.data(), static_cast<int>(right.size()), TRUE) == CSTR_EQUAL;
}

bool startsWithText(std::wstring_view text, std::wstring_view prefix)
{
    return text.size() >= prefix.size() && sameText(text.substr(0, prefix.size()), prefix);
}

std::wstring expand(const std::wstring& value)
{
    const auto size = ExpandEnvironmentStringsW(value.c_str(), nullptr, 0);
    if (!size || size > 32768) return value;
    std::wstring result(size, L'\0');
    const auto written = ExpandEnvironmentStringsW(value.c_str(), result.data(), size);
    if (!written || written > size) return value;
    result.resize(written - 1);
    return result;
}

/// The program of a service command line: its quoted first part, or the text up to the first space.
std::wstring program(const std::wstring& path)
{
    std::wstring_view text = path;
    while (!text.empty() && (text.front() == L' ' || text.front() == L'\t')) text.remove_prefix(1);
    if (!text.empty() && text.front() == L'"') {
        text.remove_prefix(1);
        return std::wstring(text.substr(0, text.find(L'"')));
    }
    return std::wstring(text.substr(0, text.find(L' ')));
}

std::wstring text(std::uint32_t value) { return std::to_wstring(value); }

bool number(const std::wstring* value, std::uint32_t& result)
{
    if (!value || value->empty() || value->size() > 10 || !std::all_of(value->begin(), value->end(), [](wchar_t c) { return c >= L'0' && c <= L'9'; })) return false;
    const auto parsed = std::stoull(*value);
    if (parsed > UINT32_MAX) return false;
    result = static_cast<std::uint32_t>(parsed);
    return true;
}

template<class Header> bool queryBuffer(SC_HANDLE service, DWORD level, std::vector<std::byte>& buffer)
{
    DWORD needed = 0;
    buffer.assign(sizeof(Header) + 256, std::byte{});
    for (int attempt = 0; attempt < 4; ++attempt) {
        if (QueryServiceConfig2W(service, level, reinterpret_cast<LPBYTE>(buffer.data()), static_cast<DWORD>(buffer.size()), &needed)) return true;
        if (GetLastError() != ERROR_INSUFFICIENT_BUFFER || needed <= buffer.size()) return false;
        buffer.assign(needed, std::byte{});
    }
    return false;
}

std::wstring wideOf(const wchar_t* value) { return value ? std::wstring(value) : std::wstring(); }

void enableShutdownPrivilege()
{
    HANDLE token{};
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, &token)) return;
    TOKEN_PRIVILEGES privileges{};
    privileges.PrivilegeCount = 1;
    privileges.Privileges[0].Attributes = SE_PRIVILEGE_ENABLED;
    if (LookupPrivilegeValueW(nullptr, SE_SHUTDOWN_NAME, &privileges.Privileges[0].Luid)) AdjustTokenPrivileges(token, FALSE, &privileges, 0, nullptr, nullptr);
    CloseHandle(token);
}

}

bool serviceEssential(std::wstring_view name) noexcept
{
    return std::any_of(std::begin(essentialServices), std::end(essentialServices), [&](std::wstring_view known) { return sameText(name, known); });
}

ServiceRefusal serviceDeletionRefusal(const ServiceConfigBackup& config, std::wstring_view windowsDirectory)
{
    constexpr std::uint32_t driverTypes = SERVICE_KERNEL_DRIVER | SERVICE_FILE_SYSTEM_DRIVER | SERVICE_RECOGNIZER_DRIVER | SERVICE_ADAPTER;
    if ((config.type & driverTypes) || !(config.type & (SERVICE_WIN32_OWN_PROCESS | SERVICE_WIN32_SHARE_PROCESS))) return ServiceRefusal::driver;
    if (serviceEssential(config.name)) return ServiceRefusal::essential;
    const auto image = expand(program(config.path));
    std::wstring root(windowsDirectory);
    while (!root.empty() && root.back() == L'\\') root.pop_back();
    if (startsWithText(image, L"\\SystemRoot\\") || (!root.empty() && startsWithText(image, root + L"\\"))) return ServiceRefusal::windowsBinary;
    return ServiceRefusal::none;
}

bool serviceAccountNeedsPassword(std::wstring_view account) noexcept
{
    if (account.empty() || sameText(account, L"LocalSystem") || account.back() == L'$') return false;
    return !(startsWithText(account, L"NT AUTHORITY\\") || startsWithText(account, L"NT SERVICE\\"));
}

BackupFields serviceBackupFields(const ServiceConfigBackup& config)
{
    BackupFields fields;
    fields.add(L"name", config.name); fields.add(L"display", config.display); fields.add(L"description", config.description);
    fields.add(L"type", text(config.type)); fields.add(L"start", text(config.start)); fields.add(L"delayed", config.delayed ? L"1" : L"0");
    fields.add(L"error", text(config.errorControl)); fields.add(L"path", config.path); fields.add(L"group", config.group); fields.add(L"account", config.account);
    for (std::size_t i = 0; i < config.dependencies.size(); ++i) fields.add(L"dependency." + std::to_wstring(i + 1), config.dependencies[i]);
    if (config.hasRecovery) {
        fields.add(L"recovery.reset", text(config.resetSeconds)); fields.add(L"recovery.reboot", config.rebootMessage);
        fields.add(L"recovery.command", config.recoveryCommand); fields.add(L"recovery.error-exit", config.recoveryOnErrorExit ? L"1" : L"0");
        for (std::size_t i = 0; i < config.actions.size(); ++i)
            fields.add(L"recovery.action." + std::to_wstring(i + 1), text(config.actions[i].type) + L":" + text(config.actions[i].delayMs));
    }
    return fields;
}

bool serviceFromBackupFields(const BackupFields& fields, ServiceConfigBackup& config)
{
    config = {};
    config.name = fields.get(L"name"); config.display = fields.get(L"display"); config.description = fields.get(L"description");
    config.path = fields.get(L"path"); config.group = fields.get(L"group"); config.account = fields.get(L"account");
    if (config.name.empty() || config.name.size() > 256 || config.path.empty() || !number(fields.find(L"type"), config.type) || !number(fields.find(L"start"), config.start)
        || !number(fields.find(L"error"), config.errorControl)) return false;
    config.delayed = fields.get(L"delayed") == L"1";
    for (std::size_t i = 1;; ++i) {
        const auto* value = fields.find(L"dependency." + std::to_wstring(i));
        if (!value) break;
        if (i > 1024) return false;
        config.dependencies.push_back(*value);
    }
    if (fields.find(L"recovery.reset")) {
        config.hasRecovery = true;
        if (!number(fields.find(L"recovery.reset"), config.resetSeconds)) return false;
        config.rebootMessage = fields.get(L"recovery.reboot"); config.recoveryCommand = fields.get(L"recovery.command");
        config.recoveryOnErrorExit = fields.get(L"recovery.error-exit") == L"1";
        for (std::size_t i = 1;; ++i) {
            const auto* value = fields.find(L"recovery.action." + std::to_wstring(i));
            if (!value) break;
            const auto colon = value->find(L':');
            if (i > 16 || colon == std::wstring::npos) return false;
            const std::wstring type = value->substr(0, colon), delay = value->substr(colon + 1);
            ServiceRecoveryAction action;
            if (!number(&type, action.type) || !number(&delay, action.delayMs) || action.type > SC_ACTION_RUN_COMMAND) return false;
            config.actions.push_back(action);
        }
    }
    return true;
}

DWORD readServiceConfig(SC_HANDLE service, std::wstring_view name, ServiceConfigBackup& config)
{
    config = {};
    config.name = std::wstring(name);
    DWORD needed = 0;
    std::vector<std::byte> buffer(1024);
    for (int attempt = 0; attempt < 4; ++attempt) {
        if (QueryServiceConfigW(service, reinterpret_cast<LPQUERY_SERVICE_CONFIGW>(buffer.data()), static_cast<DWORD>(buffer.size()), &needed)) break;
        const auto error = GetLastError();
        if (error != ERROR_INSUFFICIENT_BUFFER || needed <= buffer.size() || attempt == 3) return error ? error : ERROR_GEN_FAILURE;
        buffer.assign(needed, std::byte{});
    }
    const auto& basic = *reinterpret_cast<const QUERY_SERVICE_CONFIGW*>(buffer.data());
    config.type = basic.dwServiceType; config.start = basic.dwStartType; config.errorControl = basic.dwErrorControl;
    config.path = wideOf(basic.lpBinaryPathName); config.group = wideOf(basic.lpLoadOrderGroup); config.account = wideOf(basic.lpServiceStartName);
    config.display = wideOf(basic.lpDisplayName);
    for (const wchar_t* item = basic.lpDependencies; item && *item;) {
        config.dependencies.emplace_back(item);
        item += config.dependencies.back().size() + 1;
    }
    std::vector<std::byte> extra;
    if (queryBuffer<SERVICE_DESCRIPTIONW>(service, SERVICE_CONFIG_DESCRIPTION, extra))
        config.description = wideOf(reinterpret_cast<const SERVICE_DESCRIPTIONW*>(extra.data())->lpDescription);
    if (queryBuffer<SERVICE_DELAYED_AUTO_START_INFO>(service, SERVICE_CONFIG_DELAYED_AUTO_START_INFO, extra))
        config.delayed = reinterpret_cast<const SERVICE_DELAYED_AUTO_START_INFO*>(extra.data())->fDelayedAutostart != FALSE;
    if (queryBuffer<SERVICE_FAILURE_ACTIONSW>(service, SERVICE_CONFIG_FAILURE_ACTIONS, extra)) {
        const auto& failure = *reinterpret_cast<const SERVICE_FAILURE_ACTIONSW*>(extra.data());
        if (failure.cActions || failure.dwResetPeriod || failure.lpCommand || failure.lpRebootMsg) {
            config.hasRecovery = true;
            config.resetSeconds = failure.dwResetPeriod; config.rebootMessage = wideOf(failure.lpRebootMsg); config.recoveryCommand = wideOf(failure.lpCommand);
            for (DWORD i = 0; i < failure.cActions && i < 16 && failure.lpsaActions; ++i) config.actions.push_back({static_cast<std::uint32_t>(failure.lpsaActions[i].Type), failure.lpsaActions[i].Delay});
        }
    }
    if (queryBuffer<SERVICE_FAILURE_ACTIONS_FLAG>(service, SERVICE_CONFIG_FAILURE_ACTIONS_FLAG, extra))
        config.recoveryOnErrorExit = reinterpret_cast<const SERVICE_FAILURE_ACTIONS_FLAG*>(extra.data())->fFailureActionsOnNonCrashFailures != FALSE;
    return ERROR_SUCCESS;
}

DWORD deleteService(std::wstring_view name, const std::wstring& backupFolder, bool dryRun, ServiceRefusal& refusal, bool& running, std::wstring& backupFile)
{
    refusal = ServiceRefusal::none; running = false; backupFile.clear();
    if (name.empty() || name.size() > 256 || name.find(L'\0') != std::wstring_view::npos || (!dryRun && backupFolder.empty())) return ERROR_INVALID_PARAMETER;
    const std::wstring service(name);
    ScHandle manager(OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT));
    if (!manager.value) return GetLastError();
    // The rights to delete are asked for up front, so a caller without them is refused before anything is written.
    ScHandle handle(OpenServiceW(manager.value, service.c_str(), SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS | DELETE));
    if (!handle.value) {
        const auto error = GetLastError();
        if (error != ERROR_ACCESS_DENIED) return error;
        // A standard user cannot open it for deletion; the configuration is still read so that the refusal by rule comes first.
        ScHandle readOnly(OpenServiceW(manager.value, service.c_str(), SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS));
        ServiceConfigBackup config;
        if (readOnly.value && readServiceConfig(readOnly.value, name, config) == ERROR_SUCCESS) {
            wchar_t windows[MAX_PATH]{};
            GetWindowsDirectoryW(windows, MAX_PATH);
            refusal = serviceDeletionRefusal(config, windows);
            if (refusal != ServiceRefusal::none) return ERROR_SUCCESS;
        }
        return ERROR_ACCESS_DENIED;
    }
    ServiceConfigBackup config;
    if (const auto error = readServiceConfig(handle.value, name, config)) return error;
    wchar_t windows[MAX_PATH]{};
    GetWindowsDirectoryW(windows, MAX_PATH);
    refusal = serviceDeletionRefusal(config, windows);
    if (refusal != ServiceRefusal::none) return ERROR_SUCCESS;
    SERVICE_STATUS_PROCESS status{};
    DWORD size = 0;
    running = QueryServiceStatusEx(handle.value, SC_STATUS_PROCESS_INFO, reinterpret_cast<LPBYTE>(&status), sizeof(status), &size) && status.dwCurrentState != SERVICE_STOPPED;
    if (dryRun) return ERROR_SUCCESS;
    SYSTEMTIME now{};
    GetSystemTime(&now);
    const auto content = serializeBackup(BackupKind::service, backupTimestamp(now, false), serviceBackupFields(config));
    if (content.empty()) return ERROR_NO_UNICODE_TRANSLATION;
    std::wstring file;
    if (const auto error = writeBackupFile(backupFolder, L"service-" + service, now, content, file)) return error;
    BackupKind kind{};
    std::wstring created;
    BackupFields stored;
    ServiceConfigBackup again;
    if (!readBackupFile(backupFolder, file, kind, created, stored) || kind != BackupKind::service || !serviceFromBackupFields(stored, again) || again.name != config.name
        || again.path != config.path || again.dependencies != config.dependencies || again.description != config.description) {
        removeBackup(backupFolder, file);
        return ERROR_WRITE_FAULT;
    }
    if (!DeleteService(handle.value)) {
        const auto error = GetLastError();
        removeBackup(backupFolder, file);
        return error ? error : ERROR_GEN_FAILURE;
    }
    backupFile = file;
    return ERROR_SUCCESS;
}

DWORD restoreServiceBackup(const std::wstring& backupFolder, const std::wstring& backupFile, bool& needsPassword)
{
    needsPassword = false;
    BackupKind kind{};
    std::wstring created;
    BackupFields fields;
    ServiceConfigBackup config;
    if (!readBackupFile(backupFolder, backupFile, kind, created, fields) || kind != BackupKind::service || !serviceFromBackupFields(fields, config)) return ERROR_INVALID_DATA;
    ScHandle manager(OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT | SC_MANAGER_CREATE_SERVICE));
    if (!manager.value) return GetLastError();
    std::wstring dependencies;
    for (const auto& item : config.dependencies) { dependencies += item; dependencies += L'\0'; }
    if (!config.dependencies.empty()) dependencies += L'\0';
    // The group order tag is not kept; Windows assigns one when the group is named.
    ScHandle service(CreateServiceW(manager.value, config.name.c_str(), config.display.empty() ? nullptr : config.display.c_str(), SERVICE_ALL_ACCESS,
        config.type, config.start, config.errorControl, config.path.c_str(), config.group.empty() ? nullptr : config.group.c_str(), nullptr,
        dependencies.empty() ? nullptr : dependencies.c_str(), config.account.empty() ? nullptr : config.account.c_str(), nullptr));
    if (!service.value) return GetLastError();
    const auto undo = [&](DWORD error) {
        DeleteService(service.value);
        return error ? error : ERROR_GEN_FAILURE;
    };
    if (!config.description.empty()) {
        SERVICE_DESCRIPTIONW description{const_cast<LPWSTR>(config.description.c_str())};
        if (!ChangeServiceConfig2W(service.value, SERVICE_CONFIG_DESCRIPTION, &description)) return undo(GetLastError());
    }
    if (config.delayed && config.start == SERVICE_AUTO_START) {
        SERVICE_DELAYED_AUTO_START_INFO delayed{TRUE};
        if (!ChangeServiceConfig2W(service.value, SERVICE_CONFIG_DELAYED_AUTO_START_INFO, &delayed)) return undo(GetLastError());
    }
    if (config.hasRecovery) {
        std::vector<SC_ACTION> actions;
        for (const auto& action : config.actions) actions.push_back({static_cast<SC_ACTION_TYPE>(action.type), action.delayMs});
        SERVICE_FAILURE_ACTIONSW failure{};
        failure.dwResetPeriod = config.resetSeconds;
        failure.lpRebootMsg = config.rebootMessage.empty() ? nullptr : const_cast<LPWSTR>(config.rebootMessage.c_str());
        failure.lpCommand = config.recoveryCommand.empty() ? nullptr : const_cast<LPWSTR>(config.recoveryCommand.c_str());
        failure.cActions = static_cast<DWORD>(actions.size());
        failure.lpsaActions = actions.empty() ? nullptr : actions.data();
        enableShutdownPrivilege();
        if (!ChangeServiceConfig2W(service.value, SERVICE_CONFIG_FAILURE_ACTIONS, &failure)) return undo(GetLastError());
        SERVICE_FAILURE_ACTIONS_FLAG flag{config.recoveryOnErrorExit ? TRUE : FALSE};
        if (!ChangeServiceConfig2W(service.value, SERVICE_CONFIG_FAILURE_ACTIONS_FLAG, &flag)) return undo(GetLastError());
    }
    needsPassword = serviceAccountNeedsPassword(config.account);
    removeBackup(backupFolder, backupFile);
    return ERROR_SUCCESS;
}

}
