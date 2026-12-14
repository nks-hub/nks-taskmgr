using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace NksTaskMgr.WinUI;

internal enum ConnectionProtocol : byte { Tcp, Udp }
internal enum ConnectionFamilyFilter { All, Ipv4, Ipv6 }

/// <summary>
/// The quick filter, one choice at a time: every row, TCP sockets that listen, established TCP connections, every UDP
/// endpoint, or TCP connections that are being set up or are ending.
/// </summary>
internal enum ConnectionQuick { All, Listening, Established, Udp, Transitional }

/// <summary>
/// One row of the TCP or UDP tables of Windows with its owning process. A UDP endpoint has neither a remote end nor a state,
/// and a listening TCP socket has no remote end; those fields then carry no meaning and are never shown.
/// </summary>
internal readonly record struct ConnectionEntry(ConnectionProtocol Protocol, ProcessSockets.Address Local, ushort LocalPort,
    ProcessSockets.Address Remote, ushort RemotePort, int State, uint Pid)
{
    internal const int Listen = 2, Established = 5;
    internal bool Ipv6 => Local.Ipv6;
    internal bool HasRemote => Protocol == ConnectionProtocol.Tcp && State != Listen && (Remote.Value != 0 || RemotePort != 0);
}

/// <summary>
/// What tells a row from every other one across refreshes: both ends of the socket and its owner, never its state. Sockets of
/// one process on the same ends, such as a shared UDP port, differ by their order in the table.
/// </summary>
internal readonly record struct ConnectionKey(ConnectionProtocol Protocol, ProcessSockets.Address Local, ushort LocalPort,
    ProcessSockets.Address Remote, ushort RemotePort, uint Pid, int Ordinal);

/// <summary>The quick filter and the address family of the table; the default shows every row.</summary>
internal readonly record struct ConnectionFilter(ConnectionQuick Quick, ConnectionFamilyFilter Family)
{
    internal bool Includes(in ConnectionEntry entry) =>
        (Family == ConnectionFamilyFilter.All || (Family == ConnectionFamilyFilter.Ipv6) == entry.Ipv6)
        && Quick switch {
            ConnectionQuick.All => true,
            ConnectionQuick.Listening => entry.Protocol == ConnectionProtocol.Tcp && entry.State == ConnectionEntry.Listen,
            ConnectionQuick.Established => entry.Protocol == ConnectionProtocol.Tcp && entry.State == ConnectionEntry.Established,
            ConnectionQuick.Udp => entry.Protocol == ConnectionProtocol.Udp,
            _ => entry.Protocol == ConnectionProtocol.Tcp && entry.State is not (ConnectionEntry.Listen or ConnectionEntry.Established)
        };
}

/// <summary>Reading, searching, ordering and wording of the connection table; nothing here touches the window.</summary>
internal static class ConnectionTable
{
    internal const int ColumnCount = 8;
    private const int AfInet = 2, AfInet6 = 23;

    /// <summary>Every TCP connection and listener and every UDP endpoint over IPv4 and IPv6; null when a table cannot be read.</summary>
    internal static List<ConnectionEntry>? Read()
    {
        var rows = new List<ConnectionEntry>(512);
        return ProcessSockets.Table(true, AfInet, 24, row => rows.Add(Tcp4(row))) && ProcessSockets.Table(true, AfInet6, 56, row => rows.Add(Tcp6(row)))
            && ProcessSockets.Table(false, AfInet, 12, row => rows.Add(Udp4(row))) && ProcessSockets.Table(false, AfInet6, 28, row => rows.Add(Udp6(row))) ? rows : null;
    }

    // Row layouts of MIB_TCPROW_OWNER_PID, MIB_TCP6ROW_OWNER_PID, MIB_UDPROW_OWNER_PID and MIB_UDP6ROW_OWNER_PID. A port is the
    // first two bytes of its field in network byte order; the other two are not defined.
    internal static ConnectionEntry Tcp4(ReadOnlySpan<byte> row) => new(ConnectionProtocol.Tcp, ProcessSockets.Address.V4(row[4..8]), Port(row[8..]),
        ProcessSockets.Address.V4(row[12..16]), Port(row[16..]), (int)UInt(row), UInt(row[20..]));
    internal static ConnectionEntry Tcp6(ReadOnlySpan<byte> row) => new(ConnectionProtocol.Tcp, ProcessSockets.Address.V6(row[..16], UInt(row[16..])), Port(row[20..]),
        ProcessSockets.Address.V6(row[24..40], UInt(row[40..])), Port(row[44..]), (int)UInt(row[48..]), UInt(row[52..]));
    internal static ConnectionEntry Udp4(ReadOnlySpan<byte> row) => new(ConnectionProtocol.Udp, ProcessSockets.Address.V4(row[..4]), Port(row[4..]),
        new(0, 0, false), 0, 0, UInt(row[8..]));
    internal static ConnectionEntry Udp6(ReadOnlySpan<byte> row) => new(ConnectionProtocol.Udp, ProcessSockets.Address.V6(row[..16], UInt(row[16..])), Port(row[20..]),
        new(0, 0, true), 0, 0, UInt(row[24..]));

