using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32.SafeHandles;
using NksTaskMgr.Native;
using Windows.Foundation;

namespace NksTaskMgr.WinUI;

/// <summary>What the side panel of the Processes view shows: one short line, or the facts of the selected process.</summary>
internal enum ProcessPanelContent { Empty, Process }

/// <summary>
/// The optional panel beside the process table: its switch, the rules for when and what it shows, the texts it composes
/// and the bounded history behind its two curves. Nothing here touches XAML.
/// </summary>
internal static class ProcessPanel
{
    internal const double Width = 300, MinimumWindowWidth = 900;
    internal const int HistoryCapacity = 60;
    internal const string SessionKey = "panel";
    private static bool enabled;

    /// <summary>The switch shared by the settings row and the view menu; a change raises <see cref="Changed"/> on the calling thread, which must be the UI thread.</summary>
    internal static bool Enabled {
        get => enabled;
        set { if (enabled == value) return; enabled = value; Changed?.Invoke(); }
    }
    internal static event Action? Changed;

    internal static string Title => Loc.T("Postranní panel procesu");
    internal static string Description => Loc.T("Vedle tabulky ukazuje údaje o vybraném procesu. V úzkém okně se skryje.");

    /// <summary>Reads the session value; only "1" switches the panel on.</summary>
    internal static bool Parse(string? text) => text == "1";
    internal static string Text(bool value) => value ? "1" : "0";

    /// <summary>The panel takes its column only in the Processes view, outside the settings page and in a window wide enough for it.</summary>
    internal static bool Shown(bool enabled, double windowWidth, DesktopView view, bool settingsOpen) =>
        enabled && !settingsOpen && view == DesktopView.Processes && windowWidth >= MinimumWindowWidth;

    /// <summary>Facts need exactly one selected row that is a single running process.</summary>
    internal static ProcessPanelContent Content(int selected, bool group, bool ended) =>
        selected == 1 && !group && !ended ? ProcessPanelContent.Process : ProcessPanelContent.Empty;

    /// <summary>True when facts read for <paramref name="read"/> still belong to the process the panel shows.</summary>
    internal static bool Applies(ProcessKey read, ProcessKey? shown) => shown == read;

    /// <summary>Accessible name of a fact: the label and the value as one phrase.</summary>
    internal static string FactName(string label, string value) => label + ": " + value;

    internal static string ParentText(string? name, uint pid) => (name is { Length: > 0 } ? name + " · " : "") + "PID " + pid.ToString(Loc.Culture);

    /// <summary>Accessible name of a curve; it carries the newest value because the panel shows no number beside the line.</summary>
    internal static string CurveName(string label, string value) => value.Length == 0 ? label : Loc.F("{0}, poslední hodnota {1}", label, value);

    /// <summary>Name of a mandatory integrity level from the last sub-authority of its SID; empty when the level was not read.</summary>
    internal static string IntegrityText(int rid) => rid switch {
        < 0 => "",
        < 0x1000 => Loc.T("Nedůvěryhodná"), < 0x2000 => Loc.T("Nízká"), < 0x2100 => Loc.T("Střední"), < 0x3000 => Loc.T("Střední plus"),
        < 0x4000 => Loc.T("Vysoká"), < 0x5000 => Loc.T("Systémová"), _ => Loc.T("Chráněná")
    };

    private static readonly ulong latestStart = (ulong)DateTime.MaxValue.ToFileTimeUtc();

    /// <summary>Local start time from a creation time in 100 ns units; null when the time is unknown or out of range.</summary>
    internal static DateTime? Started(ulong created100ns) =>
        created100ns > 0 && created100ns <= latestStart ? DateTime.FromFileTimeUtc((long)created100ns).ToLocalTime() : null;

