using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>Small rules that tie the graphs of Výkon to the other pages, kept apart from the windows so that they can be checked with invented values.</summary>
internal static class GraphUx
{
    /// <summary>The column of the table of processes that ranks by what the graph of a device shows.</summary>
    internal static int ColumnFor(ResourceKind kind) => kind switch {
        ResourceKind.Memory => HistoryProcessLines.ColumnMemory, ResourceKind.Disk => HistoryProcessLines.ColumnDisk,
        ResourceKind.Network => HistoryProcessLines.ColumnNetwork, _ => HistoryProcessLines.ColumnCpu
    };

    /// <summary>
    /// The column of the table of Procesy that ranks like the cards under the graph of a device; -1 for a device without cards. The cards of a
    /// disk rank by reading and writing together, which no column does, so the direction with the larger total stands for them.
    /// </summary>
    internal static int ProcessColumn(ResourceKind kind, double totalRead, double totalWrite) => kind switch {
        ResourceKind.Cpu => 2, ResourceKind.Memory => 3, ResourceKind.Network => 7, ResourceKind.Gpu => 33,
        ResourceKind.Disk => totalWrite > totalRead ? 6 : 5, _ => -1
    };

    /// <summary>What Delete and the menu say about a row that cannot be closed: the obstacle, with the way that does close a listening port when its process may be ended.</summary>
    internal static string? CloseAnswer(string? obstacle, bool listening, bool endable, string listeningHint) =>
        obstacle is null ? null : listening && endable ? obstacle + " " + listeningHint : obstacle;

    /// <summary>The colour of a reading that has crossed a limit: amber for a high one, red for a critical one, otherwise its own colour.</summary>
    internal static uint AlertInk(AlertLevel level, uint normal) => level switch { AlertLevel.Critical => 0xf0605A, AlertLevel.High => 0xf2b93B, _ => normal };

    /// <summary>The distance in pixels a pointer has to move after the press before a click in a graph becomes a drag that selects a range.</summary>
    internal const double DragThreshold = 12;

    internal static bool IsDrag(double movedX) => Math.Abs(movedX) >= DragThreshold;

    /// <summary>True when a process matches the text of the search box of Historie: part of its name, or part of its PID; an empty text matches all.</summary>
    internal static bool MatchesProcess(string query, string name, string pid)
    {
        query = query.Trim();
        return query.Length == 0 || name.Contains(query, StringComparison.OrdinalIgnoreCase) || pid.Contains(query, StringComparison.Ordinal);
    }

    internal static HistoryProcessLine[] FilterLines(HistoryProcessLine[] lines, string query) =>
        query.Trim().Length == 0 ? lines : [.. lines.Where(line => MatchesProcess(query, line.NameText, line.PidText))];

    internal static List<ProcessEventRow> FilterEvents(List<ProcessEventRow> rows, string query) =>
        query.Trim().Length == 0 ? rows : rows.FindAll(row => MatchesProcess(query, row.NameText, row.PidText));

    /// <summary>The tooltip of the device count: what the user hid and what the network filter leaves out, one per line; null when neither hides a device.</summary>
    internal static string? DeviceNote(string? hidden, string? filtered) => hidden is null ? filtered : filtered is null ? hidden : hidden + "\n" + filtered;

    private const int MaximumScales = 64, MaximumScaleId = 100;

    /// <summary>The automatic-scale choices of the devices as a session text: "id|1" or "id|0", joined by semicolons, the id percent-encoded.</summary>
    internal static string ScalesText(IEnumerable<KeyValuePair<string, bool>> scales) => string.Join(';', scales
        .Where(pair => pair.Key.Length is > 0 and <= MaximumScaleId).Take(MaximumScales).Select(pair => Uri.EscapeDataString(pair.Key) + "|" + (pair.Value ? "1" : "0")));

    /// <summary>Reads <see cref="ScalesText"/>; an entry that is damaged, too long or beyond the limit is left out and the rest is kept.</summary>
    internal static Dictionary<string, bool> ParseScales(string? text)
    {
        var scales = new Dictionary<string, bool>();
        if (text is not { Length: > 0 and <= 16 * 1024 }) return scales;
        foreach (string entry in text.Split(';')) {
            if (scales.Count >= MaximumScales) break;
            int bar = entry.LastIndexOf('|');
            if (bar <= 0 || bar != entry.Length - 2 || entry[^1] is not ('0' or '1')) continue;
            string id = Uri.UnescapeDataString(entry[..bar]);
            if (id.Length is > 0 and <= MaximumScaleId) scales[id] = entry[^1] == '1';
        }
        return scales;
    }

    /// <summary>A title that says the collection is paused; the plain title otherwise.</summary>
    internal static string PausedTitle(string title, bool paused, string word) => paused ? title + " · " + word : title;

