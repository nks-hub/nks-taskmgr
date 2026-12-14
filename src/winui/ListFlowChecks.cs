namespace NksTaskMgr.WinUI;

/// <summary>The checks of the rules behind the list flows (jumps between pages, searches, comparisons) that need no window.</summary>
internal static class ListFlowChecks
{
    internal static void Run()
    {
        ProcessReveal.Check();
    }
}
