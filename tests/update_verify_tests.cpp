#include "update_worker/verify.hpp"
#include <algorithm>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <string>

namespace {
using namespace nks::update;
void require(bool value, const char* message) { if (!value) throw std::runtime_error(message); }

// Fabricated files in a private temporary tree, as the other update checks use; no real setup is involved.
struct Fixture {
    std::filesystem::path root;
    bool fixed{};
    Fixture() {
        wchar_t temporary[MAX_PATH + 1]{};
        require(GetTempPathW(MAX_PATH, temporary) != 0, "Temporary directory unavailable");
        root = std::filesystem::path(temporary) / (L"nks-verify-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(GetTickCount64()));
        std::filesystem::create_directories(root);
        // The worker holds files only on a local fixed drive; a temporary folder elsewhere is refused one step earlier.
        wchar_t volume[MAX_PATH + 1]{};
        fixed = GetVolumePathNameW(root.c_str(), volume, MAX_PATH) && GetDriveTypeW(volume) == DRIVE_FIXED;
    }
    ~Fixture() { std::error_code ignored; std::filesystem::remove_all(root, ignored); }
    std::filesystem::path file(const wchar_t* name, const std::string& bytes) const {
        const auto path = root / name;
        { std::ofstream out(path, std::ios::binary); out << bytes; }
        return path;
    }
};
std::filesystem::path ownPath()
{
    std::wstring path(32768, L'\0');
    const DWORD size = GetModuleFileNameW(nullptr, path.data(), static_cast<DWORD>(path.size()));
    require(size > 0 && size < path.size(), "Own path unavailable");
    path.resize(size); return path;
}
std::filesystem::path workerPath()
{
    const auto worker = ownPath().parent_path() / L"nks-update-worker.exe";
    require(std::filesystem::exists(worker), "The worker built beside these checks is missing");
    return worker;
}
bool emptyResult(const InstallerCheck& check) { return check.version.empty() && empty(check.hash) && check.size == 0; }

void mapping()
{
    static_assert(static_cast<int>(Verdict::accepted) == 0 && static_cast<int>(Verdict::failed) == 3 && static_cast<int>(Verdict::unpinned) == 10
        && static_cast<int>(Verdict::inaccessible) == 11 && static_cast<int>(Verdict::signature) == 12 && static_cast<int>(Verdict::publisher) == 13
        && static_cast<int>(Verdict::role) == 14 && static_cast<int>(Verdict::size) == 15, "The exit codes of --verify-installer are published and must not move");
    require(classify(Error(Status::trustMissing, "x", 0, Refusal::signature)) == Verdict::unpinned, "A build without a pin was not reported as such");
    require(classify(Error(Status::rejected, "x", 0, Refusal::inaccessible)) == Verdict::inaccessible && classify(Error(Status::rejected, "x", 0, Refusal::signature)) == Verdict::signature
        && classify(Error(Status::rejected, "x", 0, Refusal::publisher)) == Verdict::publisher && classify(Error(Status::rejected, "x", 0, Refusal::role)) == Verdict::role
        && classify(Error(Status::rejected, "x", 0, Refusal::size)) == Verdict::size, "A class of refusal lost its exit code");
    require(classify(Error(Status::rejected, "x")) == Verdict::failed && classify(Error(Status::io, "x", ERROR_READ_FAULT)) == Verdict::failed,
        "A failure without a class was reported as a class of refusal");

    InstallerCheck accepted; accepted.verdict = Verdict::accepted; accepted.version = L"1.2.3+" + std::wstring(40, L'a'); accepted.size = 123456;
    for (std::size_t i = 0; i < accepted.hash.size(); ++i) accepted.hash[i] = static_cast<std::byte>(i);
    require(describe(accepted) == "ACCEPTED version=1.2.3+" + std::string(40, 'a')
        + " sha256=000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f size=123456", "The accepted line changed");
    InstallerCheck refused; refused.verdict = Verdict::publisher; refused.windows = nks::broker::trustRejected;
    require(describe(refused) == "REFUSED class=publisher code=13 error=0xe04e0002", "The refused line changed");
    const std::pair<Verdict, const char*> names[]{{Verdict::failed, "failed code=3"}, {Verdict::unpinned, "unpinned code=10"}, {Verdict::inaccessible, "inaccessible code=11"},
        {Verdict::signature, "signature code=12"}, {Verdict::role, "role code=14"}, {Verdict::size, "size code=15"}};
    for (const auto& [verdict, text] : names) {
        InstallerCheck check; check.verdict = verdict;
        require(describe(check) == std::string("REFUSED class=") + text + " error=0x00000000", "A class of refusal lost its name");
        require(describe(check).find_first_of("\r\n") == std::string::npos, "The result is not one line");
    }
    std::cout << "PASS exit codes and result lines of every class\n";
}

// What an existing file that is not a signed setup has to end in: the class depends only on the build and the drive.
Verdict unsignedVerdict(const Fixture& fixture)
{
    return !nks::broker::trustConfigured() ? Verdict::unpinned : fixture.fixed ? Verdict::signature : Verdict::inaccessible;
}

void fabricated(const Fixture& fixture)
{
    const auto missing = verifyInstaller((fixture.root / L"missing-setup.exe").wstring());
    require(missing.verdict == Verdict::inaccessible && missing.windows == ERROR_FILE_NOT_FOUND && emptyResult(missing), "A missing file was not refused as inaccessible");
    require(verifyInstaller(fixture.root.wstring()).verdict == Verdict::inaccessible, "A directory was not refused as inaccessible");
    require(verifyInstaller(L"").verdict == Verdict::inaccessible, "An empty path was not refused as inaccessible");

    const auto expected = unsignedVerdict(fixture);
    const auto text = fixture.file(L"text-setup.exe", std::string(4096, 'n'));
    const auto blank = fixture.file(L"empty-setup.exe", "");
    const auto program = fixture.root / L"program-setup.exe";
    std::filesystem::copy_file(ownPath(), program);
    for (const auto& path : {text, blank, program}) {
        const auto check = verifyInstaller(path.wstring());
        require(check.verdict == expected && emptyResult(check), "An unsigned file was accepted or put into the wrong class");
        require(check.windows == (expected == Verdict::unpinned ? nks::broker::trustNotConfigured : nks::broker::trustRejected), "An unsigned file lost its error code");
        require(std::filesystem::exists(path), "Verification removed the file it was given");
    }

    const auto link = fixture.root / L"linked-setup.exe";
    if (CreateSymbolicLinkW(link.c_str(), text.c_str(), SYMBOLIC_LINK_FLAG_ALLOW_UNPRIVILEGED_CREATE)) {
        require(verifyInstaller(link.wstring()).verdict == Verdict::inaccessible, "A symbolic link to a file was followed");
        std::cout << "PASS fabricated files: missing, directory, empty path, text, empty file, unsigned program and a symbolic link\n";
    } else std::cout << "PASS fabricated files: missing, directory, empty path, text, empty file and unsigned program (this account cannot create a symbolic link)\n";
}

void versionResource(const Fixture& fixture)
{
    const auto worker = workerPath();
    Image image; image.lease.path = worker.wstring();
    verifyVersion(image, Role::worker);
    require(image.revision.size() == 40 && image.version == std::to_wstring(image.numbers[0]) + L"." + std::to_wstring(image.numbers[1]) + L"."
        + std::to_wstring(image.numbers[2]) + L"+" + image.revision, "The version of the worker was not read from its resource");
    const auto refusedAsRole = [](const std::filesystem::path& path) {
        try { Image other; other.lease.path = path.wstring(); verifyVersion(other, Role::installer); }
        catch (const Error& error) { return error.status == Status::rejected && error.refusal == Refusal::role && classify(error) == Verdict::role; }
        return false;
    };
    require(refusedAsRole(worker), "The version resource of the worker passed as the one of a setup, or the refusal lost its class");
    require(refusedAsRole(fixture.file(L"no-resource-setup.exe", std::string(4096, 'r'))), "A file without a version resource was not refused for its role");
    std::cout << "PASS version resource: the worker's own is read, as a setup it is refused for its role, so is a file without one\n";
}

// Files of Windows itself are signed by another publisher, some in the file and some only in a catalog. Whatever this
// machine makes of them, none may pass.
void foreignFiles()
{
    wchar_t windows[MAX_PATH + 1]{}, system[MAX_PATH + 1]{};
    require(GetWindowsDirectoryW(windows, MAX_PATH) != 0 && GetSystemDirectoryW(system, MAX_PATH) != 0, "Windows directories unavailable");
    const std::filesystem::path candidates[]{std::filesystem::path(system) / L"ntoskrnl.exe", std::filesystem::path(windows) / L"explorer.exe",
        std::filesystem::path(system) / L"kernel32.dll", std::filesystem::path(system) / L"notepad.exe"};
    unsigned publisher{}, signature{}, other{};
    for (const auto& path : candidates) {
        const auto check = verifyInstaller(path.wstring());
        require(check.verdict != Verdict::accepted && emptyResult(check), "A file of Windows was accepted as a setup");
        if (!nks::broker::trustConfigured()) require(check.verdict == Verdict::unpinned || check.verdict == Verdict::inaccessible, "A build without a pin judged a signature");
        else require(check.verdict == Verdict::publisher || check.verdict == Verdict::signature || check.verdict == Verdict::inaccessible, "A file of Windows fell into an unexpected class");
        publisher += check.verdict == Verdict::publisher; signature += check.verdict == Verdict::signature;
        other += check.verdict != Verdict::publisher && check.verdict != Verdict::signature;
    }
    std::cout << "PASS files of Windows: none accepted (" << publisher << " another publisher, " << signature << " signature not verified here, " << other << " not judged)\n";
}

struct Run { DWORD exit{}; DWORD processes{}; std::string output; };
// Starts the worker in a job of its own: the job counts every process the worker starts and ends them with this check.
Run run(const std::filesystem::path& program, const std::wstring& arguments)
{
    struct Close { HANDLE value{}; ~Close() { if (value) CloseHandle(value); } };
    Close job{CreateJobObjectW(nullptr, nullptr)};
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{}; limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
    require(job.value && SetInformationJobObject(job.value, JobObjectExtendedLimitInformation, &limits, sizeof(limits)), "Job unavailable");
    SECURITY_ATTRIBUTES inherit{sizeof(inherit), nullptr, TRUE};
    Close read, write;
    require(CreatePipe(&read.value, &write.value, &inherit, 0) && SetHandleInformation(read.value, HANDLE_FLAG_INHERIT, 0), "Pipe unavailable");
    STARTUPINFOW startup{}; startup.cb = sizeof(startup); startup.dwFlags = STARTF_USESTDHANDLES; startup.hStdOutput = write.value; startup.hStdError = write.value;
    std::wstring command = L"\"" + program.wstring() + L"\" " + arguments;
    PROCESS_INFORMATION process{};
    // Detached: a console would bring its host process into the job and into the count.
    require(CreateProcessW(program.c_str(), command.data(), nullptr, nullptr, TRUE, DETACHED_PROCESS | CREATE_SUSPENDED, nullptr, nullptr, &startup, &process) != FALSE,
        "The worker could not be started");
    Close handle{process.hProcess}, thread{process.hThread};
    if (!AssignProcessToJobObject(job.value, process.hProcess) || ResumeThread(process.hThread) == static_cast<DWORD>(-1)) {
        TerminateProcess(process.hProcess, 1); throw std::runtime_error("The worker could not be placed into its job");
    }
    CloseHandle(write.value); write.value = nullptr;
    // The answer is one short line, so it fits the pipe and the worker never waits for a reader.
    const bool ended = WaitForSingleObject(process.hProcess, 10000) == WAIT_OBJECT_0;
    if (!ended) { TerminateProcess(process.hProcess, 1); WaitForSingleObject(process.hProcess, 2000); }
    require(ended, "The worker did not end within ten seconds");
    Run result;
    require(GetExitCodeProcess(process.hProcess, &result.exit) != FALSE, "Exit code unavailable");
    char buffer[512]; DWORD available = 0, count = 0;
    while (PeekNamedPipe(read.value, nullptr, 0, nullptr, &available, nullptr) && available
        && ReadFile(read.value, buffer, (std::min)(available, static_cast<DWORD>(sizeof(buffer))), &count, nullptr) && count) result.output.append(buffer, count);
    JOBOBJECT_BASIC_ACCOUNTING_INFORMATION accounting{};
    require(QueryInformationJobObject(job.value, JobObjectBasicAccountingInformation, &accounting, sizeof(accounting), nullptr) != FALSE, "Job accounting unavailable");
    result.processes = accounting.TotalProcesses;
    return result;
}

// One process, the expected exit code and exactly the expected output; the message of a failure shows what came instead.
void expect(const Run& actual, DWORD exit, const std::string& output, const char* what)
{
    if (actual.exit == exit && actual.output == output && actual.processes == 1) return;
    throw std::runtime_error(std::string(what) + ": exit " + std::to_string(actual.exit) + ", processes " + std::to_string(actual.processes) + ", output \"" + actual.output + "\"");
}

void processSwitch(const Fixture& fixture)
{
    const auto worker = workerPath();
    expect(run(worker, L"--verify-installer \"" + (fixture.root / L"absent-setup.exe").wstring() + L"\""), 11, "REFUSED class=inaccessible code=11 error=0x00000002\n",
        "The switch did not refuse a missing file with exit code 11 and one line");

    const auto text = fixture.file(L"switch-setup.exe", std::string(4096, 's'));
    const auto unsignedFile = run(worker, L"--verify-installer \"" + text.wstring() + L"\"");
    // The worker beside the checks carries whatever pin this build was configured with.
    const char* line = unsignedFile.exit == 10 ? "REFUSED class=unpinned code=10 error=0xe04e0001\n"
        : unsignedFile.exit == 12 ? "REFUSED class=signature code=12 error=0xe04e0002\n"
        : unsignedFile.exit == 11 && !fixture.fixed ? "REFUSED class=inaccessible code=11 error=0xe04e0002\n" : "";
    expect(unsignedFile, unsignedFile.exit, line, "The switch did not refuse an unsigned file with its class, exit code and one line");
    require(std::filesystem::exists(text) && std::filesystem::file_size(text) == 4096, "The switch touched the file it was given");

    for (const wchar_t* arguments : {L"--verify-installer", L"--verify-installer one two", L"--verify-installer=one"})
        expect(run(worker, arguments), 2, "", "A wrong command line of the switch did not end with exit code 2 and no output");
    std::cout << "PASS switch of the worker: missing file 11, unsigned file " << unsignedFile.exit << ", wrong command line 2, one line each, no process started\n";
}
}

int main()
{
    try {
        Fixture fixture;
        mapping(); fabricated(fixture); versionResource(fixture); foreignFiles(); processSwitch(fixture);
        std::cout << "Setup verification checks passed (" << (nks::broker::trustConfigured() ? "a build with an invented publisher key" : "a build without a publisher key") << ")\n";
        return 0;
    } catch (const std::exception& error) { std::cerr << error.what() << '\n'; return 1; }
}
