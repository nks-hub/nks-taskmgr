// Time of one round of every data source of the collector, measured the way the collector worker calls it.
// Prints one line per source: name, rounds, median, 90th percentile and maximum wall time in milliseconds, and the
// average processor time of the whole process per round. Nothing is written except a temporary folder for the disk
// health records, which is removed again.
#include "collectors/process_collector.hpp"
#include "collectors/resource_collector.hpp"
#include "collectors/service_collector.hpp"
#include "core/process_sampler.hpp"

#include <iphlpapi.h>
#include <winsock2.h>

#include <algorithm>
#include <chrono>
#include <cstdio>
#include <functional>
#include <iostream>
#include <string>
#include <thread>
#include <vector>

namespace {

using Clock = std::chrono::steady_clock;

double processCpuMs()
{
    FILETIME create, exit, kernel, user;
    GetProcessTimes(GetCurrentProcess(), &create, &exit, &kernel, &user);
    const auto value = [](const FILETIME& time) { return static_cast<double>((static_cast<unsigned long long>(time.dwHighDateTime) << 32) | time.dwLowDateTime) / 10000.0; };
    return value(kernel) + value(user);
}

double percentile(std::vector<double> values, double fraction)
{
    std::sort(values.begin(), values.end());
    return values[static_cast<std::size_t>(fraction * static_cast<double>(values.size() - 1) + 0.5)];
}

/// Runs the round warmup + rounds times with a pause between them; the pause keeps rate counters meaningful.
void measure(const char* name, int rounds, int pauseMs, const std::function<void()>& round)
{
    for (int i = 0; i < 3; ++i) { round(); std::this_thread::sleep_for(std::chrono::milliseconds(pauseMs)); }
    std::vector<double> wall;
    // Over the pauses as well: a source that is read on a thread of its own goes on after the round has returned.
    const double before = processCpuMs();
    for (int i = 0; i < rounds; ++i) {
        const auto began = Clock::now();
        round();
        wall.push_back(std::chrono::duration<double, std::milli>(Clock::now() - began).count());
        std::this_thread::sleep_for(std::chrono::milliseconds(pauseMs));
    }
    const double cpu = processCpuMs() - before;
    std::printf("source %-28s rounds=%d median=%.2f p90=%.2f max=%.2f cpu_avg=%.2f\n", name, rounds, percentile(wall, 0.5), percentile(wall, 0.9), percentile(wall, 1.0), cpu / rounds);
    std::fflush(stdout);
}

unsigned socketTables()
{
    unsigned rows = 0;
    struct Table { ULONG family; TCP_TABLE_CLASS tcp; UDP_TABLE_CLASS udp; };
    for (const Table& table : {Table{AF_INET, TCP_TABLE_OWNER_PID_ALL, UDP_TABLE_OWNER_PID}, Table{AF_INET6, TCP_TABLE_OWNER_PID_ALL, UDP_TABLE_OWNER_PID}}) {
        for (int kind = 0; kind < 2; ++kind) {
            std::vector<char> buffer(1 << 16);
            for (int attempt = 0; attempt < 4; ++attempt) {
                DWORD size = static_cast<DWORD>(buffer.size());
                const DWORD status = kind == 0 ? GetExtendedTcpTable(buffer.data(), &size, FALSE, table.family, table.tcp, 0)
                                               : GetExtendedUdpTable(buffer.data(), &size, FALSE, table.family, table.udp, 0);
                if (status == ERROR_INSUFFICIENT_BUFFER) { buffer.resize(size + 4096); continue; }
                if (status == NO_ERROR) rows += *reinterpret_cast<DWORD*>(buffer.data());
                break;
            }
        }
    }
    return rows;
}

std::wstring guardFolder()
{
    wchar_t path[MAX_PATH + 2]{};
    GetTempPathW(MAX_PATH + 1, path);
    return std::wstring(path) + L"nks-source-bench-" + std::to_wstring(GetCurrentProcessId());
}

}

int main()
{
    try {
        int rounds = 60;
        {
            nks::ProcessCollector collector(nks::ProcessIdentityPreference::sequenceNumberWhenSupported);
            nks::ProcessSampler sampler;
            measure("process list (collect+apply)", rounds, 250, [&] { auto snapshot = collector.collect(); sampler.apply(snapshot); });
            measure("system counters only", rounds, 250, [&] { auto snapshot = collector.collect(false); (void)snapshot; });
        }
        {
            nks::ResourceCollector collector;
            nks::ResourceOptions plain;
            plain.diskHealth = false;
            measure("resources: disks+network+gpu", rounds, 250, [&] { auto snapshot = collector.collect(plain); (void)snapshot; });
        }
        {
            nks::ResourceCollector collector;
            nks::ResourceOptions sensors;
            sensors.diskHealth = false; sensors.cpuSensors = true;
            measure("resources + cpu sensors", rounds, 250, [&] { auto snapshot = collector.collect(sensors); (void)snapshot; });
        }
        {
            const auto folder = guardFolder();
            {
                nks::ResourceCollector collector(std::make_unique<nks::DiskHealthGuard>(folder));
                nks::ResourceOptions health;
                measure("resources + disk health", 3 * rounds, 250, [&] { auto snapshot = collector.collect(health); (void)snapshot; });
            }
            RemoveDirectoryW(folder.c_str());
        }
        {
            nks::ServiceCollector collector;
            measure("services list", rounds, 250, [&] { auto snapshot = collector.collect(); (void)snapshot; });
        }
        unsigned rows = 0;
        measure("connections (tcp+udp, v4+v6)", rounds, 250, [&] { rows = socketTables(); });
        std::printf("connection rows %u\n", rows);
        return 0;
    } catch (const std::exception& error) {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
