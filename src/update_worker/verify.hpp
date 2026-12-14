#pragma once
#include "core/update_image.hpp"

/// `nks-update-worker --verify-installer <file>` runs what the worker runs on a setup before it starts one: the file
/// is a plain file held on a local fixed drive, its Authenticode signature verifies for the pinned publisher key, and
/// its version resource names the setup of this product with a full version. It needs no plan and no cache, writes
/// nothing and starts nothing.
///
/// The time limit is the worker's own: 120 seconds after start the process ends with exit code 1460 (ERROR_TIMEOUT).
/// The tick clock keeps counting while the computer sleeps, so a sleep or a suspended process that outlasts the limit
/// ends in that code and never in an accepted line. A caller with a shorter limit of its own only loses the answer.
namespace nks::update {
/// The exit code of the switch; 2 is left to a wrong command line.
enum class Verdict : int {
    accepted = 0,       ///< The worker would start this setup.
    failed = 3,         ///< The check could not finish: the file could not be read or changed meanwhile.
    unpinned = 10,      ///< This build carries no publisher key, so it accepts no setup.
    inaccessible = 11,  ///< Missing, a directory or a link, or not held on a local fixed drive.
    signature = 12,     ///< No Authenticode signature, or one that does not verify on this machine.
    publisher = 13,     ///< A valid signature of another key than the pinned one.
    role = 14,          ///< Not a setup of this product, or its version cannot be read.
    size = 15           ///< Signed, but empty or above the package size limit.
};
struct InstallerCheck {
    Verdict verdict{Verdict::failed};
    DWORD windows{};
    std::wstring version;
    Hash hash{};
    std::uint64_t size{};
};
Verdict classify(const Error& error) noexcept;
InstallerCheck verifyInstaller(const std::wstring& path) noexcept;
/// One ASCII line without a line break: `ACCEPTED version=<x.y.z+revision> sha256=<hex> size=<bytes>` or
/// `REFUSED class=<name> code=<exit code> error=0x<Windows error>`.
std::string describe(const InstallerCheck& check);
}
