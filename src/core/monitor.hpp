#pragma once

#include "process.hpp"
#include "resource.hpp"
#include "history_stream.hpp"
#include <algorithm>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <memory>
#include <mutex>
#include <thread>
#include <utility>

namespace nks {

namespace history { class HistoryStore; }

template<class T>
struct SnapshotSlot {
    std::mutex mutex;
    std::shared_ptr<const T> latest;
    std::wstring error;
    std::uint64_t overwritten{};

    void publish(T snapshot) {
        auto value = std::make_shared<const T>(std::move(snapshot));
        std::lock_guard lock(mutex);
        if (latest) ++overwritten;
        latest = std::move(value);
        error.clear();
    }
    void fail(const std::string& message) {
        std::lock_guard lock(mutex);
        error.assign(message.begin(), message.end());
    }
    // *dropped receives the snapshots published and replaced since the previous take.
    std::shared_ptr<const T> take(std::wstring& failure, std::uint64_t* dropped = nullptr) {
        std::lock_guard lock(mutex);
        failure = error;
        const auto lost = std::exchange(overwritten, 0);
        if (dropped) *dropped = lost;
        return std::exchange(latest, {});
    }
    void clear() {
        std::lock_guard lock(mutex);
        latest.reset(); error.clear(); overwritten = 0;
    }
};

class Monitor {
public:
    ~Monitor();
    void start();
    void stop();
    /// Resuming a monitor that has not collected anything yet, because it was started paused, collects at once.
    /// Later resumes keep the spacing of the samples and collect at the next interval.
    void setPaused(bool value);
    bool paused() const { return pausedState.load(); }
    void setInterval(unsigned milliseconds);
    unsigned interval() const { return intervalMilliseconds.load(); }
    void setCpuSensors(bool value) noexcept { cpuSensorsState.store(value); }
    /// read switches the health and temperature of disks on or off; unverifiedControllers extends it past the verified drivers.
    /// Switching the reading from off to on also asks the collector to forget a recorded failure. One thread calls this.
    void setDiskHealth(bool read, bool unverifiedControllers) noexcept
    {
        // The request to forget is in place before the reading shows as on, so no sample sees one without the other.
        diskHealthReset.store(diskHealthResetPending(diskHealthReset.load(), diskHealthState.load(), read));
        diskHealthState.store(read);
        unverifiedControllersState.store(unverifiedControllers);
    }
    /// While the window is in the background the full process list is read about every 5 s; processor
    /// times and memory keep the regular interval, so the shared CPU and memory history stays continuous.
    void setBackground(bool value);
    bool background() const { return backgroundState.load(); }
    static constexpr std::chrono::milliseconds backgroundProcessInterval{5000};
    /// Whether a background sample that begins sinceFull after the last full read began reads the whole process list.
    /// Samples begin a whole interval apart, so the one nearest to backgroundProcessInterval after the last full read
    /// does, the earlier one of two that are equally near. A tenth of an interval covers a sample that began a moment
    /// sooner than its turn.
    static bool backgroundFullDue(std::chrono::steady_clock::duration sinceFull, std::chrono::milliseconds interval)
    {
        return sinceFull >= backgroundProcessInterval - interval / 2 - interval / 10;
    }
    /// When the sample after one that began and ended at the given times is due: one interval after that one began,
    /// so the time a sample takes does not stretch the interval, but no sooner than three quarters of an interval
    /// after it ended. A sample right behind a slow one would measure only a moment, and a reader that looks every
    /// half interval would find two samples at once and show only the later one.
    static std::chrono::steady_clock::time_point nextSampleAt(std::chrono::steady_clock::time_point began,
        std::chrono::steady_clock::time_point ended, std::chrono::milliseconds interval)
    {
        return (std::max)(began + interval, ended + interval * 3 / 4);
    }
    std::shared_ptr<const ProcessSnapshot> takeProcesses(std::wstring& error, std::uint64_t* dropped = nullptr) { return processSlot.take(error, dropped); }
    std::shared_ptr<const ResourceSnapshot> takeResources(std::wstring& error) { return resourceSlot.take(error); }
    /// The Win32 event is set after every published process or resource sample, so a reader need not poll to learn that
    /// data is waiting. The caller owns the event; passing null detaches it, and once this returns no thread touches the old handle.
    void setWakeEvent(void* event) noexcept;
    std::unique_ptr<HistoryBatch> takeHistory() { return history.take(); }
    void historyDeliveryFailed() noexcept { history.failed(); }
    /// Every sample that reaches the in-memory history is also given to this store; null detaches it.
    void setHistoryStore(std::shared_ptr<history::HistoryStore> store) noexcept { persistentHistory.store(std::move(store)); }

private:
    void signalWake() noexcept;
    void wait(std::stop_token stop, std::uint64_t resumeSeen, std::chrono::steady_clock::time_point began);
    std::uint64_t resumes();
    SnapshotSlot<ProcessSnapshot> processSlot;
    SnapshotSlot<ResourceSnapshot> resourceSlot;
    HistoryStream history;
    std::atomic<std::shared_ptr<history::HistoryStore>> persistentHistory;
    std::atomic<bool> pausedState{}, sampledState{};
    std::atomic<bool> cpuSensorsState{};
    std::atomic<bool> diskHealthState{true}, unverifiedControllersState{}, diskHealthReset{};
    std::atomic<bool> backgroundState{};
    std::uint64_t wakeVersion{}, intervalVersion{}, resumeVersion{};
    std::atomic<unsigned> intervalMilliseconds{1000};
    bool started{};
    std::mutex waitMutex;
    std::mutex wakeEventMutex;
    void* wakeEvent{};
    std::condition_variable_any wake;
    std::jthread processThread, resourceThread;
};

}
