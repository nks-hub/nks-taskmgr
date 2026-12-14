using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32.SafeHandles;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>
/// The Overview tab: what the process is (file, publisher, version, command line, user, parent, start) and what it
/// uses right now (CPU, memory, disk, threads, handles). Threads, modules, memory and handles stay as tables.
/// </summary>
internal sealed partial class ProcessDetailsView
{
    private readonly Button overviewTab = Command(Loc.T("Přehled"));
    private readonly Grid overview = new() { RowSpacing = 14, Visibility = Visibility.Collapsed };
    private readonly Grid listHeader = new() { ColumnSpacing = 12, Padding = new Thickness(10, 0, 10, 0), MinHeight = 26 };
    private readonly TextBlock overviewDescription = Label("", 13);
    private readonly Grid overviewTiles = new() { ColumnSpacing = 10 };
    private readonly Dictionary<string, TextBlock> tileValues = [];
    private readonly StackPanel overviewFacts = new() { Spacing = 10 };
    private readonly Button openLocation = Command(Loc.T("Otevřít umístění"));
    private DispatcherQueueTimer? overviewTimer;
    private Grid? filtersPanel;
    private readonly Button elevate = Command(Loc.T("Spustit jako správce"));
    /// <summary>Set by the main window: restarts the application elevated after an access-denied read.</summary>
    internal Action? RequestElevation { get; set; }
    /// <summary>Shows the parent PID in the main window; false when it no longer runs as the parent of this process.</summary>
    internal Func<uint, bool>? RevealParent { get; set; }

    private void ShowAccessDenied(bool denied)
    {
        elevate.Visibility = denied && !MainWindow.RunningElevated && RequestElevation is not null ? Visibility.Visible : Visibility.Collapsed;
        if (denied) detail.Text = Loc.T("Tento proces patří jinému uživateli nebo systému. Bez práv správce ho Windows nedovolí číst.");
    }
    private Func<ProcessRow?>? liveRow;
    private Func<uint, string?>? processNameOf;
    private string? imagePath;
    private bool showingOverview = true, overviewLoaded;

