#Requires -Version 7.2
<#
.SYNOPSIS
Fails when a Loc.T/Loc.F literal in the WinUI sources has no translation in one of the languages, when a translation is empty
or has other placeholders than its key, when a key repeats inside one language (with the same or another translation), and
when a line is not one key, one tab and one translation: the application skips such a line.
With -RemoveRepeats the later lines that repeat a key with the very same translation are deleted from the files first; a key with
another translation is never touched.
#>
[CmdletBinding()]
param([string]$Root = (Join-Path $PSScriptRoot '..'), [switch]$RemoveRepeats)
$ErrorActionPreference = 'Stop'
$winui = Join-Path $Root 'src/winui'
$languages = 'en', 'de', 'sk', 'pl'

function Unescape-Tsv([string]$value) {
    [regex]::Replace($value, '\\(.)', { param($m) switch ($m.Groups[1].Value) { 't' { "`t" } 'n' { "`n" } 'r' { "`r" } default { $m.Groups[1].Value } } })
}
function Unescape-CSharp([string]$value) {
    [regex]::Replace($value, '\\(u[0-9a-fA-F]{4}|.)', {
        param($m) $e = $m.Groups[1].Value
        if ($e.Length -eq 5) { return [string][char][Convert]::ToInt32($e.Substring(1), 16) }
        switch -CaseSensitive ($e) { 't' { "`t" } 'n' { "`n" } 'r' { "`r" } '0' { "`0" } default { $e } }
    })
}

$keys = @{}
$drop = @{}
$problems = [Collections.Generic.List[string]]::new()
$placeholder = [regex]'\{(?<index>\d+)(?:,-?\d+)?(?::[^}]*)?\}'
function Get-Placeholders([string]$text) { (@($placeholder.Matches($text) | ForEach-Object { [int]$_.Groups['index'].Value } | Sort-Object) -join ',') }
foreach ($language in $languages) {
    $keys[$language] = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $seen = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    foreach ($file in Get-ChildItem (Join-Path $winui "Strings/$language") -Filter *.tsv -ErrorAction SilentlyContinue) {
        $number = 0
        foreach ($line in [IO.File]::ReadAllLines($file.FullName)) {
            ++$number
            if ($line.Length -eq 0 -or $line[0] -eq '#') { continue }
            $where = "$language/$($file.Name):$number"
            $tab = $line.IndexOf("`t")
            if ($tab -le 0 -or $line.IndexOf("`t", $tab + 1) -ge 0) { $problems.Add("$where malformed line (one key, one tab and one translation are needed): $line"); continue }
            $key = Unescape-Tsv $line.Substring(0, $tab)
            $translation = Unescape-Tsv $line.Substring($tab + 1)
            if ($translation.Trim().Length -eq 0) { $problems.Add("$where empty $language translation: $key"); continue }
            if ((Get-Placeholders $key) -ne (Get-Placeholders $translation)) {
                $problems.Add("$where placeholders {$(Get-Placeholders $translation)} differ from the key's {$(Get-Placeholders $key)}: $key")
            }
            if ($seen.ContainsKey($key)) {
                $first = $seen[$key]
                if ($RemoveRepeats -and $first.Translation -ceq $translation) {
                    if (!$drop.ContainsKey($file.FullName)) { $drop[$file.FullName] = [Collections.Generic.HashSet[int]]::new() }
                    [void]$drop[$file.FullName].Add($number)
                    continue
                }
                $kind = if ($first.Translation -ceq $translation) { "repeats the key of $($first.Where)" } else { "has another translation than the same key at $($first.Where)" }
                $problems.Add("$where $kind ($language): $key")
                continue
            }
            $seen[$key] = @{ Where = $where; Translation = $translation }
            [void]$keys[$language].Add($key)
        }
    }
}

foreach ($path in $drop.Keys) {
    $raw = [IO.File]::ReadAllText($path)
    $eol = if ($raw.Contains("`r`n")) { "`r`n" } else { "`n" }
    $lines = [IO.File]::ReadAllLines($path)
    $kept = for ($i = 0; $i -lt $lines.Count; ++$i) { if (!$drop[$path].Contains($i + 1)) { $lines[$i] } }
    [IO.File]::WriteAllText($path, ((@($kept) -join $eol) + $(if ($raw.EndsWith("`n")) { $eol } else { '' })), [Text.UTF8Encoding]::new($false))
    Write-Host "Removed $($drop[$path].Count) repeated line(s) from $path"
}

$call = [regex]'Loc\.(?<kind>[TF])\(\s*(?<prefix>[$@]*)"(?<text>(?:[^"\\]|\\.)*)"'
foreach ($file in Get-ChildItem $winui -Filter *.cs) {
    $source = [IO.File]::ReadAllText($file.FullName)
    foreach ($match in $call.Matches($source)) {
        $line = ($source.Substring(0, $match.Index) -split "`n").Count
        if ($match.Groups['prefix'].Value) { $problems.Add("$($file.Name):$line interpolated or verbatim key; use Loc.F with placeholders"); continue }
        $text = Unescape-CSharp $match.Groups['text'].Value
        foreach ($language in $languages) {
            if (!$keys[$language].Contains($text)) { $problems.Add("$($file.Name):$line missing $language translation: $text") }
        }
    }
}
if ($problems.Count) { $problems | Select-Object -First 50 | ForEach-Object { Write-Host $_ }; throw "$($problems.Count) localization problems." }
Write-Host "Localization keys complete for $($languages -join ', ')."
