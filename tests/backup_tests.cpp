#include "collectors/backup_store.hpp"
#include "collectors/service_backup.hpp"
#include "collectors/startup_items.hpp"
#include "interop/backup_api.h"
#include "interop/startup_api.h"
#include <algorithm>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <set>
#include <tuple>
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
    one.add(L"name", L"first"); two.add(L"name", L"second"); two.add(L"display", L"Second display"); two.add(L"path", L"D:\\Invented\\svc.exe -x"); two.add(L"account", L"LocalSystem");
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
    require(list.size() == 3 && list[0].created == L"2026-01-02T10:00:00Z" && list[2].file == fileOne && list[2].name == L"first" && list[0].detail == L"D:\\Invented\\svc.exe -x" && list[0].account == L"LocalSystem" && list[0].machineWide && !list[2].machineWide && list[0].kind == nks::BackupKind::service,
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
    require(listed.size() == 1 && listed[0].name == L"App One" && listed[0].file == file && listed[0].detail == std::wstring(reinterpret_cast<const wchar_t*>(oneData.data())) && !listed[0].machineWide,
        "The deleted value is not listed with its data");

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
    require(nks::deleteStartupItem(locations, nks::StartupSource::machineRun, L"Machine App", folder, file) == ERROR_SUCCESS && nks::listBackups(folder).size() == 1
        && nks::listBackups(folder)[0].machineWide && nks::listBackups(folder)[0].detail == L"machine.exe" && !hasValue(fixture.machine, runKey, L"Machine App")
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
    require(nks::listBackups(folder).size() == 1 && nks::listBackups(folder)[0].detail == startup.wstring() && !nks::listBackups(folder)[0].machineWide, "The deleted file is not listed with its folder");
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

// A tree with every value type, the default value, an empty value, nested keys and the entries a service manager owns.
nks::RegistryTree sampleTree()
{
    nks::RegistryTree tree;
    tree.keys = {L"", L"Parameters", L"Parameters\\Nested \u017elu\u0165ou\u010dk\u00fd", L"Security", L"Empty"};
    const auto dword = [](std::uint32_t value) { return Bytes{static_cast<std::uint8_t>(value), static_cast<std::uint8_t>(value >> 8), static_cast<std::uint8_t>(value >> 16), static_cast<std::uint8_t>(value >> 24)}; };
    Bytes multi = bytesOf(L"first");
    { const auto second = bytesOf(L"second line\n"); multi.insert(multi.end(), second.begin(), second.end()); multi.push_back(0); multi.push_back(0); }
    tree.values = {
        {0, L"Start", REG_DWORD, dword(2)}, {0, L"ImagePath", REG_EXPAND_SZ, bytesOf(L"%SystemRoot%\\invented.exe")}, {0, L"Type", REG_DWORD, dword(16)},
        {0, L"Own value \u017elu\u0165ou\u010dk\u00fd", REG_SZ, bytesOf(L"kept")}, {0, L"", REG_SZ, bytesOf(L"the default value")},
        {1, L"Text", REG_SZ, bytesOf(L"a=b\r\nc\\d")}, {1, L"Expand", REG_EXPAND_SZ, bytesOf(L"%ProgramData%\\x")}, {1, L"Multi", REG_MULTI_SZ, multi},
        {1, L"Count", REG_DWORD, dword(0xfffffffe)}, {1, L"Big", REG_QWORD, Bytes{1, 2, 3, 4, 5, 6, 7, 0x88}}, {1, L"Blob", REG_BINARY, Bytes{0, 1, 0xfe, 0xff, 0}},
        {1, L"Type", REG_DWORD, dword(7)}, {1, L"EmptyBinary", REG_BINARY, {}}, {1, L"EmptyText", REG_SZ, {}}, {1, L"", REG_SZ, bytesOf(L"nested default")},
        {2, L"Deep", REG_DWORD, dword(9)}, {3, L"Security", REG_BINARY, Bytes{1, 2, 3}}, {4, L"Nothing", REG_NONE, {}}};
    return tree;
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
    config.sidType = SERVICE_SID_TYPE_UNRESTRICTED; config.preshutdownMs = 45000;
    config.privileges = {L"SeChangeNotifyPrivilege", L"SeImpersonatePrivilege"};
    config.triggers = {
        {SERVICE_TRIGGER_TYPE_DEVICE_INTERFACE_ARRIVAL, SERVICE_TRIGGER_ACTION_SERVICE_START, L"{53F56307-B6BF-11D0-94F2-00A0C91EFB8B}",
            {{SERVICE_TRIGGER_DATA_TYPE_STRING, bytesOf(L"USBSTOR\\Invented")}, {SERVICE_TRIGGER_DATA_TYPE_BINARY, {1, 2, 3, 0xff}}}},
        {SERVICE_TRIGGER_TYPE_CUSTOM_SYSTEM_STATE_CHANGE, SERVICE_TRIGGER_ACTION_SERVICE_STOP, L"", {}}};
    config.security = L"O:SYG:SYD:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)";
    config.tree = sampleTree();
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
    for (const DWORD user : {0x50u, 0xD0u, 0x60u, 0xE0u, 0x40u | SERVICE_WIN32_OWN_PROCESS, 0x80u | SERVICE_WIN32_SHARE_PROCESS}) {
        config.type = user;
        require(nks::serviceDeletionRefusal(config, windows) == nks::ServiceRefusal::userService, "A per-user service was not refused as one: " + std::to_string(user));
    }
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
    require(back.sidType == config.sidType && back.preshutdownMs == 45000 && back.privileges == config.privileges && back.triggers == config.triggers && back.security == config.security
        && back.tree == config.tree, "The triggers, privileges, security or registry tree of a service did not survive its backup");
    require(nks::serviceBackupFields(back).list == nks::serviceBackupFields(config).list, "A service backup does not read back to the same fields");
    require(text.find("regtext.") != std::string::npos && text.find("Nested") != std::string::npos, "The registry values of a service are not described for the reader of the file");
    auto plain = config;
    plain.dependencies.clear(); plain.hasRecovery = false; plain.actions.clear(); plain.delayed = false;
    nks::BackupFields plainFields = nks::serviceBackupFields(plain);
    require(plainFields.find(L"recovery.reset") == nullptr && plainFields.find(L"dependency.1") == nullptr && nks::serviceFromBackupFields(plainFields, back) && !back.hasRecovery
        && back.dependencies.empty() && !back.delayed, "A service without recovery or dependencies did not survive its backup");
    for (const auto* broken : {L"name", L"path", L"type", L"start", L"error", L"sid-type", L"preshutdown", L"security", L"regkey.0"}) {
        nks::BackupFields damaged;
        for (const auto& field : fields.list) if (field.first != broken) damaged.list.push_back(field);
        require(!nks::serviceFromBackupFields(damaged, back), std::string("A service backup without a required field was accepted: ") + ascii(broken));
    }
    for (const char* damage : {"trigger.1=7:1", "trigger.1=x:1:-", "trigger.1=7:1:{broken}", "trigger.1.item.1=3", "trigger.1.item.1=3:zz", "privilege.1=", "regval.1=0 4 - zz", "regval.1=9 4 - -", "regval.1=0 4 abc -",
                              "regval.1=0 4 - - extra", "regkey.0=Not empty"}) {
        auto edited = fields;
        const std::wstring line(damage, damage + strlen(damage));
        const auto equals = line.find(L'=');
        bool replaced = false;
        for (auto& field : edited.list) if (field.first == line.substr(0, equals)) { field.second = line.substr(equals + 1); replaced = true; }
        if (!replaced) edited.add(line.substr(0, equals), line.substr(equals + 1));
        require(!nks::serviceFromBackupFields(edited, back), std::string("A damaged service backup was accepted: ") + damage);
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

using TreeKey = std::tuple<std::wstring, std::wstring, std::uint32_t, Bytes>;

// The keys and values of a tree without their order, which the registry decides.
std::pair<std::set<std::wstring>, std::set<TreeKey>> canonical(const nks::RegistryTree& tree, bool withoutOwned = false)
{
    std::pair<std::set<std::wstring>, std::set<TreeKey>> result;
    for (const auto& key : tree.keys) {
        const auto top = key.substr(0, key.find(L'\\'));
        if (!withoutOwned || key.empty() || !nks::serviceOwnedSubkey(top)) result.first.insert(key);
    }
    for (const auto& value : tree.values) {
        const auto& key = tree.keys.at(value.key);
        if (withoutOwned && ((key.empty() && nks::serviceOwnedValue(value.name)) || (!key.empty() && nks::serviceOwnedSubkey(key.substr(0, key.find(L'\\')))))) continue;
        result.second.insert({key, value.name, value.type, value.data});
    }
    return result;
}

void registryTrees()
{
    Fixture fixture;
    const auto source = sampleTree();
    require(nks::writeRegistryTree(fixture.user, L"Source", source, false) == ERROR_SUCCESS, "A key tree was not written");
    nks::RegistryTree copy;
    require(nks::captureRegistryTree(fixture.user, L"Source", copy) == ERROR_SUCCESS && copy.keys.size() == source.keys.size() && copy.values.size() == source.values.size()
        && copy.keys[0].empty() && canonical(copy) == canonical(source), "A key tree was not copied exactly: every type, the default value, empty values and nested keys");
    // The copy goes through the text of a backup and back.
    nks::BackupFields fields;
    auto config = serviceConfig();
    config.tree = copy;
    const auto text = nks::serializeBackup(nks::BackupKind::service, L"2026-12-14T10:15:30Z", nks::serviceBackupFields(config));
    nks::BackupKind kind{};
    std::wstring created;
    nks::ServiceConfigBackup parsed;
    require(nks::parseBackup(text, kind, created, fields) && nks::serviceFromBackupFields(fields, parsed) && parsed.tree == copy, "A copied key tree did not survive the text of a backup");

    // A service key gets everything except what the service manager owns.
    require(nks::writeRegistryTree(fixture.user, L"Service", copy, true) == ERROR_SUCCESS, "A tree was not written as a service key");
    nks::RegistryTree written;
    require(nks::captureRegistryTree(fixture.user, L"Service", written) == ERROR_SUCCESS, "The written service key was not read");
    const auto [keys, values] = canonical(written);
    const auto [expectedKeys, expectedValues] = canonical(source, true);
    require(keys == expectedKeys && values == expectedValues, "The values or subkeys of the service manager were written back, or something else was left out");
    for (const auto& value : written.values)
        require(!(written.keys[value.key].empty() && nks::serviceOwnedValue(value.name)), "An owned value was written back: " + ascii(value.name));
    require(std::any_of(written.values.begin(), written.values.end(), [&](const auto& value) { return written.keys[value.key] == L"Parameters" && value.name == L"Type"; }),
        "A value named like an owned one was left out of a subkey");
    require(std::find(written.keys.begin(), written.keys.end(), L"Security") == written.keys.end() && std::find(written.keys.begin(), written.keys.end(), L"Empty") != written.keys.end(),
        "A subkey of the service manager was written back, or an ordinary empty one was left out");

    // What the service manager owns.
    for (const auto* owned : {L"Type", L"start", L"ERRORCONTROL", L"ImagePath", L"DisplayName", L"ObjectName", L"Group", L"Tag", L"DependOnService", L"DependOnGroup", L"Description",
             L"FailureActions", L"FailureActionsOnNonCrashFailures", L"DelayedAutostart", L"TriggerInfo", L"Security", L"DeleteFlag", L"ServiceSidType", L"RequiredPrivileges", L"PreshutdownTimeout"})
        require(nks::serviceOwnedValue(owned), std::string("A value of the service manager is not on the list: ") + ascii(owned));
    require(!nks::serviceOwnedValue(L"Parameters") && !nks::serviceOwnedValue(L"") && !nks::serviceOwnedValue(L"Description2") && nks::serviceOwnedSubkey(L"security")
        && nks::serviceOwnedSubkey(L"TriggerInfo") && !nks::serviceOwnedSubkey(L"Parameters"), "The list of owned values and subkeys is wrong");

    // The limits: a tree above one is not returned at all.
    nks::RegistryTree limited;
    require(nks::captureRegistryTree(fixture.user, L"Source", limited, {.keys = 2}) == ERROR_FILE_TOO_LARGE && limited.keys.empty() && limited.values.empty(), "Too many keys were copied");
    require(nks::captureRegistryTree(fixture.user, L"Source", limited, {.values = 3}) == ERROR_FILE_TOO_LARGE && limited.values.empty(), "Too many values were copied");
    require(nks::captureRegistryTree(fixture.user, L"Source", limited, {.bytes = 20}) == ERROR_FILE_TOO_LARGE && limited.values.empty(), "Too many bytes were copied");
    require(nks::captureRegistryTree(fixture.user, L"Source", limited, {.depth = 1}) == ERROR_FILE_TOO_LARGE && limited.keys.empty(), "A tree that is too deep was copied");
    require(nks::captureRegistryTree(fixture.user, L"Source", limited, {.keys = copy.keys.size(), .values = copy.values.size(), .bytes = 1u << 20, .depth = 2}) == ERROR_SUCCESS && limited == copy,
        "A tree exactly at the limits was refused");
    require(nks::captureRegistryTree(fixture.user, L"Missing", limited) == ERROR_FILE_NOT_FOUND && limited.keys.empty(), "A missing key was copied");
    nks::RegistryTree broken = source;
    broken.values.push_back({99, L"x", REG_SZ, {}});
    require(nks::writeRegistryTree(fixture.user, L"Broken", broken, false) == ERROR_INVALID_DATA, "A value of a key that is not in the tree was written");
}

std::wstring valueOf(const std::vector<std::pair<std::wstring, std::wstring>>& list, const wchar_t* key)
{
    for (const auto& field : list) if (field.first == key) return field.second;
    return {};
}

// Deletes and restores one service that the caller made for this test and compares everything before and after; nothing else is touched.
int serviceRoundTrip(const std::wstring& name)
{
    const auto root = temporaryFolder(L"service");
    const auto folder = (root / L"backup").wstring();
    const auto read = [&](nks::ServiceConfigBackup& config) {
        SC_HANDLE manager = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
        require(manager != nullptr, "The service manager cannot be opened");
        SC_HANDLE service = OpenServiceW(manager, name.c_str(), SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS | READ_CONTROL);
        const auto opened = service != nullptr;
        DWORD error = opened ? nks::readServiceConfig(service, name, config) : GetLastError();
        if (opened) {
            SERVICE_STATUS_PROCESS status{};
            DWORD size = 0;
            if (QueryServiceStatusEx(service, SC_STATUS_PROCESS_INFO, reinterpret_cast<LPBYTE>(&status), sizeof(status), &size) && status.dwCurrentState != SERVICE_STOPPED)
                throw std::runtime_error("The service is running; stop it first, a running service is only marked for deletion");
            CloseServiceHandle(service);
        }
        CloseServiceHandle(manager);
        require(error == ERROR_SUCCESS, "The service cannot be read before or after: Windows error " + std::to_string(error));
        require(nks::captureRegistryTree(HKEY_LOCAL_MACHINE, L"SYSTEM\\CurrentControlSet\\Services\\" + name, config.tree) == ERROR_SUCCESS, "The key of the service cannot be copied");
    };
    nks::ServiceConfigBackup before, after;
    read(before);
    nks::ServiceRefusal refusal{};
    bool running = false;
    std::wstring file;
    require(nks::deleteService(name, folder, true, refusal, running, file) == ERROR_SUCCESS && refusal == nks::ServiceRefusal::none && !running, "The service is refused or cannot be deleted by this caller: refusal " + std::to_string(static_cast<int>(refusal)));
    const auto error = nks::deleteService(name, folder, false, refusal, running, file);
    require(error == ERROR_SUCCESS && !file.empty(), "The service was not deleted: Windows error " + std::to_string(error));
    bool needsPassword = false;
    const auto restored = nks::restoreServiceBackup(folder, file, needsPassword);
    require(restored == ERROR_SUCCESS, "The service was not restored: Windows error " + std::to_string(restored));
    read(after);
    unsigned differences = 0;
    const auto plain = [](const nks::ServiceConfigBackup& config) {
        std::vector<std::pair<std::wstring, std::wstring>> list;
        for (const auto& field : nks::serviceBackupFields(config).list)
            if (!field.first.starts_with(L"regkey.") && !field.first.starts_with(L"regval.") && !field.first.starts_with(L"regtext.")) list.push_back(field);
        return list;
    };
    const auto fieldsBefore = plain(before), fieldsAfter = plain(after);
    for (const auto& field : fieldsBefore)
        if (valueOf(fieldsAfter, field.first.c_str()) != field.second) { std::wcerr << L"differs: " << field.first << L"\n"; ++differences; }
    if (fieldsBefore.size() != fieldsAfter.size()) { std::wcerr << L"the number of fields differs\n"; ++differences; }
    if (canonical(before.tree, true) != canonical(after.tree, true)) { std::wcerr << L"the keys or values below the service key differ\n"; ++differences; }
    std::error_code ignored;
    fs::remove_all(root, ignored);
    if (differences) { std::cerr << "backup: " << differences << " differences after the round trip\n"; return 1; }
    std::cout << "backup: service " << ascii(name) << " deleted and restored, " << before.tree.keys.size() << " keys and " << before.tree.values.size() << " values compared; account needs password: " << needsPassword << "\n";
    return 0;
}

// Reads real services without changing anything: the configuration of EventLog and the dry run on services that exist on every Windows.
void serviceLive(const fs::path& root)
{
    const auto folder = (root / L"live").wstring();
    SC_HANDLE manager = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
    require(manager != nullptr, "The service manager cannot be opened");
    SC_HANDLE service = OpenServiceW(manager, L"EventLog", SERVICE_QUERY_CONFIG | READ_CONTROL);
    require(service != nullptr, "The EventLog service cannot be opened for reading");
    nks::ServiceConfigBackup config;
    const auto error = nks::readServiceConfig(service, L"EventLog", config);
    CloseServiceHandle(service); CloseServiceHandle(manager);
    // A standard user cannot read every subkey of every service, so the first of a few ordinary services that can be read whole is copied.
    bool copied = false;
    for (const auto* candidate : {L"EventLog", L"Dnscache", L"Dhcp", L"W32Time", L"BITS", L"Themes", L"Schedule", L"Winmgmt"}) {
        if (nks::captureRegistryTree(HKEY_LOCAL_MACHINE, std::wstring(L"SYSTEM\\CurrentControlSet\\Services\\") + candidate, config.tree) != ERROR_SUCCESS) continue;
        copied = !config.tree.keys.empty() && config.tree.keys[0].empty()
            && std::any_of(config.tree.values.begin(), config.tree.values.end(), [](const auto& value) { return value.key == 0 && value.name == L"ImagePath"; });
        if (copied) break;
    }
    require(copied, "The key of an ordinary Windows service was not copied");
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
    require(back.tree == config.tree && back.security == config.security && back.triggers == config.triggers && back.privileges == config.privileges && back.sidType == config.sidType
        && back.preshutdownMs == config.preshutdownMs && nks::serviceBackupFields(back).list == nks::serviceBackupFields(config).list && !config.security.empty(),
        "The key, security, triggers or privileges of a real service did not survive its backup");

    nks::ServiceRefusal refusal{};
    bool running = false;
    std::wstring file;
    require(nks::deleteService(L"EventLog", folder, true, refusal, running, file) == ERROR_SUCCESS && refusal != nks::ServiceRefusal::none && file.empty(), "EventLog was not refused in a dry run");
    require(nks::deleteService(L"NksTaskMgrNoSuchService", folder, true, refusal, running, file) == ERROR_SERVICE_DOES_NOT_EXIST, "A missing service was not reported");
    require(nks::deleteService(L"", folder, true, refusal, running, file) == ERROR_INVALID_PARAMETER && nks::deleteService(L"EventLog", L"", false, refusal, running, file) == ERROR_INVALID_PARAMETER,
        "An empty name or folder was accepted");
    // A driver that every Windows has; where Windows does not let a standard user read it, the check is left out.
    SC_HANDLE again = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
    SC_HANDLE driver = OpenServiceW(again, L"Null", SERVICE_QUERY_CONFIG | READ_CONTROL);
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

int wmain(int argc, wchar_t** argv)
{
    // The one destructive run: only with --service <name>, for a service the caller made for it. Without the argument nothing of the kind happens.
    if (argc >= 2 && std::wstring_view(argv[1]) == L"--service") {
        if (argc != 3 || !argv[2][0]) { std::cerr << "backup: --service needs the name of a service made for this test\n"; return 2; }
        try { return serviceRoundTrip(argv[2]); }
        catch (const std::exception& error) { std::cerr << "backup: " << error.what() << '\n'; return 1; }
    }
    if (argc != 1) { std::cerr << "backup: unknown argument; the only one is --service <name>\n"; return 2; }
    const auto root = temporaryFolder(L"all");
    try {
        fs::create_directories(root);
        format();
        store(root);
        registryItems(root);
        folderItems(root);
        serviceRules();
        serviceText();
        registryTrees();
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
