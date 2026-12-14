#include <winsock2.h>
#include <ws2tcpip.h>
#include <iphlpapi.h>
#include "collectors/process_actions_wire.hpp"

#include <array>
#include <filesystem>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

namespace {
using namespace nks;
using namespace nks::actions;

constexpr std::uint32_t loopback = 0x7f000001;
constexpr int skipped = 77;

unsigned checks = 0;
void require(bool value, const std::string& message)
{
    if (!value) throw std::runtime_error(message);
    ++checks;
}

std::string describe(const Result& result)
{
    return "outcome " + std::to_string(static_cast<unsigned>(result.outcome)) + " reason " + std::to_string(static_cast<unsigned>(result.reason))
        + " error " + std::to_string(result.error) + " flags " + std::to_string(result.flags);
}

std::uint64_t argumentOf(const Connection& value) { return value.localAddress | (static_cast<std::uint64_t>(value.remoteAddress) << 32); }
std::uint32_t groupOf(const Connection& value) { return value.localPort | (static_cast<std::uint32_t>(value.remotePort) << 16); }

std::filesystem::path selfPath()
{
    std::array<wchar_t, 32768> module{};
    if (!GetModuleFileNameW(nullptr, module.data(), static_cast<DWORD>(module.size()))) throw std::runtime_error("Test path unavailable");
    return module.data();
}

bool writeText(HANDLE pipe, const std::string& text)
{
    DWORD written = 0;
    return WriteFile(pipe, text.data(), static_cast<DWORD>(text.size()), &written, nullptr) && written == text.size();
}

std::string readLine(HANDLE pipe)
{
    std::string line;
    for (char character{}; ;) {
        DWORD count = 0;
        if (!ReadFile(pipe, &character, 1, &count, nullptr) || !count) throw std::runtime_error("Pipe closed before a full line");
        if (character == '\n') return line;
        line += character;
    }
}

struct Winsock {
    Winsock() { WSADATA data{}; if (WSAStartup(MAKEWORD(2, 2), &data) != 0) throw std::runtime_error("Winsock is unavailable"); }
    ~Winsock() { WSACleanup(); }
};

struct Socket {
    SOCKET value{INVALID_SOCKET};
    explicit Socket(SOCKET handle) : value(handle)
    {
        if (value == INVALID_SOCKET) throw std::runtime_error("Socket failed: " + std::to_string(WSAGetLastError()));
        // No socket call of the test waits longer than this.
        const DWORD limit = 3000;
        setsockopt(value, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char*>(&limit), sizeof(limit));
        setsockopt(value, SOL_SOCKET, SO_SNDTIMEO, reinterpret_cast<const char*>(&limit), sizeof(limit));
    }
    Socket(const Socket&) = delete;
    Socket& operator=(const Socket&) = delete;
    ~Socket() { if (value != INVALID_SOCKET) closesocket(value); }
};

sockaddr_in loopbackAddress(std::uint16_t port)
{
    sockaddr_in address{};
    address.sin_family = AF_INET; address.sin_addr.s_addr = htonl(INADDR_LOOPBACK); address.sin_port = htons(port);
    return address;
}

std::uint16_t localPort(SOCKET handle)
{
    sockaddr_in address{}; int size = sizeof(address);
    if (getsockname(handle, reinterpret_cast<sockaddr*>(&address), &size) != 0) throw std::runtime_error("Local port unavailable");
    return ntohs(address.sin_port);
}

// Child side: owns the client end of one loopback connection and tells whether it can still send on it.
int child(const wchar_t* port)
{
    const HANDLE input = GetStdHandle(STD_INPUT_HANDLE), output = GetStdHandle(STD_OUTPUT_HANDLE);
    Winsock winsock;
    Socket client(socket(AF_INET, SOCK_STREAM, IPPROTO_TCP));
    const auto server = loopbackAddress(static_cast<std::uint16_t>(std::stoul(port)));
    if (connect(client.value, reinterpret_cast<const sockaddr*>(&server), sizeof(server)) != 0) return 3;
    if (!writeText(output, std::to_string(localPort(client.value)) + "\n")) return 5;
    for (;;) {
        std::string line;
        try { line = readLine(input); } catch (const std::runtime_error&) { return 0; }
        if (line != "check") return 0;
        const char byte = 'x';
        const bool sent = send(client.value, &byte, 1, 0) == 1;
        if (!writeText(output, sent ? "open\n" : "closed " + std::to_string(WSAGetLastError()) + "\n")) return 5;
    }
}

struct Child {
    HANDLE input{}, output{}, job{}, process{};
    Target target;
    Connection connection;
    std::string lastAnswer;

