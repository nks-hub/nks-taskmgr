<#
.SYNOPSIS
Installs the previous setup, installs the new setup over it while a hidden copy runs, then uninstalls, and checks each step.
Runs only on a disposable machine (see scripts/disposable-machine.ps1) and removes everything it changed in every exit path.

.DESCRIPTION
Every step prints one line: PASS, FAIL, or NOT MEASURED when a check cannot be made in this run and says why. Exit codes:
0 nothing failed, 1 at least one step failed or the run ended early, 2 refused (no marker), 3 wrong parameters.

Steps:
  1. both setups are inspected and the machine must hold no installation of the product;
  2. the previous setup is installed silently and the installed version is the one of that setup;
  3. settings that differ from the defaults are written in the format the application writes (appearance.txt, language.txt,
     the start page and minimize switch in session.txt) together with the start after sign-in value, and remembered;
  4. a hidden copy of the previous build starts, and the new setup is installed over it (Setup closes the copy itself);
     the installed version is the expected one, the settings are the remembered ones, the crash log did not grow and the
     start after sign-in value still names the installed file;
  5. -Smoke: --smoke of the installed build ends with 0 in each language of the application (cs, en, de, sk, pl);
  6. -AllUsers with administrator rights: the registration as the replacement of Task Manager (the values under
     Image File Execution Options\taskmgr.exe) is the same before and after the upgrade;
  7. the uninstaller runs silently and the installation folder, the uninstall entry, the shortcuts and the start after
     sign-in value are gone. What the uninstaller is meant to leave is the data folder in the user profile
     (%LOCALAPPDATA%\NksTaskMgr: the settings files, the update cache, the crash log), and the script checks that the
     settings files there are the remembered ones.

Not measured, and said so in a line of its own: the registration check without -AllUsers or without administrator rights,
the hidden copy and the close check for a previous build older than 0.2.24 (it has no --hidden and no --quit), and the
self-check with administrator rights: an elevated copy of the application ignores --smoke. A release is therefore tested
twice, for the current user with -Smoke and from an elevated shell with -AllUsers.

.PARAMETER PreviousSetup
The setup that is installed first.
.PARAMETER NewSetup
The setup that is installed over it.
.PARAMETER ExpectedVersion
The version the new setup installs, such as 1.2.3.
.PARAMETER Smoke
Also runs --smoke of the installed build, once per language. It opens windows, so it needs a desktop session, and it
runs only without administrator rights.
.PARAMETER AllUsers
Installs for all users into Program Files. Needs administrator rights; enables the Task Manager replacement for the check of step 6.
.PARAMETER LogDirectory
Keeps the setup logs and the smoke trace there. Without it a temporary folder is used and removed at the end of a run that passed; a run that failed keeps it and prints its path.

.EXAMPLE
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\test-upgrade.ps1 -PreviousSetup C:\Drop\old-setup.exe -NewSetup C:\Drop\new-setup.exe -ExpectedVersion 1.2.3 -Smoke
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PreviousSetup,
    [Parameter(Mandatory)][string]$NewSetup,
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$ExpectedVersion,
    [switch]$Smoke,
    [switch]$AllUsers,
    [string]$LogDirectory = ''
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'disposable-machine.ps1')
. (Join-Path $PSScriptRoot 'self-check.ps1')

