#pragma once
#include "core/resource.hpp"
#include <windows.h>
#include <winternl.h>
#include <d3dkmthk.h>
#include <d3dcommon.h>
#include <dxgi.h>

namespace nks {
struct GpuAdapterFunctions {
    decltype(&D3DKMTOpenAdapterFromLuid) open{D3DKMTOpenAdapterFromLuid};
    decltype(&D3DKMTQueryAdapterInfo) query{D3DKMTQueryAdapterInfo};
    decltype(&D3DKMTCloseAdapter) close{D3DKMTCloseAdapter};
};

/// Temperature, fan, power draw and clocks of one adapter, all from the adapter performance data of D3DKMT.
struct GpuSensors {
    Metric<double> temperature{0, SampleState::unavailable, MetricSource::gpuAdapter};
    GpuReadings readings;
};

/// Asks the adapter itself, which can power up one that sleeps; decideGpuTemperature has to allow it first.
/// One open adapter answers three queries (performance data, its limits, the performance data of node 0, the 3D engine).
/// Each value is read on its own: a driver that offers the fan but not the clock gives the fan and says why the clock is missing.
/// Zero is "not reported" for the power draw and the clocks, and for the fan unless the driver states a maximum fan speed,
/// which says that it reports fans and a stopped one is a real zero.
GpuSensors gpuSensors(LUID luid, const GpuAdapterFunctions& functions = {});
bool gpuDisplayAlias(LUID luid);
/// The PnP instance of the adapter with this LUID, found through the display device interfaces; empty when there is none.
std::wstring gpuAdapterInstance(LUID luid);
/// The instance to use for an adapter at an inventory: the one found before, or a new search. A search that found
/// nothing is not remembered, so an adapter whose interface was not there yet is found the next time.
std::wstring gpuInstanceFor(const std::wstring* found, LUID luid, std::wstring (*search)(LUID) = gpuAdapterInstance);
/// Driver version and date, DirectX version and PCI location of the adapter, like the GPU page of Task Manager.
/// Loads the Direct3D runtime and the user-mode driver, so call it once per adapter and off the UI thread.
std::vector<HardwareFact> gpuFacts(IDXGIAdapter* adapter, LUID luid, const std::wstring& instance);
/// "12 (FL 12.1)": the Direct3D runtime that accepts the adapter and its highest feature level.
std::wstring gpuDirectXText(D3D_FEATURE_LEVEL level, bool direct3d12);
/// The driver date as MM/dd/yyyy; Windows stores it as midnight UTC.
std::wstring gpuDriverDate(FILETIME value);
}
