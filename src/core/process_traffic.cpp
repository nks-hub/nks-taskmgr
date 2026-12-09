#include "process_traffic.hpp"
#include <algorithm>
#include <cmath>
#include <iterator>
#include <limits>

namespace nks {
namespace {
bool add(std::uint64_t& value, std::uint64_t amount = 1) {
    const bool overflow = amount > UINT64_MAX - value;
    value += (std::min)(amount, UINT64_MAX - value); return overflow;
}
constexpr std::int64_t reorderDelayNs = 2'000'000'000;
// Loss polling (1 s) and the reorder delay bound when a committed window, network or disk, can still be revoked: evidence
// against it carries a timestamp at or before the window and arrives with its peers.
constexpr std::int64_t settledWindows = 10;
// Pending entries searched for a same-PID merge target; bounds the per-event cost at about 14 000 events/s.
constexpr std::size_t mergeScan = 64;
bool attributed(ProcessTrafficAttribution value) {
    return value == ProcessTrafficAttribution::issuingThreadOwner || value == ProcessTrafficAttribution::direct;
}
}

void ProcessTrafficStore::initialize(std::int64_t value)
{
    invalidate(false); add(info.evictedSamples, history.size()); history.clear(); frequency = value;
    newestQpc = newestObservedQpc = epochFloorQpc = nextInitiationSweep = -1;
    info.diskState = info.networkState = info.identityProviderState = SampleState::unavailable;
}
void ProcessTrafficStore::providers(SampleState disk, SampleState network, SampleState identity)
{
    info.diskState = disk; info.networkState = network; info.identityProviderState = identity;
}
void ProcessTrafficStore::dropped(const ProcessTrafficObservation& observation)
{
    add(info.pendingDropped, observation.operations); add(info.unknownEvents, observation.operations); add(info.unknownBytes, observation.bytes);
}
void ProcessTrafficStore::observe(ProcessTrafficObservation observation, const EventIdentityIndex& identities)
{
    if (frequency <= 0 || observation.qpc < 0 || observation.observedAtNs <= 0 || info.attributionEpoch == UINT64_MAX) { dropped(observation); return; }
    const bool disk = observation.source == ProcessTrafficSource::physicalDisk && observation.irp;
    if (disk && metadataIsLate(observation.qpc)) { invalidate(true); dropped(observation); return; }
    newestObservedQpc = (std::max)(newestObservedQpc, observation.qpc);
    if (disk && (observation.qpc <= epochFloorQpc || !diskCompletion(observation))) { dropped(observation); return; }
    const auto epoch = info.attributionEpoch;
    drain(observation.observedAtNs, identities);
    if (epoch != info.attributionEpoch) { dropped(observation); return; }
    observation.firstQpc = observation.qpc; observation.operations = 1;
    // Sends of one PID in one window share its newest entry, so bursts of several interleaved processes do not overflow the
    // queue. The same owner at both ends proves one generation held the PID for the whole span.
    if (observation.source != ProcessTrafficSource::physicalDisk) {
        const auto window = observation.qpc / frequency;
        std::size_t scanned = 0;
        for (auto it = pending.rbegin(); it != pending.rend() && scanned < mergeScan; ++it, ++scanned) {
            auto& entry = *it;
            if (entry.source == ProcessTrafficSource::physicalDisk) continue;
            if (entry.qpc / frequency < window) break;
            if (entry.source != observation.source || entry.direction != observation.direction || entry.pidOrTid != observation.pidOrTid
                || entry.ipv6 != observation.ipv6) continue;
            if (entry.qpc <= observation.qpc && entry.firstQpc / frequency == window
                && entry.bytes <= UINT32_MAX - observation.bytes && entry.operations < UINT32_MAX
                && identities.processOwnerAt(entry.pidOrTid, entry.firstQpc).creationTime == identities.processOwnerAt(observation.pidOrTid, observation.qpc).creationTime) {
                entry.bytes += observation.bytes; entry.qpc = observation.qpc; ++entry.operations;
                entry.observedAtNs = (std::max)(entry.observedAtNs, observation.observedAtNs);
                return;
            }
            break;
        }
    }
    // A full queue loses only this event: 2 s of a fast SSD's completions (80 000/s) do not fit the shared event budget, and
    // a disk storm must not take network attribution with it.
    bool queued = pending.size() < (observation.source == ProcessTrafficSource::physicalDisk ? maximumDiskPending : maximumPending);
    if (queued) {
        try { pending.push_back(observation); }
        catch (const std::bad_alloc&) { queued = false; }
    }
    if (!queued) {
        dropped(observation);
        if (disk) { completions.erase({observation.irp, observation.qpc}); closeDropped(observation.irp, observation.qpc); }
        return;
    }
    if (observation.source == ProcessTrafficSource::physicalDisk) info.diskState = SampleState::gap;
    else info.networkState = SampleState::gap;
}

void ProcessTrafficStore::expireInitiations(bool full)
{
    const auto horizon = newestObservedQpc - maximumInitiationAgeSeconds * frequency;
    if (!full && horizon <= nextInitiationSweep) return;
    nextInitiationSweep = newestObservedQpc;
    // A completion that still arrives for an expired INIT stays unknown; only the stale INIT is lost.
    add(info.pendingDropped, std::erase_if(initiations, [horizon](const auto& entry) { return entry.first.second < horizon; }));
}

bool ProcessTrafficStore::evidenceRoom()
{
    expireInitiations(initiations.size() + completions.size() >= maximumDiskEvidence);
    return initiations.size() + completions.size() < maximumDiskEvidence;
}

std::int64_t ProcessTrafficStore::previousCompletion(std::uint64_t irp, std::int64_t qpc) const
{
    std::int64_t previous = -1;
    const auto closed = closedDiskIrps.find(irp);
    if (closed != closedDiskIrps.end() && closed->second < qpc) previous = closed->second;
    const auto next = completions.lower_bound({irp, qpc});
    if (next != completions.begin() && std::prev(next)->first.first == irp) previous = (std::max)(previous, std::prev(next)->first.second);
    return previous;
}

bool ProcessTrafficStore::closeIrp(std::uint64_t irp, std::int64_t qpc)
{
    if (const auto closed = closedDiskIrps.find(irp); closed != closedDiskIrps.end()) { closed->second = (std::max)(closed->second, qpc); return true; }
    if (closedDiskIrps.size() == maximumClosedDiskIrps) {
        // Only a timestamp the committed watermark covers may go: metadataIsLate rejects any INIT at or before it.
        const auto covered = std::find_if(closedDiskIrps.begin(), closedDiskIrps.end(), [this](const auto& entry) { return entry.second <= newestQpc; });
        if (covered == closedDiskIrps.end()) return false;
        closedDiskIrps.erase(covered);
    }
    closedDiskIrps.emplace(irp, qpc); return true;
}

void ProcessTrafficStore::closeDropped(std::uint64_t irp, std::int64_t qpc)
{
    // The completion still ends its IRP's operation: the INITs only it could pair with go, and the closed timestamp keeps
    // older INITs (also late ones) away from later completions, so an INIT of a dropped operation never finds an owner.
    initiations.erase(initiations.upper_bound({irp, previousCompletion(irp, qpc)}), initiations.upper_bound({irp, qpc}));
    try { if (closeIrp(irp, qpc)) return; }
    catch (const std::bad_alloc&) {}
    invalidate(false);
}

void ProcessTrafficStore::diskInitiated(ProcessDiskInitiation initiation, const EventIdentityIndex& identities)
{
    if (frequency <= 0 || initiation.qpc < 0 || initiation.observedAtNs <= 0 || !initiation.irp || !initiation.issuingTid
        || (initiation.direction != ProcessTrafficDirection::read && initiation.direction != ProcessTrafficDirection::write)
        || info.attributionEpoch == UINT64_MAX) { invalidate(false); add(info.pendingDropped); return; }
    if (metadataIsLate(initiation.qpc)) { invalidate(true); add(info.pendingDropped); return; }
    newestObservedQpc = (std::max)(newestObservedQpc, initiation.qpc);
    if (initiation.qpc <= epochFloorQpc) { add(info.pendingDropped); return; }
    const DiskKey key{initiation.irp, initiation.qpc};
    if (initiations.contains(key)) { invalidate(true); add(info.pendingDropped); return; }
    // An INIT at or before a dropped completion of its IRP belongs to an operation that is already over.
    const auto closed = closedDiskIrps.find(initiation.irp);
    bool stored = (closed == closedDiskIrps.end() || closed->second < initiation.qpc) && evidenceRoom();
    if (stored) {
        try { initiations.emplace(key, initiation); }
        catch (const std::bad_alloc&) { stored = false; }
    }
    // Without its INIT the completion finds none after the IRP's previous completion and stays unknown.
    if (!stored) add(info.pendingDropped);
    drain(initiation.observedAtNs, identities);
}

bool ProcessTrafficStore::diskCompletion(const ProcessTrafficObservation& observation)
{
    if (observation.direction != ProcessTrafficDirection::read && observation.direction != ProcessTrafficDirection::write) {
        invalidate(true); return false;
    }
    const DiskKey key{observation.irp, observation.qpc};
    if (completions.contains(key)) { invalidate(true); return false; }
    if (evidenceRoom()) {
        try { completions.emplace(key, observation.direction); return true; }
        catch (const std::bad_alloc&) {}
    }
    closeDropped(observation.irp, observation.qpc); return false;
}

bool ProcessTrafficStore::diskCandidate(const ProcessTrafficObservation& observation, const EventIdentityIndex& identities,
    EventIdentityCandidate& candidate, DiskKey& usedInit)
{
    if (!completions.contains({observation.irp, observation.qpc})) return false;
    const auto previous = previousCompletion(observation.irp, observation.qpc);
    const ProcessDiskInitiation* initiation = nullptr;
    // Observed completions delimit reuse even before either operation leaves the 2 s queue.
    for (auto it = initiations.lower_bound({observation.irp, previous});
        it != initiations.end() && it->first.first == observation.irp && it->first.second <= observation.qpc; ++it) {
        if (it->first.second <= previous || it->first.second == observation.qpc || initiation) { invalidate(true); return false; }
        initiation = &it->second;
    }
    if (!initiation) return true;
    if (initiation->direction != observation.direction) { invalidate(true); return false; }
    usedInit = {observation.irp, initiation->qpc};
    candidate = identities.threadOwnerAt(initiation->issuingTid, initiation->qpc);
    return true;
}

void ProcessTrafficStore::consumeDiskEvidence(const ProcessTrafficObservation& observation, const DiskKey& usedInit)
{
    if (usedInit.first) initiations.erase(usedInit);
    completions.erase({observation.irp, observation.qpc});
    if (!closeIrp(observation.irp, observation.qpc)) invalidate(false);
}

void ProcessTrafficStore::drain(std::int64_t nowNs, const EventIdentityIndex& identities, bool finish)
{
    while (!pending.empty()) {
        const auto observation = pending.front();
        if (!finish && (nowNs < observation.observedAtNs || nowNs - observation.observedAtNs < reorderDelayNs)) break;
        pending.pop_front();
        EventIdentityCandidate candidate;
        DiskKey usedInit{};
        auto attribution = ProcessTrafficAttribution::correlated;
        if (observation.source == ProcessTrafficSource::physicalDisk && observation.irp) {
            if (!diskCandidate(observation, identities, candidate, usedInit)) { dropped(observation); continue; }
            attribution = ProcessTrafficAttribution::issuingThreadOwner;
        } else if (observation.source == ProcessTrafficSource::physicalDisk) candidate = identities.threadAt(observation.pidOrTid, observation.qpc);
        else {
            // The TCP/UDP payload PID names the endpoint owner; the ledger proves which generation held that PID.
            candidate = identities.processOwnerAt(observation.pidOrTid, observation.qpc);
            // Generations never overlap, so one owner at both ends of a merged entry owned all of it.
            if (observation.firstQpc >= 0 && observation.firstQpc != observation.qpc
                && identities.processOwnerAt(observation.pidOrTid, observation.firstQpc).creationTime != candidate.creationTime) candidate = {};
            attribution = ProcessTrafficAttribution::direct;
        }
        // A sample the history or the budget cannot take loses only this event.
        try { commit(observation, candidate, attribution); }
        catch (const std::bad_alloc&) { dropped(observation); }
        // Its completion still ends the IRP's operation; without that record later pairing would be unsound.
        try { if (observation.source == ProcessTrafficSource::physicalDisk && observation.irp) consumeDiskEvidence(observation, usedInit); }
        catch (const std::bad_alloc&) { invalidate(false); }
    }
}
bool ProcessTrafficStore::commit(const ProcessTrafficObservation& observation, EventIdentityCandidate candidate, ProcessTrafficAttribution attribution)
{
    if (sequence == UINT64_MAX) { dropped(observation); return false; }
    const auto start = observation.qpc / frequency * frequency;
    if (start > INT64_MAX - frequency) { dropped(observation); return false; }
    const bool unknown = !candidate.creationTime;
    if (unknown) attribution = ProcessTrafficAttribution::unknown;
    const auto pid = unknown && observation.source != ProcessTrafficSource::physicalDisk ? observation.pidOrTid : candidate.pid;
    // Unresolved observations never collapse several PID lifetimes into one process row.
    const Key key{info.attributionEpoch, start, pid, candidate.creationTime, observation.source, observation.direction,
        observation.ipv6, attribution, unknown ? sequence + 1 : 0, observation.device};
    auto found = history.find(key);
    if (found == history.end()) {
        if (history.size() == maximumSamples) {
            // The oldest sample nothing can revoke any more makes room; while every sample still can, only this event is lost.
            const auto settled = (std::max)(newestQpc, observation.qpc) - settledWindows * frequency;
            const auto victim = std::find_if(history.begin(), history.end(), [settled](const auto& entry) {
                const auto& old = entry.second.sample;
                return !entry.second.revocationPending && (!attributed(old.attribution) || old.endQpc <= settled);
            });
            if (victim == history.end()) { dropped(observation); return false; }
            history.erase(victim); add(info.evictedSamples);
        }
        ProcessTrafficSample sample;
        sample.sampleId = ++sequence; sample.startQpc = start; sample.endQpc = start + frequency;
        sample.pid = pid; sample.generation = candidate.creationTime;
        sample.identityKind = unknown ? GenerationKind::missing : GenerationKind::creationTime;
        sample.attribution = attribution;
        if (attributed(attribution)) sample.identityState = SampleState::valid;
        sample.source = observation.source; sample.direction = observation.direction; sample.attributionEpoch = info.attributionEpoch;
        sample.device = observation.device;
        if (observation.ipv6) sample.flags |= trafficIpv6;
        sample.measurement = measurementMetadata(MeasurementUnit::bytesPerSecond, MeasurementNormalization::none,
            MeasurementBasis::elapsedDelta, observation.observedAtNs);
        setMeasurementInterval(sample.measurement, 1'000'000'000, true);
        found = history.emplace(key, Stored{sample}).first;
    }
    auto& stored = found->second; auto& sample = stored.sample;
    if (add(sample.observedBytes, observation.bytes) | add(sample.operations, observation.operations)) sample.flags |= trafficCounterOverflow;
    sample.observedAtNs = (std::max)(sample.observedAtNs, observation.observedAtNs);
    sample.measurement.observedAtNs = sample.observedAtNs;
    sample.observedBytesPerSecond = static_cast<double>(sample.observedBytes);
    // Samples are 1 s windows, so only data for a window older than the newest committed one is late; a merged entry may end
    // after another PID's entry from the same window.
    if (newestQpc >= 0 && (observation.firstQpc >= 0 ? observation.firstQpc : observation.qpc) / frequency < newestQpc / frequency) {
        sample.flags |= trafficLate; add(info.lateEvents);
    }
    newestQpc = (std::max)(newestQpc, observation.qpc); stored.dirty = true;
    if (unknown) { add(info.unknownEvents, observation.operations); add(info.unknownBytes, observation.bytes); }
    return true;
}
void ProcessTrafficStore::invalidate(bool conflict)
{
    while (!pending.empty()) { dropped(pending.front()); pending.pop_front(); }
    if (conflict) add(info.identityConflicts);
    epochFloorQpc = (std::max)(epochFloorQpc, newestObservedQpc);
    initiations.clear(); completions.clear(); closedDiskIrps.clear();
    add(info.attributionEpoch);
    for (auto& [key, stored] : history) {
        (void)key;
        if (stored.sample.attribution == ProcessTrafficAttribution::unknown
            || (!conflict && !attributed(stored.sample.attribution))) continue;
        if (conflict) stored.sample.flags |= trafficIdentityConflict;
        stored.revocationPending |= stored.published;
        stored.sample.flags |= trafficPartial; stored.sample.state = SampleState::gap;
        stored.sample.pid = 0; stored.sample.identityState = SampleState::unavailable;
        stored.sample.identityKind = GenerationKind::missing; stored.sample.generation = 0;
        stored.sample.attribution = ProcessTrafficAttribution::unknown; stored.dirty = true;
    }
}
ProcessTrafficBatch ProcessTrafficStore::read(std::int64_t nowNs, const EventIdentityIndex& identities)
{
    drain(nowNs, identities);
    ProcessTrafficBatch batch;
    batch.samples.reserve(maximumFrameSamples);
    for (auto& [key, stored] : history) {
        (void)key;
        const bool open = stored.sample.endQpc > newestQpc;
        if ((!stored.dirty && stored.publishedOpen == open) || batch.samples.size() == maximumFrameSamples) continue;
        auto sample = stored.sample;
        if (open) sample.flags |= trafficWindowOpen;
        batch.samples.push_back(sample); stored.dirty = false; stored.publishedOpen = open;
        stored.published = true; stored.revocationPending = false;
    }
    info.observedAtNs = nowNs; info.budgetBytesUsed = eventBudgetUsed.load(); batch.info = info;
    return batch;
}

}
