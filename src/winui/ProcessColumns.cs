using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace NksTaskMgr.WinUI;

public sealed partial class ProcessSlot
{
    public ProcessColumns? Columns { get; internal set; }
    public Action<ProcessRow>? ToggleBranch { get; internal set; }
}

public sealed class ProcessColumn(int id, string title, double width, double minimum)
{
    public int Id { get; } = id;
    public string Title { get; } = title;
    public double Width { get; internal set; } = width;
    public double Minimum { get; } = minimum;
    public bool Visible { get; internal set; } = true;
}

public sealed class ProcessColumns
{
    private readonly List<ProcessColumn> columns = [
        new(0, Loc.T("Proces"), 260, 210), new(1, "PID", 70, 60), new(2, "CPU", 86, 70),
        new(3, Loc.T("Pracovní sada"), 120, 100), new(4, Loc.T("Soukromá paměť"), 126, 110),
        new(5, Loc.T("Čtení I/O"), 108, 90), new(6, Loc.T("Zápis I/O"), 108, 90), new(7, Loc.T("Síť"), 104, 90),
        // Offered in the Sloupce menu; hidden by default so the default window keeps its width.
        new(8, Loc.T("Vlákna"), 80, 64) { Visible = false }, new(9, Loc.T("Popisovače"), 100, 80) { Visible = false }
    ];
    private bool fillName = true;
    private double viewport;
    public IReadOnlyList<ProcessColumn> Items => columns;
    public double MinimumWidth => columns.Where(column => column.Visible).Sum(column => column.Width) + 32;
    public double LayoutWidth => Math.Max(viewport, MinimumWidth);
    internal int Revision { get; private set; }
    public event Action? Changed;

    private void NotifyChanged() { ++Revision; Changed?.Invoke(); }

    public double WidthOf(int id)
    {
        var column = columns.Single(column => column.Id == id);
        return !column.Visible ? 0 : column.Width + (id == 0 && fillName ? Math.Max(0, viewport - MinimumWidth) : 0);
    }

    public void SetViewport(double value)
    {
        if (Math.Abs(viewport - value) < .1) return;
        viewport = value; NotifyChanged();
    }

    public void Resize(int id, double width)
    {
        var column = columns.Single(column => column.Id == id);
        if (id == 0) fillName = false;
        column.Width = Math.Clamp(width, column.Minimum, id == 0 ? 1000 : 500);
        NotifyChanged();
    }

    public void SetVisible(int id, bool visible)
    {
        var column = columns.Single(column => column.Id == id);
        if (id == 0 || column.Visible == visible) return;
        column.Visible = visible; NotifyChanged();
    }

    public bool CanMove(int id, int direction)
    {
        var visible = columns.Where(column => column.Visible).ToList();
        int index = visible.FindIndex(column => column.Id == id);
        return index >= 0 && index + direction >= 0 && index + direction < visible.Count;
    }

    public void Move(int id, int direction)
    {
        if (!CanMove(id, direction)) return;
        var visible = columns.Where(column => column.Visible).ToList();
        int index = visible.FindIndex(column => column.Id == id);
        MoveTo(id, visible[index + direction].Id);
    }

    public void MoveTo(int id, int targetId)
    {
        int from = columns.FindIndex(column => column.Id == id), to = columns.FindIndex(column => column.Id == targetId);
        if (from == to) return;
        var column = columns[from]; columns.RemoveAt(from); columns.Insert(to, column); NotifyChanged();
    }

    public void Reset()
    {
        double[] widths = [260, 70, 86, 120, 126, 108, 108, 104, 80, 100];
        columns.Sort((a, b) => a.Id.CompareTo(b.Id));
        foreach (var column in columns) { column.Width = widths[column.Id]; column.Visible = column.Id < 8; }
        fillName = true; NotifyChanged();
    }

    /// <summary>Order, widths and visibility as "id:width:visible" items, followed by ";fill" while the name column takes the spare width.</summary>
    internal string Serialize() => string.Join(',', columns.Select(column => FormattableString.Invariant($"{column.Id}:{column.Width:0}:{(column.Visible ? 1 : 0)}")))
        + (fillName ? ";fill" : "");

    /// <summary>Applies a layout written by <see cref="Serialize"/>; anything that does not name every column exactly once is refused.</summary>
    internal bool Restore(string text)
    {
        var parts = text.Split(';');
        var items = parts[0].Split(',');
        if (items.Length != columns.Count) return false;
        var parsed = new List<(int Id, double Width, bool Visible)>();
        foreach (string item in items) {
            var fields = item.Split(':');
            if (fields.Length != 3 || fields[2] is not ("0" or "1")
                || !int.TryParse(fields[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int id)
                || !double.TryParse(fields[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out double width)) return false;
            parsed.Add((id, width, fields[2] == "1"));
        }
        if (!parsed.Select(item => item.Id).Order().SequenceEqual(Enumerable.Range(0, columns.Count))) return false;
        var byId = columns.ToDictionary(column => column.Id);
        columns.Clear();
        foreach (var (id, width, visible) in parsed) {
            var column = byId[id];
            column.Width = Math.Clamp(width, column.Minimum, id == 0 ? 1000 : 500); column.Visible = id == 0 || visible;
            columns.Add(column);
        }
        fillName = parts.Length > 1 && parts[1] == "fill"; NotifyChanged();
        return true;
    }

    internal void Apply(Grid grid)
    {
        while (grid.ColumnDefinitions.Count < columns.Count) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int position = 0; position < columns.Count; ++position) {
            var column = columns[position];
            grid.ColumnDefinitions[position].Width = new GridLength(WidthOf(column.Id));
            var cell = (FrameworkElement)grid.Children[column.Id]; Grid.SetColumn(cell, position);
            cell.Visibility = column.Visible ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
