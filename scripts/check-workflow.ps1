#Requires -Version 7.2
<#
.SYNOPSIS
Fails when a workflow uses an action that is not pinned to a full commit SHA, or when the signing secrets can be read
by more than one step. Reads the file only; needs neither gh nor a network.
#>
[CmdletBinding()]
param(
    [string]$Path = (Join-Path $PSScriptRoot '../.github/workflows/ci.yml'),
    [string]$SigningSecretPattern = '^SIGNING_'
)
$ErrorActionPreference = 'Stop'

# Workflows are read as block-style YAML, line by line. Anything this reader cannot place is reported, never skipped.
function Get-WorkflowFindings([string[]]$Lines, [string]$SecretPattern) {
    $problems = [Collections.Generic.List[string]]::new()
    $readers = [Collections.Generic.List[object]]::new()
    $actions = 0
    $job = ''; $jobIndent = -1; $inJobs = $false
    $stepsIndent = -1; $itemIndent = -1; $step = -1
    $scalarIndent = -1; $expression = $false
    for ($i = 0; $i -lt $Lines.Count; ++$i) {
        $line = $Lines[$i]; $number = $i + 1
        if ($line.Trim().Length -eq 0) { continue }
        if ($line -match '^\s*\t') { $problems.Add("line ${number}: a tab in the indentation"); continue }
        $indent = $line.Length - $line.TrimStart(' ').Length
        $inScalar = $scalarIndent -ge 0 -and $indent -gt $scalarIndent
        if (!$inScalar) {
            $scalarIndent = -1
            if ($line.TrimStart().StartsWith('#')) { continue }
            if ($indent -eq 0) { $inJobs = $line -match '^jobs\s*:'; $job = ''; $jobIndent = -1; $stepsIndent = $itemIndent = $step = -1 }
            elseif ($inJobs) {
                if ($jobIndent -lt 0) { $jobIndent = $indent }
                if ($indent -eq $jobIndent) { $job = ($line.Trim() -replace '\s*:.*$', ''); $stepsIndent = $itemIndent = $step = -1 }
                elseif ($stepsIndent -ge 0 -and $line -match '^\s*-(\s|$)' -and ($itemIndent -lt 0 -or $indent -eq $itemIndent)) { $itemIndent = $indent; ++$step }
                elseif ($stepsIndent -ge 0 -and ($indent -le $stepsIndent -or ($itemIndent -ge 0 -and $indent -lt $itemIndent))) { $stepsIndent = $itemIndent = -1 }
                if ($line -match '^\s*steps\s*:\s*(#.*)?$') { $stepsIndent = $indent; $itemIndent = -1; $step = -1 }
            }
            if ($line -match '\buses\s*:') {
                if ($line -notmatch '^\s*(?:-\s+)?uses\s*:\s*(?<value>\S+)\s*(?:#.*)?$') { $problems.Add("line ${number}: this 'uses' cannot be read; write it as 'uses: owner/repository@<commit SHA> # tag'") }
                else {
                    ++$actions
                    $value = $Matches.value.Trim("'", '"')
                    $pinned = $value.StartsWith('./') -or $value -cmatch '^[\w.-]+/[\w.-]+(/[^@\s]+)?@[0-9a-f]{40}$' -or $value -cmatch '^docker://\S+@sha256:[0-9a-f]{64}$'
                    if (!$pinned) { $problems.Add("line ${number}: '$value' is not pinned to a full 40-digit commit SHA") }
                }
            }
            # The text of a block scalar is indented deeper than its key, which may follow the dash of a list item.
            if ($line -match ':\s*[|>][-+0-9]*\s*(#.*)?$') { $scalarIndent = $line.Length - ($line.TrimStart(' ') -replace '^-\s+', '').Length }
        }
        # A secret is read through an expression; a condition is one even without the braces.
        $segments = [Collections.Generic.List[string]]::new()
        $rest = $line
        if ($expression) {
            $end = $rest.IndexOf('}}')
            if ($end -lt 0) { $segments.Add($rest); $rest = '' } else { $segments.Add($rest.Substring(0, $end)); $rest = $rest.Substring($end + 2); $expression = $false }
        }
        while (($start = $rest.IndexOf('${{')) -ge 0) {
            $rest = $rest.Substring($start + 3); $end = $rest.IndexOf('}}')
            if ($end -lt 0) { $segments.Add($rest); $rest = ''; $expression = $true } else { $segments.Add($rest.Substring(0, $end)); $rest = $rest.Substring($end + 2) }
        }
        if (!$inScalar -and $line -match '^\s*(?:-\s+)?if\s*:\s*(?<condition>.+)$') { $segments.Add($Matches.condition) }
        if (!$inScalar -and $line -match '^\s*secrets\s*:\s*inherit\b') { $segments.Add('secrets') }
        foreach ($segment in $segments) {
            foreach ($match in [regex]::Matches($segment, "(?i)\bsecrets\b(?:\s*\.\s*(?<name>[A-Za-z_][A-Za-z0-9_-]*)|\s*\[\s*'(?<name>[^']+)'\s*\])?")) {
                # A reference without one fixed name, such as toJSON(secrets), reads every secret.
                $name = $match.Groups['name'].Value
                if ($name -and $name -notmatch $SecretPattern) { continue }
                $readers.Add([pscustomobject]@{ Line = $number; Job = $job; Step = $(if ($stepsIndent -ge 0 -and $itemIndent -ge 0) { $step } else { -1 }) })
            }
        }
    }
    if ($actions -eq 0) { $problems.Add('no action was found; this reader does not understand the file') }
    foreach ($reader in $readers | Where-Object Step -lt 0) {
        $problems.Add("line $($reader.Line): the signing secrets are referenced outside a step, where every step of the job can read them")
    }
    $steps = @($readers | Where-Object Step -ge 0 | Group-Object Job, Step)
    if ($steps.Count -gt 1) {
        $where = ($steps | ForEach-Object { "job '$($_.Group[0].Job)' step $($_.Group[0].Step + 1) (line $($_.Group[0].Line))" }) -join ', '
        $problems.Add("the signing secrets are referenced by $($steps.Count) steps, only one may read them: $where")
    }
    [pscustomobject]@{ Problems = $problems; Actions = $actions; SecretSteps = $steps.Count }
}