    /// <summary>Runs off the UI thread: the facts unless the table already read them, and the integrity level.</summary>
    internal static (ProcessFacts.Facts Facts, int Integrity) Read(ProcessKey key, ProcessFacts.Facts? known)
    {
        try { return (known ?? ProcessFacts.Read(key), ProcessFacts.ReadIntegrity(key)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception) {
            return (known ?? new ProcessFacts.Facts(null, "", "", "", "", ""), -1);
        }
    }

    /// <summary>The newest <see cref="HistoryCapacity"/> samples of one curve. A sample without a value is kept as NaN and breaks the line.</summary>
    internal sealed class History
    {
        private readonly double[] values = new double[HistoryCapacity];
        private int first;
        internal int Count { get; private set; }
        internal double this[int index] => values[(first + index) % HistoryCapacity];
        internal double Last => Count == 0 ? double.NaN : this[Count - 1];

        internal void Clear() => first = Count = 0;

        internal void Add(double value)
        {
            values[(first + Count) % HistoryCapacity] = double.IsFinite(value) && value >= 0 ? value : double.NaN;
            if (Count == HistoryCapacity) first = (first + 1) % HistoryCapacity; else ++Count;
        }

        /// <summary>
        /// Outline for the shared graph drawing: one step per sample with the newest at the right edge, scaled from zero
        /// to the peak, and to <paramref name="floor"/> while the peak is lower.
        /// </summary>
        internal GraphShape Shape(double width, double height, double floor)
        {
            var figures = new List<GraphShape.Figure>();
            if (!(width > 0) || !(height > 0) || !(floor > 0) || !double.IsFinite(width + height + floor)) return new GraphShape(figures);
            double maximum = floor;
            for (int i = 0; i < Count; ++i) if (this[i] * 1.1 > maximum) maximum = this[i] * 1.1;
            double step = width / (HistoryCapacity - 1);
            var points = new List<Point>();
            Point start = default;
            bool open = false;
            void Close()
            {
                if (!open) return;
                figures.Add(new GraphShape.Figure(start, points.ToArray(), false));
                points.Clear(); open = false;
            }
            for (int i = 0; i < Count; ++i) {
                double value = this[i];
                if (double.IsNaN(value)) { Close(); continue; }
                var point = new Point(width - (Count - 1 - i) * step, height * (1 - Math.Clamp(value / maximum, 0, 1)));
                if (open) points.Add(point); else { start = point; open = true; }
            }
            Close();
            return new GraphShape(figures);
        }
    }

    internal static unsafe void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        const DesktopView processes = DesktopView.Processes;
        Require(Shown(true, MinimumWindowWidth, processes, false) && Shown(true, 1600, processes, false) && !Shown(false, 1600, processes, false)
            && !Shown(true, MinimumWindowWidth - .5, processes, false) && !Shown(true, 0, processes, false) && !Shown(true, double.NaN, processes, false)
            && !Shown(true, 1600, processes, true), "The panel did not follow its switch, the window width or the settings page.");
        foreach (var other in new[] { DesktopView.Performance, DesktopView.Services, DesktopView.Hardware, DesktopView.Applications, DesktopView.Users, DesktopView.Startup, DesktopView.AppHistory,
            DesktopView.Connections })
            Require(!Shown(true, 1600, other, false), "The panel was shown outside the Processes view.");

        const ProcessPanelContent empty = ProcessPanelContent.Empty, facts = ProcessPanelContent.Process;
        Require(Content(0, false, true) == empty && Content(1, false, false) == facts && Content(2, false, false) == empty
            && Content(1, true, false) == empty && Content(1, false, true) == empty && Content(64, false, false) == empty,
            "The panel showed facts for no row, several rows, a group or an ended process.");
        var key = new ProcessKey(new(1, 2), 42, GenerationKind.CreationTime, 7);
        var row = new ProcessRow(key);
        Require(Content(1, false, row.Ended) == facts, "A running row did not show its facts.");
        row.SetStatus(true, false, false);
        Require(Content(1, false, row.Ended) == empty, "An ended row kept its facts.");

        Require(Parse("1") && !Parse("0") && !Parse(null) && !Parse("") && !Parse("true") && !Parse(" 1") && !Parse("11")
            && Parse(Text(true)) && !Parse(Text(false)), "The panel switch did not survive the session or an unknown value switched it on.");
        Require(Parse(SessionState.Parse(["view=processes", "panel=1"]).GetValueOrDefault(SessionKey))
            && !Parse(SessionState.Parse(["panel=yes"]).GetValueOrDefault(SessionKey))
            && !Parse(SessionState.Parse(["view=processes"]).GetValueOrDefault(SessionKey)), "The session key of the panel was not read.");

        Require(Applies(key, key) && !Applies(key, null) && !Applies(key, key with { Generation = 8 }) && !Applies(key, key with { Pid = 43 })
            && !Applies(key, key with { Boot = new(1, 3) }), "Facts read for another process or generation were accepted.");

        Require(FactName("Štítek", "hodnota") == "Štítek: hodnota" && ParentText("parent.exe", 4321) == "parent.exe · PID " + 4321.ToString(Loc.Culture)
            && ParentText(null, 7) == "PID 7" && ParentText("", 7) == "PID 7", "A fact or the parent process was not composed into one text.");
        Require(CurveName("CPU", "") == "CPU" && CurveName("CPU", "12 %") == Loc.F("{0}, poslední hodnota {1}", "CPU", "12 %")
            && CurveName("CPU", "12 %").StartsWith("CPU", StringComparison.Ordinal) && CurveName("CPU", "12 %").EndsWith("12 %", StringComparison.Ordinal),
            "The accessible name of a curve lost its label or its newest value.");
        Require(IntegrityText(-1) == "" && IntegrityText(0) == Loc.T("Nedůvěryhodná") && IntegrityText(0x1000) == Loc.T("Nízká") && IntegrityText(0x2000) == Loc.T("Střední")
            && IntegrityText(0x2010) == Loc.T("Střední") && IntegrityText(0x2100) == Loc.T("Střední plus") && IntegrityText(0x3000) == Loc.T("Vysoká")
            && IntegrityText(0x4000) == Loc.T("Systémová") && IntegrityText(0x5000) == Loc.T("Chráněná"), "An integrity level got the wrong name.");
        var moment = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        Require(Started(0) is null && Started(ulong.MaxValue) is null && Started((ulong)moment.ToFileTimeUtc()) == moment.ToLocalTime(),
            "A creation time was not converted, or an impossible one was.");

        // TOKEN_MANDATORY_LABEL as Windows returns it: the SID pointer leads into the same buffer.
        byte* label = stackalloc byte[32];
        new Span<byte>(label, 32).Clear();
        *(byte**)label = label + 16; label[16] = 1; label[17] = 1; label[23] = 16; *(uint*)(label + 24) = 0x2000;
        Require(ProcessFacts.IntegrityRid(label, 28) == 0x2000 && ProcessFacts.IntegrityRid(label, 27) == -1 && ProcessFacts.IntegrityRid(label, 4) == -1,
            "The integrity level was not read from its label, or a cut label was accepted.");
        label[17] = 0;
        Require(ProcessFacts.IntegrityRid(label, 28) == -1, "A SID without sub-authorities gave an integrity level.");
        label[17] = 1; *(byte**)label = label + 64;
        Require(ProcessFacts.IntegrityRid(label, 28) == -1, "A SID outside the returned label was read.");
        *(byte**)label = null;
        Require(ProcessFacts.IntegrityRid(label, 28) == -1, "A label without a SID gave an integrity level.");

        var history = new History();
        Require(history.Count == 0 && double.IsNaN(history.Last) && history.Shape(118, 10, 1).Figures.Count == 0, "An empty history drew a line.");
        for (int i = 0; i < 100; ++i) history.Add(i);
        Require(history.Count == HistoryCapacity && history[0] == 40 && history.Last == 99, "The history kept more than its capacity or lost the newest samples.");
        var full = history.Shape(118, 10, 1);
        Require(full.Figures.Count == 1 && full.Figures[0].Points.Length == HistoryCapacity - 1 && full.Figures[0].Start.X == 0
            && full.Figures[0].Points[^1].X == 118 && full.Figures[0].Points[1].X == 4 && full.Figures[0].Points[^1].Y is > .9 and < .92
            && full.Figures[0].Points.All(point => point.Y >= 0 && point.Y <= 10) && full.Figures[0].Start.Y > full.Figures[0].Points[^1].Y,
            "A full history was not spread over the width with the newest sample on the right, or left the height.");
        history.Clear(); history.Add(5); history.Add(double.NaN); history.Add(-1); history.Add(5); history.Add(10);
        var broken = history.Shape(118, 10, 100);
        Require(history.Count == 5 && double.IsNaN(history[1]) && double.IsNaN(history[2]) && broken.Figures.Count == 2 && broken.Figures[0].Points.Length == 0
            && broken.Figures[0].Start.X == 110 && broken.Figures[1].Start.X == 116 && broken.Figures[1].Points is [{ X: 118, Y: 9 }] && broken.Figures[1].Start.Y == 9.5,
            "A missing sample did not break the line, or the floor of the scale was ignored.");
        history.Clear(); history.Add(0); history.Add(0);
        Require(history.Shape(118, 10, 1).Figures is [{ Start.Y: 10, Points: [{ Y: 10 }] }] && history.Shape(0, 10, 1).Figures.Count == 0
            && history.Shape(118, double.NaN, 1).Figures.Count == 0 && history.Shape(118, 10, 0).Figures.Count == 0,
            "A flat zero history left the baseline, or an impossible size drew a line.");
    }
}

