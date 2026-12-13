#include <phnt_windows.h>
#include <phnt.h>
#include "collectors/etw_collector.hpp"
#include "collectors/process_parser.hpp"
#include "collectors/process_query.h"
#include "collectors/processor_query.hpp"
#include "core/process_sampler.hpp"

#include <algorithm>
#include <array>
#include <cmath>
#include <cstring>
#include <functional>
#include <iostream>
#include <stdexcept>

namespace {

void require(bool value, const char* text) { if (!value) throw std::runtime_error(text); }

struct NativeEntry {
    std::vector<std::byte> bytes;
    NativeEntry() : bytes(offsetof(SYSTEM_PROCESS_INFORMATION, Threads) + 128) { }
    void set(const std::function<void(SYSTEM_PROCESS_INFORMATION&)>& change, std::size_t offset = 0) {
        SYSTEM_PROCESS_INFORMATION raw{};
        std::memcpy(&raw, bytes.data() + offset, offsetof(SYSTEM_PROCESS_INFORMATION, Threads));
        change(raw);
        std::memcpy(bytes.data() + offset, &raw, offsetof(SYSTEM_PROCESS_INFORMATION, Threads));
    }
    void named(const wchar_t* name, std::size_t textOffset = offsetof(SYSTEM_PROCESS_INFORMATION, Threads),
        std::size_t entryOffset = 0) {
        const auto length = std::wcslen(name) * sizeof(wchar_t);
        auto* text = bytes.data() + textOffset;
        require(length <= bytes.size() - textOffset, "Test process name exceeds test buffer");
        std::memcpy(text, name, length);
        set([&](auto& raw) { raw.ImageName.Buffer = reinterpret_cast<PWSTR>(text); raw.ImageName.Length = static_cast<USHORT>(length); raw.ImageName.MaximumLength = static_cast<USHORT>(length); }, entryOffset);
    }
};

void rejected(const std::function<void(NativeEntry&)>& corrupt) {
    NativeEntry entry;
    corrupt(entry);
    try { (void)nks::parseProcesses(entry.bytes, {5, 6}); }
    catch (const std::runtime_error&) { return; }
    throw std::runtime_error("Malformed kernel buffer was accepted");
}

nks::ProcessSnapshot sample(std::int64_t seconds = 1) {
    nks::ProcessSnapshot value;
    value.measuredAt = std::chrono::steady_clock::time_point(std::chrono::seconds(seconds));
    value.logicalProcessors = 4;
    nks::ProcessRecord process;
    process.identity = {{100, 200}, 42, nks::GenerationKind::creationTime, 500};
    value.processes.push_back(process);
    return value;
}

constexpr std::size_t fixedBytes = offsetof(SYSTEM_PROCESS_INFORMATION, Threads);
constexpr std::size_t blockBytes = sizeof(SYSTEM_PROCESS_INFORMATION_EXTENSION);

/// One fabricated entry of the process list. gap is the distance from the end of the thread records to the name, or to
/// the end of the entry when there is no name; as much of the extension block as fits into the gap is written there.
struct ListedProcess {
    std::uintptr_t pid;
    std::uint64_t seed;
    std::size_t gap;
    const wchar_t* name;
    ULONG threads{};
};

std::vector<std::byte> processList(std::initializer_list<ListedProcess> entries) {
    std::vector<std::size_t> sizes;
    std::size_t total = 0;
    for (const auto& entry : entries) {
        auto size = fixedBytes + entry.threads * sizeof(SYSTEM_THREAD_INFORMATION) + entry.gap
            + (entry.name ? std::wcslen(entry.name) * sizeof(wchar_t) : 0);
        // Every entry but the last starts the next one on a pointer boundary; the last ends with the buffer.
        if (sizes.size() + 1 < entries.size()) size = (size + 7) & ~std::size_t{7};
        sizes.push_back(size); total += size;
    }
    std::vector<std::byte> bytes(total);
    std::size_t offset = 0, index = 0;
    for (const auto& entry : entries) {
        const auto threadsEnd = offset + fixedBytes + entry.threads * sizeof(SYSTEM_THREAD_INFORMATION);
        SYSTEM_PROCESS_INFORMATION_EXTENSION block;
        // Fields the parser must not pick up hold a pattern that no expected value matches.
        std::memset(&block, 0xa5, sizeof(block));
        block.DiskCounters.BytesRead = entry.seed + 1; block.DiskCounters.BytesWritten = entry.seed + 2;
        block.ContextSwitches = entry.seed + 3; block.EnergyValues.NetworkTxRxBytes = entry.seed + 4;
        block.ProcessSequenceNumber = entry.seed + 5;
        std::memcpy(bytes.data() + threadsEnd, &block, (std::min)(entry.gap, blockBytes));
        SYSTEM_PROCESS_INFORMATION raw{};
        raw.NextEntryOffset = index + 1 < entries.size() ? static_cast<ULONG>(sizes[index]) : 0;
        raw.NumberOfThreads = entry.threads; raw.UniqueProcessId = reinterpret_cast<HANDLE>(entry.pid);
        raw.CreateTime.QuadPart = 1000 + static_cast<LONGLONG>(entry.pid);
        if (entry.name) {
            const auto length = std::wcslen(entry.name) * sizeof(wchar_t);
            auto* text = bytes.data() + threadsEnd + entry.gap;
            std::memcpy(text, entry.name, length);
            raw.ImageName.Buffer = reinterpret_cast<PWSTR>(text);
            raw.ImageName.Length = raw.ImageName.MaximumLength = static_cast<USHORT>(length);
        }
        std::memcpy(bytes.data() + offset, &raw, fixedBytes);
        offset += sizes[index++];
    }
    return bytes;
}

bool extensionRead(const nks::ProcessRecord& process, std::uint64_t seed) {
    return process.extension == nks::ProcessExtension{seed + 1, seed + 2, seed + 3, seed + 4, seed + 5, nks::SampleState::valid};
}

bool extensionAbsent(const nks::ProcessRecord& process) { return process.extension == nks::ProcessExtension{}; }

nks::ProcessSnapshot extended(std::int64_t seconds, std::uint64_t read, std::uint64_t written, std::uint64_t switches, std::uint64_t network) {
    auto value = sample(seconds);
    value.processes[0].extension = {read, written, switches, network, 77, nks::SampleState::valid};
    return value;
}

std::array<const nks::Metric<double>*, 4> extensionRates(const nks::ProcessRecord& process) {
    return {&process.diskReadBytesPerSecond, &process.diskWriteBytesPerSecond, &process.networkBytesPerSecond, &process.contextSwitchesPerSecond};
}

bool extensionRatesAre(const nks::ProcessRecord& process, nks::SampleState state) {
    const auto rates = extensionRates(process);
    return std::all_of(rates.begin(), rates.end(), [state](const auto* rate) {
        return rate->state == state && rate->value == 0 && rate->source == nks::MetricSource::processExtension;
    });
}

ULONG queryCalls{};
enum class QueryCase { success, grow, enormous, endless, invalidReturn } queryCase{};
LONG NTAPI fakeQuery(ULONG informationClass, void*, ULONG capacity, ULONG* used) {
    require(informationClass == SystemProcessInformation, "Wrong query information class");
    ++queryCalls;
    if (queryCase == QueryCase::enormous) { *used = NKS_PROCESS_BUFFER_LIMIT + 1; return STATUS_INFO_LENGTH_MISMATCH; }
    if (queryCase == QueryCase::endless || (queryCase == QueryCase::grow && queryCalls == 1)) {
        *used = capacity + 4096; return STATUS_INFO_LENGTH_MISMATCH;
    }
    *used = queryCase == QueryCase::invalidReturn ? capacity + 1 : 128;
    return STATUS_SUCCESS;
}

void queryTest(QueryCase mode, LONG expected, ULONG expectedCalls) {
    void* buffer = nullptr;
    ULONG capacity = 0, used = 0;
    queryCalls = 0; queryCase = mode;
    const auto result = NksQueryProcessBuffer(fakeQuery, &buffer, &capacity, &used);
    NksFreeProcessBuffer(buffer);
    require(result == expected, "Unexpected bounded-query result");
    require(queryCalls == expectedCalls, "Unexpected number of query retries");
    require(expected != STATUS_SUCCESS || used == 128, "Query did not expose the valid byte length");
}

bool failSecondGroup{};
LONG NTAPI fakeGroup(USHORT group, void* output, ULONG capacity, ULONG* used) {
    if (group == 1 && failSecondGroup) return STATUS_ACCESS_DENIED;
    auto* entry = static_cast<SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION*>(output);
    const auto count = capacity / sizeof(*entry);
    for (std::size_t i = 0; i < count; ++i) {
        entry[i] = {};
        entry[i].KernelTime.QuadPart = 30;
        entry[i].UserTime.QuadPart = 20;
        entry[i].IdleTime.QuadPart = 10;
    }
    *used = capacity;
    return STATUS_SUCCESS;
}

}

