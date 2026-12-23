#Requires -Version 7.2
<#
.SYNOPSIS
Tests of the development gates in scripts/ (check-strings, check-includes, plan-checks, check-workflow) on small invented trees,
of the wait for the self-check (self-check.ps1) on stand-in processes, and a run of the gates on this repository. Everything it creates is in one temporary folder that is removed at the end.
#>
[CmdletBinding()]
param([string]$Root = (Join-Path $PSScriptRoot '..'))
$ErrorActionPreference = 'Stop'
$Root = (Resolve-Path -LiteralPath $Root).Path
$scripts = Join-Path $Root 'scripts'
$work = Join-Path ([IO.Path]::GetTempPath()) ("nks-script-gates-" + [guid]::NewGuid().ToString('N'))
$failures = [Collections.Generic.List[string]]::new()
$checks = 0

function Add-File([string]$base, [string]$relative, [string]$text) {
    $path = Join-Path $base $relative
    New-Item -ItemType Directory -Force -Path (Split-Path $path) | Out-Null
    [IO.File]::WriteAllText($path, $text, [Text.UTF8Encoding]::new($false))
}

# Runs a gate in this session and returns whether it passed and everything it printed.
function Invoke-Gate([scriptblock]$run) {
    $lines = [Collections.Generic.List[string]]::new()
    $ok = $true
    try { & $run *>&1 | ForEach-Object { $lines.Add("$_") } } catch { $ok = $false; $lines.Add($_.Exception.Message) }
    [pscustomobject]@{ Ok = $ok; Text = $lines -join "`n" }
}

function Expect([string]$name, [bool]$condition, [string]$detail = '') {
    $script:checks++
    if (!$condition) { $script:failures.Add("$name$(if ($detail) { ": $detail" })") }
}
function Expect-Pass([string]$name, $result) { Expect $name $result.Ok $result.Text }
function Expect-Fail([string]$name, $result, [string]$pattern) { Expect $name (!$result.Ok -and $result.Text -match $pattern) "wanted a failure matching '$pattern', got ok=$($result.Ok): $($result.Text)" }

function New-StringsTree([string]$name, [hashtable]$tsv) {
    $tree = Join-Path $work $name
    Add-File $tree 'src/winui/Use.cs' 'class Use { string a = Loc.T("Alfa"); string b = Loc.F("Beta {0} z {1}", 1, 2); }'
    foreach ($language in 'en', 'de', 'sk', 'pl') {
        $files = $tsv.ContainsKey($language) ? $tsv[$language] : $tsv['*']
        foreach ($file in $files.Keys) { Add-File $tree "src/winui/Strings/$language/$file" $files[$file] }
    }
    $tree
}
$good = "# comment`nAlfa`tA`nBeta {0} z {1}`tB {0} of {1}`n"
$checkStrings = Join-Path $scripts 'check-strings.ps1'

