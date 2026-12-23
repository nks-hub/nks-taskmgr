#include "collectors/network_interface.hpp"
#include <atomic>
#include <iostream>
#include <map>
#include <stdexcept>
#include <thread>
#include <vector>

namespace {

using Clock = std::chrono::steady_clock;
using namespace std::chrono_literals;

std::map<std::uint64_t, unsigned> counterReads;

nks::InterfaceOctets countedRead(std::uint64_t luid)
{
    const auto reads = ++counterReads[luid];
    // Interface 9 has a driver that does not answer.
    return {1000ull * reads, 10ull * reads, luid != 9, Clock::time_point{} + std::chrono::seconds(reads)};
}

void require(bool value, const char* message) { if (!value) throw std::runtime_error(message); }

template<class Ready>
void waitFor(Ready ready, const char* message)
{
    const auto deadline = Clock::now() + 20s;
    while (!ready()) {
        require(Clock::now() < deadline, message);
        std::this_thread::sleep_for(2ms);
    }
}

// Lets a held up source go on when a check fails. Declared after the source and whatever waits for it, so that those
// can end.
struct Release {
    std::atomic<int>& release;
    ~Release() { release.store(1000); }
};

// Counters are read from the driver of each interface, so only the interfaces that move data are read at every sample.
void interfaceCounters()
{
    nks::InterfaceCounters counters(countedRead);
    const auto start = Clock::time_point{} + 1h;
    const auto refresh = nks::InterfaceCounters::refreshAfter;
    for (int second = 0; second < 5; ++second) {
        const auto connected = counters.sample(1, true, start + std::chrono::seconds(second));
        const auto idle = counters.sample(2, false, start + std::chrono::seconds(second));
        require(connected.valid && connected.received == 1000ull * (second + 1) && connected.sent == 10ull * (second + 1),
            "a connected interface is not read at every sample");
        require(connected.readAt == Clock::time_point{} + std::chrono::seconds(second + 1), "the time of the read is lost");
        require(idle.valid && idle.received == 1000 && idle.sent == 10, "a disconnected interface does not keep its counters");
        counters.endPass();
    }
    require(counterReads[1] == 5 && counterReads[2] == 1, "a disconnected interface is read at every sample");
    require(counters.sample(2, false, start + refresh - 1s).received == 1000, "a disconnected interface is read again too early");
    require(counters.sample(2, false, start + refresh).received == 2000 && counterReads[2] == 2,
        "a disconnected interface is never read again");
    require(counters.sample(2, true, start + refresh + 1s).received == 3000, "an interface that connected waits for its counters");
    require(!counters.sample(9, true, start).valid && !counters.sample(9, true, start + 1s).valid && counterReads[9] == 2,
        "counters that could not be read are shown as valid or not asked for again");
    counters.sample(1, true, start + refresh + 1s);
    counters.endPass();
    // Interface 2 was left out of a whole pass: it is gone, and one that comes back under the same number starts anew.
    counters.sample(1, true, start + refresh + 2s);
    counters.endPass();
    require(counters.sample(2, false, start + refresh + 3s).received == 4000 && counterReads[2] == 4,
        "an interface that came back shows the counters of the one before it");
    std::cout << "PASS network counters: connected every sample, others every " << refresh.count() << " s\n";
}

// Names, addresses and Wi-Fi links come from system services that answer late on a busy machine; a sample shows
// the last answer and never waits for the next one.
void refreshedAnswers()
{
    std::atomic<int> reads{}, release{};
    std::atomic<bool> fail{};
    {
        nks::Refreshed<int> value([&] {
            const auto number = ++reads;
            while (release.load() < number) std::this_thread::sleep_for(1ms);
            if (fail.load()) throw std::runtime_error("service unavailable");
            return number * 10;
        }, 50ms);
        const Release guard{release};
        require(reads.load() == 0, "the source is asked before anyone wants its answer");
        require(!value.latest(), "an answer exists before the source gave one");
        waitFor([&] { return reads.load() == 1; }, "the source is never asked");
        // The source is still busy with its first answer; none of these calls may wait for it.
        for (int i = 0; i < 1000; ++i) require(!value.latest(), "a reader got an answer the source has not given");
        require(reads.load() == 1, "a busy source is asked again");
        release.store(1);
        waitFor([&] { const auto answer = value.latest(); return answer && *answer == 10; }, "the first answer never arrived");
        waitFor([&] { value.latest(); return reads.load() == 2; }, "the source is not asked again after its period");
        const auto shown = value.latest();
        require(shown && *shown == 10, "the last answer disappears while the next one is on its way");
        fail.store(true);
        release.store(2);
        waitFor([&] { value.latest(); return reads.load() == 3; }, "a failed read stops the refreshing");
        const auto kept = value.latest();
        require(kept && *kept == 10, "a failed read replaces the last answer");
        require(!value.latest(0ms), "an answer older than the reader accepts is returned");
        fail.store(false);
        release.store(3);
        waitFor([&] { const auto answer = value.latest(); return answer && *answer == 30; }, "no answer after a failed read");
        require(value.latest(1h) != nullptr, "a fresh answer is withheld");
    }
    const auto after = reads.load();
    std::this_thread::sleep_for(120ms);
    require(reads.load() == after, "the source is asked after its owner is gone");
    std::cout << "PASS refreshed answers: readers never wait, the last answer stays\n";
}

// The period counts from when the source was asked. Samples come a whole interval apart, so a period of one interval
// must not skip every other sample because the thread got to the source a moment after it was asked.
void refreshPeriod()
{
    std::atomic<int> reads{};
    nks::Refreshed<int> value([&] { return ++reads; }, 600ms);
    const auto began = Clock::now();
    waitFor([&] { return value.latest() != nullptr; }, "the source never answered");
    for (int i = 0; i < 100; ++i) value.latest();
    std::this_thread::sleep_for(20ms);
    // On a machine too busy to get here in time the check says nothing and is left out.
    require(Clock::now() - began >= 600ms - nks::roundSlack || reads.load() == 1, "a source is asked again before its period is over");
    std::this_thread::sleep_until(began + 600ms - nks::roundSlack / 2);
    value.latest();
    waitFor([&] { return reads.load() == 2; }, "a source is not asked again one period after it was asked");
    std::cout << "PASS refresh period: counted from the asking, a sample one period later asks again\n";
}

// A fact that is good to have but not worth a late sample: its source is waited for briefly and never longer.
void soonAnswers()
{
    std::atomic<int> reads{}, release{};
    const auto held = [&] {
        const auto number = ++reads;
        while (release.load() < number) std::this_thread::sleep_for(1ms);
        return number * 10;
    };
    nks::Refreshed<int> value(held, 0ms), timed(held, 1h);
    std::jthread releaser;
    const Release guard{release};
    auto before = Clock::now();
    require(!value.soon(50ms), "an answer exists before the source gave one");
    auto waited = Clock::now() - before;
    require(waited >= 50ms && waited < 5s, "a source without an answer was not waited for, or it kept the caller");
    waitFor([&] { return reads.load() == 1; }, "a source without an answer is not asked");
    releaser = std::jthread([&] { std::this_thread::sleep_for(50ms); release.store(1); });
    const auto first = value.soon(10s);
    require(first && *first == 10, "an answer that came within the wait was not returned");
    // The source is held up again: the last answer is shown once the wait is over.
    before = Clock::now();
    const auto late = value.soon(30ms);
    waited = Clock::now() - before;
    require(late && *late == 10 && waited >= 30ms && waited < 5s, "a late source kept the caller or lost the last answer");
    waitFor([&] { return reads.load() == 2; }, "a source whose answer is wanted is not asked");
    require(!value.soon(1ms, 0ms), "an answer older than the reader accepts is returned");
    release.store(3);
    const auto asked = timed.soon(10s);
    require(asked && *asked == 30, "the first answer of a source with a period was not waited for");
    before = Clock::now();
    const auto kept = timed.soon(10s);
    require(kept && *kept == 30 && reads.load() == 3 && Clock::now() - before < 5s, "a source was asked or waited for before its period was over");
    std::cout << "PASS soon answers: a source is waited for briefly, the last answer stays meanwhile\n";
}

// A counter reading tells what happened since the reading before it. One that came after its sample had gone on is
// joined with the next one, so that no sample skips what it measured.
void joinedAnswers()
{
    using Reading = std::vector<int>;
    std::atomic<int> reads{}, release{};
    nks::Refreshed<Reading> value([&] {
        const auto number = ++reads;
        while (release.load() < number) std::this_thread::sleep_for(1ms);
        return Reading{number};
    }, 0ms, [](const Reading& missed, const Reading& next) {
        auto both = missed;
        both.insert(both.end(), next.begin(), next.end());
        return both;
    });
    const Release guard{release};
    release.store(1);
    const auto first = value.fresh(10s, 1h);
    require(first && *first == Reading{1}, "the first reading is not shown as it came");
    const auto late = value.fresh(20ms, 1h);
    require(late && *late == Reading{1}, "a late reading kept the sample");
    // Reading 3 is asked for while the source still works on reading 2, so no reader can take reading 2 in between.
    waitFor([&] { return reads.load() == 2; }, "a source asked for a newer answer did not start on it");
    value.renew();
    release.store(2);
    waitFor([&] { return reads.load() == 3; }, "a source asked for one more answer did not start on it");
    release.store(3);
    const auto joined = value.answer(10s, 1h);
    require(joined && *joined == (Reading{2, 3}), "a reading that came late was dropped instead of joined with the next one");
    release.store(4);
    const auto next = value.fresh(10s, 1h);
    require(next && *next == Reading{4}, "a reading that was shown is counted a second time");
    std::cout << "PASS joined answers: a reading no sample has shown goes into the next one\n";
}

// Counters that a driver or a busy graphics adapter gives late must not hold a sample: the newest answer is waited for
// only briefly and the last one is shown meanwhile. Without an answer that is recent enough the sample waits, so that
// whoever asked for it gives up on a source that hangs.
void freshAnswers()
{
    std::atomic<int> reads{}, release{};
    std::atomic<bool> fail{};
    nks::Refreshed<int> value([&] {
        const auto number = ++reads;
        while (release.load() < number) std::this_thread::sleep_for(1ms);
        if (fail.load()) throw std::runtime_error("counters unavailable");
        return number * 10;
    }, 0ms);
    struct Asked {
        std::atomic<bool> done{};
        std::shared_ptr<const int> answer;
        std::jthread thread;
    } first, stale;
    const Release guard{release};
    const auto ask = [&](Asked& asked, std::chrono::milliseconds wait, std::chrono::milliseconds maxAge) {
        asked.thread = std::jthread([&asked, &value, wait, maxAge] { asked.answer = value.fresh(wait, maxAge); asked.done.store(true); });
    };
    ask(first, 20ms, 1h);
    std::this_thread::sleep_for(300ms);
    require(!first.done.load(), "a sample went on before the source gave any answer");
    release.store(1);
    waitFor([&] { return first.done.load(); }, "the first answer was never returned");
    require(first.answer && *first.answer == 10, "the first answer is not the one that was waited for");
    release.store(2);
    const auto inTime = value.fresh(10s, 1h);
    require(inTime && *inTime == 20 && reads.load() == 2, "an answer that came in time was not returned");
    // The source is held up now: the call returns the last answer once its wait is over.
    const auto before = Clock::now();
    const auto late = value.fresh(50ms, 1h);
    const auto waited = Clock::now() - before;
    require(late && *late == 20 && waited >= 50ms && waited < 5s, "a held up source kept the caller or lost the last answer");
    waitFor([&] { return reads.load() == 3; }, "a source is not asked by the call that wants its answer");
    const auto again = value.fresh(1ms, 1h);
    require(again && *again == 20 && reads.load() == 3, "a source that is still busy was asked once more");
    // The last answer is older than the caller accepts, so it waits for the source.
    std::this_thread::sleep_for(30ms);
    ask(stale, 1ms, 20ms);
    std::this_thread::sleep_for(300ms);
    require(!stale.done.load(), "an answer older than the caller accepts was returned");
    release.store(3);
    waitFor([&] { return stale.done.load(); }, "the awaited answer was never returned");
    require(stale.answer && *stale.answer == 30, "the awaited answer is not the new one");
    // A sample asks early and takes the answer later; an answer that came meanwhile is not asked for again.
    release.store(4);
    value.ask();
    std::this_thread::sleep_for(50ms);
    const auto early = value.answer(10s, 1h);
    require(early && *early == 40 && reads.load() == 4, "an answer that came before it was taken was asked for again");
    // A source that fails leaves its last answer, and that one is too old for this caller: there is nothing to show.
    fail.store(true);
    release.store(5);
    std::this_thread::sleep_for(30ms);
    require(!value.fresh(10s, 20ms) && reads.load() == 5, "a failed source left the caller with an answer older than it accepts");
    const auto old = value.answer(10ms, 1h);
    require(old && *old == 40 && reads.load() == 5, "the last answer is lost after a failed read");
    // A source that fails at once is done before the caller starts to wait: the call still asks it only once.
    std::atomic<int> failures{};
    nks::Refreshed<int> failing([&]() -> int { ++failures; throw std::runtime_error("counters unavailable"); }, 0ms);
    constexpr int calls = 20000;
    for (int call = 0; call < calls; ++call) require(!failing.fresh(10s, 0ms), "a source that fails gave an answer");
    require(failures.load() == calls, "a source that failed at once was asked more than once by the same call");
    std::cout << "PASS fresh answers: a late source is waited for briefly, a silent one for as long as it takes, a failing one is asked once\n";
}

}

