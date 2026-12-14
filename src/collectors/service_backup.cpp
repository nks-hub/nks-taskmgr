#include "service_backup.hpp"
#include <objbase.h>
#include <sddl.h>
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

struct RegKey {
    HKEY value{};
    ~RegKey() { if (value) RegCloseKey(value); }
};

constexpr std::uint32_t userServiceTypes = 0x40 | 0x80; // SERVICE_USER_SERVICE and SERVICE_USERSERVICE_INSTANCE

constexpr std::wstring_view essentialServices[] = {
    L"AudioEndpointBuilder", L"Audiosrv", L"BFE", L"BITS", L"BrokerInfrastructure", L"CDPSvc", L"CoreMessagingRegistrar", L"CryptSvc", L"DcomLaunch",
    L"Dhcp", L"DispBrokerDesktopSvc", L"Dnscache", L"DPS", L"DsmSvc", L"EventLog", L"EventSystem", L"gpsvc", L"iphlpsvc", L"KeyIso", L"LanmanServer",
    L"LanmanWorkstation", L"lmhosts", L"LSM", L"mpssvc", L"MpsSvc", L"msiserver", L"Netlogon", L"netprofm", L"NlaSvc", L"nsi", L"PlugPlay", L"Power",
    L"ProfSvc", L"RpcEptMapper", L"RpcSs", L"SamSs", L"Schedule", L"seclogon", L"SecurityHealthService", L"SENS", L"Sense", L"SgrmBroker",
    L"StateRepository", L"SystemEventsBroker", L"TermService", L"Themes", L"TimeBrokerSvc", L"TrustedInstaller", L"UserManager", L"UsoSvc",
    L"W32Time", L"WaaSMedicSvc", L"Wcmsvc", L"WdNisSvc", L"WinDefend", L"Winmgmt", L"WlanSvc", L"WpnService", L"wscsvc", L"wuauserv", L"CertPropSvc",
    L"Spooler"};

// Values of the service key that the service manager writes and reads itself; a restored service gets them from CreateService and
// ChangeServiceConfig, never from the copy of the key.
constexpr std::wstring_view ownedValues[] = {
    L"Type", L"Start", L"ErrorControl", L"ImagePath", L"DisplayName", L"ObjectName", L"Group", L"Tag", L"DependOnService", L"DependOnGroup", L"Description",
    L"FailureActions", L"FailureActionsOnNonCrashFailures", L"DelayedAutostart", L"TriggerInfo", L"Security", L"DeleteFlag",
    L"ServiceSidType", L"RequiredPrivileges", L"PreshutdownTimeout"};
constexpr std::wstring_view ownedSubkeys[] = {L"Security", L"TriggerInfo"};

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

/// Reads one level of QueryServiceConfig2; zero or the Windows error.
DWORD queryLevel(SC_HANDLE service, DWORD level, std::size_t minimum, std::vector<std::byte>& buffer)
{
    DWORD needed = 0;
    buffer.assign(std::max<std::size_t>(minimum, 8) + 256, std::byte{});
    for (int attempt = 0; attempt < 4; ++attempt) {
        if (QueryServiceConfig2W(service, level, reinterpret_cast<LPBYTE>(buffer.data()), static_cast<DWORD>(buffer.size()), &needed)) return ERROR_SUCCESS;
        const auto error = GetLastError();
        if (error != ERROR_INSUFFICIENT_BUFFER || needed <= buffer.size()) return error ? error : ERROR_GEN_FAILURE;
        buffer.assign(needed, std::byte{});
    }
    return ERROR_INSUFFICIENT_BUFFER;
}

std::wstring wideOf(const wchar_t* value) { return value ? std::wstring(value) : std::wstring(); }

void enablePrivileges(std::initializer_list<const wchar_t*> names)
{
    HANDLE token{};
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, &token)) return;
    for (const auto* name : names) {
        TOKEN_PRIVILEGES privileges{};
        privileges.PrivilegeCount = 1;
        privileges.Privileges[0].Attributes = SE_PRIVILEGE_ENABLED;
        if (LookupPrivilegeValueW(nullptr, name, &privileges.Privileges[0].Luid)) AdjustTokenPrivileges(token, FALSE, &privileges, 0, nullptr, nullptr);
    }
    CloseHandle(token);
}

std::wstring guidText(const GUID& guid)
{
    wchar_t buffer[64]{};
    return StringFromGUID2(guid, buffer, 64) ? std::wstring(buffer) : std::wstring();
}

