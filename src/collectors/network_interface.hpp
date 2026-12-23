#pragma once
#include <winsock2.h>
#include <ws2ipdef.h>
#include <iphlpapi.h>
#include <mstcpip.h>
#include <ifdef.h>
#include <ipifcons.h>
#include "background.hpp"
#include <algorithm>
#include <chrono>
#include <cstdint>
#include <cwctype>
#include <initializer_list>
#include <map>
#include <memory>
#include <optional>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

namespace nks {

enum class NetworkInterfaceClass { physical, vpn, pointToPoint, auxiliary };

struct NetworkInterfaceTraits {
    unsigned type{};
    TUNNEL_TYPE tunnel{TUNNEL_TYPE_NONE};
    bool hardware{}, connected{}, rasVpn{};
    std::wstring_view alias, description;
};

inline bool networkNameContains(std::wstring_view value, std::wstring_view hint)
{
    return std::search(value.begin(), value.end(), hint.begin(), hint.end(), [](wchar_t a, wchar_t b) {
        return std::towupper(a) == std::towupper(b);
    }) != value.end();
}

inline NetworkInterfaceClass classifyNetworkInterface(const NetworkInterfaceTraits& value)
{
    if (value.type == IF_TYPE_SOFTWARE_LOOPBACK) return NetworkInterfaceClass::auxiliary;
    if (value.rasVpn) return NetworkInterfaceClass::vpn;
    // Npcap reports Ethernet hardware flags; its driver description identifies the capture loopback.
    if (value.description == L"Npcap Loopback Adapter") return NetworkInterfaceClass::auxiliary;
    if (value.tunnel == TUNNEL_TYPE_6TO4 || value.tunnel == TUNNEL_TYPE_ISATAP
        || value.tunnel == TUNNEL_TYPE_TEREDO || value.tunnel == TUNNEL_TYPE_IPHTTPS) return NetworkInterfaceClass::auxiliary;
    for (const auto hint : {L"Wintun", L"TAP-Windows", L"WireGuard", L"OpenVPN", L"Tailscale", L"ZeroTier", L"SoftEther VPN", L"Cloudflare WARP",
        L"Cisco AnyConnect", L"Cisco Secure Client", L"Fortinet SSL VPN", L"Fortinet SSLVPN", L"FortiClient", L"PANGP Virtual Ethernet", L"GlobalProtect"})
        if (networkNameContains(value.description, hint) || networkNameContains(value.alias, hint)) return NetworkInterfaceClass::vpn;
    // Connected PPP includes native RAS VPNs even when RAS metadata is unavailable.
    if (value.type == IF_TYPE_PPP) return value.connected ? NetworkInterfaceClass::pointToPoint : NetworkInterfaceClass::auxiliary;
    if (value.type == IF_TYPE_TUNNEL || !value.hardware) return NetworkInterfaceClass::auxiliary;
    return NetworkInterfaceClass::physical;
}

inline const wchar_t* networkInterfaceClassName(NetworkInterfaceClass value)
{
    switch (value) {
    case NetworkInterfaceClass::physical: return L"Fyzické";
    case NetworkInterfaceClass::vpn: return L"VPN";
    case NetworkInterfaceClass::pointToPoint: return L"PPP";
    default: return L"Pomocné / virtuální";
    }
}

/// Addresses of one interface, one per line, and its connection profile name.
struct NetworkDetails {
    std::wstring ipv4, ipv6, name;
};

/// Lists the unicast addresses in use; IPv6 link-local addresses follow the others.
inline NetworkDetails unicastAddressText(const IP_ADAPTER_UNICAST_ADDRESS_LH* first)
{
    NetworkDetails result;
    std::wstring linkLocal;
    const auto append = [](std::wstring& list, const wchar_t* text) { if (!list.empty()) list += L'\n'; list += text; };
    for (auto* item = first; item; item = item->Next) {
        // Tentative, duplicate and expired addresses are not usable, e.g. the APIPA address of an unplugged adapter.
        if (item->DadState != IpDadStatePreferred || !item->Address.lpSockaddr) continue;
        wchar_t text[64]{};
        const auto family = item->Address.lpSockaddr->sa_family;
        if (family == AF_INET && item->Address.iSockaddrLength >= static_cast<INT>(sizeof(SOCKADDR_IN))) {
            RtlIpv4AddressToStringW(&reinterpret_cast<const SOCKADDR_IN*>(item->Address.lpSockaddr)->sin_addr, text);
            append(result.ipv4, text);
        } else if (family == AF_INET6 && item->Address.iSockaddrLength >= static_cast<INT>(sizeof(SOCKADDR_IN6))) {
            const auto& address = reinterpret_cast<const SOCKADDR_IN6*>(item->Address.lpSockaddr)->sin6_addr;
            RtlIpv6AddressToStringW(&address, text);
            append(IN6_IS_ADDR_LINKLOCAL(&address) ? linkLocal : result.ipv6, text);
        }
    }
    if (!linkLocal.empty()) append(result.ipv6, linkLocal.c_str());
    return result;
}

/// State of one WLAN interface; ssid and signal are set only while it is connected.
struct WifiLink {
    std::uint64_t luid{};
    bool connected{};
    unsigned signal{};
    std::wstring ssid;
};

/// The byte counters of one interface and when they were read; valid is false when the driver gave none.
struct InterfaceOctets {
    std::uint64_t received{}, sent{};
    bool valid{};
    std::chrono::steady_clock::time_point readAt{};
};

/// Reads the counters of one interface from its driver.
InterfaceOctets readInterfaceOctets(std::uint64_t luid);

/// The byte counters of the network interfaces. Reading them asks the driver of each interface, which takes long while
/// the machine is busy, so only connected interfaces are read at every sample. The counters of the others stand still:
/// they are read on first sight and then every refreshAfter.
class InterfaceCounters {
public:
    using Read = InterfaceOctets (*)(std::uint64_t luid);
    static constexpr std::chrono::seconds refreshAfter{15};
    explicit InterfaceCounters(Read read = readInterfaceOctets) : read(read) {}
    InterfaceOctets sample(std::uint64_t luid, bool connected, std::chrono::steady_clock::time_point now)
    {
        auto& entry = entries[luid];
        if (connected || !entry.known || now - entry.asked >= refreshAfter) {
            entry.value = read(luid);
            entry.asked = now; entry.known = true;
        }
        entry.sampled = true;
        return entry.value;
    }
    /// Ends one pass over the interfaces; those it left out are gone and forgotten.
    void endPass() { std::erase_if(entries, [](auto& item) { return !std::exchange(item.second.sampled, false); }); }
private:
    struct Entry {
        InterfaceOctets value;
        std::chrono::steady_clock::time_point asked{};
        bool known{}, sampled{};
    };
    Read read;
    std::map<std::uint64_t, Entry> entries;
};

/// Reads WLAN interfaces through wlanapi.dll, which is loaded on demand.
class WifiLinks {
public:
    WifiLinks() = default;
    WifiLinks(const WifiLinks&) = delete;
    WifiLinks& operator=(const WifiLinks&) = delete;
    ~WifiLinks();
    /// All WLAN interfaces, or nothing when the WLAN service or its library is unavailable.
    std::optional<std::vector<WifiLink>> read();
private:
    HANDLE handle{};
    std::chrono::steady_clock::time_point retryAt{};
};

}