    private static ushort Port(ReadOnlySpan<byte> field) => BinaryPrimitives.ReadUInt16BigEndian(field);
    private static uint UInt(ReadOnlySpan<byte> field) => BinaryPrimitives.ReadUInt32LittleEndian(field);

    /// <summary>The key of every row, in table order.</summary>
    internal static ConnectionKey[] Keys(IReadOnlyList<ConnectionEntry> entries)
    {
        var keys = new ConnectionKey[entries.Count];
        var seen = new Dictionary<ConnectionKey, int>(entries.Count);
        for (int i = 0; i < keys.Length; ++i) {
            var entry = entries[i];
            // A row without a remote end keeps none in its key, whatever the unused fields of the table hold.
            var key = new ConnectionKey(entry.Protocol, entry.Local, entry.LocalPort, entry.HasRemote ? entry.Remote : new(0, 0, entry.Ipv6),
                entry.HasRemote ? entry.RemotePort : (ushort)0, entry.Pid, 0);
            int ordinal = seen.GetValueOrDefault(key);
            seen[key] = ordinal + 1;
            keys[i] = key with { Ordinal = ordinal };
        }
        return keys;
    }

    /// <summary>The number a text of ASCII digits stands for, null for any other text; a number no port or PID can reach matches nothing.</summary>
    internal static ulong? Number(string text)
    {
        if (text.Length == 0) return null;
        ulong value = 0;
        foreach (char digit in text) {
            if (!char.IsAsciiDigit(digit)) return null;
            if (value <= uint.MaxValue) value = value * 10 + (ulong)(digit - '0');
        }
        return value;
    }