$scope = if ($AllUsers) { 'for all users into Program Files' } else { 'for the current user' }
Assert-DisposableMachine 'scripts\test-upgrade.ps1' @(
    "installs and uninstalls NKS Task Manager $scope, with the setups given to it",
    'writes and removes settings files in %LOCALAPPDATA%\NksTaskMgr and the start after sign-in value of the current user',
    'starts the installed application, hidden and (with -Smoke) for its self-check',
    'with -AllUsers: registers and releases the replacement of Task Manager under Image File Execution Options')

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$elevated = ([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if ($AllUsers -and !$elevated) { Write-Host 'FAIL -AllUsers needs administrator rights; nothing was changed.'; exit 3 }
foreach ($setup in $PreviousSetup, $NewSetup) {
    if (!(Test-Path -LiteralPath $setup -PathType Leaf)) { Write-Host "FAIL the setup $setup does not exist; nothing was changed."; exit 3 }
}
$PreviousSetup = (Resolve-Path -LiteralPath $PreviousSetup).Path
$NewSetup = (Resolve-Path -LiteralPath $NewSetup).Path

$appId = '{3DC15B35-D778-4DD6-AF81-55EC144B6575}'
$uninstallPath = "Software\Microsoft\Windows\CurrentVersion\Uninstall\${appId}_is1"
$runPath = 'Software\Microsoft\Windows\CurrentVersion\Run'
$approvedPath = 'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'
$ifeoPath = 'SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\taskmgr.exe'
$valueName = 'NksTaskMgr'
$hive = if ($AllUsers) { 'LocalMachine' } else { 'CurrentUser' }
$programFiles = if ($env:ProgramW6432) { $env:ProgramW6432 } else { $env:ProgramFiles }
$installDir = if ($AllUsers) { Join-Path $programFiles 'NKS Task Manager' } else { Join-Path $env:LOCALAPPDATA 'Programs\NKS Task Manager' }
$data = Join-Path $env:LOCALAPPDATA 'NksTaskMgr'
$crashLog = Join-Path $data 'crash.log'
$shortcuts = @((Join-Path ([Environment]::GetFolderPath($(if ($AllUsers) { 'CommonPrograms' } else { 'Programs' }))) 'NKS Task Manager.lnk'))
$shortcutGone = @($shortcuts + (Join-Path ([Environment]::GetFolderPath($(if ($AllUsers) { 'CommonDesktopDirectory' } else { 'Desktop' }))) 'NKS Task Manager.lnk'))
$ownLogs = !$LogDirectory
if ($ownLogs) { $LogDirectory = Join-Path ([IO.Path]::GetTempPath()) ('nks-upgrade-test-' + [Guid]::NewGuid().ToString('N')) }
$settingNames = 'appearance.txt', 'language.txt', 'session.txt', 'mcp-access.txt'

$script:failures = 0; $script:passes = 0; $script:unmeasured = 0
function Pass([string]$text) { ++$script:passes; Write-Host "PASS $text" }
function Fail([string]$text) { ++$script:failures; Write-Host "FAIL $text" }
function NotMeasured([string]$text) { ++$script:unmeasured; Write-Host "NOT MEASURED $text" }
function Check([bool]$ok, [string]$text, [string]$detail = '') { if ($ok) { Pass $text } elseif ($detail) { Fail "${text}: $detail" } else { Fail $text } }

function Open-Key([string]$Root, [string]$Path, [bool]$Write = $false) {
    $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey($Root, [Microsoft.Win32.RegistryView]::Registry64)
    try { if ($Write) { $base.CreateSubKey($Path, $true) } else { $base.OpenSubKey($Path) } } finally { $base.Dispose() }
}
function Get-RegistryValue([string]$Root, [string]$Path, [string]$Name) {
    $key = Open-Key $Root $Path
    if (!$key) { return $null }
    try { $key.GetValue($Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) } finally { $key.Dispose() }
}
function Remove-RegistryValue([string]$Root, [string]$Path, [string]$Name) {
    $key = Open-Key $Root $Path
    if (!$key) { return }
    $key.Dispose()
    $key = Open-Key $Root $Path $true
    try { $key.DeleteValue($Name, $false) } finally { $key.Dispose() }
}
function Get-RegistryValueKind([string]$Root, [string]$Path, [string]$Name) {
    $key = Open-Key $Root $Path
    if (!$key) { return $null }
    try { if ($key.GetValueNames() -contains $Name) { $key.GetValueKind($Name) } else { $null } } finally { $key.Dispose() }
}
function Set-RegistryValue([string]$Root, [string]$Path, [string]$Name, $Value, $Kind) {
    $key = Open-Key $Root $Path $true
    try { $key.SetValue($Name, $Value, $Kind) } finally { $key.Dispose() }
}

# The registration as the replacement of Task Manager: every value under the Image File Execution Options key of taskmgr.exe.
function Get-IfeoState {
    $state = [ordered]@{ Exists = $false; Entries = [ordered]@{} }
    $key = Open-Key 'LocalMachine' $ifeoPath
    if (!$key) { return $state }
    try {
        $state.Exists = $true
        foreach ($name in ($key.GetValueNames() | Sort-Object)) {
            $state.Entries[$name] = [ordered]@{ Kind = [string]$key.GetValueKind($name); Value = $key.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) }
        }
    } finally { $key.Dispose() }
    $state
}
# An empty key and a missing key are the same registration: only the values count.
function ConvertTo-StateText($State) { ConvertTo-Json $State.Entries -Depth 5 -Compress }
function Restore-IfeoState($Original) {
    $key = Open-Key 'LocalMachine' $ifeoPath $true
    try {
        foreach ($name in $key.GetValueNames()) { if (!$Original.Entries.Contains($name)) { $key.DeleteValue($name) } }
        foreach ($name in $Original.Entries.Keys) { $key.SetValue($name, $Original.Entries[$name].Value, [Microsoft.Win32.RegistryValueKind]$Original.Entries[$name].Kind) }
    } finally { $key.Dispose() }
    if (!$Original.Exists) {
        $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', [Microsoft.Win32.RegistryView]::Registry64)
        try { $base.DeleteSubKeyTree($ifeoPath, $false) } finally { $base.Dispose() }
    }
}

function Get-Uninstall {
    $key = Open-Key $hive $uninstallPath
    if (!$key) { return $null }
    try { @{ DisplayVersion = $key.GetValue('DisplayVersion'); InstallLocation = $key.GetValue('InstallLocation') } } finally { $key.Dispose() }
}
function Get-ProductVersion([string]$File) { if (Test-Path -LiteralPath $File) { (Get-Item -LiteralPath $File).VersionInfo.ProductVersion } else { '' } }
function Get-Numbers([string]$Text) { if ($Text -match '^(\d+\.\d+\.\d+)') { [version]$Matches[1] } else { $null } }
function Get-Copies {
    $found = @()
    foreach ($process in @(Get-Process -Name 'NksTaskMgr.WinUI', 'nks-*', 'unins*' -ErrorAction SilentlyContinue)) {
        try { if ($process.Path -and $process.Path.StartsWith($installDir + '\', [StringComparison]::OrdinalIgnoreCase)) { $found += $process } } catch { }
    }
    $found
}
function Stop-Copies { foreach ($process in @(Get-Copies)) { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue }; Start-Sleep -Milliseconds 500 }
# A server for AI clients of the installed build, held open on its input the way a client holds it.
function Start-HeldServer {
    $file = Join-Path $installDir 'nks-taskmgr-mcp.exe'
    if (!(Test-Path -LiteralPath $file)) { return $null }
    $start = [Diagnostics.ProcessStartInfo]::new($file)
    $start.RedirectStandardInput = $true; $start.RedirectStandardOutput = $true; $start.UseShellExecute = $false; $start.CreateNoWindow = $true
    [Diagnostics.Process]::Start($start)
}
function Wait-Until([scriptblock]$Condition, [int]$Seconds) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt $Seconds) { if (& $Condition) { return $true }; Start-Sleep -Milliseconds 500 }
    [bool](& $Condition)
}
function Invoke-Process([string]$File, [string[]]$Arguments, [int]$Seconds) {
    $process = Start-Process -FilePath $File -ArgumentList $Arguments -PassThru
    if ($process.WaitForExit($Seconds * 1000)) { return $process.ExitCode }
    Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
    'timeout'
}
function Install-Setup([string]$Setup, [string]$Tag) {
    $log = Join-Path $LogDirectory "$Tag.log"
    $mode = if ($AllUsers) { '/ALLUSERS' } else { '/CURRENTUSER' }
    [string](Invoke-Process $Setup @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', $mode, "/LOG=`"$log`"") 300)
}
function Uninstall-Product([string]$Tag) {
    $uninstaller = Get-ChildItem -LiteralPath $installDir -Filter 'unins*.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
    if (!$uninstaller) { return 'missing' }
    $code = [string](Invoke-Process $uninstaller.FullName @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=`"$(Join-Path $LogDirectory "$Tag.log")`"") 180)
    # The uninstaller removes itself and its folder from a temporary copy after the process started here has ended.
    if ($code -eq '0') { [void](Wait-Until { !(Test-Path -LiteralPath $installDir) } 60) }
    $code
}
function Get-Settings {
    $map = [ordered]@{}
    foreach ($name in $settingNames) {
        $path = Join-Path $data $name
        if (Test-Path -LiteralPath $path) { $map[$name] = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
    }
    $map
}
function Get-SessionValue([string]$Key) {
    $path = Join-Path $data 'session.txt'
    if (!(Test-Path -LiteralPath $path)) { return $null }
    foreach ($line in [IO.File]::ReadAllLines($path)) { if ($line.StartsWith("$Key=", [StringComparison]::Ordinal)) { return $line.Substring($Key.Length + 1) } }
    $null
}
function Get-CrashSize { if (Test-Path -LiteralPath $crashLog) { (Get-Item -LiteralPath $crashLog).Length } else { 0 } }
function Get-CrashTail { if (Test-Path -LiteralPath $crashLog) { ((Get-Content -LiteralPath $crashLog -Tail 3 -Encoding UTF8) -join ' | ') } else { '' } }
function Get-CommandExecutable([string]$Command) {
    $text = ([string]$Command).Trim()
    if ($text.StartsWith('"')) { $end = $text.IndexOf('"', 1); if ($end -lt 0) { return $text.Substring(1) } return $text.Substring(1, $end - 1) }
    $space = $text.IndexOf(' '); if ($space -lt 0) { $text } else { $text.Substring(0, $space) }
}

# What the machine held before the first change; the cleanup puts it back.
$dataExisted = Test-Path -LiteralPath $data
$updatesExisted = Test-Path -LiteralPath (Join-Path $data 'Updates')
$crashExisted = Test-Path -LiteralPath $crashLog
$savedFiles = @{}
foreach ($name in $settingNames) { $path = Join-Path $data $name; $savedFiles[$name] = if (Test-Path -LiteralPath $path) { [IO.File]::ReadAllBytes($path) } else { $null } }
$savedRun = Get-RegistryValue 'CurrentUser' $runPath $valueName
$savedRunKind = Get-RegistryValueKind 'CurrentUser' $runPath $valueName
$savedApproved = Get-RegistryValue 'CurrentUser' $approvedPath $valueName
$savedApprovedKind = Get-RegistryValueKind 'CurrentUser' $approvedPath $valueName
$ifeoOriginal = Get-IfeoState
$ifeoTouched = $false
$ended = $false

try {
    New-Item -ItemType Directory -Path $LogDirectory -Force | Out-Null
    Write-Host "Scope: $scope; logs: $LogDirectory"

    # ---- 1. the setups and the machine ----
    $previousText = Get-ProductVersion $PreviousSetup; $newText = Get-ProductVersion $NewSetup
    $previous = Get-Numbers $previousText
    Check ($null -ne $previous) 'the previous setup carries a product version' "'$previousText'"
    Check ($newText -like "$ExpectedVersion+*") "the new setup carries the expected version $ExpectedVersion" "'$newText'"
    Check ($null -ne $previous -and "$previous" -ne $ExpectedVersion) 'the previous setup is not of the expected version'
    $clean = !(Get-Uninstall) -and !(Test-Path -LiteralPath (Join-Path $installDir 'NksTaskMgr.WinUI.exe')) -and @(Get-Copies).Count -eq 0
    Check $clean 'the machine holds no installation of the product before the test'
    if ($script:failures) { throw 'The preconditions failed; nothing was installed.' }
    $quits = $previous -ge [version]'0.2.24'

    # ---- 2. the previous setup ----
    $code = Install-Setup $PreviousSetup 'install-previous'
    Check ($code -eq '0') 'the previous setup installs silently' "exit code $code, see install-previous.log"
    $found = Get-Uninstall
    if ($found -and $found.InstallLocation) { $installDir = ([string]$found.InstallLocation).TrimEnd('\') }
    $exe = Join-Path $installDir 'NksTaskMgr.WinUI.exe'
    $installed = Get-ProductVersion $exe
    Check ($null -ne (Get-Numbers $installed) -and "$(Get-Numbers $installed)" -eq "$previous") "the installed version is the one of the previous setup ($previous)" "'$installed'"
    Check ((Test-Path -LiteralPath $shortcuts[0])) 'the shortcut in the Start menu exists'
    if ($script:failures) { throw 'The previous setup did not install; the rest cannot be tested.' }

    # ---- 3. settings that differ from the defaults ----
    New-Item -ItemType Directory -Path $data -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $data 'appearance.txt'), 'Dark')
    [IO.File]::WriteAllText((Join-Path $data 'language.txt'), 'de')
    [IO.File]::WriteAllText((Join-Path $data 'session.txt'), "view=services$([Environment]::NewLine)start=users$([Environment]::NewLine)minimize=1$([Environment]::NewLine)")
    [IO.File]::WriteAllText((Join-Path $data 'mcp-access.txt'), "enabled=1$([Environment]::NewLine)")
    Set-RegistryValue 'CurrentUser' $runPath $valueName "`"$exe`" --hidden" ([Microsoft.Win32.RegistryValueKind]::String)
    $remembered = Get-Settings
    Check ($remembered.Count -eq $settingNames.Count) 'the settings were written'

    # ---- the registration as the replacement of Task Manager, before ----
    $registration = $null
    if ($AllUsers -and $elevated) {
        $ifeoTouched = $true
        $enable = Invoke-Process (Join-Path $installDir 'nks-update-worker.exe') @('--enable-taskmgr') 60
        if ("$enable" -eq '0') { $registration = Get-IfeoState; Check ($registration.Entries.Contains('Debugger')) 'the replacement of Task Manager is registered before the upgrade' }
        else { NotMeasured "the registration as the replacement of Task Manager: the previous build could not register it (exit code $enable)" }
    } elseif ($AllUsers) { NotMeasured 'the registration as the replacement of Task Manager: the script does not run with administrator rights' }
    else { NotMeasured 'the registration as the replacement of Task Manager: the installation is for the current user, only a machine-wide one registers it' }

    # ---- 4. the new setup over a hidden copy ----
    if ($quits) {
        Start-Process -FilePath $exe -ArgumentList '--hidden'
        $up = Wait-Until { @(Get-Copies | Where-Object { $_.ProcessName -eq 'NksTaskMgr.WinUI' }).Count -ge 1 } 60
        Start-Sleep -Seconds 5
        $gui = @(Get-Copies | Where-Object { $_.ProcessName -eq 'NksTaskMgr.WinUI' })
        $hidden = $false
        if ($gui.Count -eq 1) { $gui[0].Refresh(); $hidden = $gui[0].MainWindowHandle -eq [IntPtr]::Zero }
        Check ($up -and $gui.Count -eq 1 -and $hidden) 'a hidden copy of the previous build runs' "copies=$($gui.Count) hidden=$hidden"
    } else { NotMeasured "the hidden copy: the previous build $previous predates --hidden and --quit (0.2.24)" }
    $heldServer = Start-HeldServer
    if ($heldServer) { Check (!$heldServer.HasExited) 'a server for AI clients of the previous build runs' }
    else { NotMeasured 'the server for AI clients: the previous build does not ship it' }
    $crash0 = Get-CrashSize
    $code = Install-Setup $NewSetup 'install-new'
    if ($heldServer) { Check ($heldServer.WaitForExit(10000)) 'Setup stopped the running server for AI clients'; $heldServer.Dispose() }
    Check ($code -eq '0') 'the new setup installs over the previous one' "exit code $code, see install-new.log"
    if ($quits) {
        $log = Join-Path $LogDirectory 'install-new.log'
        Check ((Test-Path -LiteralPath $log) -and [bool](Select-String -LiteralPath $log -SimpleMatch 'Running application asked to close, exit code 0' -Quiet)) 'Setup asked the hidden copy to close and it did'
    }
    Check (@(Get-Copies).Count -eq 0) 'no process of the installation is left running after the upgrade'
    $installed = Get-ProductVersion $exe
    Check ($installed -like "$ExpectedVersion+*") "the installed version is $ExpectedVersion" "'$installed'"
    $entry = Get-Uninstall
    Check ($entry -and $entry.DisplayVersion -eq $ExpectedVersion) "the uninstall entry shows $ExpectedVersion" "'$($entry.DisplayVersion)'"
    $now = Get-Settings
    $changed = @($settingNames | Where-Object { $_ -ne 'session.txt' -and $now[$_] -ne $remembered[$_] })
    Check ($changed.Count -eq 0) 'the appearance and language settings are the remembered ones' ($changed -join ', ')
    Check ((Get-SessionValue 'start') -eq 'users' -and (Get-SessionValue 'minimize') -eq '1') 'the start page and the minimize switch are the remembered ones' "start=$(Get-SessionValue 'start') minimize=$(Get-SessionValue 'minimize')"
    Check ((Get-CrashSize) -le $crash0) 'the crash log did not grow during the upgrade' (Get-CrashTail)
    $run = Get-RegistryValue 'CurrentUser' $runPath $valueName
    Check ($run -and (Get-CommandExecutable $run) -ieq $exe) 'the start after sign-in still names the installed file' "'$run'"
    if ($registration) {
        $after = Get-IfeoState
        Check ((ConvertTo-StateText $registration) -ceq (ConvertTo-StateText $after)) 'the registration as the replacement of Task Manager is the same before and after the upgrade'
    }

    # ---- 5. the self-check ----
    if ($Smoke -and $elevated) {
        NotMeasured 'the self-check of the installed build: the script runs with administrator rights, and an elevated copy of the application ignores --smoke'
    } elseif ($Smoke) {
        # Every language runs: a check that compares a translated text can pass in one language and fail in another.
        foreach ($language in 'cs', 'en', 'de', 'sk', 'pl') {
            $trace = Join-Path $LogDirectory "smoke-trace-$language.txt"
            $process = Start-Process -FilePath $exe -ArgumentList "--smoke=`"$trace`"", "--language=$language" -PassThru
            $run = Wait-NksSelfCheck -Process $process -Trace $trace
            if ($run.Hung) { Fail "the self-check of the installed build in $language stopped making progress after $($run.Seconds) s (trace $($run.TraceBytes) bytes)" }
            else { Check ($run.ExitCode -eq 0) "the self-check of the installed build in $language ends with 0" "exit code $($run.ExitCode), trace $trace" }
            Stop-Copies
        }
        Check ((Get-CrashSize) -le $crash0) 'the crash log did not grow during the self-check' (Get-CrashTail)
    }

    # ---- 7. the uninstaller ----
    $heldServer = Start-HeldServer
    if ($heldServer) { Check (!$heldServer.HasExited) 'a server for AI clients of the new build runs' }
    else { NotMeasured 'the server for AI clients: the new build does not ship it' }
    $code = Uninstall-Product 'uninstall'
    Check ($code -eq '0') 'the uninstaller runs silently' "exit code $code, see uninstall.log"
    if ($heldServer) { Check ($heldServer.WaitForExit(10000)) 'the uninstaller stopped the running server for AI clients'; $heldServer.Dispose() }
    Check (!(Test-Path -LiteralPath $exe)) 'the application is removed'
    Check (!(Test-Path -LiteralPath $installDir)) 'the installation folder is removed' ((Get-ChildItem -LiteralPath $installDir -Recurse -File -ErrorAction SilentlyContinue | Select-Object -First 5 | ForEach-Object Name) -join ', ')
    Check (!(Get-Uninstall)) 'the uninstall entry is removed'
    Check (@($shortcutGone | Where-Object { Test-Path -LiteralPath $_ }).Count -eq 0) 'the shortcuts are removed'
    Check ($null -eq (Get-RegistryValue 'CurrentUser' $runPath $valueName)) 'the start after sign-in value is removed'
    Check (@(Get-Copies).Count -eq 0) 'no process of the installation is left running after the uninstall'
    if ($ifeoTouched -and $registration) {
        Check ((ConvertTo-StateText $ifeoOriginal) -ceq (ConvertTo-StateText (Get-IfeoState))) 'the registration as the replacement of Task Manager is back to what the machine had'
    }
    Check (Test-Path -LiteralPath $data) 'the uninstaller leaves the data folder in the user profile'
    $afterUninstall = Get-Settings
    $lost = @($settingNames | Where-Object { $_ -ne 'session.txt' -and $afterUninstall[$_] -ne $remembered[$_] })
    Check ($lost.Count -eq 0) 'the uninstaller leaves the settings files in the data folder as they were' ($lost -join ', ')
    $ended = $true
} catch {
    Fail "the run ended early: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))"
} finally {
    $cleanupErrors = @()
    try {
        Stop-Copies
        if ((Get-Uninstall) -or (Test-Path -LiteralPath (Join-Path $installDir 'unins000.exe'))) {
            $code = Uninstall-Product 'uninstall-cleanup'
            Write-Host "cleanup: uninstalled the product (exit code $code)"
            if ($code -ne '0') { $cleanupErrors += "the cleanup uninstall ended with $code" }
        }
    } catch { $cleanupErrors += "uninstall: $($_.Exception.Message)" }
    try {
        if ($null -ne $savedRun) { Set-RegistryValue 'CurrentUser' $runPath $valueName $savedRun $savedRunKind } else { Remove-RegistryValue 'CurrentUser' $runPath $valueName }
        if ($null -ne $savedApproved) { Set-RegistryValue 'CurrentUser' $approvedPath $valueName $savedApproved $savedApprovedKind } else { Remove-RegistryValue 'CurrentUser' $approvedPath $valueName }
    } catch { $cleanupErrors += "start after sign-in: $($_.Exception.Message)" }
    try {
        $latest = Get-IfeoState
        if ($ifeoTouched -and ((ConvertTo-StateText $ifeoOriginal) -cne (ConvertTo-StateText $latest) -or $ifeoOriginal.Exists -ne $latest.Exists)) {
            Restore-IfeoState $ifeoOriginal; Write-Host 'cleanup: restored the registration of Task Manager'
        }
    }
    catch { $cleanupErrors += "Task Manager registration: $($_.Exception.Message)" }
    try {
        foreach ($name in $settingNames) {
            $path = Join-Path $data $name
            if ($null -ne $savedFiles[$name]) { [IO.File]::WriteAllBytes($path, $savedFiles[$name]) } else { Remove-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue }
        }
        if (!$crashExisted) { Remove-Item -LiteralPath $crashLog -Force -ErrorAction SilentlyContinue; Remove-Item -LiteralPath "$crashLog.1" -Force -ErrorAction SilentlyContinue }
        if (!$updatesExisted) { Remove-Item -LiteralPath (Join-Path $data 'Updates') -Recurse -Force -ErrorAction SilentlyContinue }
        if (!$dataExisted -and (Test-Path -LiteralPath $data) -and @(Get-ChildItem -LiteralPath $data -Force).Count -eq 0) { Remove-Item -LiteralPath $data -Force }
        elseif (!$dataExisted -and (Test-Path -LiteralPath $data)) { $cleanupErrors += "the data folder holds files this run did not account for: $((Get-ChildItem -LiteralPath $data -Force | ForEach-Object Name) -join ', ')" }
    } catch { $cleanupErrors += "data folder: $($_.Exception.Message)" }
    foreach ($problem in $cleanupErrors) { Fail "cleanup: $problem" }
    # The logs of a run that failed are the only record of why, so that run keeps them.
    try {
        if ($ownLogs -and (Test-Path -LiteralPath $LogDirectory)) {
            if ($script:failures -or !$ended) { Write-Host "The setup logs were kept in $LogDirectory" } else { Remove-Item -LiteralPath $LogDirectory -Recurse -Force }
        }
    } catch { Fail "cleanup: logs: $($_.Exception.Message)" }
}
Write-Host "RESULT $script:passes passed, $script:failures failed, $script:unmeasured not measured$(if ($ended) { '' } else { ' (the run ended early)' })"
if ($script:failures -or !$ended) { exit 1 }
exit 0
