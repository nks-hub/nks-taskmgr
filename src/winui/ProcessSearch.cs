using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>What a process row matched the search text by; <see cref="Primary"/> is the name, the description or the PID.</summary>
internal enum SearchHit { None, Primary, Path, Services, Window }

/// <summary>
/// The search of Procesy and Aplikace: name, description and PID first, then the program path, the services the process hosts
/// and the titles of its windows. A query of digits stays a PID search while any process matches by the first three.
/// </summary>
internal static class ProcessSearch
{
    /// <summary>True for a query that is nothing but ASCII digits.</summary>
    internal static bool IsPidQuery(string query)
    {
        if (query.Length == 0) return false;
        foreach (char letter in query) if (letter is < '0' or > '9') return false;
        return true;
    }

    /// <summary>The first field of the process that contains <paramref name="query"/>; the wide fields are looked at only when <paramref name="wide"/> is set.</summary>
    internal static SearchHit Match(string query, string description, string file, string pid, string? path, string services, string windows, bool wide)
    {
        if (query.Length == 0) return SearchHit.Primary;
        if (ProcessNames.Matches(description, file, pid, query)) return SearchHit.Primary;
        if (!wide) return SearchHit.None;
        if (path is { Length: > 0 } && path.Contains(query, StringComparison.OrdinalIgnoreCase)) return SearchHit.Path;
        if (services.Length > 0 && services.Contains(query, StringComparison.OrdinalIgnoreCase)) return SearchHit.Services;
        if (windows.Length > 0 && windows.Contains(query, StringComparison.OrdinalIgnoreCase)) return SearchHit.Window;
        return SearchHit.None;
    }

    /// <summary>The sentence of the name tooltip that says why a row is listed; empty when it matched by name, description or PID.</summary>
    internal static string Reason(SearchHit hit) => hit switch {
        SearchHit.Path => Loc.T("Nalezeno podle cesty programu"),
        SearchHit.Services => Loc.T("Nalezeno podle hostovaných služeb"),
        SearchHit.Window => Loc.T("Nalezeno podle názvu okna"),
        _ => ""
    };

    /// <summary>The short tail of the Name cell that says a row is listed because of its path, its services or its windows; empty for a match by name, description or PID.</summary>
    internal static string Sign(SearchHit hit) => hit switch {
        SearchHit.Path => Loc.T(" · shoda v cestě"), SearchHit.Services => Loc.T(" · shoda ve službě"), SearchHit.Window => Loc.T(" · shoda v okně"), _ => ""
    };

    /// <summary>What an empty result adds when a filter beside the search may have hidden the process: the active-only list or the hidden system processes.</summary>
    internal static string EmptyHints(ProcessMode mode, bool systemHidden) =>
        (mode == ProcessMode.Active ? " " + Loc.T("Aktivní zobrazuje jen procesy s aktivitou.") : "")
        + (systemHidden ? " " + Loc.T("Systémové procesy jsou skryté (Bez systémových).") : "");

    /// <summary>Added to the count of the Strom view: a search shows a flat list, because the matches are listed without their parents.</summary>
    internal static string TreeNote(ProcessMode mode, string query) => mode == ProcessMode.Tree && query.Length > 0 ? Loc.T(" · hledání ruší strom") : "";