    /// <summary>
    /// The search of the table. A text of digits only is a number: it matches a port or the PID exactly, so 8080 finds neither
    /// port 18080 nor an address with those digits. Any other text is looked for in the process text, the services and both addresses.
    /// </summary>
    internal static bool Matches(string query, in ConnectionEntry entry, string process, string services, string local, string remote)
    {
        query = query.Trim();
        if (query.Length == 0) return true;
        if (Number(query) is { } number) return number == entry.LocalPort || entry.HasRemote && number == entry.RemotePort || number == entry.Pid;
        return process.Contains(query, StringComparison.OrdinalIgnoreCase) || services.Contains(query, StringComparison.OrdinalIgnoreCase)
            || local.Contains(query, StringComparison.OrdinalIgnoreCase) || remote.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>No part of a cell is marked.</summary>
    internal static readonly int[] NoRanges = [];

    /// <summary>
    /// Start and end offsets of every occurrence of the search text in a cell, ignoring case; none for an empty text and for a text
    /// of digits, which the search reads as a port or PID and never looks for inside a name or an address.
    /// </summary>
    internal static int[] TextRanges(string query, string text)
    {
        query = query.Trim();
        if (query.Length == 0 || text.Length == 0 || Number(query) is not null) return NoRanges;
        List<int>? found = null;
        for (int at = text.IndexOf(query, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(query, at + query.Length, StringComparison.OrdinalIgnoreCase)) {
            found ??= [];
            found.Add(at); found.Add(at + query.Length);
        }
        return found is null ? NoRanges : [.. found];
    }

    /// <summary>The whole cell when the search text is the number it shows, which is when the search finds that port or PID; none otherwise.</summary>
    internal static int[] NumberRanges(string query, string text, ulong value, bool applies) =>
        applies && text.Length > 0 && Number(query.Trim()) is { } number && number == value ? [0, text.Length] : NoRanges;

    /// <summary>Order of two addresses by their numbers, part by part: IPv4 before IPv6, then the address, then the zone.</summary>
    internal static int Compare(ProcessSockets.Address a, ProcessSockets.Address b) =>
        a.Ipv6 != b.Ipv6 ? a.Ipv6 ? 1 : -1 : a.Value != b.Value ? a.Value.CompareTo(b.Value) : a.Zone.CompareTo(b.Zone);

    /// <summary>
    /// Ascending order of two rows by a column other than the process (1 PID, 2 protocol, 3 and 4 the local end, 5 and 6 the
    /// remote end, 7 state); rows without a remote end or a state come first.
    /// </summary>
    internal static int Compare(in ConnectionEntry a, in ConnectionEntry b, int column) => column switch {
        1 => a.Pid.CompareTo(b.Pid),
        2 => a.Protocol != b.Protocol ? ((int)a.Protocol).CompareTo((int)b.Protocol) : a.Ipv6.CompareTo(b.Ipv6),
        3 => Compare(a.Local, b.Local),
        4 => a.LocalPort.CompareTo(b.LocalPort),
        5 => a.HasRemote != b.HasRemote ? a.HasRemote.CompareTo(b.HasRemote) : a.HasRemote ? Compare(a.Remote, b.Remote) : 0,
        6 => a.HasRemote != b.HasRemote ? a.HasRemote.CompareTo(b.HasRemote) : a.HasRemote ? a.RemotePort.CompareTo(b.RemotePort) : 0,
        7 => StateOrder(a).CompareTo(StateOrder(b)),
        _ => 0
    };

    private static int StateOrder(in ConnectionEntry entry) => entry.Protocol == ConnectionProtocol.Udp ? 0 : entry.State;

    /// <summary>The fixed order that settles ties, so equal rows never trade places between two refreshes.</summary>
    internal static int Compare(in ConnectionKey a, in ConnectionKey b)
    {
        int order = ((int)a.Protocol).CompareTo((int)b.Protocol);
        if (order == 0) order = Compare(a.Local, b.Local);
        if (order == 0) order = a.LocalPort.CompareTo(b.LocalPort);
        if (order == 0) order = Compare(a.Remote, b.Remote);
        if (order == 0) order = a.RemotePort.CompareTo(b.RemotePort);
        if (order == 0) order = a.Pid.CompareTo(b.Pid);
        return order != 0 ? order : a.Ordinal.CompareTo(b.Ordinal);
    }

    /// <summary>
    /// Dotted IPv4, or IPv6 in the short form of RFC 5952: lower case, the longest run of zero groups as "::", an IPv4-mapped
    /// address with its dotted tail and the zone of a link-local address after "%".
    /// </summary>
    internal static string AddressText(ProcessSockets.Address address)
    {
        static string Dotted(uint value) => string.Create(CultureInfo.InvariantCulture, $"{value >> 24}.{(value >> 16) & 255}.{(value >> 8) & 255}.{value & 255}");
        if (!address.Ipv6) return Dotted((uint)address.Value);
        Span<ushort> groups = stackalloc ushort[8];
        for (int i = 0; i < 8; ++i) groups[i] = (ushort)(address.Value >> (112 - 16 * i));
        bool mapped = address.Value >> 32 == 0xffff;
        int count = mapped ? 6 : 8, runStart = -1, runLength = 1;
        for (int i = 0; i < count;) {
            if (groups[i] != 0) { ++i; continue; }
            int start = i;
            while (i < count && groups[i] == 0) ++i;
            if (i - start > runLength) { runStart = start; runLength = i - start; }
        }
        var text = new StringBuilder(48);
        for (int i = 0; i < count; ++i) {
            if (i == runStart) { text.Append("::"); i += runLength - 1; continue; }
            if (text.Length > 0 && text[^1] != ':') text.Append(':');
            text.Append(groups[i].ToString("x", CultureInfo.InvariantCulture));
        }
        if (mapped) {
            if (text[^1] != ':') text.Append(':');
            text.Append(Dotted((uint)address.Value));
        }
        if (address.Zone != 0) text.Append('%').Append(address.Zone.ToString(CultureInfo.InvariantCulture));
        return text.ToString();
    }

    internal static string ProtocolText(ConnectionProtocol protocol, bool ipv6) => (protocol == ConnectionProtocol.Tcp ? "TCP" : "UDP") + (ipv6 ? "v6" : "");

    internal static string PortText(ushort port) => port.ToString(CultureInfo.InvariantCulture);

    /// <summary>The state of a TCP row; the two everyday ones in words, the rest by the name the TCP standard and netstat use. Empty for UDP.</summary>
    internal static string StateText(in ConnectionEntry entry) => entry.Protocol == ConnectionProtocol.Udp ? "" : entry.State switch {
        ConnectionEntry.Listen => Loc.T("Naslouchá"), ConnectionEntry.Established => Loc.T("Připojeno"),
        1 => "CLOSED", 3 => "SYN_SENT", 4 => "SYN_RCVD", 6 => "FIN_WAIT1", 7 => "FIN_WAIT2", 8 => "CLOSE_WAIT", 9 => "CLOSING", 10 => "LAST_ACK",
        11 => "TIME_WAIT", 12 => "DELETE_TCB", _ => Loc.F("Neznámý stav {0}", entry.State)
    };

    /// <summary>Why Windows cannot close the row on request; null for an established TCP connection over IPv4.</summary>
    internal static string? CloseObstacle(in ConnectionEntry entry) =>
        entry.Protocol == ConnectionProtocol.Udp ? Loc.T("UDP nemá spojení, které by šlo zavřít.")
        : entry.Ipv6 ? Loc.T("Windows umí na žádost zavřít jen spojení TCP přes IPv4.")
        : entry.State != ConnectionEntry.Established ? Loc.T("Zavřít lze jen navázané spojení.") : null;

    /// <summary>
    /// True for an owner whose session is known and is not the one of this application: a service, or a process of another
    /// signed-in user. The elevated actions refuse both, so closing is not offered for them.
    /// </summary>
    internal static bool ForeignSession(bool known, uint session, uint own) => known && session != own;

    /// <summary>Session value of the filters and the sort: quick filter, address family, column and 1 for descending.</summary>
    internal static string SessionText(ConnectionFilter filter, int column, bool descending) =>
        FormattableString.Invariant($"{(int)filter.Quick},{(int)filter.Family},{column},{(descending ? 1 : 0)}");

    /// <summary>
    /// Reads the session value; anything but four numbers in their ranges, or the five of the earlier protocol, family and state
    /// filters, gives every row ordered by process.
    /// </summary>
    internal static (ConnectionFilter Filter, int Column, bool Descending) Restore(string? text) => SessionState.Numbers(text) switch {
        [int quick and >= 0 and <= (int)ConnectionQuick.Transitional, int family and >= 0 and <= 2, int column and >= 0 and < ColumnCount, int reverse and (0 or 1)]
            => (new((ConnectionQuick)quick, (ConnectionFamilyFilter)family), column, reverse == 1),
        [int protocol and >= 0 and <= 2, int family and >= 0 and <= 2, int state and >= 0 and <= 3, int column and >= 0 and < ColumnCount, int reverse and (0 or 1)]
            => (new(FromEarlier(protocol, state), (ConnectionFamilyFilter)family), column, reverse == 1),
        _ => default
    };

    /// <summary>
    /// Maps the protocol (0 all, 1 TCP, 2 UDP) and state (0 all, 1 listening, 2 connected, 3 other) of the earlier two filters to the
    /// quick filter. A listening state used to cover UDP endpoints too and now means TCP sockets only; TCP alone has no quick filter.
    /// </summary>
    private static ConnectionQuick FromEarlier(int protocol, int state) => protocol == 2 ? ConnectionQuick.Udp
        : state switch { 1 => ConnectionQuick.Listening, 2 => ConnectionQuick.Established, 3 => ConnectionQuick.Transitional, _ => ConnectionQuick.All };

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static ProcessSockets.Address V4(byte a, byte b, byte c, byte d) => ProcessSockets.Address.V4([a, b, c, d]);
        static ProcessSockets.Address V6(uint zone, params ushort[] groups)
        {
            var bytes = new byte[16];
            for (int i = 0; i < groups.Length; ++i) BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i * 2), groups[i]);
            return ProcessSockets.Address.V6(bytes, zone);
        }
        // Documentation addresses only: 192.0.2.0/24, 198.51.100.0/24, 203.0.113.0/24 and 2001:db8::/32.
        var local = V4(192, 0, 2, 10); var remote = V4(198, 51, 100, 7);
        var connected = new ConnectionEntry(ConnectionProtocol.Tcp, local, 50000, remote, 8080, ConnectionEntry.Established, 4242);
        var listener = new ConnectionEntry(ConnectionProtocol.Tcp, V4(0, 0, 0, 0), 8080, V4(0, 0, 0, 0), 0, ConnectionEntry.Listen, 4242);
        var udp = new ConnectionEntry(ConnectionProtocol.Udp, V6(0, 0, 0, 0, 0, 0, 0, 0, 0), 5353, new(0, 0, true), 0, 0, 77);
        bool Found(string query, ConnectionEntry entry, string process = "example.exe", string services = "") =>
            Matches(query, entry, process, services, AddressText(entry.Local), entry.HasRemote ? AddressText(entry.Remote) : "");