    private void ConfigureOverview(StackPanel modes, Func<ProcessRow?>? live, Func<uint, string?>? nameOf)
    {
        liveRow = live; processNameOf = nameOf;
        elevate.Visibility = Visibility.Collapsed;
        Identify(elevate, "process-details-elevate", Loc.T("Spustit NKS znovu jako správce"));
        ToolTipService.SetToolTip(elevate, Loc.T("NKS se spustí znovu jako správce po potvrzení výzvy UAC."));
        elevate.Click += (_, _) => RequestElevation?.Invoke();
        if (live?.Invoke() is { } iconRow) {
            layout.Children.Remove(title);
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            head.Children.Add(new ProcessIconView { Row = iconRow, Width = 24, Height = 24, VerticalAlignment = VerticalAlignment.Center });
            head.Children.Add(title); layout.Children.Insert(0, head);
        }
        modes.Children.Insert(0, overviewTab);
        Identify(overviewTab, "process-details-overview", Loc.T("Přehled procesu"));
        overviewTab.Click += (_, _) => ShowOverview(true);
        overview.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        overview.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        overview.RowDefinitions.Add(new RowDefinition());
        overviewDescription.TextWrapping = TextWrapping.Wrap; overviewDescription.IsTextSelectionEnabled = true;
        overview.Children.Add(overviewDescription);
        string[] tiles = ["CPU", "Paměť", "I/O", "Síť", "Vlákna", "Popisovače"];
        for (int i = 0; i < tiles.Length; ++i) {
            overviewTiles.ColumnDefinitions.Add(new ColumnDefinition());
            var panel = new StackPanel { Spacing = 4, Padding = new Thickness(12, 10, 12, 10) };
            panel.Children.Add(Label(Loc.T(tiles[i]), 11));
            var value = Label("—", 18); value.Foreground = Display.Brush(0xe9eef0); panel.Children.Add(value);
            tileValues[tiles[i]] = value;
            var card = new Border { Child = panel, CornerRadius = new CornerRadius(6), Background = Display.Brush(0x1d252a) };
            Grid.SetColumn(card, i); overviewTiles.Children.Add(card);
        }
        Grid.SetRow(overviewTiles, 1); overview.Children.Add(overviewTiles);
        var facts = new ScrollViewer { Content = overviewFacts, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(facts, 2); overview.Children.Add(facts);
        AutomationProperties.SetAutomationId(overview, "process-details-overview-panel");
        openLocation.Height = 30; openLocation.HorizontalAlignment = HorizontalAlignment.Left;
        openLocation.Click += (_, _) => {
            if (imagePath is null) return;
            try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "/select,\"" + imagePath + "\"") { UseShellExecute = false })?.Dispose(); }
            catch (Win32Exception) { }
        };
        for (int i = 0; i < 4; ++i) {
            listHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(i switch { 0 => 20, 1 => 9, 2 => 13, _ => 18 }, GridUnitType.Star) });
            var text = Label("", 11); Grid.SetColumn(text, i); listHeader.Children.Add(text);
        }
    }

    private void ShowOverview(bool visible)
    {
        if (operation is not null && visible) return;
        showingOverview = visible;
        overview.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        foreach (var element in new UIElement?[] { body, count, filtersPanel }) if (element is not null) element.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        overviewTab.Background = Display.Brush(visible ? 0x28343bu : 0x1d252au);
        UpdateListHeader(); UpdateAvailability();
        if (visible) {
            if (!overviewLoaded) { overviewLoaded = true; _ = LoadOverviewAsync(); }
            overviewTimer ??= StartOverviewTimer();
            RefreshOverviewMetrics();
        }
    }

    private void UpdateListHeader()
    {
        var headers = ProcessDetailsRow.Headers(mode);
        for (int i = 0; i < 4; ++i) ((TextBlock)listHeader.Children[i]).Text = headers[i];
    }

    private DispatcherQueueTimer StartOverviewTimer()
    {
        var timer = DispatcherQueue.CreateTimer(); timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (_, _) => { if (showingOverview && !closed) RefreshOverviewMetrics(); };
        timer.Start(); Closed += (_, _) => timer.Stop();
        return timer;
    }

    private void RefreshOverviewMetrics()
    {
        if (liveRow?.Invoke() is not { } row) {
            foreach (var value in tileValues.Values) value.Text = "—";
            return;
        }
        tileValues["CPU"].Text = row.CpuText;
        tileValues["Paměť"].Text = Display.Bytes(row.WorkingBytes);
        ToolTipService.SetToolTip(tileValues["Paměť"], MainWindow.MemoryTip(Loc.T("Pracovní sada"), row.WorkingBytes, row.PrivateBytes));
        tileValues["I/O"].Text = MainWindow.DiskText(row, out _);
        ToolTipService.SetToolTip(tileValues["I/O"], ProcessNetwork.IoHelp);
        tileValues["Síť"].Text = row.NetworkText;
        string networkTip = MainWindow.NetworkTip([row]);
        ToolTipService.SetToolTip(tileValues["Síť"], (networkTip.Length > 0 ? networkTip.TrimStart('\n') + "\n" : "") + ProcessNetwork.Help);
        tileValues["Vlákna"].Text = row.Threads.ToString("N0", Loc.Culture);
        tileValues["Popisovače"].Text = row.Handles.ToString("N0", Loc.Culture);
    }

    private async Task LoadOverviewAsync()
    {
        var row = liveRow?.Invoke();
        var key = Key;
        var facts = await Task.Run(() => ProcessFacts.Read(key));
        if (closed) return;
        imagePath = facts.Path;
        string description = string.Join(" · ", new[] { facts.Description, facts.Company, facts.Version is { Length: > 0 } version ? Loc.F("verze {0}", version) : "" }.Where(part => part.Length > 0));
        overviewDescription.Text = description.Length > 0 ? description : Loc.T("Popis souboru není dostupný.");
        overviewFacts.Children.Clear();
        void Fact(string label, string value, UIElement? extra = null, bool mono = false) {
            var block = new StackPanel { Spacing = 3 };
            block.Children.Add(Label(label, 11));
            var text = Label(value.Length > 0 ? value : Loc.T("Nedostupné"), 12); text.Foreground = Display.Brush(0xe9eef0);
            if (mono) text.FontFamily = UiTypography.Mono;
            text.TextWrapping = TextWrapping.Wrap; text.IsTextSelectionEnabled = true; block.Children.Add(text);
            if (extra is not null) block.Children.Add(extra);
            overviewFacts.Children.Add(block);
        }
        Fact(Loc.T("Soubor"), facts.Path ?? "", facts.Path is null ? null : openLocation, facts.Path is { Length: > 0 });
        string hidden = MainWindow.RunningElevated ? Loc.T("Nedostupné") : Loc.T("Nedostupné bez práv správce");
        Fact(Loc.T("Příkazový řádek"), facts.CommandLine.Length > 0 ? facts.CommandLine : hidden, mono: facts.CommandLine.Length > 0);
        Fact(Loc.T("Uživatel"), facts.User.Length > 0 ? facts.User : hidden);
        uint parent = row?.ParentPid ?? 0;
        Button? showParent = null;
        if (parent != 0 && RevealParent is { } reveal) {
            showParent = Command(Loc.T("Zobrazit v procesech")); showParent.HorizontalAlignment = HorizontalAlignment.Left;
            Identify(showParent, "process-details-parent", Loc.T("Zobrazit nadřazený proces v procesech"));
            showParent.Click += (_, _) => { if (!reveal(parent)) { showParent.IsEnabled = false; ToolTipService.SetToolTip(showParent, Loc.T("Nadřazený proces už neběží.")); } };
        }
        Fact(Loc.T("Nadřazený proces"), parent == 0 ? "" : (processNameOf?.Invoke(parent) is { Length: > 0 } name ? name + " · " : "") + "PID " + parent.ToString(Loc.Culture), showParent);
        Fact(Loc.T("Spuštěno"), created100ns is > 0 and <= long.MaxValue ? StartedText(DateTime.FromFileTimeUtc((long)created100ns).ToLocalTime()) : "");
        Fact(Loc.T("Podpis"), Loc.T("Ověřuji…"));
        var signatureBlock = (StackPanel)overviewFacts.Children[^1];
        if (facts.Path is { } path) {
            try {
                var result = await client.ReadFileSignatureAsync(key.Boot, path, CancellationToken.None);
                if (closed) return;
                ((TextBlock)signatureBlock.Children[1]).Text = result.Signature is { } signed ? signed.State switch {
                    ModuleSignatureState.Valid => Loc.F("Platný · {0}", signed.Publisher.Length > 0 ? signed.Publisher : Loc.T("vydavatel neuveden")),
                    ModuleSignatureState.Unsigned => Loc.T("Bez podpisu"),
                    ModuleSignatureState.Untrusted => Loc.T("Neplatný podpis") + (signed.Publisher.Length > 0 ? " · " + signed.Publisher : ""),
                    _ => Loc.T("Nezjištěno")
                } : Loc.T("Nezjištěno");
            } catch (Exception error) when (error is IOException or TimeoutException or InvalidDataException or ArgumentException or OperationCanceledException) {
                ((TextBlock)signatureBlock.Children[1]).Text = Loc.T("Nezjištěno");
            }
        } else ((TextBlock)signatureBlock.Children[1]).Text = Loc.T("Soubor není dostupný");
    }

    /// <summary>Start time and how long the process has run, as the overview and the side panel of the process table show it.</summary>
    internal static string StartedText(DateTime started)
    {
        var running = DateTime.Now - started;
        string duration = running.TotalDays >= 1 ? $"{(int)running.TotalDays} d {running.Hours} h" : running.TotalHours >= 1 ? $"{(int)running.TotalHours} h {running.Minutes} min" : $"{running.Minutes} min {running.Seconds} s";
        return Loc.F("{0} · běží {1}", Display.Timestamp(started), duration);
    }
}

