#pragma once
#include "core/process.hpp"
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

Metric<double> gpuTemperature(LUID luid, const GpuAdapterFunctions& functions = {});
bool gpuDisplayAlias(LUID luid);
/// Driver version and date, DirectX version and PCI location of the adapter, like the GPU page of Task Manager.
/// Loads the Direct3D runtime and the user-mode driver, so call it once per adapter and off the UI thread.
std::vector<HardwareFact> gpuFacts(IDXGIAdapter* adapter, LUID luid);
/// "12 (FL 12.1)": the Direct3D runtime that accepts the adapter and its highest feature level.
std::wstring gpuDirectXText(D3D_FEATURE_LEVEL level, bool direct3d12);
/// The driver date as MM/dd/yyyy; Windows stores it as midnight UTC.
std::wstring gpuDriverDate(FILETIME value);
}
