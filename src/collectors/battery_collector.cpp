#include "battery_collector.hpp"
#include "background.hpp"
#include <windows.h>
#include <winioctl.h>
#include <setupapi.h>
#include <initguid.h>
#include <poclass.h>
#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cwctype>
#include <mutex>

namespace nks {
namespace {

constexpr double maximumWatts = 1000, maximumHours = 1000;

Metric<double> missing(SampleState state = SampleState::unavailable) { return {0, state, MetricSource::battery}; }
Metric<double> value(double number) { return {number, SampleState::valid, MetricSource::battery}; }

bool known(ULONG capacity) { return capacity != BATTERY_UNKNOWN_CAPACITY; }

std::wstring batteryId(const std::wstring& name)
{
    std::uint32_t hash = 2166136261u;
    for (const auto character : name) {
        hash ^= static_cast<std::uint32_t>(std::towlower(character)) & 0xffffu;
        hash *= 16777619u;
    }
    constexpr wchar_t digits[] = L"0123456789abcdef";
    std::wstring id = L"battery:";
    for (int shift = 28; shift >= 0; shift -= 4) id += digits[(hash >> shift) & 0xf];
    return id;
}

class WindowsBatteryPort final : public BatteryPort {
public:
    WindowsBatteryPort(HANDLE file, std::chrono::milliseconds limit) : handle(file), limit(limit) {}
    ~WindowsBatteryPort() override { CloseHandle(handle); }

    BatteryIoStatus control(unsigned long code, const void* input, unsigned long inputBytes, void* output, unsigned long outputBytes,
        unsigned long& returned) override
    {
        returned = 0;
        if (poisoned) return BatteryIoStatus::timedOut;
        auto request = std::make_shared<Request>();
        request->event = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!request->event) return BatteryIoStatus::failed;
        request->overlapped.hEvent = request->event;
        request->input.assign(static_cast<const std::byte*>(input), static_cast<const std::byte*>(input) + inputBytes);
        request->output.assign(outputBytes, std::byte{});
        DWORD bytes = 0;
        if (!DeviceIoControl(handle, code, request->input.data(), inputBytes, request->output.data(), outputBytes, &bytes, &request->overlapped)) {
            const auto error = GetLastError();
            if (error != ERROR_IO_PENDING) return failure(error);
            if (WaitForSingleObject(request->event, static_cast<DWORD>(limit.count())) != WAIT_OBJECT_0) {
                CancelIoEx(handle, &request->overlapped);
                if (WaitForSingleObject(request->event, static_cast<DWORD>(limit.count())) != WAIT_OBJECT_0) {
                    poisoned = true;
                    abandon(std::move(request));
                }
                return BatteryIoStatus::timedOut;
            }
            if (!GetOverlappedResult(handle, &request->overlapped, &bytes, FALSE)) return failure(GetLastError());
        }
        returned = std::min<unsigned long>(bytes, outputBytes);
        if (outputBytes) std::copy_n(request->output.begin(), returned, static_cast<std::byte*>(output));
        return BatteryIoStatus::ok;
    }

    static std::atomic<unsigned>& abandoned() { static std::atomic<unsigned> count; return count; }

private:
    struct Request {
        OVERLAPPED overlapped{};
        HANDLE event{};
        std::vector<std::byte> input, output;
        ~Request() { if (event) CloseHandle(event); }
    };

    static BatteryIoStatus failure(DWORD error)
    {
        switch (error) {
        case ERROR_FILE_NOT_FOUND: case ERROR_DEVICE_NOT_CONNECTED: case ERROR_NO_SUCH_DEVICE: case ERROR_INVALID_HANDLE:
        case ERROR_DEVICE_REMOVED:
            return BatteryIoStatus::gone;
        default: return BatteryIoStatus::failed;
        }
    }

