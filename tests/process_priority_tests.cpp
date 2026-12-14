#include "collectors/process_actions_wire.hpp"
#include "collectors/process_collector.hpp"

#include <array>
#include <filesystem>
#include <iostream>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>

namespace {
using namespace nks;
using namespace nks::actions;

unsigned checks = 0;
void require(bool value, const std::string& message)
{
    if (!value) throw std::runtime_error(message);
    ++checks;
}

std::string describe(const Result& result)
{
    return "outcome " + std::to_string(static_cast<unsigned>(result.outcome)) + " reason " + std::to_string(static_cast<unsigned>(result.reason))
        + " error " + std::to_string(result.error) + " nt " + std::to_string(result.ntStatus) + " flags " + std::to_string(result.flags);
}

std::filesystem::path selfPath()
{
    std::array<wchar_t, 32768> module{};
    if (!GetModuleFileNameW(nullptr, module.data(), static_cast<DWORD>(module.size()))) throw std::runtime_error("Test path unavailable");
    return module.data();
}

// Child side: waits until the test closes its standard input.
int child()
{
    const HANDLE input = GetStdHandle(STD_INPUT_HANDLE);
    char byte{};
    DWORD count = 0;
    while (ReadFile(input, &byte, 1, &count, nullptr) && count) {}
    return 0;
}

struct Child {
    HANDLE input{}, job{}, process{};
    Target target;

    Child()
    {
        SECURITY_ATTRIBUTES security{sizeof(security), nullptr, TRUE};
        HANDLE childInput{};
        if (!CreatePipe(&childInput, &input, &security, 0)) throw std::runtime_error("Pipe failed");
        SetHandleInformation(input, HANDLE_FLAG_INHERIT, 0);
        job = CreateJobObjectW(nullptr, nullptr);
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!job || !SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, sizeof(limits))) throw std::runtime_error("Job failed");
        auto command = L"\"" + selfPath().wstring() + L"\" --child";
        STARTUPINFOW startup{}; startup.cb = sizeof(startup); startup.dwFlags = STARTF_USESTDHANDLES;
        startup.hStdInput = childInput; startup.hStdOutput = GetStdHandle(STD_OUTPUT_HANDLE); startup.hStdError = GetStdHandle(STD_ERROR_HANDLE);
        PROCESS_INFORMATION created{};
        const bool started = CreateProcessW(nullptr, command.data(), nullptr, nullptr, TRUE, CREATE_SUSPENDED | CREATE_NO_WINDOW,
            nullptr, nullptr, &startup, &created) != FALSE;
        CloseHandle(childInput);
        if (!started) throw std::runtime_error("Child start failed");
        process = created.hProcess;
        if (!AssignProcessToJobObject(job, process)) { TerminateProcess(process, 1); CloseHandle(created.hThread); throw std::runtime_error("Job assignment failed"); }
        ResumeThread(created.hThread); CloseHandle(created.hThread);
        const auto identity = queryProcessIdentity(process, GenerationKind::creationTime);
        FILETIME start{}, end{}, kernel{}, user{};
        if (identity.state != SampleState::valid || !GetProcessTimes(process, &start, &end, &kernel, &user)) throw std::runtime_error("Child identity unavailable");
        target.key = identity.identity;
        target.created100ns = (static_cast<std::uint64_t>(start.dwHighDateTime) << 32) | start.dwLowDateTime;
    }
    Child(const Child&) = delete;
    Child& operator=(const Child&) = delete;
    ~Child()
    {
        if (input) CloseHandle(input);
        if (process) { WaitForSingleObject(process, 2000); CloseHandle(process); }
        if (job) CloseHandle(job);
    }
};

// What Windows itself says about a process, read without the code under test.
std::pair<std::uint32_t, std::uint32_t> windowsPriorities(HANDLE process)
{
    using Query = LONG(WINAPI*)(HANDLE, int, void*, ULONG, ULONG*);
    const auto query = reinterpret_cast<Query>(reinterpret_cast<void*>(GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "NtQueryInformationProcess")));
    constexpr int processIoPriority = 33;
    ULONG io = 0;
    MEMORY_PRIORITY_INFORMATION memory{};
    if (!query || query(process, processIoPriority, &io, sizeof(io), nullptr) < 0
        || !GetProcessInformation(process, ProcessMemoryPriority, &memory, sizeof(memory))) throw std::runtime_error("Windows did not tell the priorities");
    return {io, memory.MemoryPriority};
}

