<#
.SYNOPSIS
Wait-NksSelfCheck waits for a started --smoke run of the application. scripts/build.ps1 and scripts/test-upgrade.ps1 load it.

.DESCRIPTION
A run takes minutes and its length depends on the machine, so no fixed limit fits it: the run is healthy while its trace
file grows. A run that writes nothing for -StallSeconds, or that lasts longer than -LimitSeconds, is stopped and reported
as hung. An elevated copy of the application ignores --smoke and opens an ordinary window, so the callers start a run only
without administrator rights.
#>
function Wait-NksSelfCheck {
    param(
        [Parameter(Mandatory)][Diagnostics.Process]$Process,
        [Parameter(Mandatory)][string]$Trace,
        [int]$StallSeconds = 180,
        [int]$LimitSeconds = 900,
        [int]$PollMilliseconds = 5000
    )
    $total = [Diagnostics.Stopwatch]::StartNew(); $quiet = [Diagnostics.Stopwatch]::StartNew()
    $lastSize = -1; $size = 0; $hung = $false
    while (!$Process.WaitForExit($PollMilliseconds)) {
        $size = if (Test-Path -LiteralPath $Trace) { (Get-Item -LiteralPath $Trace).Length } else { 0 }
        if ($size -ne $lastSize) { $lastSize = $size; $quiet.Restart() }
        if ($quiet.Elapsed.TotalSeconds -gt $StallSeconds -or $total.Elapsed.TotalSeconds -gt $LimitSeconds) { $hung = $true; break }
    }
    if ($hung) { Stop-Process -Id $Process.Id -Force -ErrorAction SilentlyContinue }
    [pscustomobject]@{ Hung = $hung; ExitCode = $(if ($hung) { $null } else { $Process.ExitCode }); Seconds = [int]$total.Elapsed.TotalSeconds; TraceBytes = $size }
}
