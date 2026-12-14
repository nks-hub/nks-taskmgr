#include "gpu_telemetry.hpp"
#include <cfgmgr32.h>
#include <d3d11.h>
#include <d3d12.h>
#include <initguid.h>
#include <devpkey.h>
#include <ntddvdeo.h>
#include <cwchar>

namespace nks {
namespace {

constexpr auto unavailable = L"nedostupné";

}

std::wstring gpuAdapterInstance(LUID luid)
{
    auto* guid = const_cast<GUID*>(&GUID_DISPLAY_DEVICE_ARRIVAL);
    std::vector<wchar_t> list;
    CONFIGRET status = CR_BUFFER_SMALL;
    for (int attempt = 0; attempt < 3 && status == CR_BUFFER_SMALL; ++attempt) {
        ULONG size = 0;
        if (CM_Get_Device_Interface_List_SizeW(&size, guid, nullptr, CM_GET_DEVICE_INTERFACE_LIST_PRESENT) != CR_SUCCESS || size < 2) return {};
        list.assign(size, L'\0');
        status = CM_Get_Device_Interface_ListW(guid, nullptr, list.data(), size, CM_GET_DEVICE_INTERFACE_LIST_PRESENT);
    }
    if (status != CR_SUCCESS) return {};
    for (const wchar_t* name = list.data(); name < list.data() + list.size() && *name; name += std::wcslen(name) + 1) {
        D3DKMT_OPENADAPTERFROMDEVICENAME open{};
        open.pDeviceName = name;
        if (D3DKMTOpenAdapterFromDeviceName(&open) < 0) continue;
        D3DKMT_CLOSEADAPTER close{open.hAdapter};
        D3DKMTCloseAdapter(&close);
        if (open.AdapterLuid.LowPart != luid.LowPart || open.AdapterLuid.HighPart != luid.HighPart) continue;
        wchar_t instance[MAX_DEVICE_ID_LEN]{};
        ULONG bytes = sizeof(instance);
        DEVPROPTYPE type{};
        if (CM_Get_Device_Interface_PropertyW(name, &DEVPKEY_Device_InstanceId, &type, reinterpret_cast<PBYTE>(instance), &bytes, 0) == CR_SUCCESS
            && type == DEVPROP_TYPE_STRING) return instance;
    }
    return {};
}

std::wstring gpuInstanceFor(const std::wstring* found, LUID luid, std::wstring (*search)(LUID))
{
    return found && !found->empty() ? *found : search(luid);
}

namespace {

std::wstring adapterLocation(LUID luid)
{
    D3DKMT_OPENADAPTERFROMLUID adapter{};
    adapter.AdapterLuid = luid;
    if (D3DKMTOpenAdapterFromLuid(&adapter) < 0) return unavailable;
    D3DKMT_ADAPTERADDRESS address{};
    D3DKMT_QUERYADAPTERINFO query{adapter.hAdapter, KMTQAITYPE_ADAPTERADDRESS, &address, sizeof(address)};
    const auto status = D3DKMTQueryAdapterInfo(&query);
    D3DKMT_CLOSEADAPTER close{adapter.hAdapter};
    D3DKMTCloseAdapter(&close);
    if (status < 0) return unavailable;
    return L"Sběrnice PCI " + std::to_wstring(address.BusNumber) + L", zařízení " + std::to_wstring(address.DeviceNumber)
        + L", funkce " + std::to_wstring(address.FunctionNumber);
}

std::wstring directX(IDXGIAdapter* adapter)
{
    // The runtimes stay loaded: the user-mode driver they load may keep its own threads.
    static const auto d3d12 = LoadLibraryExW(L"d3d12.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (const auto create = d3d12 ? reinterpret_cast<PFN_D3D12_CREATE_DEVICE>(GetProcAddress(d3d12, "D3D12CreateDevice")) : nullptr) {
        // Without an output pointer the runtime only tests whether a device of that level could be created.
        for (const auto level : {D3D_FEATURE_LEVEL_12_2, D3D_FEATURE_LEVEL_12_1, D3D_FEATURE_LEVEL_12_0, D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0})
            if (SUCCEEDED(create(adapter, level, __uuidof(ID3D12Device), nullptr))) return gpuDirectXText(level, true);
    }
    static const auto d3d11 = LoadLibraryExW(L"d3d11.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (const auto create = d3d11 ? reinterpret_cast<PFN_D3D11_CREATE_DEVICE>(GetProcAddress(d3d11, "D3D11CreateDevice")) : nullptr) {
        constexpr D3D_FEATURE_LEVEL levels[]{D3D_FEATURE_LEVEL_12_1, D3D_FEATURE_LEVEL_12_0, D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0,
            D3D_FEATURE_LEVEL_10_1, D3D_FEATURE_LEVEL_10_0, D3D_FEATURE_LEVEL_9_3, D3D_FEATURE_LEVEL_9_2, D3D_FEATURE_LEVEL_9_1};
        D3D_FEATURE_LEVEL level{};
        if (SUCCEEDED(create(adapter, D3D_DRIVER_TYPE_UNKNOWN, nullptr, 0, levels, ARRAYSIZE(levels), D3D11_SDK_VERSION, nullptr, &level, nullptr)))
            return gpuDirectXText(level, false);
    }
    return unavailable;
}

}

bool gpuDisplayAlias(LUID luid)
{
    D3DKMT_OPENADAPTERFROMLUID adapter{};
    adapter.AdapterLuid = luid;
    if (D3DKMTOpenAdapterFromLuid(&adapter) < 0) return false;
    D3DKMT_ADAPTERTYPE type{};
    D3DKMT_QUERYADAPTERINFO query{adapter.hAdapter, KMTQAITYPE_ADAPTERTYPE, &type, sizeof(type)};
    const auto status = D3DKMTQueryAdapterInfo(&query);
    D3DKMT_CLOSEADAPTER close{adapter.hAdapter};
    D3DKMTCloseAdapter(&close);
    // DXGI can expose an RDP indirect-display alias with Flags == 0.
    return status >= 0 && (type.SoftwareDevice || (type.IndirectDisplayDevice && !type.RenderSupported));
}

Metric<double> gpuTemperature(LUID luid, const GpuAdapterFunctions& functions)
{
    constexpr auto accessDenied = static_cast<NTSTATUS>(0xc0000022u);
    Metric<double> result{0, SampleState::unavailable, MetricSource::gpuAdapter};
    D3DKMT_OPENADAPTERFROMLUID adapter{};
    adapter.AdapterLuid = luid;
    const auto openStatus = functions.open(&adapter);
    if (openStatus < 0) {
        if (openStatus == accessDenied) result.state = SampleState::accessDenied;
        return result;
    }
    D3DKMT_ADAPTER_PERFDATA data{};
    D3DKMT_QUERYADAPTERINFO query{adapter.hAdapter, KMTQAITYPE_ADAPTERPERFDATA, &data, sizeof(data)};
    const auto status = functions.query(&query);
    D3DKMT_CLOSEADAPTER close{adapter.hAdapter};
    functions.close(&close);
    if (status >= 0 && data.Temperature > 0 && data.Temperature < 2000) {
        result.value = data.Temperature / 10.; result.state = SampleState::valid;
    } else if (status == static_cast<NTSTATUS>(0xc00000bbu) || status == static_cast<NTSTATUS>(0xc000000du)) {
        result.state = SampleState::unsupported;
    } else if (status == accessDenied) {
        result.state = SampleState::accessDenied;
    }
    return result;
}

std::vector<HardwareFact> gpuFacts(IDXGIAdapter* adapter, LUID luid, const std::wstring& instance)
{
    std::wstring version = unavailable, date = unavailable;
    DEVINST node{};
    if (!instance.empty() && CM_Locate_DevNodeW(&node, const_cast<wchar_t*>(instance.c_str()), CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS) {
        wchar_t text[128]{};
        FILETIME time{};
        DEVPROPTYPE type{};
        ULONG bytes = sizeof(text);
        if (CM_Get_DevNode_PropertyW(node, &DEVPKEY_Device_DriverVersion, &type, reinterpret_cast<PBYTE>(text), &bytes, 0) == CR_SUCCESS
            && type == DEVPROP_TYPE_STRING && text[0]) version = text;
        bytes = sizeof(time);
        if (CM_Get_DevNode_PropertyW(node, &DEVPKEY_Device_DriverDate, &type, reinterpret_cast<PBYTE>(&time), &bytes, 0) == CR_SUCCESS
            && type == DEVPROP_TYPE_FILETIME) date = gpuDriverDate(time);
    }
    return {{L"Verze ovladače", version}, {L"Datum ovladače", date}, {L"Verze DirectX", directX(adapter)}, {L"Umístění", adapterLocation(luid)}};
}

std::wstring gpuDirectXText(D3D_FEATURE_LEVEL level, bool direct3d12)
{
    return (direct3d12 ? L"12 (FL " : L"11 (FL ") + std::to_wstring(level >> 12) + L'.' + std::to_wstring((level >> 8) & 0xf) + L')';
}

std::wstring gpuDriverDate(FILETIME value)
{
    SYSTEMTIME date{};
    if (!FileTimeToSystemTime(&value, &date)) return unavailable;
    wchar_t text[16]{};
    swprintf_s(text, L"%02hu/%02hu/%04hu", date.wMonth, date.wDay, date.wYear);
    return text;
}

}
