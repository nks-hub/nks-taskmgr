#include "collector_worker/snapshot_codec.hpp"
#include <algorithm>
#include <iostream>

namespace {

using nks::collector::Reader;
using nks::collector::Writer;

void require(bool value, const char* message) { if (!value) throw std::runtime_error(message); }

template<class Error, class Action> void rejects(Action action, const char* message)
{
    try { action(); } catch (const Error&) { return; }
    throw std::runtime_error(message);
}

std::vector<std::byte> octets(std::initializer_list<unsigned char> values)
{
    std::vector<std::byte> result;
    for (auto value : values) result.push_back(static_cast<std::byte>(value));
    return result;
}

std::vector<std::byte> primitivePacket()
{
    return octets({0xa5, 0x34, 0x12, 0xef, 0xcd, 0xab, 0x89,
        0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01,
        0xfe, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xf8, 0x3f});
}

void readPrimitives(Reader& in)
{
    require(in.number<std::uint8_t>() == 0xa5, "Byte value changed");
    require(in.number<std::uint16_t>() == 0x1234, "Unaligned 16-bit value changed");
    require(in.number<std::uint32_t>() == 0x89abcdefu, "Unaligned 32-bit value changed");
    require(in.number<std::uint64_t>() == 0x0102030405060708ull, "Unaligned 64-bit value changed");
    require(in.signedNumber() == -2, "Signed value changed");
    require(in.real() == 1.5, "Double value changed");
}

void primitiveBytes()
{
    Writer out;
    out.number<std::uint8_t>(0xa5); out.number<std::uint16_t>(0x1234);
    out.number<std::uint32_t>(0x89abcdefu); out.number<std::uint64_t>(0x0102030405060708ull);
    out.signedNumber(-2); out.real(1.5);
    const auto expected = primitivePacket();
    require(out.bytes == expected, "Primitive packet is not the fixed little-endian format");
    Reader in(expected); readPrimitives(in); in.finished();
    for (std::size_t size = 0; size < expected.size(); ++size) {
        rejects<std::runtime_error>([&] {
            Reader shortPacket(std::span<const std::byte>(expected).first(size));
            readPrimitives(shortPacket);
        }, "A truncated primitive packet was accepted");
    }
    auto trailing = expected; trailing.push_back(std::byte{0});
    rejects<std::runtime_error>([&] { Reader extra(trailing); readPrimitives(extra); extra.finished(); }, "Trailing primitive data was accepted");
}

void primitiveEdges()
{
    Writer out;
    out.number(std::numeric_limits<std::uint64_t>::max());
    out.signedNumber(std::numeric_limits<std::int64_t>::min()); out.real(-0.0);
    const auto expected = octets({0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff,
        0, 0, 0, 0, 0, 0, 0, 0x80, 0, 0, 0, 0, 0, 0, 0, 0x80});
    require(out.bytes == expected, "Integer limits or negative zero changed bits");
    Reader in(expected);
    require(in.number<std::uint64_t>() == std::numeric_limits<std::uint64_t>::max(), "Maximum unsigned value changed");
    require(in.signedNumber() == std::numeric_limits<std::int64_t>::min(), "Minimum signed value changed");
    const auto zero = in.real(); require(zero == 0 && std::signbit(zero), "Negative zero lost its sign"); in.finished();
    const auto noncanonicalBool = octets({0x80});
    Reader booleanNumber(noncanonicalBool);
    require(booleanNumber.number<bool>(), "The unsigned bool template changed its nonzero conversion"); booleanNumber.finished();
    const auto qualified = octets({0x78, 0x56, 0x34, 0x12});
    Reader qualifiedNumber(qualified);
    require(qualifiedNumber.number<const std::uint32_t>() == 0x12345678u, "CV-qualified unsigned conversion changed"); qualifiedNumber.finished();
}

void textBytes()
{
    const std::wstring text{L'A', L'\0', static_cast<wchar_t>(0xd83d), static_cast<wchar_t>(0xde80),
        static_cast<wchar_t>(0xd800), L'B', static_cast<wchar_t>(0xdc00), static_cast<wchar_t>(0xffff)};
    const auto expected = octets({8, 0, 0, 0, 0x41, 0, 0, 0, 0x3d, 0xd8, 0x80, 0xde, 0, 0xd8, 0x42, 0, 0, 0xdc, 0xff, 0xff});
    Writer out; out.text(text);
    require(out.bytes == expected, "UTF-16 packet changed embedded NUL or surrogate code units");
    Reader in(expected); require(in.text() == text, "UTF-16 code units did not round trip"); in.finished();
    Writer empty; empty.text(L"");
    const auto emptyPacket = octets({0, 0, 0, 0});
    require(empty.bytes == emptyPacket, "Empty text has a different prefix");
    Reader emptyIn(emptyPacket); require(emptyIn.text().empty(), "Empty text did not round trip"); emptyIn.finished();
    for (std::size_t size = 0; size < expected.size(); ++size) {
        rejects<std::runtime_error>([&] { Reader truncated(std::span<const std::byte>(expected).first(size)); truncated.text(); },
            "A truncated UTF-16 packet was accepted");
    }
}

void textLimits()
{
    const std::wstring maximum(32767, L'X');
    Writer out; out.text(maximum);
    require(out.bytes.size() == 65538 && out.bytes[0] == std::byte{0xff} && out.bytes[1] == std::byte{0x7f}
        && out.bytes[2] == std::byte{0} && out.bytes[3] == std::byte{0}, "Maximum text length prefix changed");
    Reader in(out.bytes); require(in.text() == maximum, "Maximum text did not round trip"); in.finished();
    Writer tooLong;
    rejects<std::length_error>([&] { tooLong.text(std::wstring(32768, L'X')); }, "Oversized writer text was accepted");
    require(tooLong.bytes.empty(), "Oversized text wrote a partial prefix");
    const auto oversized = octets({0, 0x80, 0, 0});
    rejects<std::runtime_error>([&] { Reader reader(oversized); reader.text(); }, "Oversized reader text was accepted");
    const auto hostile = octets({0xff, 0xff, 0xff, 0xff});
    rejects<std::runtime_error>([&] { Reader reader(hostile); reader.text(); }, "Unbounded text length was accepted");
}

void finiteAndEnumGuards()
{
    for (const auto value : {std::numeric_limits<double>::infinity(), -std::numeric_limits<double>::infinity(),
        std::numeric_limits<double>::quiet_NaN()}) {
        Writer out;
        rejects<std::runtime_error>([&] { out.real(value); }, "Non-finite output was accepted");
        require(out.bytes.empty(), "Non-finite output wrote partial data");
    }
    for (const auto& payload : {octets({0, 0, 0, 0, 0, 0, 0xf0, 0x7f}),
        octets({0, 0, 0, 0, 0, 0, 0xf0, 0xff}), octets({0, 0, 0, 0, 0, 0, 0xf8, 0x7f})}) {
        rejects<std::runtime_error>([&] { Reader in(payload); in.real(); }, "Non-finite input was accepted");
    }
    const auto invalidEnum = octets({3, 0, 0, 0});
    rejects<std::runtime_error>([&] { Reader in(invalidEnum); in.enumeration<unsigned>(2); }, "Out-of-range enumeration was accepted");
    const auto invalidBool = octets({2, 0, 0, 0});
    rejects<std::runtime_error>([&] { Reader in(invalidBool); in.boolean(); }, "Out-of-range protocol boolean was accepted");
    for (const auto& payload : {octets({0, 0, 0, 0}), octets({1, 0, 0, 0})}) {
        Reader in(payload); require(in.boolean() == (payload[0] != std::byte{0}), "Protocol boolean changed"); in.finished();
    }
}

void arrayGuards()
{
    Writer out; out.count(2, 2);
    require(out.bytes == octets({2, 0, 0, 0}), "Array count format changed");
    const auto before = out.bytes;
    rejects<std::length_error>([&] { out.count(3, 2); }, "Oversized output array was accepted");
    require(out.bytes == before, "Invalid array count wrote partial data");
    const auto valid = octets({2, 0, 0, 0, 0x34, 0x12, 0x78, 0x56});
    Reader in(valid); require(in.count(2, 2) == 2, "Valid array count changed");
    require(in.number<std::uint16_t>() == 0x1234 && in.number<std::uint16_t>() == 0x5678, "Array contents changed"); in.finished();
    rejects<std::runtime_error>([&] { Reader limited(valid); limited.count(1, 2); }, "Array maximum was ignored");
    const auto shortArray = octets({2, 0, 0, 0, 1, 0, 2});
    rejects<std::runtime_error>([&] { Reader truncated(shortArray); truncated.count(2, 2); }, "Array byte bound was ignored");
}

void headerPackets()
{
    const nks::collector::Header value{nks::collector::Kind::processes, 0, 0x0102030405060708ull, 0x1234};
    const auto expected = octets({0x4e, 0x4b, 0x43, 0x31, 10, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0,
        8, 7, 6, 5, 4, 3, 2, 1, 0x34, 0x12, 0, 0, 0, 0, 0, 0});
    require(nks::collector::encodeHeader(value) == expected, "Protocol-10 header bytes changed");
    const auto read = nks::collector::decodeHeader(expected);
    require(read.kind == value.kind && read.status == value.status && read.requestId == value.requestId
        && read.payloadBytes == value.payloadBytes, "Header did not round trip");
    for (std::size_t size = 0; size < expected.size(); ++size)
        rejects<std::runtime_error>([&] { nks::collector::decodeHeader(std::span<const std::byte>(expected).first(size)); }, "Short header was accepted");
    auto extra = expected; extra.push_back(std::byte{0});
    rejects<std::runtime_error>([&] { nks::collector::decodeHeader(extra); }, "Long header was accepted");
    for (const auto offset : {0u, 4u, 8u, 12u, 28u}) {
        auto corrupt = expected;
        // The version byte is corrupted to a neighbouring version, the other fields to a value they never take.
        corrupt[offset] = std::byte{offset == 0 ? static_cast<unsigned char>(0) : offset == 4 ? static_cast<unsigned char>(8) : static_cast<unsigned char>(5)};
        rejects<std::runtime_error>([&] { nks::collector::decodeHeader(corrupt); }, "Invalid header field was accepted");
    }
    auto zeroId = expected; std::fill(zeroId.begin() + 16, zeroId.begin() + 24, std::byte{0});
    rejects<std::runtime_error>([&] { nks::collector::decodeHeader(zeroId); }, "Zero request identity was accepted");
    auto oversize = expected;
    oversize[24] = std::byte{1}; oversize[25] = oversize[26] = std::byte{0}; oversize[27] = std::byte{4};
    rejects<std::runtime_error>([&] { nks::collector::decodeHeader(oversize); }, "Oversized header payload was accepted");
    auto output = value; output.payloadBytes = static_cast<std::uint32_t>(nks::collector::maximumPayload + 1);
    rejects<std::length_error>([&] { nks::collector::encodeHeader(output); }, "Oversized output header was accepted");
}

void payloadBounds()
{
    Writer out; out.bytes.resize(nks::collector::maximumPayload - 4);
    out.text(L""); require(out.bytes.size() == nks::collector::maximumPayload, "Exact payload boundary was rejected");
    Reader tail(std::span<const std::byte>(out.bytes).last(4)); require(tail.text().empty(), "Boundary text prefix changed"); tail.finished();
    rejects<std::length_error>([&] { out.number<std::uint8_t>(1); }, "Number exceeded payload boundary");
    rejects<std::length_error>([&] { out.text(L""); }, "Text exceeded payload boundary");
    require(out.bytes.size() == nks::collector::maximumPayload, "Rejected boundary write changed payload size");
    out.bytes.resize(nks::collector::maximumPayload + 1);
    rejects<std::length_error>([&] { Reader in(out.bytes); }, "Oversized input payload was accepted");
    rejects<std::length_error>([&] { out.number<std::uint32_t>(1); }, "Oversized public writer buffer bypassed the payload limit");
}

nks::ProcessSnapshot flaggedSnapshot()
{
    nks::ProcessSnapshot snapshot;
    for (std::uint32_t i = 0; i < 256; ++i) {
        nks::ProcessRecord record;
        record.identity.pid = i + 1; record.identity.generationKind = nks::GenerationKind::creationTime; record.identity.generation = 1000 + i;
        record.parentPid = i; record.name = L"proc" + std::to_wstring(i);
        record.counters.flags = i % 4; // 0, suspended, efficiency, both
        record.counters.threads = i; record.counters.kernel100ns = i * 10;
        auto& c = record.counters;
        c.privateWorkingSetBytes = 0x1000ull * i + 1; c.peakWorkingSetBytes = 0x2000000000ull + i; c.pagedPoolBytes = 3ull * i;
        c.nonpagedPoolBytes = 5ull * i; c.readOperations = 0x100000000ull * i; c.writeOperations = 7ull * i; c.otherOperations = ~0ull - i;
        c.pageFaults = 0xfffffff0u + i % 16; c.basePriority = static_cast<std::int32_t>(i % 32);
        record.sessionId = i % 3;
        snapshot.processes.push_back(std::move(record));
    }
    return snapshot;
}

void processFlagsRoundTrip()
{
    const auto snapshot = flaggedSnapshot();
    const auto decoded = nks::collector::decodeProcesses(nks::collector::encode(snapshot));
    require(decoded.processes.size() == snapshot.processes.size(), "Process count changed on the wire");
    std::uint32_t seen = 0;
    for (std::size_t i = 0; i < snapshot.processes.size(); ++i) {
        const auto& before = snapshot.processes[i].counters; const auto& after = decoded.processes[i].counters;
        require(after.flags == before.flags, "Process flags changed on the wire");
        require(decoded.processes[i].identity == snapshot.processes[i].identity && decoded.processes[i].name == snapshot.processes[i].name
            && after.threads == before.threads && after.kernel100ns == before.kernel100ns, "Process fields next to the flags shifted");
        require(after == before && decoded.processes[i].sessionId == snapshot.processes[i].sessionId,
            "Process memory, I/O operation, page fault, priority or session fields changed on the wire");
        seen |= 1u << after.flags;
    }
    require(seen == 0xf, "The fixture does not cover every flag combination");
    require(nks::collector::decodeProcesses(nks::collector::encode(nks::ProcessSnapshot{})).processes.empty(), "Default snapshot did not round trip");

    auto unknown = snapshot; unknown.processes[100].counters.flags = 4;
    rejects<std::invalid_argument>([&] { nks::collector::decodeProcesses(nks::collector::encode(unknown)); }, "Unknown process flag bit was accepted");
    unknown.processes[100].counters.flags = nks::processSuspended | 0x80000000u;
    rejects<std::invalid_argument>([&] { nks::collector::decodeProcesses(nks::collector::encode(unknown)); }, "Unknown high process flag bit was accepted");
    auto priority = snapshot; priority.processes[7].counters.basePriority = 32;
    rejects<std::runtime_error>([&] { nks::collector::decodeProcesses(nks::collector::encode(priority)); }, "Base priority above 31 was accepted");
}

void processExtensionRoundTrip()
{
    nks::ProcessSnapshot plain;
    for (std::uint32_t i = 0; i < 5; ++i) {
        nks::ProcessRecord record;
        record.identity.pid = i + 1; record.identity.generationKind = nks::GenerationKind::sequenceNumber; record.identity.generation = 50 + i;
        record.name = L"proc" + std::to_wstring(i); record.sessionId = 7;
        plain.processes.push_back(std::move(record));
    }
    auto snapshot = plain;
    snapshot.processes[1].extension = {0x1122334455667788ull, 2, 3, 4, 5, nks::SampleState::valid};
    // A block whose counters are all zero is a measured zero and must not turn into a missing block.
    snapshot.processes[2].extension = {0, 0, 0, 0, 0, nks::SampleState::valid};
    snapshot.processes[3].extension = {~0ull, ~0ull - 1, ~0ull - 2, ~0ull - 3, ~0ull - 4, nks::SampleState::valid};
    snapshot.processes[1].cpuPercent = {12.5, nks::SampleState::valid, nks::MetricSource::processExtension};
    const auto bytes = nks::collector::encode(snapshot);
    const auto decoded = nks::collector::decodeProcesses(bytes);
    require(decoded.processes.size() == snapshot.processes.size(), "Process count changed on the wire");
    for (std::size_t i = 0; i < snapshot.processes.size(); ++i) {
        const auto& before = snapshot.processes[i]; const auto& after = decoded.processes[i];
        require(after.extension == before.extension, "Extension counters or their availability changed on the wire");
        require(after.identity == before.identity && after.name == before.name && after.sessionId == before.sessionId,
            "Process fields next to the extension shifted");
        // The rates are derived after decoding; the wire must not invent them.
        for (const auto* rate : {&after.diskReadBytesPerSecond, &after.diskWriteBytesPerSecond, &after.networkBytesPerSecond, &after.contextSwitchesPerSecond})
            require(rate->state == nks::SampleState::unavailable && rate->value == 0, "An extension rate appeared on the wire");
    }
    require(decoded.processes[1].cpuPercent.source == nks::MetricSource::processExtension, "The extension metric source was not accepted");
    require(!decoded.processes[0].extension.valid() && decoded.processes[2].extension.valid() && !decoded.processes[4].extension.valid(),
        "A missing block and a block of zeros were confused");

    const auto plainBytes = nks::collector::encode(plain);
    require(bytes.size() == plainBytes.size() + 3 * 40, "A present block does not cost exactly five counters");
    auto single = plain; single.processes[4].extension = {1, 2, 3, 4, 5, nks::SampleState::valid};
    const auto singleBytes = nks::collector::encode(single);
    const auto marker = static_cast<std::size_t>(std::mismatch(plainBytes.begin(), plainBytes.end(), singleBytes.begin()).first - plainBytes.begin());
    require(marker < plainBytes.size() && plainBytes[marker] == std::byte{0} && singleBytes[marker] == std::byte{1},
        "The availability marker is not one byte per process");
    auto hostile = plainBytes; hostile[marker] = std::byte{2};
    rejects<std::runtime_error>([&] { nks::collector::decodeProcesses(hostile); }, "An unknown extension marker was accepted");
    // The marker promises five counters; a payload of the old length does not hold them.
    auto promised = plainBytes; promised[marker] = std::byte{1};
    rejects<std::runtime_error>([&] { nks::collector::decodeProcesses(promised); }, "A block without its counters was accepted");

    // Counters under any other state were never read from a trusted block and are not sent.
    auto untrusted = plain; untrusted.processes[0].extension = {9, 9, 9, 9, 9, nks::SampleState::gap};
    require(nks::collector::encode(untrusted) == plainBytes
        && nks::collector::decodeProcesses(nks::collector::encode(untrusted)).processes[0].extension == nks::ProcessExtension{},
        "Counters of an unavailable block crossed the wire");
    auto source = plain; source.processes[0].cpuPercent.source = static_cast<nks::MetricSource>(8);
    rejects<std::runtime_error>([&] { nks::collector::decodeProcesses(nks::collector::encode(source)); }, "An unknown metric source was accepted");
}

void resourceOptionsRoundTrip()
{
    require(nks::collector::protocolVersion == 10, "The resource request and snapshot changed without a new protocol version");
    for (unsigned bits = 0; bits < 16; ++bits) {
        const nks::ResourceOptions options{(bits & 1) != 0, (bits & 2) != 0, (bits & 4) != 0, (bits & 8) != 0};
        const auto body = nks::collector::encode(options);
        require(body == octets({static_cast<unsigned char>(bits), 0, 0, 0}), "Resource request flags are not one fixed 32-bit value");
        const auto decoded = nks::collector::decodeResourceOptions(body);
        require(decoded.cpuSensors == options.cpuSensors && decoded.diskHealth == options.diskHealth
            && decoded.unverifiedControllers == options.unverifiedControllers && decoded.resetDiskHealth == options.resetDiskHealth,
            "Resource request flags changed on the wire");
    }
    const nks::ResourceOptions defaults;
    require(!defaults.cpuSensors && defaults.diskHealth && !defaults.unverifiedControllers && !defaults.resetDiskHealth
        && nks::collector::encode(defaults) == octets({2, 0, 0, 0}), "Default resource request does not read disk health on verified controllers only");
    rejects<std::runtime_error>([] { nks::collector::decodeResourceOptions(octets({16, 0, 0, 0})); }, "Unknown resource request flag was accepted");
    rejects<std::runtime_error>([] { nks::collector::decodeResourceOptions(octets({1, 0, 0, 0x80})); }, "Unknown high resource request flag was accepted");
    rejects<std::runtime_error>([] { nks::collector::decodeResourceOptions(octets({1, 0, 0})); }, "Short resource request was accepted");
    rejects<std::runtime_error>([] { nks::collector::decodeResourceOptions(octets({1, 0, 0, 0, 0})); }, "Long resource request was accepted");
    rejects<std::runtime_error>([] { nks::collector::decodeResourceOptions({}); }, "Empty resource request was accepted");
}

void resourceHealthFlagsRoundTrip()
{
    for (unsigned bits = 0; bits < 4; ++bits) {
        nks::ResourceSnapshot snapshot;
        snapshot.diskCountersAvailable = true;
        snapshot.diskHealthRequested = (bits & 1) != 0;
        snapshot.diskHealthFailed = (bits & 2) != 0;
        nks::ResourceRecord disk;
        disk.id = L"disk:example"; disk.kind = nks::ResourceKind::disk; disk.title = L"Disk 0";
        disk.facts = {{L"SMART", L"Čtení vypnuto po selhání na tomto disku"}, {L"Ovladač řadiče", L"vendorraid"}};
        snapshot.devices.push_back(disk);
        const auto decoded = nks::collector::decodeResources(nks::collector::encode(snapshot));
        require(decoded.diskHealthRequested == snapshot.diskHealthRequested && decoded.diskHealthFailed == snapshot.diskHealthFailed,
            "Disk health flags changed on the wire");
        require(decoded.diskCountersAvailable && !decoded.gpuCountersAvailable && decoded.devices.size() == 1
            && decoded.devices[0].id == disk.id && decoded.devices[0].facts.size() == 2 && decoded.devices[0].facts[1].value == L"vendorraid",
            "Fields next to the disk health flags shifted");
    }
    const auto defaults = nks::collector::decodeResources(nks::collector::encode(nks::ResourceSnapshot{}));
    require(!defaults.diskHealthRequested && !defaults.diskHealthFailed && defaults.devices.empty(), "Default resource snapshot did not round trip");
    // The two flags follow the two counter flags, each as a 32-bit boolean; any other value is refused.
    auto bytes = nks::collector::encode(nks::ResourceSnapshot{});
    const auto flags = bytes.size() - 4 - 2 * 4;
    require(bytes.size() >= 16 + 4 && bytes[flags] == std::byte{0}, "Resource snapshot layout is not the expected one");
    bytes[flags] = std::byte{2};
    rejects<std::runtime_error>([&] { nks::collector::decodeResources(bytes); }, "A disk health flag that is not a boolean was accepted");
}

}

int main()
{
    try {
        primitiveBytes(); primitiveEdges(); textBytes(); textLimits(); finiteAndEnumGuards(); arrayGuards(); headerPackets(); payloadBounds();
        processFlagsRoundTrip(); processExtensionRoundTrip(); resourceOptionsRoundTrip(); resourceHealthFlagsRoundTrip();
        std::cout << "Collector wire checks passed: 12 cases\n";
        return 0;
    } catch (const std::exception& error) { std::cerr << "Collector wire checks failed: " << error.what() << '\n'; return 1; }
}
