#Requires -Version 7.2
<#
.SYNOPSIS
Prints which checks to run for the changed files, using the table scripts/plan-checks.tsv, and lists the changed files that no
check verifies.
.DESCRIPTION
The changed files are the output of "git diff --name-only <Base>" plus the untracked files, or the paths given with -Files.
With -Verify the table itself is checked against the tracked files: a tracked file that matches no row, a row that matches no
tracked file and a malformed row each fail. Reads files only; it runs none of the checks.
#>
[CmdletBinding()]
param(
    [string]$Root = (Join-Path $PSScriptRoot '..'),
    [string]$Base = '',
    [string]$Table = (Join-Path $PSScriptRoot 'plan-checks.tsv'),
    [string[]]$Files,
    [switch]$Verify,
    [switch]$PassThru
)
$ErrorActionPreference = 'Stop'
$Root = (Resolve-Path -LiteralPath $Root).Path
$pages = 'processes', 'applications', 'performance', 'services', 'users', 'startup', 'hardware', 'apphistory', 'connections', 'settings'

function ConvertTo-PathRegex([string]$pattern) {
    $text = [regex]::Escape($pattern)
    $text = $text.Replace('\*\*/', '(?:.*/)?').Replace('\*\*', '.*').Replace('\*', '[^/]*').Replace('\?', '[^/]')
    [regex]::new('^' + $text + '$', [Text.RegularExpressions.RegexOptions]::IgnoreCase -bor [Text.RegularExpressions.RegexOptions]::CultureInvariant)
}