DWORD readSecurity(SC_HANDLE service, std::wstring& sddl)
{
    constexpr SECURITY_INFORMATION parts = OWNER_SECURITY_INFORMATION | GROUP_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION;
    DWORD needed = 0;
    std::vector<std::byte> descriptor(256);
    for (int attempt = 0; attempt < 4; ++attempt) {
        if (QueryServiceObjectSecurity(service, parts, reinterpret_cast<PSECURITY_DESCRIPTOR>(descriptor.data()), static_cast<DWORD>(descriptor.size()), &needed)) break;
        const auto error = GetLastError();
        if (error != ERROR_INSUFFICIENT_BUFFER || needed <= descriptor.size() || attempt == 3) return error ? error : ERROR_GEN_FAILURE;
        descriptor.assign(needed, std::byte{});
    }
    LPWSTR string{};
    if (!ConvertSecurityDescriptorToStringSecurityDescriptorW(reinterpret_cast<PSECURITY_DESCRIPTOR>(descriptor.data()), SDDL_REVISION_1, parts, &string, nullptr)) return GetLastError();
    sddl = string;
    LocalFree(string);
    return sddl.empty() ? ERROR_INVALID_DATA : ERROR_SUCCESS;
}

DWORD readExtras(SC_HANDLE service, ServiceConfigBackup& config)
{
    std::vector<std::byte> buffer;
    if (const auto error = queryLevel(service, SERVICE_CONFIG_SERVICE_SID_INFO, sizeof(SERVICE_SID_INFO), buffer)) return error;
    config.sidType = reinterpret_cast<const SERVICE_SID_INFO*>(buffer.data())->dwServiceSidType;
    if (const auto error = queryLevel(service, SERVICE_CONFIG_REQUIRED_PRIVILEGES_INFO, sizeof(SERVICE_REQUIRED_PRIVILEGES_INFOW), buffer)) return error;
    for (const wchar_t* item = reinterpret_cast<const SERVICE_REQUIRED_PRIVILEGES_INFOW*>(buffer.data())->pmszRequiredPrivileges; item && *item;) {
        config.privileges.emplace_back(item);
        item += config.privileges.back().size() + 1;
    }
    if (const auto error = queryLevel(service, SERVICE_CONFIG_PRESHUTDOWN_INFO, sizeof(SERVICE_PRESHUTDOWN_INFO), buffer)) return error;
    config.preshutdownMs = reinterpret_cast<const SERVICE_PRESHUTDOWN_INFO*>(buffer.data())->dwPreshutdownTimeout;
    if (const auto error = queryLevel(service, SERVICE_CONFIG_TRIGGER_INFO, sizeof(SERVICE_TRIGGER_INFO), buffer)) return error;
    const auto& info = *reinterpret_cast<const SERVICE_TRIGGER_INFO*>(buffer.data());
    if (info.cTriggers > 64 || (info.cTriggers && !info.pTriggers)) return ERROR_INVALID_DATA;
    for (DWORD i = 0; i < info.cTriggers; ++i) {
        const auto& source = info.pTriggers[i];
        ServiceTrigger trigger;
        trigger.type = source.dwTriggerType; trigger.action = source.dwAction;
        if (source.pTriggerSubtype) trigger.subtype = guidText(*source.pTriggerSubtype);
        if (source.cDataItems > 64 || (source.cDataItems && !source.pDataItems)) return ERROR_INVALID_DATA;
        for (DWORD item = 0; item < source.cDataItems; ++item) {
            const auto& data = source.pDataItems[item];
            if (data.cbData > 65536 || (data.cbData && !data.pData)) return ERROR_INVALID_DATA;
            trigger.items.push_back({data.dwDataType, std::vector<std::uint8_t>(data.pData, data.pData + data.cbData)});
        }
        config.triggers.push_back(std::move(trigger));
    }
    return readSecurity(service, config.security);
}