    internal static unsafe void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(IsPidQuery("4242") && !IsPidQuery("42a") && !IsPidQuery("") && !IsPidQuery("4 2") && !IsPidQuery("٤٢"), "A PID query was not told from a text query.");
        const string path = @"C:\Example\Tools\viewer.exe";
        Require(Match("viewer", "Image Viewer", "viewer.exe", "42", path, "", "", true) == SearchHit.Primary
            && Match("example", "Image Viewer", "viewer.exe", "42", path, "", "", true) == SearchHit.Path
            && Match("EXAMPLE", "Image Viewer", "viewer.exe", "42", path, "", "", true) == SearchHit.Path
            && Match("example", "Image Viewer", "viewer.exe", "42", path, "", "", false) == SearchHit.None
            && Match("spool", "Host", "svchost.exe", "900", @"C:\Example\svchost.exe", "Spooler, Themes", "", true) == SearchHit.Services
            && Match("invoice", "Host", "editor.exe", "900", @"C:\Example\editor.exe", "", "Invoice 12 - Editor", true) == SearchHit.Window
            && Match("invoice", "Host", "editor.exe", "900", null, "", "Report", true) == SearchHit.None
            && Match("", "", "a.exe", "1", null, "", "", false) == SearchHit.Primary, "The search did not follow the order name, path, services, windows.");
        Require(Match("900", "Host", "editor.exe", "900", @"C:\Example\900\editor.exe", "", "", true) == SearchHit.Primary
            && Match("900", "Host", "editor.exe", "12", @"C:\Example\900\editor.exe", "", "", true) == SearchHit.Path, "A digit query did not match the PID first.");
        Require(Reason(SearchHit.Primary).Length == 0 && Reason(SearchHit.None).Length == 0
            && new[] { SearchHit.Path, SearchHit.Services, SearchHit.Window }.Select(Reason).Distinct().Count() == 3
            && new[] { SearchHit.Path, SearchHit.Services, SearchHit.Window }.All(hit => Reason(hit).Length > 0), "A row that matched by path, services or windows did not say so.");

        using var model = new MonitorModel();
        fixed (char* first = "alpha.exe", second = "beta.exe", third = "gamma.exe") {
            var one = WinUiChecks.Process(920010, 1000, 1); one.Name = new String16 { Data = first, Length = 9 };
            var two = WinUiChecks.Process(920011, 1001, 1); two.Name = new String16 { Data = second, Length = 8 };
            var three = WinUiChecks.Process(920012, 1002, 1); three.Name = new String16 { Data = third, Length = 9 };
            WinUiChecks.ApplyProcesses(model, one, two, three);
        }
        ProcessRow Row(uint pid) => model.Processes.Single(item => item.Key.Pid == pid);
        uint[] Visible() => model.VisibleProcesses.Select(item => item.Key.Pid).ToArray();
        Row(920010).SetQueried(new ProcessFacts.Facts(@"C:\Example\Suite\alpha.exe", "", "", "", "", ""), null, false);
        Row(920011).SetQueried(new ProcessFacts.Facts(@"C:\Example\Other\beta.exe", "", "", "", "", ""), null, false);
        Row(920012).SetQueried(new ProcessFacts.Facts(@"C:\Example\Suite\gamma.exe", "", "", "", "", ""), null, false);
        model.HostedServices = pid => pid == 920011 ? "Example Spooler, Example Time" : "";
        model.SetQuery("suite");
        Require(Visible().Order().SequenceEqual([920010u, 920012u]) && Row(920010).SearchMatch == SearchHit.Path && Row(920011).SearchMatch != SearchHit.Path
            && Row(920010).NameTip.EndsWith(Reason(SearchHit.Path), StringComparison.Ordinal), "The search did not match the program path or the row did not say so.");
        model.SetQuery("spooler");
        Require(Visible() is [920011] && Row(920011).SearchMatch == SearchHit.Services, "The search did not match the hosted services.");
        model.SetQuery("alpha");
        Require(Visible() is [920010] && Row(920010).SearchMatch == SearchHit.Primary && !Row(920010).NameTip.Contains(Reason(SearchHit.Path), StringComparison.Ordinal),
            "A match by name carried a reason of the wider search.");
        model.SetQuery("920012");
        Require(Visible() is [920012], "A digit query did not stay a PID search.");
        model.SetQuery("9200");
        Require(Visible().Length == 3, "A digit query that matches PIDs lost them.");
        model.SetQuery("");
        Require(Visible().Length == 3 && model.Processes.All(row => row.SearchMatch == SearchHit.None), "Clearing the search kept the reasons of the rows.");
    }
}
