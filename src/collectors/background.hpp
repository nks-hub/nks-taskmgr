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

/// The last answer of a source that can take long, such as a system service on a busy machine. The source is asked on
/// a thread of its own, so whoever reads the answer never waits for it.
template<class T>
class Refreshed {
public:
    Refreshed(std::function<T()> read, std::chrono::milliseconds period) : read(std::move(read)), period(period) {}
    Refreshed(const Refreshed&) = delete;
    Refreshed& operator=(const Refreshed&) = delete;
    /// The last answer if it is at most keep old, otherwise null. The source is asked again once its last answer is
    /// older than the period, and only as long as somebody calls this. An answer the source failed to give changes nothing.
    std::shared_ptr<const T> latest(std::chrono::steady_clock::duration keep = std::chrono::steady_clock::duration::max())
    {
        const auto now = std::chrono::steady_clock::now();
        std::lock_guard lock(mutex);
        if (!asked || now - askedAt >= period) request();
        return value && now - answeredAt <= keep ? value : nullptr;
    }
    /// Has the source asked now, unless it is being asked already. Never waits.
    void ask() { std::lock_guard lock(mutex); request(); }
    /// The answer the source is working on when that comes within wait; otherwise the last answer, as long as it is
    /// at most maxAge old. Without such an answer the call waits for the source however long that takes, so a source
    /// that hangs is ended by the deadline of whoever called. Null when the source failed and never answered.
    std::shared_ptr<const T> answer(std::chrono::milliseconds wait, std::chrono::steady_clock::duration maxAge)
    {
        std::unique_lock lock(mutex);
        const auto recent = [&] { return value && std::chrono::steady_clock::now() - answeredAt <= maxAge; };
        if (!wanted && !reading && (recent() || !request())) return value;
        const auto arrived = [this, awaited = completed + 1] { return completed >= awaited; };
        if (!answered.wait_for(lock, wait, arrived) && !recent()) answered.wait(lock, arrived);
        return value;
    }
    /// Asks the source and takes its answer as answer() does.
    std::shared_ptr<const T> fresh(std::chrono::milliseconds wait, std::chrono::steady_clock::duration maxAge)
    {
        ask();
        return answer(wait, maxAge);
    }
private:
    // Has the source asked, unless it is being asked already. False when no thread could be started for it; the next
    // call tries again.
    bool request()
    {
        if (reading || wanted) return true;
        try {
            if (!thread.joinable()) thread = std::jthread([this](std::stop_token stop) { run(stop); });
        } catch (const std::system_error&) { return false; }
        wanted = true;
        wake.notify_one();
        return true;
    }
    void run(std::stop_token stop)
    {
        std::unique_lock lock(mutex);
        while (wake.wait(lock, stop, [this] { return wanted; })) {
            wanted = false; reading = true; asked = true;
            askedAt = std::chrono::steady_clock::now();
            lock.unlock();
            std::shared_ptr<const T> next;
            try { next = std::make_shared<const T>(read()); } catch (...) {}
            lock.lock();
            reading = false; ++completed;
            if (next) { value = std::move(next); answeredAt = std::chrono::steady_clock::now(); }
            answered.notify_all();
        }
    }
    std::function<T()> read;
    std::chrono::milliseconds period;
    std::mutex mutex;
    std::condition_variable_any wake;
    std::condition_variable answered;
    std::shared_ptr<const T> value;
    std::chrono::steady_clock::time_point askedAt{}, answeredAt{};
    std::uint64_t completed{};
    bool wanted{}, reading{}, asked{};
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
            waiting.push_back(handle);
            try {
                if (!thread.joinable()) thread = std::jthread([this](std::stop_token stop) { run(stop); });
            } catch (const std::system_error&) { waiting.pop_back(); throw; }
            wake.notify_one();
        } catch (const std::exception&) {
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