    /// <summary>The place of a quantity in the list of Historie, or -1 when the list does not hold it.</summary>
    internal static int ChoiceIndex(IReadOnlyList<HistoryChoice> choices, HistorySeriesKey key)
    {
        for (int i = 0; i < choices.Count; ++i) if (choices[i].Key == key) return i;
        return -1;
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(ColumnFor(ResourceKind.Cpu) == HistoryProcessLines.ColumnCpu && ColumnFor(ResourceKind.Memory) == HistoryProcessLines.ColumnMemory
            && ColumnFor(ResourceKind.Disk) == HistoryProcessLines.ColumnDisk && ColumnFor(ResourceKind.Network) == HistoryProcessLines.ColumnNetwork
            && ColumnFor(ResourceKind.Gpu) == HistoryProcessLines.ColumnCpu, "A device did not rank the processes of Historie by its own quantity.");
        Require(ProcessColumn(ResourceKind.Cpu, 0, 0) == 2 && ProcessColumn(ResourceKind.Memory, 0, 0) == 3 && ProcessColumn(ResourceKind.Network, 0, 0) == 7
            && ProcessColumn(ResourceKind.Gpu, 0, 0) == 33 && ProcessColumn(ResourceKind.Disk, 5, 1) == 5 && ProcessColumn(ResourceKind.Disk, 1, 5) == 6
            && ProcessColumn(ResourceKind.Disk, 0, 0) == 5 && ProcessColumn(ResourceKind.Battery, 0, 0) == -1, "A device did not rank the table of Procesy by its own quantity.");
        Require(CloseAnswer(null, true, true, "h") is null && CloseAnswer("o", false, true, "h") == "o" && CloseAnswer("o", true, false, "h") == "o"
            && CloseAnswer("o", true, true, "h") == "o h", "A row that cannot be closed was not explained, or a listening port was not told how to be closed.");
        Require(AlertInk(AlertLevel.Normal, 7) == 7 && AlertInk(AlertLevel.High, 7) == 0xf2b93B && AlertInk(AlertLevel.Critical, 7) == 0xf0605A, "A reading over a limit kept its own colour.");
        Require(!IsDrag(0) && !IsDrag(4) && !IsDrag(-11.9) && IsDrag(12) && IsDrag(-12) && IsDrag(300), "A shaky click was taken for a drag, or a drag for a click.");
        Require(MatchesProcess("", "a.exe", "7") && MatchesProcess(" CHR ", "chrome.exe", "10") && MatchesProcess("10", "chrome.exe", "4100") && !MatchesProcess("zz", "chrome.exe", "10")
            && !MatchesProcess("CHR", "other.exe", "10"), "The search of Historie did not match by name or PID.");
        Require(PausedTitle("T", false, "P") == "T" && PausedTitle("T", true, "P") == "T · P", "The title did not say that the collection is paused.");
        Require(DeviceNote(null, null) is null && DeviceNote("a", null) == "a" && DeviceNote(null, "b") == "b" && DeviceNote("a", "b") == "a\nb", "The note of the hidden devices dropped one of its reasons.");
        Require(SettingsTransfer.LayoutValid("thresholds", ThresholdConfig.Defaults().Serialize()) && !SettingsTransfer.LayoutValid("thresholds", "x") && SettingsTransfer.LayoutValid("devices-hidden", "")
            && SettingsTransfer.LayoutValid("devices-order", "") && !SettingsTransfer.LayoutValid("devices-order", "n0:a;;d0:b") && SettingsTransfer.LayoutKeys.Any(item => item.Key == "thresholds"),
            "The thresholds or the devices of Výkon were not carried by the settings file, or a damaged value was accepted.");
        static NksTaskMgr.Native.HistorySeries Stored(HistoryChannel channel, string id) => new(new(channel, 0, 0, id, ""), "");
        var offered = HistoryChoices.Build([Stored(HistoryChannel.Primary, "gpu:1"), Stored(HistoryChannel.Dedicated, "gpu:1"), Stored(HistoryChannel.Shared, "gpu:1"), Stored(HistoryChannel.Engine, "gpu:1"),
            Stored(HistoryChannel.Primary, "disk:1"), Stored(HistoryChannel.DiskRead, "disk:1"), Stored(HistoryChannel.DiskWrite, "disk:1")],
            id => id == "gpu:1" ? ("GPU", ResourceKind.Gpu, 8_000_000_000) : ("Disk", ResourceKind.Disk, 0));
        Require(offered.Length == 6 && offered.Count(item => item.Unit == ChartUnit.Bytes) == 2 && offered.Count(item => item.Unit == ChartUnit.BytesPerSecond) == 2
            && offered.Single(item => item.Key.Channel == HistoryChannel.Dedicated).Capacity == 8_000_000_000 && offered.Single(item => item.Key.Channel == HistoryChannel.DiskWrite).Capacity == 0,
            "Historie did not offer the memory of a graphics card and the reading and writing of a disk that Výkon draws from the same history.");
        var scales = new Dictionary<string, bool> { ["net:1;a|b"] = true, ["cpu"] = false };
        string scaleText = ScalesText(scales);
        var scalesBack = ParseScales(scaleText);
        Require(scalesBack.Count == 2 && scalesBack["net:1;a|b"] && !scalesBack["cpu"] && ParseScales(null).Count == 0 && ParseScales("").Count == 0
            && ParseScales("x|2;|1;cpu|1;y").Count == 1 && ParseScales(new string('a', 20_000)).Count == 0, "The scales of the devices did not survive the session text, or a damaged one was accepted.");
        var cpu = new HistoryChoice(new(HistoryChannel.Primary, 0, 0, "cpu", ""), "CPU", ChartUnit.Percent, 0, 100);
        var net = new HistoryChoice(new(HistoryChannel.Primary, 0, 0, "net:1", ""), "Net", ChartUnit.BitsPerSecond, 0, 0);
        var up = new HistoryChoice(new(HistoryChannel.Upload, 0, 0, "net:1", ""), "Up", ChartUnit.BitsPerSecond, 0, 0);
        HistoryChoice[] choices = [cpu, net, up];
        Require(ChoiceIndex(choices, net.Key) == 1 && ChoiceIndex(choices, up.Key) == 2 && ChoiceIndex(choices, new(HistoryChannel.Primary, 0, 0, "net:2", "")) == -1
            && ChoiceIndex([], cpu.Key) == -1, "The quantity of a graph was not found in the list of Historie.");
    }
}