DWORD captureKey(HKEY key, const std::wstring& relative, unsigned depth, RegistryTree& tree, const RegistryTreeLimits& limits, std::size_t& bytes)
{
    if (depth > limits.depth || tree.keys.size() >= limits.keys) return ERROR_FILE_TOO_LARGE;
    const auto index = static_cast<std::uint32_t>(tree.keys.size());
    tree.keys.push_back(relative);
    DWORD subkeys{}, longestSubkey{}, values{}, longestName{}, longestData{};
    if (const auto error = RegQueryInfoKeyW(key, nullptr, nullptr, nullptr, &subkeys, &longestSubkey, nullptr, &values, &longestName, &longestData, nullptr, nullptr)) return static_cast<DWORD>(error);
    if (values > limits.values) return ERROR_FILE_TOO_LARGE;
    std::wstring name(static_cast<std::size_t>(longestName) + 1, L'\0');
    std::vector<std::uint8_t> data(std::max<DWORD>(longestData, 1));
    for (DWORD i = 0; i < values; ++i) {
        DWORD nameLength = longestName + 1, type{}, size = longestData;
        if (const auto error = RegEnumValueW(key, i, name.data(), &nameLength, nullptr, &type, data.data(), &size)) return static_cast<DWORD>(error);
        if (tree.values.size() >= limits.values || size > limits.bytes || bytes + size > limits.bytes) return ERROR_FILE_TOO_LARGE;
        bytes += size;
        tree.values.push_back({index, std::wstring(name.data(), nameLength), type, std::vector<std::uint8_t>(data.begin(), data.begin() + size)});
    }
    std::wstring child(static_cast<std::size_t>(longestSubkey) + 1, L'\0');
    for (DWORD i = 0; i < subkeys; ++i) {
        DWORD length = longestSubkey + 1;
        if (const auto error = RegEnumKeyExW(key, i, child.data(), &length, nullptr, nullptr, nullptr, nullptr)) return static_cast<DWORD>(error);
        const std::wstring leaf(child.data(), length);
        RegKey opened;
        if (const auto error = RegOpenKeyExW(key, leaf.c_str(), REG_OPTION_OPEN_LINK, KEY_READ | KEY_WOW64_64KEY, &opened.value)) return static_cast<DWORD>(error);
        if (const auto error = captureKey(opened.value, relative.empty() ? leaf : relative + L"\\" + leaf, depth + 1, tree, limits, bytes)) return error;
    }
    return ERROR_SUCCESS;
}

bool hexPart(const std::wstring& part, std::vector<std::uint8_t>& bytes)
{
    bytes.clear();
    return part == L"-" || fromHex(part, bytes);
}

bool nameOfHex(const std::wstring& part, std::wstring& name)
{
    std::vector<std::uint8_t> bytes;
    if (!hexPart(part, bytes) || bytes.size() % sizeof(wchar_t)) return false;
    name.assign(bytes.size() / sizeof(wchar_t), L'\0');
    std::copy(bytes.begin(), bytes.end(), reinterpret_cast<std::uint8_t*>(name.data()));
    return name.find(L'\0') == std::wstring::npos;
}

}

DWORD captureRegistryTree(HKEY root, const std::wstring& path, RegistryTree& tree, const RegistryTreeLimits& limits)
{
    tree = {};
    RegKey key;
    if (const auto error = RegOpenKeyExW(root, path.c_str(), REG_OPTION_OPEN_LINK, KEY_READ | KEY_WOW64_64KEY, &key.value)) return static_cast<DWORD>(error);
    std::size_t bytes = 0;
    const auto error = captureKey(key.value, L"", 0, tree, limits, bytes);
    if (error) tree = {};
    return error;
}

DWORD writeRegistryTree(HKEY root, const std::wstring& path, const RegistryTree& tree, bool serviceKey)
{
    std::vector<RegKey> keys(tree.keys.size());
    std::vector<bool> skipped(tree.keys.size(), false);
    for (std::size_t i = 0; i < tree.keys.size(); ++i) {
        const auto& relative = tree.keys[i];
        const auto top = relative.substr(0, relative.find(L'\\'));
        if (serviceKey && !relative.empty() && std::any_of(std::begin(ownedSubkeys), std::end(ownedSubkeys), [&](std::wstring_view owned) { return sameText(top, owned); })) { skipped[i] = true; continue; }
        const auto full = relative.empty() ? path : path + L"\\" + relative;
        if (const auto error = RegCreateKeyExW(root, full.c_str(), 0, nullptr, 0, KEY_SET_VALUE | KEY_WOW64_64KEY, nullptr, &keys[i].value, nullptr)) return static_cast<DWORD>(error);
    }
    for (const auto& value : tree.values) {
        if (value.key >= tree.keys.size()) return ERROR_INVALID_DATA;
        if (skipped[value.key] || (serviceKey && value.key == 0 && serviceOwnedValue(value.name))) continue;
        if (const auto error = RegSetValueExW(keys[value.key].value, value.name.c_str(), 0, value.type, value.data.empty() ? nullptr : value.data.data(), static_cast<DWORD>(value.data.size())))
            return static_cast<DWORD>(error);
    }
    return ERROR_SUCCESS;
}

