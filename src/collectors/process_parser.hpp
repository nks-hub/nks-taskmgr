#pragma once

#include "core/process.hpp"
#include "process_identity.hpp"
#include <cstddef>
#include <span>

namespace nks {

/// The first Windows build whose process list carries the extension block in every entry (Windows 11 24H2).
constexpr std::uint32_t processExtensionBuild = 26100;

/// windowsBuild is the build number of the system that produced the buffer; the extension block is read only from
/// processExtensionBuild on and only where an entry has room for all of it, otherwise the extension stays unavailable.
std::vector<ProcessRecord> parseProcesses(std::span<const std::byte> buffer, BootIdentifier boot, std::uint32_t windowsBuild = 0);
/// The layout of the extension block is undocumented, so a collector trusts it only when the entry of a process it knows
/// carries the sequence number that the kernel reports for that process itself.
bool processExtensionTrusted(std::span<const ProcessRecord> processes, std::uint32_t pid, std::uint64_t sequenceNumber) noexcept;
/// Marks the extension of every process unavailable.
void discardProcessExtensions(std::span<ProcessRecord> processes) noexcept;
std::vector<BasicProcessIdentity> parseBasicProcesses(std::span<const std::byte> buffer);
// Unmatched rows keep a missing generation; invalid input leaves every row unchanged.
bool applySequenceIdentities(std::vector<ProcessRecord>& processes,
    std::span<const BasicProcessIdentity> before, std::span<const BasicProcessIdentity> after);

}
