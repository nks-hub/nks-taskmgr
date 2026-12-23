param(
    [ValidateRange(10, 3600)][int]$Seconds = 60,
    [ValidateSet('Performance', 'Processes', 'Services')][string]$View = 'Performance',
    [ValidateSet('Win32', 'WinUI')][string]$Candidate = 'Win32',
    [string]$Resource = '',
    [ValidateRange(0, 300)][int]$ForegroundTimeoutSeconds = 30,
    [string]$ExecutablePath = '',
    [string]$OutputPath = (Join-Path ([IO.Path]::GetTempPath()) 'nks-taskmgr-performance.json')
)

$ErrorActionPreference = 'Stop'
if ($Resource -and ($Candidate -ne 'WinUI' -or $View -ne 'Performance')) { throw '-Resource requires the WinUI Performance view.' }
$executable = if ($ExecutablePath) { $ExecutablePath } else { Join-Path (Split-Path -Parent $PSScriptRoot) $(if ($Candidate -eq 'WinUI') { 'build\winui-aot\NksTaskMgr.WinUI.exe' } else { 'build\msvc\Release\nks-taskmgr.exe' }) }
if (-not (Test-Path -LiteralPath $executable)) { throw 'Build the Release desktop application first.' }
$executable = (Resolve-Path -LiteralPath $executable).Path
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class NksDesktopBench {
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] public delegate uint PowerCallback(IntPtr context, uint type, IntPtr data);
    [StructLayout(LayoutKind.Sequential)] public struct PowerRecipient { public PowerCallback callback; public IntPtr context; }
    [DllImport("powrprof.dll")] public static extern uint PowerSettingRegisterNotification(ref Guid setting, uint flags, ref PowerRecipient recipient, out IntPtr handle);
    [DllImport("powrprof.dll")] public static extern uint PowerSettingUnregisterNotification(IntPtr handle);
    public static int DisplayState(bool console = false) {
        int state = -1;
        using (var ready = new System.Threading.ManualResetEvent(false)) {
            PowerCallback callback = (context,type,data) => { if(type == 0x8013 && data != IntPtr.Zero && Marshal.ReadInt32(data,16) == 4) { state = Marshal.ReadInt32(data,20); ready.Set(); } return 0; };
            var recipient = new PowerRecipient { callback = callback };
            var setting = new Guid(console ? "6fe69556-704a-47a0-8f24-c28d936fda47" : "2b84c20e-ad23-4ddf-93db-05ffbd7efca5");
            IntPtr handle;
            if (PowerSettingRegisterNotification(ref setting,2,ref recipient,out handle) != 0) return -1;
            try { ready.WaitOne(1000); } finally { PowerSettingUnregisterNotification(handle); GC.KeepAlive(callback); }
        }
        return state;
    }
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] public static extern IntPtr SendMessageW(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll")] public static extern bool PostMessageW(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll")] public static extern IntPtr GetDlgItem(IntPtr window, int id);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("kernel32.dll")] public static extern uint GetActiveProcessorCount(ushort group);
    [DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint state);
    [DllImport("user32.dll")] public static extern uint GetGuiResources(IntPtr process, uint flags);
}
'@

# The names of controls are translated, so a control is found by its identifier. Builds before 0.2.32 have none on these
# controls and are found by their Czech names.
function Find-Control($root, [string]$id, [string]$czechName) {
    $scope = [Windows.Automation.TreeScope]::Descendants
    $found = $root.FindFirst($scope, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $id))
    if ($found) { return $found }
    $root.FindFirst($scope, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $czechName))
}

