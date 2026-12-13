#include "process_sampler.hpp"

#include <algorithm>
#include <cmath>
#include <utility>

namespace nks {
namespace {

Metric<double> rate(std::uint64_t current, std::uint64_t before, double seconds, MetricSource source = MetricSource::nativeProcess)
{
    if (current < before)
        return {0, SampleState::gap, source};
    return {static_cast<double>(current - before) / seconds, SampleState::valid, source};
}

/// Gives the four extension rates one state: unavailable without the block, otherwise first or gap until a baseline matches.
void extensionRates(ProcessRecord& process, SampleState state)
{
    const Metric<double> value{0, process.extension.valid() ? state : SampleState::unavailable, MetricSource::processExtension};
    process.diskReadBytesPerSecond = process.diskWriteBytesPerSecond = process.networkBytesPerSecond = process.contextSwitchesPerSecond = value;
}

}

std::size_t ProcessSampler::IdentityHash::operator()(const ProcessIdentity& identity) const noexcept
{
    auto hash = std::hash<std::uint64_t>{}(identity.boot.low);
    hash ^= std::hash<std::uint64_t>{}(identity.boot.high) + 0x9e3779b9 + (hash << 6) + (hash >> 2);
    hash ^= std::hash<std::uint64_t>{}(identity.generation) + 0x9e3779b9 + (hash << 6) + (hash >> 2);
    hash ^= std::hash<std::uint32_t>{}(identity.pid) + static_cast<std::size_t>(identity.generationKind);
    return hash;
}

void ProcessSampler::remember(const ProcessSnapshot& snapshot)
{
    Baseline first;
    auto& value = previous ? *previous : first;
    value.processes.reserve(snapshot.processes.size());
    value.processors.reserve(snapshot.processors.size());
    const bool sameIdentities = value.processes.size() == snapshot.processes.size()
        && std::equal(value.processes.begin(), value.processes.end(), snapshot.processes.begin(),
            [](const auto& before, const auto& now) { return before.identity == now.identity; });
    std::optional<ProcessIndex> replacement;
    if (!sameIdentities) {
        // Prepare the index before changing counters so allocation failure preserves the old baseline.
        replacement.emplace(); replacement->reserve(snapshot.processes.size());
        for (std::size_t i = 0; i < snapshot.processes.size(); ++i) replacement->emplace(snapshot.processes[i].identity, i);
    }
    value.processes.resize(snapshot.processes.size());
    value.processors.resize(snapshot.processors.size());
    value.measuredAt = snapshot.measuredAt;
    value.logicalProcessors = snapshot.logicalProcessors;
    value.systemKernel100ns = snapshot.systemKernel100ns;
    value.systemUser100ns = snapshot.systemUser100ns;
    value.systemIdle100ns = snapshot.systemIdle100ns;
    value.processorState = snapshot.processorState;
    value.systemCpuObservedAtNs = snapshot.measurements.systemCpu.observedAtNs;
    value.logicalCpuObservedAtNs = snapshot.measurements.logicalCpu.observedAtNs;
    value.systemMemoryObservedAtNs = snapshot.measurements.systemMemory.observedAtNs;
    for (std::size_t i = 0; i < snapshot.processes.size(); ++i) {
        const auto& process = snapshot.processes[i];
        const auto& counters = process.counters;
        value.processes[i] = {process.identity, counters.kernel100ns, counters.user100ns, counters.readIoBytes, counters.writeIoBytes,
            process.extension, networkWindows[i]};
    }
    for (std::size_t i = 0; i < snapshot.processors.size(); ++i) {
        const auto& processor = snapshot.processors[i];
        value.processors[i] = {processor.group, processor.index, processor.kernel100ns, processor.user100ns, processor.idle100ns};
    }
    if (replacement) processIndex.swap(*replacement);
    if (!previous) previous = std::move(first);
}

void ProcessSampler::apply(ProcessSnapshot& snapshot)
{
    const auto observed = measurementTime(snapshot.measuredAt);
    const auto beforeObserved = previous ? measurementTime(previous->measuredAt) : 0;
    auto& metadata = snapshot.measurements;
    metadata.processCpu = measurementMetadata(MeasurementUnit::percent, MeasurementNormalization::wholeMachine,
        MeasurementBasis::elapsedDelta, observed, beforeObserved, snapshot.logicalProcessors);
    metadata.processIo = measurementMetadata(MeasurementUnit::bytesPerSecond, MeasurementNormalization::none,
        MeasurementBasis::elapsedDelta, observed, beforeObserved);
    metadata.processMemory = measurementMetadata(MeasurementUnit::bytes, MeasurementNormalization::none,
        MeasurementBasis::gauge, observed, beforeObserved);
    metadata.systemCpu = measurementMetadata(MeasurementUnit::percent, MeasurementNormalization::wholeMachine,
        MeasurementBasis::counterRatio, metadata.systemCpu.observedAtNs, previous ? previous->systemCpuObservedAtNs : 0);
    metadata.logicalCpu = measurementMetadata(MeasurementUnit::percent, MeasurementNormalization::logicalProcessor,
        MeasurementBasis::counterRatio, metadata.logicalCpu.observedAtNs, previous ? previous->logicalCpuObservedAtNs : 0);
    metadata.systemMemory = measurementMetadata(MeasurementUnit::bytes, MeasurementNormalization::none,
        MeasurementBasis::gauge, metadata.systemMemory.observedAtNs, previous ? previous->systemMemoryObservedAtNs : 0);
    snapshot.systemCpuPercent = snapshot.systemKernelPercent = {0, SampleState::first, MetricSource::processorTime};
    for (auto& processor : snapshot.processors) processor.cpuPercent = {0, SampleState::first, MetricSource::processorTime};
    networkWindows.resize(snapshot.processes.size());
    for (std::size_t i = 0; i < snapshot.processes.size(); ++i) {
        auto& process = snapshot.processes[i];
        process.cpuPercent = {};
        process.readIoBytesPerSecond = {};
        process.writeIoBytesPerSecond = {};
        extensionRates(process, SampleState::first);
        // Unless an earlier window continues below, the network window of the process starts with this snapshot.
        networkWindows[i] = {process.extension.networkBytes, snapshot.measuredAt, process.networkBytesPerSecond};
    }
    if (!previous) {
        remember(snapshot);
        return;
    }
    const auto intervalNs = std::chrono::duration_cast<std::chrono::nanoseconds>(snapshot.measuredAt - previous->measuredAt).count();
    const auto seconds = static_cast<double>(intervalNs) / 1'000'000'000.;
    if (seconds <= 0 || seconds > 30 || snapshot.logicalProcessors == 0
        || snapshot.logicalProcessors != previous->logicalProcessors) {
        for (auto& process : snapshot.processes) {
            process.cpuPercent.state = SampleState::gap;
            process.readIoBytesPerSecond.state = SampleState::gap;
            process.writeIoBytesPerSecond.state = SampleState::gap;
            extensionRates(process, SampleState::gap);
        }
        snapshot.systemCpuPercent.state = snapshot.systemKernelPercent.state = SampleState::gap;
        for (auto& processor : snapshot.processors) processor.cpuPercent.state = SampleState::gap;
        remember(snapshot);
        return;
    }
    setMeasurementInterval(metadata.processCpu, intervalNs, true);
    setMeasurementInterval(metadata.processIo, intervalNs, true);

    for (std::size_t i = 0; i < snapshot.processes.size(); ++i) {
        auto& process = snapshot.processes[i];
        if (process.identity.generationKind == GenerationKind::missing)
            continue;
        const auto match = processIndex.find(process.identity);
        if (match == processIndex.end())
            continue;
        const auto& before = previous->processes[match->second];
        const auto& now = process.counters;
        if (now.kernel100ns < before.kernel100ns || now.user100ns < before.user100ns) {
            process.cpuPercent.state = SampleState::gap;
        } else {
            const auto ticks = static_cast<long double>(now.kernel100ns - before.kernel100ns)
                + static_cast<long double>(now.user100ns - before.user100ns);
            const auto percent = static_cast<double>(ticks / 10000000.L / seconds / snapshot.logicalProcessors * 100.L);
            process.cpuPercent = {std::clamp(percent, 0.0, 100.0), SampleState::valid, MetricSource::nativeProcess};
        }
        process.readIoBytesPerSecond = rate(now.readIoBytes, before.readIoBytes, seconds);
        process.writeIoBytesPerSecond = rate(now.writeIoBytes, before.writeIoBytes, seconds);
        // A block that only now became readable has no earlier counter to subtract, so its rates stay at first.
        const auto& extension = process.extension;
        if (!extension.valid() || !before.extension.valid()) continue;
        const auto source = MetricSource::processExtension;
        process.diskReadBytesPerSecond = rate(extension.diskReadBytes, before.extension.diskReadBytes, seconds, source);
        process.diskWriteBytesPerSecond = rate(extension.diskWriteBytes, before.extension.diskWriteBytes, seconds, source);
        process.contextSwitchesPerSecond = rate(extension.contextSwitches, before.extension.contextSwitches, seconds, source);
        const auto window = std::chrono::duration<double>(snapshot.measuredAt - before.network.startedAt).count();
        if (snapshot.measuredAt - before.network.startedAt < networkWindow) {
            networkWindows[i] = before.network;
            process.networkBytesPerSecond = before.network.rate;
        } else {
            process.networkBytesPerSecond = networkWindows[i].rate = rate(extension.networkBytes, before.network.bytes, window, source);
        }
    }

    if (snapshot.processorState == SampleState::valid && previous->processorState == SampleState::valid
        && snapshot.systemKernel100ns >= previous->systemKernel100ns
        && snapshot.systemUser100ns >= previous->systemUser100ns
        && snapshot.systemIdle100ns >= previous->systemIdle100ns) {
        const auto elapsed = static_cast<long double>(snapshot.systemKernel100ns - previous->systemKernel100ns)
            + static_cast<long double>(snapshot.systemUser100ns - previous->systemUser100ns);
        const auto idle = static_cast<long double>(snapshot.systemIdle100ns - previous->systemIdle100ns);
        // Kernel time includes the idle time, so the kernel share is the kernel time less idle.
        const auto kernel = static_cast<long double>(snapshot.systemKernel100ns - previous->systemKernel100ns);
        if (elapsed > 0 && idle <= elapsed) {
            snapshot.systemCpuPercent = {static_cast<double>((elapsed - idle) / elapsed * 100.L), SampleState::valid, MetricSource::processorTime};
            snapshot.systemKernelPercent = idle <= kernel
                ? Metric<double>{static_cast<double>((kernel - idle) / elapsed * 100.L), SampleState::valid, MetricSource::processorTime}
                : Metric<double>{0, SampleState::gap, MetricSource::processorTime};
        }
        else
            snapshot.systemCpuPercent.state = snapshot.systemKernelPercent.state = SampleState::gap;
    } else {
        snapshot.systemCpuPercent.state = snapshot.systemKernelPercent.state = snapshot.processorState == SampleState::valid
            && previous->processorState == SampleState::valid ? SampleState::gap : SampleState::unavailable;
    }
    bool invalidLogicalDelta = snapshot.processors.size() != previous->processors.size();
    for (std::size_t i = 0; i < snapshot.processors.size(); ++i) {
        auto& now = snapshot.processors[i];
        if (i >= previous->processors.size()) continue;
        const auto& before = previous->processors[i];
        if (now.group != before.group || now.index != before.index) {
            now.cpuPercent.state = SampleState::gap; invalidLogicalDelta = true; continue;
        }
        if (now.kernel100ns < before.kernel100ns || now.user100ns < before.user100ns || now.idle100ns < before.idle100ns) {
            now.cpuPercent.state = SampleState::gap; invalidLogicalDelta = true; continue;
        }
        const auto elapsed = static_cast<long double>(now.kernel100ns - before.kernel100ns) + now.user100ns - before.user100ns;
        const auto idle = static_cast<long double>(now.idle100ns - before.idle100ns);
        // A stationary core has no local ratio; it contributes no delta to the valid aggregate.
        if (idle > elapsed) invalidLogicalDelta = true;
        now.cpuPercent = elapsed > 0 && idle <= elapsed
            ? Metric<double>{static_cast<double>((elapsed - idle) / elapsed * 100.L), SampleState::valid, MetricSource::processorTime}
            : Metric<double>{0, SampleState::gap, MetricSource::processorTime};
    }
    if (snapshot.systemCpuPercent.valid() && invalidLogicalDelta)
        snapshot.systemCpuPercent.state = snapshot.systemKernelPercent.state = SampleState::gap;
    // A processor-time ratio covers exactly the span between the two reads that produced it.
    if (snapshot.systemCpuPercent.valid()) setMeasurementInterval(metadata.systemCpu, metadata.systemCpu.cadenceNs, true);
    if (!invalidLogicalDelta && !snapshot.processors.empty()) setMeasurementInterval(metadata.logicalCpu, metadata.logicalCpu.cadenceNs, true);
    remember(snapshot);
}

}