# The reader itself is checked first: a reader that stops seeing a violation would pass every workflow.
$bad = @'
env:
  KEY: ${{ secrets.SIGNING_KEY }}
jobs:
  one:
    steps:
      - uses: actions/checkout@v5
      - uses: actions/checkout@fbc6f39 # v5
      - { uses: actions/cache@v4 }
      - name: First
        env:
          KEY: ${{ secrets.SIGNING_KEY }}
        run: echo
      - name: Second
        run: |
          echo "${{ secrets['SIGNING_PASSWORD'] }}"
  two:
    steps:
      - run: echo ${{ toJSON(secrets) }}
'@ -split "`r?`n"
$good = @'
jobs:
  one:
    steps:
      - uses: actions/checkout@fbc6f3992d24b796d5a048ff273f7fcc4a7b6c09 # v5.1.0
      - uses: ./local/action
      - name: Sign
        env:
          KEY: ${{ secrets.SIGNING_KEY }}
          PASSWORD: ${{ secrets.SIGNING_PASSWORD }}
        run: |
          # uses: this line belongs to the script
          echo "${{ secrets.OTHER_TOKEN }}"
      - run: echo ${{ secrets.OTHER_TOKEN }}
'@ -split "`r?`n"
$seen = Get-WorkflowFindings $bad '^SIGNING_'
$clean = Get-WorkflowFindings $good '^SIGNING_'
if ($seen.Problems.Count -ne 5 -or $seen.SecretSteps -ne 3 -or $clean.Problems.Count -ne 0 -or $clean.Actions -ne 2 -or $clean.SecretSteps -ne 1) {
    throw "The workflow reader no longer tells its own samples apart: $($seen.Problems.Count) problems and $($seen.SecretSteps) steps in the bad one, $($clean.Problems.Count) problems in the good one."
}

$file = (Resolve-Path -LiteralPath $Path).Path
$found = Get-WorkflowFindings ([IO.File]::ReadAllLines($file)) $SigningSecretPattern
if ($found.Problems.Count) {
    $found.Problems | ForEach-Object { Write-Host "$(Split-Path $file -Leaf): $_" }
    throw "$($found.Problems.Count) workflow problems."
}
Write-Host "$(Split-Path $file -Leaf): $($found.Actions) actions pinned to a commit SHA, signing secrets read by $($found.SecretSteps) step(s)."
