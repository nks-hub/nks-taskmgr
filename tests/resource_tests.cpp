#include "core/resource.hpp"
#include "core/history.hpp"
#include "core/process_sampler.hpp"
#include "collectors/gpu_telemetry.hpp"
#include "collectors/pdh_counters.hpp"
#include "collectors/resource_collector.hpp"
#include <pdhmsg.h>
#include <algorithm>
#include <cmath>
#include <iostream>
#include <stdexcept>

namespace {
void require(bool value, const char* text) { if (!value) throw std::runtime_error(text); }
nks::NamedCounter engine(const wchar_t* name, double value, nks::SampleState state = nks::SampleState::valid)
{
    return {name, {value, state, nks::MetricSource::performanceCounter}};
}

constexpr LUID adapterLuid{0x12345678, 0x1234567};
constexpr D3DKMT_HANDLE adapterHandle = 42;
NTSTATUS openStatus{}, queryStatus{}, capsStatus{}, nodeStatus{};
D3DKMT_ADAPTER_PERFDATA perfData{};
D3DKMT_ADAPTER_PERFDATACAPS perfCaps{};
D3DKMT_NODE_PERFDATA nodeData{};
unsigned openCalls{}, closeCalls{}, perfCalls{}, capsCalls{}, nodeCalls{};

NTSTATUS APIENTRY openAdapter(const D3DKMT_OPENADAPTERFROMLUID* adapter)
{
    ++openCalls;
    require(adapter->AdapterLuid.LowPart == adapterLuid.LowPart && adapter->AdapterLuid.HighPart == adapterLuid.HighPart,
        "Sensor query opened a different GPU");
    if (openStatus >= 0) const_cast<D3DKMT_OPENADAPTERFROMLUID*>(adapter)->hAdapter = adapterHandle;
    return openStatus;
}

NTSTATUS APIENTRY queryAdapter(const D3DKMT_QUERYADAPTERINFO* query)
{
    require(openCalls == 1 && closeCalls == 0 && query->hAdapter == adapterHandle, "Sensor query did not use its open adapter");
    if (query->Type == KMTQAITYPE_ADAPTERPERFDATA) {
        ++perfCalls;
        require(query->PrivateDriverDataSize == sizeof(D3DKMT_ADAPTER_PERFDATA), "Wrong GPU performance data layout");
        auto& data = *static_cast<D3DKMT_ADAPTER_PERFDATA*>(query->pPrivateDriverData);
        require(data.PhysicalAdapterIndex == 0, "Sensor query changed physical adapter index");
        data = perfData;
        return queryStatus;
    }
    if (query->Type == KMTQAITYPE_ADAPTERPERFDATA_CAPS) {
        ++capsCalls;
        require(query->PrivateDriverDataSize == sizeof(D3DKMT_ADAPTER_PERFDATACAPS), "Wrong GPU performance limits layout");
        *static_cast<D3DKMT_ADAPTER_PERFDATACAPS*>(query->pPrivateDriverData) = perfCaps;
        return capsStatus;
    }
    require(query->Type == KMTQAITYPE_NODEPERFDATA && query->PrivateDriverDataSize == sizeof(D3DKMT_NODE_PERFDATA), "Unexpected GPU query");
    ++nodeCalls;
    auto& node = *static_cast<D3DKMT_NODE_PERFDATA*>(query->pPrivateDriverData);
    require(node.NodeOrdinal == 0 && node.PhysicalAdapterIndex == 0, "The engine clock was not asked for node 0");
    node = nodeData;
    return nodeStatus;
}

NTSTATUS APIENTRY closeAdapter(const D3DKMT_CLOSEADAPTER* adapter)
{
    ++closeCalls;
    require(adapter->hAdapter == adapterHandle, "Sensor query closed a different adapter");
    return 0;
}

void gpuSensorStates()
{
    using nks::SampleState;
    constexpr auto denied = static_cast<NTSTATUS>(0xc0000022u);
    constexpr auto unsupported = static_cast<NTSTATUS>(0xc00000bbu);
    constexpr auto invalidParameter = static_cast<NTSTATUS>(0xc000000du);
    constexpr auto invalidHandle = static_cast<NTSTATUS>(0xc0000008u);
    struct Expected { SampleState state; double value; };
    struct Case {
        const char* name;
        NTSTATUS open, perf, caps, node;
        ULONG temperature, fanRpm, rawPower, maxFan;
        ULONGLONG memoryHertz, engineHertz;
        Expected temperatureOut, fan, fanPercent, power, engine, memory;
        unsigned expectedPerf, expectedCaps, expectedNode;
    };
    const Expected none{SampleState::unavailable, 0}, bad{SampleState::error, 0}, deniedOut{SampleState::accessDenied, 0}, unsupportedOut{SampleState::unsupported, 0};
    const Case cases[] = {
        {"open access denied", denied, 0, 0, 0, 615, 1200, 500, 3000, 1, 1, deniedOut, deniedOut, deniedOut, deniedOut, deniedOut, deniedOut, 0, 0, 0},
        {"query access denied", 0, denied, 0, 0, 615, 1200, 500, 3000, 1, 1, deniedOut, deniedOut, deniedOut, deniedOut, deniedOut, deniedOut, 1, 0, 0},
        {"query not supported", 0, unsupported, 0, 0, 615, 1200, 500, 3000, 1, 1, unsupportedOut, unsupportedOut, unsupportedOut, unsupportedOut, unsupportedOut, unsupportedOut, 1, 0, 0},
        {"query invalid parameter", 0, invalidParameter, 0, 0, 615, 0, 0, 0, 0, 0, unsupportedOut, unsupportedOut, unsupportedOut, unsupportedOut, unsupportedOut, unsupportedOut, 1, 0, 0},
        {"other open failure", invalidHandle, 0, 0, 0, 615, 1200, 500, 3000, 1, 1, none, none, none, none, none, none, 0, 0, 0},
        {"other query failure", 0, invalidHandle, 0, 0, 615, 1200, 500, 3000, 1, 1, none, none, none, none, none, none, 1, 0, 0},
        {"nothing reported", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, none, none, none, none, none, none, 1, 1, 1},
        {"every value", 0, 0, 0, 0, 615, 1200, 855, 3000, 1'750'000'000ull, 2'100'000'000ull,
            {SampleState::valid, 61.5}, {SampleState::valid, 1200}, {SampleState::valid, 40}, {SampleState::valid, 85.5},
            {SampleState::valid, 2100}, {SampleState::valid, 1750}, 1, 1, 1},
        {"stopped fan with a stated maximum is zero", 0, 0, 0, 0, 500, 0, 100, 3000, 0, 0,
            {SampleState::valid, 50}, {SampleState::valid, 0}, {SampleState::valid, 0}, {SampleState::valid, 10}, none, none, 1, 1, 1},
        {"fan without a stated maximum is not reported", 0, 0, invalidHandle, 0, 500, 0, 100, 0, 0, 0,
            {SampleState::valid, 50}, none, none, {SampleState::valid, 10}, none, none, 1, 1, 1},
        {"fan above its maximum is capped", 0, 0, 0, 0, 500, 4500, 100, 3000, 0, 0,
            {SampleState::valid, 50}, {SampleState::valid, 4500}, {SampleState::valid, 100}, {SampleState::valid, 10}, none, none, 1, 1, 1},
        {"fan rpm without limits", 0, 0, unsupported, 0, 500, 900, 100, 3000, 0, 0,
            {SampleState::valid, 50}, {SampleState::valid, 900}, none, {SampleState::valid, 10}, none, none, 1, 1, 1},
        {"values out of range", 0, 0, 0, 0, 500, 200000, 20000, 3000, 2'000'000'000'000ull, 2'000'000'000'000ull,
            {SampleState::valid, 50}, bad, none, bad, bad, bad, 1, 1, 1},
        {"engine clock not supported", 0, 0, 0, unsupported, 500, 900, 100, 3000, 1'000'000'000ull, 0,
            {SampleState::valid, 50}, {SampleState::valid, 900}, {SampleState::valid, 30}, {SampleState::valid, 10}, unsupportedOut, {SampleState::valid, 1000}, 1, 1, 1},
    };
    const nks::GpuAdapterFunctions functions{openAdapter, queryAdapter, closeAdapter};
    unsigned failures = 0;
    for (const auto& test : cases) {
        openStatus = test.open; queryStatus = test.perf; capsStatus = test.caps; nodeStatus = test.node;
        perfData = {}; perfData.Temperature = test.temperature; perfData.FanRPM = test.fanRpm; perfData.Power = test.rawPower;
        perfData.MemoryFrequency = test.memoryHertz;
        perfCaps = {}; perfCaps.MaxFanRPM = test.maxFan;
        nodeData = {}; nodeData.Frequency = test.engineHertz;
        openCalls = closeCalls = perfCalls = capsCalls = nodeCalls = 0;
        try {
            const auto result = nks::gpuSensors(adapterLuid, functions);
            const auto same = [](const nks::Metric<double>& metric, const Expected& expected) {
                return metric.state == expected.state && metric.value == expected.value && metric.source == nks::MetricSource::gpuAdapter
                    && (metric.valid() || metric.value == 0);
            };
            require(same(result.temperature, test.temperatureOut), "Wrong GPU temperature state or value");
            require(same(result.readings.fanRpm, test.fan), "Wrong GPU fan speed state or value");
            require(same(result.readings.fanPercent, test.fanPercent), "Wrong GPU fan percent state or value");
            require(same(result.readings.power, test.power), "Wrong GPU power state or value");
            require(same(result.readings.engineClock, test.engine), "Wrong GPU engine clock state or value");
            require(same(result.readings.memoryClock, test.memory), "Wrong GPU memory clock state or value");
            require(openCalls == 1 && closeCalls == (test.open >= 0 ? 1u : 0u), "Sensor query leaked or closed an unopened adapter");
            require(perfCalls == test.expectedPerf && capsCalls == test.expectedCaps && nodeCalls == test.expectedNode, "Wrong number of GPU queries");
            std::cout << "PASS GPU sensors " << test.name << '\n';
        } catch (const std::exception& error) {
            ++failures;
            std::cerr << "FAIL GPU sensors " << test.name << ": " << error.what() << '\n';
        }
    }
    require(failures == 0, "GPU sensor state regressions failed");
}

void cpuPowerStates()
{
    using nks::SampleState;
    const auto counter = [](const wchar_t* name, double milliwatts, SampleState state = SampleState::valid) { return engine(name, milliwatts, state); };
    require(nks::cpuPackagePower({}).state == SampleState::unavailable, "Missing Energy Meter counters gave a value");
    std::vector<nks::NamedCounter> values{counter(L"RAPL_Package0_CORE", 4000), counter(L"RAPL_Package0_DRAM", 900)};
    require(nks::cpuPackagePower(values).state == SampleState::unavailable, "Instances other than the package gave a package power");
    values.push_back(counter(L"RAPL_Package0_PKG", 65500));
    auto result = nks::cpuPackagePower(values);
    require(result.valid() && result.value == 65.5 && result.source == nks::MetricSource::performanceCounter, "The package power was not read in watts");
    values.push_back(counter(L"rapl_package1_pkg", 20500));
    result = nks::cpuPackagePower(values);
    require(result.valid() && result.value == 86, "The packages of two sockets were not added");
    values.back().metric.state = SampleState::unavailable;
    require(nks::cpuPackagePower(values).state == SampleState::unavailable, "A package without a reading was left out of the sum");
    values.back() = counter(L"RAPL_Package1_PKG", 0);
    require(nks::cpuPackagePower(values).state == SampleState::unavailable, "A package power of zero was shown");
    values.back() = counter(L"RAPL_Package1_PKG", -5);
    require(nks::cpuPackagePower(values).state == SampleState::unavailable, "A negative package power was shown");
    values.back() = counter(L"RAPL_Package1_PKG", 5.0e9);
    result = nks::cpuPackagePower(values);
    require(result.state == SampleState::error && result.value == 0, "A package power above 2000 W was shown");
    values.back() = counter(L"RAPL_Package1_PKG", std::nan(""));
    require(nks::cpuPackagePower(values).state == SampleState::unavailable, "A NaN package power was shown");
    std::cout << "PASS CPU package power\n";
}

struct PdhInstance { std::wstring name; DWORD status; double value; };
std::vector<PdhInstance> pdhInstances;
PDH_STATUS pdhReadStatus{};

PDH_STATUS WINAPI fakePdhArray(PDH_HCOUNTER, DWORD, LPDWORD bytes, LPDWORD count, PPDH_FMT_COUNTERVALUE_ITEM_W items)
{
    DWORD required = static_cast<DWORD>(pdhInstances.size() * sizeof(PDH_FMT_COUNTERVALUE_ITEM_W));
    for (const auto& instance : pdhInstances) required += static_cast<DWORD>((instance.name.size() + 1) * sizeof(wchar_t));
    *count = static_cast<DWORD>(pdhInstances.size());
    if (!items || *bytes < required) { *bytes = required; return PDH_MORE_DATA; }
    if (pdhReadStatus != ERROR_SUCCESS) return pdhReadStatus;
    auto* names = reinterpret_cast<wchar_t*>(items + pdhInstances.size());
    for (std::size_t i = 0; i < pdhInstances.size(); ++i) {
        wcscpy_s(names, pdhInstances[i].name.size() + 1, pdhInstances[i].name.c_str());
        items[i].szName = names;
        items[i].FmtValue.CStatus = pdhInstances[i].status;
        items[i].FmtValue.doubleValue = pdhInstances[i].value;
        names += pdhInstances[i].name.size() + 1;
    }
    return ERROR_SUCCESS;
}

void pdhSampleStates()
{
    const auto counter = reinterpret_cast<PDH_HCOUNTER>(1);
    std::unique_ptr<std::byte[]> scratch;
    DWORD scratchBytes = 0;
    pdhInstances = {{L"0 C:", PDH_CSTATUS_VALID_DATA, 12}, {L"1 D:", PDH_CSTATUS_NEW_DATA, 3},
        {L"2 E:", PDH_CSTATUS_INVALID_DATA, 40}, {L"3 F:", PDH_CSTATUS_VALID_DATA, -1},
        {L"4 G:", PDH_CSTATUS_VALID_DATA, std::nan("")}, {L"5 H:", PDH_CSTATUS_NO_INSTANCE, 7}};
    auto values = nks::readCounterArray(counter, scratch, scratchBytes, fakePdhArray);
    require(values.size() == 6 && values[0].name == L"0 C:" && values[0].metric.valid() && values[0].metric.value == 12
        && values[1].metric.valid() && values[1].metric.value == 3, "Valid or new PDH data was not accepted");
    for (std::size_t i = 2; i < values.size(); ++i)
        require(values[i].metric.state == nks::SampleState::unavailable && values[i].metric.value == 0,
            "Invalid, negative, NaN or missing PDH instance became a measured value");
    pdhInstances.erase(pdhInstances.begin());
    values = nks::readCounterArray(counter, scratch, scratchBytes, fakePdhArray);
    require(values.size() == 5 && std::none_of(values.begin(), values.end(), [](const auto& v) { return v.name == L"0 C:"; }),
        "Vanished PDH instance kept a stale value");
    pdhInstances.push_back({L"6 I:", PDH_CSTATUS_VALID_DATA, 9});
    pdhInstances.push_back({L"7 J:", PDH_CSTATUS_VALID_DATA, 8});
    values = nks::readCounterArray(counter, scratch, scratchBytes, fakePdhArray);
    require(values.size() == 7 && values.back().name == L"7 J:" && values.back().metric.value == 8, "Added PDH instance was not read after growth");
    pdhReadStatus = PDH_INVALID_DATA;
    require(nks::readCounterArray(counter, scratch, scratchBytes, fakePdhArray).empty(), "Failed PDH array read returned stale instances");
    pdhReadStatus = ERROR_SUCCESS;
    require(nks::readCounterArray(nullptr, scratch, scratchBytes, fakePdhArray).empty(), "Missing PDH counter returned instances");
    std::cout << "PASS PDH sample states and vanished instances\n";
}
}