    explicit Child(std::uint16_t serverPort)
    {
        SECURITY_ATTRIBUTES security{sizeof(security), nullptr, TRUE};
        HANDLE childInput{}, childOutput{};
        if (!CreatePipe(&childInput, &input, &security, 0) || !CreatePipe(&output, &childOutput, &security, 0)) throw std::runtime_error("Pipes failed");
        SetHandleInformation(input, HANDLE_FLAG_INHERIT, 0); SetHandleInformation(output, HANDLE_FLAG_INHERIT, 0);
        job = CreateJobObjectW(nullptr, nullptr);
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!job || !SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, sizeof(limits))) throw std::runtime_error("Job failed");
        auto command = L"\"" + selfPath().wstring() + L"\" --child " + std::to_wstring(serverPort);
        STARTUPINFOW startup{}; startup.cb = sizeof(startup); startup.dwFlags = STARTF_USESTDHANDLES;
        startup.hStdInput = childInput; startup.hStdOutput = childOutput; startup.hStdError = GetStdHandle(STD_ERROR_HANDLE);
        PROCESS_INFORMATION created{};
        const bool started = CreateProcessW(nullptr, command.data(), nullptr, nullptr, TRUE, CREATE_SUSPENDED | CREATE_NO_WINDOW,
            nullptr, nullptr, &startup, &created) != FALSE;
        CloseHandle(childInput); CloseHandle(childOutput);
        if (!started) throw std::runtime_error("Child start failed");
        process = created.hProcess;
        if (!AssignProcessToJobObject(job, process)) { TerminateProcess(process, 1); CloseHandle(created.hThread); throw std::runtime_error("Job assignment failed"); }
        ResumeThread(created.hThread); CloseHandle(created.hThread);
        const auto clientPort = std::stoul(readLine(output));
        if (!clientPort || clientPort > 65535) throw std::runtime_error("Child ready line is malformed");
        connection = {loopback, loopback, static_cast<std::uint16_t>(clientPort), serverPort};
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
        if (output) CloseHandle(output);
        if (job) CloseHandle(job);
    }
    // True when the child could send one more byte on its end of the connection.
    bool open()
    {
        if (!writeText(input, "check\n")) throw std::runtime_error("Child check write failed");
        lastAnswer = readLine(output);
        if (lastAnswer != "open" && lastAnswer.rfind("closed ", 0) != 0) throw std::runtime_error("Child check answer is malformed");
        return lastAnswer == "open";
    }
};

// Accepts the connection of a child that already reported its port; the wait is bounded.
SOCKET acceptFrom(SOCKET listener, std::uint16_t clientPort)
{
    fd_set ready; FD_ZERO(&ready); FD_SET(listener, &ready);
    timeval limit{5, 0};
    if (select(0, &ready, nullptr, nullptr, &limit) != 1) throw std::runtime_error("The child connection did not arrive");
    sockaddr_in peer{}; int size = sizeof(peer);
    const SOCKET accepted = accept(listener, reinterpret_cast<sockaddr*>(&peer), &size);
    if (accepted == INVALID_SOCKET || ntohs(peer.sin_port) != clientPort) {
        if (accepted != INVALID_SOCKET) closesocket(accepted);
        throw std::runtime_error("Another client than the child connected");
    }
    return accepted;
}

bool elevated()
{
    HANDLE raw = nullptr;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &raw)) throw std::runtime_error("Own token unavailable");
    Handle token(raw);
    TOKEN_ELEVATION elevation{}; DWORD used = 0;
    if (!GetTokenInformation(token.get(), TokenElevation, &elevation, sizeof(elevation), &used)) throw std::runtime_error("Own elevation unavailable");
    return elevation.TokenIsElevated != 0;
}

