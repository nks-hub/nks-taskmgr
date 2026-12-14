namespace NksTaskMgr.WinUI;

/// <summary>When a view offers to restart as an administrator because it cannot read what it shows.</summary>
internal static class ElevationOffer
{
    internal static bool Needed(bool elevated, bool readable) => !elevated && !readable;
}

/// <summary>Keys the secondary windows share with the main one.</summary>
internal static class WindowKeys
{
    /// <summary>Esc closes a window unless it is typed in a text box, where it belongs to the box.</summary>
    internal static bool IsCloseKey(Windows.System.VirtualKey key, object? source) => key == Windows.System.VirtualKey.Escape && source is not Microsoft.UI.Xaml.Controls.TextBox;

    internal static bool ControlDown => (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;

    /// <summary>Puts a text on the clipboard; another program that holds it for a moment must not end the application.</summary>
    internal static void Copy(string text)
    {
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage(); package.SetText(text);
        try { Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package); } catch (System.Runtime.InteropServices.COMException) { }
    }
}

/// <summary>What Delete ends on a row of Aplikace.</summary>
internal static class GroupEnd
{
    /// <summary>A group row with more than one live process ends its whole tree; a group of one process and a process row end that process.</summary>
    internal static bool UsesTree(bool groupRow, int liveProcesses) => groupRow && liveProcesses > 1;
}

/// <summary>The last snapshots saved in this run, which the comparison offers as its two files.</summary>
internal static class SnapshotPair
{
    /// <summary>The two newest paths, the older first; a path saved again moves to the end.</summary>
    internal static string[] Remember(string[] saved, string path) =>
        [.. saved.Where(known => !string.Equals(known, path, StringComparison.OrdinalIgnoreCase)).Append(path).TakeLast(2)];

    /// <summary>The comparison can run with an original file and a following file, or the present state in place of that one.</summary>
    internal static bool CanCompare(bool original, bool followingFile, bool present) => original && (followingFile || present);

    /// <summary>The original and the following file for the comparison; a single saved snapshot is the original.</summary>
    internal static (string? Before, string? After) Offer(string[] saved) => saved.Length switch { 0 => (null, null), 1 => (saved[0], null), _ => (saved[^2], saved[^1]) };
}

/// <summary>The order and the short account of the rows of a comparison: what came and went first, then what changed most.</summary>
internal static class ComparisonOrder
{
    private static int Rank(ProcessComparisonKind kind) => kind switch {
        ProcessComparisonKind.Created => 0, ProcessComparisonKind.Ended => 1, ProcessComparisonKind.Changed => 2, ProcessComparisonKind.NotComparable => 3, _ => 4 };

    private static ComparedMetric? Metric(ProcessComparison row, string name) => row.Metrics.FirstOrDefault(metric => metric.Name == name);

    private static double Size(ComparedMetric? metric) => metric is null ? 0 : Math.Abs(metric.FloatingDelta ?? (double)(metric.IntegerDelta ?? 0));

    // The idle process mirrors the load of all the others, so its change says nothing of its own.
    private static bool Idle(ProcessComparison row) => (row.After ?? row.Before)?.Key.Pid == 0;

    /// <summary>New and ended rows first, then changed ones by the size of the CPU change and then of the working set change, then not comparable and unchanged ones; equal rows keep their order.</summary>
    internal static IEnumerable<ProcessComparison> Sort(IEnumerable<ProcessComparison> rows) => rows.OrderBy(row => Rank(row.Kind)).ThenBy(Idle)
        .ThenByDescending(row => row.Kind == ProcessComparisonKind.Changed ? Size(Metric(row, "cpu")) : 0)
        .ThenByDescending(row => row.Kind == ProcessComparisonKind.Changed ? Size(Metric(row, "workingSet")) : 0);

    /// <summary>The CPU and working set change of a changed row for its line; empty for other rows and for a change in neither.</summary>
    internal static string Headline(ProcessComparison row)
    {
        if (row.Kind != ProcessComparisonKind.Changed) return "";
        var text = new System.Text.StringBuilder();
        if (Metric(row, "cpu") is { } cpu && Math.Round(Size(cpu), 2) > 0)
            text.Append(" · CPU ").Append((cpu.FloatingDelta ?? 0).ToString("+0.##;-0.##", Loc.Culture)).Append(' ').Append(Loc.T("p. b."));
        if (Metric(row, "workingSet") is { IntegerDelta: decimal bytes and not 0 }) {
            text.Append(" · ").Append(Loc.T("Pracovní sada")).Append(' ').Append(bytes > 0 ? '+' : '-').Append(Display.Bytes((ulong)Math.Abs(bytes)));
        }
        return text.ToString();
    }
}

/// <summary>The choices of the rule dialog for a rule that is edited.</summary>
internal static class RuleEditor
{
    /// <summary>Position of a priority in the list of the dialog, where 0 is "Neměnit".</summary>
    internal static int PriorityIndex(uint priority) => priority == 0 ? 0 : Array.FindIndex(ProcessRules.Priorities, known => known.Value == priority) + 1;

    /// <summary>Position of an efficiency choice in the list of the dialog, where 0 is "Neměnit".</summary>
    internal static int EfficiencyIndex(RuleEfficiency mode) => mode switch { RuleEfficiency.On => 1, RuleEfficiency.Off => 2, _ => 0 };

    /// <summary>The rule is applied to the running processes after saving when it comes from a process, the box is ticked and it was saved.</summary>
    internal static bool ApplyAfterSave(bool fromProcess, bool ticked, bool saved) => fromProcess && ticked && saved;
}

/// <summary>The jump from a process to the items of Po spuštění that start its program.</summary>
internal static class StartupJump
{
    /// <summary>The text for the search of Po spuštění: the file name of the image, which every command line of the item contains.</summary>
    internal static string Query(string imagePath) => Path.GetFileName(imagePath.TrimEnd('\\', '/'));
}

/// <summary>The jump from a process to the services it hosts.</summary>
internal static class ServiceJump
{
    /// <summary>The command is offered unless the list of services is known and the process hosts none of them.</summary>
    internal static bool Allowed(bool servicesLoaded, string hostedNames) => !servicesLoaded || hostedNames.Length > 0;

    /// <summary>The service to select after the jump: the first listed one that the process hosts.</summary>
    internal static string? Pick(IEnumerable<(string Name, uint Pid)> listed, uint pid)
    {
        foreach (var (name, reported) in listed) if (reported == pid && pid != 0) return name;
        return null;
    }
}