try {
    # --- check-strings.ps1 ---
    $tree = New-StringsTree 'strings-good' @{ '*' = @{ 'a.tsv' = $good } }
    Expect-Pass 'strings: a complete tree passes' (Invoke-Gate { & $checkStrings -Root $tree })

    $tree = New-StringsTree 'strings-placeholder' @{ '*' = @{ 'a.tsv' = $good }; 'de' = @{ 'a.tsv' = "Alfa`tA`nBeta {0} z {1}`tB {0}`n" } }
    Expect-Fail 'strings: a missing placeholder is refused' (Invoke-Gate { & $checkStrings -Root $tree }) 'de/a\.tsv:2 placeholders \{0\} differ'
    $tree = New-StringsTree 'strings-placeholder-extra' @{ '*' = @{ 'a.tsv' = $good }; 'pl' = @{ 'a.tsv' = "Alfa`tA {0}`nBeta {0} z {1}`tB {0} of {1}`n" } }
    Expect-Fail 'strings: an extra placeholder is refused' (Invoke-Gate { & $checkStrings -Root $tree }) 'pl/a\.tsv:1 placeholders'
    $tree = New-StringsTree 'strings-placeholder-order' @{ '*' = @{ 'a.tsv' = $good }; 'sk' = @{ 'a.tsv' = "Alfa`tA`nBeta {0} z {1}`t{1} z {0}`n" } }
    Expect-Pass 'strings: placeholders in another order are fine' (Invoke-Gate { & $checkStrings -Root $tree })

    $tree = New-StringsTree 'strings-empty' @{ '*' = @{ 'a.tsv' = $good }; 'sk' = @{ 'a.tsv' = "Alfa`t  `nBeta {0} z {1}`tB {0} of {1}`n" } }
    Expect-Fail 'strings: an empty translation is refused' (Invoke-Gate { & $checkStrings -Root $tree }) 'sk/a\.tsv:1 empty sk translation'

    $tree = New-StringsTree 'strings-repeat' @{ '*' = @{ 'a.tsv' = $good; 'b.tsv' = "Alfa`tA`n" } }
    Expect-Fail 'strings: a key repeated in another file is refused' (Invoke-Gate { & $checkStrings -Root $tree }) 'en/b\.tsv:1 repeats the key of en/a\.tsv:2'
    $tree = New-StringsTree 'strings-repeat-same-file' @{ '*' = @{ 'a.tsv' = "$good`nAlfa`tA`n" } }
    Expect-Fail 'strings: a key repeated in one file is refused' (Invoke-Gate { & $checkStrings -Root $tree }) 'repeats the key'
    $tree = New-StringsTree 'strings-conflict' @{ '*' = @{ 'a.tsv' = $good; 'b.tsv' = "Alfa`tAlpha`n" } }
    Expect-Fail 'strings: a key with two translations is refused' (Invoke-Gate { & $checkStrings -Root $tree }) 'another translation than the same key'
    $tree = New-StringsTree 'strings-case' @{ '*' = @{ 'a.tsv' = $good; 'b.tsv' = "alfa`ta`nALFA`tA`n" } }
    Expect-Pass 'strings: keys that differ only by case are different keys' (Invoke-Gate { & $checkStrings -Root $tree })
    $tree = New-StringsTree 'strings-missing' @{ '*' = @{ 'a.tsv' = $good }; 'en' = @{ 'a.tsv' = "Beta {0} z {1}`tB {0} of {1}`n" } }
    Expect-Fail 'strings: a missing translation is still refused' (Invoke-Gate { & $checkStrings -Root $tree }) 'missing en translation: Alfa'
    $tree = New-StringsTree 'strings-malformed' @{ '*' = @{ 'a.tsv' = "$good`nno tab here`n" } }
    Expect-Fail 'strings: a line without a tab is reported' (Invoke-Gate { & $checkStrings -Root $tree }) 'malformed line'
    $tree = New-StringsTree 'strings-second-tab' @{ '*' = @{ 'a.tsv' = $good }; 'pl' = @{ 'a.tsv' = "Alfa`tA`tx`nBeta {0} z {1}`tB {0} of {1}`n" } }
    Expect-Fail 'strings: a line with a second tab, which the application skips, is reported' (Invoke-Gate { & $checkStrings -Root $tree }) 'pl/a\.tsv:1 malformed line'
    $tree = New-StringsTree 'strings-trailing-tab' @{ '*' = @{ 'a.tsv' = $good }; 'de' = @{ 'a.tsv' = "Alfa`tA`t`nBeta {0} z {1}`tB {0} of {1}`n" } }
    Expect-Fail 'strings: a tab after the translation is reported' (Invoke-Gate { & $checkStrings -Root $tree }) 'de/a\.tsv:1 malformed line'

    $tree = New-StringsTree 'strings-remove' @{ '*' = @{ 'a.tsv' = $good; 'b.tsv' = "# c`r`nAlfa`tA`r`nOther`tO`r`n" } }
    $removal = Invoke-Gate { & $checkStrings -Root $tree -RemoveRepeats }
    $left = [IO.File]::ReadAllText((Join-Path $tree 'src/winui/Strings/en/b.tsv'))
    Expect 'strings: -RemoveRepeats deletes only the repeated line and keeps the line endings' ($removal.Ok -and $left -ceq "# c`r`nOther`tO`r`n") "$($removal.Text) / $left"
    $tree = New-StringsTree 'strings-remove-conflict' @{ '*' = @{ 'a.tsv' = $good; 'b.tsv' = "Alfa`tAlpha`n" } }
    $removal = Invoke-Gate { & $checkStrings -Root $tree -RemoveRepeats }
    Expect 'strings: -RemoveRepeats never touches a conflicting translation' (!$removal.Ok -and [IO.File]::ReadAllText((Join-Path $tree 'src/winui/Strings/en/b.tsv')) -ceq "Alfa`tAlpha`n") $removal.Text

    # --- self-check.ps1 ---
    . (Join-Path $scripts 'self-check.ps1')
    $shell = (Get-Process -Id $PID).Path
    $trace = Join-Path $work 'selfcheck-writes.txt'
    # Four lines a second apart: longer than the stall limit, and never silent for that long.
    $standIn = Start-Process -FilePath $env:ComSpec -ArgumentList '/d', '/c', "(for /l %i in (1,1,4) do (echo x>>`"$trace`" & ping -n 2 127.0.0.1 >nul)) & exit 7" -WindowStyle Hidden -PassThru
    $run = Wait-NksSelfCheck -Process $standIn -Trace $trace -StallSeconds 3 -LimitSeconds 60 -PollMilliseconds 200
    Expect 'self-check: a run that keeps writing its trace is waited for and its exit code returned' (!$run.Hung -and $run.ExitCode -eq 7 -and $run.Seconds -ge 3 -and $run.TraceBytes -gt 0) ($run | Out-String)
    $trace = Join-Path $work 'selfcheck-silent.txt'
    $standIn = Start-Process -FilePath $shell -ArgumentList '-NoProfile', '-Command', "Set-Content -LiteralPath '$trace' -Value x; Start-Sleep -Seconds 60" -WindowStyle Hidden -PassThru
    $run = Wait-NksSelfCheck -Process $standIn -Trace $trace -StallSeconds 3 -LimitSeconds 60 -PollMilliseconds 200
    Expect 'self-check: a run that stops writing is stopped and reported as hung' ($run.Hung -and $null -eq $run.ExitCode -and $run.Seconds -lt 30 -and $standIn.WaitForExit(5000)) ($run | Out-String)
    $trace = Join-Path $work 'selfcheck-endless.txt'
    $standIn = Start-Process -FilePath $env:ComSpec -ArgumentList '/d', '/c', "for /l %i in (1,1,60) do (echo x>>`"$trace`" & ping -n 2 127.0.0.1 >nul)" -WindowStyle Hidden -PassThru
    $run = Wait-NksSelfCheck -Process $standIn -Trace $trace -StallSeconds 30 -LimitSeconds 2 -PollMilliseconds 200
    Expect 'self-check: a run that writes for longer than the limit is stopped' ($run.Hung -and $run.TraceBytes -gt 0 -and $run.Seconds -lt 30 -and $standIn.WaitForExit(5000)) ($run | Out-String)

    # --- check-includes.ps1 ---
    $checkIncludes = Join-Path $scripts 'check-includes.ps1'
    function New-IncludeTree([string]$name, [hashtable]$files) {
        $tree = Join-Path $work $name
        foreach ($file in $files.Keys) { Add-File $tree $file $files[$file] }
        New-Item -ItemType Directory -Force -Path (Join-Path $tree 'src') | Out-Null
        $tree
    }
    $acyclic = New-IncludeTree 'inc-acyclic' @{
        'src/a/x.hpp' = "#include `"b/y.hpp`"`n#include <vector>`n#include `"x2.hpp`"`n"; 'src/a/x2.hpp' = "`n"
        'src/b/y.hpp' = "#pragma once`n"; 'src/b/y.cpp' = "#include `"y.hpp`"`n"
    }
    Expect-Pass 'includes: a graph without a cycle passes' (Invoke-Gate { & $checkIncludes -Root $acyclic -Allowed (Join-Path $work 'none.allowed') })

    $cycle = New-IncludeTree 'inc-cycle' @{
        'src/a/x.hpp' = "#include `"b/y.hpp`"`n"; 'src/b/y.hpp' = "#include `"../a/x.hpp`"`n"; 'src/c/z.cpp' = "#include `"a/x.hpp`"`n"
    }
    $none = Join-Path $work 'none.allowed'
    Expect-Fail 'includes: a new cycle is refused with the files that make it' (Invoke-Gate { & $checkIncludes -Root $cycle -Allowed $none }) 'New include cycle: a -> b \(src/a/x\.hpp includes src/b/y\.hpp\)'
    $allowedBoth = Join-Path $work 'both.allowed'
    [IO.File]::WriteAllText($allowedBoth, "# both edges`na -> b`nb -> a  # why`n")
    Expect-Pass 'includes: the cycle passes when its edges are allowed, and an edge into it from outside is not an edge of it' (Invoke-Gate { & $checkIncludes -Root $cycle -Allowed $allowedBoth })
    $allowedOne = Join-Path $work 'one.allowed'
    [IO.File]::WriteAllText($allowedOne, "a -> b`n")
    Expect-Fail 'includes: a cycle edge that is not allowed is refused' (Invoke-Gate { & $checkIncludes -Root $cycle -Allowed $allowedOne }) 'New include cycle: b -> a'
    $allowedStale = Join-Path $work 'stale.allowed'
    [IO.File]::WriteAllText($allowedStale, "a -> b`nb -> a`nc -> a`n")
    Expect-Fail 'includes: an allowed edge that is no longer on a cycle must be deleted' (Invoke-Gate { & $checkIncludes -Root $cycle -Allowed $allowedStale }) "allowed edge 'c -> a' is not part of a cycle"
    Expect-Fail 'includes: the list does not allow a cycle that was broken' (Invoke-Gate { & $checkIncludes -Root $acyclic -Allowed $allowedBoth }) "allowed edge 'a -> b' is not part of a cycle"
    $triangle = New-IncludeTree 'inc-triangle' @{ 'src/a/1.hpp' = "#include `"b/2.hpp`"`n"; 'src/b/2.hpp' = "#include `"c/3.hpp`"`n"; 'src/c/3.hpp' = "#include `"a/1.hpp`"`n" }
    $triangleResult = Invoke-Gate { & $checkIncludes -Root $triangle -Allowed $none }
    Expect 'includes: a cycle through three directories is found' (!$triangleResult.Ok -and ($triangleResult.Text -split "`n" | Where-Object { $_ -like 'New include cycle:*' }).Count -eq 3) $triangleResult.Text
    $badList = Join-Path $work 'bad.allowed'
    [IO.File]::WriteAllText($badList, "not an edge`n")
    Expect-Fail 'includes: a malformed allowed list is refused' (Invoke-Gate { & $checkIncludes -Root $acyclic -Allowed $badList }) 'Malformed line'

    # --- plan-checks.ps1 ---
    $planChecks = Join-Path $scripts 'plan-checks.ps1'
    $table = Join-Path $work 'table.tsv'
    $rows = @(
        '# invented table', "src/ui/*.cpp`tall`t-`t-`t-`t-`t",
        "src/ui/special/**`tui-.*`t-`t-`tsettings`t-`tspecial note", "src/winui/Strings/**`t-`tyes`tyes`t-`t-`t",
        "src/winui/Process*`t-`tyes`tyes`tprocesses,services`t-`t", "src/winui/**`t-`tyes`tyes`tall`t-`t",
        "docs/**`t-`t-`t-`t-`t-`tdocumentation", "setup/*.iss`t-`t-`t-`t-`tyes`t"
    )
    [IO.File]::WriteAllText($table, ($rows -join "`n") + "`n")
    $plan = & $planChecks -Root $work -Table $table -PassThru -Files 'src/ui/a.cpp', 'src/ui/special/b.cpp', 'src/winui/ProcessTable.cs', 'src/winui/Other.cs', 'docs/x.md', 'setup/a.iss', 'tools/new.ps1'
    Expect 'plan: a native source selects the full native run and the include check' ($plan.Plan.Native -like '*-Test*' -and $plan.Plan.Includes -like '*check-includes*') ($plan.Plan | Out-String)
    Expect 'plan: the first row that matches wins and its test pattern stays out of the full run' ($plan.Plan.Native -notlike '*ui-*') $plan.Plan.Native
    Expect 'plan: managed files select the compile and the strings check, and pages of the virtual machine' ($plan.Plan.Compile -like '*-WinUI*' -and $plan.Plan.Strings -like '*check-strings*' -and $plan.Plan.Vm -eq 'all pages in the virtual machine') ($plan.Plan | Out-String)
    Expect 'plan: a file that nothing verifies is listed with its reason' ($plan.Nothing -contains 'docs/x.md (documentation)') ($plan.Nothing -join ',')
    Expect 'plan: a file that is not in the table is listed separately' ($plan.Unknown.Count -eq 1 -and $plan.Unknown[0] -eq 'tools/new.ps1') ($plan.Unknown -join ',')
    Expect 'plan: the installer test is selected by its row' ($plan.Plan.Installer -like '*test-upgrade*') ($plan.Plan | Out-String)
    $plan = & $planChecks -Root $work -Table $table -PassThru -Files 'src/ui/special/b.cpp', 'src/winui/ProcessTable.cs'
    Expect 'plan: only the tests of the matching rows run and the pages are named' ($plan.Plan.Native -like '*ctest*-R "ui-.*"*' -and $plan.Plan.Vm -eq 'pages in the virtual machine: processes, services, settings' -and $plan.Notes -contains 'src/ui/special/**: special note') ($plan.Plan | Out-String)
    $plan = & $planChecks -Root $work -Table $table -PassThru -Files 'docs/x.md'
    Expect 'plan: a documentation change selects nothing' (!($plan.Plan.PSObject.Properties.Value | Where-Object { $_ })) ($plan.Plan | Out-String)
    $text = (Invoke-Gate { & $planChecks -Root $work -Table $table -Files 'src/ui/a.cpp', 'tools/new.ps1' }).Text
    Expect 'plan: the printed plan names the checks and the files outside the table' ($text -match 'native\s+pwsh' -and $text -match 'Not in the table' -and $text -match 'tools/new\.ps1') $text

    Expect-Pass 'plan: the table covers every file of a list' (Invoke-Gate { & $planChecks -Root $work -Table $table -Verify -Files 'src/ui/a.cpp', 'src/ui/special/b.cpp', 'src/winui/Strings/en/a.tsv', 'src/winui/Process.cs', 'src/winui/Other.cs', 'docs/a/b.md', 'setup/a.iss' })
    Expect-Fail 'plan: a tracked file without a row fails' (Invoke-Gate { & $planChecks -Root $work -Table $table -Verify -Files 'src/ui/a.cpp', 'src/newdir/a.cpp' }) 'covers the tracked file src/newdir/a\.cpp'
    Expect-Fail 'plan: a row that matches nothing fails' (Invoke-Gate { & $planChecks -Root $work -Table $table -Verify -Files 'src/ui/a.cpp', 'src/ui/special/b.cpp', 'src/winui/Strings/en/a.tsv', 'src/winui/Process.cs', 'src/winui/Other.cs', 'docs/a.md' }) "Row 8 'setup/\*\.iss' matches no tracked file"
    $malformedTable = Join-Path $work 'malformed.tsv'
    foreach ($case in @(@("src/a/**`tall`tmaybe`t-`t-`t-", 'compile, strings and installer'), @("src/a/**`tall`t-`t-`tnowhere`t-", 'unknown page'), @("src/a/**`t(`t-`t-`t-`t-", 'not a regular expression'),
                        @("src/a/**`tall", 'expected 6 or 7'), @("src\a\**`tall`t-`t-`t-`t-", 'forward slashes'), @("src/a/**`t`t-`t-`t-`t-", 'native column is empty'))) {
        [IO.File]::WriteAllText($malformedTable, $case[0] + "`n")
        Expect-Fail "plan: a malformed row is refused ($($case[1]))" (Invoke-Gate { & $planChecks -Root $work -Table $malformedTable -Verify -Files 'src/a/b.cpp' }) $case[1]
    }

    # --- the gates on this repository ---
    Expect-Pass 'repository: every tracked file has a row in scripts/plan-checks.tsv' (Invoke-Gate { & $planChecks -Root $Root -Verify })
    Expect-Pass 'repository: no include cycle outside scripts/include-cycles.allowed' (Invoke-Gate { & $checkIncludes -Root $Root })
    Expect-Pass 'repository: the translations are complete and consistent' (Invoke-Gate { & $checkStrings -Root $Root })
    Expect-Pass 'repository: the workflow passes its check' (Invoke-Gate { & (Join-Path $scripts 'check-workflow.ps1') -Path (Join-Path $Root '.github/workflows/ci.yml') })
} finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}

if ($failures.Count) { $failures | ForEach-Object { Write-Host "FAILED: $_" }; throw "$($failures.Count) of $checks script gate checks failed." }
Write-Host "SCRIPT-GATES-OK: $checks checks passed."