unsigned instanceSearches{};
std::wstring instanceSearch(LUID luid)
{
    ++instanceSearches;
    require(luid.LowPart == adapterLuid.LowPart && luid.HighPart == adapterLuid.HighPart, "The instance of a different GPU was searched for");
    return instanceSearches < 3 ? L"" : L"PCI\\VEN_0000&DEV_0000\\EXAMPLE";
}

// A search that found nothing is repeated at the next inventory; a found instance is kept without another search.
// A reading that came too late for its sample goes into the next one: rates weighed by the time each measured, the
// time of one disk operation by the operations each saw, amounts as the later reading has them.
void joinedReadings()
{
    using namespace nks;
    constexpr std::int64_t second = 1'000'000'000;
    const auto reading = [&](std::int64_t began, std::int64_t ended) {
        CounterReadings result;
        result.collected = true;
        for (std::size_t i = 0; i < PdhCounters::count; ++i) {
            const auto basis = i == 4 || i == 5 || i == 9 || i == 12 ? MeasurementBasis::gauge : MeasurementBasis::providerDefined;
            result.measurements[i] = measurementMetadata(MeasurementUnit::count, MeasurementNormalization::none, basis, ended, began);
        }
        return result;
    };
    const auto valid = [](double value) { return Metric<double>{value, SampleState::valid, MetricSource::performanceCounter}; };
    const auto value = [](const CounterReadings& from, std::size_t index, const wchar_t* name) {
        const auto found = std::find_if(from.values[index].begin(), from.values[index].end(), [&](const auto& item) { return item.name == name; });
        require(found != from.values[index].end(), "A joined reading lost an instance");
        return found->metric;
    };
    const auto close = [](double left, double right) { return std::abs(left - right) < 1e-9; };

    // One second in which the disk read hard, then three seconds in which it wrote a little.
    auto missed = reading(10 * second, 11 * second), next = reading(11 * second, 14 * second);
    missed.serial = 7; next.serial = 8;
    require(missed.measurements[1].cadenceNs == second && next.measurements[1].cadenceNs == 3 * second, "The test readings carry no cadence");
    missed.values[1] = {{L"0 C:", valid(400)}, {L"2 E:", valid(50)}};
    next.values[1] = {{L"0 C:", valid(0)}, {L"1 D:", valid(80)}, {L"2 E:", {0, SampleState::unavailable, MetricSource::performanceCounter}}};
    missed.values[4] = {{L"gpu", valid(10)}}; next.values[4] = {{L"gpu", valid(20)}};
    missed.values[10] = {{L"0 C:", valid(100)}, {L"3 F:", valid(0)}}; next.values[10] = {{L"0 C:", valid(0)}, {L"3 F:", valid(0)}};
    missed.values[11] = {{L"0 C:", valid(0)}, {L"3 F:", valid(0)}}; next.values[11] = {{L"0 C:", valid(100.0 / 3)}, {L"3 F:", valid(0)}};
    missed.values[6] = {{L"0 C:", valid(0.020)}, {L"3 F:", valid(0.004)}}; next.values[6] = {{L"0 C:", valid(0.001)}, {L"3 F:", valid(0.002)}};
    missed.values[7] = {{L"0 C:", valid(0.020)}}; next.values[7] = {{L"0 C:", valid(0)}};
    missed.values[8] = {{L"0 C:", valid(0)}}; next.values[8] = {{L"0 C:", valid(0.001)}};

    const auto joined = joinReadings(missed, next);
    require(joined.serial == 8 && joined.collected, "A joined reading is not the later one");
    require(close(value(joined, 1, L"0 C:").value, 100) && joined.measurements[1].cadenceNs == 4 * second,
        "A rate is not averaged over the time both readings measured");
    require(close(value(joined, 1, L"1 D:").value, 80) && !value(joined, 1, L"2 E:").valid(), "An instance only one reading measured was changed");
    require(close(value(joined, 4, L"gpu").value, 20) && joined.measurements[4].cadenceNs == 3 * second, "An amount is not that of the later reading");
    // 100 reads of 20 ms and 100 writes of 1 ms: a transfer took 10.5 ms, a read 20 ms and a write 1 ms.
    require(close(value(joined, 6, L"0 C:").value, 0.0105) && close(value(joined, 7, L"0 C:").value, 0.020) && close(value(joined, 8, L"0 C:").value, 0.001),
        "The time of one operation is not averaged over the operations both readings saw");
    require(close(value(joined, 6, L"3 F:").value, 0.002), "A disk without operations in both readings does not keep the later value");

    auto failed = missed;
    failed.collected = false;
    require(close(value(joinReadings(failed, next), 1, L"0 C:").value, 0) && close(value(joinReadings(reading(0, 0), next), 1, L"0 C:").value, 0),
        "A reading that failed, or one without a time it measured over, was joined");
    std::cout << "PASS joined counter readings\n";
}

