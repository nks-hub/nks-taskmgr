namespace NksTaskMgr.WinUI;

/// <summary>The checks of the rules behind the list flows (jumps between pages, searches, comparisons) that need no window.</summary>
internal static class ListFlowChecks
{
    internal static void Run()
    {
        ProcessReveal.Check();
        SearchTexts();
        ServiceJumps();
        RuleEdits();
        Require(StartupJump.Query(@"Q:\Fixture\Tool\viewer.exe") == "viewer.exe" && StartupJump.Query("viewer.exe") == "viewer.exe" && StartupJump.Query(@"Q:\Fixture\") == "Fixture",
            "The jump to Po spuštění did not search by the file name of the program.");
    }

    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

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
