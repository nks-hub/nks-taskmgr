using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>The checks of the rules behind the list flows (jumps between pages, searches, comparisons) that need no window.</summary>
internal static class ListFlowChecks
{
    internal static void Run()
    {
        ProcessReveal.Check();
        SearchTexts();
        // A program that is gone is told from one that is there and from a path that is not looked at.
        string here = AppContext.BaseDirectory.TrimEnd('\\'), program = Environment.ProcessPath!;
        bool local = MainWindow.ProbeLocal(here) == MainWindow.LocalPath.Exists;
        Require((!local || MainWindow.ProbeLocal(program) == MainWindow.LocalPath.Exists && MainWindow.ProbeLocal(here + @"\no-such-folder\gone.exe") == MainWindow.LocalPath.Missing
            && MainWindow.ProbeLocal(program + ".gone") == MainWindow.LocalPath.Missing)
            && MainWindow.ProbeLocal(@"\\invented\share\gone.exe") == MainWindow.LocalPath.Unknown && MainWindow.ProbeLocal("gone.exe") == MainWindow.LocalPath.Unknown
            && MainWindow.ProbeLocal(here + @"\gone.exe ") == MainWindow.LocalPath.Unknown, "A missing program was not told from one that exists or from a path that is not checked.");
        ServiceJumps();
        Require(ElevationOffer.Needed(false, false) && !ElevationOffer.Needed(true, false) && !ElevationOffer.Needed(false, true), "The restart as an administrator was offered for a view that reads its values.");
        Require(WindowKeys.IsCloseKey(Windows.System.VirtualKey.Escape, new object()) && !WindowKeys.IsCloseKey(Windows.System.VirtualKey.Escape, new Microsoft.UI.Xaml.Controls.TextBox())
            && !WindowKeys.IsCloseKey(Windows.System.VirtualKey.Enter, new object()), "Esc did not close a window from a list, or closed it from a text box.");
        Require(GroupEnd.UsesTree(true, 23) && GroupEnd.UsesTree(true, 2) && !GroupEnd.UsesTree(true, 1) && !GroupEnd.UsesTree(true, 0) && !GroupEnd.UsesTree(false, 23),
            "Delete on an application group did not end the whole tree, or ended it for one process or a process row.");
        Comparisons();
        RuleEdits();
        Require(StartupJump.Query(@"Q:\Fixture\Tool\viewer.exe") == "viewer.exe" && StartupJump.Query("viewer.exe") == "viewer.exe" && StartupJump.Query(@"Q:\Fixture\") == "Fixture",
            "The jump to Po spuštění did not search by the file name of the program.");
    }

    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    private static void Comparisons()
    {
        Require(SnapshotPair.Remember([], "a.json") is ["a.json"] && SnapshotPair.Remember(["a.json"], "b.json") is ["a.json", "b.json"]
            && SnapshotPair.Remember(["a.json", "b.json"], "c.json") is ["b.json", "c.json"] && SnapshotPair.Remember(["a.json", "b.json"], "A.JSON") is ["b.json", "A.JSON"],
            "The saved snapshots were not kept as the last two, the older first.");
        Require(SnapshotPair.Offer([]) is (null, null) && SnapshotPair.Offer(["a.json"]) is ("a.json", null) && SnapshotPair.Offer(["a.json", "b.json"]) is ("a.json", "b.json"),
            "The comparison was not offered the saved snapshots as the original and the following one.");
        Require(SnapshotPair.CanCompare(true, true, false) && SnapshotPair.CanCompare(true, false, true) && !SnapshotPair.CanCompare(true, false, false)
            && !SnapshotPair.CanCompare(false, true, true), "The comparison did not accept the present state in place of the second file, or ran without the original.");
        var empty = new Dictionary<string, ImportedMetric>();
        ProcessComparison Row(ProcessComparisonKind kind, uint pid, double cpu = 0, decimal memory = 0)
        {
            var process = new ImportedProcess(new ProcessKey(new(1, 2), pid, GenerationKind.CreationTime, 7), true, "demo" + pid + ".exe", 0, empty);
            return new(kind, SnapshotComparisonReason.None, process, process, [new ComparedMetric("cpu", null, null, cpu, null), new ComparedMetric("workingSet", null, null, null, memory)]);
        }
        var rows = new[] { Row(ProcessComparisonKind.Unchanged, 1), Row(ProcessComparisonKind.Changed, 2, 1.5), Row(ProcessComparisonKind.Created, 3), Row(ProcessComparisonKind.Changed, 4, -9),
            Row(ProcessComparisonKind.Changed, 5, 1.5, 4096), Row(ProcessComparisonKind.Ended, 6), Row(ProcessComparisonKind.NotComparable, 7), Row(ProcessComparisonKind.Unchanged, 8), Row(ProcessComparisonKind.Changed, 0, 40) };
        var sorted = ComparisonOrder.Sort(rows).Select(row => row.After!.Key.Pid).ToArray();
        Require(sorted.SequenceEqual([3u, 6u, 4u, 5u, 2u, 0u, 7u, 1u, 8u]), "The comparison did not list what came, went and changed most first, let the idle process lead, or reordered rows of one kind without a reason: " + string.Join(",", sorted));
        Require(ComparisonOrder.Headline(rows[1]).Contains("CPU", StringComparison.Ordinal) && !ComparisonOrder.Headline(rows[1]).Contains(Loc.T("Pracovní sada"), StringComparison.Ordinal)
            && ComparisonOrder.Headline(rows[4]).Contains(Loc.T("Pracovní sada"), StringComparison.Ordinal) && ComparisonOrder.Headline(rows[0]).Length == 0
            && ComparisonOrder.Headline(rows[2]).Length == 0 && ComparisonOrder.Headline(Row(ProcessComparisonKind.Changed, 9)).Length == 0 && ComparisonOrder.Headline(Row(ProcessComparisonKind.Changed, 9, 0.001)).Length == 0,
            "The line of a changed row did not carry its CPU and memory change, or an unchanged value, or another kind, got one.");
    }

    private static void RuleEdits()
    {
        Require(RuleEditor.PriorityIndex(0) == 0 && RuleEditor.PriorityIndex(0x40) == 1 && RuleEditor.PriorityIndex(0x80) == ProcessRules.Priorities.Length
            && RuleEditor.PriorityIndex(0x1234) == 0 && RuleEditor.EfficiencyIndex(RuleEfficiency.Keep) == 0 && RuleEditor.EfficiencyIndex(RuleEfficiency.On) == 1
            && RuleEditor.EfficiencyIndex(RuleEfficiency.Off) == 2, "The dialog of a rule did not start on the choices of the rule.");
        Require(RuleEditor.ApplyAfterSave(true, true, true) && !RuleEditor.ApplyAfterSave(false, true, true) && !RuleEditor.ApplyAfterSave(true, false, true)
            && !RuleEditor.ApplyAfterSave(true, true, false), "A rule was applied to running processes without the box, outside a process menu, or unsaved.");
        ulong time = 100;
        var store = ProcessRuleStore.Open(null, (_, _) => true, () => new HashSet<string>(), () => time);
        static ProcessRule Made(string name, uint priority) => ProcessRules.Normalize(new(0, true, name, "", "", priority, RuleEfficiency.Keep, 0, []), true, out _)!;
        Require(store.Add(Made("alpha.exe", 0x40)) == RuleProblem.None && store.Add(Made("beta.exe", 0x40)) == RuleProblem.None, "Rules for the edit check were not added.");
        int first = store.Rules[0].Id, second = store.Rules[1].Id;
        store.SetEnabled(second, false); time = 200;
        Require(store.Update(first, Made("alpha.exe", 0x80)) == RuleProblem.None && store.Rules[0] is { Priority: 0x80, Since: 100, Enabled: true } && store.Rules[0].Id == first
            && store.Rules[1].Id == second && !store.Rules[1].Enabled, "Editing the action of a rule changed its id, its start time or another rule.");
        Require(store.Update(first, Made("gamma.exe", 0x80)) == RuleProblem.None && store.Rules[0] is { Name: "gamma.exe", Since: 200 } && store.Rules.Count == 2,
            "Editing the condition of a rule did not count from now, or added a rule.");
        Require(store.Update(first, Made("beta.exe", 0x80)) == RuleProblem.Duplicate && store.Rules[0].Name == "gamma.exe" && store.Update(999, Made("zeta.exe", 0x80)) == RuleProblem.Unsaved,
            "A rule was edited into the condition of another rule, or a rule that is not there was edited.");
        var off = store.Rules[1];
        Require(store.Update(second, off with { Enabled = true }) == RuleProblem.None && !store.Rules[1].Enabled, "Editing a rule switched it on.");
    }

    private static void ServiceJumps()
    {
        Require(ServiceJump.Allowed(false, "") && ServiceJump.Allowed(true, "Spooler") && !ServiceJump.Allowed(true, ""),
            "The jump to the services of a process was offered for a process that hosts none, or withheld before the list was read.");
        (string, uint)[] listed = [("Alpha", 40), ("Beta", 912), ("Gamma", 912)];
        Require(ServiceJump.Pick(listed, 912) == "Beta" && ServiceJump.Pick(listed, 7) is null && ServiceJump.Pick([("Idle", 0)], 0) is null,
            "The jump did not pick the first service of the process, or picked one of PID 0.");
    }

    private static void SearchTexts()
    {
        Require(ProcessSearch.EmptyHints(ProcessMode.All, false).Length == 0 && ProcessSearch.EmptyHints(ProcessMode.Tree, false).Length == 0,
            "An empty search blamed a filter that is not on.");
        Require(ProcessSearch.EmptyHints(ProcessMode.Active, false).Length > 0 && ProcessSearch.EmptyHints(ProcessMode.All, true).Length > 0
            && ProcessSearch.EmptyHints(ProcessMode.Active, true).Length > ProcessSearch.EmptyHints(ProcessMode.Active, false).Length,
            "An empty search did not name the active-only list or the hidden system processes.");
        Require(ProcessSearch.TreeNote(ProcessMode.Tree, "a").Length > 0 && ProcessSearch.TreeNote(ProcessMode.Tree, "").Length == 0
            && ProcessSearch.TreeNote(ProcessMode.All, "a").Length == 0, "The count did not say that a search flattens the tree.");
        Require(ProcessSearch.Sign(SearchHit.Primary).Length == 0 && ProcessSearch.Sign(SearchHit.None).Length == 0
            && new[] { SearchHit.Path, SearchHit.Services, SearchHit.Window }.Select(ProcessSearch.Sign).Distinct().Count() == 3
            && new[] { SearchHit.Path, SearchHit.Services, SearchHit.Window }.All(hit => ProcessSearch.Sign(hit).Length > 0), "A wider match did not get its own tail in the Name cell.");
    }
}