Result run(const Context& context, const Target& target, std::uint64_t argument, std::uint32_t group)
{
    Result result; result.target = target;
    applyAction(context, Command::closeConnection, argument, group, result);
    return result;
}
Result run(const Context& context, const Target& target, const Connection& connection)
{
    return run(context, target, argumentOf(connection), groupOf(connection));
}

void refused(const Result& result, Reason reason, const char* name)
{
    require(result.outcome == Outcome::refused && result.reason == reason && !(result.flags & (mayHaveApplied | effectConfirmed)),
        std::string(name) + ": expected refusal " + std::to_string(static_cast<unsigned>(reason)) + ", got " + describe(result));
}

wire::Header requestHeader(const Connection& connection)
{
    wire::Header header{};
    write(header, 0, magic, 4); write(header, 4, version, 2); write(header, 6, static_cast<unsigned>(Command::closeConnection), 2);
    write(header, 8, targetBytes, 4); write(header, 12, 1, 4); write(header, 16, 0x1234, 8); write(header, 24, 0x5678, 8);
    write(header, 40, argumentOf(connection), 8); write(header, 48, groupOf(connection), 4);
    return header;
}

void wireChecks()
{
    // 192.0.2.1:50000 to 198.51.100.7:443, documentation addresses.
    constexpr Connection sample{0xC0000201, 0xC6336407, 50000, 443};
    require(version == 2 && static_cast<unsigned>(Command::closeConnection) == 13 && static_cast<unsigned>(Reason::connectionMissing) == 29
        && static_cast<unsigned>(Reason::connectionChanged) == 30, "The action protocol changed without a new version");
    require(connectionOf(argumentOf(sample), groupOf(sample)) == sample && connectionValid(sample), "A connection does not survive its request fields");
    require(connectionText(sample) == L"192.0.2.1:50000 → 198.51.100.7:443", "A connection is not written as local end, arrow, remote end");
    const auto header = requestHeader(sample);
    require(wire::headerValid(header), "A well-formed connection request was rejected");
    for (const auto& broken : {Connection{0, sample.remoteAddress, sample.localPort, sample.remotePort},
             Connection{sample.localAddress, 0, sample.localPort, sample.remotePort},
             Connection{sample.localAddress, sample.remoteAddress, 0, sample.remotePort},
             Connection{sample.localAddress, sample.remoteAddress, sample.localPort, 0}}) {
        require(!connectionValid(broken) && !wire::headerValid(requestHeader(broken)), "A connection without an address or a port on one end was accepted");
    }
    auto changed = header; write(changed, 12, 2, 4); write(changed, 8, 2 * targetBytes, 4);
    require(!wire::headerValid(changed), "A connection request with two targets was accepted");
    changed = header; write(changed, 8, targetBytes + 16, 4);
    require(!wire::headerValid(changed), "A connection request with extra payload was accepted");
    changed = header; write(changed, 4, 1, 2);
    require(!wire::headerValid(changed), "A request of the previous protocol version was accepted");
    changed = header; write(changed, 6, 14, 2);
    require(!wire::headerValid(changed), "An unknown command was accepted");
}

void matchChecks()
{
    constexpr Connection wanted{0xC0000201, 0xC6336407, 50000, 443};
    constexpr DWORD established = MIB_TCP_STATE_ESTAB, listening = MIB_TCP_STATE_LISTEN, closeWait = MIB_TCP_STATE_CLOSE_WAIT;
    std::vector<ConnectionEntry> table{
        {{0xC0000201, 0xC6336407, 50001, 443}, established, 4242},
        {{0xC0000201, 0, 443, 0}, listening, 4242},
        {wanted, established, 4242}};
    require(matchConnection(table, wanted, 4242) == ConnectionMatch::established, "An established connection of its owner was not found");
    require(matchConnection(table, wanted, 4243) == ConnectionMatch::otherOwner, "A connection of another process was accepted");
    require(matchConnection(table, {wanted.remoteAddress, wanted.localAddress, wanted.remotePort, wanted.localPort}, 4242) == ConnectionMatch::missing,
        "The two ends of a connection were confused");
    require(matchConnection(table, {wanted.localAddress, wanted.remoteAddress, wanted.localPort, 444}, 4242) == ConnectionMatch::missing
        && matchConnection({}, wanted, 4242) == ConnectionMatch::missing, "A connection that is not listed was found");
    table[2].state = closeWait;
    require(matchConnection(table, wanted, 4242) == ConnectionMatch::notEstablished, "A half-closed connection counted as established");
    require(matchConnection(table, {0xC0000201, 0, 443, 0}, 4242) == ConnectionMatch::notEstablished, "A listening socket counted as a connection");
}

