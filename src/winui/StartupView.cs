using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

internal sealed class StartupRow(StartupEntry entry, string? packageTitle = null, bool policy = false)
{
    internal StartupEntry Entry { get; } = entry;
    internal TextBlock? PublisherLabel { get; set; }
    internal TextBlock? RunningLabel { get; set; }
    /// <summary>The program the item starts is no longer on a local disk; read off the UI thread when the list loads.</summary>
    internal bool TargetMissing { get; set; }
    /// <summary>The switch of the row as it is drawn now; an earlier one, left over from a redraw, no longer speaks for the row.</summary>
    internal ToggleSwitch? Switch { get; set; }
    /// <summary>Key of the row's pin and note: where the item lives and its name, neither of them a translated text.</summary>
    internal string NoteKey { get; } = RowNotes.StartupKey(entry.Source, entry.Name);
    internal RowNote Note { get; set; } = RowNote.None;
    /// <summary>Usage measured by Windows at the last sign-in; null when nothing was measured or could be read.</summary>
    internal StartupImpact.Usage? Measured { get; set; }
    internal StartupImpact.Level? Impact => Measured?.Level;
    /// <summary>PIDs of running processes started from the item's file, refreshed while the view is open.</summary>
    internal uint[] Running { get; set; } = [];
    internal string RunningText => Entry.Target.Length == 0 ? "" : Running.Length == 0 ? Loc.T("Ne") : Loc.T("Ano");
    internal string TypeText => Entry.Source switch {
        StartupSource.UserFolder or StartupSource.CommonFolder => Loc.T("Složka"), StartupSource.ScheduledTask => Loc.T("Naplánovaná úloha"),
        StartupSource.PackagedApp => Loc.T("Aplikace z obchodu"), _ => Loc.T("Registr") };
    /// <summary>When the item was disabled, from the FILETIME Windows stores in its StartupApproved value; empty when unknown.</summary>
    // The last FILETIME that DateTime accepts (31 December 9999); any program of the user can write the registry value.
    private const ulong LastFileTime = 2650467743999999999;
    internal string DisabledTime => Entry.State == StartupState.Disabled && Entry.ChangedFileTime is > 0 and <= LastFileTime
        ? DateTime.FromFileTimeUtc((long)Entry.ChangedFileTime).ToLocalTime().ToString("g", Loc.Culture) : "";
    /// <summary>
    /// Run, Run32 and Startup folder items switch through StartupApproved like Windows, scheduled tasks through Task Scheduler and
    /// packaged apps through their stored startup task state; RunOnce items and states set by policy cannot be switched.
    /// </summary>
    internal bool Switchable => !policy && Entry.Source is StartupSource.UserRun or StartupSource.UserFolder or StartupSource.MachineRun
        or StartupSource.MachineRun32 or StartupSource.CommonFolder or StartupSource.ScheduledTask or StartupSource.PackagedApp;
    internal bool Policy => policy;
    /// <summary>Windows runs the item once and removes it, so there is no state to switch.</summary>
    internal bool OneShot => Entry.State == StartupState.RunOnce
        || Entry.Source is StartupSource.UserRunOnce or StartupSource.MachineRunOnce or StartupSource.MachineRunOnce32;
    /// <summary>Machine-wide items need an administrator; a standard user is offered a restart through UAC.</summary>
    internal bool NeedsAdministrator => Entry.Source is StartupSource.MachineRun or StartupSource.MachineRun32 or StartupSource.CommonFolder;
    internal string Title => packageTitle ?? (Entry.Name.Length == 0 ? Loc.T("(výchozí hodnota)")
        : Entry.Source == StartupSource.ScheduledTask ? TaskTitle(Entry.Name)
        : Entry.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? Entry.Name[..^4] : Entry.Name);
    /// <summary>Leaf name of a scheduled task without the "-S-1-5-..." account SID that per-user tasks such as OneDrive's carry.</summary>
    internal static string TaskTitle(string path)
    {
        string name = path[(path.LastIndexOf('\\') + 1)..];
        int sid = name.IndexOf("-S-1-5-", StringComparison.Ordinal);
        return sid > 0 && name.AsSpan(sid + 7).IndexOfAnyExcept("0123456789-") < 0 ? name[..sid] : name;
    }
    internal string ImpactText => Entry.State != StartupState.Enabled ? Loc.T("Žádný") : Impact switch {
        StartupImpact.Level.High => Loc.T("Vysoký"), StartupImpact.Level.Medium => Loc.T("Střední"), StartupImpact.Level.Low => Loc.T("Nízký"),
        _ => Loc.T("Neměřeno") };
    internal string StateText => Entry.State switch {
        StartupState.Enabled => Loc.T("Povoleno"), StartupState.Disabled => Loc.T("Zakázáno"), _ => Loc.T("Jednorázově")
    };
    internal string StateDetail => Entry.State switch {
        StartupState.Disabled when DisabledTime.Length > 0 => Loc.F("Zakázáno {0}", DisabledTime),
        StartupState.RunOnce => Loc.T("Spustí se jednou při příštím přihlášení a Windows položku pak odstraní."),
        _ => StateText
    };
    internal string Scope => Entry.Source switch {
        StartupSource.UserRun or StartupSource.UserRunOnce or StartupSource.UserFolder => Loc.T("Uživatel"),
        StartupSource.ScheduledTask => Loc.T("Naplánovaná úloha"), StartupSource.PackagedApp => Loc.T("Aplikace z obchodu"), _ => Loc.T("Celý počítač") };
}

/// <summary>Startup tasks that packaged apps declare in their manifest, with the state Windows keeps for the current user.</summary>
internal static class PackagedStartup
{
    private const string StateRoot = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
    internal sealed record Item(StartupEntry Entry, string Title, bool Policy);

    /// <summary>Reads every package of the current user; slow enough to run off the UI thread.</summary>
    internal static List<Item> Read()
    {
        var result = new List<Item>();
        IEnumerable<Windows.ApplicationModel.Package> packages;
        try { packages = new Windows.Management.Deployment.PackageManager().FindPackagesForUser(string.Empty); }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or UnauthorizedAccessException) { return result; }
        foreach (var package in packages) {
            string root, family, name;
            try {
                if (package is null) continue;
                if (package.IsFramework || package.IsResourcePackage) continue;
                root = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041) ? package.InstalledPath : package.InstalledLocation.Path;
                family = package.Id.FamilyName; name = package.DisplayName;
            } catch (Exception error) when (error is System.Runtime.InteropServices.COMException or FileNotFoundException or UnauthorizedAccessException) { continue; }
            foreach (var (taskId, enabledByDefault, executable, display) in Manifest(Path.Combine(root, "AppxManifest.xml"))) {
                int? state = null;
                try {
                    using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"{StateRoot}\{family}\{taskId}");
                    state = key?.GetValue("State") as int?;
                } catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
                bool enabled = state is null ? enabledByDefault : state is 2 or 4;
                string target = executable.Length > 0 ? Path.Combine(root, executable) : "";
                string title = display.Length > 0 && !display.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) ? display : name;
                result.Add(new(new StartupEntry(StartupSource.PackagedApp, enabled ? StartupState.Enabled : StartupState.Disabled, 0,
                    family + "!" + taskId, target, family, target), title, state is 3 or 4));
            }
        }
        return result;
    }

    /// <summary>The windows.startupTask extensions of one manifest: task id, default state, executable and display name.</summary>
    internal static List<(string TaskId, bool Enabled, string Executable, string Display)> Manifest(string path)
    {
        var tasks = new List<(string, bool, string, string)>();
        try {
            using var stream = File.OpenRead(path);
            Read(System.Xml.XmlReader.Create(stream, new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null }), tasks);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException) { }
        return tasks;
    }

    internal static void Read(System.Xml.XmlReader reader, List<(string, bool, string, string)> tasks)
    {
        string application = "", extension = "";
        using (reader) {
            while (reader.Read()) {
                if (reader.NodeType != System.Xml.XmlNodeType.Element) continue;
                if (reader.LocalName == "Application") application = reader.GetAttribute("Executable") ?? "";
                else if (reader.LocalName == "Extension") extension = reader.GetAttribute("Category") == "windows.startupTask" ? reader.GetAttribute("Executable") ?? application : "";
                else if (reader.LocalName == "StartupTask" && reader.GetAttribute("TaskId") is { Length: > 0 and <= 255 } id
                    && id.IndexOfAny(['\\', '/']) < 0)
                    tasks.Add((id, string.Equals(reader.GetAttribute("Enabled"), "true", StringComparison.OrdinalIgnoreCase),
                        extension.Length > 0 ? extension : application, reader.GetAttribute("DisplayName") ?? ""));
            }
        }
    }

    /// <summary>Writes the state Windows reads at sign-in (1 disabled by the user, 2 enabled); returns zero or the Windows error.</summary>
    internal static uint SetEnabled(string name, bool enabled)
    {
        int split = name.IndexOf('!');
        if (split <= 0 || split == name.Length - 1 || name.IndexOf('\\') >= 0) return 87;
        try {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"{StateRoot}\{name[..split]}\{name[(split + 1)..]}");
            key.SetValue("State", enabled ? 2 : 1, Microsoft.Win32.RegistryValueKind.DWord);
            return 0;
        } catch (UnauthorizedAccessException) { return 5; }
        catch (Exception error) when (error is IOException or System.Security.SecurityException) { return 1359; }
    }
}

