using System.ComponentModel;
using System.Globalization;

namespace NksTaskMgr.WinUI;

/// <summary>How sizes are counted: 1024 per step (KiB, MiB, GiB) or 1000 per step (KB, MB, GB).</summary>
public enum SizeUnits { Binary, Decimal }

/// <summary>How network speed is written: in bits per second (Mb/s) or in bytes per second (MiB/s or MB/s, as the sizes are counted).</summary>
public enum NetworkUnits { Bits, Bytes }

/// <summary>
/// The units the application writes sizes and network speeds in. Every text of a size or a speed is made here, so a change of the choice
/// reaches every view, and the CSV export, at once. The defaults are the units the application always used: binary sizes and megabits.
/// </summary>
public static partial class Display
{
    /// <summary>Session values of the two choices.</summary>
    internal const string SizeSessionKey = "sizeunits", NetworkSessionKey = "netunits";

    internal static SizeUnits Sizes { get; private set; }
    internal static NetworkUnits Network { get; private set; }
    /// <summary>Counts the changes of the choice, for a cache of texts that has to notice one.</summary>
    internal static int UnitsVersion { get; private set; }

    /// <summary>Raised on the calling thread, which must be the UI thread, after a choice changed.</summary>
    internal static event Action? UnitsChanged;

    /// <summary>Takes the choice over and, with <paramref name="announce"/>, raises <see cref="UnitsChanged"/>; false when nothing changed.</summary>
    internal static bool SetUnits(SizeUnits sizes, NetworkUnits network, bool announce = true)
    {
        if (Sizes == sizes && Network == network) return false;
        Sizes = sizes; Network = network; ++UnitsVersion;
        if (announce) UnitsChanged?.Invoke();
        return true;
    }

    private static bool Binary => Sizes == SizeUnits.Binary;
    /// <summary>Bytes in a kilo-, mega-, giga- and terabyte of the chosen counting.</summary>
    internal static double Kilo => Binary ? 1024d : 1000d;
    internal static double Mega => Binary ? 1048576d : 1e6;
    internal static double Giga => Binary ? 1073741824d : 1e9;
    internal static double Tera => Binary ? 1099511627776d : 1e12;
    internal static string KiloUnit => Binary ? " KiB" : " KB";
    internal static string MegaUnit => Binary ? " MiB" : " MB";
    internal static string GigaUnit => Binary ? " GiB" : " GB";
    internal static string TeraUnit => Binary ? " TiB" : " TB";
    internal static string MegaRateUnit => Binary ? " MiB/s" : " MB/s";

    /// <summary>Unit and divisor of a network speed given in bytes per second, as the process tables write it.</summary>
    internal static (string Unit, double Divisor) ProcessNetworkUnit => Network == NetworkUnits.Bits ? (" Mb/s", 125000d) : (MegaRateUnit, Mega);

    /// <summary>Unit and divisor of a network speed given in bits per second, as the resources write it; <paramref name="bitUnit"/> is the unit of the bit form.</summary>
    internal static (string Unit, double Divisor) ResourceNetworkUnit(string bitUnit) => Network == NetworkUnits.Bits ? (bitUnit, 1e6) : (MegaRateUnit, 8 * Mega);

    /// <summary>A size in bytes as megabytes, with <paramref name="digits"/> decimals.</summary>
    internal static string Megabytes(double bytes, int digits = 1) => Number(bytes / Mega, MegaUnit, digits);

    /// <summary>A rate in bytes per second as megabytes per second.</summary>
    internal static string MegabytesPerSecond(double bytesPerSecond, int digits = 1) => Number(bytesPerSecond / Mega, MegaRateUnit, digits);

    /// <summary>A network speed given in bytes per second.</summary>
    internal static string NetworkFromBytes(double bytesPerSecond, int digits = 1) { var (unit, divisor) = ProcessNetworkUnit; return Number(bytesPerSecond / divisor, unit, digits); }

    /// <summary>A network speed given in bits per second; <paramref name="bitUnit"/> names the unit of the bit form.</summary>
    internal static string NetworkFromBits(double bitsPerSecond, string bitUnit, int digits = 1) { var (unit, divisor) = ResourceNetworkUnit(bitUnit); return Number(bitsPerSecond / divisor, unit, digits); }

    /// <summary>
    /// A value of a chart axis or readout in its unit, moved to the prefix that the largest value <paramref name="scale"/> calls for.
    /// A speed in bits is written in bytes while the network is shown in bytes.
    /// </summary>
    internal static string ChartValue(double value, ChartUnit unit, double scale)
    {
        if (unit == ChartUnit.Percent) return Number(value, " %", value % 1 == 0 ? 0 : 1);
        if (unit == ChartUnit.Watts) return Number(value, " W", value % 1 == 0 ? 0 : 1);
        if (unit == ChartUnit.BitsPerSecond && Network == NetworkUnits.Bytes) { value /= 8; scale /= 8; unit = ChartUnit.BytesPerSecond; }
        double divisor = unit is ChartUnit.Bytes or ChartUnit.BytesPerSecond ? Kilo : 1000;
        string[] suffixes = unit == ChartUnit.Bytes ? [" B", KiloUnit, MegaUnit, GigaUnit, TeraUnit]
            : unit == ChartUnit.BytesPerSecond ? [" B/s", KiloUnit + "/s", MegaRateUnit, GigaUnit + "/s", TeraUnit + "/s"] : [" bit/s", " kbit/s", " Mbit/s", " Gbit/s", " Tbit/s"];
        int index = 0;
        while (scale >= divisor && index < suffixes.Length - 1) { scale /= divisor; value /= divisor; ++index; }
        return Number(value, suffixes[index]);
    }