/// <summary>Reads what Task Manager shows about a process image, checking the exact process generation first.</summary>
internal static partial class ProcessFacts
{
    /// <param name="Machine">IMAGE_FILE_MACHINE_* the process runs as, 0 when unknown.</param>
    /// <param name="Elevated">1 for an elevated token, 0 for a limited one, -1 when the token cannot be read.</param>
    /// <param name="Virtualization">UAC file and registry virtualization: 0 not allowed, 1 disabled, 2 enabled, -1 unknown.</param>
    /// <param name="UserSid">SID of the token user; empty when the token cannot be read.</param>
    internal sealed record Facts(string? Path, string Description, string Company, string Version, string CommandLine, string User,
        ushort Machine = 0, int Elevated = -1, int Virtualization = -1, string UserSid = "");

    internal static Facts Read(ProcessKey key)
    {
        // shortcut: the fallback names the PID without opening it, so a reuse right after the snapshot is not detected; display only.
        string? path = ProcessIcons.ImagePath(key) ?? ImageNameById(key.Pid);
        string description = "", company = "", version = "";
        // Only a local file is opened: the image of another account's process can sit on a share, and reading it would sign in there.
        if (path is not null && MainWindow.LocalFile(path)) {
            try {
                var info = FileVersionInfo.GetVersionInfo(path);
                description = info.FileDescription?.Trim() ?? ""; company = info.CompanyName?.Trim() ?? ""; version = info.ProductVersion?.Trim() ?? info.FileVersion?.Trim() ?? "";
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        using var process = Open(key);
        if (process is null) return new Facts(path, description, company, version, "", "");
        int elevated = -1, virtualization = -1;
        if (OpenProcessToken(process, 8, out var token)) {
            using (token) {
                if (GetTokenInformation(token, 20, out uint elevation, 4, out _)) elevated = elevation != 0 ? 1 : 0;
                if (GetTokenInformation(token, 23, out uint allowed, 4, out _) && GetTokenInformation(token, 24, out uint enabled, 4, out _))
                    virtualization = allowed == 0 ? 0 : enabled != 0 ? 2 : 1;
            }
        }
        var (user, userSid) = UserIdentity(process);
        return new Facts(path, description, company, version, CommandLine(process), user, Machine(process), elevated, virtualization, userSid);
    }

    /// <summary>Command line of the exact process generation; empty when the process is gone, was reused or cannot be opened.</summary>
    internal static string ReadCommandLine(ProcessKey key)
    {
        using var process = Open(key);
        return process is null ? "" : CommandLine(process);
    }

    /// <summary>GDI and USER objects of the exact process generation; null when it cannot be opened or Windows refuses the count.</summary>
    internal static ProcessQueries.GuiObjects? ReadGuiObjects(ProcessKey key)
    {
        using var process = Open(key);
        if (process is null) return null;
        uint gdi = GetGuiResources(process, 0);
        if (gdi == 0 && Marshal.GetLastPInvokeError() != 0) return null;
        uint user = GetGuiResources(process, 1);
        if (user == 0 && Marshal.GetLastPInvokeError() != 0) return null;
        return new(gdi, user);
    }

    /// <summary>A limited query handle of the exact process generation, or null when it ended, was reused or cannot be opened.</summary>
    private static SafeProcessHandle? Open(ProcessKey key)
    {
        var process = OpenProcess(0x1000, false, key.Pid);
        try {
            if (!process.IsInvalid && NativeMonitor.QueryProcessIdentity(process, key.Kind) is { State: SampleState.Valid } identity
                && identity.Generation == key.Generation && identity.Boot == key.Boot) return process;
        } catch (NativeMonitorException) { }
        process.Dispose();
        return null;
    }

    /// <summary>IMAGE_FILE_MACHINE_* of this computer, so an x64 process on ARM64 can be told apart from a native one.</summary>
    internal static ushort NativeMachine { get; } = IsWow64Process2(new SafeProcessHandle(-1, false), out _, out ushort native) ? native : (ushort)0;

    // ProcessMachineTypeInfo (Windows 11, Server 2022) also reports x64 emulation on ARM64, which IsWow64Process2 does not.
    private static ushort Machine(SafeProcessHandle process)
    {
        if (GetProcessInformation(process, 9, out ulong info, 8)) return (ushort)info;
        if (!IsWow64Process2(process, out ushort machine, out ushort native)) return 0;
        return machine != 0 ? machine : native;
    }

    /// <summary>Win32 image path from SystemProcessIdInformation (88), which needs no process handle.</summary>
    private static unsafe string? ImageNameById(uint pid)
    {
        var name = new char[32768];
        fixed (char* buffer = name) {
            byte* info = stackalloc byte[24];
            *(ulong*)info = pid; *(ushort*)(info + 8) = 0; *(ushort*)(info + 10) = (ushort)(name.Length * 2 - 2); *(char**)(info + 16) = buffer;
            if (NtQuerySystemInformation(88, info, 24, out _) != 0) return null;
            string device = new(buffer, 0, *(ushort*)(info + 8) / 2);
            var target = new char[1024];
            for (char drive = 'A'; drive <= 'Z'; ++drive) {
                fixed (char* dos = target) {
                    uint length = QueryDosDevice(drive + ":", dos, (uint)target.Length);
                    if (length == 0) continue;
                    string prefix = new(dos);
                    if (device.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase)) return drive + ":" + device[prefix.Length..];
                }
            }
            return null;
        }
    }

    private static Dictionary<uint, string>? objectTypes;

    /// <summary>Object type name for a handle type index, read once from ObjectTypesInformation.</summary>
    internal static string ObjectTypeName(uint index)
    {
        objectTypes ??= ObjectTypes();
        return objectTypes.TryGetValue(index, out var name) ? name : Loc.F("typ {0}", index.ToString(CultureInfo.InvariantCulture));
    }

    // OBJECT_TYPES_INFORMATION: count, then pointer-aligned OBJECT_TYPE_INFORMATION (0x68 bytes on x64, TypeIndex at 0x5A)
    // each followed by its name buffer. TypeIndex is filled since Windows 8.1.
    private static unsafe Dictionary<uint, string> ObjectTypes()
    {
        var types = new Dictionary<uint, string>();
        int size = 64 * 1024;
        for (int attempt = 0; attempt < 4; ++attempt, size *= 2) {
            var buffer = new byte[size];
            fixed (byte* data = buffer) {
                int status = NtQueryObject(IntPtr.Zero, 3, data, size, out _);
                if (status == unchecked((int)0xC0000004)) continue;
                if (status != 0) return types;
                uint count = *(uint*)data;
                long offset = 8;
                for (uint i = 0; i < count && offset + 0x68 <= size; ++i) {
                    byte* entry = data + offset;
                    ushort length = *(ushort*)entry, maximum = *(ushort*)(entry + 2);
                    char* name = *(char**)(entry + 8);
                    if (name != null && length > 0) types[entry[0x5A]] = new string(name, 0, length / 2);
                    offset += 0x68 + ((maximum + 7) & ~7);
                }
                return types;
            }
        }
        return types;
    }

    // ProcessCommandLineInformation (60) needs only PROCESS_QUERY_LIMITED_INFORMATION on Windows 8.1 and later.
    private static unsafe string CommandLine(SafeProcessHandle process)
    {
        int size = 4096;
        for (int attempt = 0; attempt < 3; ++attempt) {
            var buffer = new byte[size];
            fixed (byte* data = buffer) {
                int status = NtQueryInformationProcess(process, 60, data, size, out int needed);
                if (status == 0) {
                    ushort length = *(ushort*)data;
                    char* text = *(char**)(data + 8);
                    return length == 0 || text == null ? "" : new string(text, 0, length / 2);
                }
                if (needed <= size || needed > 1 << 20) return "";
                size = needed;
            }
        }
        return "";
    }

    private static (string Name, string Sid) UserIdentity(SafeProcessHandle process)
    {
        if (!OpenProcessToken(process, 8, out var token)) return ("", "");
        using (token) {
            try { using var identity = new WindowsIdentity(token.DangerousGetHandle()); return (identity.Name, identity.User?.Value ?? ""); }
            catch (Exception error) when (error is SystemException) { return ("", ""); }
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "OpenProcess")]
    private static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtQuerySystemInformation(int informationClass, byte* information, int length, out int returned);
    [LibraryImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint QueryDosDevice(string device, char* target, uint length);
    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtQueryObject(IntPtr handle, int informationClass, byte* information, int length, out int returned);
    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtQueryInformationProcess(SafeProcessHandle process, int informationClass, byte* information, int length, out int returned);
    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetTokenInformation(SafeAccessTokenHandle token, int type, out uint value, uint length, out uint used);
    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial uint GetGuiResources(SafeProcessHandle process, uint flags);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWow64Process2(SafeProcessHandle process, out ushort machine, out ushort nativeMachine);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessInformation(SafeProcessHandle process, int informationClass, out ulong information, uint size);
}

/// <summary>
/// Values of the columns from Uživatel to Objekty USER. They need a process handle, so one background pass at a time reads them
/// while their columns are visible: the facts once per process lifetime, which they cannot change, and the GDI and USER counts again every five seconds.
/// The Name cell shows the description from the same facts; for it only the rows on screen are read, or every process while the names decide the order.
/// </summary>
internal static class ProcessQueries
{
    /// <summary><paramref name="Available"/> is false for a process that was read and gave no counts, as opposed to one not read yet.</summary>
    internal readonly record struct GuiObjects(uint Gdi, uint User, bool Available = true);
    private const long GuiRefreshMs = 5000;
    private static readonly ConcurrentDictionary<ProcessKey, ProcessFacts.Facts> facts = new();
    private static readonly ConcurrentDictionary<ProcessKey, GuiObjects> gui = new();
    private static bool factsWanted, guiWanted, namesWanted, namesAsked;
    // Rows on screen whose Name cell still waits for its description; used on the UI thread only.
    private static readonly HashSet<ProcessKey> named = [];
    private static volatile bool namesRead;
    private static int running;
    private static long guiReadAt;
    internal static bool Enabled => factsWanted || guiWanted;
    /// <summary>True when a row asked for its name or a pass finished reading, so the model applies names before the next process frame.</summary>
    internal static bool NamesDue => namesWanted && (namesAsked || namesRead);

    /// <summary>Called every tick with the visible columns and whether names show the description; a group nobody needs drops its cache.</summary>
    internal static void Configure(bool wantFacts, bool wantGui, bool wantNames = false)
    {
        if (!wantFacts && !wantNames && (factsWanted || namesWanted)) facts.Clear();
        if (!wantNames && namesWanted) { named.Clear(); namesAsked = false; }
        if (!wantGui && guiWanted) { gui.Clear(); guiReadAt = 0; }
        factsWanted = wantFacts; guiWanted = wantGui; namesWanted = wantNames;
    }

    /// <summary>Asks for the description of a row that came into view; the next <see cref="Request"/> with names reads it.</summary>
    internal static void Want(ProcessKey key)
    {
        if (facts.ContainsKey(key)) namesRead = true;
        else if (named.Add(key)) namesAsked = true;
    }

    /// <summary>Makes the next tick request names without waiting for a process frame, after the sort or the search began to depend on them.</summary>
    internal static void Hurry() => namesAsked = true;

    /// <summary>
    /// Starts a pass over the processes still missing values unless one runs, and forgets processes that are gone.
    /// <paramref name="names"/> adds the rows that asked through <see cref="Want"/>, <paramref name="everyName"/> every process.
    /// </summary>
    internal static void Request(ICollection<ProcessKey> keys, bool names = false, bool everyName = false)
    {
        names &= namesWanted;
        // Cleared before the caller copies the facts to its rows, so a pass that ends meanwhile is applied on the next tick.
        if (names) namesRead = false;
        if (!Enabled && !names || Interlocked.CompareExchange(ref running, 1, 0) != 0) return;
        foreach (var pair in facts) if (!keys.Contains(pair.Key)) facts.TryRemove(pair.Key, out _);
        foreach (var pair in gui) if (!keys.Contains(pair.Key)) gui.TryRemove(pair.Key, out _);
        var missing = factsWanted || names && everyName ? Missing(keys, keys) : names && named.Count > 0 ? Missing(named, keys) : [];
        if (names) { named.Clear(); namesAsked = false; }
        long now = Environment.TickCount64;
        var counted = guiWanted && now - guiReadAt >= GuiRefreshMs ? keys.ToArray() : [];
        if (missing.Length == 0 && counted.Length == 0) { Volatile.Write(ref running, 0); return; }
        if (counted.Length > 0) guiReadAt = now;
        _ = Task.Run(() => {
            try {
                foreach (var key in missing) facts[key] = Read(key);
                foreach (var key in counted) gui[key] = ProcessFacts.ReadGuiObjects(key) ?? new(0, 0, false);
            } finally { if (missing.Length > 0) namesRead = true; Volatile.Write(ref running, 0); }
        });
    }

    /// <summary>The wanted processes that still run and have no facts yet.</summary>
    private static ProcessKey[] Missing(IEnumerable<ProcessKey> wanted, ICollection<ProcessKey> current)
    {
        List<ProcessKey>? missing = null;
        foreach (var key in wanted) if (!facts.ContainsKey(key) && current.Contains(key)) (missing ??= []).Add(key);
        return missing?.ToArray() ?? [];
    }

    private static ProcessFacts.Facts Read(ProcessKey key)
    {
        // A failed read is kept as unavailable, so the next pass does not retry it every second.
        // The command line and the description are the process's own texts; tabs and line ends in them would forge cells in a copied row
        // and break the one-line name cell.
        try { var read = ProcessFacts.Read(key); return read with { CommandLine = GlobalObjectSearchText.Flat(read.CommandLine, 2048), Description = GlobalObjectSearchText.Flat(read.Description, 256) }; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception) { return new(null, "", "", "", "", ""); }
    }

    internal static ProcessFacts.Facts? FactsOf(ProcessKey key) => facts.GetValueOrDefault(key);
    internal static GuiObjects? GuiOf(ProcessKey key) => gui.TryGetValue(key, out var value) ? value : null;
}
