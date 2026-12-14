namespace NksTaskMgr.WinUI;

/// <summary>What a jump to a process has to loosen in the Procesy filters before the row can be selected.</summary>
internal enum RevealStep { None, ShowSystem, ClearSearch, AllProcesses }

/// <summary>
/// The rule of a jump to a process from another page: the filters of Procesy stay as the user left them while the row is
/// listed, and are loosened one at a time, the least costly first, only until it is.
/// </summary>
internal static class ProcessReveal
{
    /// <summary>
    /// The next filter to loosen. <paramref name="systemHidden"/> is true when the row is a system process and "Bez systémových" is on.
    /// Nothing is left to loosen when the row is listed or when the list is already unfiltered.
    /// </summary>
    internal static RevealStep Next(bool listed, bool systemHidden, bool searching, ProcessMode mode) =>
        listed ? RevealStep.None : systemHidden ? RevealStep.ShowSystem : searching ? RevealStep.ClearSearch
        : mode != ProcessMode.All ? RevealStep.AllProcesses : RevealStep.None;

    /// <summary>Walks the rule over a list that loosens as told; returns the steps taken, which are at most three.</summary>
    internal static List<RevealStep> Walk(Func<bool> listed, bool systemHidden, bool searching, ProcessMode mode, Action<RevealStep> apply)
    {
        var taken = new List<RevealStep>();
        while (taken.Count < 3 && Next(listed(), systemHidden, searching, mode) is var step and not RevealStep.None) {
            apply(step); taken.Add(step);
            if (step == RevealStep.ShowSystem) systemHidden = false; else if (step == RevealStep.ClearSearch) searching = false; else mode = ProcessMode.All;
        }
        return taken;
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(Next(true, true, true, ProcessMode.Tree) == RevealStep.None, "A listed row made the jump loosen a filter.");
        Require(Next(false, true, true, ProcessMode.Active) == RevealStep.ShowSystem && Next(false, false, true, ProcessMode.Active) == RevealStep.ClearSearch
            && Next(false, false, false, ProcessMode.Active) == RevealStep.AllProcesses && Next(false, false, false, ProcessMode.Tree) == RevealStep.AllProcesses
            && Next(false, false, false, ProcessMode.All) == RevealStep.None, "The jump did not loosen the filters in the order system, search, mode.");
        // An invented list: the row is hidden by the search only.
        bool search = true, mode = true;
        var taken = Walk(() => !search, false, true, ProcessMode.Active, step => { if (step == RevealStep.ClearSearch) search = false; else mode = false; });
        Require(taken is [RevealStep.ClearSearch] && mode, "A search that hid the row was not cleared alone, or the mode was changed too.");
        // The row is a system process hidden next to a search: the system filter goes first and the search stays when that is enough.
        bool system = true, query = true;
        taken = Walk(() => !system, true, true, ProcessMode.All, step => { if (step == RevealStep.ShowSystem) system = false; else query = false; });
        Require(taken is [RevealStep.ShowSystem] && query, "A hidden system process was not shown by showing system processes only.");
        taken = Walk(() => false, false, false, ProcessMode.All, _ => { });
        Require(taken.Count == 0, "A row that no filter hides made the jump loop.");
    }
}
