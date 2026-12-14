#include "history_store_internal.hpp"
#include <windows.h>
#include <algorithm>
#include <random>

namespace nks::history {
namespace {
constexpr std::uint64_t flushIntervalMs = 60'000, lockRetryMs = 30'000, firstBackoffMs = 30'000, maximumBackoffMs = 900'000;
constexpr std::uint64_t maintenanceIntervalMs = 3'600'000, clockSettleMs = 3'600'000;
constexpr std::size_t mergeStepRecords = 512, pooledFrames = 8;
// A read error may pass (a lock, a moment without resources); after this many on one day the day is left as it is.
constexpr unsigned mergeReadAttempts = 3;

template<class T> bool contains(const std::vector<T>& values, const T& value)
{
    return std::find(values.begin(), values.end(), value) != values.end();
}

std::uint64_t newSessionId()
{
    std::random_device device;
    const auto id = static_cast<std::uint64_t>(device()) << 32 | device();
    return id ? id : 1;
}

void validate(const Settings& settings)
{
    bool valid = settings.retentionDays >= 1 && settings.retentionDays <= 3660 && settings.retentionBytes >= (1u << 20)
        && settings.mergeAfterDays <= 3660 && settings.processMetrics.size() <= maximumProcessMetrics;
    for (std::size_t i = 0; valid && i < settings.processMetrics.size(); ++i)
        valid = settings.processMetrics[i] != 0
            && std::find(settings.processMetrics.begin(), settings.processMetrics.begin() + i, settings.processMetrics[i]) == settings.processMetrics.begin() + i;
    if (!valid) throw StoreError(ErrorKind::invalidArgument, ERROR_INVALID_PARAMETER, "History settings are out of range");
}
}

std::size_t SeriesKeyHash::operator()(const SeriesKeyView& key) const noexcept
{
    auto result = std::hash<std::wstring_view>{}(key.resourceId);
    const auto mix = [&](std::size_t value) { result ^= value + 0x9e3779b97f4a7c15ull + (result << 6) + (result >> 2); };
    mix(std::hash<std::wstring_view>{}(key.detailId));
    mix(static_cast<std::size_t>(key.channel)); mix(key.group); mix(key.index);
    return result;
}

PendingFrame::PendingFrame()
{
    series.reserve(maximumSeries);
    processes.reserve(maximumFrameProcesses);
    names.reserve(maximumFrameProcesses * 32);
}

void PendingFrame::reset() noexcept
{
    active = false; submissions = 0;
    series.clear(); processes.clear(); names.clear();
    buckets.fill(0);
}

PendingFrame::Process* PendingFrame::process(const ProcessIdentity& identity, std::wstring_view name)
{
    const auto mask = buckets.size() - 1;
    auto at = IdentityHash{}(identity) & mask;
    for (; buckets[at]; at = (at + 1) & mask)
        if (processes[buckets[at] - 1u].identity == identity) return &processes[buckets[at] - 1u];
    if (processes.size() == maximumFrameProcesses) return nullptr;
    name = name.substr(0, format::maximumName);
    Process next;
    next.identity = identity;
    next.nameOffset = static_cast<std::uint32_t>(names.size());
    next.nameLength = static_cast<std::uint32_t>(name.size());
    names.insert(names.end(), name.begin(), name.end());
    processes.push_back(next);
    buckets[at] = static_cast<std::uint16_t>(processes.size());
    return &processes.back();
}

HistoryStore::Implementation::Implementation(OpenOptions&& options)
    : manual(!options.background), clock(options.clock ? std::move(options.clock) : ClockSource(systemClocks)),
      directory(options.directory, options.create,
          options.ancestors == AncestorPolicy::strict || (options.ancestors == AncestorPolicy::automatic && files::elevated())),
      boot(options.boot ? *options.boot : currentBoot()), sessionId(newSessionId())
{
    liveSeries.reserve(maximumSeries);
}

HistoryStore::Implementation::~Implementation()
{
    if (thread.joinable()) {
        thread.request_stop();
        signal();
        thread.join();
    } else {
        try { iterate(true, true); } catch (const std::exception&) {}
    }
}

void HistoryStore::Implementation::signal()
{
    { std::lock_guard guard(wakeMutex); wakePending = true; }
    wakeSignal.notify_one();
}

void HistoryStore::Implementation::setState(WriterState state, std::uint32_t error, std::uint64_t retryAt)
{
    std::lock_guard guard(statusMutex);
    progress.state = state;
    progress.lastError = error;
    // Kept as a time on the awake clock; status() turns it into the time left.
    progress.retryInMs = static_cast<std::int64_t>(retryAt);
}

PendingFrame& HistoryStore::Implementation::frameFor(const Clocks& now)
{
    const auto slot = format::floorDivide(now.wallMs, frameMilliseconds);
    roll(slot);
    if (!current) {
        if (pool.empty()) current = std::make_unique<PendingFrame>();
        else { current = std::move(pool.back()); pool.pop_back(); }
    }
    if (!current->active) { current->active = true; current->slot = slot; current->first = now; }
    return *current;
}

void HistoryStore::Implementation::enqueue(std::unique_ptr<PendingFrame>& frame)
{
    if (!frame || !frame->active) return;
    if (queue.size() >= maximumQueuedFrames) {
        framesDropped.fetch_add(1, std::memory_order_relaxed);
        frame->reset();
        return;
    }
    queue.push_back(std::move(frame));
    signal();
}

void HistoryStore::Implementation::closeCurrent()
{
    enqueue(ended);
    enqueue(current);
}

/// Ends the frames that slot leaves behind. A frame of another slot is finished, whichever way the wall clock moved; the
/// one right before slot waits as the previous frame while processes measured over a time are being submitted.
void HistoryStore::Implementation::roll(std::int64_t slot)
{
    if (ended && ended->active && ended->slot != slot - 1) enqueue(ended);
    if (!current || !current->active || current->slot == slot) return;
    if (!lastCoveredMs || current->slot != slot - 1) { closeCurrent(); return; }
    enqueue(ended);
    std::swap(ended, current);
}

void HistoryStore::Implementation::discardFrames()
{
    std::lock_guard frames(frameMutex);
    if (current) current->reset();
    if (ended) ended->reset();
    queue.clear();
}

std::uint16_t HistoryStore::Implementation::seriesSlot(const SeriesKeyView& key, std::wstring_view name)
{
    if (const auto found = liveIndex.find(key); found != liveIndex.end()) return found->second;
    if (liveSeries.size() == maximumSeries || key.resourceId.size() > format::maximumText || key.detailId.size() > format::maximumText
        || name.size() > format::maximumText || static_cast<std::uint32_t>(key.channel) > 0xff) {
        seriesDropped.fetch_add(1, std::memory_order_relaxed);
        return noSlot;
    }
    SeriesInfo info{{key.channel, key.group, key.index, std::wstring(key.resourceId), std::wstring(key.detailId)}, std::wstring(name)};
    const auto slot = static_cast<std::uint16_t>(liveSeries.size());
    liveIndex.emplace(info.key, slot);
    liveSeries.push_back(std::move(info));
    return slot;
}

void HistoryStore::Implementation::add(PendingFrame& frame, std::uint16_t slot, const Metric<double>& metric)
{
    if (slot == noSlot) return;
    if (frame.series.size() <= slot) frame.series.resize(slot + 1u);
    auto& series = frame.series[slot];
    series.touched = true;
    if (metric.valid() && std::isfinite(metric.value)) {
        if (!series.count || metric.value > series.maximum) series.maximum = metric.value;
        series.sum += metric.value;
        ++series.count;
        series.state = SampleState::valid;
    } else if (!series.count) series.state = metric.valid() ? SampleState::error : metric.state;
}

// The series below are the ones HistoryStream::append derives from the same snapshots; a test compares the two sets.
// Every entry point looks at recording once more with the frames locked: configure() clears it before it discards them.
void HistoryStore::Implementation::append(const ProcessSnapshot& snapshot)
{
    if (!recording.load(std::memory_order_relaxed)) return;
    const auto now = clock();
    std::lock_guard frames(frameMutex);
    if (!recording.load(std::memory_order_relaxed)) return;
    auto& frame = frameFor(now);
    const auto fixed = [&](std::uint16_t& slot, HistoryChannel channel, std::wstring_view resource) {
        if (slot == noSlot) slot = seriesSlot({channel, 0, 0, resource, {}}, {});
        return slot;
    };
    add(frame, fixed(cpuSlot, HistoryChannel::primary, L"cpu"), snapshot.systemCpuPercent);
    add(frame, fixed(kernelSlot, HistoryChannel::kernel, L"cpu"), snapshot.systemKernelPercent);
    const auto& memory = snapshot.memory;
    add(frame, fixed(memorySlot, HistoryChannel::primary, L"memory"),
        {static_cast<double>(memory.physicalBytes - std::min(memory.physicalBytes, memory.availableBytes)), memory.state, MetricSource::performanceInfo});
    add(frame, fixed(pageFileSlot, HistoryChannel::pageFile, L"memory"),
        {static_cast<double>(memory.pageFileUsedBytes), memory.pageFileState, MetricSource::performanceInfo});
    if (processorSlots.size() < snapshot.processors.size()) processorSlots.resize(snapshot.processors.size());
    for (std::size_t i = 0; i < snapshot.processors.size(); ++i) {
        const auto& processor = snapshot.processors[i];
        auto& cached = processorSlots[i];
        if (cached.slot == noSlot || cached.group != processor.group || cached.index != processor.index)
            cached = {processor.group, processor.index, seriesSlot({HistoryChannel::processor, processor.group, processor.index, L"cpu", {}}, {})};
        add(frame, cached.slot, processor.cpuPercent);
    }
}

void HistoryStore::Implementation::append(const ResourceSnapshot& snapshot)
{
    if (!recording.load(std::memory_order_relaxed)) return;
    const auto now = clock();
    std::lock_guard frames(frameMutex);
    if (!recording.load(std::memory_order_relaxed)) return;
    auto& frame = frameFor(now);
    if (deviceSlots.size() < snapshot.devices.size()) deviceSlots.resize(snapshot.devices.size());
    // A power series exists from the first valid reading on, so a machine without the sensor records nothing.
    const auto powerSlot = [&](std::uint16_t& slot, std::wstring_view resource, const Metric<double>& metric) {
        if (slot == noSlot && metric.valid()) slot = seriesSlot({HistoryChannel::power, 0, 0, resource, {}}, {});
        return slot;
    };
    add(frame, powerSlot(cpuPowerSlot, L"cpu", snapshot.cpuPower), snapshot.cpuPower);
    for (std::size_t i = 0; i < snapshot.devices.size(); ++i) {
        const auto& device = snapshot.devices[i];
        auto& cached = deviceSlots[i];
        // Devices keep their position between samples, so the lookups are repeated only when the list changes.
        if (!cached.known || cached.kind != device.kind || cached.id != device.id) {
            const auto slot = [&](HistoryChannel channel) { return seriesSlot({channel, 0, 0, device.id, {}}, {}); };
            cached.known = true; cached.id = device.id; cached.kind = device.kind; cached.engines.clear(); cached.power = noSlot;
            cached.primary = slot(HistoryChannel::primary);
            cached.second = device.kind == ResourceKind::network ? slot(HistoryChannel::upload)
                : device.kind == ResourceKind::disk ? slot(HistoryChannel::diskRead)
                : device.kind == ResourceKind::gpu ? slot(HistoryChannel::dedicated) : noSlot;
            cached.third = device.kind == ResourceKind::disk ? slot(HistoryChannel::diskWrite)
                : device.kind == ResourceKind::gpu ? slot(HistoryChannel::shared) : noSlot;
        }
        add(frame, cached.primary, device.primary);
        add(frame, cached.second, device.secondary);
        add(frame, cached.third, device.tertiary);
        if (device.kind == ResourceKind::battery) add(frame, powerSlot(cached.power, device.id, device.secondary), device.secondary);
        if (device.kind != ResourceKind::gpu) continue;
        add(frame, powerSlot(cached.power, device.id, device.gpuReadings.power), device.gpuReadings.power);
        if (cached.engines.size() < device.engines.size()) cached.engines.resize(device.engines.size());
        for (std::size_t j = 0; j < device.engines.size(); ++j) {
            const auto& engine = device.engines[j];
            auto& known = cached.engines[j];
            if (known.slot == noSlot || known.id != engine.id) {
                known.id = engine.id;
                known.slot = seriesSlot({HistoryChannel::engine, 0, 0, device.id, engine.id}, engine.name);
            }
            add(frame, known.slot, engine.utilization);
        }
    }
}

void HistoryStore::Implementation::submitSeries(std::span<const SeriesSample> samples)
{
    if (!recording.load(std::memory_order_relaxed) || samples.empty()) return;
    const auto now = clock();
    std::lock_guard frames(frameMutex);
    if (!recording.load(std::memory_order_relaxed)) return;
    auto& frame = frameFor(now);
    for (const auto& sample : samples)
        add(frame, seriesSlot({sample.channel, sample.group, sample.index, sample.resourceId, sample.detailId}, sample.name), sample.metric);
}

void HistoryStore::Implementation::submitProcesses(std::span<const ProcessSample> processes, std::uint32_t coveredMs)
{
    if (!recording.load(std::memory_order_relaxed)) return;
    const auto now = clock();
    std::lock_guard frames(frameMutex);
    if (!recording.load(std::memory_order_relaxed)) return;
    lastCoveredMs = coveredMs;
    const auto middle = format::floorDivide(now.wallMs - coveredMs / 2, frameMilliseconds);
    roll(format::floorDivide(now.wallMs, frameMilliseconds));
    const bool earlier = ended && ended->active && middle <= ended->slot;
    auto& frame = earlier ? *ended : frameFor(now);
    frame.submissions = std::min<std::uint32_t>(frame.submissions + 1, format::maximumCount);
    for (const auto& sample : processes) {
        auto* entry = static_cast<unsigned>(sample.identity.generationKind) <= static_cast<unsigned>(GenerationKind::sequenceNumber)
            ? frame.process(sample.identity, sample.name) : nullptr;
        if (!entry) { processesDropped.fetch_add(1, std::memory_order_relaxed); continue; }
        entry->samples = std::min<std::uint32_t>(entry->samples + 1, format::maximumCount);
        for (std::size_t metric = 0; metric < metricCount; ++metric) {
            const auto value = sample.values[metric];
            if (!(sample.validMask >> metric & 1) || !std::isfinite(value)) continue;
            if (!entry->valid[metric] || value > entry->maximum[metric]) entry->maximum[metric] = value;
            entry->sum[metric] += value;
            if (entry->valid[metric] < format::maximumCount) ++entry->valid[metric];
        }
    }
    // The next samples start where these end, so the previous frame gets no more.
    enqueue(ended);
}

void HistoryStore::Implementation::configure(const Settings& next)
{
    validate(next);
    {
        std::lock_guard io(ioMutex);
        const bool layoutChanged = next.processMetrics != settings.processMetrics;
        const bool stopping = settings.enabled && !next.enabled;
        settings = next;
        if (layoutChanged || stopping) {
            // Frames collected under the old metric layout cannot be told apart later.
            recording.store(false);
            discardFrames();
            closeDay(true);
            { std::lock_guard frames(frameMutex); metricCount = settings.processMetrics.size(); }
        }
        if (!settings.enabled) {
            lock.reset();
            lockHeld.store(false);
            lockRetryAwakeMs = retryAwakeMs = backoffMs = 0;
            setState(WriterState::off, 0);
        } else {
            acquire(clock());
            if (lock) recording.store(true);
        }
        maintenance.requested = true;
    }
    if (!manual && next.enabled && !thread.joinable()) thread = std::jthread([this](std::stop_token stop) { run(stop); });
    signal();
}

void HistoryStore::Implementation::acquire(const Clocks& now)
{
    if (lock || (lockRetryAwakeMs && now.awakeMs < lockRetryAwakeMs)) return;
    // A reader asking whether a writer is active holds the lock file for an instant; that is not another writer.
    for (int attempt = 0;; ++attempt) {
        try {
            lock = directory.open(files::lockName, files::Access::lock, files::Create::always);
            lockHeld.store(true);
            lockRetryAwakeMs = 0;
            lastFlushAwakeMs = now.awakeMs;
            setState(WriterState::running, 0);
            recording.store(true);
            return;
        } catch (const StoreError& error) {
            if (error.kind == ErrorKind::busy && attempt < 2) { Sleep(2); continue; }
            lockRetryAwakeMs = now.awakeMs + lockRetryMs;
            setState(error.kind == ErrorKind::busy ? WriterState::otherProcess
                : error.kind == ErrorKind::untrusted ? WriterState::refused : WriterState::failed, error.windows, lockRetryAwakeMs);
            return;
        }
    }
}

void HistoryStore::Implementation::observe(const Clocks& now)
{
    if (hasLastClocks && now.uptimeMs >= lastClocks.uptimeMs) {
        const auto elapsed = static_cast<std::int64_t>(now.uptimeMs - lastClocks.uptimeMs);
        const auto difference = now.wallMs - lastClocks.wallMs - elapsed;
        if (difference > 2000 + elapsed / 1000 || -difference > 2000 + elapsed / 1000) { clockJumped = true; clockJumpAwakeMs = now.awakeMs; }
    }
    lastClocks = now;
    hasLastClocks = true;
}

bool HistoryStore::Implementation::clockSettled(const Clocks& now) const noexcept
{
    return !clockJumped || now.awakeMs - clockJumpAwakeMs >= clockSettleMs;
}

void HistoryStore::Implementation::run(std::stop_token stop)
{
    SetThreadDescription(GetCurrentThread(), L"NKS history writer");
    while (!stop.stop_requested()) {
        std::uint64_t request;
        { std::lock_guard guard(wakeMutex); request = flushRequested; }
        const bool force = request != flushCompleted;
        bool more = false;
        try {
            iterate(false, force);
            std::lock_guard io(ioMutex);
            more = maintainStep(clock());
        } catch (const std::exception&) {}
        if (force) {
            { std::lock_guard guard(wakeMutex); flushCompleted = request; }
            flushSignal.notify_all();
        }
        std::unique_lock guard(wakeMutex);
        // Merging yields between steps, so a frame never waits behind a whole day.
        wakeSignal.wait_for(guard, stop, more ? std::chrono::milliseconds(20) : std::chrono::milliseconds(frameMilliseconds),
            [&] { return wakePending; });
        wakePending = false;
    }
    try { iterate(true, true); } catch (const std::exception&) {}
}

void HistoryStore::Implementation::iterate(bool final, bool force)
{
    std::lock_guard io(ioMutex);
    const auto now = clock();
    observe(now);
    if (settings.enabled) acquire(now);
    // The queue is emptied before the frame in progress is closed into it, so that a full queue does not cost that frame.
    for (bool closed = false;;) {
        std::unique_ptr<PendingFrame> frame;
        {
            std::lock_guard frames(frameMutex);
            if (queue.empty() && !closed) {
                closed = true;
                if (final || force) closeCurrent(); else roll(format::floorDivide(now.wallMs, frameMilliseconds));
            }
            if (queue.empty()) break;
            frame = std::move(queue.front());
            queue.pop_front();
        }
        write(*frame, now);
        frame->reset();
        std::lock_guard frames(frameMutex);
        if (pool.size() < pooledFrames) pool.push_back(std::move(frame));
    }
    if (file && file->dirty && (final || force || now.awakeMs - lastFlushAwakeMs >= flushIntervalMs)) {
        try {
            files::flush(file->handle.get());
            file->dirty = false;
            lastFlushAwakeMs = now.awakeMs;
            std::lock_guard guard(statusMutex);
            ++progress.flushes;
        } catch (const StoreError& error) { failed(error, now); }
    }
    if (final) {
        recording.store(false);
        file.reset();
        maintenance.job.reset();
        lock.reset();
        lockHeld.store(false);
    }
}

void HistoryStore::Implementation::closeDay(bool flushFirst)
{
    if (!file) return;
    if (flushFirst && file->dirty) {
        try {
            files::flush(file->handle.get());
            std::lock_guard guard(statusMutex);
            ++progress.flushes;
        } catch (const StoreError&) {}
    }
    file.reset();
}

void HistoryStore::Implementation::failed(const StoreError& error, const Clocks& now)
{
    file.reset();
    backoffMs = backoffMs ? std::min(backoffMs * 2, maximumBackoffMs) : firstBackoffMs;
    retryAwakeMs = now.awakeMs + backoffMs;
    setState(error.kind == ErrorKind::untrusted ? WriterState::refused : WriterState::failed, error.windows, retryAwakeMs);
}

void HistoryStore::Implementation::write(PendingFrame& frame, const Clocks& now)
{
    const auto day = format::dayOf(frame.slot * static_cast<std::int64_t>(frameMilliseconds));
    if (!lock || !day || (retryAwakeMs && now.awakeMs < retryAwakeMs)) { framesDropped.fetch_add(1, std::memory_order_relaxed); return; }
    try {
        if (!file || file->day != *day) {
            const bool flushDue = now.awakeMs - lastFlushAwakeMs >= flushIntervalMs;
            if (file && file->dirty && flushDue) lastFlushAwakeMs = now.awakeMs;
            closeDay(flushDue);
            openDay(*day);
        }
        build(frame, now);
        if (file->size + buffer.size() > format::maximumFileSize) throw StoreError(ErrorKind::io, ERROR_FILE_TOO_LARGE, "History day file is full");
        files::writeAt(file->handle.get(), file->size, buffer);
        file->size += buffer.size();
        file->dirty = true;
        retryAwakeMs = backoffMs = 0;
        std::lock_guard guard(statusMutex);
        ++progress.framesWritten;
        progress.bytesWritten += buffer.size();
        progress.lastWriteMs = now.wallMs;
        progress.state = WriterState::running;
        progress.lastError = 0;
        progress.retryInMs = 0;
    } catch (const StoreError& error) {
        failed(error, now);
        framesDropped.fetch_add(1, std::memory_order_relaxed);
    } catch (const std::exception&) {
        failed(StoreError(ErrorKind::io, ERROR_OUTOFMEMORY, "History frame could not be encoded"), now);
        framesDropped.fetch_add(1, std::memory_order_relaxed);
    }
}

void HistoryStore::Implementation::openDay(std::uint32_t day)
{
    // The writer was sent back to a day that is being merged: the merge starts over at the next pass.
    if (maintenance.job && maintenance.job->day() == day) maintenance.job.reset();
    OpenDay next;
    next.day = day;
    next.handle = directory.open(files::dayName(day), files::Access::write, files::Create::always);
    const auto handle = next.handle.get();
    const auto size = files::size(handle);
    std::array<std::byte, format::headerSize> bytes{};
    auto check = format::HeaderCheck::invalid;
    // Only bytes that were read decide where the file is cut. After a read that fails the file stays as it is and the
    // writer comes back to it after its pause, as after a write that failed.
    if (size >= format::headerSize && files::readAt(handle, 0, bytes) == format::headerSize) check = format::decodeHeader(bytes, next.tables.header);
    if (check == format::HeaderCheck::unsupported) throw StoreError(ErrorKind::unsupported, ERROR_REVISION_MISMATCH, "History day file has a newer format");
    if (check == format::HeaderCheck::valid && next.tables.header.day != day)
        throw StoreError(ErrorKind::untrusted, ERROR_FILE_INVALID, "History day file belongs to another day");
    if (check == format::HeaderCheck::invalid) {
        // Nothing before the first invalid byte is a record, so the file starts again from its header.
        if (size) files::truncate(handle, 0);
        next.tables.header = {};
        next.tables.header.day = day;
        next.tables.header.metricCount = static_cast<std::uint8_t>(settings.processMetrics.size());
        std::copy(settings.processMetrics.begin(), settings.processMetrics.end(), next.tables.header.metrics.begin());
        format::encodeHeader(next.tables.header, bytes);
        files::writeAt(handle, 0, bytes);
        next.size = format::headerSize;
        next.dirty = true;
    } else {
        const auto scanned = files::scan(handle, next.tables, format::headerSize, std::min(size, format::maximumFileSize),
            [](std::uint64_t, const format::FrameView&) { return true; });
        // A block that never reads again keeps this day closed for writing until the next day: cutting the file there
        // would also cut it on an error that passes, and from here the two cannot be told apart.
        if (scanned.readError) throw files::ReadError(scanned.readError);
        if (scanned.validEnd < size) files::truncate(handle, scanned.validEnd);
        next.size = scanned.validEnd;
        for (std::size_t i = 0; i < next.tables.series.size(); ++i) next.seriesIndex.emplace(next.tables.series[i].key, static_cast<std::uint16_t>(i));
        for (std::size_t i = 0; i < next.tables.strings.size(); ++i) next.stringIndex.emplace(next.tables.strings[i], static_cast<std::uint32_t>(i));
        for (std::size_t i = 0; i < next.tables.processes.size(); ++i) next.processIndex.emplace(next.tables.processes[i].identity, static_cast<std::uint32_t>(i));
    }
    next.metricMap.fill(-1);
    for (std::size_t metric = 0; metric < settings.processMetrics.size(); ++metric)
        for (std::size_t stored = 0; stored < next.tables.header.metricCount; ++stored)
            if (next.tables.header.metrics[stored] == settings.processMetrics[metric]) next.metricMap[metric] = static_cast<std::int8_t>(stored);
    file = std::move(next);
}

void HistoryStore::Implementation::build(PendingFrame& frame, const Clocks& now)
{
    auto& day = *file;
    auto& tables = day.tables;
    buffer.clear();
    format::Writer writer(buffer);
    if (!day.sessionWritten) {
        tables.session = {sessionId, boot, now};
        tables.hasSession = true;
        format::encodeSession(writer, tables.session);
        day.sessionWritten = true;
    }
    if (day.liveToFile.size() < frame.series.size()) day.liveToFile.resize(frame.series.size(), noSlot);
    for (std::size_t live = 0; live < frame.series.size(); ++live) {
        if (!frame.series[live].touched || day.liveToFile[live] != noSlot) continue;
        SeriesInfo info;
        { std::lock_guard frames(frameMutex); info = liveSeries[live]; }
        if (const auto found = day.seriesIndex.find(info.key); found != day.seriesIndex.end()) { day.liveToFile[live] = found->second; continue; }
        if (tables.series.size() >= maximumSeries) { seriesDropped.fetch_add(1, std::memory_order_relaxed); continue; }
        const auto index = static_cast<std::uint16_t>(tables.series.size());
        format::encodeSeries(writer, index, info);
        day.seriesIndex.emplace(info.key, index);
        day.liveToFile[live] = index;
        tables.series.push_back(std::move(info));
    }
    values.assign(tables.series.size(), format::SeriesValue{});
    std::uint32_t nominal = 1;
    for (std::size_t live = 0; live < frame.series.size(); ++live) {
        const auto& series = frame.series[live];
        const auto target = day.liveToFile[live];
        if (!series.touched || target == noSlot) continue;
        if (series.count) {
            values[target] = {SampleState::valid, series.sum / series.count, series.maximum, std::min(series.count, format::maximumCount)};
            nominal = std::max(nominal, values[target].count);
        } else values[target] = {series.state == SampleState::valid ? SampleState::error : series.state, 0, 0, 0};
    }
    processValues.clear();
    for (const auto& process : frame.processes) {
        std::uint32_t index;
        if (const auto found = day.processIndex.find(process.identity); found != day.processIndex.end()) index = found->second;
        else {
            const std::wstring_view name(frame.names.data() + process.nameOffset, process.nameLength);
            std::uint32_t text;
            if (const auto known = day.stringIndex.find(name); known != day.stringIndex.end()) text = known->second;
            else if (tables.strings.size() >= format::maximumStrings || name.size() > format::maximumStringUnits - tables.stringUnits) {
                processesDropped.fetch_add(1, std::memory_order_relaxed);
                continue;
            } else {
                text = static_cast<std::uint32_t>(tables.strings.size());
                format::encodeString(writer, text, name);
                day.stringIndex.emplace(std::wstring(name), text);
                tables.strings.emplace_back(name);
                tables.stringUnits += name.size();
            }
            if (tables.processes.size() >= format::maximumProcessDefinitions) { processesDropped.fetch_add(1, std::memory_order_relaxed); continue; }
            index = static_cast<std::uint32_t>(tables.processes.size());
            const format::ProcessDefinition definition{text, process.identity};
            format::encodeProcess(writer, index, definition);
            day.processIndex.emplace(process.identity, index);
            tables.processes.push_back(definition);
        }
        format::ProcessValue value;
        value.process = index;
        value.samples = std::clamp<std::uint32_t>(process.samples, 1, format::maximumCount);
        for (std::size_t metric = 0; metric < settings.processMetrics.size(); ++metric) {
            const auto target = day.metricMap[metric];
            if (target < 0 || !process.valid[metric]) continue;
            value.validMask |= 1u << target;
            value.average[target] = process.sum[metric] / process.valid[metric];
            value.maximum[target] = process.maximum[metric];
        }
        processValues.push_back(value);
    }
    format::FrameHeader header;
    header.startMs = frame.slot * static_cast<std::int64_t>(frameMilliseconds);
    header.durationMs = frameMilliseconds;
    header.offsetMs = static_cast<std::uint32_t>(std::clamp<std::int64_t>(frame.first.wallMs - header.startMs, 0, frameMilliseconds - 1));
    header.uptimeMs = frame.first.uptimeMs;
    header.awakeMs = frame.first.awakeMs;
    header.nominalCount = static_cast<std::uint16_t>(nominal);
    header.processSubmissions = static_cast<std::uint16_t>(std::min<std::uint32_t>(frame.submissions, format::maximumCount));
    format::encodeFrame(writer, header, values, processValues, tables.header.metricCount);
}

bool HistoryStore::Implementation::flush(std::chrono::milliseconds timeout)
{
    if (manual || !thread.joinable()) iterate(false, true);
    else {
        std::unique_lock guard(wakeMutex);
        const auto request = ++flushRequested;
        wakePending = true;
        wakeSignal.notify_all();
        if (!flushSignal.wait_for(guard, timeout, [&] { return flushCompleted >= request; })) return false;
    }
    std::lock_guard guard(statusMutex);
    return progress.state == WriterState::running || progress.state == WriterState::off;
}

void HistoryStore::Implementation::pump() { iterate(false, false); }

bool HistoryStore::Implementation::maintain(std::size_t steps)
{
    std::lock_guard io(ioMutex);
    if (settings.enabled) acquire(clock());
    if (maintenance.phase == Maintenance::Phase::idle) maintenance.requested = true;
    for (std::size_t i = 0; i < steps; ++i) if (!maintainStep(clock())) return true;
    return false;
}

bool HistoryStore::Implementation::guarded(std::uint32_t day) const noexcept
{
    return day >= maintenance.today || (file && file->day == day);
}

bool HistoryStore::Implementation::removeFile(const std::wstring& name, std::uint64_t* bytes)
{
    const auto handle = directory.open(name, files::Access::remove, files::Create::existing);
    if (!handle) return false;
    if (bytes) *bytes = files::size(handle.get());
    files::Directory::remove(handle.get());
    return true;
}

bool HistoryStore::Implementation::maintainStep(const Clocks& now)
{
    using Phase = Maintenance::Phase;
    auto& pass = maintenance;
    const auto today = format::dayOf(now.wallMs);
    if (!lock || !today) return false;
    // The date below is the one of this reading of the clocks, so a jump is looked for in the same reading: the writer's
    // round took its own earlier, before its work on the disk.
    observe(now);
    switch (pass.phase) {
    case Phase::idle: {
        if (!pass.requested && now.awakeMs < pass.dueAwakeMs && pass.passDay == *today) return false;
        pass.requested = false; pass.today = *today; pass.passDay = *today;
        pass.dueAwakeMs = now.awakeMs + maintenanceIntervalMs;
        pass.doomed.clear(); pass.at = 0;
        try { pass.entries = directory.list(); } catch (const StoreError&) { return false; }
        // A temporary file found here is what an interrupted merge left behind.
        for (const auto& entry : pass.entries) {
            if (!entry.temporary) continue;
            try { removeFile(files::dayName(entry.day, true)); } catch (const StoreError&) {}
        }
        std::erase_if(pass.entries, [](const files::DayEntry& entry) { return entry.temporary; });
        const auto cutoff = format::dayAdd(*today, -static_cast<std::int64_t>(settings.retentionDays));
        // After the wall clock was set, a wrong date must not be allowed to age the whole store at once.
        const bool settled = clockSettled(now);
        std::uint64_t total = 0;
        for (auto& entry : pass.entries) {
            // The directory lists a stale size for the file this writer holds open.
            if (file && file->day == entry.day) entry.size = file->size;
            if (cutoff && settled && entry.day < *cutoff && !guarded(entry.day)) pass.doomed.push_back(entry.day);
            else total += entry.size;
        }
        for (const auto& entry : pass.entries) {
            if (total <= settings.retentionBytes) break;
            if (guarded(entry.day) || contains(pass.doomed, entry.day)) continue;
            pass.doomed.push_back(entry.day);
            total -= std::min(total, entry.size);
        }
        std::erase_if(pass.entries, [&](const files::DayEntry& entry) { return contains(pass.doomed, entry.day); });
        pass.phase = Phase::expire;
        return true;
    }
    case Phase::expire:
        if (pass.at < pass.doomed.size()) {
            const auto day = pass.doomed[pass.at++];
            try {
                if (removeFile(files::dayName(day))) { std::lock_guard guard(statusMutex); ++progress.daysDeleted; }
            } catch (const StoreError&) {}
            forget(day);
            return true;
        }
        pass.phase = Phase::merge; pass.at = 0;
        return true;
    case Phase::merge: {
        if (pass.job) {
            const auto day = pass.job->day();
            try {
                if (pass.job->step(mergeStepRecords)) return true;
                pass.settled.insert(day);
                std::lock_guard guard(statusMutex);
                ++progress.daysMerged;
            } catch (const files::ReadError&) {
                // The day was not read to its end, so nothing replaces it; a later pass starts it again, a few times.
                if (++pass.unread[day] >= mergeReadAttempts) pass.settled.insert(day);
            } catch (const StoreError& error) {
                // A day that a reader holds open is tried again at the next pass; other failures are not repeated.
                if (error.kind != ErrorKind::busy) pass.settled.insert(day);
            } catch (const std::exception&) { pass.settled.insert(day); }
            pass.job.reset();
            forget(day);
            return true;
        }
        // A merged day cannot be brought back, so a date that was just set starts no merge either. A merge that is on
        // its way was started under a date that had settled and is finished above.
        const auto limit = settings.mergeAfterDays && clockSettled(now)
            ? format::dayAdd(pass.today, -static_cast<std::int64_t>(settings.mergeAfterDays)) : std::nullopt;
        while (limit && pass.at < pass.entries.size()) {
            const auto day = pass.entries[pass.at++].day;
            if (day >= *limit) { pass.at = pass.entries.size(); break; }
            if (pass.settled.contains(day) || guarded(day)) continue;
            try {
                auto job = std::make_unique<MergeJob>(directory, day);
                if (job->skipped()) pass.settled.insert(day);
                else pass.job = std::move(job);
            } catch (const files::ReadError&) {
                // A header that could not be read says nothing about the day: it is looked at again, a few times.
                if (++pass.unread[day] >= mergeReadAttempts) pass.settled.insert(day);
            } catch (const StoreError& error) {
                if (error.kind != ErrorKind::busy) pass.settled.insert(day);
            } catch (const std::exception&) { pass.settled.insert(day); }
            return true;
        }
        pass.phase = Phase::idle;
        return false;
    }
    }
    return false;
}

Status HistoryStore::Implementation::status()
{
    Status result;
    { std::lock_guard guard(statusMutex); result = progress; }
    const auto now = clock();
    result.retryInMs = result.retryInMs > static_cast<std::int64_t>(now.awakeMs) ? result.retryInMs - static_cast<std::int64_t>(now.awakeMs) : 0;
    result.framesDropped = framesDropped.load(std::memory_order_relaxed);
    result.processesDropped = processesDropped.load(std::memory_order_relaxed);
    result.seriesDropped = seriesDropped.load(std::memory_order_relaxed);
    { std::lock_guard frames(frameMutex); result.queuedFrames = static_cast<std::uint32_t>(queue.size()); }
    if (!lockHeld.load()) {
        // The writer, another handle here or in another process, holds the lock file without write sharing.
        try { directory.open(files::lockName, files::Access::probe, files::Create::existing); }
        catch (const StoreError& error) { result.otherWriterActive = error.kind == ErrorKind::busy; }
    }
    return result;
}

DeleteResult HistoryStore::Implementation::remove(std::uint32_t before)
{
    if (before && !format::dayStart(before)) throw StoreError(ErrorKind::invalidArgument, ERROR_INVALID_PARAMETER, "Not a calendar day");
    std::lock_guard io(ioMutex);
    maintenance.job.reset();
    maintenance.phase = Maintenance::Phase::idle;
    maintenance.requested = true;
    maintenance.settled.clear();
    if (file && (!before || file->day < before)) file.reset();
    if (!before) discardFrames();
    DeleteResult result;
    for (const auto& entry : directory.list()) {
        // A temporary file belongs to whoever writes; another handle cannot tell a leftover from a merge in progress.
        if (entry.temporary ? !lock : before && entry.day >= before) continue;
        std::uint64_t bytes = 0;
        try {
            if (!removeFile(files::dayName(entry.day, entry.temporary), &bytes)) continue;
            ++result.deletedFiles;
            result.deletedBytes += bytes;
        } catch (const StoreError&) { ++result.failedFiles; }
    }
    std::lock_guard reader(readerMutex);
    cache.clear();
    return result;
}

MergeJob::MergeJob(const files::Directory& directory, std::uint32_t day) : dayNumber(day)
{
    source = directory.open(files::dayName(day), files::Access::readStable, files::Create::existing);
    std::array<std::byte, format::headerSize> bytes{};
    if (!source || files::readAt(source.get(), 0, bytes) != bytes.size() || format::decodeHeader(bytes, tables.header) != format::HeaderCheck::valid
        || tables.header.day != day || (tables.header.flags & format::headerMerged)) { skip = true; source.reset(); return; }
    const auto name = files::dayName(day, true);
    if (const auto stale = directory.open(name, files::Access::remove, files::Create::existing)) files::Directory::remove(stale.get());
    target = directory.open(name, files::Access::writeTemporary, files::Create::fresh);
    auto header = tables.header;
    header.flags |= format::headerMerged;
    header.frameSeconds = mergedFrameMilliseconds / 1000;
    format::encodeHeader(header, bytes);
    buffer.assign(bytes.begin(), bytes.end());
    reader = std::make_unique<files::RecordReader>(source.get(), format::headerSize, std::min(files::size(source.get()), format::maximumFileSize));
}

bool MergeJob::step(std::size_t records)
{
    format::RecordType type{};
    std::span<const std::byte> payload;
    for (std::size_t i = 0; i < records; ++i) {
        // A record that fails its checks ends the valid part of the day, as it does for every reader. A read that fails
        // does not: it throws, and the job is dropped with the day file as it was.
        if (!reader->next(type, payload)) { finish(); return false; }
        if (type == format::RecordType::frame) {
            format::FrameView view;
            if (!format::parseFrame(payload, view) || !tables.validate(view)) { finish(); return false; }
            fold(view);
            continue;
        }
        if (!tables.define(type, payload)) { finish(); return false; }
        if (type == format::RecordType::string) stringMap.push_back(noIndex);
        else if (type == format::RecordType::process) processMap.push_back(noIndex);
        else {
            // Sessions and series keep their order and numbering; frames of the old session are written first.
            if (type == format::RecordType::session) emit();
            format::Writer writer(buffer);
            const auto record = writer.begin(type);
            writer.bytes(payload);
            writer.end(record);
        }
    }
    if (buffer.size() >= files::blockBytes) drain();
    return true;
}

void MergeJob::fold(const format::FrameView& frame)
{
    const auto& header = frame.header;
    const bool joins = active && header.startMs >= end && header.startMs - end <= header.durationMs
        && format::floorDivide(header.startMs, mergedFrameMilliseconds) == format::floorDivide(head.startMs, mergedFrameMilliseconds);
    if (!joins) {
        emit();
        active = true;
        head = header;
    }
    end = frame.endMs();
    nominal += header.nominalCount;
    submissions += header.processSubmissions;
    if (series.size() < header.seriesCount) series.resize(header.seriesCount);
    format::SeriesDecoder decoder(frame);
    format::SeriesValue value;
    for (std::size_t i = 0; decoder.next(value); ++i) {
        auto& total = series[i];
        total.seen = true;
        if (value.state == SampleState::valid) {
            if (total.state != SampleState::valid || value.maximum > total.maximum) total.maximum = value.maximum;
            total.sum += value.average * value.count;
            total.count += value.count;
            total.state = SampleState::valid;
        } else if (total.state != SampleState::valid) total.state = value.state;
    }
    format::Cursor cursor(frame.processes);
    format::ProcessValue process;
    for (unsigned i = 0; i < header.processCount && format::decodeProcessValue(cursor, tables.header.metricCount, process); ++i) {
        const auto [found, inserted] = entryIndex.try_emplace(process.process, entries.size());
        if (inserted) { entries.emplace_back(); entries.back().source = process.process; }
        auto& entry = entries[found->second];
        entry.samples += process.samples;
        for (std::size_t metric = 0; metric < tables.header.metricCount; ++metric) {
            if (!(process.validMask >> metric & 1)) continue;
            if (!entry.weight[metric] || process.maximum[metric] > entry.maximum[metric]) entry.maximum[metric] = process.maximum[metric];
            entry.sum[metric] += process.average[metric] * process.samples;
            entry.weight[metric] += process.samples;
        }
    }
}

void MergeJob::emit()
{
    if (!active) return;
    active = false;
    values.assign(tables.series.size(), format::SeriesValue{});
    for (std::size_t i = 0; i < series.size(); ++i) {
        const auto& total = series[i];
        if (!total.seen) continue;
        values[i] = total.state == SampleState::valid
            ? format::SeriesValue{SampleState::valid, total.sum / static_cast<double>(total.count), total.maximum,
                static_cast<std::uint32_t>(std::min<std::uint64_t>(total.count, format::maximumCount))}
            : format::SeriesValue{total.state, 0, 0, 0};
    }
    // More processes than a frame holds: the ones present for most of the minute stay.
    if (entries.size() > format::maximumStoredFrameProcesses) {
        std::stable_sort(entries.begin(), entries.end(), [](const Process& left, const Process& right) { return left.samples > right.samples; });
        entries.resize(format::maximumStoredFrameProcesses);
    }
    format::Writer writer(buffer);
    processValues.clear();
    for (const auto& entry : entries) {
        auto& mapped = processMap[entry.source];
        if (mapped == noIndex) {
            const auto& definition = tables.processes[entry.source];
            auto& text = stringMap[definition.name];
            if (text == noIndex) {
                text = strings++;
                format::encodeString(writer, text, tables.strings[definition.name]);
            }
            mapped = processes++;
            format::encodeProcess(writer, mapped, {text, definition.identity});
        }
        format::ProcessValue value;
        value.process = mapped;
        value.samples = static_cast<std::uint32_t>(std::min<std::uint64_t>(entry.samples, format::maximumCount));
        for (std::size_t metric = 0; metric < tables.header.metricCount; ++metric) {
            if (!entry.weight[metric]) continue;
            value.validMask |= 1u << metric;
            value.average[metric] = entry.sum[metric] / static_cast<double>(entry.weight[metric]);
            value.maximum[metric] = entry.maximum[metric];
        }
        processValues.push_back(value);
    }
    auto header = head;
    header.durationMs = static_cast<std::uint32_t>(std::clamp<std::int64_t>(end - head.startMs, format::minimumDuration, format::maximumDuration));
    header.nominalCount = static_cast<std::uint16_t>(std::clamp<std::uint64_t>(nominal, 1, format::maximumCount));
    header.processSubmissions = static_cast<std::uint16_t>(std::min<std::uint64_t>(submissions, format::maximumCount));
    format::encodeFrame(writer, header, values, processValues, tables.header.metricCount);
    nominal = submissions = 0;
    series.clear(); entries.clear(); entryIndex.clear();
}

void MergeJob::drain()
{
    files::writeAt(target.get(), written, buffer);
    written += buffer.size();
    buffer.clear();
}

void MergeJob::finish()
{
    emit();
    drain();
    files::flush(target.get());
    // The day file changes only here, in one step, after the merged file is complete on disk.
    reader.reset();
    source.reset();
    files::Directory::rename(target.get(), files::dayName(dayNumber));
    target.reset();
}

std::shared_ptr<HistoryStore> HistoryStore::open(OpenOptions options)
{
    std::shared_ptr<HistoryStore> store(new HistoryStore());
    store->state = std::make_unique<Implementation>(std::move(options));
    return store;
}

HistoryStore::~HistoryStore() = default;

void HistoryStore::configure(const Settings& settings) { state->configure(settings); }
void HistoryStore::append(const ProcessSnapshot& snapshot) noexcept { try { state->append(snapshot); } catch (const std::exception&) {} }
void HistoryStore::append(const ResourceSnapshot& snapshot) noexcept { try { state->append(snapshot); } catch (const std::exception&) {} }
void HistoryStore::submitSeries(std::span<const SeriesSample> samples) noexcept { try { state->submitSeries(samples); } catch (const std::exception&) {} }
void HistoryStore::submitProcesses(std::span<const ProcessSample> processes, std::uint32_t coveredMs) noexcept { try { state->submitProcesses(processes, coveredMs); } catch (const std::exception&) {} }
bool HistoryStore::flush(std::chrono::milliseconds timeout) { return state->flush(timeout); }
void HistoryStore::pump() { state->pump(); }
bool HistoryStore::maintain(std::size_t steps) { return state->maintain(steps); }
Status HistoryStore::status() { return state->status(); }
Info HistoryStore::info() { return state->info(); }
std::vector<DayInfo> HistoryStore::days() { return state->days(); }
std::vector<SeriesInfo> HistoryStore::series(std::int64_t fromMs, std::int64_t toMs) { return state->series(fromMs, toMs); }
void HistoryStore::readSeries(const SeriesKey& key, std::int64_t fromMs, std::int64_t toMs, std::span<Bucket> buckets) { state->readSeries({&key, 1}, fromMs, toMs, buckets); }
void HistoryStore::readSeries(std::span<const SeriesKey> keys, std::int64_t fromMs, std::int64_t toMs, std::span<Bucket> buckets) { state->readSeries(keys, fromMs, toMs, buckets); }
ProcessResult HistoryStore::processesAt(std::int64_t atMs, std::int64_t toleranceMs) { return state->processesAt(atMs, toleranceMs); }
ProcessResult HistoryStore::topProcesses(std::int64_t fromMs, std::int64_t toMs, std::uint16_t metric, ProcessOrder order, std::size_t limit)
{
    return state->topProcesses(fromMs, toMs, metric, order, limit);
}
std::vector<Gap> HistoryStore::gaps(std::int64_t fromMs, std::int64_t toMs, std::int64_t minimumMs, std::size_t limit, bool* truncated)
{
    return state->gaps(fromMs, toMs, minimumMs, limit, truncated);
}
DeleteResult HistoryStore::deleteAll() { return state->remove(0); }
DeleteResult HistoryStore::deleteBefore(std::uint32_t day)
{
    if (!day) throw StoreError(ErrorKind::invalidArgument, ERROR_INVALID_PARAMETER, "Not a calendar day");
    return state->remove(day);
}

}
