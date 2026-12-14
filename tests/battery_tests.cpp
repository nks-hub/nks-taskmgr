#include "collectors/battery_collector.hpp"
#include <windows.h>
#include <winioctl.h>
#include <initguid.h>
#include <poclass.h>
#include <cmath>
#include <cstring>
#include <iostream>
#include <map>
#include <stdexcept>
#include <thread>

namespace {
using nks::BatteryIoStatus;
using nks::BatteryOutcome;
using nks::BatteryState;
using nks::SampleState;

void require(bool value, const char* text) { if (!value) throw std::runtime_error(text); }

constexpr ULONG unknownRate = BATTERY_UNKNOWN_RATE;
// FSCTL_PIPE_LISTEN of the driver kit: waits for a client of a named pipe, so it stays pending without one.
constexpr DWORD pipeListen = CTL_CODE(0x11, 2, METHOD_BUFFERED, FILE_ANY_ACCESS);

/// A battery driver that answers from fabricated values; the status of each request can be replaced to model a driver that fails.
class FakePort final : public nks::BatteryPort {
public:
    ULONG tag{1}, estimatedSeconds{BATTERY_UNKNOWN_TIME};
    BATTERY_INFORMATION info{};
    BATTERY_STATUS status{};
    std::wstring name{L"Model A"};
    std::map<ULONG, BatteryIoStatus> failWith;
    std::chrono::milliseconds delay{};
    unsigned requests{}, nameRequests{};
    unsigned short answerShort{};

    FakePort()
    {
        info.Capabilities = BATTERY_SYSTEM_BATTERY;
        info.DesignedCapacity = 50000; info.FullChargedCapacity = 40000; info.CycleCount = 310;
        status.PowerState = BATTERY_DISCHARGING; status.Capacity = 20000; status.Voltage = 11400; status.Rate = static_cast<ULONG>(-10000);
    }

