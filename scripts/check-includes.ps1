#Requires -Version 7.2
<#
.SYNOPSIS
Fails when the #include graph between the directories of src/ has a cycle that is not on the allowed list, or when the allowed
list names an edge that no longer belongs to a cycle.
.DESCRIPTION
A module is a directory directly under src/. An edge A -> B means that a native source or header of A includes a file of B with
a quoted include, resolved against the folder of the including file and then against src/. The edges that lie on a cycle (both
ends in the same strongly connected component) have to be listed in scripts/include-cycles.allowed, one "a -> b" per line;
the list may only shrink: a new cycle edge and a listed edge that is no longer on a cycle both fail.
#>
[CmdletBinding()]
param(
    [string]$Root = (Join-Path $PSScriptRoot '..'),
    [string]$Allowed = (Join-Path $PSScriptRoot 'include-cycles.allowed'),
    [switch]$Graph
)
$ErrorActionPreference = 'Stop'
$Root = (Resolve-Path -LiteralPath $Root).Path
$source = Join-Path $Root 'src'
$include = [regex]'(?m)^[ \t]*#[ \t]*include[ \t]*"(?<name>[^"\r\n]+)"'

function Get-ModuleName([string]$path) {
    $relative = [IO.Path]::GetRelativePath($source, $path)
    if ($relative.StartsWith('..') -or [IO.Path]::IsPathRooted($relative)) { return $null }
    $parts = $relative -split '[\\/]'
    if ($parts.Count -lt 2) { return $null }
    $parts[0]
}

# edges[A][B] = "src/a/file includes src/b/file", the first example found.
$edges = @{}
foreach ($file in Get-ChildItem $source -Recurse -File | Where-Object { $_.Extension -in '.c', '.cpp', '.h', '.hpp' }) {
    $from = Get-ModuleName $file.FullName
    if (!$from) { continue }
    foreach ($match in $include.Matches([IO.File]::ReadAllText($file.FullName))) {
        $name = $match.Groups['name'].Value
        $target = $null
        foreach ($base in $file.DirectoryName, $source) {
            $candidate = [IO.Path]::GetFullPath((Join-Path $base $name))
            if (Test-Path -LiteralPath $candidate -PathType Leaf) { $target = $candidate; break }
        }
        if (!$target) { continue }
        $to = Get-ModuleName $target
        if (!$to -or $to -eq $from) { continue }
        if (!$edges.ContainsKey($from)) { $edges[$from] = @{} }
        if (!$edges[$from].ContainsKey($to)) {
            $edges[$from][$to] = "$([IO.Path]::GetRelativePath($Root, $file.FullName) -replace '\\', '/') includes $([IO.Path]::GetRelativePath($Root, $target) -replace '\\', '/')"
        }
    }
}

# Tarjan's strongly connected components; a component with more than one module is a cycle.
$index = @{}; $low = @{}; $onStack = @{}; $stack = [Collections.Generic.Stack[string]]::new(); $component = @{}
$counter = 0; $componentCount = 0
function Visit([string]$node) {
    $script:index[$node] = $script:low[$node] = $script:counter++
    $script:stack.Push($node); $script:onStack[$node] = $true
    foreach ($next in @($script:edges[$node].Keys | Sort-Object)) {
        if (!$script:index.ContainsKey($next)) { Visit $next; $script:low[$node] = [Math]::Min($script:low[$node], $script:low[$next]) }
        elseif ($script:onStack[$next]) { $script:low[$node] = [Math]::Min($script:low[$node], $script:index[$next]) }
    }
    if ($script:low[$node] -eq $script:index[$node]) {
        do { $member = $script:stack.Pop(); $script:onStack[$member] = $false; $script:component[$member] = $script:componentCount } while ($member -ne $node)
        ++$script:componentCount
    }
}
$nodes = @(@($edges.Keys) + @($edges.Values | ForEach-Object { $_.Keys }) | Sort-Object -Unique)
foreach ($node in $nodes) { if (!$index.ContainsKey($node)) { Visit $node } }

$cycleEdges = [Collections.Generic.SortedDictionary[string, string]]::new([StringComparer]::Ordinal)
foreach ($from in $edges.Keys) {
    foreach ($to in $edges[$from].Keys) {
        if ($component[$from] -eq $component[$to]) { $cycleEdges["$from -> $to"] = $edges[$from][$to] }
    }
}
if ($Graph) {
    foreach ($from in $edges.Keys | Sort-Object) { foreach ($to in $edges[$from].Keys | Sort-Object) { Write-Host "$from -> $to$(if ($cycleEdges.ContainsKey("$from -> $to")) { '  (cycle)' })" } }
}

$permitted = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
if (Test-Path -LiteralPath $Allowed) {
    foreach ($line in [IO.File]::ReadAllLines($Allowed)) {
        $text = ($line -replace '#.*$', '').Trim()
        if ($text.Length -eq 0) { continue }
        if ($text -notmatch '^(?<a>[\w.-]+)\s*->\s*(?<b>[\w.-]+)$') { throw "Malformed line in $Allowed (expected 'a -> b'): $line" }
        [void]$permitted.Add("$($Matches.a) -> $($Matches.b)")
    }
}

$problems = [Collections.Generic.List[string]]::new()
foreach ($edge in $cycleEdges.Keys) {
    if (!$permitted.Contains($edge)) { $problems.Add("New include cycle: $edge ($($cycleEdges[$edge])). Move the shared declaration to a header that both directories can include, or to the lower of the two.") }
}
foreach ($edge in $permitted) {
    if (!$cycleEdges.ContainsKey($edge)) { $problems.Add("The allowed edge '$edge' is not part of a cycle any more; delete it from $(Split-Path $Allowed -Leaf) so the list only shrinks.") }
}
if ($problems.Count) { $problems | ForEach-Object { Write-Host $_ }; throw "$($problems.Count) include cycle problems." }
Write-Host "Include graph of $($nodes.Count) directories of src/: $($cycleEdges.Count) edges on cycles, all on the allowed list."