int main()
{
    using Class = nks::NetworkInterfaceClass;
    const struct {
        const char* name;
        nks::NetworkInterfaceTraits traits;
        Class expected;
    } cases[] = {
        {"connected Ethernet", {IF_TYPE_ETHERNET_CSMACD, TUNNEL_TYPE_NONE, true, true, false, L"Ethernet", L"Ethernet adapter"}, Class::physical},
        {"disconnected Wi-Fi", {IF_TYPE_IEEE80211, TUNNEL_TYPE_NONE, true, false, false, L"Wi-Fi", L"Wireless adapter"}, Class::physical},
        {"software switch", {IF_TYPE_ETHERNET_CSMACD, TUNNEL_TYPE_NONE, false, true, false, L"vEthernet", L"Hyper-V Virtual Ethernet Adapter"}, Class::auxiliary},
        {"loopback", {IF_TYPE_SOFTWARE_LOOPBACK, TUNNEL_TYPE_NONE, false, true, false, L"Loopback", L"Loopback"}, Class::auxiliary},
        {"Npcap loopback with hardware Ethernet flags", {IF_TYPE_ETHERNET_CSMACD, TUNNEL_TYPE_NONE, true, true, false, L"Npcap Loopback Adapter", L"Npcap Loopback Adapter"}, Class::auxiliary},
        {"renamed Npcap loopback driver", {IF_TYPE_ETHERNET_CSMACD, TUNNEL_TYPE_NONE, true, true, false, L"Capture", L"Npcap Loopback Adapter"}, Class::auxiliary},
        {"physical Ethernet with Npcap loopback alias", {IF_TYPE_ETHERNET_CSMACD, TUNNEL_TYPE_NONE, true, true, false, L"Npcap Loopback Adapter", L"Ethernet adapter"}, Class::physical},
        {"explicit RAS VPN before capture loopback hint", {IF_TYPE_ETHERNET_CSMACD, TUNNEL_TYPE_NONE, true, true, true, L"VPN", L"Npcap Loopback Adapter"}, Class::vpn},
        {"system Teredo before name hint", {IF_TYPE_TUNNEL, TUNNEL_TYPE_TEREDO, false, true, false, L"OpenVPN", L"Teredo Tunneling"}, Class::auxiliary},
        {"system ISATAP", {IF_TYPE_TUNNEL, TUNNEL_TYPE_ISATAP, false, true, false, L"ISATAP", L"ISATAP"}, Class::auxiliary},
        {"system 6to4", {IF_TYPE_TUNNEL, TUNNEL_TYPE_6TO4, false, true, false, L"6to4", L"6to4"}, Class::auxiliary},
        {"system IP-HTTPS", {IF_TYPE_TUNNEL, TUNNEL_TYPE_IPHTTPS, false, true, false, L"IP-HTTPS", L"IP-HTTPS"}, Class::auxiliary},
        {"connected RAS WAN VPN", {IF_TYPE_PPP, TUNNEL_TYPE_NONE, false, true, true, L"Work VPN", L"WAN Miniport (IKEv2)"}, Class::vpn},
        {"connected RAS unknown tunnel", {IF_TYPE_TUNNEL, TUNNEL_TYPE_OTHER, false, true, true, L"Work VPN", L"WAN Miniport"}, Class::vpn},
        {"connected PPP without RAS metadata", {IF_TYPE_PPP, TUNNEL_TYPE_NONE, false, true, false, L"PPP", L"WAN Miniport (IKEv2)"}, Class::pointToPoint},
        {"inactive WAN miniport", {IF_TYPE_PPP, TUNNEL_TYPE_NONE, false, false, false, L"WAN", L"WAN Miniport (IKEv2)"}, Class::auxiliary},
        {"WAN text is not a blacklist", {IF_TYPE_ETHERNET_CSMACD, TUNNEL_TYPE_NONE, true, true, false, L"WAN", L"WAN Ethernet"}, Class::physical},
        {"Wintun", {IF_TYPE_TUNNEL, TUNNEL_TYPE_OTHER, false, true, false, L"VPN", L"Wintun Userspace Tunnel"}, Class::vpn},
        {"TAP VPN", {IF_TYPE_ETHERNET_CSMACD, TUNNEL_TYPE_NONE, false, true, false, L"VPN", L"TAP-Windows Adapter V9"}, Class::vpn},
        {"disconnected WireGuard", {IF_TYPE_TUNNEL, TUNNEL_TYPE_OTHER, false, false, false, L"VPN", L"WireGuard Tunnel"}, Class::vpn},
        {"VPN alias case insensitive", {IF_TYPE_TUNNEL, TUNNEL_TYPE_OTHER, false, true, false, L"tailscale", L"Tunnel adapter"}, Class::vpn},
        {"Cisco AnyConnect software Ethernet", {IF_TYPE_ETHERNET_CSMACD, TUNNEL_TYPE_NONE, false, true, false, L"Ethernet", L"Cisco AnyConnect Secure Mobility Client Virtual Miniport Adapter"}, Class::vpn},
        {"Cisco Secure Client software Ethernet", {IF_TYPE_ETHERNET_CSMACD, TUNNEL_TYPE_NONE, false, true, false, L"Ethernet", L"Cisco Secure Client Virtual Miniport Adapter"}, Class::vpn},
        {"Fortinet SSL VPN software Ethernet", {IF_TYPE_ETHERNET_CSMACD, TUNNEL_TYPE_NONE, false, true, false, L"Ethernet", L"Fortinet SSL VPN Virtual Ethernet Adapter"}, Class::vpn},
        {"FortiClient software Ethernet", {IF_TYPE_ETHERNET_CSMACD, TUNNEL_TYPE_NONE, false, true, false, L"Ethernet", L"FortiClient Virtual Ethernet Adapter"}, Class::vpn},
        {"PANGP software Ethernet", {IF_TYPE_ETHERNET_CSMACD, TUNNEL_TYPE_NONE, false, true, false, L"Ethernet", L"PANGP Virtual Ethernet Adapter"}, Class::vpn},
        {"GlobalProtect software Ethernet", {IF_TYPE_ETHERNET_CSMACD, TUNNEL_TYPE_NONE, false, true, false, L"Ethernet", L"GlobalProtect Virtual Ethernet Adapter"}, Class::vpn},
        {"Docker software Ethernet", {IF_TYPE_ETHERNET_CSMACD, TUNNEL_TYPE_NONE, false, true, false, L"vEthernet (DockerNAT)", L"Hyper-V Virtual Ethernet Adapter"}, Class::auxiliary},
        {"Hyper-V default switch", {IF_TYPE_ETHERNET_CSMACD, TUNNEL_TYPE_NONE, false, true, false, L"vEthernet (Default Switch)", L"Hyper-V Virtual Ethernet Adapter #2"}, Class::auxiliary},
        {"unidentified software tunnel", {IF_TYPE_TUNNEL, TUNNEL_TYPE_OTHER, false, true, false, L"Tunnel", L"Tunnel adapter"}, Class::auxiliary},
    };
    try {
        for (const auto& test : cases) {
            if (nks::classifyNetworkInterface(test.traits) != test.expected) throw std::runtime_error(test.name);
            std::cout << "PASS network classification: " << test.name << '\n';
        }
        if (!nks::unicastAddressText(nullptr).ipv4.empty() || !nks::unicastAddressText(nullptr).ipv6.empty())
            throw std::runtime_error("an interface without addresses lists one");
        SOCKADDR_IN v4[3]{};
        SOCKADDR_IN6 v6[3]{};
        IP_ADAPTER_UNICAST_ADDRESS_LH chain[6]{};
        const IN_ADDR ipv4[] = {{{{192, 0, 2, 10}}}, {{{169, 254, 7, 7}}}, {{{198, 51, 100, 20}}}};
        const IN6_ADDR ipv6[] = {{{{0xfe, 0x80, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1}}},
            {{{0x20, 0x01, 0x0d, 0xb8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 5}}}, {{{0x20, 0x01, 0x0d, 0xb8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 6}}}};
        const IP_DAD_STATE states[] = {IpDadStatePreferred, IpDadStateTentative, IpDadStatePreferred};
        // Link-local first and a deprecated global address show the order and the in-use filter.
        const IP_DAD_STATE states6[] = {IpDadStatePreferred, IpDadStatePreferred, IpDadStateDeprecated};
        for (int i = 0; i < 3; ++i) {
            v4[i].sin_family = AF_INET; v4[i].sin_addr = ipv4[i];
            v6[i].sin6_family = AF_INET6; v6[i].sin6_addr = ipv6[i];
            chain[i * 2].DadState = states[i];
            chain[i * 2].Address = {reinterpret_cast<SOCKADDR*>(&v4[i]), sizeof(SOCKADDR_IN)};
            chain[i * 2 + 1].DadState = states6[i];
            chain[i * 2 + 1].Address = {reinterpret_cast<SOCKADDR*>(&v6[i]), sizeof(SOCKADDR_IN6)};
        }
        for (int i = 0; i < 5; ++i) chain[i].Next = &chain[i + 1];
        const auto text = nks::unicastAddressText(chain);
        if (text.ipv4 != L"192.0.2.10\n198.51.100.20") throw std::runtime_error("IPv4 addresses in use");
        if (text.ipv6 != L"2001:db8::5\nfe80::1") throw std::runtime_error("IPv6 link-local after global addresses");
        std::cout << "PASS network addresses: in-use filter and link-local order\n";
        interfaceCounters();
        refreshedAnswers();
        refreshPeriod();
        soonAnswers();
        joinedAnswers();
        freshAnswers();
        return 0;
    } catch (const std::exception& error) {
        std::cerr << "FAIL network classification: " << error.what() << '\n';
        return 1;
    }
}