internal static partial class ProcessFacts
{
    // TOKEN_MANDATORY_LABEL is a SID pointer with attributes, followed by the SID itself; the largest SID has 68 bytes.
    private const int LabelBytes = 96;

    /// <summary>
    /// Mandatory integrity level of the exact process generation: the last sub-authority of the label SID in its token,
    /// such as 0x2000 for medium. -1 when the process ended, was reused or its token cannot be read.
    /// </summary>
    internal static unsafe int ReadIntegrity(ProcessKey key)
    {
        using var process = Open(key);
        if (process is null || !OpenProcessToken(process, 8, out var token)) return -1;
        using (token) {
            byte* label = stackalloc byte[LabelBytes];
            return GetTokenInformation(token, 25, label, LabelBytes, out uint used) ? IntegrityRid(label, used) : -1;
        }
    }

    /// <summary>Last sub-authority of the SID a TOKEN_MANDATORY_LABEL points to; -1 unless the whole SID lies inside the returned bytes.</summary>
    internal static unsafe int IntegrityRid(byte* label, uint used)
    {
        if (used < (uint)sizeof(nint) + 8) return -1;
        byte* sid = *(byte**)label, end = label + used;
        // SID: revision, sub-authority count and a six-byte authority, then the four-byte sub-authorities.
        if (sid < label || sid > end - 8) return -1;
        int count = sid[1];
        if (count == 0 || sid + 8 + 4 * count > end) return -1;
        uint rid = *(uint*)(sid + 8 + 4 * (count - 1));
        return rid > int.MaxValue ? -1 : (int)rid;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetTokenInformation(SafeAccessTokenHandle token, int type, byte* value, uint length, out uint used);
}

/// <summary>A grid UI Automation can see. A plain Grid has no automation peer, so its name, id and landmark would stay hidden from screen readers.</summary>
internal sealed partial class AutomationRegion : Grid
{
    private readonly AutomationControlType type;