Result run(const Context& context, const Target& target, Command command, std::uint64_t argument)
{
    Result result; result.target = target;
    applyAction(context, command, argument, 0, result);
    return result;
}

wire::Header requestHeader(Command command, std::uint64_t argument)
{
    wire::Header header{};
    write(header, 0, magic, 4); write(header, 4, version, 2); write(header, 6, static_cast<unsigned>(command), 2);
    write(header, 8, targetBytes, 4); write(header, 12, 1, 4); write(header, 16, 0x1234, 8); write(header, 24, 0x5678, 8);
    write(header, 40, argument, 8);
    return header;
}

void wireChecks()
{
    require(version == 3 && static_cast<unsigned>(Command::ioPriority) == 14 && static_cast<unsigned>(Command::memoryPriority) == 15
        && ioPriorityAvailable == 2048 && memoryPriorityAvailable == 4096, "The action protocol changed without a new version");
    for (std::uint64_t value = 0; value < 8; ++value) {
        require(wire::headerValid(requestHeader(Command::ioPriority, value)) == (value <= 2), "I/O priority " + std::to_string(value) + " was judged wrongly");
        require(wire::headerValid(requestHeader(Command::memoryPriority, value)) == (value >= 1 && value <= 5), "Memory priority " + std::to_string(value) + " was judged wrongly");
    }
    require(!wire::headerValid(requestHeader(Command::ioPriority, 0x100000000ull)) && !wire::headerValid(requestHeader(Command::memoryPriority, 0x100000005ull)),
        "A priority with high bits set was accepted");
    auto header = requestHeader(Command::ioPriority, 1);
    write(header, 48, 1, 4);
    require(!wire::headerValid(header), "A priority request with a group was accepted");
    header = requestHeader(Command::memoryPriority, 3); write(header, 12, 2, 4); write(header, 8, 2 * targetBytes, 4);
    require(wire::headerValid(header), "A priority request for two targets was rejected");
    header = requestHeader(Command::memoryPriority, 3); write(header, 4, 2, 2);
    require(!wire::headerValid(header), "A request of the previous protocol version was accepted");
    header = requestHeader(Command::ioPriority, 1); write(header, 6, 16, 2);
    require(!wire::headerValid(header), "An unknown command was accepted");

    Result result; result.ioPriority = 1; result.memoryPriority = 4;
    std::array<std::byte, resultBytes> row{};
    wire::rowBytes(result, row);
    require(read(row, 108, 2) == 1 && read(row, 110, 2) == 4, "The priorities of a result do not survive its row");

    // The flag bits of the process list: zero means not read, the other values are the priority plus one.
    require(processFlagsValid(0) && processFlagsValid(processSuspended | processEfficiency) && processFlagsValid(5u << processIoPriorityShift)
        && processFlagsValid(8u << processMemoryPriorityShift) && !processFlagsValid(6u << processIoPriorityShift)
        && !processFlagsValid(9u << processMemoryPriorityShift) && !processFlagsValid(4) && !processFlagsValid(0x1000), "The process flag bits were not validated");
}

