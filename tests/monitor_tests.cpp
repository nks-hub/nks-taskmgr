#include "core/monitor.hpp"
#include "collectors/process_identity.hpp"
#include <windows.h>
#include <algorithm>
#include <iostream>
#include <stdexcept>
#include <vector>

namespace {
void require(bool condition, const char* message) { if (!condition) throw std::runtime_error(message); }

void latestSample()
{
    nks::SnapshotSlot<nks::ProcessSnapshot> slot;
    for (unsigned i = 1; i <= 3; ++i) {
        nks::ProcessSnapshot snapshot;
        snapshot.logicalProcessors = i;
        slot.publish(std::move(snapshot));
    }
    std::wstring error;
    std::uint64_t dropped = 99;
    auto latest = slot.take(error, &dropped);
    require(latest && latest->logicalProcessors == 3, "Mailbox queued old samples instead of retaining the newest");
    require(dropped == 2, "Mailbox did not count the overwritten samples");
    slot.publish(nks::ProcessSnapshot{});
    require(slot.take(error, &dropped) && dropped == 0, "Mailbox counted a sample that was never replaced");
    require(!slot.take(error), "Mailbox returned a consumed sample twice");
    slot.fail("Collection failed");
    require(!slot.take(error) && error == L"Collection failed", "Mailbox lost its error");
    slot.publish(nks::ProcessSnapshot{});
    require(slot.take(error) && error.empty(), "A successful sample did not clear its collection error");
    slot.publish(nks::ProcessSnapshot{}); slot.fail("Old selection"); slot.clear();
    require(!slot.take(error) && error.empty(), "Invalidation retained the old selection or error");
}

// Samples keep their interval from start to start, so a sample that took long does not push the following ones back
// by its own time. One that took most of the interval is still followed only three quarters of an interval later: a
// sample right behind it would measure a moment, and a window that looks every half interval would miss one of the two.
void sampleCadence()
{
    using namespace std::chrono_literals;
    using Clock = std::chrono::steady_clock;
    const auto began = Clock::time_point{} + 1h;
    require(nks::Monitor::nextSampleAt(began, began + 20ms, 1000ms) == began + 1000ms, "A quick sample moved the next one off its interval");
    require(nks::Monitor::nextSampleAt(began, began + 250ms, 1000ms) == began + 1000ms, "The time a sample took was added to the interval");
    require(nks::Monitor::nextSampleAt(began, began + 900ms, 1000ms) == began + 1650ms, "A sample follows right behind a slow one");
    require(nks::Monitor::nextSampleAt(began, began + 3s, 250ms) == began + 3187ms, "A sample longer than its interval is followed at once");
    require(nks::Monitor::nextSampleAt(began, began, 5000ms) == began + 5000ms, "A wait without a sample is not one interval long");
    for (const auto interval : {250ms, 1000ms, 2000ms, 5000ms})
        for (const auto took : {0ms, 100ms, 600ms, 4000ms})
            require(nks::Monitor::nextSampleAt(began, began + took, interval) - (began + took) > interval / 2,
                "Two samples can end within one look of a window that reads every half interval");
}

// In the background the whole process list is read by the sample nearest to five seconds after the last full read
// began, at every interval, also when that sample began a moment before its turn.
void backgroundCadence()
{
    using namespace std::chrono_literals;
    const auto due = [](std::chrono::milliseconds sinceFull, std::chrono::milliseconds interval) {
        return nks::Monitor::backgroundFullDue(sinceFull, interval);
    };
    require(!due(4000ms, 1000ms) && due(5000ms, 1000ms), "At 1000 ms the process list is not read by every fifth background sample");
    require(!due(2000ms, 2000ms) && due(4000ms, 2000ms), "At 2000 ms the process list is not read by every second background sample");
    require(!due(4750ms, 250ms) && due(5000ms, 250ms), "At 250 ms the process list is not read every five seconds in the background");
    require(due(5000ms, 5000ms), "At 5000 ms a background sample skipped the process list");
    require(due(3990ms, 2000ms) && due(4990ms, 1000ms) && due(4990ms, 250ms) && due(4990ms, 5000ms),
        "A sample that began a moment early pushed the full read to the next one");
}

void liveMonitor()
{
    using namespace std::chrono_literals;
    nks::Monitor monitor;
    monitor.setInterval(250);
    bool rejected = false;
    try { monitor.setInterval(0); } catch (const std::invalid_argument&) { rejected = true; }
    require(rejected && monitor.interval() == 250, "An invalid refresh interval changed the monitor cadence");
    monitor.setInterval(5000); monitor.setInterval(2000);
    rejected = false;
    try { monitor.setInterval(3000); } catch (const std::invalid_argument&) { rejected = true; }
    require(rejected && monitor.interval() == 2000, "The longer refresh intervals were not accepted exactly");
    monitor.setInterval(250);
    monitor.setPaused(true);
    monitor.start();
    std::this_thread::sleep_for(300ms);
    std::wstring processError, resourceError;
    require(!monitor.takeProcesses(processError) && !monitor.takeResources(resourceError), "A paused monitor published a sample");
    monitor.setPaused(false);
    std::shared_ptr<const nks::ProcessSnapshot> processes;
    std::shared_ptr<const nks::ResourceSnapshot> resources;
    const auto deadline = std::chrono::steady_clock::now() + 8s;
    while (std::chrono::steady_clock::now() < deadline) {
        if (auto sample = monitor.takeProcesses(processError)) processes = std::move(sample);
        if (auto sample = monitor.takeResources(resourceError)) resources = std::move(sample);
        require(processError.empty() && resourceError.empty(), "The live monitor reported a collection failure");
        if (processes && processes->systemCpuPercent.valid() && resources) break;
        std::this_thread::sleep_for(20ms);
    }
    require(processes && processes->systemCpuPercent.valid() && resources, "The monitor did not publish both streams after resuming");
    const auto own = std::find_if(processes->processes.begin(), processes->processes.end(), [](const auto& process) { return process.identity.pid == GetCurrentProcessId(); });
    require(own != processes->processes.end(), "The monitor did not retain the real process identity");
    // Builds with SystemBasicProcessInformation publish sequence numbers; older builds publish creation times.
    const auto kind = own->identity.generationKind;
    const auto expected = nks::queryProcessIdentity(GetCurrentProcess(), kind);
    require((kind == nks::GenerationKind::creationTime || kind == nks::GenerationKind::sequenceNumber) && own->identity.generation != 0
        && expected.state == nks::SampleState::valid && expected.identity.generation == own->identity.generation,
        "The monitor did not retain the real process identity");
    std::cout << "live monitor identity: " << (kind == nks::GenerationKind::sequenceNumber ? "sequence number" : "creation time")
        << " generation " << own->identity.generation << '\n';
    rejected = false;
    try { monitor.start(); } catch (const std::logic_error&) { rejected = true; }
    require(rejected, "Starting the same monitor twice created duplicate workers");
    monitor.stop();
    monitor.takeProcesses(processError); monitor.takeResources(resourceError);
    std::this_thread::sleep_for(300ms);
    require(!monitor.takeProcesses(processError) && !monitor.takeResources(resourceError), "A stopped monitor continued publishing samples");
}

// A long interval must hold the collector back, and a switch to a short one must wake it at once instead of after the old sleep.
void intervalCadence()
{
    using namespace std::chrono_literals;
    using Clock = std::chrono::steady_clock;
    nks::Monitor monitor;
    monitor.setInterval(1000);
    require(monitor.interval() == 1000, "The 1000 ms interval was not accepted");
    monitor.start();
    std::wstring error;
    const auto next = [&](Clock::duration limit) {
        std::shared_ptr<const nks::ProcessSnapshot> sample;
        for (const auto end = Clock::now() + limit; Clock::now() < end && !(sample = monitor.takeProcesses(error)); std::this_thread::sleep_for(10ms))
            require(error.empty(), "The monitor reported a collection failure");
        return sample;
    };
    require(static_cast<bool>(next(8s)), "No first process sample at the 1000 ms interval");
    // The first sample waits for the collector to start and the wait behind it follows from when it ended. The second
    // one is quick, so the wait behind it is one interval from when it began.
    require(static_cast<bool>(next(8s)), "No second process sample at the 1000 ms interval");

    // A new interval moves the waiting collector's deadline; samples already due are drained until they stop for 1.5 seconds.
    monitor.setInterval(5000);
    require(monitor.interval() == 5000, "The 5000 ms interval was not accepted");
    auto last = Clock::now();
    const auto settleLimit = last + 10s;
    while (Clock::now() - last < 1500ms) {
        require(Clock::now() < settleLimit, "Samples kept arriving after the interval was raised to 5000 ms");
        if (next(20ms)) last = Clock::now();
    }
    require(!static_cast<bool>(next(1200ms)), "A sample arrived well inside the 5000 ms interval");

    monitor.setInterval(250);
    require(static_cast<bool>(next(1500ms)), "Switching to 250 ms did not wake the collector sleeping on the 5000 ms interval");
    require(static_cast<bool>(next(1500ms)), "The 250 ms interval did not keep producing samples");
    monitor.stop();
}

// In the background the full process list arrives about every Monitor::backgroundProcessInterval while processor history keeps the 1 s cadence;
// returning to the foreground delivers a full list at once.
void backgroundMonitor()
{
    using namespace std::chrono_literals;
    using Clock = std::chrono::steady_clock;
    nks::Monitor monitor;
    monitor.start();
    std::wstring processError;
    const auto ready = Clock::now() + 8s;
    while (!monitor.takeProcesses(processError)) { require(Clock::now() < ready, "No initial process snapshot"); std::this_thread::sleep_for(20ms); }
    monitor.setBackground(true);
    while (monitor.takeHistory()) {}
    const auto started = Clock::now();
    unsigned full{}; std::size_t ownRows{};
    std::vector<std::int64_t> cpuTimes;
    const auto window = 2 * nks::Monitor::backgroundProcessInterval + 1500ms;
    while (Clock::now() - started < window) {
        if (auto sample = monitor.takeProcesses(processError)) {
            ++full; ownRows = sample->processes.size();
            require(sample->systemCpuPercent.valid(), "A background full snapshot lost system CPU");
        }
        while (auto batch = monitor.takeHistory()) {
            std::uint32_t cpuSeries{};
            for (const auto& definition : batch->definitions)
                if (definition.resourceId == L"cpu" && definition.channel == nks::HistoryChannel::primary) cpuSeries = definition.id;
            for (const auto& point : batch->points)
                if (point.series == cpuSeries) {
                    // The very first sample has nothing to compare with; on a busy machine it arrives after the queue was emptied above.
                    if (cpuTimes.empty() && point.metric.state == nks::SampleState::first) continue;
                    require(point.metric.valid(), "Background CPU history point was not valid"); cpuTimes.push_back(point.timeNs);
                }
        }
        require(processError.empty(), "Background collection reported an error");
        std::this_thread::sleep_for(20ms);
    }
    require(full >= 2 && full <= 3 && ownRows > 10, "Background mode did not slow full process reads to the background interval");
    require(cpuTimes.size() >= 10, "Background mode thinned the 1 s CPU history");
    for (std::size_t i = 1; i < cpuTimes.size(); ++i)
        require(cpuTimes[i] - cpuTimes[i - 1] < 1'600'000'000, "Background CPU history has a gap longer than 1.6 s");
    monitor.setBackground(false);
    const auto restored = Clock::now();
    std::shared_ptr<const nks::ProcessSnapshot> fresh;
    while (!(fresh = monitor.takeProcesses(processError))) { require(Clock::now() - restored < 900ms, "Foreground did not deliver a full list at once"); std::this_thread::sleep_for(5ms); }
    const auto latency = std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now() - restored).count();
    require(!fresh->processes.empty(), "The foreground snapshot had no processes");
    std::cout << "PASS background: " << full << " full process reads in " << std::chrono::duration_cast<std::chrono::milliseconds>(window).count() << " ms, " << cpuTimes.size() << " CPU history points, foreground list after " << latency << " ms\n";
    monitor.stop();
}
}