    // The memory of a request that the driver still owns is kept for the rest of the process; the count is capped by the bus.
    static void abandon(std::shared_ptr<Request> request)
    {
        static std::vector<std::shared_ptr<Request>>* const kept = new std::vector<std::shared_ptr<Request>>;
        static std::mutex guard;
        std::lock_guard lock(guard);
        kept->push_back(std::move(request));
        abandoned().fetch_add(1, std::memory_order_relaxed);
    }

    HANDLE handle;
    std::chrono::milliseconds limit;
    bool poisoned{};
};

class WindowsBatteryBus final : public BatteryBus {
public:
    std::vector<std::wstring> enumerate() override
    {
        std::vector<std::wstring> names;
        const auto devices = SetupDiGetClassDevsW(&GUID_DEVICE_BATTERY, nullptr, nullptr, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devices == INVALID_HANDLE_VALUE) return names;
        for (DWORD index = 0; index < 64; ++index) {
            SP_DEVICE_INTERFACE_DATA entry{sizeof(entry)};
            if (!SetupDiEnumDeviceInterfaces(devices, nullptr, &GUID_DEVICE_BATTERY, index, &entry)) break;
            DWORD size = 0;
            SetupDiGetDeviceInterfaceDetailW(devices, &entry, nullptr, 0, &size, nullptr);
            if (size < sizeof(SP_DEVICE_INTERFACE_DETAIL_DATA_W) || size > 64 * 1024) continue;
            std::vector<std::byte> buffer(size);
            auto* detail = reinterpret_cast<SP_DEVICE_INTERFACE_DETAIL_DATA_W*>(buffer.data());
            detail->cbSize = sizeof(*detail);
            if (SetupDiGetDeviceInterfaceDetailW(devices, &entry, detail, size, nullptr, nullptr)) names.emplace_back(detail->DevicePath);
        }
        SetupDiDestroyDeviceInfoList(devices);
        std::sort(names.begin(), names.end());
        return names;
    }

    std::unique_ptr<BatteryPort> open(const std::wstring& name) override
    {
        // Four requests that no driver completed are enough to stop asking; each of them keeps memory for good.
        if (WindowsBatteryPort::abandoned().load(std::memory_order_relaxed) >= 4) return nullptr;
        const auto file = CreateFileW(name.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED, nullptr);
        if (file == INVALID_HANDLE_VALUE) return nullptr;
        return std::make_unique<WindowsBatteryPort>(file, BatteryCollector::requestLimit);
    }
};

template<class In, class Out>
BatteryIoStatus ask(BatteryPort& port, unsigned long code, const In& input, Out& output, unsigned long& returned)
{
    const auto status = port.control(code, &input, sizeof(input), &output, sizeof(output), returned);
    return status == BatteryIoStatus::ok && returned < sizeof(output) ? BatteryIoStatus::failed : status;
}

BatteryOutcome outcome(BatteryIoStatus status)
{
    return status == BatteryIoStatus::gone ? BatteryOutcome::gone : status == BatteryIoStatus::timedOut ? BatteryOutcome::timedOut : BatteryOutcome::failed;
}

}

std::unique_ptr<BatteryBus> windowsBatteryBus() { return std::make_unique<WindowsBatteryBus>(); }

std::unique_ptr<BatteryPort> windowsBatteryPort(void* overlappedHandle, std::chrono::milliseconds limit)
{
    return std::make_unique<WindowsBatteryPort>(overlappedHandle, limit);
}