    BatteryIoStatus control(unsigned long code, const void* input, unsigned long inputBytes, void* output, unsigned long outputBytes,
        unsigned long& returned) override
    {
        ++requests;
        returned = 0;
        if (delay.count()) std::this_thread::sleep_for(delay);
        if (const auto failure = failWith.find(code); failure != failWith.end()) return failure->second;
        const auto reply = [&](const void* data, unsigned long bytes) {
            require(outputBytes >= bytes, "The reply does not fit the buffer of the caller");
            std::memcpy(output, data, bytes);
            returned = bytes > answerShort && answerShort ? answerShort : bytes;
            return BatteryIoStatus::ok;
        };
        if (code == IOCTL_BATTERY_QUERY_TAG) {
            require(inputBytes == sizeof(ULONG) && *static_cast<const ULONG*>(input) == 0, "The tag was waited for");
            return reply(&tag, sizeof(tag));
        }
        if (code == IOCTL_BATTERY_QUERY_STATUS) {
            require(inputBytes == sizeof(BATTERY_WAIT_STATUS), "Wrong status request size");
            const auto& wait = *static_cast<const BATTERY_WAIT_STATUS*>(input);
            require(wait.BatteryTag == tag && wait.Timeout == 0, "The status request used another tag or waited");
            return reply(&status, sizeof(status));
        }
        require(code == IOCTL_BATTERY_QUERY_INFORMATION && inputBytes == sizeof(BATTERY_QUERY_INFORMATION), "Unexpected battery request");
        const auto& query = *static_cast<const BATTERY_QUERY_INFORMATION*>(input);
        require(query.BatteryTag == tag, "The request used another tag");
        switch (query.InformationLevel) {
        case BatteryInformation: return reply(&info, sizeof(info));
        case BatteryEstimatedTime: return reply(&estimatedSeconds, sizeof(estimatedSeconds));
        case BatteryDeviceName: {
            ++nameRequests;
            const auto bytes = static_cast<unsigned long>((name.size() + 1) * sizeof(wchar_t));
            return reply(name.c_str(), bytes);
        }
        default: return BatteryIoStatus::failed;
        }
    }
};

nks::BatteryQuery read(FakePort& port, bool name = false) { return nks::readBattery(port, name); }

bool is(const nks::Metric<double>& metric, SampleState state, double value = 0)
{
    return metric.state == state && metric.value == value && metric.source == nks::MetricSource::battery;
}

void validValues()
{
    FakePort port;
    port.estimatedSeconds = 7200;
    auto result = read(port, true);
    require(result.outcome == BatteryOutcome::read && result.name == L"Model A", "A readable battery was not read");
    require(is(result.charge, SampleState::valid, 50) && is(result.rate, SampleState::valid, 10), "Charge or rate of a discharging battery");
    const auto& reading = result.reading;
    require(reading.state == BatteryState::discharging && !reading.onLine && !reading.critical, "Discharging state");
    require(is(reading.remainingSeconds, SampleState::valid, 7200) && is(reading.wearPercent, SampleState::valid, 20)
        && is(reading.cycleCount, SampleState::valid, 310) && is(reading.fullChargeWattHours, SampleState::valid, 40)
        && is(reading.designWattHours, SampleState::valid, 50), "Time, wear, cycles or capacities");
    require(port.nameRequests == 1, "The name was not asked for once");
    read(port);
    require(port.nameRequests == 1, "The name was asked for again");
    std::cout << "PASS battery values\n";
}

void derivedTimes()
{
    FakePort port;
    auto result = read(port);
    require(is(result.reading.remainingSeconds, SampleState::valid, 7200), "The remaining time was not computed from capacity and rate");
    port.estimatedSeconds = 4000 * 3600;
    result = read(port);
    require(is(result.reading.remainingSeconds, SampleState::valid, 7200), "An absurd driver estimate was shown instead of the computed time");
    port.estimatedSeconds = 5400;
    result = read(port);
    require(is(result.reading.remainingSeconds, SampleState::valid, 5400), "The estimate of the driver was not preferred");
    port.status.PowerState = BATTERY_CHARGING | BATTERY_POWER_ON_LINE; port.status.Rate = 20000;
    result = read(port);
    require(result.reading.state == BatteryState::charging && result.reading.onLine && is(result.rate, SampleState::valid, 20)
        && is(result.reading.remainingSeconds, SampleState::valid, 3600), "The time to full charge");
    port.status.PowerState = BATTERY_POWER_ON_LINE; port.status.Rate = 0; port.status.Capacity = 40000;
    result = read(port);
    require(result.reading.state == BatteryState::notCharging && is(result.rate, SampleState::valid, 0)
        && is(result.reading.remainingSeconds, SampleState::unavailable) && is(result.charge, SampleState::valid, 100), "A full battery on mains");
    port.estimatedSeconds = BATTERY_UNKNOWN_TIME;
    port.status.PowerState = BATTERY_DISCHARGING | BATTERY_CRITICAL; port.status.Rate = 0; port.status.Capacity = 1000;
    result = read(port);
    require(result.reading.critical && is(result.rate, SampleState::unavailable) && is(result.reading.remainingSeconds, SampleState::unavailable),
        "A moving battery with a rate of zero was shown as zero");
    port.status.PowerState = 0;
    result = read(port);
    require(result.reading.state == BatteryState::unknown && !result.reading.onLine, "A battery without any state flag");
    std::cout << "PASS battery derived times and states\n";
}

void missingAndOutOfRange()
{
    FakePort port;
    port.status.Rate = unknownRate;
    auto result = read(port);
    require(is(result.rate, SampleState::unavailable) && is(result.charge, SampleState::valid, 50), "An unknown rate");
    port.status.Rate = static_cast<ULONG>(-5'000'000);
    result = read(port);
    require(is(result.rate, SampleState::error), "A rate of 5000 W was accepted");
    port = FakePort();
    port.info.CycleCount = 0;
    result = read(port);
    require(is(result.reading.cycleCount, SampleState::unavailable), "A cycle count of zero became a value");
    port.status.Capacity = BATTERY_UNKNOWN_CAPACITY;
    result = read(port);
    require(is(result.charge, SampleState::unavailable) && !result.reading.remainingSeconds.valid(), "An unknown capacity gave a charge");
    port = FakePort();
    port.info.FullChargedCapacity = 0;
    result = read(port);
    require(is(result.charge, SampleState::unavailable) && is(result.reading.wearPercent, SampleState::unavailable)
        && is(result.reading.fullChargeWattHours, SampleState::unavailable), "A full capacity of zero gave a charge or wear");
    port = FakePort();
    port.info.DesignedCapacity = BATTERY_UNKNOWN_CAPACITY;
    result = read(port);
    require(is(result.reading.wearPercent, SampleState::unavailable) && is(result.reading.designWattHours, SampleState::unavailable)
        && is(result.charge, SampleState::valid, 50), "An unknown design capacity");
    port = FakePort();
    port.info.FullChargedCapacity = 50000;
    result = read(port);
    require(is(result.reading.wearPercent, SampleState::valid, 0), "A battery above its design capacity showed wear");
    port.info.FullChargedCapacity = 120000;
    result = read(port);
    require(is(result.reading.wearPercent, SampleState::error), "A full capacity far above the design was accepted");
    port = FakePort();
    port.status.Capacity = 100000;
    result = read(port);
    require(is(result.charge, SampleState::error), "A charge above 150 percent was accepted");
    port.status.Capacity = 41000;
    result = read(port);
    require(is(result.charge, SampleState::valid, 100), "A charge slightly above full was not capped");
    std::cout << "PASS battery missing and out of range values\n";
}

void relativeCapacities()
{
    FakePort port;
    port.info.Capabilities |= BATTERY_CAPACITY_RELATIVE;
    const auto result = read(port);
    require(is(result.charge, SampleState::valid, 50), "A relative battery lost its charge");
    require(is(result.rate, SampleState::unsupported) && is(result.reading.wearPercent, SampleState::unsupported)
        && is(result.reading.fullChargeWattHours, SampleState::unsupported) && is(result.reading.designWattHours, SampleState::unsupported)
        && !result.reading.remainingSeconds.valid(), "Values without a unit were derived from relative capacities");
    std::cout << "PASS battery relative capacities\n";
}

void failures()
{
    FakePort ups;
    ups.info.Capabilities = BATTERY_IS_SHORT_TERM;
    require(read(ups).outcome == BatteryOutcome::notABattery, "A UPS was read as a battery");
    FakePort port;
    port.tag = 0;
    require(read(port).outcome == BatteryOutcome::gone, "An empty battery bay was not gone");
    port = FakePort();
    port.failWith[IOCTL_BATTERY_QUERY_TAG] = BatteryIoStatus::gone;
    require(read(port).outcome == BatteryOutcome::gone, "A removed device was not gone");
    port.failWith[IOCTL_BATTERY_QUERY_TAG] = BatteryIoStatus::timedOut;
    require(read(port).outcome == BatteryOutcome::timedOut, "A time-out was not reported");
    port.failWith.clear();
    port.failWith[IOCTL_BATTERY_QUERY_INFORMATION] = BatteryIoStatus::failed;
    require(read(port).outcome == BatteryOutcome::failed, "A failed information request was not reported");
    port.failWith.clear();
    port.failWith[IOCTL_BATTERY_QUERY_STATUS] = BatteryIoStatus::timedOut;
    require(read(port).outcome == BatteryOutcome::timedOut, "A time-out of the status request was not reported");
    port.failWith.clear();
    port.answerShort = 2;
    require(read(port).outcome == BatteryOutcome::failed, "A reply that is too short was used");
    std::cout << "PASS battery failures\n";
}

/// A bus whose devices and ports a test controls; reads are counted per path.
class FakeBus final : public nks::BatteryBus {
public:
    std::vector<std::wstring> present;
    std::map<std::wstring, FakePort*> ports;
    std::map<std::wstring, unsigned> opened;
    unsigned enumerations{};
    bool refuseOpen{};