        Require(Number("8080") == 8080 && Number("0") == 0 && Number("") is null && Number("80a") is null && Number("8 0") is null && Number("-1") is null
            && Number("٣") is null && Number("99999999999999999999") > uint.MaxValue, "A text of digits was not read as a number, or another text was.");
        Require(Found("8080", connected) && Found("50000", connected) && Found(" 8080 ", listener) && Found("5353", udp)
            && !Found("8080", connected with { RemotePort = 18080 }) && !Found("808", connected) && !Found("80800", connected)
            && !Found("8080", listener with { LocalPort = 18080 }), "A number did not match a port exactly.");
        Require(!Found("8080", listener with { LocalPort = 443, RemotePort = 8080 }) && !Found("0", listener) && !Found("0", udp),
            "A number matched the unused remote port of a listener or of a UDP endpoint.");
        Require(Found("4242", connected) && !Found("424", connected) && !Found("42420", connected) && Found("77", udp), "A number did not match the PID exactly.");
        Require(!Found("192", connected) && !Found("10", connected) && !Found("7", connected) && !Found("51", connected, "tool51.exe"),
            "A number matched digits inside an address or a name.");
        Require(Found("192.0.2", connected) && Found("198.51.100.7", connected) && Found("EXAMPLE", connected) && Found("dns", udp, "svchost.exe", "Dnscache")
            && Found("", connected) && Found("  ", udp) && !Found("203.0.113", connected) && !Found("198.51", listener) && !Found("other", connected),
            "A text was not looked for in the process, the services and both addresses.");
        Require(Found("::", udp) && !Found("::", connected) && Found("2001:DB8", udp with { Local = V6(0, 0x2001, 0xdb8, 0, 0, 0, 0, 0, 1) }),
            "An IPv6 address was not found by its text.");