// Sends one request through the real asInvoker worker and returns the result row.
std::array<std::byte, resultBytes> workerRun(const Target& target, Command command, std::uint64_t argument, std::uint32_t& frame)
{
    SECURITY_ATTRIBUTES security{sizeof(security), nullptr, TRUE};
    HANDLE childInput{}, input{}, output{}, childOutput{};
    if (!CreatePipe(&childInput, &input, &security, 0) || !CreatePipe(&output, &childOutput, &security, 0)) throw std::runtime_error("Worker pipes failed");
    SetHandleInformation(input, HANDLE_FLAG_INHERIT, 0); SetHandleInformation(output, HANDLE_FLAG_INHERIT, 0);
    auto commandLine = L"\"" + (selfPath().parent_path() / L"nks-actions-worker.exe").wstring() + L"\" --stdio";
    STARTUPINFOW startup{}; startup.cb = sizeof(startup); startup.dwFlags = STARTF_USESTDHANDLES;
    startup.hStdInput = childInput; startup.hStdOutput = childOutput; startup.hStdError = childOutput;
    PROCESS_INFORMATION created{};
    const bool started = CreateProcessW(nullptr, commandLine.data(), nullptr, nullptr, TRUE, CREATE_NO_WINDOW, nullptr, nullptr, &startup, &created) != FALSE;
    CloseHandle(childInput); CloseHandle(childOutput);
    Handle in(input), out(output), worker(started ? created.hProcess : nullptr);
    if (!started) throw std::runtime_error("Actions worker start failed");
    CloseHandle(created.hThread);
    std::vector<std::byte> request(headerBytes + targetBytes);
    const auto header = requestHeader(command, argument);
    std::copy(header.begin(), header.end(), request.begin());
    wire::targetBytesTo(target, std::span(request).subspan(headerBytes, targetBytes));
    DWORD written = 0;
    if (!WriteFile(in.get(), request.data(), static_cast<DWORD>(request.size()), &written, nullptr) || written != request.size()) throw std::runtime_error("Worker request write failed");
    in.reset();
    const auto readExact = [&](std::span<std::byte> rest) {
        while (!rest.empty()) {
            DWORD count = 0;
            if (!ReadFile(out.get(), rest.data(), static_cast<DWORD>(rest.size()), &count, nullptr) || !count) throw std::runtime_error("Worker response truncated");
            rest = rest.subspan(count);
        }
    };
    wire::Header reply{};
    readExact(reply);
    frame = read32(reply, 40);
    std::array<std::byte, resultBytes> row{};
    if (frame == static_cast<std::uint32_t>(FrameKind::accepted)) {
        readExact(reply); frame = read32(reply, 40);
        if (frame != static_cast<std::uint32_t>(FrameKind::results) || read32(reply, 8) != resultBytes) throw std::runtime_error("Worker returned no result row");
        readExact(row);
    }
    if (WaitForSingleObject(worker.get(), 5000) != WAIT_OBJECT_0) { TerminateProcess(worker.get(), 1); throw std::runtime_error("Worker did not exit"); }
    return row;
}

// The flag bits the collector reports for the process after at most a dozen collections (a value is read every fifth to seventh one).
bool collectorShows(ProcessCollector& collector, std::uint32_t pid, std::uint32_t ioHint, std::uint32_t memory, std::uint32_t& seen)
{
    for (int attempt = 0; attempt < 12; ++attempt) {
        const auto snapshot = collector.collect();
        for (const auto& process : snapshot.processes) {
            if (process.identity.pid != pid) continue;
            seen = process.counters.flags;
            if (((seen & processIoPriorityBits) >> processIoPriorityShift) == ioHint + 1
                && ((seen & processMemoryPriorityBits) >> processMemoryPriorityShift) == memory + 1) return true;
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(50));
    }
    return false;
}