int main() {
    const std::pair<const char*, std::function<void()>> cases[] = {
        {"ETW session name carries its owner and rejects other names", [] {
            const auto name = nks::etwSessionName(4294967295u, 0x01dc1234abcd5678ull, L"0a1b2c3d-0000-0000-0000-000000000000");
            std::uint32_t pid{}; std::uint64_t created{};
            require(nks::etwSessionOwner(name, pid, created) && pid == 4294967295u && created == 0x01dc1234abcd5678ull, "Session owner did not round-trip");
            require(!nks::etwSessionOwner(L"NksTaskMgr-Processes-0a1b2c3d-0000-0000-0000-000000000000", pid, created), "Older name without an owner was accepted");
            require(!nks::etwSessionOwner(L"NksTaskMgr-Processes-p4294967296-01dc1234abcd5678-x", pid, created), "PID overflow was accepted");
            require(!nks::etwSessionOwner(L"NksTaskMgr-Processes-p12-01dc1234abcd567-x", pid, created), "Short creation time was accepted");
            require(!nks::etwSessionOwner(L"NksTaskMgr-Processes-p12-01dc1234abcd5678", pid, created), "Name without its unique part was accepted");
            require(!nks::etwSessionOwner(L"Other-Processes-p12-01dc1234abcd5678-x", pid, created), "A foreign session was accepted");
        }},
        {"valid process name, creation time and independent memory fields", [] {
            NativeEntry entry;
            entry.named(L"example.exe");
            entry.set([](auto& raw) { raw.UniqueProcessId = reinterpret_cast<HANDLE>(42); raw.CreateTime.QuadPart = 123;
                raw.WorkingSetSize = 4096; raw.PrivatePageCount = 8192; raw.SessionId = 3; });
            const auto records = nks::parseProcesses(entry.bytes, {99, 199});
            require(records.size() == 1 && records[0].name == L"example.exe", "Name or entry count is wrong");
            require(records[0].identity == nks::ProcessIdentity{{99, 199}, 42, nks::GenerationKind::creationTime, 123}, "Wrong process identity");
            require(records[0].counters.workingSetBytes == 4096 && records[0].counters.privateBytes == 8192, "Working set and private memory were confused");
            require(records[0].sessionId == 3, "Session identifier was lost");
        }},
        {"suspended only when every thread waits suspended", [] {
            auto parse = [](
std::initializer_list<std::pair<KTHREAD_STATE, KWAIT_REASON>> states, std::uintptr_t pid = 42) {
                const std::size_t threads = offsetof(SYSTEM_PROCESS_INFORMATION, Threads);
                NativeEntry entry;
                entry.bytes.resize(threads + states.size() * sizeof(SYSTEM_THREAD_INFORMATION) + 64);
                std::size_t index = 0;
                for (const auto& [state, reason] : states) {
                    SYSTEM_THREAD_INFORMATION thread{}; thread.ThreadState = state; thread.WaitReason = reason;
                    std::memcpy(entry.bytes.data() + threads + index++ * sizeof(thread), &thread, sizeof(thread));
                }
                entry.named(L"s.exe", threads + states.size() * sizeof(SYSTEM_THREAD_INFORMATION));
                entry.set([&](auto& raw) { raw.UniqueProcessId = reinterpret_cast<HANDLE>(pid); raw.NumberOfThreads = static_cast<ULONG>(states.size()); });
                return nks::parseProcesses(entry.bytes, {}).front().counters.flags;
            };
            require(parse({{Waiting, Suspended}, {Waiting, Suspended}}) == nks::processSuspended, "A fully suspended process was not marked");
            require(parse({{Waiting, Suspended}, {Running, Executive}}) == 0, "A running thread did not clear the suspended mark");
            require(parse({{Waiting, UserRequest}}) == 0, "An ordinary wait was taken for a suspension");
            require(parse({}) == 0, "A process without threads was marked suspended");
            require(parse({{Waiting, Suspended}}, 0) == 0, "The idle process (pid 0) was marked suspended");
        }},
        {"truncated fixed header", [] { try { (void)nks::parseProcesses({}, {}); } catch (const std::runtime_error&) { return; } throw std::runtime_error("Empty buffer accepted"); }},
        {"next offset inside header", [] { rejected([](auto& e) { e.set([](auto& r) { r.NextEntryOffset = 8; }); }); }},
        {"next offset outside buffer", [] { rejected([](auto& e) { e.set([](auto& r) { r.NextEntryOffset = 0xfffffff8; }); }); }},
        {"thread count exceeds entry", [] { rejected([](auto& e) { e.set([](auto& r) { r.NumberOfThreads = 0xffffffff; }); }); }},
        {"odd UTF-16 byte length", [] { rejected([](auto& e) { e.set([](auto& r) { r.ImageName.Length = 1; r.ImageName.MaximumLength = 2; }); }); }},
        {"name pointer outside allocation", [] { rejected([](auto& e) { e.set([](auto& r) { r.ImageName.Buffer = reinterpret_cast<PWSTR>(1); r.ImageName.Length = r.ImageName.MaximumLength = 4; }); }); }},
        {"name pointer inside fixed header", [] { rejected([](auto& e) { e.set([&](auto& r) { r.ImageName.Buffer = reinterpret_cast<PWSTR>(e.bytes.data() + offsetof(SYSTEM_PROCESS_INFORMATION, BasePriority)); r.ImageName.Length = r.ImageName.MaximumLength = 4; }); }); }},
        {"name pointer inside thread array", [] { rejected([](auto& e) { e.named(L"thread.exe"); e.set([](auto& r) { r.NumberOfThreads = 1; }); }); }},
        {"name begins before thread array ends", [] { rejected([](auto& e) { e.named(L"overlap.exe", offsetof(SYSTEM_PROCESS_INFORMATION, Threads) + sizeof(SYSTEM_THREAD_INFORMATION) - sizeof(wchar_t)); e.set([](auto& r) { r.NumberOfThreads = 1; }); }); }},
        {"name belongs to following process entry", [] { rejected([](auto& e) {
            const auto size = e.bytes.size();
            e.bytes.resize(size * 2);
            e.named(L"next.exe", size + offsetof(SYSTEM_PROCESS_INFORMATION, Threads));
            e.set([size](auto& r) { r.NextEntryOffset = static_cast<ULONG>(size); });
        }); }},
        {"name belongs to preceding process entry", [] { rejected([](auto& e) {
            const auto size = e.bytes.size();
            e.bytes.resize(size * 2);
            e.named(L"previous.exe");
            e.named(L"previous.exe", offsetof(SYSTEM_PROCESS_INFORMATION, Threads), size);
            e.set([size](auto& r) { r.NextEntryOffset = static_cast<ULONG>(size); });
        }); }},
        {"name extends into following process entry", [] { rejected([](auto& e) {
            const auto size = e.bytes.size();
            e.bytes.resize(size * 2);
            e.set([&](auto& r) { r.NextEntryOffset = static_cast<ULONG>(size); r.ImageName.Buffer = reinterpret_cast<PWSTR>(e.bytes.data() + size - sizeof(wchar_t)); r.ImageName.Length = r.ImageName.MaximumLength = 4; });
        }); }},
        {"name extends beyond final process entry", [] { rejected([](auto& e) {
            e.set([&](auto& r) { r.ImageName.Buffer = reinterpret_cast<PWSTR>(e.bytes.data() + e.bytes.size() - sizeof(wchar_t)); r.ImageName.Length = r.ImageName.MaximumLength = 4; });
        }); }},
        {"small entries cannot repeatedly copy a shared maximum-length name", [] { rejected([](auto& e) {
            constexpr auto fixed = offsetof(SYSTEM_PROCESS_INFORMATION, Threads);
            constexpr std::size_t count = 128;
            e.bytes.resize(count * fixed + 65534);
            const std::wstring name(32767, L'x');
            e.named(name.c_str(), count * fixed);
            for (std::size_t i = 0; i < count; ++i)
                e.set([&](auto& r) { r.NextEntryOffset = i + 1 < count ? static_cast<ULONG>(fixed) : 0;
                    r.ImageName.Buffer = reinterpret_cast<PWSTR>(e.bytes.data() + count * fixed);
                    r.ImageName.Length = r.ImageName.MaximumLength = 65534; }, i * fixed);
        }); }},
        {"name fits exactly after threads at final entry boundary", [] {
            NativeEntry e;
            const auto text = offsetof(SYSTEM_PROCESS_INFORMATION, Threads) + sizeof(SYSTEM_THREAD_INFORMATION);
            e.bytes.resize(text + 4 * sizeof(wchar_t));
            e.named(L"last", text);
            e.set([](auto& r) { r.NumberOfThreads = 1; });
            require(nks::parseProcesses(e.bytes, {}).front().name == L"last", "Exact-boundary process name was rejected");
        }},
        {"distinct process names fit exactly before next entry", [] {
            NativeEntry e;
            const auto size = e.bytes.size();
            e.bytes.resize(size * 2);
            e.named(L"first123", size - 8 * sizeof(wchar_t));
            e.named(L"second", size * 2 - 6 * sizeof(wchar_t), size);
            e.set([size](auto& r) { r.NextEntryOffset = static_cast<ULONG>(size); });
            const auto rows = nks::parseProcesses(e.bytes, {});
            require(rows.size() == 2 && rows[0].name == L"first123" && rows[1].name == L"second", "Valid adjacent process names changed");
        }},
        {"empty name does not require a buffer pointer", [] {
            NativeEntry e;
            e.set([](auto& r) { r.ImageName.Buffer = reinterpret_cast<PWSTR>(1); r.ImageName.MaximumLength = 65535; });
            require(nks::parseProcesses(e.bytes, {}).front().name == L"System Idle Process", "Empty process name lost its fallback");
        }},
        {"unused name capacity does not limit readable name bytes", [] {
            NativeEntry e;
            e.named(L"capacity.exe");
            e.set([](auto& r) { r.ImageName.MaximumLength = 65535; });
            require(nks::parseProcesses(e.bytes, {}).front().name == L"capacity.exe", "Unused name capacity changed parsing");
        }},
        {"negative CPU counter", [] { rejected([](auto& e) { e.set([](auto& r) { r.KernelTime.QuadPart = -1; }); }); }},
        {"missing creation time is explicit", [] { NativeEntry e; const auto rows = nks::parseProcesses(e.bytes, {1, 2}); require(rows[0].identity.generationKind == nks::GenerationKind::missing, "Missing identity was treated as known"); }},
        {"maximum even UNICODE_STRING length", [] { NativeEntry e; e.bytes.resize(offsetof(SYSTEM_PROCESS_INFORMATION, Threads) + 65534); const std::wstring name(32767, L'x'); e.named(name.c_str()); const auto rows = nks::parseProcesses(e.bytes, {1, 2}); require(rows[0].name == name, "Maximum-length name was truncated"); }},
        {"process chain requires final zero offset", [] { rejected([](auto& e) { const auto size = static_cast<ULONG>(e.bytes.size()); e.set([size](auto& raw) { raw.NextEntryOffset = size; }); }); }},
        {"extension block of the 24H2 layout is read between the threads and the name", [] {
            // The second entry carries variable data (a SID or a package name) between the block and its name.
            const auto bytes = processList({{4, 100, blockBytes, L"System", 3}, {42, 200, blockBytes + 44, L"packaged.exe", 1}, {43, 300, blockBytes, L"last.exe"}});
            const auto rows = nks::parseProcesses(bytes, {1, 2}, nks::processExtensionBuild);
            require(rows.size() == 3 && rows[0].name == L"System" && rows[1].name == L"packaged.exe" && rows[2].name == L"last.exe"
                && rows[1].identity.pid == 42 && rows[1].counters.threads == 1, "The extension block shifted the ordinary process fields");
            require(extensionRead(rows[0], 100) && extensionRead(rows[1], 200) && extensionRead(rows[2], 300),
                "Storage, context switch, network or sequence values were not read from the block");
            require(extensionRead(nks::parseProcesses(bytes, {1, 2}, 30000)[1], 200), "A later build lost the extension block");
        }},
        {"name right after the threads leaves the extension unavailable", [] {
            const auto bytes = processList({{42, 100, 0, L"old.exe", 2}, {43, 200, 0, L"last.exe"}});
            for (const std::uint32_t build : {nks::processExtensionBuild, 30000u}) {
                const auto rows = nks::parseProcesses(bytes, {1, 2}, build);
                require(rows.size() == 2 && rows[0].name == L"old.exe" && rows[1].name == L"last.exe", "The old layout was not parsed");
                require(extensionAbsent(rows[0]) && extensionAbsent(rows[1]), "The old layout produced extension values");
            }
        }},
        {"gap one byte short of the block is not read", [] {
            const auto bytes = processList({{42, 100, blockBytes - 1, L"short.exe", 1}, {43, 200, blockBytes, L"last.exe"}});
            const auto rows = nks::parseProcesses(bytes, {1, 2}, nks::processExtensionBuild);
            require(rows.size() == 2 && rows[0].name == L"short.exe" && extensionAbsent(rows[0]), "A truncated block was read as a whole one");
            require(extensionRead(rows[1], 200), "A short neighbour hid a whole block");
        }},
        {"extension block is ignored below build 26100", [] {
            const auto bytes = processList({{42, 100, blockBytes, L"new.exe", 1}});
            for (const std::uint32_t build : {0u, 22621u, nks::processExtensionBuild - 1})
                require(extensionAbsent(nks::parseProcesses(bytes, {1, 2}, build).front()), "An older build was trusted to carry the block");
            require(extensionAbsent(nks::parseProcesses(bytes, {1, 2}).front()), "The block was read without a build number");
            require(extensionRead(nks::parseProcesses(bytes, {1, 2}, nks::processExtensionBuild).front(), 100), "Build 26100 did not read the block");
        }},
        {"entry without a name measures the gap to the end of the entry", [] {
            const auto whole = nks::parseProcesses(processList({{0, 100, blockBytes, nullptr, 2}, {42, 200, blockBytes, L"next.exe"}}), {1, 2}, nks::processExtensionBuild);
            require(whole.size() == 2 && whole[0].name == L"System Idle Process" && extensionRead(whole[0], 100) && extensionRead(whole[1], 200),
                "A nameless entry lost its extension block");
            // Eight bytes less end the entry inside the block; the following entry must not lend its bytes.
            const auto cut = nks::parseProcesses(processList({{0, 100, blockBytes - 8, nullptr, 2}, {42, 200, blockBytes, L"next.exe"}}), {1, 2}, nks::processExtensionBuild);
            require(cut.size() == 2 && extensionAbsent(cut[0]) && extensionRead(cut[1], 200), "A block was read across the end of its entry");
        }},
        {"last entry with a zero next offset ends with the buffer", [] {
            const auto exact = nks::parseProcesses(processList({{42, 100, blockBytes, L"first.exe", 1}, {0, 200, blockBytes, nullptr, 1}}), {1, 2}, nks::processExtensionBuild);
            require(exact.size() == 2 && extensionRead(exact[0], 100) && extensionRead(exact[1], 200), "A block ending exactly with the buffer was not read");
            const auto shorter = nks::parseProcesses(processList({{42, 100, blockBytes, L"first.exe", 1}, {0, 200, blockBytes - 1, nullptr, 1}}), {1, 2}, nks::processExtensionBuild);
            require(shorter.size() == 2 && extensionRead(shorter[0], 100) && extensionAbsent(shorter[1]), "A block was read past the end of the buffer");
            const auto longer = nks::parseProcesses(processList({{0, 300, blockBytes + 60, nullptr}}), {1, 2}, nks::processExtensionBuild);
            require(longer.size() == 1 && extensionRead(longer[0], 300), "Data after the block of the last entry hid the block");
        }},
        {"name that would leave room for the block only beyond its entry is rejected", [] {
            auto bytes = processList({{42, 100, 0, nullptr, 1}, {43, 200, blockBytes, L"next.exe"}});
            const auto firstSize = fixedBytes + sizeof(SYSTEM_THREAD_INFORMATION);
            SYSTEM_PROCESS_INFORMATION raw{};
            std::memcpy(&raw, bytes.data(), fixedBytes);
            require(raw.NextEntryOffset == firstSize && bytes.size() > firstSize + blockBytes + 4, "The fixture does not place the name in the next entry");
            raw.ImageName.Buffer = reinterpret_cast<PWSTR>(bytes.data() + firstSize + blockBytes);
            raw.ImageName.Length = raw.ImageName.MaximumLength = 4;
            std::memcpy(bytes.data(), &raw, fixedBytes);
            try { (void)nks::parseProcesses(bytes, {1, 2}, nks::processExtensionBuild); }
            catch (const std::runtime_error&) { return; }
            throw std::runtime_error("A block running into the following entry was accepted");
        }},
        {"extension is trusted only when the own entry reports the kernel's sequence number", [] {
            const auto bytes = processList({{4, 100, blockBytes, L"System", 1}, {42, 200, blockBytes, L"self.exe", 1}, {43, 300, blockBytes, L"last.exe"}});
            auto rows = nks::parseProcesses(bytes, {1, 2}, nks::processExtensionBuild);
            require(nks::processExtensionTrusted(rows, 42, 205), "The matching sequence number of the own process was not trusted");
            require(!nks::processExtensionTrusted(rows, 42, 206) && !nks::processExtensionTrusted(rows, 42, 105),
                "A sequence number that differs from the kernel's was trusted");
            require(!nks::processExtensionTrusted(rows, 44, 205), "A list without the own process was trusted");
            require(!nks::processExtensionTrusted(rows, 42, 0), "A failed sequence number query was trusted");
            const auto old = nks::parseProcesses(processList({{42, 200, 0, L"self.exe", 1}}), {1, 2}, nks::processExtensionBuild);
            require(!nks::processExtensionTrusted(old, 42, 205) && !nks::processExtensionTrusted(old, 42, 0), "An own entry without the block was trusted");
            nks::discardProcessExtensions(rows);
            require(std::all_of(rows.begin(), rows.end(), extensionAbsent) && rows[1].name == L"self.exe" && rows[1].identity.pid == 42,
                "A rejected block left values behind or damaged the process list");
        }},
        {"extension rates start as first and use the actual interval", [] {
            nks::ProcessSampler sampler;
            auto first = extended(1, 1000, 2000, 30, 400); sampler.apply(first);
            require(extensionRatesAre(first.processes[0], nks::SampleState::first), "A single snapshot produced an extension rate");
            auto second = extended(3, 1000 + 8192, 2000 + 4096, 30 + 500, 400 + 2048); sampler.apply(second);
            const auto& row = second.processes[0];
            for (const auto* rate : extensionRates(row))
                require(rate->valid() && rate->source == nks::MetricSource::processExtension, "An extension rate was not measured from two snapshots");
            require(row.diskReadBytesPerSecond.value == 4096 && row.diskWriteBytesPerSecond.value == 2048
                && row.contextSwitchesPerSecond.value == 250 && row.networkBytesPerSecond.value == 1024, "An extension rate ignored the real interval");
            auto idle = second; idle.measuredAt += std::chrono::seconds(1); sampler.apply(idle);
            require(extensionRatesAre(idle.processes[0], nks::SampleState::valid), "Unchanged extension counters were not a measured zero");
        }},
        {"missing extension never becomes a rate", [] {
            nks::ProcessSampler sampler;
            auto first = sample(); sampler.apply(first);
            auto second = sample(2); sampler.apply(second);
            require(extensionRatesAre(first.processes[0], nks::SampleState::unavailable) && extensionRatesAre(second.processes[0], nks::SampleState::unavailable)
                && second.processes[0].readIoBytesPerSecond.valid(), "A process without the block reported an extension rate");
            // A block that appears has no earlier counter; one that disappears takes its rates with it.
            auto appeared = extended(3, 5000, 5000, 5000, 5000); sampler.apply(appeared);
            require(extensionRatesAre(appeared.processes[0], nks::SampleState::first), "The first block was subtracted from nothing");
            auto measured = extended(4, 6024, 5000, 5000, 5000); sampler.apply(measured);
            require(measured.processes[0].diskReadBytesPerSecond.valid() && measured.processes[0].diskReadBytesPerSecond.value == 1024,
                "The second block did not use the first as its baseline");
            auto lost = sample(5); sampler.apply(lost);
            require(extensionRatesAre(lost.processes[0], nks::SampleState::unavailable), "A lost block kept a rate");
        }},
        {"extension counter going backwards is a gap for its own rate only", [] {
            for (std::size_t field = 0; field < 4; ++field) {
                nks::ProcessSampler sampler;
                auto before = extended(1, 5000, 5000, 5000, 5000); sampler.apply(before);
                auto after = extended(2, 6000, 6000, 6000, 6000);
                auto& extension = after.processes[0].extension;
                (field == 0 ? extension.diskReadBytes : field == 1 ? extension.diskWriteBytes : field == 2 ? extension.networkBytes : extension.contextSwitches) = 1;
                sampler.apply(after);
                const auto rates = extensionRates(after.processes[0]);
                for (std::size_t i = 0; i < rates.size(); ++i)
                    require(i == field ? rates[i]->state == nks::SampleState::gap && rates[i]->value == 0 : rates[i]->valid() && rates[i]->value == 1000,
                        "A counter that went backwards produced a rate or spoiled its neighbours");
                auto next = extended(3, 7000, 7000, 7000, 7000); next.processes[0].extension = after.processes[0].extension;
                sampler.apply(next);
                require(extensionRatesAre(next.processes[0], nks::SampleState::valid), "The lower counter did not become the next baseline");
            }
        }},
        {"extension rates follow process identity and interval gaps", [] {
            nks::ProcessSampler reuse;
            auto before = extended(1, 5000, 5000, 5000, 5000); reuse.apply(before);
            auto reused = extended(2, 9000, 9000, 9000, 9000); reused.processes[0].identity.generation++; reuse.apply(reused);
            require(extensionRatesAre(reused.processes[0], nks::SampleState::first), "A new process generation inherited extension counters");
            nks::ProcessSampler suspend;
            auto asleep = extended(1, 5000, 5000, 5000, 5000); suspend.apply(asleep);
            auto awake = extended(100, 9000, 9000, 9000, 9000); suspend.apply(awake);
            require(extensionRatesAre(awake.processes[0], nks::SampleState::gap), "An interval over 30 s produced extension rates");
            auto resumed = extended(101, 10000, 9000, 9000, 9000); suspend.apply(resumed);
            require(resumed.processes[0].diskReadBytesPerSecond.valid() && resumed.processes[0].diskReadBytesPerSecond.value == 1000,
                "The sample after a gap did not become the baseline");
        }},
        {"network rate waits for a window of at least 900 ms and is held in between", [] {
            const auto at = [](int milliseconds, std::uint64_t network) {
                auto value = extended(1, 0, static_cast<std::uint64_t>(milliseconds), 0, network);
                value.measuredAt += std::chrono::milliseconds(milliseconds);
                return value;
            };
            const auto network = [](const nks::ProcessSnapshot& value) { return value.processes[0].networkBytesPerSecond; };
            nks::ProcessSampler sampler;
            auto frame = at(0, 1000); sampler.apply(frame);
            // The counter moves in one step, as Windows updates it; quarter-second frames must not show the step as a burst.
            for (const auto& [milliseconds, bytes] : {std::pair{250, 1000ull}, std::pair{500, 9000ull}, std::pair{750, 9000ull}}) {
                frame = at(milliseconds, bytes); sampler.apply(frame);
                require(network(frame).state == nks::SampleState::first && network(frame).value == 0, "A network rate appeared before its window closed");
                require(frame.processes[0].diskWriteBytesPerSecond.valid() && frame.processes[0].diskWriteBytesPerSecond.value == 1000,
                    "The network window delayed a rate of another counter");
            }
            frame = at(1000, 9000); sampler.apply(frame);
            require(network(frame).valid() && network(frame).value == 8000 && network(frame).source == nks::MetricSource::processExtension,
                "The network rate did not cover its whole window");
            for (const auto& [milliseconds, bytes] : {std::pair{1250, 9000ull}, std::pair{1500, 13000ull}, std::pair{1750, 13000ull}}) {
                frame = at(milliseconds, bytes); sampler.apply(frame);
                require(network(frame).valid() && network(frame).value == 8000, "The network rate was not held until the next window closed");
            }
            frame = at(2000, 13000); sampler.apply(frame);
            require(network(frame).valid() && network(frame).value == 4000, "The second network window reused the first baseline");
            frame = at(3000, 12000); sampler.apply(frame);
            require(network(frame).state == nks::SampleState::gap && network(frame).value == 0, "A network counter that went backwards produced a rate");
            frame = at(3500, 12500); sampler.apply(frame);
            require(network(frame).state == nks::SampleState::gap, "A gap was not held until the next window closed");
            frame = at(4000, 13000); sampler.apply(frame);
            require(network(frame).valid() && network(frame).value == 1000, "The lower network counter did not start the next window");

            nks::ProcessSampler edge;
            frame = at(0, 0); edge.apply(frame);
            frame = at(899, 900); edge.apply(frame);
            require(network(frame).state == nks::SampleState::first, "A window shorter than 900 ms was closed");
            frame = at(900, 900); edge.apply(frame);
            require(network(frame).valid() && std::abs(network(frame).value - 1000) < .001, "A window of exactly 900 ms stayed open");
        }},
        {"query retains successful buffer", [] { queryTest(QueryCase::success, STATUS_SUCCESS, 1); }},
        {"query grows after mismatch", [] { queryTest(QueryCase::grow, STATUS_SUCCESS, 2); }},
        {"query rejects excessive allocation", [] { queryTest(QueryCase::enormous, STATUS_INSUFFICIENT_RESOURCES, 1); }},
        {"query limits changing process lists", [] { queryTest(QueryCase::endless, STATUS_RETRY, NKS_PROCESS_QUERY_ATTEMPTS); }},
        {"query rejects returned length outside allocation", [] { queryTest(QueryCase::invalidReturn, STATUS_DATA_ERROR, 1); }},
        {"first CPU sample is not a valid zero", [] { nks::ProcessSampler s; auto a = sample(); s.apply(a); require(!a.processes[0].cpuPercent.valid(), "First sample is valid"); }},
        {"CPU normalizes a loaded logical processor", [] { nks::ProcessSampler s; auto a = sample(); s.apply(a); auto b = sample(2); b.processes[0].counters.user100ns = 10000000; s.apply(b); require(b.processes[0].cpuPercent.valid() && std::abs(b.processes[0].cpuPercent.value - 25) < .001, "CPU is not normalized across four logical processors"); }},
        {"unchanged counters produce a valid zero", [] { nks::ProcessSampler s; auto a = sample(); s.apply(a); auto b = sample(2); s.apply(b); require(b.processes[0].cpuPercent.valid() && b.processes[0].cpuPercent.value == 0, "Measured idle was confused with missing data"); }},
        {"PID reuse does not inherit CPU", [] { nks::ProcessSampler s; auto a = sample(); s.apply(a); auto b = sample(2); b.processes[0].identity.generation++; b.processes[0].counters.user100ns = 10000000; s.apply(b); require(b.processes[0].cpuPercent.state == nks::SampleState::first, "New PID generation inherited CPU"); }},
        {"same generation from another boot is distinct", [] { nks::ProcessSampler s; auto a = sample(); s.apply(a); auto b = sample(2); b.processes[0].identity.boot.high++; s.apply(b); require(!b.processes[0].cpuPercent.valid(), "Another boot inherited state"); }},
        {"wall-clock boot timestamp is not process identity", [] {
            nks::ProcessSampler sampler;
            auto before = sample(); before.bootTime = 1000000; sampler.apply(before);
            auto after = sample(2); after.bootTime = 1; after.wallTime -= std::chrono::hours(24);
            after.processes[0].counters.user100ns = 10000000; sampler.apply(after);
            require(before.processes[0].identity == after.processes[0].identity && after.processes[0].cpuPercent.valid()
                && std::abs(after.processes[0].cpuPercent.value - 25) < .001, "Wall-clock correction changed process identity or CPU");
        }},
        {"sequence number is not a creation timestamp", [] { nks::ProcessSampler s; auto a = sample(); s.apply(a); auto b = sample(2); b.processes[0].identity.generationKind = nks::GenerationKind::sequenceNumber; s.apply(b); require(!b.processes[0].cpuPercent.valid(), "Generation kinds were merged"); }},
        {"counter reset creates a gap", [] { nks::ProcessSampler s; auto a = sample(); a.processes[0].counters.user100ns = 20; s.apply(a); auto b = sample(2); s.apply(b); require(b.processes[0].cpuPercent.state == nks::SampleState::gap, "Counter reset was not marked"); }},
        {"suspend interval creates a gap", [] { nks::ProcessSampler s; auto a = sample(); s.apply(a); auto b = sample(100); s.apply(b); require(b.processes[0].cpuPercent.state == nks::SampleState::gap, "Suspend interval is not marked"); }},
        {"topology change requires a new baseline", [] { nks::ProcessSampler s; auto a = sample(); s.apply(a); auto b = sample(2); b.logicalProcessors = 8; s.apply(b); require(b.processes[0].cpuPercent.state == nks::SampleState::gap, "Topology change reused a baseline"); }},
        {"process I/O uses the actual interval", [] { nks::ProcessSampler s; auto a = sample(); s.apply(a); auto b = sample(3); b.processes[0].counters.readIoBytes = 8192; s.apply(b); require(b.processes[0].readIoBytesPerSecond.valid() && b.processes[0].readIoBytesPerSecond.value == 4096, "Wrong I/O rate"); }},
        {"sampler baseline outlives caller storage and retains independent observation times", [] {
            nks::ProcessSampler sampler;
            nks::ProcessSnapshot after;
            {
                auto before = sample(); before.processes[0].name.assign(4096, L'x');
                before.cpuModel = L"example CPU"; before.memoryFacts = {{L"speed", L"6000"}};
                before.processes[0].counters = {1000000, 2000000, 100, 200};
                before.processorState = nks::SampleState::valid;
                before.systemKernel100ns = 1000; before.systemUser100ns = 500; before.systemIdle100ns = 300;
                before.processors = {{0, 0, 1000, 500, 300}};
                before.measurements.systemCpu.observedAtNs = 1010000000;
                before.measurements.logicalCpu.observedAtNs = 1020000000;
                before.measurements.systemMemory.observedAtNs = 1030000000;
                after = before; sampler.apply(before);
                before.processes[0].counters = {900000000, 900000000, 900000000, 900000000};
                before.processors[0].kernel100ns = 900000000;
                before.measurements = {};
            }
            after.measuredAt += std::chrono::milliseconds(250);
            after.processes[0].counters.kernel100ns += 500000; after.processes[0].counters.user100ns += 750000;
            after.processes[0].counters.readIoBytes += 1024; after.processes[0].counters.writeIoBytes += 2048;
            after.systemKernel100ns += 100; after.systemUser100ns += 100; after.systemIdle100ns += 40;
            after.processors[0].kernel100ns += 100; after.processors[0].user100ns += 100; after.processors[0].idle100ns += 40;
            after.measurements.systemCpu.observedAtNs = 1280000000;
            after.measurements.logicalCpu.observedAtNs = 1310000000;
            after.measurements.systemMemory.observedAtNs = 1370000000;
            sampler.apply(after);
            const auto& process = after.processes[0];
            require(process.cpuPercent.valid() && process.cpuPercent.value == 12.5
                && process.readIoBytesPerSecond.valid() && process.readIoBytesPerSecond.value == 4096
                && process.writeIoBytesPerSecond.valid() && process.writeIoBytesPerSecond.value == 8192,
                "Process deltas retained caller storage or lost counters");
            require(after.systemCpuPercent.valid() && after.systemCpuPercent.value == 80
                && after.processors[0].cpuPercent.valid() && after.processors[0].cpuPercent.value == 80,
                "System or logical CPU baseline retained caller storage");
            const auto& metadata = after.measurements;
            require(metadata.processCpu.intervalNs == 250000000 && metadata.processIo.intervalNs == 250000000
                && metadata.processCpu.cadenceNs == 250000000 && metadata.processMemory.cadenceNs == 250000000
                && metadata.processCpu.normalizationDivisor == 4 && metadata.systemCpu.cadenceNs == 270000000
                && metadata.logicalCpu.cadenceNs == 290000000 && metadata.systemMemory.cadenceNs == 340000000,
                "Independent observation times or actual process interval changed");
            require(metadata.systemCpu.intervalState == nks::MeasurementIntervalState::measured && metadata.systemCpu.intervalNs == 270000000
                && metadata.logicalCpu.intervalState == nks::MeasurementIntervalState::measured && metadata.logicalCpu.intervalNs == 290000000,
                "Processor ratios did not report the span between their two reads");
            require(after.processes[0].name.size() == 4096 && after.memoryFacts[0].value == L"6000",
                "Sampler consumed the current snapshot text");
        }},
        {"sampler reset discards counters and all observation baselines", [] {
            nks::ProcessSampler sampler;
            auto before = sample(); before.measurements.systemCpu.observedAtNs = 1000000000;
            before.measurements.logicalCpu.observedAtNs = 1000000000;
            before.measurements.systemMemory.observedAtNs = 1000000000;
            sampler.apply(before); sampler.reset();
            auto after = sample(2); after.processes[0].counters.user100ns = 10000000;
            after.measurements.systemCpu.observedAtNs = 2000000000;
            after.measurements.logicalCpu.observedAtNs = 2000000000;
            after.measurements.systemMemory.observedAtNs = 2000000000;
            sampler.apply(after);
            require(after.processes[0].cpuPercent.state == nks::SampleState::first
                && after.processes[0].readIoBytesPerSecond.state == nks::SampleState::first
                && after.systemCpuPercent.state == nks::SampleState::first
                && after.measurements.processCpu.cadenceNs == 0 && after.measurements.systemCpu.cadenceNs == 0
                && after.measurements.logicalCpu.cadenceNs == 0 && after.measurements.systemMemory.cadenceNs == 0,
                "Reset retained an old counter or observation baseline");
            auto next = sample(3); next.processes[0].counters.user100ns = 20000000; sampler.apply(next);
            require(next.processes[0].cpuPercent.valid() && next.processes[0].cpuPercent.value == 25,
                "Reset did not retain the replacement baseline");
        }},
        {"topology gap replaces process and observation baselines", [] {
            nks::ProcessSampler sampler;
            auto before = sample(); before.measurements.systemCpu.observedAtNs = 1000000000; sampler.apply(before);
            auto changed = sample(2); changed.logicalProcessors = 8; changed.processes[0].counters.user100ns = 10000000;
            changed.measurements.systemCpu.observedAtNs = 2100000000; sampler.apply(changed);
            auto after = sample(3); after.logicalProcessors = 8; after.processes[0].counters.user100ns = 20000000;
            after.measurements.systemCpu.observedAtNs = 3300000000; sampler.apply(after);
            require(changed.processes[0].cpuPercent.state == nks::SampleState::gap
                && after.processes[0].cpuPercent.valid() && after.processes[0].cpuPercent.value == 12.5
                && after.measurements.processCpu.normalizationDivisor == 8 && after.measurements.systemCpu.cadenceNs == 1200000000,
                "Topology gap retained the previous valid sample as baseline");
        }},
        {"processor groups are summed without partial results", [] { failSecondGroup = false; const std::array<nks::ProcessorGroup, 2> groups{{{0, 2}, {1, 3}}}; const auto result = nks::queryProcessorTimes(groups, fakeGroup); require(result.state == nks::SampleState::valid && result.kernel100ns == 150 && result.user100ns == 100 && result.idle100ns == 50, "Processor group counters were not combined"); }},
        {"processor speed scales the nominal frequency like Task Manager", [] {
            const auto turbo = nks::processorSpeedFacts(2900, 131.5);
            require(turbo.size() == 2 && turbo[0].name == L"Rychlost" && turbo[0].value == L"3814 MHz" && turbo[1].value == L"2900 MHz", "Turbo speed was not scaled from the nominal frequency");
            const auto first = nks::processorSpeedFacts(2900, std::nan(""));
            require(first.size() == 1 && first[0].name == L"Základní rychlost", "A missing performance rate produced a current speed");
            require(nks::processorSpeedFacts(0, 100).empty() && nks::processorSpeedFacts(std::nan(""), 100).empty(), "A missing nominal frequency produced speed facts"); }},
        {"failed processor group invalidates the complete sample",[] { failSecondGroup = true; const std::array<nks::ProcessorGroup, 2> groups{{{0, 2}, {1, 3}}}; const auto result = nks::queryProcessorTimes(groups, fakeGroup); require(result.state != nks::SampleState::valid && result.kernel100ns == 0, "Partial processor groups were reported as a whole machine"); }},
        {"system kernel time includes idle", [] { nks::ProcessSampler s; auto a = sample(); a.processorState = nks::SampleState::valid; a.systemKernel100ns = 100; a.systemUser100ns = 100; a.systemIdle100ns = 40; s.apply(a); auto b = a; b.measuredAt += std::chrono::seconds(1); b.systemKernel100ns += 100; b.systemUser100ns += 100; b.systemIdle100ns += 40; s.apply(b); require(b.systemCpuPercent.valid() && std::abs(b.systemCpuPercent.value - 80) < .001, "Idle was subtracted from the wrong system total");
            require(b.systemKernelPercent.valid() && std::abs(b.systemKernelPercent.value - 30) < .001, "Kernel share did not leave out idle time"); }},
        {"kernel time below idle time leaves total CPU valid and kernel share a gap", [] {
            nks::ProcessSampler s; auto a = sample(); a.processorState = nks::SampleState::valid;
            a.systemKernel100ns = 100; a.systemUser100ns = 100; a.systemIdle100ns = 40; s.apply(a);
            auto b = a; b.measuredAt += std::chrono::seconds(1);
            b.systemKernel100ns += 30; b.systemUser100ns += 100; b.systemIdle100ns += 40; s.apply(b);
            require(b.systemCpuPercent.valid() && std::abs(b.systemCpuPercent.value - 90. / 130 * 100) < .001, "Total CPU was lost when idle exceeded kernel time");
            require(b.systemKernelPercent.state == nks::SampleState::gap && b.systemKernelPercent.value == 0, "A negative kernel share was published instead of a gap");
        }},
        {"stationary logical core does not break valid total CPU", [] {
            nks::ProcessSampler sampler;
            auto before = sample(); before.processorState = nks::SampleState::valid;
            before.systemKernel100ns = 100; before.systemUser100ns = 100; before.systemIdle100ns = 40;
            before.processors = {{0, 0, 100, 100, 40}, {0, 1, 50, 50, 10}};
            sampler.apply(before);
            auto after = before; after.measuredAt += std::chrono::seconds(1);
            after.systemKernel100ns += 100; after.systemUser100ns += 100; after.systemIdle100ns += 40;
            after.processors[0].kernel100ns += 100; after.processors[0].user100ns += 100; after.processors[0].idle100ns += 40;
            sampler.apply(after);
            require(after.processors[1].cpuPercent.state == nks::SampleState::gap, "Stationary core invented a valid ratio");
            require(after.systemCpuPercent.valid() && std::abs(after.systemCpuPercent.value - 80) < .001,
                "A core without counter progress invalidated measured total CPU");
        }},
        {"logical counter reset still breaks aggregate CPU", [] {
            nks::ProcessSampler sampler;
            auto before = sample(); before.processorState = nks::SampleState::valid;
            before.systemKernel100ns = 100; before.systemUser100ns = 100; before.systemIdle100ns = 40;
            before.processors = {{0, 0, 100, 100, 40}}; sampler.apply(before);
            auto after = before; after.measuredAt += std::chrono::seconds(1);
            after.systemKernel100ns += 100; after.systemUser100ns += 100; after.systemIdle100ns += 40;
            after.processors[0].kernel100ns = 0; sampler.apply(after);
            require(after.systemCpuPercent.state == nks::SampleState::gap, "Logical counter rollback became a valid total");
        }},
        {"logical idle beyond elapsed still breaks aggregate CPU", [] {
            nks::ProcessSampler sampler;
            auto before = sample(); before.processorState = nks::SampleState::valid;
            before.systemKernel100ns = 100; before.systemUser100ns = 100; before.systemIdle100ns = 40;
            before.processors = {{0, 0, 100, 100, 40}}; sampler.apply(before);
            auto after = before; after.measuredAt += std::chrono::seconds(1);
            after.systemKernel100ns += 100; after.systemUser100ns += 100; after.systemIdle100ns += 40;
            after.processors[0].idle100ns += 1; sampler.apply(after);
            require(after.systemCpuPercent.state == nks::SampleState::gap, "Invalid logical idle became a valid total");
        }},
        {"first sample marks every rate as first with no measured interval", [] {
            nks::ProcessSampler sampler;
            auto first = sample(); first.processes[0].counters = {5000000, 5000000, 4096, 4096};
            first.processorState = nks::SampleState::valid; first.systemKernel100ns = 100; first.systemUser100ns = 100;
            first.processors = {{0, 0, 100, 100, 40}};
            sampler.apply(first);
            const auto& row = first.processes[0];
            require(row.cpuPercent.state == nks::SampleState::first && row.cpuPercent.value == 0
                && row.readIoBytesPerSecond.state == nks::SampleState::first && row.writeIoBytesPerSecond.state == nks::SampleState::first
                && first.systemCpuPercent.state == nks::SampleState::first && first.processors[0].cpuPercent.state == nks::SampleState::first,
                "First sample reported a measured rate");
            require(first.measurements.processCpu.intervalState == nks::MeasurementIntervalState::unavailable
                && first.measurements.processCpu.intervalNs == 0, "First sample claimed a measured interval");
            auto next = sample(2); next.processes.push_back(next.processes[0]); next.processes[1].identity.pid = 43;
            next.processes[0].counters = first.processes[0].counters; sampler.apply(next);
            require(next.processes[0].cpuPercent.valid() && next.processes[1].cpuPercent.state == nks::SampleState::first,
                "A process seen for the first time inherited another baseline");
        }},
        {"process and system CPU use distinct methods", [] {
            nks::ProcessSampler sampler; auto a = sample(); sampler.apply(a); auto b = sample(2); sampler.apply(b);
            const auto& m = b.measurements;
            require(m.processCpu.basis == nks::MeasurementBasis::elapsedDelta && m.processCpu.normalization == nks::MeasurementNormalization::wholeMachine
                && m.systemCpu.basis == nks::MeasurementBasis::counterRatio && m.systemCpu.normalization == nks::MeasurementNormalization::wholeMachine
                && m.logicalCpu.basis == nks::MeasurementBasis::counterRatio && m.logicalCpu.normalization == nks::MeasurementNormalization::logicalProcessor
                && m.processIo.basis == nks::MeasurementBasis::elapsedDelta && m.processIo.unit == nks::MeasurementUnit::bytesPerSecond,
                "CPU methods are not distinguishable in metadata");
        }},
        {"any decreasing process counter yields a gap without negative or huge rates", [] {
            for (int field = 0; field < 4; ++field) {
                nks::ProcessSampler sampler; auto a = sample(); a.processes[0].counters = {50000000, 50000000, 8192, 8192}; sampler.apply(a);
                auto b = sample(2); b.processes[0].counters = {60000000, 60000000, 16384, 16384};
                auto& counters = b.processes[0].counters;
                (field == 0 ? counters.kernel100ns : field == 1 ? counters.user100ns : field == 2 ? counters.readIoBytes : counters.writeIoBytes) = 1;
                sampler.apply(b);
                const auto& row = b.processes[0];
                for (const auto* metric : {&row.cpuPercent, &row.readIoBytesPerSecond, &row.writeIoBytesPerSecond})
                    require(metric->value >= 0 && metric->value <= 100000, "Counter rollback produced a negative or wrapped rate");
                require((field < 2) == (row.cpuPercent.state == nks::SampleState::gap)
                    && (field == 2) == (row.readIoBytesPerSecond.state == nks::SampleState::gap)
                    && (field == 3) == (row.writeIoBytesPerSecond.state == nks::SampleState::gap),
                    "Counter rollback was not isolated to its own rate");
                auto c = b; c.measuredAt += std::chrono::seconds(1);
                c.processes[0].counters.kernel100ns += 5000000; c.processes[0].counters.user100ns += 5000000;
                sampler.apply(c);
                require(c.processes[0].cpuPercent.valid() && std::abs(c.processes[0].cpuPercent.value - 25) < .001,
                    "Rolled-back counters did not become the next baseline");
            }
        }},
        {"CPU divides by the actual monotonic interval", [] {
            nks::ProcessSampler sampler; auto a = sample(); sampler.apply(a);
            auto b = sample(); b.measuredAt += std::chrono::milliseconds(7500); b.processes[0].counters.user100ns = 150000000;
            sampler.apply(b);
            require(b.processes[0].cpuPercent.valid() && std::abs(b.processes[0].cpuPercent.value - 50) < .001
                && b.measurements.processCpu.intervalNs == 7500000000 && b.measurements.processCpu.intervalState == nks::MeasurementIntervalState::measured,
                "CPU used a nominal instead of the measured interval");
        }},
        {"suspend boundary, non-advancing clock and recovery after a gap", [] {
            nks::ProcessSampler sampler; auto a = sample(); sampler.apply(a);
            auto b = sample(32); b.processes[0].counters.user100ns = 10000000; sampler.apply(b);
            require(b.processes[0].cpuPercent.state == nks::SampleState::gap && b.measurements.processCpu.intervalNs == 0
                && b.measurements.processCpu.intervalState == nks::MeasurementIntervalState::unavailable,
                "Interval over 30 s after suspend was measured");
            auto c = sample(33); c.processes[0].counters.user100ns = 20000000; sampler.apply(c);
            require(c.processes[0].cpuPercent.valid() && std::abs(c.processes[0].cpuPercent.value - 25) < .001,
                "Sample after suspend did not use the post-suspend baseline");
            auto same = c; sampler.apply(same);
            require(same.processes[0].cpuPercent.state == nks::SampleState::gap, "Zero interval produced a rate");
            nks::ProcessSampler edge; auto d = sample(); edge.apply(d);
            auto e = sample(31); e.processes[0].counters.user100ns = 120000000; edge.apply(e);
            require(e.processes[0].cpuPercent.valid() && std::abs(e.processes[0].cpuPercent.value - 10) < .001,
                "Exactly 30 s interval was rejected");
        }},
        {"processor groups use all logical processors as divisor", [] {
            nks::ProcessSampler sampler; auto a = sample(); a.logicalProcessors = 72;
            a.processorState = nks::SampleState::valid;
            for (std::uint16_t i = 0; i < 72; ++i)
                a.processors.push_back({static_cast<std::uint16_t>(i < 64 ? 0 : 1), static_cast<std::uint16_t>(i < 64 ? i : i - 64), 1000, 0, 1000});
            a.systemKernel100ns = 72000; a.systemIdle100ns = 72000;
            sampler.apply(a);
            auto b = a; b.measuredAt += std::chrono::seconds(1);
            b.processes[0].counters.user100ns = 360000000;
            for (auto& processor : b.processors) {
                processor.kernel100ns += 10000000;
                if (processor.group == 1) processor.idle100ns += 10000000;
            }
            b.systemKernel100ns += 720000000; b.systemIdle100ns += 80000000;
            sampler.apply(b);
            require(b.measurements.processCpu.normalizationDivisor == 72, "Divisor ignored the second processor group");
            require(b.processes[0].cpuPercent.valid() && std::abs(b.processes[0].cpuPercent.value - 50) < .001,
                "Process CPU was normalized by one processor group");
            require(b.systemCpuPercent.valid() && std::abs(b.systemCpuPercent.value - 64. / 72 * 100) < .001
                && b.processors[63].cpuPercent.value == 100 && b.processors[64].cpuPercent.valid() && b.processors[64].cpuPercent.value == 0,
                "System CPU omitted a processor group");
            auto c = b; c.measuredAt += std::chrono::seconds(1);
            c.processors[64].group = 0; sampler.apply(c);
            require(c.processors[64].cpuPercent.state == nks::SampleState::gap, "Logical processors from different groups were mixed");
            failSecondGroup = false;
            const std::array<nks::ProcessorGroup, 2> groups{{{0, 64}, {1, 8}}};
            const auto times = nks::queryProcessorTimes(groups, fakeGroup);
            require(times.state == nks::SampleState::valid && times.processors.size() == 72 && times.processors[64].group == 1
                && times.processors[64].index == 0 && times.processors[71].index == 7, "Group-relative processor numbers were lost");
        }},
        {"unavailable system counters stay unavailable",[] { nks::ProcessSampler s; auto a = sample(); a.processorState = nks::SampleState::valid; s.apply(a); auto b = sample(2); s.apply(b); require(b.systemCpuPercent.state == nks::SampleState::unavailable, "Missing system counters became a valid zero"); }},
    };
    unsigned failures = 0;
    for (const auto& [name, run] : cases) {
        try { run(); std::cout << "PASS " << name << '\n'; }
        catch (const std::exception& error) { ++failures; std::cerr << "FAIL " << name << ": " << error.what() << '\n'; }
    }
    std::cout << std::size(cases) - failures << '/' << std::size(cases) << " passed\n";
    return failures ? 1 : 0;
}