        ConnectionFilter all = default;
        Require(all.Includes(connected) && all.Includes(listener) && all.Includes(udp), "The default filter hides a row.");
        var closing = connected with { State = 8 }; var waiting = connected with { State = 11 };
        var listening = all with { Quick = ConnectionQuick.Listening }; var established = all with { Quick = ConnectionQuick.Established };
        var datagram = all with { Quick = ConnectionQuick.Udp }; var rest = all with { Quick = ConnectionQuick.Transitional };
        Require(listening.Includes(listener) && !listening.Includes(udp) && !listening.Includes(connected) && !listening.Includes(closing),
            "Listening did not mean TCP sockets that listen.");
        Require(established.Includes(connected) && !established.Includes(listener) && !established.Includes(udp) && !established.Includes(closing),
            "Connected did not mean established TCP connections.");
        Require(datagram.Includes(udp) && !datagram.Includes(connected) && !datagram.Includes(listener) && !datagram.Includes(connected with { State = ConnectionEntry.Listen }),
            "UDP did not mean every UDP endpoint.");
        Require(rest.Includes(closing) && rest.Includes(waiting) && !rest.Includes(connected) && !rest.Includes(listener) && !rest.Includes(udp),
            "The connections being set up or ended were not told from the rest.");
        var v4 = all with { Family = ConnectionFamilyFilter.Ipv4 }; var v6 = all with { Family = ConnectionFamilyFilter.Ipv6 };
        Require(v4.Includes(connected) && !v4.Includes(udp) && v6.Includes(udp) && !v6.Includes(listener), "The address family filter let the other family through.");
        Require(new ConnectionFilter(ConnectionQuick.Established, ConnectionFamilyFilter.Ipv4).Includes(connected)
            && !new ConnectionFilter(ConnectionQuick.Established, ConnectionFamilyFilter.Ipv6).Includes(connected)
            && !new ConnectionFilter(ConnectionQuick.Udp, ConnectionFamilyFilter.Ipv4).Includes(udp) && new ConnectionFilter(ConnectionQuick.Udp, ConnectionFamilyFilter.Ipv6).Includes(udp),
            "The quick filter and the address family were not combined.");