BatteryQuery readBattery(BatteryPort& port, bool withName)
{
    BatteryQuery result;
    unsigned long returned = 0;
    ULONG wait = 0, tag = 0;
    if (const auto status = ask(port, IOCTL_BATTERY_QUERY_TAG, wait, tag, returned); status != BatteryIoStatus::ok) {
        result.outcome = outcome(status);
        return result;
    }
    if (tag == 0) { result.outcome = BatteryOutcome::gone; return result; }
    BATTERY_QUERY_INFORMATION query{tag, BatteryInformation, 0};
    BATTERY_INFORMATION info{};
    if (const auto status = ask(port, IOCTL_BATTERY_QUERY_INFORMATION, query, info, returned); status != BatteryIoStatus::ok) {
        result.outcome = outcome(status);
        return result;
    }
    if (info.Capabilities & BATTERY_IS_SHORT_TERM) { result.outcome = BatteryOutcome::notABattery; return result; }
    BATTERY_WAIT_STATUS wanted{tag, 0, 0, 0, 0};
    BATTERY_STATUS status{};
    if (const auto answer = ask(port, IOCTL_BATTERY_QUERY_STATUS, wanted, status, returned); answer != BatteryIoStatus::ok) {
        result.outcome = outcome(answer);
        return result;
    }
    result.outcome = BatteryOutcome::read;
    auto& reading = result.reading;
    reading.onLine = (status.PowerState & BATTERY_POWER_ON_LINE) != 0;
    reading.critical = (status.PowerState & BATTERY_CRITICAL) != 0;
    reading.state = status.PowerState & BATTERY_CHARGING ? BatteryState::charging : status.PowerState & BATTERY_DISCHARGING ? BatteryState::discharging
        : reading.onLine ? BatteryState::notCharging : BatteryState::unknown;

    const bool relative = (info.Capabilities & BATTERY_CAPACITY_RELATIVE) != 0;
    const bool full = known(info.FullChargedCapacity) && info.FullChargedCapacity != 0;
    const bool design = known(info.DesignedCapacity) && info.DesignedCapacity != 0;
    const bool now = known(status.Capacity);
    if (full && now) {
        const double ratio = static_cast<double>(status.Capacity) / info.FullChargedCapacity;
        result.charge = ratio > 1.5 ? missing(SampleState::error) : value(std::min(100.0, 100.0 * status.Capacity / info.FullChargedCapacity));
    }
    // Relative capacities carry no unit, so nothing that needs milliwatt-hours or milliwatts is derived from them.
    const auto unitless = missing(SampleState::unsupported);
    if (relative) {
        reading.fullChargeWattHours = reading.designWattHours = reading.wearPercent = result.rate = unitless;
    } else {
        if (full) reading.fullChargeWattHours = value(info.FullChargedCapacity / 1000.);
        if (design) reading.designWattHours = value(info.DesignedCapacity / 1000.);
        if (full && design) {
            const double kept = static_cast<double>(info.FullChargedCapacity) / info.DesignedCapacity;
            reading.wearPercent = kept > 2 ? missing(SampleState::error)
                : value(std::max(0.0, 100.0 * (static_cast<double>(info.DesignedCapacity) - info.FullChargedCapacity) / info.DesignedCapacity));
        }
        if (status.Rate != BATTERY_UNKNOWN_RATE) {
            const double watts = std::abs(static_cast<double>(static_cast<LONG>(status.Rate))) / 1000;
            const bool moving = reading.state == BatteryState::charging || reading.state == BatteryState::discharging;
            if (watts > maximumWatts) result.rate = missing(SampleState::error);
            else if (!(moving && watts == 0)) result.rate = value(watts);
        }
    }
    if (info.CycleCount != 0) reading.cycleCount = value(info.CycleCount);

    if (reading.state == BatteryState::discharging) {
        query.InformationLevel = BatteryEstimatedTime;
        ULONG seconds = BATTERY_UNKNOWN_TIME;
        const bool answered = ask(port, IOCTL_BATTERY_QUERY_INFORMATION, query, seconds, returned) == BatteryIoStatus::ok;
        if (answered && seconds != BATTERY_UNKNOWN_TIME && seconds / 3600. <= maximumHours) reading.remainingSeconds = value(seconds);
        else if (!relative && now && result.rate.valid() && result.rate.value > 0) {
            const double hours = status.Capacity / 1000. / result.rate.value;
            if (hours <= maximumHours) reading.remainingSeconds = value(hours * 3600);
        }
    } else if (reading.state == BatteryState::charging && !relative && full && now && result.rate.valid() && result.rate.value > 0
        && info.FullChargedCapacity > status.Capacity) {
        const double hours = (info.FullChargedCapacity - status.Capacity) / 1000. / result.rate.value;
        if (hours <= maximumHours) reading.remainingSeconds = value(hours * 3600);
    }

    if (withName) {
        query.InformationLevel = BatteryDeviceName;
        std::array<wchar_t, 128> text{};
        if (port.control(IOCTL_BATTERY_QUERY_INFORMATION, &query, sizeof(query), text.data(), static_cast<unsigned long>(text.size() * sizeof(wchar_t)),
                returned) == BatteryIoStatus::ok && returned >= sizeof(wchar_t) && returned <= text.size() * sizeof(wchar_t)) {
            text.back() = 0;
            result.name = text.data();
        }
    }
    return result;
}