bool serviceOwnedValue(std::wstring_view name) noexcept
{
    return std::any_of(std::begin(ownedValues), std::end(ownedValues), [&](std::wstring_view owned) { return sameText(name, owned); });
}

bool serviceOwnedSubkey(std::wstring_view name) noexcept
{
    return std::any_of(std::begin(ownedSubkeys), std::end(ownedSubkeys), [&](std::wstring_view owned) { return sameText(name, owned); });
}

bool serviceEssential(std::wstring_view name) noexcept
{
    return std::any_of(std::begin(essentialServices), std::end(essentialServices), [&](std::wstring_view known) { return sameText(name, known); });
}

ServiceRefusal serviceDeletionRefusal(const ServiceConfigBackup& config, std::wstring_view windowsDirectory)
{
    constexpr std::uint32_t driverTypes = SERVICE_KERNEL_DRIVER | SERVICE_FILE_SYSTEM_DRIVER | SERVICE_RECOGNIZER_DRIVER | SERVICE_ADAPTER;
    if (config.type & userServiceTypes) return ServiceRefusal::userService;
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
    fields.add(L"sid-type", text(config.sidType)); fields.add(L"preshutdown", text(config.preshutdownMs));
    for (std::size_t i = 0; i < config.privileges.size(); ++i) fields.add(L"privilege." + std::to_wstring(i + 1), config.privileges[i]);
    for (std::size_t i = 0; i < config.triggers.size(); ++i) {
        const auto& trigger = config.triggers[i];
        const auto prefix = L"trigger." + std::to_wstring(i + 1);
        fields.add(prefix, text(trigger.type) + L":" + text(trigger.action) + L":" + (trigger.subtype.empty() ? std::wstring(L"-") : trigger.subtype));
        for (std::size_t item = 0; item < trigger.items.size(); ++item)
            fields.add(prefix + L".item." + std::to_wstring(item + 1), text(trigger.items[item].type) + L":" + (trigger.items[item].data.empty() ? std::wstring(L"-") : toHex(trigger.items[item].data)));
    }
    fields.add(L"security", config.security);
    for (std::size_t i = 0; i < config.tree.keys.size(); ++i) fields.add(L"regkey." + std::to_wstring(i), config.tree.keys[i]);
    for (std::size_t i = 0; i < config.tree.values.size(); ++i) {
        const auto& value = config.tree.values[i];
        const auto index = std::to_wstring(i + 1);
        std::vector<std::uint8_t> nameBytes(value.name.size() * sizeof(wchar_t));
        std::copy_n(reinterpret_cast<const std::uint8_t*>(value.name.data()), nameBytes.size(), nameBytes.begin());
        fields.add(L"regval." + index, text(value.key) + L" " + text(value.type) + L" " + (nameBytes.empty() ? std::wstring(L"-") : toHex(nameBytes)) + L" " + (value.data.empty() ? std::wstring(L"-") : toHex(value.data)));
        // A line for the reader of the file; a restore does not use it.
        fields.add(L"regtext." + index, (config.tree.keys[value.key].empty() ? std::wstring() : config.tree.keys[value.key] + L"\\") + (value.name.empty() ? std::wstring(L"(default)") : value.name)
            + L" type " + text(value.type) + L", " + std::to_wstring(value.data.size()) + L" bytes");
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
    if (!number(fields.find(L"sid-type"), config.sidType) || !number(fields.find(L"preshutdown"), config.preshutdownMs) || !fields.find(L"security")) return false;
    config.security = fields.get(L"security");
    for (std::size_t i = 1;; ++i) {
        const auto* value = fields.find(L"privilege." + std::to_wstring(i));
        if (!value) break;
        if (i > 64 || value->empty()) return false;
        config.privileges.push_back(*value);
    }
    for (std::size_t i = 1;; ++i) {
        const auto prefix = L"trigger." + std::to_wstring(i);
        const auto* value = fields.find(prefix);
        if (!value) break;
        if (i > 64) return false;
        const auto first = value->find(L':'), second = first == std::wstring::npos ? first : value->find(L':', first + 1);
        if (second == std::wstring::npos) return false;
        const std::wstring type = value->substr(0, first), action = value->substr(first + 1, second - first - 1), subtype = value->substr(second + 1);
        ServiceTrigger trigger;
        if (!number(&type, trigger.type) || !number(&action, trigger.action) || subtype.empty()) return false;
        if (subtype != L"-") {
            GUID guid{};
            if (CLSIDFromString(subtype.c_str(), &guid) != S_OK) return false;
            trigger.subtype = subtype;
        }
        for (std::size_t item = 1;; ++item) {
            const auto* part = fields.find(prefix + L".item." + std::to_wstring(item));
            if (!part) break;
            const auto colon = part->find(L':');
            if (item > 64 || colon == std::wstring::npos) return false;
            const std::wstring itemType = part->substr(0, colon), hex = part->substr(colon + 1);
            ServiceTriggerItem entry;
            if (!number(&itemType, entry.type) || !hexPart(hex, entry.data)) return false;
            trigger.items.push_back(std::move(entry));
        }
        config.triggers.push_back(std::move(trigger));
    }
    for (std::size_t i = 0;; ++i) {
        const auto* value = fields.find(L"regkey." + std::to_wstring(i));
        if (!value) break;
        if (i > 100000) return false;
        config.tree.keys.push_back(*value);
    }
    if (config.tree.keys.empty() || !config.tree.keys[0].empty()) return false;
    for (std::size_t i = 1;; ++i) {
        const auto* value = fields.find(L"regval." + std::to_wstring(i));
        if (!value) break;
        if (i > 1000000) return false;
        std::vector<std::wstring> parts;
        for (std::size_t at = 0;;) {
            const auto space = value->find(L' ', at);
            parts.push_back(value->substr(at, space == std::wstring::npos ? space : space - at));
            if (space == std::wstring::npos) break;
            at = space + 1;
        }
        RegistryValueCopy copy;
        if (parts.size() != 4 || !number(&parts[0], copy.key) || !number(&parts[1], copy.type) || copy.key >= config.tree.keys.size() || !nameOfHex(parts[2], copy.name) || !hexPart(parts[3], copy.data)) return false;
        config.tree.values.push_back(std::move(copy));
    }
    return true;
}

DWORD readServiceConfig(SC_HANDLE service, std::wstring_view name, ServiceConfigBackup& config, bool complete)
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
    if (const auto error = queryLevel(service, SERVICE_CONFIG_DESCRIPTION, sizeof(SERVICE_DESCRIPTIONW), extra)) return error;
    config.description = wideOf(reinterpret_cast<const SERVICE_DESCRIPTIONW*>(extra.data())->lpDescription);
    // The delayed start is only defined for services that start automatically.
    if (const auto error = queryLevel(service, SERVICE_CONFIG_DELAYED_AUTO_START_INFO, sizeof(SERVICE_DELAYED_AUTO_START_INFO), extra)) { if (config.start == SERVICE_AUTO_START) return error; }
    else config.delayed = reinterpret_cast<const SERVICE_DELAYED_AUTO_START_INFO*>(extra.data())->fDelayedAutostart != FALSE;
    if (const auto error = queryLevel(service, SERVICE_CONFIG_FAILURE_ACTIONS, sizeof(SERVICE_FAILURE_ACTIONSW), extra)) return error;
    {
        const auto& failure = *reinterpret_cast<const SERVICE_FAILURE_ACTIONSW*>(extra.data());
        if (failure.cActions || failure.dwResetPeriod || failure.lpCommand || failure.lpRebootMsg) {
            config.hasRecovery = true;
            config.resetSeconds = failure.dwResetPeriod; config.rebootMessage = wideOf(failure.lpRebootMsg); config.recoveryCommand = wideOf(failure.lpCommand);
            if (failure.cActions > 16 || (failure.cActions && !failure.lpsaActions)) return ERROR_INVALID_DATA;
            for (DWORD i = 0; i < failure.cActions; ++i) config.actions.push_back({static_cast<std::uint32_t>(failure.lpsaActions[i].Type), failure.lpsaActions[i].Delay});
        }
    }
    if (const auto error = queryLevel(service, SERVICE_CONFIG_FAILURE_ACTIONS_FLAG, sizeof(SERVICE_FAILURE_ACTIONS_FLAG), extra)) return error;
    config.recoveryOnErrorExit = reinterpret_cast<const SERVICE_FAILURE_ACTIONS_FLAG*>(extra.data())->fFailureActionsOnNonCrashFailures != FALSE;
    return complete ? readExtras(service, config) : ERROR_SUCCESS;
}