/// <summary>The startup impact Windows measures at sign-in and keeps under wdi\\LogFiles\\StartupInfo, readable by administrators only.</summary>
internal static class StartupImpact
{
    internal enum Level { Low, Medium, High }

    /// <summary>CPU time and disk bytes one image used during the measured sign-in, summed over all its starts.</summary>
    internal readonly record struct Usage(double CpuMicroseconds, double DiskBytes)
    {
        internal Level Level => Classify(CpuMicroseconds, DiskBytes);
        internal string CpuText => Display.Number(CpuMicroseconds / 1000, " ms", 0);
        internal string DiskText => Display.Bytes((ulong)DiskBytes);
    }

    /// <summary>Microsoft's thresholds: high above 1 s CPU or 3 MB disk, medium above 300 ms or 300 KB.</summary>
    internal static Level Classify(double cpuMicroseconds, double diskBytes) =>
        cpuMicroseconds > 1_000_000 || diskBytes > 3_000_000 ? Level.High : cpuMicroseconds > 300_000 || diskBytes > 300_000 ? Level.Medium : Level.Low;

    /// <summary>Usage by image path from the newest measurement of the current user; null when the folder cannot be read.</summary>
    internal static Dictionary<string, Usage>? Read()
    {
        try {
            string? sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
            var folder = new DirectoryInfo(Path.Combine(Environment.SystemDirectory, @"wdi\LogFiles\StartupInfo"));
            if (sid is null) return null;
            var newest = folder.GetFiles(sid + "_StartupInfo*.xml").OrderByDescending(file => file.LastWriteTimeUtc).FirstOrDefault();
            if (newest is null || newest.Length > 4 * 1024 * 1024) return [];
            using var stream = newest.OpenRead();
            return Parse(System.Xml.XmlReader.Create(stream, new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null }));
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException or System.Security.SecurityException) { return null; }
    }

    internal static Dictionary<string, Usage> Parse(System.Xml.XmlReader reader)
    {
        var cpu = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase); var disk = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        string? process = null;
        using (reader) {
            reader.MoveToContent();
            while (!reader.EOF) {
                if (reader.NodeType != System.Xml.XmlNodeType.Element) { reader.Read(); continue; }
                if (reader.LocalName == "Process") process = reader.GetAttribute("Name");
                if (process is null || reader.LocalName is not ("CpuUsage" or "DiskUsage")) { reader.Read(); continue; }
                string units = reader.GetAttribute("Units") ?? ""; bool isCpu = reader.LocalName == "CpuUsage";
                // ReadElementContentAsString leaves the reader on the next node, which the loop must not skip.
                if (!double.TryParse(reader.ReadElementContentAsString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)) continue;
                if (isCpu) value *= units == "ms" ? 1000 : units == "s" ? 1_000_000 : 1;
                var target = isCpu ? cpu : disk;
                // One image can start several times; the impact counts all of them.
                target[process] = target.GetValueOrDefault(process) + value;
            }
        }
        return cpu.Keys.Union(disk.Keys, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(path => path, path => new Usage(cpu.GetValueOrDefault(path), disk.GetValueOrDefault(path)), StringComparer.OrdinalIgnoreCase);
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(StartupRow.TaskTitle(@"\OneDrive Startup Task-S-1-5-21-1111111111-2222222222-3333333333-1001") == "OneDrive Startup Task"
            && StartupRow.TaskTitle(@"\A\Sync-S-1-5-x") == "Sync-S-1-5-x" && StartupRow.TaskTitle("Plain") == "Plain", "A scheduled task title kept the account SID.");
        string system = Environment.SystemDirectory;
        Require(!MainWindow.LocalFile(@"\\s\x\a.exe") && !MainWindow.LocalFile("C:a") && !MainWindow.LocalFile(@"C:\nks-missing\a.exe")
            && !MainWindow.LocalFile(system.Replace('\\', '/') + "/cmd.exe") && !MainWindow.LocalFile(system + @"\cmd.exe ")
            && MainWindow.LocalFile(Path.Combine(system, "cmd.exe")), "Startup paths were not limited to local files.");
        // Creating links needs Developer Mode or the symbolic link privilege; without either this part is skipped. 192.0.2.1 is a documentation address.
        string folder = Path.Combine(Path.GetTempPath(), "nks-link-" + Guid.NewGuid().ToString("N"));
        try {
            Directory.CreateDirectory(folder);
            Directory.CreateSymbolicLink(Path.Combine(folder, "share"), @"\\192.0.2.1\share");
            Directory.CreateSymbolicLink(Path.Combine(folder, "hop"), Path.Combine(folder, "share"));
            Directory.CreateSymbolicLink(Path.Combine(folder, "system"), system);
            Require(!MainWindow.LocalFile(Path.Combine(folder, "share", "a.exe")) && !MainWindow.LocalFile(Path.Combine(folder, "hop", "a.exe"))
                && MainWindow.LocalFile(Path.Combine(folder, "system", "cmd.exe")), "A symbolic link to a share counted as a local file, or a local one did not.");
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally {
            foreach (string name in new[] { "hop", "share", "system" })
                try { Directory.Delete(Path.Combine(folder, name)); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            try { Directory.Delete(folder); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        // The element layout of a real measurement file; the parent and command line elements must not count.
        const string sample = "<StartupData IntervalStartMs=\"0\" IntervalEndMs=\"120000\"><Process Name=\"C:\\A\\a.exe\"><StartTime>1</StartTime>"
            + "<CommandLine>a.exe</CommandLine><ParentPID>4</ParentPID><ParentStartTime>1</ParentStartTime><ParentName>C:\\Windows\\explorer.exe</ParentName>"
            + "<DiskUsage Units=\"bytes\">10240</DiskUsage><CpuUsage Units=\"us\">113798</CpuUsage></Process>"
            + "<Process Name=\"C:\\B\\b.exe\"><DiskUsage Units=\"bytes\">4000000</DiskUsage><CpuUsage Units=\"us\">1</CpuUsage></Process>"
            + "<Process Name=\"c:\\a\\A.EXE\"><DiskUsage Units=\"bytes\">0</DiskUsage><CpuUsage Units=\"us\">300000</CpuUsage></Process></StartupData>";
        var parsed = Parse(System.Xml.XmlReader.Create(new StringReader(sample)));
        Require(parsed.Count == 2 && parsed[@"C:\A\a.exe"].Level == Level.Medium && parsed[@"c:\b\B.exe"].Level == Level.High, "Startup impact was not parsed.");
        Require(parsed[@"C:\A\a.exe"] == new Usage(413_798, 10_240) && parsed[@"C:\B\b.exe"] == new Usage(1, 4_000_000),
            "The measured CPU time or disk bytes at startup were not summed per image.");
        Require(parsed[@"C:\A\a.exe"].CpuText == "414 ms" && new Usage(0, 512).DiskText == Display.Bytes(512) && new Usage(0, 0).CpuText == "0 ms",
            "The startup CPU time was not shown in milliseconds.");
        Require(Classify(1_000_000, 0) == Level.Medium && Classify(1_000_001, 0) == Level.High && Classify(0, 3_000_000) == Level.Medium
            && Classify(0, 3_000_001) == Level.High && Classify(300_000, 300_000) == Level.Low && Classify(300_001, 0) == Level.Medium
            && Classify(0, 300_001) == Level.Medium, "Startup impact thresholds changed.");
        Level Impact(string units, string cpu) => Parse(System.Xml.XmlReader.Create(new StringReader(
            "<D><Process Name=\"x.exe\"><CpuUsage Units=\"" + units + "\">" + cpu + "</CpuUsage></Process></D>")))["x.exe"].Level;
        Require(Impact("ms", "400") == Level.Medium && Impact("ms", "250") == Level.Low && Impact("s", "2") == Level.High && Impact("s", "0.5") == Level.Medium,
            "Startup CPU units were not converted to microseconds.");
        var tasks = new List<(string, bool, string, string)>();
        PackagedStartup.Read(System.Xml.XmlReader.Create(new StringReader("<Package><Applications><Application Id=\"App\" Executable=\"app.exe\"><Extensions>"
            + "<Extension Category=\"windows.startupTask\" Executable=\"bin\\run.exe\"><StartupTask TaskId=\"Login\" Enabled=\"false\" DisplayName=\"Run\"/></Extension>"
            + "<Extension Category=\"windows.startupTask\"><StartupTask TaskId=\"Second\" Enabled=\"true\"/></Extension>"
            + "<Extension Category=\"windows.startupTask\"><StartupTask TaskId=\"..\\x\" Enabled=\"true\"/></Extension>"
            + "</Extensions></Application></Applications></Package>")), tasks);
        Require(tasks is [("Login", false, @"bin\run.exe", "Run"), ("Second", true, "app.exe", "")], "Package startup tasks were not read.");
    }
}

public sealed partial class MainWindow
{
    private readonly Button startupNav = Button(Loc.T("Spuštění")), startupReload = Button(Loc.T("Obnovit")), startupInfo = Button("ⓘ"),
        startupToggle = Button(Loc.T("Vypnout")), startupOpen = Button(Loc.T("Otevřít umístění")), startupElevate = Button(Loc.T("Spustit jako správce"));
    private readonly Grid startupPage = new();
    private readonly ListView startupList = new() { SelectionMode = ListViewSelectionMode.Single, Padding = new Thickness(0), BorderThickness = new Thickness(0) };
    private readonly TextBlock startupCount = Label("", 11, 0x95a4ad), startupStatus = Label("", 11, 0x95a4ad), startupEmpty = Label(Loc.T("Načítám položky po spuštění…"), 12, 0x95a4ad);
    private readonly Image startupDetailIcon = new() { Width = 32, Height = 32 };
    private readonly TextBlock startupDetailTitle = Label("", 16, 0xe9eef0), startupDetailState = Label("", 12, 0x95a4ad);
    private readonly StackPanel startupFacts = new() { Spacing = 10 };
    private readonly Grid startupDetail = new() { RowSpacing = 12, Padding = new Thickness(16), Visibility = Visibility.Collapsed };
    private readonly Dictionary<string, string> startupPublishers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<ImageSource?>> startupIcons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ProcessKey, string?> startupImagePaths = [];
    private List<StartupRow> startupRows = [];
    private string startupQuery = "";
    private int startupGeneration;
    private bool startupLoaded;
    // Columns 0 to 3 always show; 4 to 9 are the optional ones Task Manager offers, switched from the header's context menu.
    private static readonly GridLength[] StartupWidths = [new(1, GridUnitType.Star), new(180), new(124), new(84), new(116), new(96), new(96), new(64), new(124), new(1, GridUnitType.Star)];
    private List<int> startupColumns = [0, 1, 2, 3];
    private int startupSortColumn;
    private bool startupSortDescending;
    private readonly Dictionary<int, Button> startupHeaders = [];
    private readonly Grid startupHeader = new() { Padding = new Thickness(12, 0, 12, 0), ColumnSpacing = 12 }, startupBody = new() { ColumnSpacing = 12 };
    private Border? startupDetailCard;
    private readonly Grid startupTable = new();
    private readonly ScrollViewer startupScroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled };

    private static string StartupHeading(int id) => id switch {
        0 => Loc.T("Název"), 1 => Loc.T("Vydavatel"), 2 => Loc.T("Stav"), 3 => Loc.T("Dopad"), 4 => Loc.T("Typ spouštění"), 5 => Loc.T("CPU při spuštění"),
        6 => Loc.T("Disk při spuštění"), 7 => Loc.T("Běží nyní"), 8 => Loc.T("Čas zakázání"), _ => Loc.T("Příkazový řádek")
    };

    /// <summary>The always shown columns followed by the known optional ones from a saved list, in their fixed order.</summary>
    internal static List<int> StartupColumnsFrom(string? text) => [0, 1, 2, 3, .. SessionState.Numbers(text).Where(id => id >= 4 && id < StartupWidths.Length).Distinct().Order()];

    internal static string StartupColumnsText(IEnumerable<int> columns) =>
        string.Join(',', columns.Where(id => id >= 4).Select(id => id.ToString(CultureInfo.InvariantCulture)));

    /// <summary>Shows the given optional columns; the rows are rebuilt and a sort by a hidden column returns to the name.</summary>
    private void SetStartupColumns(List<int> columns)
    {
        startupColumns = columns;
        StartupGrid(startupHeader);
        startupHeader.Children.Clear();
        for (int i = 0; i < columns.Count; ++i) { Grid.SetColumn(startupHeaders[columns[i]], i); startupHeader.Children.Add(startupHeaders[columns[i]]); }
        if (!columns.Contains(startupSortColumn)) { startupSortColumn = 0; startupSortDescending = false; UpdateStartupHeaders(); SortStartupRows(); }
        LayoutStartupBody();
        if (startupRows.Count > 0) RenderStartup(SelectedStartup() is { } current ? current.Entry.Source + "|" + current.Entry.Name : null);
    }

    /// <summary>The table keeps its padding, column spacing, fixed columns and the minimum of the stretching ones; the detail gets the rest, 300 to 360.</summary>
    private void LayoutStartupBody()
    {
        if (startupDetailCard is null) return;
        double table = 12 + 24 + 12 * (startupColumns.Count - 1) + startupColumns.Sum(id => StartupWidths[id].IsStar ? 140 : StartupWidths[id].Value);
        double detail = Math.Min(360, startupBody.ActualWidth - table);
        bool wide = detail >= 300;
        startupBody.ColumnDefinitions[1].Width = new GridLength(wide ? detail : 0); startupBody.ColumnSpacing = wide ? 12 : 0;
        startupDetailCard.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
        // A set width, not a minimum: inside the scroll area the stretching columns of the heading and of each row would otherwise size themselves apart.
        startupTable.Width = Math.Max(startupScroll.ActualWidth, table - 12);
    }

    private void BuildStartup()
    {
        ToolTipService.SetToolTip(startupNav, Loc.T("Aplikace spouštěné po přihlášení"));
        startupNav.Click += (_, _) => ShowView(DesktopView.Startup);
        startupPage.RowDefinitions.Add(new RowDefinition { Height = new GridLength(40) }); startupPage.RowDefinitions.Add(new RowDefinition());
        var toolbar = new Grid { ColumnSpacing = 8 };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition()); toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        startupCount.VerticalAlignment = VerticalAlignment.Center; left.Children.Add(startupCount);
        startupStatus.VerticalAlignment = VerticalAlignment.Center; startupStatus.TextTrimming = TextTrimming.CharacterEllipsis; left.Children.Add(startupStatus);
        toolbar.Children.Add(left);
        var commands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        startupInfo.Width = 32; startupInfo.Padding = new Thickness(0);
        ToolTipService.SetToolTip(startupInfo, Loc.T("Položky vlastního účtu se zapínají a vypínají stejně jako ve Windows (StartupApproved), nic se nemaže.\nPoložky pro celý počítač a jednorázové položky NKS jen zobrazuje; změnit je může správce."));
        AutomationProperties.SetName(startupInfo, Loc.T("Jak funguje zapnutí a vypnutí"));
        var infoText = Label(ToolTipService.GetToolTip(startupInfo) as string ?? "", 12, 0xe9eef0); infoText.TextWrapping = TextWrapping.Wrap; infoText.MaxWidth = 360;
        startupInfo.Flyout = new Flyout { Content = infoText };
        startupElevate.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(startupElevate, "startup-elevate");
        ToolTipService.SetToolTip(startupElevate, Loc.T("Dopad na spuštění měří Windows při přihlášení a smí ho číst jen správce."));
        startupElevate.Click += async (_, _) => await OfferElevationFromViewAsync(Loc.T("Dopad na spuštění měří Windows při přihlášení a smí ho číst jen správce."));
        foreach (var button in new[] { startupElevate, startupInfo, startupReload }) { button.Height = 28; commands.Children.Add(button); }
        startupReload.Click += (_, _) => { startupPublishers.Clear(); _ = LoadStartupAsync(); };
        AutomationProperties.SetName(startupReload, Loc.T("Znovu načíst položky po spuštění"));
        Grid.SetColumn(commands, 1); toolbar.Children.Add(commands); startupPage.Children.Add(toolbar);

        var table = startupTable; table.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30) }); table.RowDefinitions.Add(new RowDefinition());
        startupHeader.BorderBrush = Display.Brush(0x2c363d); startupHeader.BorderThickness = new Thickness(0, 0, 0, 1);
        startupHeader.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        for (int i = 0; i < StartupWidths.Length; ++i) {
            int column = i;
            var button = Button(StartupHeading(i)); button.BorderThickness = new Thickness(0); button.Padding = new Thickness(i == 0 ? 26 : 0, 0, 0, 0);
            button.FontSize = 11; button.HorizontalAlignment = HorizontalAlignment.Stretch; button.HorizontalContentAlignment = HorizontalAlignment.Left;
            // Transparent rather than null: a null background lets clicks beside the text fall through, so neither sorting nor the menu would answer there.
            button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent); button.Click += (_, _) => SortStartup(column);
            AutomationProperties.SetAutomationId(button, "startup-sort-" + i);
            startupHeaders.Add(i, button);
        }
        ToolTipService.SetToolTip(startupHeaders[3], Loc.T("Dopad měří Windows při přihlášení (čas CPU a čtení z disku). Číst ho může jen správce."));
        foreach (int id in new[] { 5, 6 }) ToolTipService.SetToolTip(startupHeaders[id], Loc.T("Změřeno Windows při posledním přihlášení. Číst to může jen správce."));
        // Right-clicking any heading, or Shift+F10 on it, offers the optional columns like Task Manager.
        var columnsMenu = new MenuFlyout();
        for (int i = 4; i < StartupWidths.Length; ++i) {
            int column = i;
            var item = new ToggleMenuFlyoutItem { Text = StartupHeading(column) };
            AutomationProperties.SetAutomationId(item, "startup-column-" + column);
            item.Click += (_, _) => SetStartupColumns(StartupColumnsFrom(StartupColumnsText(item.IsChecked ? startupColumns.Append(column) : startupColumns.Where(id => id != column))));
            columnsMenu.Opening += (_, _) => item.IsChecked = startupColumns.Contains(column);
            columnsMenu.Items.Add(item);
        }
        startupHeader.ContextFlyout = columnsMenu;
        // A heading button does not pass the request on to the row, so each one offers the menu itself.
        foreach (var heading in startupHeaders.Values) heading.ContextFlyout = columnsMenu;
        SetStartupColumns(startupColumns); UpdateStartupHeaders();
        table.Children.Add(startupHeader);
        var style = new Style { TargetType = typeof(ListViewItem) };
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0))); style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 34d));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch)); startupList.ItemContainerStyle = style;
        startupList.ContextRequested += StartupContextRequested;
        Closed += (_, _) => startupClosed = true;
        startupList.SelectionChanged += (_, _) => RefreshStartupDetail();
        AutomationProperties.SetName(startupList, Loc.T("Aplikace po spuštění"));
        AutomationProperties.SetAutomationId(startupList, "startup-list");
        Grid.SetRow(startupList, 1); table.Children.Add(startupList);
        startupEmpty.HorizontalAlignment = HorizontalAlignment.Center; startupEmpty.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetRow(startupEmpty, 1); table.Children.Add(startupEmpty);

        // Detail of the selected item: everything the table no longer spells out, plus its commands.
        startupDetail.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); startupDetail.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        startupDetail.RowDefinitions.Add(new RowDefinition());
        var title = new Grid { ColumnSpacing = 10 };
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); title.ColumnDefinitions.Add(new ColumnDefinition());
        var names = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        startupDetailTitle.TextWrapping = TextWrapping.Wrap; names.Children.Add(startupDetailTitle); names.Children.Add(startupDetailState);
        title.Children.Add(startupDetailIcon); title.Children.Add(names); Grid.SetColumn(names, 1);
        startupDetail.Children.Add(title);
        var detailCommands = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var button in new[] { startupToggle, startupOpen }) { button.Height = 30; detailCommands.Children.Add(button); }
        startupToggle.Click += async (_, _) => { if (SelectedStartup() is { } row) await SetStartupEnabledAsync(row, row.Entry.State != StartupState.Enabled); };
        startupOpen.Click += (_, _) => { if (SelectedStartup() is { } row && LocalFile(row.Entry.Target)) OpenFileLocation(row.Entry.Target); };
        AutomationProperties.SetAutomationId(startupToggle, "startup-toggle"); AutomationProperties.SetAutomationId(startupOpen, "startup-open");
        Grid.SetRow(detailCommands, 1); startupDetail.Children.Add(detailCommands);
        var facts = new ScrollViewer { Content = startupFacts, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(facts, 2); startupDetail.Children.Add(facts);
        AutomationProperties.SetAutomationId(startupDetail, "startup-detail");

        var body = startupBody;
        body.ColumnDefinitions.Add(new ColumnDefinition()); body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(360) });
        // With many optional columns the table is wider than its card; it then scrolls sideways instead of losing the last columns.
        startupScroll.Content = table; startupScroll.SizeChanged += (_, _) => LayoutStartupBody();
        body.Children.Add(Card(startupScroll));
        startupDetailCard = Card(startupDetail); Grid.SetColumn(startupDetailCard, 1); body.Children.Add(startupDetailCard);
        body.SizeChanged += (_, _) => LayoutStartupBody();
        Grid.SetRow(body, 1); startupPage.Children.Add(body);
        startupPage.Visibility = Visibility.Collapsed; page.Children.Add(startupPage);
    }

    private bool startupImpactReadable;

    private void SortStartup(int column)
    {
        startupSortDescending = startupSortColumn == column ? !startupSortDescending : column is 3 or 5 or 6 or 7 or 8; startupSortColumn = column;
        UpdateStartupHeaders(); SortStartupRows();
        RenderStartup(SelectedStartup() is { } current ? current.Entry.Source + "|" + current.Entry.Name : null);
    }

    private void SortStartupRows()
    {
        if (startupSortColumn == 7) foreach (var row in startupRows) row.Running = StartupRunning(row);
        Comparison<StartupRow> order = startupSortColumn switch {
            1 => (a, b) => string.Compare(StartupPublisher(a), StartupPublisher(b), StringComparison.CurrentCultureIgnoreCase),
            2 => (a, b) => a.Entry.State.CompareTo(b.Entry.State),
            3 => (a, b) => (a.Entry.State == StartupState.Enabled ? (int?)a.Impact ?? -1 : -2).CompareTo(b.Entry.State == StartupState.Enabled ? (int?)b.Impact ?? -1 : -2),
            4 => (a, b) => string.Compare(a.TypeText, b.TypeText, StringComparison.CurrentCultureIgnoreCase),
            5 => (a, b) => (a.Measured?.CpuMicroseconds ?? -1).CompareTo(b.Measured?.CpuMicroseconds ?? -1),
            6 => (a, b) => (a.Measured?.DiskBytes ?? -1).CompareTo(b.Measured?.DiskBytes ?? -1),
            7 => (a, b) => (a.Running.Length > 0).CompareTo(b.Running.Length > 0),
            8 => (a, b) => (a.DisabledTime.Length > 0 ? a.Entry.ChangedFileTime : 0).CompareTo(b.DisabledTime.Length > 0 ? b.Entry.ChangedFileTime : 0),
            9 => (a, b) => string.Compare(a.Entry.Command, b.Entry.Command, StringComparison.CurrentCultureIgnoreCase),
            _ => (a, b) => string.Compare(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase)
        };
        int sign = startupSortDescending ? -1 : 1;
        startupRows.Sort((a, b) => {
            if (RowNotes.PinnedFirst(a.Note.Pinned, b.Note.Pinned) is not 0 and var pinned) return pinned;
            int value = sign * order(a, b); return value != 0 ? value : string.Compare(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase);
        });
    }

    private void UpdateStartupHeaders()
    {
        foreach (var (id, button) in startupHeaders) {
            string name = StartupHeading(id), arrow = id == startupSortColumn ? startupSortDescending ? " ↓" : " ↑" : "";
            button.Content = name + arrow;
            AutomationProperties.SetName(button, Loc.F("Řadit podle: {0}", name) + (arrow.Length > 0 ? startupSortDescending ? Loc.T(", sestupně") : Loc.T(", vzestupně") : ""));
        }
    }

    /// <summary>How long the firmware took before Windows started at the last boot, as Task Manager shows it; null when Windows did not record it.</summary>
    private static int? LastBiosMilliseconds()
    {
        try {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Power");
            return key?.GetValue("FwPOSTTime") is int value && value > 0 ? value : null;
        } catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }

    /// <summary>PIDs of running processes started from the item's file.</summary>
    private uint[] StartupRunning(StartupRow row)
    {
        if (row.Entry.Target.Length == 0) return [];
        string file = Path.GetFileName(row.Entry.Target);
        return model.Processes.Where(process => !process.Ended && string.Equals(process.Name, file, StringComparison.OrdinalIgnoreCase)
                && string.Equals(StartupImagePath(process.Key), row.Entry.Target, StringComparison.OrdinalIgnoreCase))
            .Select(process => process.Key.Pid).Order().ToArray();
    }

    /// <summary>The key holds the process generation, so a path read once stays right; the running column asks every second.</summary>
    private string? StartupImagePath(ProcessKey key)
    {
        if (startupImagePaths.TryGetValue(key, out string? path)) return path;
        if (startupImagePaths.Count >= 4096) startupImagePaths.Clear();
        return startupImagePaths[key] = ProcessIcons.ImagePath(key);
    }

    /// <summary>The text of one column of a row of Po spuštění, as the table shows it; the clipboard and the CSV take it from here.</summary>
    private string StartupCellText(StartupRow row, int id) => id switch {
        0 => row.Title, 1 => StartupPublisher(row), 2 => row.StateText, 3 => row.ImpactText, 4 => row.TypeText, 5 => row.Measured?.CpuText ?? "—",
        6 => row.Measured?.DiskText ?? "—", 7 => row.RunningText, 8 => row.DisabledTime, _ => row.Entry.Command
    };

    private StartupRow? SelectedStartup() => (startupList.SelectedItem as ListViewItem)?.Tag as StartupRow;

    private string? SelectedStartupKey => SelectedStartup() is { } row ? row.Entry.Source + "|" + row.Entry.Name : null;

    /// <summary>Opens Po spuštění on the items that start the file of a process; the search matches the command line, so the file name finds them.</summary>
    private void ShowProcessInStartup(string imagePath)
    {
        string file = StartupJump.Query(imagePath);
        ShowView(DesktopView.Startup);
        SetNavigationSearchText(file); SetStartupQuery(file);
    }

    private void ShowStartupPage(bool visible)
    {
        startupPage.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        MarkNavigation(startupNav, visible);
        // The shared search box filters this view by a text of its own, like the ones of Processes and Services.
        if (visible) SetNavigationSearchText(startupQuery);
        if (visible && !startupLoaded) { startupLoaded = true; _ = LoadStartupAsync(); }
    }

    /// <summary>Shows only the items whose name, publisher, command line or note contains the text of the search box.</summary>
    private void SetStartupQuery(string text)
    {
        if (startupQuery == text) return;
        startupQuery = text;
        if (startupRows.Count > 0) RenderStartup(SelectedStartupKey);
    }

    internal static bool StartupMatches(string query, string title, string publisher, string command, string note) =>
        query.Length == 0 || title.Contains(query, StringComparison.OrdinalIgnoreCase) || publisher.Contains(query, StringComparison.OrdinalIgnoreCase)
        || command.Contains(query, StringComparison.OrdinalIgnoreCase) || note.Contains(query, StringComparison.OrdinalIgnoreCase);

    /// <summary>A publisher counts once its signature is verified; the text shown while it is not would match a search for its own words.</summary>
    private bool StartupMatches(StartupRow row) => StartupMatches(startupQuery, row.Title,
        row.Entry.Target.Length > 0 && startupPublishers.TryGetValue(row.Entry.Target, out var publisher) ? publisher : "", row.Entry.Command, row.Note.Text);

    /// <summary>Shows a pin or note that changed: the order of the rows, the tag after the name and the search by note.</summary>
    private void StartupNoteChanged(StartupRow changed)
    {
        // A reload during the note dialog has replaced the row objects; the item is still the same one.
        foreach (var row in startupRows)
            if (string.Equals(row.NoteKey, changed.NoteKey, StringComparison.OrdinalIgnoreCase)) row.Note = RowNotes.Get(row.NoteKey);
        SortStartupRows(); RenderStartup(changed.Entry.Source + "|" + changed.Entry.Name);
        if (view == DesktopView.Startup) FocusViewList(false);
    }

    /// <summary>Sets the visible columns on the header or a new row grid.</summary>
    private Grid StartupGrid(Grid? grid = null)
    {
        grid ??= new Grid { Padding = new Thickness(12, 0, 12, 0), ColumnSpacing = 12 };
        grid.ColumnDefinitions.Clear();
        foreach (int id in startupColumns) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = StartupWidths[id], MinWidth = StartupWidths[id].IsStar ? 140 : 0 });
        return grid;
    }

    private static TextBlock StartupCell(Grid grid, int column, string text, uint color, string? tip = null)
    {
        var cell = Label(text, 12, color); cell.VerticalAlignment = VerticalAlignment.Center; cell.TextTrimming = TextTrimming.CharacterEllipsis;
        ToolTipService.SetToolTip(cell, tip ?? (text.Length > 0 ? text : null));
        Grid.SetColumn(cell, column); grid.Children.Add(cell);
        return cell;
    }

    private bool startupSwitchBusy, startupClosed;

    /// <summary>
    /// The compact switch of a row; null for a one-shot item. Toggling it selects the row and takes the same path as the button
    /// of the detail panel. Only a state that differs from the one Windows has is a request, so putting the switch back never writes.
    /// </summary>
    private ToggleSwitch? StartupSwitch(StartupRow row, ListViewItem item)
    {
        if (row.OneShot) return null;
        var toggle = new ToggleSwitch { OnContent = "", OffContent = "", MinWidth = 0, Width = 40, VerticalAlignment = VerticalAlignment.Center,
            IsOn = row.Entry.State == StartupState.Enabled, IsEnabled = row.Switchable };
        AutomationProperties.SetAutomationId(toggle, "startup-row-toggle");
        AutomationProperties.SetName(toggle, Loc.F("Povolit {0}", row.Title));
        if (row.Policy) AutomationProperties.SetHelpText(toggle, Loc.T("Stav určuje zásada organizace."));
        else if (row.Switchable) ToolTipService.SetToolTip(toggle, row.StateDetail
            + (row.NeedsAdministrator && !RunningElevated ? Loc.T(" Položka pro celý počítač vyžaduje správce, nabídne se výzva UAC.") : ""));
        toggle.Toggled += async (_, _) => {
            if (!ReferenceEquals(row.Switch, toggle) || toggle.IsOn == (row.Entry.State == StartupState.Enabled)) return;
            if (startupSwitchBusy || !row.Switchable) { SyncStartupSwitch(row, toggle); return; }
            startupSwitchBusy = true;
            try {
                startupList.SelectedItem = item;
                await SetStartupEnabledAsync(row, toggle.IsOn);
                SyncStartupSwitch(row, toggle);
            } catch (Exception error) {
                if (!startupClosed) { startupStatus.Text = Loc.F("Změnu nelze provést: {0}", error.Message); SyncStartupSwitch(row, toggle); }
            } finally { startupSwitchBusy = false; }
        };
        row.Switch = toggle;
        return toggle;
    }

    /// <summary>Returns a switch to the state Windows has after a declined or failed change; a row redrawn meanwhile already shows it.</summary>
    private void SyncStartupSwitch(StartupRow row, ToggleSwitch toggle)
    {
        // A restart as administrator has closed the window by now.
        if (startupClosed || !ReferenceEquals(row.Switch, toggle) || !startupRows.Contains(row)) return;
        bool enabled = row.Entry.State == StartupState.Enabled;
        if (toggle.IsOn != enabled) toggle.IsOn = enabled;
    }

    /// <summary>The targets of the items that are no longer files on a local disk; runs off the UI thread and leaves network paths and bare names alone.</summary>
    private static HashSet<string> MissingStartupTargets(StartupEntry[] entries)
    {
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries) {
            string target = entry.Target;
            if (target.Length == 0 || missing.Contains(target) || ProbeLocal(target) != LocalPath.Missing) continue;
            missing.Add(target);
        }
        return missing;
    }

    private async Task LoadStartupAsync()
    {
        int generation = ++startupGeneration;
        string? selected = SelectedStartup() is { } current ? current.Entry.Source + "|" + current.Entry.Name : null;
        startupEmpty.Text = Loc.T("Načítám položky po spuštění…"); startupEmpty.Visibility = Visibility.Visible;
        StartupEntry[] entries;
        try { entries = await Task.Run(NativeStartup.Read); }
        catch (Exception error) when (error is NativeMonitorException or DllNotFoundException or EntryPointNotFoundException) {
            if (generation != startupGeneration) return;
            startupRows = []; startupList.Items.Clear(); startupCount.Text = "";
            startupEmpty.Text = Loc.F("Seznam nelze načíst: {0}", error.Message); RefreshStartupDetail(); return;
        }
        if (generation != startupGeneration) return;
        List<PackagedStartup.Item> packaged; Dictionary<string, StartupImpact.Usage>? impact; HashSet<string> missing;
        try { (packaged, impact, missing) = await Task.Run(() => (PackagedStartup.Read(), StartupImpact.Read(), MissingStartupTargets(entries))); }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or IOException or UnauthorizedAccessException or InvalidOperationException) {
            // The classic items still show when the package inventory fails.
            (packaged, impact, missing) = ([], null, []);
        }
        if (generation != startupGeneration) return;
        startupRows = entries.Select(entry => new StartupRow(entry)).Concat(packaged.Select(task => new StartupRow(task.Entry, task.Title, task.Policy))).ToList();
        foreach (var row in startupRows) {
            row.Note = RowNotes.Get(row.NoteKey);
            row.TargetMissing = row.Entry.Source != StartupSource.PackagedApp && missing.Contains(row.Entry.Target);
            if (impact is not null && row.Entry.Target.Length > 0 && impact.TryGetValue(row.Entry.Target, out var usage)) row.Measured = usage;
        }
        startupImpactReadable = impact is not null;
        startupElevate.Visibility = ElevationOffer.Needed(RunningElevated, startupImpactReadable) ? Visibility.Visible : Visibility.Collapsed;
        SortStartupRows();
        RenderStartup(selected);
        await VerifyStartupPublishersAsync(generation);
    }

    private void RenderStartup(string? selected)
    {
        startupList.Items.Clear();
        ListViewItem? reselect = null;
        bool running = startupColumns.Contains(7);
        string unmeasured = startupImpactReadable ? Loc.T("Neměřeno") : Loc.T("Dopad měří Windows při přihlášení; číst ho může jen správce.");
        foreach (var row in startupRows) {
            row.PublisherLabel = null; row.RunningLabel = null; row.Switch = null;
            if (!StartupMatches(row)) continue;
            var grid = StartupGrid(); grid.Height = 34;
            var item = new ListViewItem { Tag = row };
            if (running) row.Running = StartupRunning(row);
            for (int i = 0; i < startupColumns.Count; ++i) {
                switch (startupColumns[i]) {
                    case 0:
                        var name = new Grid { ColumnSpacing = 10, VerticalAlignment = VerticalAlignment.Center };
                        name.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) }); name.ColumnDefinitions.Add(new ColumnDefinition());
                        var icon = new Image { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
                        var title = new RowTitleCell { Title = row.Title, Pinned = row.Note.Pinned, Note = row.Note.Text };
                        title.TitleLabel.FontWeight = Microsoft.UI.Text.FontWeights.Normal; title.TitleLabel.Foreground = Display.Brush(0xe9eef0);
                        name.Children.Add(icon); name.Children.Add(title); Grid.SetColumn(title, 1); Grid.SetColumn(name, i); grid.Children.Add(name);
                        if (row.TargetMissing) {
                            name.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                            var mark = new TextBlock { Text = Loc.T("soubor chybí"), FontFamily = UiTypography.Font, FontSize = 11, Foreground = Display.Brush(0x95a4ad), VerticalAlignment = VerticalAlignment.Center };
                            ToolTipService.SetToolTip(mark, Loc.F("Program, který položka spouští, už na disku není: {0}", row.Entry.Target));
                            name.Children.Add(mark); Grid.SetColumn(mark, 2);
                        }
                        _ = SetStartupIconAsync(row, icon);
                        break;
                    case 1: row.PublisherLabel = StartupCell(grid, i, StartupPublisher(row), 0x95a4ad); break;
                    case 2:
                        // The switch has a fixed slot, so the state texts of rows without one stay in line.
                        var state = new Grid { ColumnSpacing = 8 };
                        state.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) }); state.ColumnDefinitions.Add(new ColumnDefinition());
                        if (StartupSwitch(row, item) is { } toggle) state.Children.Add(toggle);
                        // A disabled control shows no tooltip of its own, so the cell around it gives the reason.
                        if (row.Policy) { state.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent); ToolTipService.SetToolTip(state, Loc.T("Stav určuje zásada organizace.")); }
                        StartupCell(state, 1, row.StateText, row.Entry.State == StartupState.Enabled ? 0x83bca0u : 0x95a4adu, row.StateDetail);
                        Grid.SetColumn(state, i); grid.Children.Add(state);
                        break;
                    case 3:
                        StartupCell(grid, i, row.ImpactText, 0x95a4ad, row.Impact is null && row.Entry.State == StartupState.Enabled && !startupImpactReadable ? unmeasured : null);
                        break;
                    case 4: StartupCell(grid, i, row.TypeText, 0x95a4ad); break;
                    case 5: StartupCell(grid, i, row.Measured?.CpuText ?? "—", 0x95a4ad, row.Measured is null ? unmeasured : null); break;
                    case 6: StartupCell(grid, i, row.Measured?.DiskText ?? "—", 0x95a4ad, row.Measured is null ? unmeasured : null); break;
                    case 7: row.RunningLabel = StartupCell(grid, i, row.RunningText, 0x95a4ad, StartupRunningTip(row)); break;
                    case 8: StartupCell(grid, i, row.DisabledTime, 0x95a4ad); break;
                    default: StartupCell(grid, i, row.Entry.Command, 0x95a4ad).FontFamily = UiTypography.Mono; break;
                }
            }
            ToolTipService.SetToolTip(grid, row.Entry.Command);
            item.Content = grid;
            AutomationProperties.SetName(item, row.Title + ", " + row.StateText + ", " + row.Scope + ", " + Loc.F("dopad {0}", row.ImpactText) + (row.TargetMissing ? ", " + Loc.T("soubor chybí") : "") + RowNotes.Spoken(row.Note));
            startupList.Items.Add(item);
            if (selected == row.Entry.Source + "|" + row.Entry.Name) reselect = item;
        }
        int enabled = startupRows.Count(row => row.Entry.State == StartupState.Enabled);
        int shown = startupList.Items.Count;
        startupCount.Text = (startupQuery.Length > 0 ? Loc.F("{0} z {1} · povoleno {2}", shown, startupRows.Count, enabled)
                : Plural(startupRows.Count, "položka", "položky", "položek") + Loc.F(" · povoleno {0}", enabled))
            + (LastBiosMilliseconds() is { } bios ? Loc.F(" · poslední čas BIOS {0} s", (bios / 1000.0).ToString("0.0", Loc.Culture)) : "");
        startupEmpty.Text = shown == 0 && startupRows.Count > 0 ? Loc.F("Hledání „{0}“ nic nenašlo. Esc v poli hledání ho vymaže.", startupQuery)
            : Loc.T("Žádné položky po spuštění.");
        startupEmpty.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        startupList.SelectedItem = reselect ?? (startupList.Items.Count > 0 ? startupList.Items[0] : null);
        RefreshStartupDetail();
    }

    private void RefreshStartupDetail()
    {
        if (SelectedStartup() is not { } row) { startupDetail.Visibility = Visibility.Collapsed; return; }
        startupDetail.Visibility = Visibility.Visible;
        startupDetailTitle.Text = row.Title; startupDetailState.Text = row.StateDetail + " · " + row.Scope;
        startupDetailIcon.Source = null; _ = SetStartupIconAsync(row, startupDetailIcon);
        startupToggle.Content = row.Entry.State == StartupState.Enabled ? Loc.T("Vypnout") : Loc.T("Zapnout");
        startupToggle.IsEnabled = row.Switchable && row.Entry.State != StartupState.RunOnce;
        if (row.Policy) ToolTipService.SetToolTip(startupToggle, Loc.T("Stav určuje zásada organizace."));
        if (row.NeedsAdministrator && !RunningElevated) startupToggle.Content += Loc.T(" (správce)");
        if (!row.Policy) ToolTipService.SetToolTip(startupToggle, !row.Switchable ? Loc.T("Jednorázovou položku nelze vypnout.")
            : row.Entry.Source is StartupSource.ScheduledTask or StartupSource.PackagedApp ? Loc.T("Zapne nebo vypne spuštění tak, jak to dělá Windows; nic se nemaže.")
            : Loc.T("Změní jen značku Windows (StartupApproved); položka se nemaže.") + (row.NeedsAdministrator && !RunningElevated ? Loc.T(" Položka pro celý počítač vyžaduje správce, nabídne se výzva UAC.") : ""));
        startupOpen.IsEnabled = LocalFile(row.Entry.Target);
        startupFacts.Children.Clear();
        void Fact(string label, string value, bool mono = false) {
            if (value.Length == 0) return;
            var block = new StackPanel { Spacing = 2 };
            block.Children.Add(Label(label, 11, 0x95a4ad));
            var text = Label(value, 12, 0xe9eef0); text.TextWrapping = TextWrapping.Wrap; text.IsTextSelectionEnabled = true;
            if (mono) text.FontFamily = UiTypography.Mono;
            block.Children.Add(text); startupFacts.Children.Add(block);
        }
        Fact(Loc.T("Vydavatel"), StartupPublisher(row));
        Fact(Loc.T("Soubor"), row.Entry.Target, true);
        Fact(Loc.T("Příkaz"), row.Entry.Command, true);
        Fact(Loc.T("Umístění"), row.Entry.Source == StartupSource.ScheduledTask ? Loc.F("Plánovač úloh · {0}", row.Entry.Name)
            : row.Entry.Source == StartupSource.PackagedApp ? Loc.F("Balíček {0}", row.Entry.Location) : row.Entry.Location);
        Fact(Loc.T("Dopad na spuštění"), row.ImpactText);
        Fact(Loc.T("CPU při spuštění"), row.Measured?.CpuText ?? "");
        Fact(Loc.T("Disk při spuštění"), row.Measured?.DiskText ?? "");
        row.Running = StartupRunning(row);
        Fact(Loc.T("Běží nyní"), row.RunningText + (StartupRunningTip(row) is { } pids ? " · " + pids : ""));
    }

    private static string? StartupRunningTip(StartupRow row) =>
        row.Running.Length == 0 ? null : "PID " + string.Join(", ", row.Running.Select(pid => pid.ToString(CultureInfo.InvariantCulture)));

    /// <summary>Keeps the running-now column current while the startup view is open.</summary>
    private void RefreshStartupRunning()
    {
        foreach (var row in startupRows) {
            if (row.RunningLabel is not { } label) continue;
            uint[] running = StartupRunning(row);
            if (running.SequenceEqual(row.Running)) continue;
            row.Running = running; label.Text = row.RunningText; ToolTipService.SetToolTip(label, StartupRunningTip(row));
        }
    }

    /// <summary>Shows the target file's shell icon; items without a file keep an empty slot so names stay aligned.</summary>
    private async Task SetStartupIconAsync(StartupRow row, Image image)
    {
        string path = row.Entry.Target;
        if (!LocalFile(path) || !File.Exists(path)) return;
        if (!startupIcons.TryGetValue(path, out var task)) startupIcons[path] = task = LoadFileIconAsync(path);
        // The detail shows one item at a time, and an earlier selection may still have been waiting in the queue.
        if (await task is { } source) { if (image != startupDetailIcon || SelectedStartup() == row) image.Source = source; }
        // A failed load is not kept, so the next refresh asks again.
        else if (startupIcons.TryGetValue(path, out var kept) && kept == task) startupIcons.Remove(path);
    }

    private static readonly SemaphoreSlim startupIconLoads = new(1);

    /// <summary>
    /// The shell answers some of several simultaneous thumbnail requests with nothing, so icons load one at a time and an empty
    /// answer is asked for again.
    /// </summary>
    private static async Task<ImageSource?> LoadFileIconAsync(string path)
    {
        await startupIconLoads.WaitAsync();
        try {
            for (int attempt = 0; attempt < 3; ++attempt) {
                if (attempt > 0) await Task.Delay(150);
                try {
                    var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
                    using var thumbnail = await file.GetThumbnailAsync(Windows.Storage.FileProperties.ThumbnailMode.SingleItem, 32);
                    if (thumbnail is null || thumbnail.Size == 0) continue;
                    var bitmap = new BitmapImage(); await bitmap.SetSourceAsync(thumbnail); return bitmap;
                } catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException) { }
            }
            return null;
        } finally { startupIconLoads.Release(); }
    }

    /// <summary>
    /// True for a full path on a local fixed disk. Startup entries can come from other accounts' tasks, and touching a network path
    /// would send this user's credentials to its server or stall the UI.
    /// </summary>
    internal static bool LocalFile(string path) => ProbeLocal(path, 0) == LocalPath.Exists;

    /// <summary>What a path on a fixed disk of this computer leads to; Unknown for every path that is not one, which is then never touched.</summary>
    internal enum LocalPath { Unknown, Exists, Missing }

    internal static LocalPath ProbeLocal(string path, int links = 0)
    {
        // Windows accepts '/' and drops trailing dots and spaces, so such a path could open another file than the one checked.
        if (links > 8 || path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' || path.Contains('/')
            || path.Split('\\').Any(name => name.EndsWith(' ') || name.EndsWith('.'))) return LocalPath.Unknown;
        try {
            if (new DriveInfo(path[..3]).DriveType != DriveType.Fixed) return LocalPath.Unknown;
            // Each part is checked before Windows resolves a later one through it; at a link the check goes on from its target.
            for (int end = path.IndexOf('\\', 3); ; end = path.IndexOf('\\', end + 1)) {
                var part = new FileInfo(end < 0 ? path : path[..end]);
                if (!part.Exists && !Directory.Exists(part.FullName)) return LocalPath.Missing;
                if (part.Attributes.HasFlag(FileAttributes.ReparsePoint) && part.LinkTarget is { } target) {
                    string plain = target.StartsWith(@"\??\", StringComparison.Ordinal) ? target[4..] : target;
                    if (plain.StartsWith('\\') || plain.StartsWith(@"UNC\", StringComparison.OrdinalIgnoreCase)) return LocalPath.Unknown;
                    string resolved = Path.GetFullPath(plain, Path.GetDirectoryName(part.FullName)!);
                    return ProbeLocal(end < 0 ? resolved : resolved + path[end..], links + 1);
                }
                if (end < 0) return LocalPath.Exists;
            }
        } catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { return LocalPath.Unknown; }
    }

    /// <summary>Opens the folder and selects the file through the shell, without building an Explorer command line from the path.</summary>
    internal static void OpenFileLocation(string path)
    {
        if (SHParseDisplayName(path, 0, out nint item, 0, out _) < 0) return;
        try { SHOpenFolderAndSelectItems(item, 0, 0, 0); }
        finally { Marshal.FreeCoTaskMem(item); }
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHParseDisplayName(string name, nint bindContext, out nint item, uint attributesIn, out uint attributesOut);

    [LibraryImport("shell32.dll")]
    private static partial int SHOpenFolderAndSelectItems(nint folder, uint count, nint items, uint flags);

    private string StartupPublisher(StartupRow row) => row.Entry.Target.Length == 0 ? Loc.T("Soubor nezjištěn")
        : startupPublishers.TryGetValue(row.Entry.Target, out var publisher) ? publisher : Loc.T("Ověřuji podpis…");

    private async Task VerifyStartupPublishersAsync(int generation)
    {
        for (int wait = 0; wait < 50 && model.BootIdentity is not { State: SampleState.Valid, Identifier.IsEmpty: false }; ++wait) await Task.Delay(100);
        foreach (string path in startupRows.Select(row => row.Entry.Target).Where(path => path.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()) {
            if (generation != startupGeneration) return;
            if (!startupPublishers.ContainsKey(path)) {
                string text;
                if (model.BootIdentity is not { State: SampleState.Valid } boot || boot.Identifier.IsEmpty) text = Loc.T("Nezjištěno");
                else {
                    try { text = StartupSignatureText(await processDetailsClient.ReadFileSignatureAsync(boot.Identifier, path, CancellationToken.None)); }
                    catch (Exception error) when (error is IOException or TimeoutException or InvalidDataException or ArgumentException or OperationCanceledException) { text = Loc.T("Nezjištěno"); }
                }
                startupPublishers[path] = text;
            }
            if (generation != startupGeneration) return;
            // A row left out of the search result for its unverified publisher shows once the publisher matches.
            if (startupQuery.Length > 0 && startupRows.Any(row => row.PublisherLabel is null && string.Equals(row.Entry.Target, path, StringComparison.OrdinalIgnoreCase) && StartupMatches(row)))
                RenderStartup(SelectedStartupKey);
            foreach (var row in startupRows.Where(row => string.Equals(row.Entry.Target, path, StringComparison.OrdinalIgnoreCase) && row.PublisherLabel is not null)) {
                row.PublisherLabel!.Text = startupPublishers[path]; ToolTipService.SetToolTip(row.PublisherLabel, startupPublishers[path] + "\n" + path);
            }
            if (SelectedStartup() is { } shown && string.Equals(shown.Entry.Target, path, StringComparison.OrdinalIgnoreCase)) RefreshStartupDetail();
        }
    }

    private static string StartupSignatureText(ProcessDetailsSnapshot result) => result.State switch {
        ProcessDetailsState.Ok when result.Signature is { } signature => signature.State switch {
            ModuleSignatureState.Valid => signature.Publisher.Length > 0 ? signature.Publisher : Loc.T("Podepsáno"),
            ModuleSignatureState.Unsigned => Loc.T("Bez podpisu"),
            ModuleSignatureState.Untrusted => Loc.T("Neplatný podpis") + (signature.Publisher.Length > 0 ? " · " + signature.Publisher : ""),
            _ => Loc.T("Nezjištěno")
        },
        _ when result.Error is 2 or 3 => Loc.T("Soubor nenalezen"),
        ProcessDetailsState.Unsupported => Loc.T("Mimo místní disk"),
        ProcessDetailsState.AccessDenied => Loc.T("Přístup odepřen"),
        _ => Loc.T("Nezjištěno")
    };

    private void StartupContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (args.Handled || view != DesktopView.Startup) return;
        args.Handled = true;
        activeContextMenu?.Hide();
        if (ContextRow(startupList, args) is not ListViewItem { Tag: StartupRow row }) return;
        var menu = new MenuFlyout();
        foreach (bool enable in new[] { true, false }) {
            bool available = row.Switchable && (row.Entry.State == StartupState.Enabled) != enable;
            menu.Items.Add(ContextItem(enable ? Loc.T("Zapnout") : Loc.T("Vypnout"), enable ? "context-startup-enable" : "context-startup-disable", available,
                async () => await SetStartupEnabledAsync(row, enable)));
        }
        if (!row.Switchable) {
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(new MenuFlyoutItem { Text = Loc.T("Jednorázovou položku nelze vypnout"), IsEnabled = false });
        }
        var running = StartupRunning(row);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(ContextItem(Loc.T("Zobrazit v procesech"), "context-startup-process", running.Length > 0, () => {
            if (StartupRunning(row) is [var pid, ..] && model.Processes.FirstOrDefault(process => process.Key.Pid == pid && model.IsCurrent(process)) is { } process) RevealProcess(process);
        }));
        menu.Items.Add(ContextItem(Loc.T("Smazat položku…"), "context-startup-delete", BackupRules.StartupDeletable(row.Entry.Source, row.Policy) && startupRows.Contains(row),
            async () => await DeleteStartupAsync(row)));
        menu.Items.Add(ContextItem(Loc.T("Obnovit smazané…"), "context-startup-restore", true, async () => await RestoreDeletedAsync()));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(ContextItem(Loc.T("Otevřít umístění"), "context-startup-location", LocalFile(row.Entry.Target), () => OpenFileLocation(row.Entry.Target)));
        menu.Items.Add(ContextItem(Loc.T("Vlastnosti souboru"), "context-startup-properties", LocalFile(row.Entry.Target) && File.Exists(row.Entry.Target),
            () => SHObjectProperties(windowHandle, 2, row.Entry.Target, null)));
        menu.Items.Add(ContextItem(Loc.T("Kopírovat příkaz"), "context-startup-copy", row.Entry.Command.Length > 0, () => CopyText(row.Entry.Command)));
        // An elevated instance would start the browser elevated as well.
        if (!RunningElevated)
            menu.Items.Add(ContextItem(Loc.T("Hledat online"), "context-startup-online", true, () => ShellOpen("https://www.bing.com/search?q="
                + Uri.EscapeDataString(row.Entry.Target.Length > 0 ? row.Title + " " + Path.GetFileName(row.Entry.Target) : row.Title))));
        AddRowNoteItems(menu, "startup", row.NoteKey, row.Title, () => StartupNoteChanged(row));
        AddCsvItem(menu);
        ShowContextMenu(menu, startupList, args);
    }

    private async Task SetStartupEnabledAsync(StartupRow row, bool enabled)
    {
        if (view != DesktopView.Startup || !startupRows.Contains(row) || !row.Switchable) return;
        if (row.NeedsAdministrator && !RunningElevated) {
            await OfferRestartElevatedAsync(Loc.F("Položku „{0}“ spouští Windows pro všechny uživatele, takže ji může změnit jen správce.", row.Title));
            return;
        }
        uint error;
        try {
            error = await Task.Run(() => row.Entry.Source == StartupSource.PackagedApp ? PackagedStartup.SetEnabled(row.Entry.Name, enabled)
                : NativeStartup.SetEnabled(row.Entry.Source, row.Entry.Name, enabled));
            if (error == 5 && !RunningElevated) {
                await OfferRestartElevatedAsync(Loc.F("Položku „{0}“ může změnit jen správce.", row.Title)); return;
            }
        }
        catch (NativeMonitorException failure) { startupStatus.Text = Loc.F("Změnu nelze provést: {0}", failure.Message); await LoadStartupAsync(); return; }
        startupStatus.Text = error == 0 ? (enabled ? Loc.F("{0} se po přihlášení spustí.", row.Title) : Loc.F("{0} se po přihlášení nespustí.", row.Title))
            : Loc.F("Změnu nelze provést, Windows vrátil chybu {0}.", error.ToString(CultureInfo.InvariantCulture));
        await LoadStartupAsync();
        // The reload rebuilt the rows; focus returns to the changed one and a screen reader hears the result.
        if (view == DesktopView.Startup) { FocusViewList(false); Note(startupStatus.Text); }
    }
}