    std::vector<std::wstring> enumerate() override { ++enumerations; return present; }
    std::unique_ptr<nks::BatteryPort> open(const std::wstring& name) override
    {
        ++opened[name];
        if (refuseOpen || !ports.contains(name)) return nullptr;
        struct Forward final : nks::BatteryPort {
            explicit Forward(FakePort& target) : target(target) {}
            BatteryIoStatus control(unsigned long code, const void* in, unsigned long inBytes, void* out, unsigned long outBytes, unsigned long& returned) override
            { return target.control(code, in, inBytes, out, outBytes, returned); }
            FakePort& target;
        };
        return std::make_unique<Forward>(*ports.at(name));
    }
};

using Clock = std::chrono::steady_clock;

void collection()
{
    const auto start = Clock::now();
    auto bus = std::make_unique<FakeBus>();
    nks::BatteryCollector none(std::move(bus));
    require(none.collect(start).empty(), "A machine without a battery produced a record");

    FakePort first, second, ups;
    second.status.Capacity = 30000; ups.info.Capabilities = BATTERY_IS_SHORT_TERM;
    first.name = L"Model A"; second.name = L"Model B";
    auto bus2 = std::make_unique<FakeBus>();
    auto* two = bus2.get();
    two->present = {L"\\\\?\\bat#2", L"\\\\?\\bat#1", L"\\\\?\\ups#1"};
    two->ports = {{L"\\\\?\\bat#1", &first}, {L"\\\\?\\bat#2", &second}, {L"\\\\?\\ups#1", &ups}};
    nks::BatteryCollector collector(std::move(bus2));
    auto records = collector.collect(start);
    require(records.size() == 2, "Several batteries, or a UPS among them, gave the wrong number of records");
    require(records[0].kind == nks::ResourceKind::battery && records[0].title == L"Baterie 1" && records[1].title == L"Baterie 2"
        && records[0].description == L"Model A" && records[1].description == L"Model B", "Titles or descriptions of two batteries");
    require(records[0].id != records[1].id && records[0].id.starts_with(L"battery:") && records[0].id.size() == 16, "Identifiers of two batteries");
    require(records[0].primary.valid() && records[0].primary.value == 50 && records[1].primary.value == 75 && records[0].capacity == 100,
        "Charge of two batteries");
    const auto id = records[0].id;

    // Between renewals only the readings are repeated; the list of devices is asked for every 15 seconds.
    two->enumerations = 0;
    records = collector.collect(start + std::chrono::seconds(2));
    require(two->enumerations == 0 && records.size() == 2 && records[0].id == id, "The device list was renewed too early");
    records = collector.collect(start + std::chrono::seconds(16));
    require(two->enumerations == 1 && records.size() == 2, "The device list was not renewed");

    // A battery that is removed disappears when its device says so, without waiting for the renewal.
    second.failWith[IOCTL_BATTERY_QUERY_TAG] = BatteryIoStatus::gone;
    records = collector.collect(start + std::chrono::seconds(17));
    require(records.size() == 1 && records[0].title == L"Baterie" && records[0].description == L"Model A", "A removed battery stayed in the records");
    // And one that is inserted appears at the next renewal.
    second.failWith.clear();
    records = collector.collect(start + std::chrono::seconds(18));
    require(records.size() == 1, "A battery was added before the list was renewed");
    records = collector.collect(start + std::chrono::seconds(32));
    require(records.size() == 2 && records[0].title == L"Baterie 1", "A battery that came back was not added at the renewal");
    two->present = {L"\\\\?\\bat#1"};
    records = collector.collect(start + std::chrono::seconds(48));
    require(records.size() == 1, "A device that left the list stayed in the records");
    std::cout << "PASS battery collection, renewal, removal\n";
}

void limitsAndRetries()
{
    const auto start = Clock::now();
    FakePort port;
    auto bus = std::make_unique<FakeBus>();
    auto* fake = bus.get();
    fake->present = {L"\\\\?\\bat#1"}; fake->ports = {{L"\\\\?\\bat#1", &port}};
    nks::BatteryCollector collector(std::move(bus));
    require(collector.collect(start).size() == 1 && !collector.slow(), "The first read");
    const auto requests = port.requests;
    require(collector.collect(start + std::chrono::seconds(1)).size() == 1 && port.requests > requests, "A fast battery is read at every sample");

    // A read that takes longer than the limit moves the reading to the slow path, and the cached records are returned.
    port.delay = std::chrono::milliseconds(20);
    collector.collect(start + std::chrono::seconds(2));
    require(collector.slow(), "A slow read did not move to the slow path");
    port.delay = {};
    const auto slowRequests = port.requests;
    auto records = collector.collect(start + std::chrono::seconds(3));
    require(port.requests == slowRequests && records.size() == 1 && records[0].primary.valid(), "The slow path read again before its interval");
    collector.collect(start + std::chrono::seconds(8));
    require(port.requests > slowRequests && !collector.slow(), "The slow path was not left after a fast read");

    // A device that times out keeps its record with a stale state and is not asked again for a minute.
    port.failWith[IOCTL_BATTERY_QUERY_TAG] = BatteryIoStatus::timedOut;
    records = collector.collect(start + std::chrono::seconds(9));
    require(records.size() == 1 && records[0].primary.state == SampleState::stale && records[0].secondary.state == SampleState::stale
        && records[0].battery.state == BatteryState::unknown, "A device that timed out showed values");
    port.failWith.clear();
    const auto asked = port.requests;
    records = collector.collect(start + std::chrono::seconds(30));
    require(port.requests == asked && records[0].primary.state == SampleState::stale, "A device that timed out was asked again within a minute");
    records = collector.collect(start + std::chrono::seconds(71));
    require(records[0].primary.valid() && records[0].primary.value == 50, "A device was not asked again after the retry wait");
    require(fake->opened[L"\\\\?\\bat#1"] == 2, "The port of a device that timed out was not opened again");

    // A device that cannot be opened is retried later and has no record meanwhile.
    FakePort other;
    auto refusing = std::make_unique<FakeBus>();
    auto* refuse = refusing.get();
    refuse->present = {L"\\\\?\\bat#9"}; refuse->ports = {{L"\\\\?\\bat#9", &other}}; refuse->refuseOpen = true;
    nks::BatteryCollector closed(std::move(refusing));
    require(closed.collect(start).empty(), "A battery that could not be opened had a record");
    refuse->refuseOpen = false;
    require(closed.collect(start + std::chrono::seconds(10)).empty() && refuse->opened[L"\\\\?\\bat#9"] == 1, "An open was retried before the wait");
    require(closed.collect(start + std::chrono::seconds(61)).size() == 1, "A battery was not opened after the wait");

    // More batteries than the limit are cut, in the order of their device names.
    std::vector<FakePort> many(6);
    auto crowded = std::make_unique<FakeBus>();
    for (std::size_t i = 0; i < many.size(); ++i) {
        const auto name = L"\\\\?\\bat#" + std::to_wstring(i);
        crowded->present.push_back(name); crowded->ports[name] = &many[i];
    }
    nks::BatteryCollector big(std::move(crowded));
    require(big.collect(start).size() == nks::BatteryCollector::maximumBatteries, "The number of batteries was not limited");
    std::cout << "PASS battery cadence, time-out and retry\n";
}

/// The computer sleeps or the process is suspended between two samples: the next one reads every battery anew and renews the
/// list, a device that timed out before the pause is not kept waiting for a retry time that passed during it, and a caller
/// whose clock stepped back gets the records it already has.
void pauses()
{
    using namespace std::chrono_literals;
    const auto start = Clock::now();
    FakePort port;
    auto bus = std::make_unique<FakeBus>();
    auto* fake = bus.get();
    fake->present = {L"\\\\?\\bat#1"}; fake->ports = {{L"\\\\?\\bat#1", &port}};
    nks::BatteryCollector collector(std::move(bus));
    require(collector.collect(start)[0].primary.value == 50, "The first sample");
    port.status.Capacity = 30000;
    const auto listed = fake->enumerations;
    auto records = collector.collect(start + 3h);
    require(records.size() == 1 && records[0].primary.valid() && records[0].primary.value == 75 && fake->enumerations == listed + 1,
        "The sample after a long pause was not read anew");
    port.failWith[IOCTL_BATTERY_QUERY_TAG] = BatteryIoStatus::timedOut;
    require(collector.collect(start + 3h + 1s)[0].primary.state == SampleState::stale, "A time-out before the pause");
    port.failWith.clear();
    records = collector.collect(start + 6h);
    require(records[0].primary.valid() && records[0].primary.value == 75, "A retry time that passed during a pause kept the device waiting");
    port.status.Capacity = 10000;
    records = collector.collect(start + 6h - 5s);
    require(records.size() == 1 && records[0].primary.value == 75, "A clock that stepped back read the device again");
    std::cout << "PASS battery pauses and clock steps\n";
}

/// A real overlapped request that no driver answers: an oplock request on a file nobody else opens stays pending until it is cancelled.
void windowsTimeout()
{
    wchar_t folder[MAX_PATH + 2]{};
    const auto length = GetTempPathW(MAX_PATH + 1, folder);
    require(length > 0 && length <= MAX_PATH, "The temporary folder is not available");
    const auto path = std::wstring(folder) + L"nks-battery-test-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(GetTickCount64()) + L".tmp";
    const auto file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, CREATE_NEW,
        FILE_ATTRIBUTE_TEMPORARY | FILE_FLAG_DELETE_ON_CLOSE | FILE_FLAG_OVERLAPPED, nullptr);
    require(file != INVALID_HANDLE_VALUE, "The test file was not created");
    auto port = nks::windowsBatteryPort(file, std::chrono::milliseconds(100));
    REQUEST_OPLOCK_INPUT_BUFFER request{REQUEST_OPLOCK_CURRENT_VERSION, sizeof(request), OPLOCK_LEVEL_CACHE_READ, REQUEST_OPLOCK_INPUT_FLAG_REQUEST};
    REQUEST_OPLOCK_OUTPUT_BUFFER answer{};
    for (int attempt = 0; attempt < 2; ++attempt) {
        unsigned long returned = 7;
        const auto began = Clock::now();
        const auto status = port->control(FSCTL_REQUEST_OPLOCK, &request, sizeof(request), &answer, sizeof(answer), returned);
        const auto took = std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now() - began);
        require(status == BatteryIoStatus::timedOut && returned == 0, "A request that no one answers did not time out");
        require(took >= std::chrono::milliseconds(80) && took < std::chrono::milliseconds(1500), "A request waited too long or too short");
    }
    // A request the file cannot serve fails at once; the port stays usable after a cancelled request.
    unsigned long returned = 0;
    ULONG wait = 0, tag = 0;
    require(port->control(IOCTL_BATTERY_QUERY_TAG, &wait, sizeof(wait), &tag, sizeof(tag), returned) == BatteryIoStatus::failed,
        "A battery request on an ordinary file was not reported as failed");
    port.reset();
    std::cout << "PASS battery request time-out on a real handle\n";
}

void liveMachine()
{
    nks::BatteryCollector live;
    const auto began = Clock::now();
    const auto records = live.collect();
    const auto micros = std::chrono::duration_cast<std::chrono::microseconds>(Clock::now() - began).count();
    for (const auto& record : records) {
        require(record.kind == nks::ResourceKind::battery && record.id.starts_with(L"battery:") && record.capacity == 100, "A live battery record");
        require(!record.primary.valid() || (record.primary.value >= 0 && record.primary.value <= 100), "A live charge out of range");
        require(!record.secondary.valid() || (record.secondary.value >= 0 && record.secondary.value <= 1000), "A live rate out of range");
        require(record.primary.valid() || record.primary.value == 0, "An unavailable live charge carried a value");
    }
    std::cout << "PASS live batteries: " << records.size() << " found, first sample " << micros << " us\n";
}
}

int main()
{
    try {
        validValues(); derivedTimes(); missingAndOutOfRange(); relativeCapacities(); failures(); collection(); limitsAndRetries();
        pauses(); windowsTimeout(); liveMachine();
        std::cout << "Battery checks passed\n";
        return 0;
    } catch (const std::exception& error) { std::cerr << "Battery checks failed: " << error.what() << '\n'; return 1; }
}