// The application starts its monitor paused, hands it its settings and resumes it. Nothing has been collected by
// then, so the first samples must not wait for a whole refresh interval.
void resumeAfterPausedStart()
{
    using namespace std::chrono_literals;
    using Clock = std::chrono::steady_clock;
    nks::Monitor monitor;
    monitor.setInterval(5000);
    monitor.setPaused(true);
    monitor.start();
    // Both collectors have seen the pause by now and wait out their interval.
    std::this_thread::sleep_for(400ms);
    std::wstring error;
    require(!monitor.takeProcesses(error) && !monitor.takeResources(error), "A monitor that started paused collected");
    monitor.setPaused(false);
    const auto resumed = Clock::now();
    bool processes = false, resources = false;
    while (!processes || !resources) {
        require(Clock::now() - resumed < 4000ms, "Resuming a monitor that started paused waited for the refresh interval");
        processes = processes || monitor.takeProcesses(error);
        resources = resources || monitor.takeResources(error);
        std::this_thread::sleep_for(10ms);
    }
    const auto first = std::chrono::duration_cast<std::chrono::milliseconds>(Clock::now() - resumed).count();
    // A resume after samples exist keeps their spacing: nothing new arrives right away.
    monitor.setPaused(true);
    std::this_thread::sleep_for(300ms);
    while (monitor.takeProcesses(error) || monitor.takeResources(error)) {}
    monitor.setPaused(false);
    std::this_thread::sleep_for(700ms);
    require(!monitor.takeProcesses(error) && !monitor.takeResources(error), "A later resume collected at once instead of at the next interval");
    std::cout << "PASS paused start: first process and resource samples " << first << " ms after resume at a 5000 ms interval\n";
}

int main()
{
    try {
        latestSample(); sampleCadence(); backgroundCadence(); liveMonitor(); intervalCadence(); backgroundMonitor(); resumeAfterPausedStart();
        std::cout << "Mailbox coalescing, pause, resume, real process identity and shutdown passed\n";
        return 0;
    } catch (const std::exception& error) {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