        Require(Compare(V4(198, 51, 100, 2), V4(198, 51, 100, 10)) < 0 && Compare(V4(192, 0, 2, 200), V4(198, 51, 100, 1)) < 0
            && Compare(V4(203, 0, 113, 9), V4(203, 0, 113, 9)) == 0 && Compare(V4(9, 0, 0, 0), V4(10, 0, 0, 0)) < 0,
            "IPv4 addresses were ordered as text, not by the number of each part.");
        Require(Compare(V4(203, 0, 113, 255), V6(0, 0x2001, 0xdb8, 0, 0, 0, 0, 0, 1)) < 0 && Compare(V6(0, 0, 0, 0, 0, 0, 0, 0, 1), V4(255, 255, 255, 255)) > 0,
            "An IPv6 address came before an IPv4 one.");
        Require(Compare(V6(0, 0x2001, 0xdb8, 0, 0, 0, 0, 0, 0x9), V6(0, 0x2001, 0xdb8, 0, 0, 0, 0, 0, 0x10)) < 0
            && Compare(V6(0, 0x2001, 0xdb8, 0, 0, 0, 0, 0, 0xa), V6(0, 0x2001, 0xdb8, 0, 0, 0, 0, 0, 0x10)) < 0
            && Compare(V6(4, 0xfe80, 0, 0, 0, 0, 0, 0, 1), V6(12, 0xfe80, 0, 0, 0, 0, 0, 0, 1)) < 0,
            "IPv6 addresses were ordered as text, or two zones of one link-local address were not told apart.");
        Require(Compare(connected, connected with { Local = V4(192, 0, 2, 9) }, 3) > 0 && Compare(connected, connected with { LocalPort = 9 }, 4) > 0
            && Compare(connected with { RemotePort = 443 }, connected, 6) < 0 && Compare(listener, connected, 5) < 0 && Compare(udp, connected, 6) < 0
            && Compare(listener with { RemotePort = 9 }, listener, 6) == 0 && Compare(udp, listener, 7) < 0 && Compare(listener, connected, 7) < 0
            && Compare(connected, udp, 2) < 0 && Compare(connected, connected with { Local = V6(0, 0, 0, 0, 0, 0, 0, 0, 1) }, 2) < 0
            && Compare(connected with { Pid = 9 }, connected with { Pid = 10 }, 1) < 0 && Compare(connected, udp, 0) == 0,
            "Rows were not ordered by the numbers of a column, or a row without a remote end or a state did not come first.");

        ConnectionEntry[] table = [listener, connected, udp, udp, connected with { State = 8 }];
        var keys = Keys(table);
        Require(keys[2] != keys[3] && keys[2] == keys[3] with { Ordinal = 0 } && keys[3].Ordinal == 1 && keys[1].Ordinal == 0 && keys[4].Ordinal == 1
            && keys[1] == keys[4] with { Ordinal = 0 }, "Two sockets on the same ends share a key, or a changed state made another key.");
        var later = Keys([udp, connected with { State = 11 }, listener with { RemotePort = 4660 }, udp]);
        Require(later[0] == keys[2] && later[3] == keys[3] && later[1] == keys[1] && later[2] == keys[0],
            "A row lost its key when the table was reordered, its state changed or the unused remote port of a listener changed.");
        Require(Keys([connected with { Pid = 4243 }])[0] != keys[1] && Keys([connected with { RemotePort = 8081 }])[0] != keys[1]
            && Keys([connected with { Local = V4(192, 0, 2, 11) }])[0] != keys[1] && Keys([]).Length == 0,
            "Rows of another owner or another end share a key.");
        Require(Compare(keys[2], keys[3]) < 0 && Compare(keys[1], keys[0]) > 0 && Compare(keys[0], keys[0]) == 0 && Compare(keys[1], keys[2]) < 0,
            "The order that settles ties is not total.");

