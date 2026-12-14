using System.Globalization;
using System.Text;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace NksTaskMgr.WinUI;

/// <summary>
/// What the main window remembers between runs, one key=value pair per line in session.txt.
/// QA and diagnostic launches neither read nor write it, so their runs stay repeatable.
/// </summary>
internal static class SessionState
{
    private static readonly string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NksTaskMgr", "session.txt");
    internal static bool Enabled { get; } = !LaunchArguments.Parse(LaunchArguments.Current).Independent;
    /// <summary>The folder of the session file, where the application keeps what it stores for its user.</summary>
    internal static string Folder => Path.GetDirectoryName(path)!;

    internal static Dictionary<string, string> Parse(IEnumerable<string> lines)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in lines) {
            int split = line.IndexOf('=');
            if (split > 0) values[line[..split]] = line[(split + 1)..];
        }
        return values;
    }

    internal static Dictionary<string, string> Read()
    {
        if (!Enabled) return [];
        try {
            var info = new FileInfo(path);
            return info.Exists && info.Length <= 16384 ? Parse(File.ReadAllLines(path)) : [];
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    internal static void Save(Dictionary<string, string> values)
    {
        // A session that cannot be saved only means default values on the next start.
        if (Enabled) SettingsFile.Write(path, string.Concat(values.Select(pair => pair.Key + "=" + pair.Value + Environment.NewLine)));
    }

    internal static int[] Numbers(string? text)
    {
        if (text is null) return [];
        var parts = text.Split(',');
        var numbers = new int[parts.Length];
        for (int i = 0; i < parts.Length; ++i)
            if (!int.TryParse(parts[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out numbers[i])) return [];
        return numbers;
    }

    /// <summary>The view to open: the fixed start page from the settings, otherwise the view open at the last close.</summary>
    internal static DesktopView? StartView(Dictionary<string, string> values) =>
        LaunchArguments.ViewFromName(values.GetValueOrDefault("start", "")) ?? LaunchArguments.ViewFromName(values.GetValueOrDefault("view", ""));

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        var parsed = Parse(["view=services", "window=-8,10,900,600", "broken", "=x", "columns=0:260:1"]);
        Require(parsed.Count == 3 && parsed["view"] == "services" && parsed["columns"] == "0:260:1", "Session lines were not parsed.");
        Require(Numbers(parsed["window"]) is [-8, 10, 900, 600] && Numbers("1,x").Length == 0 && Numbers(null).Length == 0, "Session numbers were not parsed.");
        Require(StartView(Parse(["view=services", "start=users"])) == DesktopView.Users && StartView(Parse(["view=services", "start=last"])) == DesktopView.Services
            && StartView(Parse(["view=startup", "start=bogus"])) == DesktopView.Startup && StartView(Parse(["start="])) is null && StartView([]) is null,
            "The start page setting did not decide between the fixed and the last view.");
        Require(MainWindow.StartupColumnsFrom(null) is [0, 1, 2, 3] && MainWindow.StartupColumnsFrom("") is [0, 1, 2, 3]
            && MainWindow.StartupColumnsFrom("9,5,5,12,-1,2,4") is [0, 1, 2, 3, 4, 5, 9] && MainWindow.StartupColumnsFrom("5,x") is [0, 1, 2, 3]
            && MainWindow.StartupColumnsText(MainWindow.StartupColumnsFrom("8,6,7")) == "6,7,8" && MainWindow.StartupColumnsText([0, 1, 2, 3]) == "",
            "Optional startup columns did not survive the session or accepted an unknown column.");
        Require(LaunchArguments.ViewFromName(Parse(["view=" + LaunchArguments.ViewName(DesktopView.AppHistory)])["view"]) == DesktopView.AppHistory,
            "A session saved in Historie aplikací does not restore that view.");
        var columns = new ProcessColumns();
        string defaults = columns.Serialize();
        columns.Resize(2, 140); columns.SetVisible(5, false); columns.MoveTo(7, 1);
        string changed = columns.Serialize();
        var restored = new ProcessColumns();
        Require(restored.Restore(changed) && restored.Serialize() == changed && changed != defaults, "Process columns did not survive a round trip.");
        const string tail = ",2:86:1,3:120:1,4:126:1,5:108:1,6:108:1,7:104:1,8:80:0,9:100:0";
        Require(!restored.Restore("0:260:1") && !restored.Restore("0:260:1,0:70:1" + tail) && !restored.Restore("0:260:1,1:70:2" + tail)
            && !restored.Restore("garbage") && restored.Serialize() == changed, "A damaged column layout was applied.");
        Require(restored.Restore("0:99999:0,1:1:1" + tail) && restored.Items[0].Visible
            && restored.Items[0].Width == 1000 && restored.Items[1].Width == restored.Items[1].Minimum, "Column limits were not enforced on restore.");
        Require(restored.Items.Count == 40 && restored.Items.Single(column => column.Id == 10).Visible && restored.Items[3] is { Id: 11, Visible: true }
            && restored.Items[^1] is { Id: ProcessColumns.MemoryPriority, Visible: false }, "A layout saved before the GPU and Details columns did not gain them.");
        var legacy = new ProcessColumns();
        Require(legacy.Restore("0:260:1,1:70:1,2:86:1,3:120:1,4:126:1,5:108:1,6:108:1,7:104:1,8:80:0,9:100:0;fill")
            && legacy.MinimumWidth == new ProcessColumns().MinimumWidth, "A default layout saved before the GPU column got wider than the new default.");
        var custom = new ProcessColumns();
        Require(custom.Restore("2:90:1,0:300:1,1:70:0,3:120:1,4:126:1,5:108:1,6:108:1,7:104:1,8:80:1,9:100:0")
            && custom.Items.Select(column => column.Id).SequenceEqual([2, 0, 1, .. Enumerable.Range(3, 37)])
            && custom.Items[0].Width == 90 && custom.Items[1].Width == 300 && custom.Items[2] is { Width: 66, Visible: false }
            && custom.Items[3].Width == 110 && custom.Items[4].Width == 118 && custom.Items[8] is { Id: 8, Visible: true } && custom.Items[9] is { Id: 9, Visible: false }
            && custom.Items[10] is { Id: 10, Visible: true, Width: 70 } && custom.Items[11] is { Id: 11, Visible: true, Width: 96 }
            && custom.Items.Skip(12).All(column => !column.Visible),
            "A customised ten-column layout lost its order, widths or visibility, or did not gain the GPU and Details columns.");
        var previous = new ProcessColumns();
        Require(previous.Restore("0:220:1,1:66:1,2:72:1,3:110:1,4:118:1,5:96:1,6:96:1,7:96:1,8:80:0,9:100:0,10:70:1;fill")
            && previous.Serialize() == new ProcessColumns().Serialize(), "An untouched eleven-column layout did not become the new default.");
        var rearranged = new ProcessColumns();
        Require(rearranged.Restore("1:66:1,0:250:1,2:72:0,3:110:1,4:118:1,5:96:1,6:96:1,7:96:1,8:80:1,9:100:0,10:70:1")
            && rearranged.Items.Select(column => column.Id).SequenceEqual([1, 0, .. Enumerable.Range(2, 38)])
            && rearranged.Items[1].Width == 250 && rearranged.Items[2] is { Id: 2, Visible: false } && rearranged.Items[8] is { Id: 8, Visible: true }
            && rearranged.Items[11] is { Id: 11, Visible: true } && rearranged.Items.Skip(12).All(column => !column.Visible),
            "A rearranged eleven-column layout lost its order, widths or visibility, or did not gain the new columns at its end.");
        Require(rearranged.Restore(rearranged.Serialize()) && !rearranged.Restore(rearranged.Serialize().Replace("37:", "40:", StringComparison.Ordinal)),
            "A full layout did not round trip, or an unknown column was accepted.");
        var beforeMeasured = new ProcessColumns();
        string full = beforeMeasured.Serialize(), thirtyTwo = full[..full.IndexOf(",32:", StringComparison.Ordinal)].Replace("9:100:0", "9:100:1", StringComparison.Ordinal);
        Require(beforeMeasured.Restore(thirtyTwo) && beforeMeasured.Items.Count == 40 && beforeMeasured.Items.Single(column => column.Id == 9).Visible
            && beforeMeasured.Items.Skip(32).Select(column => column.Id).SequenceEqual(Enumerable.Range(32, 8))
            && beforeMeasured.Items.Skip(32).All(column => !column.Visible && column.Width == column.DefaultWidth),
            "A layout saved before the GPU engine, GPU memory and energy columns did not gain them hidden at its end.");
        var beforeSwitches = new ProcessColumns();
        string thirtySeven = full[..full.IndexOf(",37:", StringComparison.Ordinal)].Replace("9:100:0", "9:100:1", StringComparison.Ordinal).Replace("35:130:0", "35:144:1", StringComparison.Ordinal);
        Require(beforeSwitches.Restore(thirtySeven) && beforeSwitches.Items.Count == 40 && beforeSwitches.Items.Single(column => column.Id == 9).Visible
            && beforeSwitches.Items.Single(column => column.Id == 35) is { Visible: true, Width: 144 }
            && beforeSwitches.Items.Single(column => column.Id == ProcessColumns.ContextSwitches) is { Visible: false } contextSwitches && contextSwitches.Width == contextSwitches.DefaultWidth
            && beforeSwitches.Items.Skip(37).Select(column => column.Id).SequenceEqual([ProcessColumns.ContextSwitches, ProcessColumns.IoPriority, ProcessColumns.MemoryPriority])
            && beforeSwitches.Title(ProcessColumns.ContextSwitches) == Loc.T("Přepnutí kontextu/s"),
            "A layout saved before the context switch column did not gain it hidden at its end.");
        Require(ProcessRow.CpuTimeText(0) == "0:00:00" && ProcessRow.CpuTimeText(36_619_999_999) == "1:01:01"
            && ProcessRow.CpuTimeText(3_600_000_000_000) == "100:00:00", "CPU time was not formatted as h:mm:ss.");
        Require(ProcessRow.PriorityText(8) == Loc.T("Normální") && ProcessRow.PriorityText(24) == Loc.T("Reálný čas") && ProcessRow.PriorityText(11) == "11",
            "A base priority was not mapped to its priority class.");
        var row = new ProcessRow(new ProcessKey(new(1, 2), 42, NksTaskMgr.Native.GenerationKind.CreationTime, 7));
        Require(row.ExtraText(11) == "—" && row.ExtraText(16) == "—" && row.ExtraText(23) == "" && row.ExtraText(30) == "",
            "Missing or pending Details values were not marked.");
        var extra = new NksTaskMgr.Native.ProcessExtraInfo { Pid = 42, PrivateWorkingSetBytes = 3 << 20, PageFaults = 12345, SessionId = 2, BasePriority = 13 };
        Require(row.SetExtra(extra, true, 50_000_000, false) && !row.SetExtra(extra, true, 50_000_000, false) && row.ExtraText(12) == "0:00:05"
            && row.ExtraText(14) == "2" && row.ExtraText(19) == Loc.T("Vysoká") && row.ExtraText(16) == 12345.ToString("N0", Loc.Culture)
            && row.ExtraText(11) == Display.Number(3, " MiB") && row.ExtraSortValue(11) == 3 << 20,
            "Details values were not shown or sorted.");
        Require(row.SetQueried(new ProcessFacts.Facts(null, "", "", "", "", @"NT AUTHORITY\SYSTEM", 0x014c, 1, 0), new ProcessQueries.GuiObjects(5, 6), false)
            && row.ExtraText(23) == "SYSTEM" && row.ExtraText(24) == "—" && row.ExtraText(26) == "—" && row.ExtraText(27) == Loc.T("32bitová")
            && row.ExtraText(28) == Loc.T("Ano") && row.ExtraText(29) == Loc.T("Nepovoleno") && row.ExtraText(31) == "6" && row.ExtraSortValue(30) == 5,
            "Queried process facts were not shown.");
        Require(ProcessColumns.IsText(23) && ProcessColumns.IsText(29) && !ProcessColumns.IsText(30) && !ProcessColumns.IsText(11)
            && ProcessColumns.IsText(32) && !ProcessColumns.IsText(33) && !ProcessColumns.IsText(35), "Text columns were misclassified.");
        Require(Enumerable.Range(32, 6).All(id => row.ExtraText(id) == "—") && row.ExtraSortValue(33) < 0 && row.ExtraSortValue(35) < 0 && row.ExtraSortValue(36) < 0
            && row.ExtraSortValue(ProcessColumns.ContextSwitches) < 0 && ProcessColumns.IsQuantity(ProcessColumns.ContextSwitches) && !ProcessColumns.IsText(ProcessColumns.ContextSwitches),
            "GPU engine, GPU memory, energy or context switch columns showed a value before any was measured.");
        Require(row.SetGpuDetails("GPU 0 - 3D", 3 << 20, 0, false) && !row.SetGpuDetails("GPU 0 - 3D", 3 << 20, 0, false) && row.ExtraText(32) == "GPU 0 - 3D"
            && row.ExtraText(33) == Display.Number(3, " MiB") && row.ExtraText(34) == Display.Number(0, " MiB") && row.ExtraSortValue(33) == 3 << 20
            && row.SetGpuDetails("", -1, -1, false) && row.ExtraText(32) == "" && row.ExtraText(34) == "—",
            "The GPU engine or GPU memory of a process was not shown.");
        for (int i = 0; i < 5; ++i) row.SetEnergy(0.25, i * ProcessEnergy.Trend.SlotNs, false);
        Require(row.ExtraText(35) == Loc.T("Střední") && row.ExtraText(36) == "" && row.ExtraSortValue(35) == 0.25 && row.ExtraSortValue(36) == ProcessEnergy.Pending
            && row.SetEnergy(1.75, 5 * ProcessEnergy.Trend.SlotNs, false) && row.ExtraText(35) == Loc.T("Velmi vysoká") && row.ExtraText(36) == Loc.T("Vysoká")
            && row.ExtraSortValue(36) == 0.5 && row.SetEnergy(ProcessEnergy.Unknown, 5 * ProcessEnergy.Trend.SlotNs, false) && row.ExtraText(35) == "—"
            && row.ExtraText(36) == Loc.T("Vysoká"), "The energy level or its trend was not shown from the scores of a process.");
        row.ClearEnergy(false);
        Require(row.ExtraText(35) == "—" && row.ExtraText(36) == "—" && !row.SetEnergy(ProcessEnergy.Unknown, 0, false), "Hidden energy columns kept their history.");
        var display = new ProcessColumns();
        Require(display.HeatMap && display.Percent == default && display.HeatText == "1" && display.PercentText == "0,0,0", "The heat map is not on, or a percent mode is, by default.");
        display.SetDisplay(false, new(true, false, true));
        var shown = new ProcessColumns(); shown.RestoreDisplay(display.HeatText, display.PercentText);
        Require(!shown.HeatMap && shown.Percent == new ProcessValuePercent(true, false, true) && shown.PercentText == "1,0,1", "The heat map and percent modes did not survive a round trip.");
        foreach (var (heat, values) in new (string?, string?)[] { (null, null), ("2", "1,0"), ("", "1,0,2"), ("x", "1,0,1,0"), ("01", "a,b,c") }) shown.RestoreDisplay(heat, values);
        Require(!shown.HeatMap && shown.PercentText == "1,0,1", "A damaged heat or percent setting replaced the current one.");
        shown.RestoreDisplay("1", "0,1,0");
        Require(shown.HeatMap && shown.Percent == new ProcessValuePercent(false, true, false), "A valid heat and percent setting was not applied.");
        Require(ProcessHeat.Step(0, ProcessHeat.Percent) == 0 && ProcessHeat.Step(.99, ProcessHeat.Percent) == 0 && ProcessHeat.Step(1, ProcessHeat.Percent) == 1
            && ProcessHeat.Step(4.9, ProcessHeat.Percent) == 1 && ProcessHeat.Step(5, ProcessHeat.Percent) == 2 && ProcessHeat.Step(15, ProcessHeat.Percent) == 3
            && ProcessHeat.Step(39.9, ProcessHeat.Percent) == 3 && ProcessHeat.Step(40, ProcessHeat.Percent) == 4 && ProcessHeat.Step(1e9, ProcessHeat.Percent) == 4
            && ProcessHeat.Step(.05, ProcessHeat.Rate) == 0 && ProcessHeat.Step(.1, ProcessHeat.Rate) == 1 && ProcessHeat.Step(9.9, ProcessHeat.Rate) == 2
            && ProcessHeat.Step(100, ProcessHeat.Rate) == 4 && ProcessHeat.Step(-1, ProcessHeat.Rate) == 0 && ProcessHeat.Step(double.NaN, ProcessHeat.Rate) == 0
            && ProcessHeat.Step(double.NegativeInfinity, ProcessHeat.Percent) == 0, "A value got the wrong heat step.");
        Require(ProcessHeat.Share(1, 8) == Display.Number(12.5, " %") && ProcessHeat.Share(8, 8) == Display.Number(100, " %") && ProcessHeat.Share(0, 8) == Display.Number(0, " %")
            && ProcessHeat.Share(5, 0) == Display.Number(0, " %") && ProcessHeat.Share(5, double.NaN) == Display.Number(0, " %"), "A share was not formatted as percent of its total.");
        var scaled = new ProcessRow(new ProcessKey(new(1, 2), 43, NksTaskMgr.Native.GenerationKind.CreationTime, 7));
        scaled.SetExtra(new NksTaskMgr.Native.ProcessExtraInfo { Pid = 43, PrivateWorkingSetBytes = 1 << 30 }, true, 0, false);
        string megabytes = scaled.ExtraText(11);
        var changes = new List<string?>(); scaled.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
        scaled.SetScale(new(default, 8UL << 30, 0, 0, 0), true);
        Require(scaled.ExtraText(11) == megabytes && scaled.TableWorkingText == scaled.WorkingText && scaled.TableReadText == scaled.ReadText
            && scaled.TableNetworkText == scaled.NetworkText && scaled.HeatStep(11) == 2 && scaled.HeatStep(2) == 0 && scaled.HeatStep(0) == 0,
            "Value mode changed a cell text, or the memory heat step ignores the share of physical memory.");
        changes.Clear(); scaled.SetScale(new(default, 8UL << 30, 0, 0, 0), true);
        Require(changes.Count == 0, "An unchanged scale invalidated the cells.");
        scaled.SetScale(new(new(true, true, true), 8UL << 30, 0, 0, 0), true);
        Require(scaled.ExtraText(11) == Display.Number(12.5, " %") && scaled.TableWorkingText == Display.Number(0, " %") && scaled.WorkingText != scaled.TableWorkingText
            && scaled.ExtraSortValue(11) == 1 << 30 && changes.Contains(nameof(ProcessRow.TableWorkingText)) && changes.Contains(nameof(ProcessRow.TableReadText))
            && changes.Contains(nameof(ProcessRow.TableNetworkText)) && changes.Contains(ProcessRow.ExtraColumnsProperty) && scaled.TableNetworkText == "—",
            "Percent mode did not reach the cell texts, changed the sort value or was not announced.");
        scaled.SetStatus(true, false, false);
        Require(scaled.ExtraText(11).Length == 0 && scaled.TableWorkingText.Length == 0 && scaled.HeatStep(11) == 0, "An ended process kept a percent text or a heat tint.");
        var half = new ProcessBranchMetric(250, 1, false);
        Require(half.Text(1, false, " %", ProcessHeat.PercentOf(1000)) == Display.Number(25, " %") && half.Text(2, false, " %", ProcessHeat.PercentOf(1000)) == "≥ " + Display.Number(25, " %")
            && new ProcessBranchBytes(1 << 30, 1, false).Text(1, false, 4UL << 30) == Display.Number(25, " %")
            && new ProcessBranchBytes(1 << 30, 1, false).Text(1, false) == Display.Number(1024, " MiB", 0)
            && half.NetworkText(1, false) == Display.Number(250 / 125000d, " Mb/s") && default(ProcessBranchMetric).NetworkText(1, false, " %", 1) == "—",
            "A branch total was not shown as a share, or lost its lower-bound mark or its value form.");
        Require(MainWindow.SplitCommand(" notepad.exe a b ") == ("notepad.exe", "a b") && MainWindow.SplitCommand("calc") == ("calc", "")
            && MainWindow.SplitCommand("\"C:\\Program Files\\x.exe\"  -v").Arguments == "-v"
            && MainWindow.SplitCommand("\"C:\\Program Files\\x.exe\"  -v").File.EndsWith("x.exe", StringComparison.Ordinal)
            && MainWindow.SplitCommand("%SystemRoot%").File.Length > 3 && !MainWindow.SplitCommand("%SystemRoot%").File.Contains('%'),
            "A typed command was split into the wrong file and arguments.");
    }
}

public sealed partial class MainWindow
{
    private readonly OverlappedPresenter windowPresenter = OverlappedPresenter.Create();
    private RectInt32? sessionBounds;
    private bool sessionMaximized, minimizeOnUse;
    // Null opens the view that was open at the last close.
    private DesktopView? startPage;
    private string? pendingResource, savedServices;
    private long pendingResourceUntil;

    /// <summary>Remembers the last bounds the window had while neither maximized nor minimized.</summary>
    private void TrackSessionBounds()
    {
        if (windowPresenter.State == OverlappedPresenterState.Minimized) return;
        // The small summary window is not the layout to restore next time; it keeps its own place.
        if (compactView) { monitorBounds = new RectInt32(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height); return; }
        sessionMaximized = windowPresenter.State == OverlappedPresenterState.Maximized;
        if (!sessionMaximized) sessionBounds = new RectInt32(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
    }

    /// <summary>Applies the saved session and returns the view that was open when the application closed.</summary>
    private DesktopView? RestoreSession()
    {
        var saved = SessionState.Read();
        if (SessionState.Numbers(saved.GetValueOrDefault("window")) is [int x, int y, int width, int height] && width >= 400 && height >= 300
            && DisplayArea.GetFromRect(new RectInt32(x, y, width, height), DisplayAreaFallback.None) is { } display) {
            var area = display.WorkArea;
            width = Math.Min(width, area.Width); height = Math.Min(height, area.Height);
            AppWindow.MoveAndResize(new RectInt32(Math.Clamp(x, area.X, area.X + area.Width - width), Math.Clamp(y, area.Y, area.Y + area.Height - height), width, height));
        }
        // Maximizing before the first activation is lost when the window is shown, so it runs right after it.
        // A hidden start has no activation yet; the first show applies it.
        if (saved.GetValueOrDefault("maximized") == "1") { maximizeOnReveal = true; if (!LaunchArguments.Parse(LaunchArguments.Current).Hidden) ShowDeferredMaximize(); }
        if (SessionState.Numbers(saved.GetValueOrDefault("interval")) is [int refresh and (250 or 2000 or 5000)]) SetRefreshInterval((uint)refresh);
        if (saved.TryGetValue("columns", out var layout)) processTable.Columns.Restore(layout);
        processTable.Columns.RestoreDisplay(saved.GetValueOrDefault("heat"), saved.GetValueOrDefault("values"));
        ProcessNames.Mode = ProcessNames.Parse(saved.GetValueOrDefault("name"));
        ProcessPanel.Enabled = ProcessPanel.Parse(saved.GetValueOrDefault(ProcessPanel.SessionKey));
        ProcessLeaks.Enabled = ProcessLeaks.Parse(saved.GetValueOrDefault(ProcessLeaks.SessionKey));
        RestoreFindSession(saved);
        var mode = saved.GetValueOrDefault("mode") switch { "active" => ProcessMode.Active, "tree" => ProcessMode.Tree, _ => ProcessMode.All };
        if (SessionState.Numbers(saved.GetValueOrDefault("sort")) is [int column, int reverse and (0 or 1)] && column >= 0 && column < processTable.Columns.Items.Count)
            model.RestoreProcessNavigation(mode, "", column, reverse == 1, null);
        else if (mode != ProcessMode.All) model.SetMode(mode);
        rangeSeconds = HistoryRange.Parse(saved.GetValueOrDefault("range"));
        historyPageShowsResources = saved.GetValueOrDefault("historypage") != HistoryPageAppsName;
        historyPagePeriodWanted = HistoryWindow.Parse(saved.GetValueOrDefault("historyperiod"));
        foreach (var (id, automatic) in GraphUx.ParseScales(saved.GetValueOrDefault("scales"))) performanceScales[id] = automatic;
        foreach (var (id, automatic) in GraphUx.ParseScales(saved.GetValueOrDefault("diskscales"))) diskTransferScales[id] = (automatic, 1_048_576d);
        if (SessionState.Numbers(saved.GetValueOrDefault("cpu")) is [int cpu and >= 0 and <= 2]) cpuMode = cpu;
        if (saved.GetValueOrDefault("top") == "1") windowPresenter.IsAlwaysOnTop = true;
        if (saved.GetValueOrDefault("tray") == "1") SetTrayEnabled(true);
        if (saved.GetValueOrDefault("closetray") == "1") SetCloseToTray(true);
        RestoreHotkey(saved.GetValueOrDefault("hotkey"));
        RestoreThresholds(saved); RestoreMonitor(saved);
        showKernelTimes = saved.GetValueOrDefault("kernel") == "1";
        // Services load on first visit, so their saved filter and sort wait until then.
        savedServices = saved.GetValueOrDefault("services");
        if (SessionState.Numbers(saved.GetValueOrDefault("apps")) is [int appColumn and >= 0 and not 1, int appReverse and (0 or 1)] && appColumn < GroupColumns.Length) { appSortColumn = appColumn; appSortDescending = appReverse == 1; }
        // Devices join the resource list over the first samples, so the saved one is picked up when it appears.
        if (saved.TryGetValue("resource", out var resource) && resource.Length > 0) { pendingResource = resource; pendingResourceUntil = Environment.TickCount64 + 5000; }
        model.RestoreDevices(saved.GetValueOrDefault(DeviceLayout.HiddenKey), saved.GetValueOrDefault(DeviceLayout.OrderKey));
        startPage = LaunchArguments.ViewFromName(saved.GetValueOrDefault("start", ""));
        minimizeOnUse = saved.GetValueOrDefault("minimize") == "1";
        SetStartupColumns(StartupColumnsFrom(saved.GetValueOrDefault("startup")));
        RestoreConnections(saved.GetValueOrDefault("connections"));
        RestoreRuleSession(saved.GetValueOrDefault(ProcessRules.SessionKey));
        return SessionState.StartView(saved);
    }

    private void SaveSession()
    {
        if (!SessionState.Enabled) return;
        // In Aplikace the model holds the application sort; the parked state is the one the Procesy view returns to.
        var parked = model.Mode == ProcessMode.Applications ? processNavigation : null;
        var mode = parked?.Mode ?? model.Mode;
        var values = new Dictionary<string, string> {
            ["view"] = CurrentViewArgument(), ["interval"] = model.Interval.ToString(CultureInfo.InvariantCulture),
            ["mode"] = mode == ProcessMode.Active ? "active" : mode == ProcessMode.Tree ? "tree" : "all",
            ["columns"] = processTable.Columns.Serialize(), ["heat"] = processTable.Columns.HeatText, ["values"] = processTable.Columns.PercentText, ["range"] = rangeSeconds.ToString(CultureInfo.InvariantCulture),
            ["cpu"] = cpuMode.ToString(CultureInfo.InvariantCulture), ["maximized"] = sessionMaximized || maximizeOnReveal ? "1" : "0",
            ["top"] = windowPresenter.IsAlwaysOnTop ? "1" : "0", ["tray"] = trayEnabled ? "1" : "0", ["kernel"] = showKernelTimes ? "1" : "0",
            ["apps"] = FormattableString.Invariant($"{appSortColumn},{(appSortDescending ? 1 : 0)}"),
            ["start"] = startPage is { } start ? LaunchArguments.ViewName(start) : "last", ["minimize"] = minimizeOnUse ? "1" : "0",
            ["startup"] = StartupColumnsText(startupColumns)
        };
        values["name"] = ProcessNames.Text(ProcessNames.Mode);
        SaveFindSession(values);
        values["connections"] = ConnectionTable.SessionText(connectionFilter, connectionsSortColumn, connectionsSortDescending);
        values[ProcessPanel.SessionKey] = ProcessPanel.Text(ProcessPanel.Enabled);
        values[ProcessLeaks.SessionKey] = ProcessLeaks.Text(ProcessLeaks.Enabled);
        DiskHealth.Save(values);
        historySettings.Save(values);
        values["historypage"] = historyPageShowsResources ? HistoryPageResourcesName : HistoryPageAppsName;
        values["historyperiod"] = historyPagePeriodWanted.ToString(CultureInfo.InvariantCulture);
        values["scales"] = GraphUx.ScalesText(performanceScales);
        values["diskscales"] = GraphUx.ScalesText(diskTransferScales.Select(pair => new KeyValuePair<string, bool>(pair.Key, pair.Value.Automatic)));
        if (servicesModel is { } services)
            values["services"] = FormattableString.Invariant($"{(int)services.Filter},{services.SortColumn},{(services.SortDescending ? 1 : 0)}");
        else if (savedServices is { Length: <= 32 } previous && !previous.AsSpan().ContainsAny('\r', '\n')) values["services"] = previous;
        if (selectedResource is { Id: { Length: > 0 and <= 200 } id } && !id.AsSpan().ContainsAny('\r', '\n')) values["resource"] = id;
        model.Devices.Layout.Save(values);
        if (model.Mode != ProcessMode.Applications || parked is not null)
            values["sort"] = FormattableString.Invariant($"{parked?.SortColumn ?? model.SortColumn},{((parked?.Descending ?? model.SortDescending) ? 1 : 0)}");
        if (sessionBounds is { } bounds) values["window"] = FormattableString.Invariant($"{bounds.X},{bounds.Y},{bounds.Width},{bounds.Height}");
        values["closetray"] = closeToTray ? "1" : "0"; values["hotkey"] = hotkeyChoice.Text;
        SaveRuleSession(values);
        values[SessionThresholds] = thresholds.Serialize(); SaveMonitor(values);
        SessionState.Save(values);
    }
}

/// <summary>Writes the small settings files in the user's NksTaskMgr folder.</summary>
internal static partial class SettingsFile
{
    /// <summary>
    /// Replaces the file through a temporary file and returns false when it could not. An elevated copy first opens the folder
    /// without delete sharing and refuses a junction: the user owns the folder, and swapping it during the move would let a
    /// standard-rights program place the file anywhere.
    /// </summary>
    internal static bool Write(string path, string text)
    {
        string folder = Path.GetDirectoryName(path)!;
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            Directory.CreateDirectory(folder);
            using var guard = Hold(folder);
            File.WriteAllText(temporary, text, new UTF8Encoding(false));
            File.Move(temporary, path, true);
            return true;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        finally {
            // Cleanup must not turn a saved file into a failed save.
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// For an elevated copy, opens the user's folder without delete sharing, so neither it nor a parent can be renamed or swapped
    /// for a junction while files in it change; throws when it already is a junction. Returns null for a standard copy.
    /// </summary>
    internal static Microsoft.Win32.SafeHandles.SafeFileHandle? Hold(string folder)
    {
        if (!LaunchArguments.IsElevated()) return null;
        var handle = CreateFile(folder, ListDirectory | ReadAttributes, ShareReadWrite, 0, OpenExisting, BackupSemantics | OpenReparsePoint, 0);
        if (!handle.IsInvalid && !File.GetAttributes(handle).HasFlag(FileAttributes.ReparsePoint)) return handle;
        handle.Dispose();
        throw new IOException("The folder is a link or cannot be opened: " + folder);
    }

    // Share access is only recorded for a handle with data access, so the folder is opened for listing.
    /// <summary>Appends UTF-8 text without following a link put in place of the file, which would let an elevated copy write where the link points.</summary>
    internal static void Append(string path, string text)
    {
        using var file = CreateFile(path, GenericWrite | ReadAttributes, ShareRead, 0, OpenAlways, OpenReparsePoint, 0);
        if (file.IsInvalid) throw new IOException("The file cannot be opened: " + path, System.Runtime.InteropServices.Marshal.GetHRForLastWin32Error());
        if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("The file is a link: " + path);
        using var stream = new FileStream(file, FileAccess.Write);
        stream.Seek(0, SeekOrigin.End);
        stream.Write(new UTF8Encoding(false).GetBytes(text));
    }

    private const uint ListDirectory = 0x1, ReadAttributes = 0x80, ShareReadWrite = 0x3, OpenExisting = 3, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    private const uint GenericWrite = 0x40000000, ShareRead = 0x1, OpenAlways = 4;

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    private static partial Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
}