int parent()
{
    wireChecks();
    const auto context = actionContext();
    require(context.ready, "The test runner parent is not a verifiable same-user process; run under ctest or a shell");
    Child first;
    const auto pid = first.target.key.pid;

    auto result = run(context, first.target, Command::query, 0);
    constexpr auto both = ioPriorityAvailable | memoryPriorityAvailable;
    // A child takes over the priorities of its parent, which a build service can have lowered.
    const auto [io, memory] = windowsPriorities(first.process);
    require(result.outcome == Outcome::inspected && (result.flags & both) == both && result.ioPriority == io && result.memoryPriority == memory,
        "The priorities of a new process are not the ones Windows tells, I/O " + std::to_string(io) + " and memory " + std::to_string(memory) + ": " + describe(result) + " io " + std::to_string(result.ioPriority) + " memory " + std::to_string(result.memoryPriority));

    constexpr auto expected = identityVerified | aliveBefore | mayHaveApplied | effectConfirmed | aliveAfter;
    for (const std::uint64_t hint : {0ull, 1ull, 2ull}) {
        result = run(context, first.target, Command::ioPriority, hint);
        require(result.outcome == Outcome::applied && (result.flags & expected) == expected && result.ioPriority == hint && !result.error,
            "I/O priority " + std::to_string(hint) + " was not set and read back: " + describe(result));
    }
    for (const std::uint64_t level : {1ull, 2ull, 3ull, 4ull, 5ull}) {
        result = run(context, first.target, Command::memoryPriority, level);
        require(result.outcome == Outcome::applied && (result.flags & expected) == expected && result.memoryPriority == level && !result.error,
            "Memory priority " + std::to_string(level) + " was not set and read back: " + describe(result));
    }
    // A change of one priority leaves the other and the priority class alone.
    result = run(context, first.target, Command::ioPriority, 0);
    const auto priorityClass = result.priority;
    result = run(context, first.target, Command::memoryPriority, 1);
    require(result.ioPriority == 0 && result.memoryPriority == 1 && result.priority == priorityClass && (result.flags & priorityAvailable), "One priority change moved another value: " + describe(result));

    // Requests that must be refused before Windows is asked.
    for (const auto bad : {3ull, 4ull, 0x100000000ull}) {
        result = run(context, first.target, Command::ioPriority, bad);
        require(result.outcome == Outcome::refused && result.reason == Reason::invalidArgument && !(result.flags & mayHaveApplied), "I/O priority " + std::to_string(bad) + " was not refused");
    }
    for (const auto bad : {0ull, 6ull, 7ull}) {
        result = run(context, first.target, Command::memoryPriority, bad);
        require(result.outcome == Outcome::refused && result.reason == Reason::invalidArgument && !(result.flags & mayHaveApplied), "Memory priority " + std::to_string(bad) + " was not refused");
    }
    auto wrong = first.target; ++wrong.key.generation;
    result = run(context, wrong, Command::memoryPriority, 3);
    require(result.outcome == Outcome::identityChanged && !(result.flags & mayHaveApplied), "A wrong generation was not refused: " + describe(result));
    {
        Target own;
        const auto identity = queryProcessIdentity(GetCurrentProcess(), GenerationKind::creationTime);
        own.key = identity.identity; own.created100ns = identity.identity.generation;
        result = run(context, own, Command::ioPriority, 1);
        require(result.outcome == Outcome::refused && result.reason == Reason::ownOrParent, "The test's own process was not refused");
    }
    result = run(context, first.target, Command::query, 0);
    require(result.ioPriority == 0 && result.memoryPriority == 1, "A refused request changed a priority");

    // The same two commands through the asInvoker worker and its frame validation.
    std::uint32_t frame = 0;
    auto row = workerRun(first.target, Command::ioPriority, 1, frame);
    require(frame == static_cast<std::uint32_t>(FrameKind::results) && read32(row, 16) == pid && read32(row, 48) == static_cast<std::uint32_t>(Outcome::applied)
        && (read32(row, 64) & (expected | ioPriorityAvailable | memoryPriorityAvailable)) == (expected | ioPriorityAvailable | memoryPriorityAvailable)
        && read(row, 108, 2) == 1 && read(row, 110, 2) == 1, "The worker did not confirm the I/O priority: outcome " + std::to_string(read32(row, 48)) + " error " + std::to_string(read32(row, 56)));
    row = workerRun(first.target, Command::memoryPriority, 4, frame);
    require(frame == static_cast<std::uint32_t>(FrameKind::results) && read32(row, 48) == static_cast<std::uint32_t>(Outcome::applied)
        && read(row, 108, 2) == 1 && read(row, 110, 2) == 4, "The worker did not confirm the memory priority: outcome " + std::to_string(read32(row, 48)) + " error " + std::to_string(read32(row, 56)));
    workerRun(first.target, Command::memoryPriority, 9, frame);
    require(frame == static_cast<std::uint32_t>(FrameKind::rejected), "The worker accepted memory priority 9");

    // The process list shows what was set, with the value plus one in the flag bits.
    ProcessCollector collector;
    std::uint32_t seen = 0;
    require(collectorShows(collector, pid, 1, 4, seen), "The process list does not show I/O priority 1 and memory priority 4; flags " + std::to_string(seen));
    run(context, first.target, Command::ioPriority, 0); run(context, first.target, Command::memoryPriority, 2);
    require(collectorShows(collector, pid, 0, 2, seen), "The process list did not follow a change to I/O priority 0 and memory priority 2; flags " + std::to_string(seen));
    run(context, first.target, Command::ioPriority, 2); run(context, first.target, Command::memoryPriority, 5);
    require(collectorShows(collector, pid, 2, 5, seen), "The process list did not follow the return to normal; flags " + std::to_string(seen));

    std::cout << "process-priority: " << checks << " checks passed\n";
    return 0;
}
}

int wmain(int argc, wchar_t** argv)
{
    try {
        if (argc >= 2 && std::wstring_view(argv[1]) == L"--child") return child();
        return parent();
    } catch (const std::exception& error) {
        std::cerr << "process-priority: " << error.what() << '\n';
        return 1;
    }
}
