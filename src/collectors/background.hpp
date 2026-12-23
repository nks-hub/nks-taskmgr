#pragma once

#include <windows.h>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <functional>
#include <memory>
#include <mutex>
#include <system_error>
#include <thread>
#include <utility>
#include <vector>

namespace nks {

/// How much sooner than a whole round work that is done once a round counts as due. Samples follow each other a whole
/// interval apart, give or take what a timer and a busy machine add, so a round that is a whole number of samples long
/// would otherwise wait one sample more whenever its last one began a moment late.
constexpr std::chrono::milliseconds roundSlack{200};

/// Whether work that is done once every round is due, the given time after it was last done.
constexpr bool roundDue(std::chrono::steady_clock::duration since, std::chrono::steady_clock::duration round) noexcept
{
    return since >= round - roundSlack;
}

/// The last answer of a source that can take long, such as a system service on a busy machine. The source is asked on
/// a thread of its own, so whoever reads the answer waits for it only as long as they choose to.
template<class T>
class Refreshed {
public:
    /// Joins an answer that no reader has taken with the one that follows it, for a source whose every answer tells
    /// what happened since the one before: what the first measured would otherwise never be shown.
    using Join = std::function<T(const T& missed, const T& next)>;
    Refreshed(std::function<T()> read, std::chrono::milliseconds period, Join join = nullptr)
        : read(std::move(read)), join(std::move(join)), period(period) {}
    Refreshed(const Refreshed&) = delete;
    Refreshed& operator=(const Refreshed&) = delete;
    /// The last answer if it is at most keep old, otherwise null. Never waits. The source is asked again a period
    /// after it was last asked, and only as long as somebody calls this. An answer the source failed to give changes
    /// nothing.
    std::shared_ptr<const T> latest(std::chrono::steady_clock::duration keep = std::chrono::steady_clock::duration::max())
    {
        const auto now = std::chrono::steady_clock::now();
        std::lock_guard lock(mutex);
        if (due(now)) request(now);
        return taken(now, keep);
    }
    /// As latest(), but an answer the source is working on is waited for, for wait at most.
    std::shared_ptr<const T> soon(std::chrono::milliseconds wait,
        std::chrono::steady_clock::duration keep = std::chrono::steady_clock::duration::max())
    {
        std::unique_lock lock(mutex);
        if (const auto now = std::chrono::steady_clock::now(); due(now)) request(now);
        if (wanted || reading) answered.wait_for(lock, wait, [this, awaited = completed + 1] { return completed >= awaited; });
        return taken(std::chrono::steady_clock::now(), keep);
    }
    /// Has the source asked now, unless it is being asked already. Never waits.
    void ask() { std::lock_guard lock(mutex); request(std::chrono::steady_clock::now()); }
    /// Has the source asked for an answer that it starts on after this call: now, or once it is done with the one it
    /// is working on, which may not tell what has just changed. Never waits.
    void renew()
    {
        std::lock_guard lock(mutex);
        if (reading) again = true;
        else request(std::chrono::steady_clock::now());
    }
    /// The answer the source is working on when that comes within wait; otherwise the last answer, as long as it is
    /// at most maxAge old. Without such an answer the call waits for the source however long that takes, so a source
    /// that hangs is ended by the deadline of whoever called. Null when the source gave no answer that recent.
    std::shared_ptr<const T> answer(std::chrono::milliseconds wait, std::chrono::steady_clock::duration maxAge)
    {
        std::unique_lock lock(mutex);
        return resolve(lock, wait, maxAge);
    }
    /// Asks the source and takes its answer as answer() does. The lock is kept from the asking to the waiting: a read
    /// that failed in between would look like one that was never asked for, and the source would be asked a second time.
    std::shared_ptr<const T> fresh(std::chrono::milliseconds wait, std::chrono::steady_clock::duration maxAge)
    {
        std::unique_lock lock(mutex);
        request(std::chrono::steady_clock::now());
        return resolve(lock, wait, maxAge);
    }
private:
    std::shared_ptr<const T> resolve(std::unique_lock<std::mutex>& lock, std::chrono::milliseconds wait, std::chrono::steady_clock::duration maxAge)
    {
        const auto recent = [&] { return value && std::chrono::steady_clock::now() - answeredAt <= maxAge; };
        const auto had = answers;
        if (wanted || reading || (!recent() && request(std::chrono::steady_clock::now()))) {
            const auto arrived = [this, awaited = completed + 1] { return completed >= awaited; };
            if (!answered.wait_for(lock, wait, arrived) && !recent()) answered.wait(lock, arrived);
        }
        // An answer that came during this call is the one it asked for, however late the caller woke up for it.
        return taken(std::chrono::steady_clock::now(), answers != had ? std::chrono::steady_clock::duration::max() : maxAge);
    }
    bool due(std::chrono::steady_clock::time_point now) const { return !asked || roundDue(now - askedAt, period); }
    // The period counts from here and not from when the thread gets to the source, which on a busy machine is later
    // by a time of its own every round. False when no thread could be started; the next call tries again.
    bool request(std::chrono::steady_clock::time_point now)
    {
        if (reading || wanted) return true;
        try {
            if (!thread.joinable()) thread = std::jthread([this](std::stop_token stop) { run(stop); });
        } catch (...) { return false; }
        wanted = asked = true;
        askedAt = now;
        wake.notify_one();
        return true;
    }
    std::shared_ptr<const T> taken(std::chrono::steady_clock::time_point now, std::chrono::steady_clock::duration keep)
    {
        if (!value || now - answeredAt > keep) return nullptr;
        shown = true;
        return value;
    }
    void run(std::stop_token stop)
    {
        std::unique_lock lock(mutex);
        while (wake.wait(lock, stop, [this] { return wanted; })) {
            // The owner is going away; an answer nobody will read is not worth waiting for.
            if (stop.stop_requested()) break;
            wanted = false; reading = true;
            lock.unlock();
            std::shared_ptr<const T> next;
            try { next = std::make_shared<const T>(read()); } catch (...) {}
            lock.lock();
            reading = false; ++completed;
            if (next) {
                // Joined under the lock: a reader that took the last answer meanwhile must not get it a second time.
                try { if (join && value && !shown) next = std::make_shared<const T>(join(*value, *next)); } catch (...) {}
                value = std::move(next); shown = false; ++answers;
                answeredAt = std::chrono::steady_clock::now();
            }
            if (std::exchange(again, false)) { wanted = true; askedAt = std::chrono::steady_clock::now(); }
            answered.notify_all();
        }
    }
    std::function<T()> read;
    Join join;
    std::chrono::milliseconds period;
    std::mutex mutex;
    std::condition_variable_any wake;
    std::condition_variable answered;
    std::shared_ptr<const T> value;
    std::chrono::steady_clock::time_point askedAt{}, answeredAt{};
    // completed counts the reads that ended, answers those that gave an answer.
    std::uint64_t completed{}, answers{};
    // shown: a reader has taken the last answer. again: the source is asked once more after the answer it works on.
    bool wanted{}, reading{}, asked{}, shown{}, again{};
    // Last, so that it stops and ends before the members it uses go away.
    std::jthread thread;
};

/// Closes handles on a thread of its own. Closing the last handle of a process that has ended makes the caller wait
/// until the kernel has released what is left of the process, for seconds on a busy machine, and a sample cannot wait.
class DeferredClose {
public:
    using Close = void (*)(HANDLE);
    explicit DeferredClose(Close close = [](HANDLE handle) { CloseHandle(handle); }) : close(close) {}
    DeferredClose(const DeferredClose&) = delete;
    DeferredClose& operator=(const DeferredClose&) = delete;
    /// Takes the handle over and returns at once; the handles still waiting are closed before this object goes away.
    void add(HANDLE handle)
    {
        try {
            std::lock_guard lock(mutex);
            // The thread first: a handle is listed only once nothing after it can fail, so it is closed in one place.
            if (!thread.joinable()) thread = std::jthread([this](std::stop_token stop) { run(stop); });
            waiting.push_back(handle);
            wake.notify_one();
        } catch (...) {
            // Without the thread or the memory for the list the handle is closed here; it must not stay open.
            close(handle);
        }
    }
private:
    void run(std::stop_token stop)
    {
        std::unique_lock lock(mutex);
        for (;;) {
            wake.wait(lock, stop, [this] { return !waiting.empty(); });
            if (waiting.empty()) return;
            std::vector<HANDLE> batch;
            batch.swap(waiting);
            lock.unlock();
            for (const auto handle : batch) close(handle);
            lock.lock();
        }
    }
    Close close;
    std::mutex mutex;
    std::condition_variable_any wake;
    std::vector<HANDLE> waiting;
    // Last, so that it closes what is waiting and ends before the members it uses go away.
    std::jthread thread;
};

}