    /// <summary>Session value of the size choice: "binary" or "decimal".</summary>
    internal static string SizeText(SizeUnits value) => value == SizeUnits.Decimal ? "decimal" : "binary";
    internal static SizeUnits ParseSizes(string? text) => text == "decimal" ? SizeUnits.Decimal : SizeUnits.Binary;
    /// <summary>Session value of the network choice: "bits" or "bytes".</summary>
    internal static string NetworkText(NetworkUnits value) => value == NetworkUnits.Bytes ? "bytes" : "bits";
    internal static NetworkUnits ParseNetwork(string? text) => text == "bytes" ? NetworkUnits.Bytes : NetworkUnits.Bits;

    internal static void CheckUnits()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        var (sizes, network) = (Sizes, Network);
        try {
            var culture = Loc.Culture;
            string N(double value, string unit, int digits = 1) => value.ToString("N" + digits, culture) + unit;
            SetUnits(SizeUnits.Binary, NetworkUnits.Bits, false);
            Require(Bytes(3UL << 20) == N(3, " MiB") && Bytes(5UL << 30) == N(5, " GiB", 2) && Bytes(2UL << 40) == N(2, " TiB", 2) && Bytes(1536) == N(1.5, " KiB") && Bytes(512) == "512 B"
                && Megabytes(1048576 * 7, 0) == N(7, " MiB", 0) && MegabytesPerSecond(1048576 * 2.5) == N(2.5, " MiB/s") && NetworkFromBytes(250000) == N(2, " Mb/s")
                && NetworkFromBits(5e6, " Mbit/s") == N(5, " Mbit/s") && ChartValue(2_500_000, ChartUnit.BitsPerSecond, 100_000_000) == N(2.5, " Mbit/s")
                && ChartValue(3 * 1048576, ChartUnit.Bytes, 8 * 1048576) == N(3, " MiB"), "The default units are not the ones the application always wrote.");
            Require(SetUnits(SizeUnits.Decimal, NetworkUnits.Bits, false) && !SetUnits(SizeUnits.Decimal, NetworkUnits.Bits, false), "A change of the units was not told from a repeated choice.");
            Require(Bytes(3_000_000) == N(3, " MB") && Bytes(5_000_000_000) == N(5, " GB", 2) && Bytes(2_000_000_000_000) == N(2, " TB", 2) && Bytes(1500) == N(1.5, " KB") && Bytes(999) == "999 B"
                && Megabytes(7e6, 0) == N(7, " MB", 0) && MegabytesPerSecond(2.5e6) == N(2.5, " MB/s") && NetworkFromBytes(250000) == N(2, " Mb/s")
                && ChartValue(3e6, ChartUnit.Bytes, 8e6) == N(3, " MB") && ChartValue(2e6, ChartUnit.BytesPerSecond, 8e6) == N(2, " MB/s"), "Decimal sizes were not counted by thousands.");
            SetUnits(SizeUnits.Binary, NetworkUnits.Bytes, false);
            Require(NetworkFromBytes(1048576 * 3) == N(3, " MiB/s") && NetworkFromBits(8 * 1048576 * 3, " Mbit/s") == N(3, " MiB/s") && ChartValue(8 * 1048576 * 3, ChartUnit.BitsPerSecond, 8 * 1048576 * 3) == N(3, " MiB/s")
                && ProcessNetworkUnit.Unit == " MiB/s" && ResourceNetworkUnit(" Mbit/s").Divisor == 8 * 1048576, "The network was not shown in bytes.");
            SetUnits(SizeUnits.Decimal, NetworkUnits.Bytes, false);
            Require(NetworkFromBytes(3e6) == N(3, " MB/s") && NetworkFromBits(24e6, " Mbit/s") == N(3, " MB/s"), "Bytes of the network did not follow the decimal sizes.");
            Require(ParseSizes(SizeText(SizeUnits.Decimal)) == SizeUnits.Decimal && ParseSizes(SizeText(SizeUnits.Binary)) == SizeUnits.Binary && ParseSizes(null) == SizeUnits.Binary
                && ParseSizes("") == SizeUnits.Binary && ParseSizes("DECIMAL") == SizeUnits.Binary && ParseSizes("x") == SizeUnits.Binary
                && ParseNetwork(NetworkText(NetworkUnits.Bytes)) == NetworkUnits.Bytes && ParseNetwork(NetworkText(NetworkUnits.Bits)) == NetworkUnits.Bits && ParseNetwork(null) == NetworkUnits.Bits
                && ParseNetwork("x") == NetworkUnits.Bits && ParseNetwork("1") == NetworkUnits.Bits, "The choice of units did not survive the settings or an unknown value did not give the default.");
            Require(ParseSizes(SessionState.Parse([SizeSessionKey + "=decimal"]).GetValueOrDefault(SizeSessionKey)) == SizeUnits.Decimal
                && ParseNetwork(SessionState.Parse([NetworkSessionKey + "=bytes"]).GetValueOrDefault(NetworkSessionKey)) == NetworkUnits.Bytes
                && ParseSizes(SessionState.Parse(["view=processes"]).GetValueOrDefault(SizeSessionKey)) == SizeUnits.Binary, "The session keys of the units were not read.");
        } finally { Sizes = sizes; Network = network; }
    }
}

public sealed partial class ProcessRow
{
    /// <summary>Tells every table that shows this row that its value texts changed, after the units did.</summary>
    internal void UnitsChanged() { ++Revision; NotifyUpdated(); }
}

public sealed partial class ResourceRow
{
    /// <summary>Publishes the texts of the resource again after the units changed.</summary>
    internal void UnitsChanged() { publishedState = null; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty)); }
}