DWORD deleteService(std::wstring_view name, const std::wstring& backupFolder, bool dryRun, ServiceRefusal& refusal, bool& running, std::wstring& backupFile)
{
    refusal = ServiceRefusal::none; running = false; backupFile.clear();
    if (name.empty() || name.size() > 256 || name.find(L'\0') != std::wstring_view::npos || (!dryRun && backupFolder.empty())) return ERROR_INVALID_PARAMETER;
    const std::wstring service(name);
    ScHandle manager(OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT));
    if (!manager.value) return GetLastError();
    // The rights to delete are asked for up front, so a caller without them is refused before anything is written.
    ScHandle handle(OpenServiceW(manager.value, service.c_str(), SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS | READ_CONTROL | DELETE));
    wchar_t windows[MAX_PATH]{};
    GetWindowsDirectoryW(windows, MAX_PATH);
    if (!handle.value) {
        const auto error = GetLastError();
        if (error != ERROR_ACCESS_DENIED) return error;
        // A standard user cannot open it for deletion; the configuration is still read so that the refusal by rule comes first.
        ScHandle readOnly(OpenServiceW(manager.value, service.c_str(), SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS));
        ServiceConfigBackup config;
        if (readOnly.value && readServiceConfig(readOnly.value, name, config, false) == ERROR_SUCCESS) {
            refusal = serviceDeletionRefusal(config, windows);
            if (refusal != ServiceRefusal::none) return ERROR_SUCCESS;
        }
        return ERROR_ACCESS_DENIED;
    }
    ServiceConfigBackup config;
    if (const auto error = readServiceConfig(handle.value, name, config, false)) return error;
    refusal = serviceDeletionRefusal(config, windows);
    if (refusal != ServiceRefusal::none) return ERROR_SUCCESS;
    // Everything the service keeps is read before anything is written; what cannot be read whole stops the deletion.
    if (const auto error = readServiceConfig(handle.value, name, config, true)) { refusal = ServiceRefusal::unreadable; return error; }
    const std::wstring keyPath = L"SYSTEM\\CurrentControlSet\\Services\\" + service;
    if (const auto error = captureRegistryTree(HKEY_LOCAL_MACHINE, keyPath, config.tree)) {
        if (error == ERROR_FILE_TOO_LARGE) { refusal = ServiceRefusal::tooLarge; return ERROR_SUCCESS; }
        refusal = ServiceRefusal::unreadable;
        return error;
    }
    SERVICE_STATUS_PROCESS status{};
    DWORD size = 0;
    running = QueryServiceStatusEx(handle.value, SC_STATUS_PROCESS_INFO, reinterpret_cast<LPBYTE>(&status), sizeof(status), &size) && status.dwCurrentState != SERVICE_STOPPED;
    if (dryRun) return ERROR_SUCCESS;
    SYSTEMTIME now{};
    GetSystemTime(&now);
    const auto fields = serviceBackupFields(config);
    const auto content = serializeBackup(BackupKind::service, backupTimestamp(now, false), fields);
    if (content.empty()) { refusal = ServiceRefusal::unreadable; return ERROR_NO_UNICODE_TRANSLATION; }
    std::wstring file;
    if (const auto error = writeBackupFile(backupFolder, L"service-" + service, now, content, file)) return error;
    // The file is read back and every part of it compared with what was read from the service.
    BackupKind kind{};
    std::wstring created;
    BackupFields stored;
    ServiceConfigBackup again;
    if (!readBackupFile(backupFolder, file, kind, created, stored) || kind != BackupKind::service || !serviceFromBackupFields(stored, again)
        || serviceBackupFields(again).list != fields.list || !(again.tree == config.tree)) {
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
    enablePrivileges({SE_SHUTDOWN_NAME, SE_RESTORE_NAME, SE_TAKE_OWNERSHIP_NAME});
    // The group order tag is not kept; Windows assigns one when the group is named.
    ScHandle service(CreateServiceW(manager.value, config.name.c_str(), config.display.empty() ? nullptr : config.display.c_str(), SERVICE_ALL_ACCESS | WRITE_DAC | WRITE_OWNER,
        config.type, config.start, config.errorControl, config.path.c_str(), config.group.empty() ? nullptr : config.group.c_str(), nullptr,
        dependencies.empty() ? nullptr : dependencies.c_str(), config.account.empty() ? nullptr : config.account.c_str(), nullptr));
    if (!service.value) return GetLastError();
    // Whatever goes wrong from here on removes the half-made service again and leaves the backup where it is.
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
        if (!ChangeServiceConfig2W(service.value, SERVICE_CONFIG_FAILURE_ACTIONS, &failure)) return undo(GetLastError());
        SERVICE_FAILURE_ACTIONS_FLAG flag{config.recoveryOnErrorExit ? TRUE : FALSE};
        if (!ChangeServiceConfig2W(service.value, SERVICE_CONFIG_FAILURE_ACTIONS_FLAG, &flag)) return undo(GetLastError());
    }
    if (config.sidType) {
        SERVICE_SID_INFO sid{config.sidType};
        if (!ChangeServiceConfig2W(service.value, SERVICE_CONFIG_SERVICE_SID_INFO, &sid)) return undo(GetLastError());
    }
    if (!config.privileges.empty()) {
        std::wstring multi;
        for (const auto& privilege : config.privileges) { multi += privilege; multi += L'\0'; }
        multi += L'\0';
        SERVICE_REQUIRED_PRIVILEGES_INFOW privileges{multi.data()};
        if (!ChangeServiceConfig2W(service.value, SERVICE_CONFIG_REQUIRED_PRIVILEGES_INFO, &privileges)) return undo(GetLastError());
    }
    // Windows answers with its default when the service sets no time of its own; only a time that was set is written back.
    if (std::any_of(config.tree.values.begin(), config.tree.values.end(), [](const RegistryValueCopy& value) { return value.key == 0 && sameText(value.name, L"PreshutdownTimeout"); })) {
        SERVICE_PRESHUTDOWN_INFO preshutdown{config.preshutdownMs};
        if (!ChangeServiceConfig2W(service.value, SERVICE_CONFIG_PRESHUTDOWN_INFO, &preshutdown)) return undo(GetLastError());
    }
    if (!config.triggers.empty()) {
        std::vector<GUID> subtypes(config.triggers.size());
        std::vector<std::vector<SERVICE_TRIGGER_SPECIFIC_DATA_ITEM>> items(config.triggers.size());
        std::vector<SERVICE_TRIGGER> triggers(config.triggers.size());
        for (std::size_t i = 0; i < config.triggers.size(); ++i) {
            auto& source = config.triggers[i];
            triggers[i] = {};
            triggers[i].dwTriggerType = source.type; triggers[i].dwAction = source.action;
            if (!source.subtype.empty()) {
                if (CLSIDFromString(source.subtype.c_str(), &subtypes[i]) != S_OK) return undo(ERROR_INVALID_DATA);
                triggers[i].pTriggerSubtype = &subtypes[i];
            }
            for (auto& item : source.items) items[i].push_back({item.type, static_cast<DWORD>(item.data.size()), item.data.empty() ? nullptr : item.data.data()});
            triggers[i].cDataItems = static_cast<DWORD>(items[i].size());
            triggers[i].pDataItems = items[i].empty() ? nullptr : items[i].data();
        }
        SERVICE_TRIGGER_INFO info{static_cast<DWORD>(triggers.size()), triggers.data(), nullptr};
        if (!ChangeServiceConfig2W(service.value, SERVICE_CONFIG_TRIGGER_INFO, &info)) return undo(GetLastError());
    }
    if (const auto error = writeRegistryTree(HKEY_LOCAL_MACHINE, L"SYSTEM\\CurrentControlSet\\Services\\" + config.name, config.tree, true)) return undo(error);
    {
        PSECURITY_DESCRIPTOR descriptor{};
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(config.security.c_str(), SDDL_REVISION_1, &descriptor, nullptr)) return undo(GetLastError());
        const bool set = SetServiceObjectSecurity(service.value, OWNER_SECURITY_INFORMATION | GROUP_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION, descriptor) != FALSE;
        const auto error = set ? ERROR_SUCCESS : GetLastError();
        LocalFree(descriptor);
        if (error) return undo(error);
    }
    needsPassword = serviceAccountNeedsPassword(config.account);
    removeBackup(backupFolder, backupFile);
    return ERROR_SUCCESS;
}

}
