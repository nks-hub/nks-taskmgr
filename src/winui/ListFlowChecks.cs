namespace NksTaskMgr.WinUI;

/// <summary>The checks of the rules behind the list flows (jumps between pages, searches, comparisons) that need no window.</summary>
internal static class ListFlowChecks
{
    internal static void Run()
    {
        ProcessReveal.Check();
        SearchTexts();
    }

    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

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