        Require(AddressText(V4(192, 0, 2, 10)) == "192.0.2.10" && AddressText(V4(0, 0, 0, 0)) == "0.0.0.0" && AddressText(V4(255, 255, 255, 255)) == "255.255.255.255",
            "An IPv4 address was not written in dotted form.");
        Require(AddressText(V6(0, 0, 0, 0, 0, 0, 0, 0, 0)) == "::" && AddressText(V6(0, 0, 0, 0, 0, 0, 0, 0, 1)) == "::1"
            && AddressText(V6(0, 0x2001, 0xdb8, 0, 0, 0, 0, 0, 1)) == "2001:db8::1" && AddressText(V6(0, 0x2001, 0xdb8, 0, 0, 0, 0, 0, 0)) == "2001:db8::"
            && AddressText(V6(0, 0x2001, 0xdb8, 0, 1, 1, 1, 1, 1)) == "2001:db8:0:1:1:1:1:1" && AddressText(V6(0, 0x2001, 0, 0, 1, 0, 0, 0, 1)) == "2001:0:0:1::1"
            && AddressText(V6(0, 0x2001, 0xdb8, 0, 0, 1, 0, 0, 1)) == "2001:db8::1:0:0:1" && AddressText(V6(0, 0x2001, 0xdb8, 0xabcd, 0xf, 0xa0, 0x100, 0x1000, 0xffff)) == "2001:db8:abcd:f:a0:100:1000:ffff",
            "An IPv6 address was not shortened as RFC 5952 says.");
        Require(AddressText(V6(12, 0xfe80, 0, 0, 0, 0, 0, 0, 1)) == "fe80::1%12" && AddressText(V6(12, 0x2001, 0xdb8, 0, 0, 0, 0, 0, 1)) == "2001:db8::1"
            && AddressText(V6(0, 0xfe80, 0, 0, 0, 0x1234, 0, 0, 1)) == "fe80::1234:0:0:1" && AddressText(V6(0, 0, 0, 0, 0, 0, 0xffff, 0xc000, 0x0201)) == "::ffff:192.0.2.1",
            "The zone of a link-local address or the dotted tail of an IPv4-mapped address was not written.");

        // Rows as the tables of Windows hold them; ports and addresses are in network byte order, the rest is little endian.
        byte[] tcp4 = [5, 0, 0, 0, 192, 0, 2, 10, 0xc3, 0x50, 0xee, 0xee, 198, 51, 100, 7, 0x1f, 0x90, 0xee, 0xee, 0x92, 0x10, 0, 0];
        Require(Tcp4(tcp4) == connected && Tcp4(tcp4).HasRemote, "A TCP row over IPv4 was not read.");
        var tcp6 = new byte[56];
        tcp6[0] = 0xfe; tcp6[1] = 0x80; tcp6[15] = 1; tcp6[16] = 12; tcp6[20] = 0x01; tcp6[21] = 0xbb;
        tcp6[24] = 0x20; tcp6[25] = 0x01; tcp6[26] = 0x0d; tcp6[27] = 0xb8; tcp6[39] = 2; tcp6[40] = 7; tcp6[44] = 0xc3; tcp6[45] = 0x50; tcp6[48] = 5; tcp6[52] = 9;
        Require(Tcp6(tcp6) == new ConnectionEntry(ConnectionProtocol.Tcp, V6(12, 0xfe80, 0, 0, 0, 0, 0, 0, 1), 443, V6(0, 0x2001, 0xdb8, 0, 0, 0, 0, 0, 2), 50000, 5, 9),
            "A TCP row over IPv6 was not read, or a global address kept a zone.");
        byte[] udp4 = [203, 0, 113, 5, 0x14, 0xe9, 0, 0, 0x4d, 0, 0, 0];
        Require(Udp4(udp4) == new ConnectionEntry(ConnectionProtocol.Udp, V4(203, 0, 113, 5), 5353, V4(0, 0, 0, 0), 0, 0, 77) && !Udp4(udp4).HasRemote, "A UDP row over IPv4 was not read.");
        var udp6 = new byte[28]; udp6[20] = 0x14; udp6[21] = 0xe9; udp6[24] = 0x4d;
        Require(Udp6(udp6) == udp && !udp.HasRemote && udp.Ipv6, "A UDP row over IPv6 was not read.");

        Require(StateText(udp) == "" && StateText(listener) == Loc.T("Naslouchá") && StateText(connected) == Loc.T("Připojeno")
            && StateText(connected with { State = 8 }) == "CLOSE_WAIT" && StateText(connected with { State = 11 }) == "TIME_WAIT"
            && StateText(connected with { State = 99 }).Contains("99", StringComparison.Ordinal), "A state was not named, or a UDP endpoint got one.");
        Require(ProtocolText(ConnectionProtocol.Tcp, false) == "TCP" && ProtocolText(ConnectionProtocol.Udp, true) == "UDPv6" && PortText(8080) == "8080",
            "A protocol or a port was not written.");
        Require(CloseObstacle(connected) is null && CloseObstacle(udp) is { Length: > 0 } noConnection && CloseObstacle(listener) is { Length: > 0 } notConnected
            && CloseObstacle(Tcp6(tcp6)) is { Length: > 0 } notIpv4 && noConnection != notIpv4 && notIpv4 != notConnected
            && CloseObstacle(connected with { State = 8 }) == notConnected, "Closing was offered for a row Windows cannot close, or without the reason.");
        Require(ForeignSession(true, 0, 1) && ForeignSession(true, 2, 1) && !ForeignSession(true, 1, 1) && !ForeignSession(false, 0, 1) && !ForeignSession(true, 0, 0),
            "The owner of a connection was not told from a service or from a process of another session, or an unknown session counted as one.");