function Read-Table([string]$path) {
    $rows = [Collections.Generic.List[object]]::new()
    $problems = [Collections.Generic.List[string]]::new()
    $number = 0
    foreach ($line in [IO.File]::ReadAllLines($path)) {
        ++$number
        if ($line.Trim().Length -eq 0 -or $line.StartsWith('#')) { continue }
        $cells = $line.Split("`t")
        if ($cells.Count -lt 6 -or $cells.Count -gt 7) { $problems.Add("line ${number}: expected 6 or 7 tab-separated columns, found $($cells.Count)"); continue }
        $note = if ($cells.Count -eq 7) { $cells[6].Trim() } else { '' }
        $pattern, $native, $compile, $strings, $vm, $installer = $cells[0..5] | ForEach-Object { $_.Trim() }
        if ($pattern.Length -eq 0 -or $pattern.Contains('\') -or $pattern.StartsWith('/')) { $problems.Add("line ${number}: the pattern must be a relative path with forward slashes"); continue }
        if ($native.Length -eq 0) { $problems.Add("line ${number}: the native column is empty (use - for none)"); continue }
        if ($native -notin '-', 'all') { try { [void][regex]::new($native) } catch { $problems.Add("line ${number}: the native column is not a regular expression: $native"); continue } }
        $flags = $compile, $strings, $installer
        if ($flags | Where-Object { $_ -notin '-', 'yes' }) { $problems.Add("line ${number}: the compile, strings and installer columns hold - or yes"); continue }
        if ($vm -notin '-', 'all' -and ($vm -split ',' | Where-Object { $_ -notin $pages })) { $problems.Add("line ${number}: unknown page in the vm column: $vm"); continue }
        $rows.Add([pscustomobject]@{ Line = $number; Pattern = $pattern; Matcher = ConvertTo-PathRegex $pattern; Native = $native; Compile = $compile -eq 'yes'
            Strings = $strings -eq 'yes'; Vm = $vm; Installer = $installer -eq 'yes'; Note = $note })
    }
    [pscustomobject]@{ Rows = $rows; Problems = $problems }
}

function Find-Row($rows, [string]$path) { foreach ($row in $rows) { if ($row.Matcher.IsMatch($path)) { return $row } } $null }

function Invoke-Git([string[]]$arguments) {
    $output = & git -C $Root @arguments 2>&1
    if ($LASTEXITCODE) { throw "git $($arguments -join ' ') failed: $output" }
    @($output | ForEach-Object { "$_" } | Where-Object { $_.Length -gt 0 })
}

$parsed = Read-Table $Table
if ($parsed.Problems.Count) { $parsed.Problems | ForEach-Object { Write-Host "$(Split-Path $Table -Leaf): $_" }; throw "$($parsed.Problems.Count) problems in the table of checks." }
$rows = $parsed.Rows

if ($Verify) {
    $tracked = if ($Files) { $Files } else { Invoke-Git @('ls-files') }
    $used = [Collections.Generic.HashSet[int]]::new()
    $problems = [Collections.Generic.List[string]]::new()
    foreach ($path in $tracked) {
        $row = Find-Row $rows $path
        if ($row) { [void]$used.Add($row.Line) } else { $problems.Add("No row of $(Split-Path $Table -Leaf) covers the tracked file $path; add one (a whole new directory needs its own row).") }
    }
    foreach ($row in $rows) {
        $hit = $false
        foreach ($path in $tracked) { if ($row.Matcher.IsMatch($path)) { $hit = $true; break } }
        if (!$hit) { $problems.Add("Row $($row.Line) '$($row.Pattern)' matches no tracked file; delete or correct it.") }
    }
    if ($problems.Count) { $problems | Select-Object -First 50 | ForEach-Object { Write-Host $_ }; throw "$($problems.Count) problems: the table of checks does not fit the tracked files." }
    Write-Host "$(Split-Path $Table -Leaf): $($rows.Count) rows cover all $(@($tracked).Count) tracked files."
    return
}

if ($Files) { $changed = @($Files | Sort-Object -Unique) }
else {
    if (!$Base) { foreach ($candidate in 'master', 'origin/master') { & git -C $Root rev-parse --verify --quiet "$candidate^{commit}" *> $null; if (!$LASTEXITCODE) { $Base = $candidate; break } } }
    if (!$Base) { $Base = 'HEAD' }
    $changed = @(Invoke-Git @('diff', '--name-only', '--no-renames', $Base) + (Invoke-Git @('ls-files', '--others', '--exclude-standard')) | Sort-Object -Unique)
}

$native = [Collections.Generic.SortedSet[string]]::new(); $nativeAll = $false; $includes = $false; $compile = $false; $strings = $false; $installer = $false
$vm = [Collections.Generic.SortedSet[string]]::new(); $vmAll = $false
$nothing = [Collections.Generic.List[string]]::new(); $unknown = [Collections.Generic.List[string]]::new(); $notes = [Collections.Generic.SortedSet[string]]::new()
foreach ($path in $changed) {
    $row = Find-Row $rows $path
    if (!$row) { $unknown.Add($path); continue }
    if ($row.Native -eq 'all') { $nativeAll = $true } elseif ($row.Native -ne '-') { [void]$native.Add($row.Native) }
    if ($path -match '^src/(?!winui/)[^/]+/.*\.(c|cpp|h|hpp)$') { $includes = $true }
    $compile = $compile -or $row.Compile; $strings = $strings -or $row.Strings; $installer = $installer -or $row.Installer
    if ($row.Vm -eq 'all') { $vmAll = $true } elseif ($row.Vm -ne '-') { foreach ($page in $row.Vm -split ',') { [void]$vm.Add($page) } }
    if ($row.Note) { [void]$notes.Add("$($row.Pattern): $($row.Note)") }
    if ($row.Native -eq '-' -and !$row.Compile -and !$row.Strings -and $row.Vm -eq '-' -and !$row.Installer) { $nothing.Add("$path$(if ($row.Note) { " ($($row.Note))" })") }
}

$plan = [ordered]@{ Native = ''; Includes = ''; Compile = ''; Strings = ''; Vm = ''; Installer = '' }
if ($nativeAll) { $plan.Native = 'pwsh -NoProfile -File scripts\build.ps1 -Configuration Release -Test   (all native tests)' }
elseif ($native.Count) { $plan.Native = "pwsh -NoProfile -File scripts\build.ps1 -Configuration Release, then ctest --preset release -R `"$($native -join '|')`"" }
if ($includes) { $plan.Includes = 'pwsh -NoProfile -File scripts\check-includes.ps1' }
if ($compile) { $plan.Compile = 'pwsh -NoProfile -File scripts\build.ps1 -Configuration Release -WinUI   (managed build; warnings are errors)' }
if ($strings) { $plan.Strings = 'pwsh -NoProfile -File scripts\check-strings.ps1' }
if ($vmAll -or $vm.Count) { $plan.Vm = if ($vmAll) { 'all pages in the virtual machine' } else { "pages in the virtual machine: $($vm -join ', ')" } }
if ($installer) { $plan.Installer = 'pwsh -NoProfile -File scripts\test-upgrade.ps1   (the installer test)' }

if ($PassThru) {
    [pscustomobject]@{ Changed = $changed; Plan = [pscustomobject]$plan; Nothing = @($nothing); Unknown = @($unknown); Notes = @($notes) }
    return
}
Write-Host "$($changed.Count) changed file(s)$(if (!$Files) { " against $Base" })."
$any = $false
foreach ($name in $plan.Keys) { if ($plan[$name]) { $any = $true; Write-Host ("  {0,-9} {1}" -f $name.ToLowerInvariant(), $plan[$name]) } }
if (!$any) { Write-Host '  no check applies' }
if ($notes.Count) { Write-Host 'Notes:'; $notes | ForEach-Object { Write-Host "  $_" } }
if ($nothing.Count) { Write-Host 'Nothing verifies:'; $nothing | ForEach-Object { Write-Host "  $_" } }
if ($unknown.Count) { Write-Host 'Not in the table (add a row to scripts/plan-checks.tsv):'; $unknown | ForEach-Object { Write-Host "  $_" } }
