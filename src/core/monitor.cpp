#include "monitor.hpp"
#include "collector_client.hpp"
#include "history_store.hpp"
#include "process_sampler.hpp"
#include <windows.h>
#include <stdexcept>

namespace nks {

Monitor::~Monitor() { stop(); }

void Monitor::setWakeEvent(void* event) noexcept
{
    std::lock_guard lock(wakeEventMutex);
    wakeEvent = event;
}

void Monitor::signalWake() noexcept
{
    std::lock_guard lock(wakeEventMutex);
    if (wakeEvent) SetEvent(static_cast<HANDLE>(wakeEvent));
}

void Monitor::start()
{
    if (started) throw std::logic_error("Monitor has already been started");
    started = true;
    try {
        processThread = std::jthread([this](std::stop_token stop) {
            SetThreadDescription(GetCurrentThread(), L"NKS process collector");
            try {
                CollectorClient collector(collector::Kind::processes);
                // System CPU deltas follow every read; process deltas only follow full reads.
                ProcessSampler sampler, systemSampler;
                std::chrono::steady_clock::time_point lastFull{};
                while (!stop.stop_requested()) {
                    auto resumeSeen = resumes();
                    const auto began = std::chrono::steady_clock::now();
                    if (!paused()) {
                        // This sample serves a resume that arrived since the line above; waiting for it again would
                        // put a second sample right behind this one.
                        resumeSeen = resumes();
                        sampledState.store(true);
                        try {
                            // Slack below one interval keeps the full read on the third tick despite timer jitter.
                            const bool systemOnly = background() && lastFull != std::chrono::steady_clock::time_point{}
                                && std::chrono::steady_clock::now() - lastFull < backgroundProcessInterval - std::chrono::milliseconds(interval() / 2);
                            auto sample = collector.processes(stop, systemOnly);
                            if (stop.stop_requested()) break;
                            auto processes = std::move(sample.processes);
                            auto system = sample;
                            sample.processes = std::move(processes);
                            systemSampler.apply(system);
                            try { history.append(system); } catch (const std::exception&) { history.failed(); }
                            if (const auto store = persistentHistory.load()) store->append(system);
                            if (systemOnly) { wait(stop, resumeSeen, began); continue; }
                            sampler.apply(sample);
                            sample.systemCpuPercent = system.systemCpuPercent; sample.systemKernelPercent = system.systemKernelPercent; sample.processors = system.processors;
                            sample.measurements.systemCpu = system.measurements.systemCpu; sample.measurements.logicalCpu = system.measurements.logicalCpu;
                            lastFull = sample.measuredAt;
                            processSlot.publish(std::move(sample));
                            signalWake();
                        } catch (const std::exception& error) {
                            try { history.appendGap(true, std::chrono::steady_clock::now()); } catch (const std::exception&) { history.failed(); }
                            processSlot.fail(error.what());
                        }
                    }
                    wait(stop, resumeSeen, began);
                }
            } catch (const std::exception& error) { processSlot.fail(error.what()); }
        });
        resourceThread = std::jthread([this](std::stop_token stop) {
            SetThreadDescription(GetCurrentThread(), L"NKS resource collector");
            try {
                CollectorClient collector(collector::Kind::resources);
                NetworkTransferTotals transfers;
                while (!stop.stop_requested()) {
                    auto resumeSeen = resumes();
                    const auto began = std::chrono::steady_clock::now();
                    if (!paused()) {
                        // This sample serves a resume that arrived since the line above; waiting for it again would
                        // put a second sample right behind this one.
                        resumeSeen = resumes();
                        sampledState.store(true);
                        ResourceOptions options{cpuSensorsState.load(), diskHealthState.load(), unverifiedControllersState.load()};
                        options.resetDiskHealth = options.diskHealth && diskHealthReset.exchange(false);
                        try {
                            auto sample = collector.resources(stop, options);
                            // A request that did not reach the collector leaves the failure recorded; it is asked again.
                            options.resetDiskHealth = false;
                            if (stop.stop_requested()) break;
                            transfers.apply(sample, std::chrono::duration_cast<std::chrono::nanoseconds>(
                                std::chrono::system_clock::now().time_since_epoch()).count());
                            try { history.append(sample); } catch (const std::exception&) { history.failed(); }
                            if (const auto store = persistentHistory.load()) store->append(sample);
                            resourceSlot.publish(std::move(sample));
                            signalWake();
                        } catch (const std::exception& error) {
                            if (options.resetDiskHealth) diskHealthReset.store(true);
                            try { history.appendGap(false, std::chrono::steady_clock::now()); } catch (const std::exception&) { history.failed(); }
                            resourceSlot.fail(error.what());
                        }
                    }
                    wait(stop, resumeSeen, began);
                }
            } catch (const std::exception& error) { resourceSlot.fail(error.what()); }
        });
    } catch (const std::system_error&) {
        stop();
        throw;
    } catch (const std::bad_alloc&) {
        stop();
        throw;
    }
}

void Monitor::stop()
{
    processThread.request_stop();
    resourceThread.request_stop();
    wake.notify_all();
    if (processThread.joinable()) processThread.join();
    if (resourceThread.joinable()) resourceThread.join();
}

std::uint64_t Monitor::resumes()
{
    std::lock_guard lock(waitMutex);
    return resumeVersion;
}

void Monitor::setPaused(bool value)
{
    bool first = false;
    {
        std::lock_guard lock(waitMutex);
        // Before the first sample there is no earlier one to keep a distance from, so nothing is gained by waiting.
        first = pausedState.exchange(value) && !value && !sampledState.load();
        if (first) ++resumeVersion;
    }
    if (first) wake.notify_all();
}

// resumeSeen was read before the caller looked at the pause, so a resume between that look and this wait is not missed.
// began is when the caller started the sample it has just finished.
void Monitor::wait(std::stop_token stop, std::uint64_t resumeSeen, std::chrono::steady_clock::time_point began)
{
    std::unique_lock lock(waitMutex);
    if (resumeVersion != resumeSeen) return;
    const auto ended = std::chrono::steady_clock::now();
    const auto version = wakeVersion;
    auto seenInterval = intervalVersion;
    // A new interval only moves the deadline: collecting at once would measure CPU over a few milliseconds and leave a spike.
    while (wake.wait_until(lock, stop, nextSampleAt(began, ended, std::chrono::milliseconds(interval())),
        [&] { return wakeVersion != version || intervalVersion != seenInterval || resumeVersion != resumeSeen; })) {
        if (wakeVersion != version || resumeVersion != resumeSeen) return;
        seenInterval = intervalVersion;
    }
}

void Monitor::setBackground(bool value)
{
    if (backgroundState.exchange(value) == value) return;
    { std::lock_guard lock(waitMutex); ++wakeVersion; }
    // Returning to the foreground collects a full process list immediately instead of after the next interval.
    wake.notify_all();
}

void Monitor::setInterval(unsigned milliseconds)
{
    if (milliseconds != 250 && milliseconds != 1000 && milliseconds != 2000 && milliseconds != 5000)
        throw std::invalid_argument("Refresh interval must be 250, 1000, 2000 or 5000 milliseconds");
    if (intervalMilliseconds.exchange(milliseconds) == milliseconds) return;
    // A sleeping collector would otherwise wait out the old, possibly five-second, interval.
    { std::lock_guard lock(waitMutex); ++intervalVersion; }
    wake.notify_all();
}

}