        var saved = new ConnectionFilter(ConnectionQuick.Transitional, ConnectionFamilyFilter.Ipv6);
        Require(SessionText(saved, 6, true) == "4,2,6,1" && Restore("4,2,6,1") == (saved, 6, true) && Restore(SessionText(default, 0, false)) == default
            && Restore(null) == default && Restore("") == default && Restore("5,0,0,0") == default && Restore("0,3,0,0") == default
            && Restore("0,0,8,0") == default && Restore("0,0,0,2") == default && Restore("1,1,1") == default && Restore("x,0,0,0") == default
            && Restore("-1,0,0,0") == default && Restore("0,0,0,0,0,0") == default, "The filters and the sort did not survive the session, or a damaged value was applied.");
        // The five numbers of the earlier protocol, family and state filters: protocol, family, state, column, direction.
        Require(Restore("0,0,0,0,0") == default && Restore("0,2,1,6,1") == (new ConnectionFilter(ConnectionQuick.Listening, ConnectionFamilyFilter.Ipv6), 6, true)
            && Restore("1,0,2,3,0") == (new ConnectionFilter(ConnectionQuick.Established, ConnectionFamilyFilter.All), 3, false)
            && Restore("0,1,3,7,0") == (new ConnectionFilter(ConnectionQuick.Transitional, ConnectionFamilyFilter.Ipv4), 7, false)
            && Restore("2,0,0,0,0").Filter.Quick == ConnectionQuick.Udp && Restore("2,0,1,0,0").Filter.Quick == ConnectionQuick.Udp && Restore("1,0,0,0,0").Filter.Quick == ConnectionQuick.All
            && Restore("3,0,0,0,0") == default && Restore("0,0,4,0,0") == default && Restore("0,0,0,8,0") == default && Restore("0,0,0,0,2") == default,
            "A session value of the earlier filters was not mapped to the quick filter, or a damaged one was applied.");

        Require(TextRanges("exa", "example.exe").SequenceEqual([0, 3]) && TextRanges("EXE", "example.exe").SequenceEqual([8, 11]) && TextRanges("e", "example.exe").SequenceEqual([0, 1, 6, 7, 8, 9, 10, 11])
            && TextRanges("  ple ", "example.exe").SequenceEqual([4, 7]) && TextRanges("aa", "aaaa").SequenceEqual([0, 2, 2, 4])
            && TextRanges("192.0.2", "192.0.2.10").SequenceEqual([0, 7]) && TextRanges("2001:DB8", "2001:db8::1").SequenceEqual([0, 8])
            && ReferenceEquals(TextRanges("zz", "example.exe"), NoRanges) && ReferenceEquals(TextRanges("", "example.exe"), NoRanges) && ReferenceEquals(TextRanges("ex", ""), NoRanges),
            "The parts of a cell that a text matches were not found, or another text was marked.");
        Require(ReferenceEquals(TextRanges("80", "svchost80.exe"), NoRanges) && ReferenceEquals(TextRanges("2", "192.0.2.10"), NoRanges),
            "A text of digits was looked for inside a name or an address, which the search never does.");
        Require(NumberRanges("8080", "8080", 8080, true).SequenceEqual([0, 4]) && NumberRanges(" 8080 ", "8080", 8080, true).SequenceEqual([0, 4])
            && NumberRanges("08080", "8080", 8080, true).SequenceEqual([0, 4]) && ReferenceEquals(NumberRanges("808", "8080", 8080, true), NoRanges)
            && ReferenceEquals(NumberRanges("80800", "18080", 18080, true), NoRanges) && ReferenceEquals(NumberRanges("8080", "18080", 18080, true), NoRanges)
            && ReferenceEquals(NumberRanges("8080", "—", 0, false), NoRanges) && ReferenceEquals(NumberRanges("exe", "8080", 8080, true), NoRanges)
            && ReferenceEquals(NumberRanges("", "8080", 8080, true), NoRanges), "A port or a PID was marked for something but the number it shows.");
        App.Trace("Connection table passed: number search, filters, address order, row keys, address texts, table rows, states and session value");
    }
}
