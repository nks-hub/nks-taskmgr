#pragma once

#include "core/resource.hpp"
#include <chrono>
#include <map>
#include <memory>
#include <string>
#include <vector>

namespace nks {

/// How one request to a battery device ended. gone: the device is not there any more (removed, or the bay is empty).
/// timedOut: the device did not answer within the limit and the request was cancelled.
enum class BatteryIoStatus { ok, failed, gone, timedOut };

/// One open battery device, reduced to the control requests the battery class driver defines.
/// The Windows implementation sends every request overlapped and gives it a time limit; a request that does not finish
/// within the limit is cancelled and, if even that does not complete, its buffers are abandoned, never reused or freed,
/// so a driver that answers late cannot write into memory that was released.
class BatteryPort {
public:
    virtual ~BatteryPort() = default;
    virtual BatteryIoStatus control(unsigned long code, const void* input, unsigned long inputBytes,
        void* output, unsigned long outputBytes, unsigned long& returned) = 0;
};

enum class BatteryOutcome { read, notABattery, gone, failed, timedOut };

struct BatteryQuery {
    BatteryOutcome outcome{BatteryOutcome::failed};
    std::wstring name;
    Metric<double> charge{0, SampleState::unavailable, MetricSource::battery};
    Metric<double> rate{0, SampleState::unavailable, MetricSource::battery};
    BatteryReading reading;
};

/// Reads the charge, the rate, the remaining time, the wear and the cycle count of the battery behind the port. Short-term
/// batteries (a UPS) are not batteries of the machine and give notABattery. Every field that the driver does not report,
/// reports as the "unknown" constant or reports out of range is unavailable with its own state and never becomes zero.
BatteryQuery readBattery(BatteryPort& port, bool withName);

/// Finds the battery devices and opens them. The Windows implementation walks the battery device interfaces.
class BatteryBus {
public:
    virtual ~BatteryBus() = default;
    /// Device interface names of the batteries that are present, in a stable order.
    virtual std::vector<std::wstring> enumerate() = 0;
    virtual std::unique_ptr<BatteryPort> open(const std::wstring& name) = 0;
};

std::unique_ptr<BatteryBus> windowsBatteryBus();
/// A port over a file handle opened with FILE_FLAG_OVERLAPPED; it takes the handle over and closes it. limit is the time
/// one request may take before it is cancelled.
std::unique_ptr<BatteryPort> windowsBatteryPort(void* overlappedHandle, std::chrono::milliseconds limit);

/// Samples the batteries of the machine as resource records of kind battery; a machine without one gives an empty list.
///
/// The list of devices is renewed every 15 seconds, so a battery that is removed disappears from the records at the next
/// renewal and one that is inserted appears at it; a battery whose device vanishes in between is dropped at once. A read that
/// takes longer than slowReadLimit (the sum over all batteries) moves the reading to the slow path: the records are
/// then renewed only every slowInterval and the cached ones are returned in between.
///
/// What happens when ... : the computer sleeps in the middle of a read: the request is waited for with an interrupt-time
/// timeout, so it finishes or is cancelled after the resume and nothing is recorded across the gap; every value is read
/// anew after it, and the cached records are returned until then. The process is suspended: the same, the time limits end
/// the request after the process runs again. The state cannot be written: nothing of it is ever written, it lives in memory
/// and a restart starts with a fresh inventory. The caller's own time limit ends first: one request has a limit of
/// requestLimit and a device that times out is not asked again for retryAfter, so a sample takes at most
/// (maximumBatteries * requestLimit) in the worst case and normally some milliseconds; the whole read is skipped while all
/// devices are in their retry wait.
class BatteryCollector {
public:
    static constexpr std::size_t maximumBatteries = 4;
    static constexpr std::chrono::milliseconds requestLimit{250}, slowReadLimit{40};
    static constexpr std::chrono::seconds slowInterval{5}, renewInterval{15}, retryAfter{60};

    explicit BatteryCollector(std::unique_ptr<BatteryBus> bus = windowsBatteryBus());
    ~BatteryCollector();
    BatteryCollector(const BatteryCollector&) = delete;
    BatteryCollector& operator=(const BatteryCollector&) = delete;
    std::vector<ResourceRecord> collect(std::chrono::steady_clock::time_point now = std::chrono::steady_clock::now());
    /// True while the readings are renewed at the slow interval.
    bool slow() const noexcept { return slowPath; }

private:
    struct Device {
        std::wstring name, id, description;
        std::unique_ptr<BatteryPort> port;
        std::chrono::steady_clock::time_point retryAt{};
        bool visible{};
        ResourceRecord record;
    };
    void renew(std::chrono::steady_clock::time_point now);
    std::unique_ptr<BatteryBus> bus;
    std::map<std::wstring, Device> devices;
    std::vector<ResourceRecord> records;
    std::chrono::steady_clock::time_point renewedAt{}, readAt{};
    bool slowPath{}, renewed{};
};

}