BatteryCollector::BatteryCollector(std::unique_ptr<BatteryBus> source) : bus(std::move(source)) {}

BatteryCollector::~BatteryCollector() = default;

void BatteryCollector::renew(std::chrono::steady_clock::time_point now)
{
    renewedAt = now;
    renewed = true;
    auto names = bus ? bus->enumerate() : std::vector<std::wstring>{};
    if (names.size() > maximumBatteries) names.resize(maximumBatteries);
    std::erase_if(devices, [&](const auto& item) { return std::find(names.begin(), names.end(), item.first) == names.end(); });
    for (const auto& name : names) {
        if (devices.contains(name)) continue;
        auto& device = devices[name];
        device.name = name;
        device.id = batteryId(name);
    }
}

std::vector<ResourceRecord> BatteryCollector::collect(std::chrono::steady_clock::time_point now)
{
    // Rounds count between the times samples began, which are a whole interval apart.
    const bool renewing = !renewed || roundDue(now - renewedAt, renewInterval);
    const auto due = renewing || (slowPath ? roundDue(now - readAt, slowInterval) : now >= readAt);
    if (!due) return records;
    if (renewing) renew(now);
    const auto began = std::chrono::steady_clock::now();
    readAt = now;
    for (auto it = devices.begin(); it != devices.end();) {
        auto& device = it->second;
        if (now < device.retryAt) { ++it; continue; }
        if (!device.port) {
            device.port = bus->open(device.name);
            if (!device.port) { device.retryAt = now + retryAfter; ++it; continue; }
        }
        const auto query = readBattery(*device.port, device.description.empty());
        if (query.outcome == BatteryOutcome::gone) { it = devices.erase(it); continue; }
        if (query.outcome == BatteryOutcome::notABattery) { device.visible = false; device.retryAt = now + renewInterval; ++it; continue; }
        auto& record = device.record;
        if (query.outcome != BatteryOutcome::read) {
            device.port.reset();
            device.retryAt = now + (query.outcome == BatteryOutcome::timedOut ? retryAfter : std::chrono::seconds(1));
            record.primary = record.secondary = missing(query.outcome == BatteryOutcome::timedOut ? SampleState::stale : SampleState::unavailable);
            record.battery = {};
            ++it;
            continue;
        }
        if (!query.name.empty()) device.description = query.name;
        device.visible = true;
        record.kind = ResourceKind::battery;
        record.id = device.id;
        record.description = device.description;
        record.primary = query.charge;
        record.secondary = query.rate;
        record.capacity = 100;
        record.battery = query.reading;
        ++it;
    }
    records.clear();
    for (auto& [name, device] : devices)
        if (device.visible) records.push_back(device.record);
    for (std::size_t i = 0; i < records.size(); ++i)
        records[i].title = records.size() == 1 ? L"Baterie" : L"Baterie " + std::to_wstring(i + 1);
    slowPath = std::chrono::steady_clock::now() - began > slowReadLimit;
    return records;
}

}