    internal AutomationRegion(AutomationControlType type) => this.type = type;

    protected override AutomationPeer OnCreateAutomationPeer() => new RegionPeer(this);

    private sealed partial class RegionPeer(AutomationRegion owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(AutomationRegion);
        protected override AutomationControlType GetAutomationControlTypeCore() => owner.type;
    }
}

public sealed partial class MainWindow
{
    private const double PanelCurveWidth = 208, PanelCurveHeight = 30;
    private readonly Grid processPanelHost = new();
    private readonly AutomationRegion processPanel = new(AutomationControlType.Group) { Visibility = Visibility.Collapsed },
        panelCpu = new(AutomationControlType.Image), panelMemory = new(AutomationControlType.Image);
    private readonly TextBlock panelEmpty = Label(Loc.T("Vyberte jeden proces."), 12, 0x95a4ad);
    private readonly StackPanel panelFacts = new() { Spacing = 12, Padding = new Thickness(12, 10, 12, 12) }, panelParentBlock = new() { Spacing = 3 };
    private readonly ScrollViewer panelScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Visibility = Visibility.Collapsed };
    private readonly Button panelParent = Button(""), panelEnd = Button(ActionTitle(ProcessActionCommand.Terminate)), panelDetails = Button(Loc.T("Podrobnosti"));
    private readonly TextBlock panelParentText = new() { FontSize = 12, FontFamily = UiTypography.Font, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock panelStarted = PanelValue(), panelUser = PanelValue(), panelIntegrity = PanelValue(), panelCommand = PanelValue();
    private readonly Microsoft.UI.Xaml.Shapes.Path panelCpuLine = new(), panelMemoryLine = new();
    private readonly ProcessPanel.History panelCpuHistory = new(), panelMemoryHistory = new();
    private ProcessRow? panelRow, panelParentRow;
    private (ProcessKey Key, ProcessFacts.Facts? Known)? panelWanted;
    private long panelSampledAt, panelSecond;
    private bool processPanelShown, panelReading, processPanelClosed;

    private static TextBlock PanelValue()
    {
        var text = Label("", 12, 0xe9eef0);
        text.TextWrapping = TextWrapping.Wrap; text.IsTextSelectionEnabled = true;
        return text;
    }

    /// <summary>Puts the panel beside the process workspace; its column has no width until <see cref="LayoutProcessPanel"/> shows it.</summary>
    private FrameworkElement BuildProcessPanelHost(FrameworkElement workspace)
    {
        processPanelHost.ColumnDefinitions.Add(new ColumnDefinition()); processPanelHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
        processPanelHost.Children.Add(workspace);
        // The separator is the left edge of the panel and the fill is the one behind the table rows.
        processPanel.Background = Display.Brush(0x171d21); processPanel.BorderBrush = Display.Brush(0x2c363d); processPanel.BorderThickness = new Thickness(1, 0, 0, 0);
        AutomationProperties.SetAutomationId(processPanel, "process-panel"); AutomationProperties.SetName(processPanel, Loc.T("Vybraný proces"));
        AutomationProperties.SetLandmarkType(processPanel, AutomationLandmarkType.Custom);
        AutomationProperties.SetLocalizedLandmarkType(processPanel, Loc.T("postranní panel"));
        panelEmpty.TextWrapping = TextWrapping.Wrap; panelEmpty.Margin = new Thickness(12, 12, 12, 0); panelEmpty.VerticalAlignment = VerticalAlignment.Top;
        AutomationProperties.SetAutomationId(panelEmpty, "process-panel-empty");
        processPanel.Children.Add(panelEmpty);

        void Fact(Panel block, string label, FrameworkElement value, string id)
        {
            var caption = Label(label, 11, 0x95a4ad);
            // The value carries the label in its accessible name, so a screen reader would read the caption twice.
            AutomationProperties.SetAccessibilityView(caption, AccessibilityView.Raw);
            AutomationProperties.SetAutomationId(value, id);
            block.Children.Add(caption); block.Children.Add(value); panelFacts.Children.Add(block);
        }
        panelParent.Content = panelParentText; panelParent.Height = 26; panelParent.Padding = new Thickness(8, 0, 8, 0);
        panelParent.HorizontalAlignment = HorizontalAlignment.Left; panelParent.IsEnabled = false;
        AutomationProperties.SetHelpText(panelParent, Loc.T("Zobrazit nadřazený proces v procesech"));
        ToolTipService.SetToolTip(panelParent, Loc.T("Zobrazit nadřazený proces v procesech"));
        panelParent.Click += (_, _) => {
            if (panelRow is not { } child || VerifiedParent(child, child.ParentPid) is not { } parent) { RefreshProcessPanel(); return; }
            if (slotsByRow.ContainsKey(parent)) { SelectProcess(parent); FocusViewList(false, FocusState.Programmatic); }
            else RevealProcess(parent);
        };
        // A disabled button shows no tooltip, so the block around it says why the parent cannot be shown.
        panelParentBlock.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Fact(panelParentBlock, Loc.T("Nadřazený proces"), panelParent, "process-panel-parent");
        Fact(new StackPanel { Spacing = 3 }, Loc.T("Spuštěno"), panelStarted, "process-panel-started");
        Fact(new StackPanel { Spacing = 3 }, Loc.T("Uživatel"), panelUser, "process-panel-user");
        Fact(new StackPanel { Spacing = 3 }, Loc.T("Úroveň integrity"), panelIntegrity, "process-panel-integrity");
        panelCommand.MaxLines = 6; panelCommand.IsTabStop = true;
        Fact(new StackPanel { Spacing = 3 }, Loc.T("Příkazový řádek"), panelCommand, "process-panel-command");

        var curves = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        curves.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) }); curves.ColumnDefinitions.Add(new ColumnDefinition());
        void Curve(int line, string label, AutomationRegion region, Microsoft.UI.Xaml.Shapes.Path path, ResourceKind kind, string id)
        {
            curves.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var caption = Label(label, 11, 0x95a4ad); caption.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetAccessibilityView(caption, AccessibilityView.Raw);
            path.Stroke = Display.Brush(Display.ResourceColor(kind)); path.StrokeThickness = 1.6; path.StrokeLineJoin = Microsoft.UI.Xaml.Media.PenLineJoin.Round;
            path.Width = PanelCurveWidth; path.Height = PanelCurveHeight; path.VerticalAlignment = VerticalAlignment.Top;
            // The hairline under the curve is its zero line.
            region.Width = PanelCurveWidth; region.Height = PanelCurveHeight + 1; region.HorizontalAlignment = HorizontalAlignment.Left;
            region.BorderBrush = Display.Brush(0x2c363d); region.BorderThickness = new Thickness(0, 0, 0, 1);
            region.Children.Add(path);
            AutomationProperties.SetAutomationId(region, id); AutomationProperties.SetName(region, label);
            Grid.SetRow(caption, line); Grid.SetRow(region, line); Grid.SetColumn(region, 1);
            curves.Children.Add(caption); curves.Children.Add(region);
        }
        Curve(0, "CPU", panelCpu, panelCpuLine, ResourceKind.Cpu, "process-panel-cpu");
        Curve(1, Loc.T("Paměť"), panelMemory, panelMemoryLine, ResourceKind.Memory, "process-panel-memory");
        panelFacts.Children.Add(curves);

        var commands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var button in new[] { panelEnd, panelDetails }) { button.Height = 28; button.IsEnabled = false; commands.Children.Add(button); }
        AutomationProperties.SetAutomationId(panelEnd, "process-panel-end"); AutomationProperties.SetName(panelEnd, Loc.T("Ukončit vybraný proces"));
        AutomationProperties.SetAutomationId(panelDetails, "process-panel-details"); AutomationProperties.SetName(panelDetails, Loc.T("Podrobnosti vybraného procesu"));
        panelEnd.Click += async (_, _) => {
            if (runTaskOpen || shortcutsOpen || serviceActionBusy || userActionBusy || processActionBusy) return;
            try {
                RefreshProcessActions();
                if (processPanelShown && panelRow is { } row && ReferenceEquals(SelectedProcess, row) && processList.SelectedItems.Count == 1 && processActionsButton.IsEnabled)
                    await StartProcessActionAsync(ProcessActionCommand.Terminate);
            } catch (COMException) {
                // Another dialog was open; the action reports what it could and a second dialog would fail the same way.
            }
        };
        panelDetails.Click += (_, _) => InvokeContextButton(processDetailsButton);
        panelFacts.Children.Add(commands);
        panelScroll.Content = panelFacts; processPanel.Children.Add(panelScroll);
        Grid.SetColumn(processPanel, 1); processPanelHost.Children.Add(processPanel);

        root.SizeChanged += (_, _) => LayoutProcessPanel();
        ProcessPanel.Changed += LayoutProcessPanel;
        Closed += (_, _) => { processPanelClosed = true; ProcessPanel.Changed -= LayoutProcessPanel; };
        return processPanelHost;
    }

    /// <summary>
    /// Gives the panel its column or takes it away after the switch, the window width, the view or the settings page
    /// changed. A hidden panel keeps no selection, so nothing is read or drawn for it.
    /// </summary>
    private void LayoutProcessPanel()
    {
        bool shown = !processPanelClosed && ProcessPanel.Shown(ProcessPanel.Enabled, root.ActualWidth, view, settingsOpen);
        if (shown == processPanelShown) return;
        processPanelShown = shown;
        processPanelHost.ColumnDefinitions[1].Width = new GridLength(shown ? ProcessPanel.Width : 0);
        SetVisible(processPanel, shown);
        // The line for an empty list stays centred over the table.
        processEmpty.Margin = new Thickness(24, 30, 24 + (shown ? ProcessPanel.Width : 0), 0);
        if (shown) RefreshProcessPanel(); else ClearProcessPanel();
    }

    private void ClearProcessPanel()
    {
        if (panelRow is null) return;
        panelRow = panelParentRow = null; panelWanted = null; panelSampledAt = 0;
        panelCpuHistory.Clear(); panelMemoryHistory.Clear();
    }

    /// <summary>
    /// Follows the selection and, once per process frame, the running time, the parent and the two curves. The facts that
    /// need a process handle are read once per selected process, off the UI thread.
    /// </summary>
    private void RefreshProcessPanel()
    {
        if (!processPanelShown) return;
        int selected = processList.SelectedItems.Count;
        var row = selected == 1 ? SelectedProcess : null;
        bool facts = row is not null
            && ProcessPanel.Content(selected, model.Mode == ProcessMode.Applications, !model.IsCurrent(row)) == ProcessPanelContent.Process;
        SetVisible(panelEmpty, !facts); SetVisible(panelScroll, facts);
        if (!facts || row is null) { ClearProcessPanel(); return; }

        bool changed = !ReferenceEquals(row, panelRow);
        if (changed) {
            panelRow = row; panelSampledAt = 0; panelCpuHistory.Clear(); panelMemoryHistory.Clear();
            panelParentRow = VerifiedParent(row, row.ParentPid);
            // The table may already have read the user and the command line of this row; only the integrity level is then missing.
            if (row.Queried is { } known) ShowPanelFacts(known, null);
            else {
                string loading = Loc.T("Načítám…");
                SetPanelFact(panelUser, Loc.T("Uživatel"), loading); SetPanelFact(panelCommand, Loc.T("Příkazový řádek"), loading);
                panelCommand.FontFamily = UiTypography.Font; SetToolTip(panelCommand, null);
            }
            SetPanelFact(panelIntegrity, Loc.T("Úroveň integrity"), Loc.T("Načítám…"));
            panelWanted = (row.Key, row.Queried); ReadProcessPanelFacts();
        }

        bool parentRuns = panelParentRow is { } candidate && model.IsCurrent(candidate);
        if (changed || parentRuns != panelParent.IsEnabled) {
            string parent = row.ParentPid == 0 ? Loc.T("Nedostupné") : ProcessPanel.ParentText(parentRuns ? panelParentRow!.Name : null, row.ParentPid);
            if (panelParentText.Text != parent) { panelParentText.Text = parent; AutomationProperties.SetName(panelParent, ProcessPanel.FactName(Loc.T("Nadřazený proces"), parent)); }
            SetEnabled(panelParent, parentRuns);
            SetToolTip(panelParentBlock, parentRuns || row.ParentPid == 0 ? null : Loc.T("Nadřazený proces už neběží."));
        }

        long second = Environment.TickCount64 / 1000;
        if (changed || second != panelSecond) {
            panelSecond = second;
            SetPanelFact(panelStarted, Loc.T("Spuštěno"), ProcessPanel.Started(row.Created100ns) is { } started ? ProcessDetailsView.StartedText(started) : Loc.T("Nedostupné"));
        }

        long time = model.ProcessTime;
        if (time > 0 && time != panelSampledAt) {
            if (panelSampledAt != 0 && time - panelSampledAt > MonitorModel.GapAfterNs) { panelCpuHistory.Add(double.NaN); panelMemoryHistory.Add(double.NaN); }
            panelSampledAt = time;
            panelCpuHistory.Add(!row.Stale && row.Cpu.State == SampleState.Valid ? row.Cpu.Value : double.NaN);
            panelMemoryHistory.Add(row.Stale ? double.NaN : row.WorkingBytes);
            double cpu = panelCpuHistory.Last, memory = panelMemoryHistory.Last;
            DrawPanelCurve(panelCpu, panelCpuLine, panelCpuHistory, 10, "CPU", double.IsNaN(cpu) ? "" : Display.Number(cpu, " %"));
            DrawPanelCurve(panelMemory, panelMemoryLine, panelMemoryHistory, 1048576, Loc.T("Paměť"), double.IsNaN(memory) ? "" : Display.Bytes((ulong)memory));
        }

        SetEnabled(panelEnd, processActionsButton.IsEnabled);
        SetEnabled(panelDetails, processDetailsButton.IsEnabled);
    }

    private static void SetPanelFact(TextBlock block, string label, string value)
    {
        if (block.Text == value) return;
        block.Text = value; AutomationProperties.SetName(block, ProcessPanel.FactName(label, value));
    }

    /// <summary>Draws one curve through the shared graph outline; the floor keeps a nearly idle value from filling the height.</summary>
    private static void DrawPanelCurve(AutomationRegion region, Microsoft.UI.Xaml.Shapes.Path line, ProcessPanel.History history, double floor, string label, string value)
    {
        line.Data = GraphShape.ToGeometry(history.Shape(PanelCurveWidth, PanelCurveHeight, floor));
        string name = ProcessPanel.CurveName(label, value);
        if (AutomationProperties.GetName(region) != name) AutomationProperties.SetName(region, name);
    }

    /// <summary>Shows the facts read for the selected process; a null integrity level leaves that fact as it is.</summary>
    private void ShowPanelFacts(ProcessFacts.Facts facts, int? integrity)
    {
        string hidden = RunningElevated ? Loc.T("Nedostupné") : Loc.T("Nedostupné bez práv správce");
        string command = GlobalObjectSearchText.Flat(facts.CommandLine, 2048);
        SetPanelFact(panelUser, Loc.T("Uživatel"), facts.User.Length > 0 ? facts.User : hidden);
        SetPanelFact(panelCommand, Loc.T("Příkazový řádek"), command.Length > 0 ? command : hidden);
        panelCommand.FontFamily = command.Length > 0 ? UiTypography.Mono : UiTypography.Font;
        SetToolTip(panelCommand, command.Length > 0 ? command : null);
        if (integrity is { } level) SetPanelFact(panelIntegrity, Loc.T("Úroveň integrity"), ProcessPanel.IntegrityText(level) is { Length: > 0 } name ? name : hidden);
    }

    /// <summary>
    /// Reads the facts of the newest wanted process. One read runs at a time; a selection made meanwhile is read next, and
    /// a result is shown only while its process is still the one in the panel.
    /// </summary>
    private async void ReadProcessPanelFacts()
    {
        if (panelReading) return;
        panelReading = true;
        try {
            while (panelWanted is { } wanted && !processPanelClosed) {
                panelWanted = null;
                var (facts, integrity) = await Task.Run(() => ProcessPanel.Read(wanted.Key, wanted.Known));
                if (processPanelClosed) return;
                if (processPanelShown && ProcessPanel.Applies(wanted.Key, panelRow?.Key)) ShowPanelFacts(facts, integrity);
            }
        } catch (Exception error) when (error is COMException or InvalidOperationException) {
            // The window is closing under the read; there is nothing left to show the facts in.
        } finally { panelReading = false; }
    }
}
