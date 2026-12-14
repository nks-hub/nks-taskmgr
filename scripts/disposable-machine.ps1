<#
.SYNOPSIS
The marker of a disposable machine. Dot-source this file and call Assert-DisposableMachine at the top of every script that
installs or uninstalls the product or touches the registration as the Task Manager replacement.

.DESCRIPTION
The marker is the machine-wide environment variable NKS_DISPOSABLE_MACHINE with the value install-and-remove-everything.
It is read from the machine scope of the registry, not from the environment of the calling shell, so it has to be set on
purpose, with administrator rights, on the machine that may be changed:

    [Environment]::SetEnvironmentVariable('NKS_DISPOSABLE_MACHINE', 'install-and-remove-everything', 'Machine')

Set it only on a virtual machine or a test computer that is reset or thrown away afterwards. Remove it with the same call
and the value $null.
#>
$script:DisposableMarkerName = 'NKS_DISPOSABLE_MACHINE'
$script:DisposableMarkerValue = 'install-and-remove-everything'

function Test-DisposableMachine {
    [Environment]::GetEnvironmentVariable($script:DisposableMarkerName, 'Machine') -ceq $script:DisposableMarkerValue
}

<# Returns when the marker is present; otherwise prints what the script would have changed and ends it with exit code 2. #>
function Assert-DisposableMachine([string]$Script, [string[]]$Changes) {
    if (Test-DisposableMachine) { return }
    Write-Host "REFUSED $Script runs only on a disposable machine, and this machine does not carry the marker."
    Write-Host "  Marker: the machine-wide environment variable $($script:DisposableMarkerName) with the value $($script:DisposableMarkerValue)."
    Write-Host '  Without it the script would have changed:'
    foreach ($change in $Changes) { Write-Host "    - $change" }
    Write-Host '  On a virtual machine or test computer that may be reset, set the marker (as administrator) and run the script again:'
    Write-Host "    [Environment]::SetEnvironmentVariable('$($script:DisposableMarkerName)', '$($script:DisposableMarkerValue)', 'Machine')"
    exit 2
}