// Sends one close request through the real asInvoker worker and returns the result row.
std::array<std::byte, resultBytes> workerClose(const Target& target, const Connection& connection, std::uint32_t& frame)
{
    SECURITY_ATTRIBUTES security{sizeof(security), nullptr, TRUE};
    HANDLE childInput{}, input{}, output{}, childOutput{};
    if (!CreatePipe(&childInput, &input, &security, 0) || !CreatePipe(&output, &childOutput, &security, 0)) throw std::runtime_error("Worker pipes failed");
    SetHandleInformation(input, HANDLE_FLAG_INHERIT, 0); SetHandleInformation(output, HANDLE_FLAG_INHERIT, 0);
    auto command = L"\"" + (selfPath().parent_path() / L"nks-actions-worker.exe").wstring() + L"\" --stdio";
    STARTUPINFOW startup{}; startup.cb = sizeof(startup); startup.dwFlags = STARTF_USESTDHANDLES;
    startup.hStdInput = childInput; startup.hStdOutput = childOutput; startup.hStdError = childOutput;
    PROCESS_INFORMATION created{};
    const bool started = CreateProcessW(nullptr, command.data(), nullptr, nullptr, TRUE, CREATE_NO_WINDOW, nullptr, nullptr, &startup, &created) != FALSE;
    CloseHandle(childInput); CloseHandle(childOutput);
    Handle in(input), out(output), worker(started ? created.hProcess : nullptr);
    if (!started) throw std::runtime_error("Actions worker start failed");
    CloseHandle(created.hThread);
    std::vector<std::byte> request(headerBytes + targetBytes);
    const auto header = requestHeader(connection);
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

int parent()
{
    wireChecks();
    matchChecks();
    Winsock winsock;
    Socket listener(socket(AF_INET, SOCK_STREAM, IPPROTO_TCP));
    const auto any = loopbackAddress(0);
    if (bind(listener.value, reinterpret_cast<const sockaddr*>(&any), sizeof(any)) != 0 || listen(listener.value, 2) != 0)
        throw std::runtime_error("Loopback listener failed: " + std::to_string(WSAGetLastError()));
    const auto serverPort = localPort(listener.value);
    Child first(serverPort);
    Socket accepted(acceptFrom(listener.value, first.connection.localPort));
    const auto owner = first.target.key.pid;
    const Connection mirrored{loopback, loopback, serverPort, first.connection.localPort};

    // What Windows lists for a connection that was just made, on any machine.
    std::vector<ConnectionEntry> table;
    require(readConnections(table) == NO_ERROR && !table.empty(), "The TCP table cannot be read");
    require(matchConnection(table, first.connection, owner) == ConnectionMatch::established, "The child's end of the loopback connection is not listed as established");
    require(matchConnection(table, mirrored, GetCurrentProcessId()) == ConnectionMatch::established, "The accepted end of the loopback connection is not listed for this process");
    require(matchConnection(table, first.connection, GetCurrentProcessId()) == ConnectionMatch::otherOwner, "The owner of a connection was not told apart");

    const auto context = actionContext();
    require(context.ready, "The test runner parent is not a verifiable same-user process; run under ctest or a shell");

    // Requests that must be refused before Windows is asked, with or without administrator rights.
    auto target = first.target; ++target.key.generation;
    auto result = run(context, target, first.connection);
    require(result.outcome == Outcome::identityChanged && !(result.flags & mayHaveApplied), "A wrong generation was not refused: " + describe(result));
    {
        Target own;
        const auto identity = queryProcessIdentity(GetCurrentProcess(), GenerationKind::creationTime);
        own.key = identity.identity; own.created100ns = identity.identity.generation;
        refused(run(context, own, mirrored), Reason::ownOrParent, "own process");
    }
    refused(run(context, first.target, mirrored), Reason::connectionChanged, "connection of another process");
    refused(run(context, first.target, {loopback, loopback + 1, first.connection.localPort, serverPort}), Reason::connectionMissing, "connection that is not listed");
    refused(run(context, first.target, argumentOf(first.connection), first.connection.localPort), Reason::invalidArgument, "missing remote port");
    require(first.open(), "A refused request dropped the connection: " + first.lastAnswer);
    char byte = 0;
    require(recv(accepted.value, &byte, 1, 0) == 1 && byte == 'x', "The byte the child sent did not arrive");

    if (!elevated()) {
        // A standard token: Windows refuses the call, the refusal carries its error and nothing is closed.
        result = run(context, first.target, first.connection);
        require((result.outcome == Outcome::refused || result.outcome == Outcome::error) && result.error != 0
            && !(result.flags & (mayHaveApplied | effectConfirmed)), "A close without administrator rights was not reported as refused: " + describe(result));
        std::uint32_t frame = 0;
        const auto row = workerClose(first.target, first.connection, frame);
        require(frame == static_cast<std::uint32_t>(FrameKind::results) && read32(row, 16) == owner && read32(row, 48) == static_cast<std::uint32_t>(result.outcome)
            && read32(row, 56) == result.error && !(read32(row, 64) & (mayHaveApplied | effectConfirmed)), "The worker answered a refused close differently");
        require(first.open(), "A refused close dropped the connection: " + first.lastAnswer);
        std::cout << "connection-close: " << checks << " checks passed, the close itself is SKIPPED: the test process is not elevated and Windows refused SetTcpEntry with error "
            << result.error << "; run it as administrator to close a real connection\n";
        return skipped;
    }

    // The same call the worker makes, on the child's end of the first connection.
    result = run(context, first.target, first.connection);
    constexpr auto expected = identityVerified | aliveBefore | mayHaveApplied | effectConfirmed | aliveAfter;
    require(result.outcome == Outcome::applied && (result.flags & expected) == expected && !result.error, "The close was not confirmed: " + describe(result));
    require(!first.open(), "The child can still send on the closed connection");
    require(readConnections(table) == NO_ERROR && matchConnection(table, first.connection, owner) != ConnectionMatch::established,
        "The closed connection is still listed as established");
    result = run(context, first.target, first.connection);
    require(result.outcome == Outcome::refused && (result.reason == Reason::connectionMissing || result.reason == Reason::connectionChanged)
        && !(result.flags & mayHaveApplied), "A second close of the same connection was not refused: " + describe(result));
    const int peer = recv(accepted.value, &byte, 1, 0);
    const int peerError = peer == SOCKET_ERROR ? WSAGetLastError() : 0;

    // The same command through the asInvoker worker and its frame validation, on a second connection.
    Child second(serverPort);
    Socket other(acceptFrom(listener.value, second.connection.localPort));
    require(second.open(), "The second connection does not carry data: " + second.lastAnswer);
    std::uint32_t frame = 0;
    const auto row = workerClose(second.target, second.connection, frame);
    require(frame == static_cast<std::uint32_t>(FrameKind::results) && read32(row, 16) == second.target.key.pid
        && read32(row, 48) == static_cast<std::uint32_t>(Outcome::applied) && (read32(row, 64) & expected) == expected && !read32(row, 56),
        "The worker did not confirm the close: outcome " + std::to_string(read32(row, 48)) + " reason " + std::to_string(read32(row, 52))
            + " error " + std::to_string(read32(row, 56)));
    require(!second.open(), "The child can still send on the connection the worker closed");
    std::cout << "connection-close: " << checks << " checks passed; closed owner answered \"" << first.lastAnswer << "\", peer recv " << peer
        << " error " << peerError << "\n";
    return 0;
}
}

int wmain(int argc, wchar_t** argv)
{
    try {
        if (argc >= 3 && std::wstring_view(argv[1]) == L"--child") return child(argv[2]);
        return parent();
    } catch (const std::exception& error) {
        std::cerr << "connection-close: " << error.what() << '\n';
        return 1;
    }
}
