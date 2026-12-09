using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed partial class ApplicationGroupRow
{
    public ProcessRow? IconRow { get; private set; }
    public string TitleTooltip { get; private set; } = "";

    private void UpdatePresentation(bool partial)
    {
        var live = Members.Where(row => !row.Stale && !row.Ended).ToArray();
        var known = live.Where(row => row.Cpu.State == SampleState.Valid && double.IsFinite(row.Cpu.Value) && row.Cpu.Value >= 0).ToArray();
        double cpuValue = known.Sum(row => row.Cpu.Value);
        bool hasCpu = known.Length > 0 && double.IsFinite(cpuValue);
        string windows = Windows.Length + " " + Plural(Windows.Length, Loc.T("okno"), Loc.T("okna"), Loc.T("oken"));
        string counts = Members.Length + " " + Plural(Members.Length, Loc.T("proces"), Loc.T("procesy"), Loc.T("procesů"));
        // ≥ marks a known part of an incomplete sum, as in the process tree and Users.
        string cpu = (!hasCpu ? "—" : (partial || known.Length != Members.Length ? "≥ " : "") + Display.Number(cpuValue, " %", 1))
            + (live.Length > 0 ? " · " + Display.Bytes((ulong)live.Sum(row => (double)row.WorkingBytes)) : "");
        Summary = counts + " · " + windows + " · CPU " + cpu;
    }

    /// <summary>Picks the singular, few (Czech/Slovak/Polish 2-4) or many form for the UI language.</summary>
    internal static string Plural(int count, string one, string few, string many) => Loc.Language switch {
        "en" or "de" => count == 1 ? one : many,
        "pl" => count == 1 ? one : count % 10 is >= 2 and <= 4 && count % 100 is not (>= 12 and <= 14) ? few : many,
        _ => count == 1 ? one : count is >= 2 and <= 4 ? few : many
    };
}

internal sealed partial class ApplicationGroupModel
{
    private static ApplicationGroupRow[] Ordered(IEnumerable<ApplicationGroupRow> source)
    {
        var rows = source.ToArray();
        Array.Sort(rows, (a, b) => {
            int result = StringComparer.OrdinalIgnoreCase.Compare(a.Title, b.Title);
            if (result != 0) return result;
            result = a.Key.Pid.CompareTo(b.Key.Pid); if (result != 0) return result;
            result = a.Key.Kind.CompareTo(b.Key.Kind); if (result != 0) return result;
            result = a.Key.Generation.CompareTo(b.Key.Generation); if (result != 0) return result;
            result = a.Key.Boot.Low.CompareTo(b.Key.Boot.Low);
            return result != 0 ? result : a.Key.Boot.High.CompareTo(b.Key.Boot.High);
        });
        return rows;
    }

    private void ApplyVisible(ApplicationGroupRow[] rows)
    {
        if (Visible.SequenceEqual(rows)) return;
        var wanted = rows.ToHashSet();
        for (int i = Visible.Count - 1; i >= 0; --i) if (!wanted.Contains(Visible[i])) Visible.RemoveAt(i);
        for (int i = 0; i < rows.Length; ++i) {
            if (i < Visible.Count && ReferenceEquals(Visible[i], rows[i])) continue;
            int found = Visible.IndexOf(rows[i]);
            if (found >= 0) Visible.Move(found, i); else Visible.Insert(i, rows[i]);
        }
    }
}
