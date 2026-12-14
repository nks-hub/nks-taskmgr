namespace NksTaskMgr.WinUI;

/// <summary>The checks of the rules behind the list flows (jumps between pages, searches, comparisons) that need no window.</summary>
internal static class ListFlowChecks
{
    internal static void Run()
    {
        ProcessReveal.Check();
        SearchTexts();
        ServiceJumps();
        Require(StartupJump.Query(@"Q:\Fixture\Tool\viewer.exe") == "viewer.exe" && StartupJump.Query("viewer.exe") == "viewer.exe" && StartupJump.Query(@"Q:\Fixture\") == "Fixture",
            "The jump to Po spuštění did not search by the file name of the program.");
    }

    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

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