void gpuInstanceRetried()
{
    std::wstring found = nks::gpuInstanceFor(nullptr, adapterLuid, instanceSearch);
    require(found.empty() && instanceSearches == 1, "A new adapter was not searched for");
    found = nks::gpuInstanceFor(&found, adapterLuid, instanceSearch);
    require(found.empty() && instanceSearches == 2, "A search that found nothing was remembered as the answer");
    found = nks::gpuInstanceFor(&found, adapterLuid, instanceSearch);
    require(found == L"PCI\\VEN_0000&DEV_0000\\EXAMPLE" && instanceSearches == 3, "An adapter whose interface appeared later was not found");
    found = nks::gpuInstanceFor(&found, adapterLuid, instanceSearch);
    require(found == L"PCI\\VEN_0000&DEV_0000\\EXAMPLE" && instanceSearches == 3, "A found instance was searched for again");
}

int main()
{
    try {
        gpuSensorStates();
        cpuPowerStates();
        gpuInstanceRetried();
        joinedReadings();
        require(nks::gpuDirectXText(D3D_FEATURE_LEVEL_12_1, true) == L"12 (FL 12.1)" && nks::gpuDirectXText(D3D_FEATURE_LEVEL_12_2, true) == L"12 (FL 12.2)"
            && nks::gpuDirectXText(D3D_FEATURE_LEVEL_10_1, false) == L"11 (FL 10.1)" && nks::gpuDirectXText(D3D_FEATURE_LEVEL_9_3, false) == L"11 (FL 9.3)",
            "Wrong DirectX version text");
        SYSTEMTIME day{2026, 11, 0, 28};
        FILETIME stored{};
        require(SystemTimeToFileTime(&day, &stored) && nks::gpuDriverDate(stored) == L"11/28/2026"
            && nks::gpuDriverDate({0xffffffffu, 0xffffffffu}) == L"nedostupné", "Wrong GPU driver date");
        pdhSampleStates();
        auto rate = nks::networkRate(300, 100, 2);
        require(rate.valid() && rate.value == 800, "Network rate must use bits and actual seconds");
        require(nks::networkRate(300, 100, 0).state == nks::SampleState::gap, "Zero interval accepted");
        require(nks::networkRate(300, 100, 31).state == nks::SampleState::gap, "Suspend interval accepted");
        require(nks::networkRate(99, 100, 1).state == nks::SampleState::gap, "Network reset accepted");
        const auto luid = L"luid_0x00000000_0x00000001";
        std::vector values{
            engine(L"pid_1_luid_0x00000000_0x00000001_phys_0_eng_0_engtype_3D", 30),
            engine(L"pid_2_luid_0x00000000_0x00000001_phys_0_eng_0_engtype_3D", 40),
            engine(L"pid_1_luid_0x00000000_0x00000001_phys_0_eng_1_engtype_Copy", 50),
            engine(L"pid_1_luid_0x00000000_0x00000002_phys_0_eng_0_engtype_3D", 99)
        };
        require(nks::busiestGpuEngine(values, luid).value == 70, "GPU must sum processes per engine, then take maximum");
        const auto separate = nks::gpuEngines(values, luid);
        require(separate.size() == 2 && separate[0].name == L"3D" && separate[0].utilization.value == 70
            && separate[1].name == L"Copy" && separate[1].utilization.value == 50, "GPU engine identities or independent values were lost");
        values[0].metric.value = 90;
        require(nks::busiestGpuEngine(values, luid).value == 100, "GPU above 100 percent was not capped");
        values[0].metric.state = nks::SampleState::unavailable;
        require(!nks::busiestGpuEngine(values, luid).valid(), "Partial GPU counters became valid zero");
        require(!nks::gpuEngines(values, luid)[0].utilization.valid() && nks::gpuEngines(values, luid)[1].utilization.valid(), "One invalid GPU engine invalidated unrelated engines");
        require(!nks::busiestGpuEngine({}, luid).valid(), "Absent GPU counters became valid zero");
        const std::vector upper{engine(L"pid_1_luid_0x00000002_0xABCDEF01_phys_0_eng_0_engtype_3D", 17)};
        require(nks::busiestGpuEngine(upper, L"luid_0x00000002_0xabcdef01").value == 17, "GPU LUID comparison must ignore hex letter case");
        const std::vector memoryCounters{engine(L"luid_0x00000002_0xABCDEF01_phys_0", 1024), engine(L"luid_0x00000002_0xABCDEF01_phys_1", 2048), engine(L"luid_0x00000002_0xABCDEF010_phys_0", 9999)};
        require(nks::gpuMemoryUsage(memoryCounters, L"luid_0x00000002_0xabcdef01").value == 3072, "GPU adapter memory was confused with another LUID");
        require(!nks::gpuMemoryUsage({}, luid).valid(), "Missing GPU memory became measured zero");
        nks::ResourceHistory gpuHistory;
        nks::ResourceRecord gpu;
        gpu.id = luid; gpu.kind = nks::ResourceKind::gpu; gpu.engines = separate;
        const auto gpuTime = std::chrono::steady_clock::time_point(std::chrono::seconds(1));
        gpuHistory.appendGpu(gpu, gpuTime);
        gpu.engines.clear(); gpuHistory.appendGpu(gpu, gpuTime + std::chrono::seconds(1));
        gpu.engines = separate; gpuHistory.appendGpu(gpu, gpuTime + std::chrono::seconds(2));
        const auto* engineHistory = gpuHistory.find(gpu.id + separate[0].id);
        require(engineHistory && engineHistory->size() == 3 && !engineHistory->at(1).metric.valid() && engineHistory->at(2).metric.valid(), "GPU history joined across a missing engine sample");
        nks::ProcessSnapshot snapshot;
        snapshot.memory = {1024, 256, 2000, 3000, 0, 0, 0, nks::SampleState::valid};
        auto resources = nks::systemResources(snapshot);
        require(resources[1].primary.value == 768 && resources[1].secondary.value == 256, "Physical memory accounting changed");
        snapshot.memory.availableBytes = 2048;
        require(!nks::systemResources(snapshot)[1].primary.valid(), "Invalid memory counters underflowed");
        nks::ProcessSnapshot cpus;
        cpus.logicalProcessors = 2;
        cpus.measuredAt = std::chrono::steady_clock::time_point(std::chrono::seconds(1));
        cpus.processors = {{0, 0, 100, 100, 100}, {0, 1, 100, 100, 100}};
        nks::ProcessSampler sampler;
        sampler.apply(cpus);
        require(cpus.processors[0].cpuPercent.state == nks::SampleState::first, "First logical CPU sample became measured zero");
        cpus.measuredAt += std::chrono::seconds(1);
        cpus.processors[0].kernel100ns += 100;
        cpus.processors[1].kernel100ns += 100;
        cpus.processors[1].idle100ns += 100;
        sampler.apply(cpus);
        require(cpus.processors[0].cpuPercent.value == 100 && cpus.processors[1].cpuPercent.value == 0 && cpus.processors[1].cpuPercent.valid(),
            "Independent logical CPUs were averaged together");
        cpus.measuredAt += std::chrono::seconds(1);
        cpus.processors[0].group = 1;
        sampler.apply(cpus);
        require(cpus.processors[0].cpuPercent.state == nks::SampleState::gap, "Changed logical CPU identity was joined to old history");
        nks::ProcessSnapshot reset;
        reset.logicalProcessors = 2;
        reset.measuredAt = std::chrono::steady_clock::time_point(std::chrono::seconds(1));
        reset.processorState = nks::SampleState::valid;
        reset.processors = {{0, 0, 100, 0, 50}, {0, 1, 100, 0, 50}};
        reset.systemKernel100ns = 200; reset.systemIdle100ns = 100;
        nks::ProcessSampler resetSampler;
        resetSampler.apply(reset);
        reset.measuredAt += std::chrono::seconds(1);
        reset.processors = {{0, 0, 0, 0, 0}, {0, 1, 300, 0, 100}};
        reset.systemKernel100ns = 300;
        resetSampler.apply(reset);
        require(reset.systemCpuPercent.state == nks::SampleState::gap && reset.processors[1].cpuPercent.value == 75,
            "Reset of one CPU was hidden by increases on another CPU");
        reset.measuredAt += std::chrono::seconds(1);
        reset.processors = {{0, 0, 100, 0, 50}, {0, 1, 400, 0, 150}};
        reset.systemKernel100ns = 500; reset.systemIdle100ns = 200;
        resetSampler.apply(reset);
        require(reset.systemCpuPercent.valid() && reset.systemCpuPercent.value == 50, "CPU did not recover after reset baseline");
        nks::HistorySeries series;
        for (std::size_t i = 0; i < series.capacity + 20; ++i)
            series.append({std::chrono::steady_clock::time_point(std::chrono::seconds(i)), {static_cast<double>(i)}});
        require(series.size() == series.capacity && series.at(0).metric.value == 20, "History did not evict oldest point");
        series.append(series.at(0));
        require(series.at(series.size() - 1).metric.value == series.capacity + 19, "Out of order history point appended");
        nks::ResourceHistory history;
        for (std::size_t i = 0; i < history.maximumSeries + 5; ++i)
            history.append(std::to_wstring(i), {std::chrono::steady_clock::time_point(std::chrono::seconds(i)), {1}});
        require(history.size() == history.maximumSeries && !history.find(L"0") && history.find(std::to_wstring(history.maximumSeries + 4)), "Hotplug history exceeded its limit");
        require(!nks::diskHealthResetPending(false, true, true) && !nks::diskHealthResetPending(false, true, false)
            && !nks::diskHealthResetPending(false, false, false) && !nks::diskHealthResetPending(true, false, false)
            && !nks::diskHealthResetPending(true, true, false), "A recorded disk health failure would be forgotten without the reading being switched on");
        require(nks::diskHealthResetPending(false, false, true) && nks::diskHealthResetPending(true, true, true)
            && nks::diskHealthResetPending(true, false, true), "Switching disk health reading back on would not forget the recorded failure");
        std::cout << "Resource calculations and bounded history passed\n";
        return 0;
    } catch (const std::exception& error) {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
