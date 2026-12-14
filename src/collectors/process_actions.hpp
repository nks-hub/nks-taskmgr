#pragma once
#include "process_identity.hpp"
#include "actions_worker/protocol.hpp"
#include "details_worker/protocol.hpp"
#include <cstddef>
#include <memory>
#include <string>
#include <vector>

namespace nks::broker { class Consent; }
namespace nks::actions {
struct HandleCloser { void operator()(HANDLE value) const noexcept { if (value && value != INVALID_HANDLE_VALUE) CloseHandle(value); } };
using Handle = std::unique_ptr<void, HandleCloser>;

struct Target {
    ProcessIdentity key;
    std::uint64_t created100ns{}, window{};
};
// Handle row as the user confirmed it; the object is rechecked on the held target before closing.
struct HandleSpec {
    std::uint64_t value{};
    std::uint32_t grantedAccess{}, typeIndex{}, flags{};
    std::wstring type, name;
    details::HandleFingerprint fingerprint;
};
struct Result {
    Target target;
    std::uint64_t observedCreated100ns{};
    Outcome outcome{Outcome::refused};
    Reason reason{Reason::none};
    DWORD error{};
    LONG ntStatus{};
    std::uint32_t flags{}, priority{};
    // I/O priority hint (0 very low, 1 low, 2 normal, 3 high, 4 critical) and memory priority (1 to 5); valid under their availability flags.
    std::uint32_t ioPriority{}, memoryPriority{};
    std::uint64_t processMask{}, systemMask{};
    std::uint32_t group{};
    DWORD priorityError{ERROR_NO_DATA}, affinityError{ERROR_NO_DATA};
    std::uint32_t windowsPosted{}, windowsFailed{};
};
struct Context {
    DWORD ownPid{}, parentPid{}, session{};
    std::vector<std::byte> user;
    Handle parent;
    ProcessIdentity parentKey;
    Reason denial{Reason::parentUnavailable};
    bool ready{};
    std::vector<DWORD> protectedPids;
    Handle brokerClient;
    ProcessIdentity brokerClientKey;
    bool brokerConsented() const noexcept { return consented; }
private:
    bool consented{};
    friend class nks::broker::Consent;
};

Context actionContext();
bool priorityAllowed(std::uint64_t value) noexcept;
void applyAction(const Context& context, Command command, std::uint64_t argument, std::uint32_t group, Result& result);
void applyHeldAction(const Context& context, Command command, std::uint64_t argument, std::uint32_t group, HANDLE process, Result& result);
void closeHandle(const Context& context, const HandleSpec& handle, Result& result);
void closeHeldHandle(const Context& context, const HandleSpec& handle, HANDLE process, Result& result);
// Final step of closeHeldHandle after every check: closes the value and proves the pinned object left that slot.
void closeVerifiedHandle(const HandleSpec& handle, HANDLE process, HANDLE pinned, Result& result);

// One row of the system TCP table over IPv4, in the units of Connection.
struct ConnectionEntry {
    Connection connection;
    DWORD state{}, owner{};
};
enum class ConnectionMatch { missing, otherOwner, notEstablished, established };
// Reads the TCP table over IPv4 with the owning PIDs; returns zero or the Windows error.
DWORD readConnections(std::vector<ConnectionEntry>& table);
// Tells whether the table lists the connection as an established one of that owner.
ConnectionMatch matchConnection(std::span<const ConnectionEntry> table, const Connection& connection, DWORD owner) noexcept;
// Final step of closeConnection after every process check: rereads the table, asks Windows to drop the connection of
// that owner and proves that it left the table. A refusal by Windows is reported with its error, never as applied.
// The proof is at most ten reads of the table 20 ms apart; a connection still listed after them is reported as
// unverified, and a caller whose own time limit ends first reports the result as unknown.
void closeOwnedConnection(const Connection& connection, DWORD owner, Result& result);
// "192.0.2.1:50000 → 198.51.100.7:443", local end first.
std::wstring connectionText(const Connection& connection);
}