$logicalProcessors = [NksDesktopBench]::GetActiveProcessorCount(65535)
if (-not $logicalProcessors) { throw 'Cannot read the logical processor count.' }
$previousDisplay = [NksDesktopBench]::SetThreadExecutionState(2147483650)
if (-not $previousDisplay) { throw 'Cannot keep the display active during measurement.' }
$app = $null
$iconWorkers = @()
try {
    $app = if ($Candidate -eq 'WinUI') { Start-Process -FilePath $executable -ArgumentList "--view=$View" -WindowStyle Normal -PassThru }
        else { Start-Process -FilePath $executable -WindowStyle Normal -PassThru }
    Write-Output "Desktop benchmark PID: $($app.Id)"
    Start-Sleep -Seconds 10
    $app.Refresh()
    if ($app.HasExited -or $app.MainWindowHandle -eq 0) { throw 'The desktop window did not start.' }
    $window = $app.MainWindowHandle
    $displayState = [NksDesktopBench]::DisplayState()
    if ($displayState -ne 1 -and $displayState -ne 2) { throw 'Wake the display before measuring UI rendering.' }
    [NksDesktopBench]::SetForegroundWindow($window) | Out-Null
    if ($Candidate -eq 'WinUI') {
        Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,WindowsBase
        $root = [Windows.Automation.AutomationElement]::FromHandle($window)
        $navigation = if ($View -eq 'Processes') { Find-Control $root 'nav-processes' 'Procesy' } elseif ($View -eq 'Services') { Find-Control $root 'nav-services' 'Služby' } else { Find-Control $root 'nav-performance' 'Výkon' }
        if (-not $navigation) { throw 'The measurement view could not obtain keyboard focus.' }
        $navigation.SetFocus()
    }
    if ($Candidate -eq 'Win32' -and $View -eq 'Processes') { [NksDesktopBench]::SendMessageW($window, 0x111, [IntPtr]1, [IntPtr]::Zero) | Out-Null; Start-Sleep -Seconds 2 }
    if ($Candidate -eq 'Win32' -and $View -eq 'Services') {
        [NksDesktopBench]::SendMessageW($window, 0x111, [IntPtr]7, [IntPtr]::Zero) | Out-Null
        Start-Sleep -Seconds 2
        $list = [NksDesktopBench]::GetDlgItem($window, 102)
        $dpi = [NksDesktopBench]::GetDpiForWindow($window)
        $point = [IntPtr](([int](20 * $dpi / 96)) -bor (([int](65 * $dpi / 96)) -shl 16))
        [NksDesktopBench]::PostMessageW($list, 0x201, [IntPtr]1, $point) | Out-Null
        [NksDesktopBench]::PostMessageW($list, 0x202, [IntPtr]::Zero, $point) | Out-Null
        Start-Sleep -Seconds 2
        if ([NksDesktopBench]::SendMessageW($list, 0x1032, [IntPtr]::Zero, [IntPtr]::Zero).ToInt32() -ne 1) { throw 'The service detail was not selected.' }
    }
    $selectedService = ''
    if ($Candidate -eq 'WinUI' -and $View -eq 'Services') {
        Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,WindowsBase
        $root = [Windows.Automation.AutomationElement]::FromHandle($window)
        $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, 'services-list')
        $list = $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
        if (-not $list) { throw 'The WinUI service list was not found.' }
        $condition = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::ListItem)
        $item = $list.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
        if (-not $item) { throw 'No service is available for detail measurement.' }
        $selectedService = $item.Current.Name
        $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Seconds 2
    }
    if ($Resource) {
        Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,WindowsBase
        $root = [Windows.Automation.AutomationElement]::FromHandle($window)
        $inventory = Find-Control $root 'resources-list' 'Jednotlivé prostředky systému'
        if (-not $inventory) { throw 'The resource inventory was not found.' }
        $name = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $Resource)
        $item = $inventory.FindFirst([Windows.Automation.TreeScope]::Descendants, $name)
        $pattern = $null
        while ($item -and -not $item.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pattern)) {
            $item = [Windows.Automation.TreeWalker]::ControlViewWalker.GetParent($item)
        }
        if (-not $pattern) { throw 'The requested resource is not available for measurement.' }
        $pattern.Select()
        if (-not $pattern.Current.IsSelected) { throw 'The resource was not selected.' }
        Start-Sleep -Seconds 2
    }
    $results = @()
    $focusWait = [Diagnostics.Stopwatch]::StartNew()
    do {
        $app.Refresh()
        if ($app.HasExited) { throw 'Desktop application exited while waiting for foreground.' }
        [uint32]$foregroundPid = 0
        [void][NksDesktopBench]::GetWindowThreadProcessId([NksDesktopBench]::GetForegroundWindow(), [ref]$foregroundPid)
        if ($foregroundPid -eq $app.Id) { break }
        if ($focusWait.Elapsed.TotalSeconds -ge $ForegroundTimeoutSeconds) { throw "The measured application could not obtain foreground; active process is $foregroundPid." }
        Start-Sleep -Milliseconds 250
    } while ($true)
    Write-Output "Foreground verified; measuring $Seconds-second phases."
    $workerPath = Join-Path (Split-Path -Parent $app.Path) 'nks-icon-worker.exe'
    $iconWorkers = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($app.Id) AND Name='nks-icon-worker.exe'" | Where-Object ExecutablePath -eq $workerPath | ForEach-Object { Get-Process -Id $_.ProcessId })
    foreach ($worker in $iconWorkers) { $null = $worker.Handle }
    if ($Candidate -eq 'WinUI' -and $View -eq 'Processes' -and (!(Test-Path -LiteralPath $workerPath) -or $iconWorkers.Count -ne 2)) {
        throw 'Warm the process view until both icon workers are available before measuring.'
    }
    $members = @($app) + $iconWorkers
    foreach ($phase in @('visible', 'minimized')) {
        if ($phase -eq 'minimized') { [NksDesktopBench]::ShowWindow($window, 6) | Out-Null; Start-Sleep -Seconds 2 }
        $app.Refresh()
        $beganCpu = ($members | ForEach-Object { $_.TotalProcessorTime.TotalSeconds } | Measure-Object -Sum).Sum
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $privatePeak = 0L; $workingPeak = 0L; $handlesPeak = 0; $gdiPeak = 0
        while ($watch.Elapsed.TotalSeconds -lt $Seconds) {
            Start-Sleep -Milliseconds 250
            $app.Refresh()
            if ($app.HasExited) { throw 'Desktop application exited during measurement.' }
            if ($phase -eq 'visible') {
                [uint32]$foregroundPid = 0
                [void][NksDesktopBench]::GetWindowThreadProcessId([NksDesktopBench]::GetForegroundWindow(), [ref]$foregroundPid)
                if ($foregroundPid -ne $app.Id) {
                    $foregroundName = (Get-Process -Id $foregroundPid -ErrorAction SilentlyContinue).ProcessName
                    throw "The measured application lost foreground to process $foregroundPid ($foregroundName) after $([Math]::Round($watch.Elapsed.TotalSeconds, 2)) seconds."
                }
            }
            $private = 0L; $working = 0L; $handles = 0; $gdi = 0
            foreach ($member in $members) {
                $member.Refresh()
                if ($member.HasExited) { throw 'A measured process exited; the resource totals would be incomplete.' }
                $private += $member.PrivateMemorySize64; $working += $member.WorkingSet64
                $handles += $member.HandleCount; $gdi += [NksDesktopBench]::GetGuiResources($member.Handle, 0)
            }
            $privatePeak = [Math]::Max($privatePeak, $private)
            $workingPeak = [Math]::Max($workingPeak, $working)
            $handlesPeak = [Math]::Max($handlesPeak, $handles)
            $gdiPeak = [Math]::Max($gdiPeak, $gdi)
        }
        $cpuSeconds = ($members | ForEach-Object { $_.TotalProcessorTime.TotalSeconds } | Measure-Object -Sum).Sum - $beganCpu
        $results += [ordered]@{
            phase = $phase
            seconds = $watch.Elapsed.TotalSeconds
            cpuPercentWholeMachine = $cpuSeconds / $watch.Elapsed.TotalSeconds / $logicalProcessors * 100
            peakPrivateBytes = $privatePeak
            peakWorkingSetBytes = $workingPeak
            peakHandles = $handlesPeak
            peakGdiObjects = $gdiPeak
        }
    }
    [ordered]@{
        scenario = 'desktop_default_1s_' + $View.ToLowerInvariant() + '_view'
        sourceRevision = if ($ExecutablePath) { [Diagnostics.FileVersionInfo]::GetVersionInfo($executable).ProductVersion.Split('+')[-1] } else { git -C (Split-Path -Parent $PSScriptRoot) rev-parse HEAD }
        candidate = $Candidate
        displayState = $displayState
        consoleDisplayState = [NksDesktopBench]::DisplayState($true)
        sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
        selectedService = $selectedService
        selectedResource = $Resource
        executableSha256 = (Get-FileHash -LiteralPath $executable -Algorithm SHA256).Hash
        executableProductVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($executable).ProductVersion
        nativeMonitorSha256 = if ($Candidate -eq 'WinUI') { (Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $executable) 'nks-monitor.dll') -Algorithm SHA256).Hash } else { '' }
        iconWorkerSha256 = if (Test-Path -LiteralPath $workerPath) { (Get-FileHash -LiteralPath $workerPath -Algorithm SHA256).Hash } else { '' }
        includedWorkerPids = @($iconWorkers | ForEach-Object Id)
        logicalProcessors = $logicalProcessors
        osVersion = [Environment]::OSVersion.Version.ToString()
        results = $results
    } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $OutputPath -Encoding utf8
    Get-Content -LiteralPath $OutputPath
} finally {
    [NksDesktopBench]::SetThreadExecutionState($previousDisplay) | Out-Null
    if ($app) {
        $app.Refresh()
        if (-not $app.HasExited) {
            $app.CloseMainWindow() | Out-Null
            if (-not $app.WaitForExit(5000)) { throw 'The benchmark application did not close within 5 seconds.' }
        }
        $app.Dispose()
    }
    foreach ($worker in $iconWorkers) { $worker.Dispose() }
}
