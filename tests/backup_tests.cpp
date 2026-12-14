#include "collectors/backup_store.hpp"
#include "collectors/service_backup.hpp"
#include "collectors/startup_items.hpp"
#include "interop/backup_api.h"
#include "interop/startup_api.h"
#include <algorithm>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <string>

namespace {
namespace fs = std::filesystem;
using Bytes = std::vector<std::uint8_t>;

unsigned checks = 0;
void require(bool value, const std::string& message)
{
    if (!value) throw std::runtime_error(message);
    ++checks;
}

constexpr wchar_t runKey[] = L"Software\\Microsoft\\Windows\\CurrentVersion\\Run";
constexpr wchar_t runOnceKey[] = L"Software\\Microsoft\\Windows\\CurrentVersion\\RunOnce";
constexpr wchar_t approvedRun[] = L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\StartupApproved\\Run";
constexpr wchar_t approvedFolder[] = L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\StartupApproved\\StartupFolder";

std::string ascii(const std::wstring& text)
{
    std::string result;
    for (const auto character : text) result += character < 128 ? static_cast<char>(character) : '?';
    return result;
}

SYSTEMTIME at(unsigned year, unsigned month, unsigned day, unsigned hour, unsigned minute, unsigned second)
{
    SYSTEMTIME time{};
    time.wYear = static_cast<WORD>(year); time.wMonth = static_cast<WORD>(month); time.wDay = static_cast<WORD>(day);
    time.wHour = static_cast<WORD>(hour); time.wMinute = static_cast<WORD>(minute); time.wSecond = static_cast<WORD>(second);
    return time;
}

Bytes bytesOf(const std::wstring& text)
{
    Bytes bytes((text.size() + 1) * sizeof(wchar_t));
    std::copy_n(reinterpret_cast<const std::uint8_t*>(text.c_str()), bytes.size(), bytes.begin());
    return bytes;
}

void format()
{
    nks::BackupFields fields;
    fields.add(L"name", L"C:\\Invented\\a=b\\n.exe");
    fields.add(L"note", L"first\nsecond\r\nthird \\ end");
    fields.add(L"empty", L"");
    fields.add(L"unicode", L"P\u0159\u00edli\u0161 \u017elu\u0165ou\u010dk\u00fd k\u016f\u0148 \U0001F600");
    fields.add(L"dependency.1", L"RpcSs");
    fields.add(L"dependency.2", L"+Invented group");
    const auto text = nks::serializeBackup(nks::BackupKind::service, L"2026-12-14T10:15:30Z", fields);
    require(!text.empty() && text.rfind("NKS Task Manager backup\nformat=1\nkind=service\ncreated=2026-12-14T10:15:30Z\n", 0) == 0, "A backup does not start with its header");
    require(text.find('\r') == std::string::npos && std::count(text.begin(), text.end(), '\n') == 4 + static_cast<long>(fields.list.size()), "A line break of a value was not escaped");
    nks::BackupKind kind{};
    std::wstring created;
    nks::BackupFields parsed;
    require(nks::parseBackup(text, kind, created, parsed) && kind == nks::BackupKind::service && created == L"2026-12-14T10:15:30Z" && parsed.list == fields.list,
        "A backup did not survive its text");
    require(parsed.get(L"missing").empty() && parsed.find(L"missing") == nullptr && parsed.get(L"empty").empty() && parsed.find(L"empty") != nullptr, "A missing field was not told from an empty one");

    const std::string good = "NKS Task Manager backup\nformat=1\nkind=startup-file\ncreated=2026-01-01T00:00:00Z\nname=x\n";
    require(nks::parseBackup(good, kind, created, parsed) && kind == nks::BackupKind::startupFile && parsed.get(L"name") == L"x", "A minimal backup was not read");
    for (const std::string bad : {
             std::string("Another title\nformat=1\nkind=service\ncreated=x\n"), std::string("NKS Task Manager backup\nformat=2\nkind=service\ncreated=x\n"),
             std::string("NKS Task Manager backup\nformat=1\nkind=unknown\ncreated=x\n"), std::string("NKS Task Manager backup\nformat=1\nkind=service\n"),
             std::string("NKS Task Manager backup\nformat=1\ncreated=x\n"), std::string("NKS Task Manager backup\nformat=1\nkind=service\ncreated=x\nBad=1\n"),
             std::string("NKS Task Manager backup\nformat=1\nkind=service\ncreated=x\nname=a\\qb\n"), std::string("NKS Task Manager backup\nformat=1\nkind=service\ncreated=x\nname=a\\\n"),
             std::string("NKS Task Manager backup\nformat=1\nkind=service\ncreated=x\nnoequals\n"), std::string("NKS Task Manager backup\nformat=1\nkind=service\ncreated=x\nname=\xff\xfe\n"),
             std::string()})
        require(!nks::parseBackup(bad, kind, created, parsed), "A damaged backup was read");
    nks::BackupFields reserved;
    reserved.add(L"kind", L"x");
    require(nks::serializeBackup(nks::BackupKind::service, L"t", reserved).empty(), "A reserved key was written");
    nks::BackupFields badKey;
    badKey.add(L"Upper", L"x");
    require(nks::serializeBackup(nks::BackupKind::service, L"t", badKey).empty(), "A key with capitals was written");
    nks::BackupFields lone;
    lone.add(L"name", std::wstring(1, static_cast<wchar_t>(0xd800)));
    require(nks::serializeBackup(nks::BackupKind::service, L"t", lone).empty(), "A text that is not UTF-16 was written");

    Bytes bytes;
    require(nks::toHex(Bytes{0x00, 0x7f, 0xa0, 0xff}) == L"007fa0ff" && nks::fromHex(L"007FA0ff", bytes) && bytes == Bytes({0x00, 0x7f, 0xa0, 0xff})
        && nks::fromHex(L"", bytes) && bytes.empty() && !nks::fromHex(L"abc", bytes) && !nks::fromHex(L"zz", bytes), "Hexadecimal text was misread");
    require(nks::backupTimestamp(at(2026, 3, 9, 7, 5, 1), false) == L"2026-03-09T07:05:01Z" && nks::backupTimestamp(at(2026, 3, 9, 7, 5, 1), true) == L"20260309T070501Z", "A time was not written as expected");
    require(nks::backupFileNameValid(L"20260309T070501Z-startup-App.nksbackup") && !nks::backupFileNameValid(L"..\\x.nksbackup") && !nks::backupFileNameValid(L"a/b.nksbackup")
        && !nks::backupFileNameValid(L"x.txt") && !nks::backupFileNameValid(L".nksbackup") && !nks::backupFileNameValid(L"c:x.nksbackup") && !nks::backupFileNameValid(L"x.nksbackup:stream"),
        "A backup file name was judged wrongly");
}

fs::path temporaryFolder(const wchar_t* name)
{
    return fs::temp_directory_path() / (std::wstring(L"NksTaskMgrBackupTest-") + name + L"-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(GetTickCount64()));
}

void store(const fs::path& root)
{
    const auto folder = (root / L"store").wstring();
    nks::BackupFields one, two;
    one.add(L"name", L"first"); two.add(L"name", L"second"); two.add(L"display", L"Second display");
    const auto textOne = nks::serializeBackup(nks::BackupKind::startupRegistry, nks::backupTimestamp(at(2026, 1, 1, 10, 0, 0), false), one);
    const auto textTwo = nks::serializeBackup(nks::BackupKind::service, nks::backupTimestamp(at(2026, 1, 2, 10, 0, 0), false), two);
    std::wstring fileOne, fileTwo, fileThree;
    require(nks::writeBackupFile(folder, L"a b/c:d*e", at(2026, 1, 1, 10, 0, 0), textOne, fileOne) == ERROR_SUCCESS && nks::backupFileNameValid(fileOne)
        && fileOne.starts_with(L"20260101T100000Z-a_b_c_d_e"), "A backup was not written under a safe name: " + ascii(fileOne));
    require(nks::writeBackupFile(folder, L"second", at(2026, 1, 2, 10, 0, 0), textTwo, fileTwo) == ERROR_SUCCESS
        && nks::writeBackupFile(folder, L"second", at(2026, 1, 2, 10, 0, 0), textTwo, fileThree) == ERROR_SUCCESS && fileThree != fileTwo, "Two backups of the same second replaced each other");
    nks::BackupKind kind{};
    std::wstring created;
    nks::BackupFields fields;
    require(nks::readBackupFile(folder, fileOne, kind, created, fields) && kind == nks::BackupKind::startupRegistry && fields.get(L"name") == L"first", "A written backup was not read back");
    require(!nks::readBackupFile(folder, L"..\\store\\" + fileOne, kind, created, fields) && !nks::readBackupFile(folder, L"missing.nksbackup", kind, created, fields)
        && !nks::readBackupFile(L"", fileOne, kind, created, fields), "A backup was read through a path or a missing name");
    {
        std::ofstream(root / L"store" / L"foreign.nksbackup") << "not a backup";
        std::ofstream(root / L"store" / L"note.txt") << "x";
    }
    const auto list = nks::listBackups(folder);
    require(list.size() == 3 && list[0].created == L"2026-01-02T10:00:00Z" && list[2].file == fileOne && list[2].name == L"first" && list[0].detail == L"Second display" && list[0].kind == nks::BackupKind::service,
        "The backups were not listed newest first, without the foreign file");
    require(nks::listBackups((root / L"nowhere").wstring()).empty() && nks::listBackups(L"").empty(), "A missing folder listed backups");
    nks::removeBackup(folder, fileOne);
    require(nks::listBackups(folder).size() == 2 && !fs::exists(root / L"store" / fileOne), "A backup was not removed");
    std::wstring ignored;
    require(nks::writeBackupFile((root / L"store" / L"foreign.nksbackup" / L"inside").wstring(), L"x", at(2026, 1, 1, 0, 0, 0), textOne, ignored) != ERROR_SUCCESS && ignored.empty(),
        "A backup was written below a file");
    require(nks::writeBackupFile(folder, L"x", at(2026, 1, 1, 0, 0, 0), "", ignored) != ERROR_SUCCESS, "An empty backup was written");
}

struct Fixture {
    std::wstring base;
    HKEY user{}, machine{};
    Fixture()
    {
        // The registry fixture lives under a temporary HKCU subkey; the real Run and StartupApproved keys are never opened.
        base = L"Software\\NksTaskMgrTests\\Backup-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(GetTickCount64());
        require(RegCreateKeyExW(HKEY_CURRENT_USER, (base + L"\\User").c_str(), 0, nullptr, 0, KEY_ALL_ACCESS, nullptr, &user, nullptr) == ERROR_SUCCESS
            && RegCreateKeyExW(HKEY_CURRENT_USER, (base + L"\\Machine").c_str(), 0, nullptr, 0, KEY_ALL_ACCESS, nullptr, &machine, nullptr) == ERROR_SUCCESS,
            "The temporary registry fixture was not created");
    }
    ~Fixture()
    {
        if (user) RegCloseKey(user);
        if (machine) RegCloseKey(machine);
        RegDeleteTreeW(HKEY_CURRENT_USER, base.c_str());
        RegDeleteTreeW(HKEY_CURRENT_USER, L"Software\\NksTaskMgrTests");
    }
};

void setValue(HKEY root, const wchar_t* key, const wchar_t* name, const Bytes& data, DWORD type)
{
    require(RegSetKeyValueW(root, key, name, type, data.data(), static_cast<DWORD>(data.size())) == ERROR_SUCCESS, "A fixture value was not written");
}

bool readValue(HKEY root, const wchar_t* key, const wchar_t* name, DWORD& type, Bytes& data)
{
    DWORD size = 0;
    if (RegGetValueW(root, key, name, RRF_RT_ANY | RRF_NOEXPAND, &type, nullptr, &size) != ERROR_SUCCESS) return false;
    data.resize(size);
    if (RegGetValueW(root, key, name, RRF_RT_ANY | RRF_NOEXPAND, &type, data.data(), &size) != ERROR_SUCCESS) return false;
    data.resize(size);
    return true;
}

bool hasValue(HKEY root, const wchar_t* key, const wchar_t* name) { DWORD type{}; Bytes data; return readValue(root, key, name, type, data); }

void registryItems(const fs::path& root)
{
    Fixture fixture;
    nks::StartupLocations locations;
    locations.user = fixture.user; locations.machine = fixture.machine;
    const auto folder = (root / L"registry").wstring();
    const Bytes approval{3, 0, 0, 0, 8, 7, 6, 5, 4, 3, 2, 1};
    const auto oneData = bytesOf(L"\"C:\\Invented Tools\\one.exe\" --flag \"a=b\"\n--second line\\end");
    setValue(fixture.user, runKey, L"App One", oneData, REG_SZ);
    setValue(fixture.user, runKey, L"App Two", bytesOf(L"%SystemRoot%\\invented\\two.exe"), REG_EXPAND_SZ);
    setValue(fixture.user, runKey, L"P\u0159\u00edli\u0161 \u017elu\u0165ou\u010dk\u00fd", bytesOf(L"unicode.exe"), REG_SZ);
    setValue(fixture.user, runKey, L"Binary", Bytes{1, 2, 3}, REG_BINARY);
    setValue(fixture.user, approvedRun, L"App One", approval, REG_BINARY);
    setValue(fixture.user, approvedRun, L"App Two", Bytes{2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0}, REG_BINARY);
    setValue(fixture.user, runOnceKey, L"Once", bytesOf(L"once.exe"), REG_SZ);
    setValue(fixture.machine, runKey, L"Machine App", bytesOf(L"machine.exe"), REG_SZ);

    std::wstring file;
    require(nks::deleteStartupItem(locations, nks::StartupSource::userRun, L"App One", folder, file) == ERROR_SUCCESS && nks::backupFileNameValid(file), "A Run value was not deleted");
    DWORD type{};
    Bytes data;
    require(!hasValue(fixture.user, runKey, L"App One") && !hasValue(fixture.user, approvedRun, L"App One"), "The value or its approval mark was left");
    require(hasValue(fixture.user, runKey, L"App Two") && hasValue(fixture.user, approvedRun, L"App Two") && hasValue(fixture.user, runOnceKey, L"Once") && hasValue(fixture.machine, runKey, L"Machine App"),
        "Deleting one value touched another value");
    nks::BackupKind kind{};
    std::wstring created;
    nks::BackupFields fields;
    require(nks::readBackupFile(folder, file, kind, created, fields) && kind == nks::BackupKind::startupRegistry && fields.get(L"name") == L"App One" && fields.get(L"type") == L"REG_SZ"
        && fields.get(L"source") == L"user-run" && fields.get(L"location") == std::wstring(L"HKCU\\") + runKey && fields.get(L"data") == std::wstring(reinterpret_cast<const wchar_t*>(oneData.data())), "The backup does not describe the value");
    const auto listed = nks::listBackups(folder);
    require(listed.size() == 1 && listed[0].name == L"App One" && listed[0].file == file, "The deleted value is not listed");

    // The value comes back exactly: type, data and the mark that disabled it.
    require(nks::restoreStartupBackup(locations, folder, file) == ERROR_SUCCESS && readValue(fixture.user, runKey, L"App One", type, data) && type == REG_SZ && data == oneData
        && readValue(fixture.user, approvedRun, L"App One", type, data) && type == REG_BINARY && data == approval && nks::listBackups(folder).empty(), "A restored value is not the deleted one");

    // A value that exists again is not replaced, and its backup stays.
    require(nks::deleteStartupItem(locations, nks::StartupSource::userRun, L"App One", folder, file) == ERROR_SUCCESS, "A value was not deleted a second time");
    setValue(fixture.user, runKey, L"App One", bytesOf(L"replacement.exe"), REG_SZ);
    require(nks::restoreStartupBackup(locations, folder, file) == ERROR_ALREADY_EXISTS && nks::listBackups(folder).size() == 1
        && readValue(fixture.user, runKey, L"App One", type, data) && data == bytesOf(L"replacement.exe"), "A restore replaced an existing value or lost its backup");
    RegDeleteKeyValueW(fixture.user, runKey, L"App One");
    require(nks::restoreStartupBackup(locations, folder, file) == ERROR_SUCCESS && nks::restoreStartupBackup(locations, folder, file) == ERROR_INVALID_DATA, "A backup was restored twice");

    // Other types and places.
    require(nks::deleteStartupItem(locations, nks::StartupSource::userRun, L"App Two", folder, file) == ERROR_SUCCESS && nks::restoreStartupBackup(locations, folder, file) == ERROR_SUCCESS
        && readValue(fixture.user, runKey, L"App Two", type, data) && type == REG_EXPAND_SZ && data == bytesOf(L"%SystemRoot%\\invented\\two.exe"), "An expandable value did not keep its type");
    require(nks::deleteStartupItem(locations, nks::StartupSource::userRun, L"P\u0159\u00edli\u0161 \u017elu\u0165ou\u010dk\u00fd", folder, file) == ERROR_SUCCESS
        && nks::restoreStartupBackup(locations, folder, file) == ERROR_SUCCESS && hasValue(fixture.user, runKey, L"P\u0159\u00edli\u0161 \u017elu\u0165ou\u010dk\u00fd"), "A value with a Czech name was not deleted and restored");
    require(nks::deleteStartupItem(locations, nks::StartupSource::userRunOnce, L"Once", folder, file) == ERROR_SUCCESS && !hasValue(fixture.user, runOnceKey, L"Once")
        && nks::restoreStartupBackup(locations, folder, file) == ERROR_SUCCESS && hasValue(fixture.user, runOnceKey, L"Once"), "A RunOnce value was not deleted and restored");
    require(nks::deleteStartupItem(locations, nks::StartupSource::machineRun, L"Machine App", folder, file) == ERROR_SUCCESS && !hasValue(fixture.machine, runKey, L"Machine App")
        && nks::restoreStartupBackup(locations, folder, file) == ERROR_SUCCESS && hasValue(fixture.machine, runKey, L"Machine App"), "A machine-wide value was not deleted and restored");

    // Requests that must change nothing.
    const auto before = nks::listBackups(folder).size();
    require(nks::deleteStartupItem(locations, nks::StartupSource::userRun, L"No such value", folder, file) == ERROR_FILE_NOT_FOUND && file.empty(), "A missing value was reported as deleted");
    require(nks::deleteStartupItem(locations, nks::StartupSource::userRun, L"Binary", folder, file) == ERROR_INVALID_DATA && hasValue(fixture.user, runKey, L"Binary"), "A binary value was deleted");
    require(nks::deleteStartupItem(locations, nks::StartupSource::scheduledTask, L"\\Invented\\Task", folder, file) == ERROR_NOT_SUPPORTED, "A scheduled task was deleted");
    require(nks::deleteStartupItem(locations, nks::StartupSource::userRun, L"", folder, file) == ERROR_INVALID_PARAMETER && nks::deleteStartupItem(locations, nks::StartupSource::userRun, L"App Two", L"", file) == ERROR_INVALID_PARAMETER,
        "An empty name or folder was accepted");
    require(nks::listBackups(folder).size() == before, "A refused deletion left a backup");

    // When the backup cannot be written nothing is deleted.
    {
        std::ofstream(root / L"blocked") << "a file where the backup folder should be";
    }
    require(nks::deleteStartupItem(locations, nks::StartupSource::userRun, L"App Two", (root / L"blocked" / L"backup").wstring(), file) != ERROR_SUCCESS && file.empty()
        && hasValue(fixture.user, runKey, L"App Two") && hasValue(fixture.user, approvedRun, L"App Two"), "A value was deleted although its backup could not be written");
}

void folderItems(const fs::path& root)
{
    Fixture fixture;
    const auto startup = root / L"startup", common = root / L"common";
    fs::create_directories(startup); fs::create_directories(common);
    nks::StartupLocations locations;
    locations.user = fixture.user; locations.machine = fixture.machine;
    locations.userFolder = startup.wstring(); locations.commonFolder = common.wstring();
    const auto folder = (root / L"folders").wstring();
    const std::string content = "@echo off\r\nrem invented startup file\r\n" + std::string(5000, 'x');
    {
        std::ofstream(startup / L"Tool \u017elu\u0165ou\u010dk\u00fd.cmd", std::ios::binary) << content;
        std::ofstream(common / L"Shared.cmd", std::ios::binary) << content;
        std::ofstream(startup / L"Other.cmd", std::ios::binary) << "other";
    }
    const Bytes mark{3, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8};
    setValue(fixture.user, approvedFolder, L"Tool \u017elu\u0165ou\u010dk\u00fd.cmd", mark, REG_BINARY);

    std::wstring file;
    require(nks::deleteStartupItem(locations, nks::StartupSource::userFolder, L"Tool \u017elu\u0165ou\u010dk\u00fd.cmd", folder, file) == ERROR_SUCCESS
        && !fs::exists(startup / L"Tool \u017elu\u0165ou\u010dk\u00fd.cmd") && fs::exists(startup / L"Other.cmd") && !hasValue(fixture.user, approvedFolder, L"Tool \u017elu\u0165ou\u010dk\u00fd.cmd"),
        "A Startup folder file was not deleted with its mark");
    nks::BackupKind kind{};
    std::wstring created;
    nks::BackupFields fields;
    require(nks::readBackupFile(folder, file, kind, created, fields) && kind == nks::BackupKind::startupFile && fields.get(L"size") == std::to_wstring(content.size()) && fs::exists(fs::path(folder) / fields.get(L"file")),
        "The backup of a Startup folder file holds no copy");
    require(nks::listBackups(folder).size() == 1, "The deleted file is not listed");
    require(nks::restoreStartupBackup(locations, folder, file) == ERROR_SUCCESS && fs::exists(startup / L"Tool \u017elu\u0165ou\u010dk\u00fd.cmd") && nks::listBackups(folder).empty()
        && fs::directory_iterator(folder) == fs::directory_iterator(), "A Startup folder file was not restored with its copy removed");
    {
        std::ifstream in(startup / L"Tool \u017elu\u0165ou\u010dk\u00fd.cmd", std::ios::binary);
        const std::string back((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
        DWORD type{};
        Bytes data;
        require(back == content && readValue(fixture.user, approvedFolder, L"Tool \u017elu\u0165ou\u010dk\u00fd.cmd", type, data) && data == mark, "A restored file or its mark differs from the deleted one");
    }
    require(nks::deleteStartupItem(locations, nks::StartupSource::commonFolder, L"Shared.cmd", folder, file) == ERROR_SUCCESS && !fs::exists(common / L"Shared.cmd")
        && nks::restoreStartupBackup(locations, folder, file) == ERROR_SUCCESS && fs::exists(common / L"Shared.cmd"), "A common Startup folder file was not deleted and restored");

    // The item exists again: the restore must not overwrite it.
    require(nks::deleteStartupItem(locations, nks::StartupSource::userFolder, L"Other.cmd", folder, file) == ERROR_SUCCESS, "A file was not deleted");
    {
        std::ofstream(startup / L"Other.cmd", std::ios::binary) << "new";
    }
    require(nks::restoreStartupBackup(locations, folder, file) == ERROR_ALREADY_EXISTS && nks::listBackups(folder).size() == 1, "A restore replaced an existing file");

    for (const wchar_t* bad : {L"..\\Shared.cmd", L"sub\\Other.cmd", L"C:Other.cmd", L"Missing.cmd", L".", L".."})
        require(nks::deleteStartupItem(locations, nks::StartupSource::userFolder, bad, folder, file) == ERROR_FILE_NOT_FOUND, std::string("A refused file name was deleted: ") + ascii(bad));
    require(fs::exists(common / L"Shared.cmd") && nks::listBackups(folder).size() == 1, "A refused deletion changed something");
}

nks::ServiceConfigBackup serviceConfig()
{
    nks::ServiceConfigBackup config;
    config.name = L"InventedService"; config.display = L"Invented \u017elu\u0165ou\u010dk\u00fd service"; config.description = L"First line\nSecond line = value";
    config.path = L"\"D:\\Invented Vendor\\svc.exe\" -service \"x y\""; config.group = L"Invented group"; config.account = L"NT AUTHORITY\\LocalService";
    config.dependencies = {L"RpcSs", L"+Invented load group", L"InventedOther"};
    config.type = SERVICE_WIN32_OWN_PROCESS; config.start = SERVICE_AUTO_START; config.errorControl = SERVICE_ERROR_NORMAL; config.delayed = true;
    config.hasRecovery = true; config.resetSeconds = 86400; config.rebootMessage = L"Restarting\nnow"; config.recoveryCommand = L"D:\\Invented Vendor\\recover.exe /x";
    config.recoveryOnErrorExit = true;
    config.actions = {{SC_ACTION_RESTART, 60000}, {SC_ACTION_RUN_COMMAND, 120000}, {SC_ACTION_NONE, 0}};
    return config;
}

void serviceRules()
{
    constexpr std::wstring_view windows = L"C:\\Windows";
    auto config = serviceConfig();
    require(nks::serviceDeletionRefusal(config, windows) == nks::ServiceRefusal::none, "An ordinary service of a vendor was refused");
    config.type = SERVICE_WIN32_OWN_PROCESS | SERVICE_INTERACTIVE_PROCESS;
    require(nks::serviceDeletionRefusal(config, windows) == nks::ServiceRefusal::none, "An interactive service was refused");
    config.type = SERVICE_WIN32_SHARE_PROCESS;
    require(nks::serviceDeletionRefusal(config, windows) == nks::ServiceRefusal::none, "A shared-process service was refused");
    for (const DWORD driver : {SERVICE_KERNEL_DRIVER, SERVICE_FILE_SYSTEM_DRIVER, SERVICE_RECOGNIZER_DRIVER, SERVICE_ADAPTER}) {
        config.type = driver;
        require(nks::serviceDeletionRefusal(config, windows) == nks::ServiceRefusal::driver, "A driver was not refused");
    }
    config.type = 0;
    require(nks::serviceDeletionRefusal(config, windows) == nks::ServiceRefusal::driver, "A service of no known type was not refused");
    config = serviceConfig();
    for (const auto* name : {L"RpcSs", L"rpcss", L"EventLog", L"WinDefend", L"Dnscache", L"TrustedInstaller"}) {
        config.name = name;
        require(nks::serviceDeletionRefusal(config, windows) == nks::ServiceRefusal::essential && nks::serviceEssential(name), "An essential service was not refused");
    }
    config = serviceConfig();
    require(!nks::serviceEssential(L"InventedService") && !nks::serviceEssential(L""), "An invented name counted as essential");
    for (const auto* path : {L"C:\\Windows\\System32\\svchost.exe -k netsvcs", L"\"c:\\windows\\system32\\drivers\\x.exe\"", L"c:\\WINDOWS\\x.exe", L"\\SystemRoot\\System32\\x.exe"}) {
        config.path = path;
        require(nks::serviceDeletionRefusal(config, windows) == nks::ServiceRefusal::windowsBinary, std::string("A program in the Windows folder was not refused: ") + ascii(path));
    }
    // The environment form is expanded on this machine and compared with its own Windows folder.
    wchar_t own[MAX_PATH]{};
    require(GetWindowsDirectoryW(own, MAX_PATH) != 0, "The Windows folder is unknown");
    config.path = L"%SystemRoot%\\x.exe";
    require(nks::serviceDeletionRefusal(config, own) == nks::ServiceRefusal::windowsBinary, "A program given by %SystemRoot% was not refused");
    config.path = L"C:\\Windows Tools\\x.exe";
    require(nks::serviceDeletionRefusal(config, windows) == nks::ServiceRefusal::none, "A folder that only starts like the Windows folder was refused");
    config.path = L"D:\\Windows\\x.exe";
    require(nks::serviceDeletionRefusal(config, windows) == nks::ServiceRefusal::none && nks::serviceDeletionRefusal(config, L"C:\\Windows\\") == nks::ServiceRefusal::none,
        "A Windows folder of another drive was refused, or a trailing backslash broke the rule");
    require(nks::serviceDeletionRefusal(config, L"D:\\Windows\\") == nks::ServiceRefusal::windowsBinary, "A trailing backslash broke the rule");

    require(!nks::serviceAccountNeedsPassword(L"") && !nks::serviceAccountNeedsPassword(L"LocalSystem") && !nks::serviceAccountNeedsPassword(L"NT AUTHORITY\\NetworkService")
        && !nks::serviceAccountNeedsPassword(L"NT SERVICE\\InventedService") && !nks::serviceAccountNeedsPassword(L"DOMAIN\\managed$") && nks::serviceAccountNeedsPassword(L".\\InventedUser")
        && nks::serviceAccountNeedsPassword(L"DOMAIN\\InventedUser") && nks::serviceAccountNeedsPassword(L"invented@example.test"), "An account was judged wrongly");
}

void serviceText()
{
    const auto config = serviceConfig();
    const auto text = nks::serializeBackup(nks::BackupKind::service, L"2026-12-14T10:15:30Z", nks::serviceBackupFields(config));
    nks::BackupKind kind{};
    std::wstring created;
    nks::BackupFields fields;
    nks::ServiceConfigBackup back;
    require(!text.empty() && nks::parseBackup(text, kind, created, fields) && kind == nks::BackupKind::service && nks::serviceFromBackupFields(fields, back), "A service backup was not read back");
    require(back.name == config.name && back.display == config.display && back.description == config.description && back.path == config.path && back.group == config.group
        && back.account == config.account && back.dependencies == config.dependencies && back.type == config.type && back.start == config.start && back.errorControl == config.errorControl
        && back.delayed == config.delayed && back.hasRecovery && back.resetSeconds == config.resetSeconds && back.rebootMessage == config.rebootMessage
        && back.recoveryCommand == config.recoveryCommand && back.recoveryOnErrorExit && back.actions.size() == 3 && back.actions[1].type == SC_ACTION_RUN_COMMAND
        && back.actions[1].delayMs == 120000 && back.actions[2].type == SC_ACTION_NONE, "A service configuration did not survive its backup");
    auto plain = config;
    plain.dependencies.clear(); plain.hasRecovery = false; plain.actions.clear(); plain.delayed = false;
    nks::BackupFields plainFields = nks::serviceBackupFields(plain);
    require(plainFields.find(L"recovery.reset") == nullptr && plainFields.find(L"dependency.1") == nullptr && nks::serviceFromBackupFields(plainFields, back) && !back.hasRecovery
        && back.dependencies.empty() && !back.delayed, "A service without recovery or dependencies did not survive its backup");
    for (const auto* broken : {L"name", L"path", L"type", L"start", L"error"}) {
        nks::BackupFields damaged;
        for (const auto& field : fields.list) if (field.first != broken) damaged.list.push_back(field);
        require(!nks::serviceFromBackupFields(damaged, back), std::string("A service backup without a required field was accepted: ") + ascii(broken));
    }
    auto number = fields;
    for (auto& field : number.list) if (field.first == L"start") field.second = L"2x";
    require(!nks::serviceFromBackupFields(number, back), "A malformed number was accepted");
    auto action = fields;
    for (auto& field : action.list) if (field.first == L"recovery.action.2") field.second = L"9:100";
    require(!nks::serviceFromBackupFields(action, back), "An unknown recovery action was accepted");
    for (auto& field : action.list) if (field.first == L"recovery.action.2") field.second = L"1";
    require(!nks::serviceFromBackupFields(action, back), "A recovery action without a delay was accepted");
}

// Reads real services without changing anything: the configuration of EventLog and the dry run on services that exist on every Windows.
void serviceLive(const fs::path& root)
{
    const auto folder = (root / L"live").wstring();
    SC_HANDLE manager = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
    require(manager != nullptr, "The service manager cannot be opened");
    SC_HANDLE service = OpenServiceW(manager, L"EventLog", SERVICE_QUERY_CONFIG);
    require(service != nullptr, "The EventLog service cannot be opened for reading");
    nks::ServiceConfigBackup config;
    const auto error = nks::readServiceConfig(service, L"EventLog", config);
    CloseServiceHandle(service); CloseServiceHandle(manager);
    require(error == ERROR_SUCCESS && config.name == L"EventLog" && !config.path.empty() && !config.display.empty() && (config.type & (SERVICE_WIN32_OWN_PROCESS | SERVICE_WIN32_SHARE_PROCESS))
        && config.start == SERVICE_AUTO_START, "The configuration of EventLog was not read");
    // The configuration of a real service goes through the backup text and back unchanged.
    nks::BackupKind kind{};
    std::wstring created;
    nks::BackupFields fields;
    nks::ServiceConfigBackup back;
    const auto text = nks::serializeBackup(nks::BackupKind::service, L"2026-12-14T10:15:30Z", nks::serviceBackupFields(config));
    require(nks::parseBackup(text, kind, created, fields) && nks::serviceFromBackupFields(fields, back) && back.path == config.path && back.dependencies == config.dependencies
        && back.description == config.description && back.display == config.display && back.type == config.type && back.start == config.start && back.account == config.account,
        "The configuration of a real service did not survive its backup");

    nks::ServiceRefusal refusal{};
    bool running = false;
    std::wstring file;
    require(nks::deleteService(L"EventLog", folder, true, refusal, running, file) == ERROR_SUCCESS && refusal != nks::ServiceRefusal::none && file.empty(), "EventLog was not refused in a dry run");
    require(nks::deleteService(L"NksTaskMgrNoSuchService", folder, true, refusal, running, file) == ERROR_SERVICE_DOES_NOT_EXIST, "A missing service was not reported");
    require(nks::deleteService(L"", folder, true, refusal, running, file) == ERROR_INVALID_PARAMETER && nks::deleteService(L"EventLog", L"", false, refusal, running, file) == ERROR_INVALID_PARAMETER,
        "An empty name or folder was accepted");
    // A driver that every Windows has; where Windows does not let a standard user read it, the check is left out.
    SC_HANDLE again = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
    SC_HANDLE driver = OpenServiceW(again, L"Null", SERVICE_QUERY_CONFIG);
    if (driver) {
        nks::ServiceConfigBackup driverConfig;
        require(nks::readServiceConfig(driver, L"Null", driverConfig) == ERROR_SUCCESS && nks::serviceDeletionRefusal(driverConfig, L"C:\\Windows") == nks::ServiceRefusal::driver, "A driver was not refused");
        require(nks::deleteService(L"Null", folder, true, refusal, running, file) == ERROR_SUCCESS && refusal == nks::ServiceRefusal::driver, "A driver was not refused in a dry run");
        CloseServiceHandle(driver);
    }
    CloseServiceHandle(again);
    require(!fs::exists(folder), "A dry run or a refused deletion wrote a backup");
}

// The C functions of the DLL, only where they change nothing: invalid arguments, the dry run and the list.
void abi()
{
    NksBackupList* list = nullptr;
    require(nks_backup_list(NKS_BACKUP_ABI_VERSION + 1, &list) == NKS_ABI_MISMATCH && list == nullptr && nks_backup_list(NKS_BACKUP_ABI_VERSION, nullptr) == NKS_INVALID_ARGUMENT, "The list accepted another ABI version");
    require(nks_backup_list(NKS_BACKUP_ABI_VERSION, &list) == NKS_OK && list != nullptr, "The backups were not listed");
    NksBackupView view{};
    require(nks_backup_get_view(list, sizeof(view) + 1, &view) == NKS_ABI_MISMATCH && nks_backup_get_view(list, sizeof(view), &view) == NKS_OK && view.abi_version == NKS_BACKUP_ABI_VERSION
        && (view.item_count == 0 || view.items != nullptr), "The backup list has no valid view");
    nks_backup_release(list);

    uint32_t flags = 7, error = 7, refusal = 7;
    require(nks_backup_restore(nullptr, 3, &flags, &error) == NKS_INVALID_ARGUMENT && nks_backup_restore(L"x", 0, &flags, &error) == NKS_INVALID_ARGUMENT
        && nks_backup_restore(L"x.nksbackup", 11, nullptr, &error) == NKS_INVALID_ARGUMENT, "A restore with invalid arguments was accepted");
    require(nks_backup_restore(L"..\\x.nksbackup", 14, &flags, &error) == NKS_FAILED && error == ERROR_INVALID_DATA && flags == 0, "A restore through a path was accepted");
    require(nks_startup_delete(NKS_STARTUP_SCHEDULED_TASK, L"\\Invented", 9, &error) == NKS_INVALID_ARGUMENT && nks_startup_delete(99, L"x", 1, &error) == NKS_INVALID_ARGUMENT
        && nks_startup_delete(NKS_STARTUP_USER_RUN, nullptr, 1, &error) == NKS_INVALID_ARGUMENT && nks_startup_delete(NKS_STARTUP_USER_RUN, L"x", 0, &error) == NKS_INVALID_ARGUMENT
        && nks_startup_delete(NKS_STARTUP_USER_RUN, L"x", 1, nullptr) == NKS_INVALID_ARGUMENT, "A startup deletion with invalid arguments was accepted");
    require(nks_service_delete(nullptr, 3, 1, &refusal, &flags, &error) == NKS_INVALID_ARGUMENT && nks_service_delete(L"x", 0, 1, &refusal, &flags, &error) == NKS_INVALID_ARGUMENT
        && nks_service_delete(L"x", 1, 1, &refusal, nullptr, &error) == NKS_INVALID_ARGUMENT, "A service deletion with invalid arguments was accepted");
    require(nks_service_delete(L"EventLog", 8, 1, &refusal, &flags, &error) == NKS_OK && error == 0 && refusal != NKS_SERVICE_REFUSAL_NONE, "EventLog was not refused through the DLL");
    require(nks_service_delete(L"NksTaskMgrNoSuchService", 23, 1, &refusal, &flags, &error) == NKS_FAILED && error == ERROR_SERVICE_DOES_NOT_EXIST, "A missing service was not reported through the DLL");
}

}

int wmain()
{
    const auto root = temporaryFolder(L"all");
    try {
        fs::create_directories(root);
        format();
        store(root);
        registryItems(root);
        folderItems(root);
        serviceRules();
        serviceText();
        serviceLive(root);
        abi();
    } catch (const std::exception& error) {
        std::error_code ignored;
        fs::remove_all(root, ignored);
        std::cerr << "backup: " << error.what() << '\n';
        return 1;
    }
    std::error_code ignored;
    fs::remove_all(root, ignored);
    std::cout << "backup: " << checks << " checks passed\n";
    return 0;
}
