# Releasing

## How a release is made

The version is set in `CMakeLists.txt` (`project(... VERSION x.y.z)`) and in `src/winui/NksTaskMgr.WinUI.csproj` (`<Version>`). A release is a tag `vX.Y.Z` pushed to `master`; `.github/workflows/ci.yml` does the rest:

1. The `build` job checks the workflow with `scripts/check-workflow.ps1`, checks the UI translations, builds the native core and runs its tests, imports the signing certificate when the repository has the signing secrets, publishes the Native AOT application, builds the setup and the portable ZIP with `scripts/package.ps1`, and fails when the package version differs from the tag. A build without the secrets (a fork) produces unsigned packages.
2. The `release` job runs only for a tag. For a signed build it takes the update helper from the new ZIP and runs `nks-update-worker.exe --verify-installer` on the new setup and on the setup of the release that is offered now, which it downloads with `gh`. If either is refused, nothing is published. For an unsigned build it says that the step is skipped.
3. The `release` job creates the GitHub release with the packages attached and marks it as the latest.

Installed copies learn about a release from the latest published release of the repository (not a draft, not a prerelease). They offer it only when its version is higher than the installed one, download the setup, and start it only after the update helper has verified its signature, the pinned publisher key and its version.

### The check of the helper

```powershell
nks-update-worker.exe --verify-installer <setup>
```

It runs the checks the helper runs before it starts a downloaded setup, prints one line and starts nothing. `ACCEPTED version=<x.y.z+revision> sha256=<hash> size=<bytes>` or `REFUSED class=<name> code=<exit code> error=0x<Windows error>`. Exit codes:

| Code | Meaning |
| --- | --- |
| 0 | accepted: the helper would start this setup |
| 2 | wrong command line |
| 3 | the check could not finish (the file could not be read, or changed meanwhile) |
| 10 | this build of the helper carries no publisher key, so it accepts no setup |
| 11 | the file is missing, is a directory or a link, or is not on a local fixed drive |
| 12 | no Authenticode signature, or one that does not verify on this machine |
| 13 | a valid signature of another key than the pinned one |
| 14 | not a setup of this product, or its version cannot be read |
| 15 | signed, but empty or above the package size limit |
| 1460 | the 120 second limit of the helper ended first |

The signature verifies only when the NKS Hub certificate (`docs/nks-hub-codesign.cer`) is trusted on the machine, so the release job imports it into the machine stores of the runner before the step.

### Checking an upgrade on a test machine

`scripts/test-upgrade.ps1` installs a previous setup, installs the new one over it while a hidden copy runs, and uninstalls. It changes the machine, so it refuses to run unless the machine carries a marker: the machine-wide environment variable `NKS_DISPOSABLE_MACHINE` with the value `install-and-remove-everything`. Set the marker only on a virtual machine or a test computer that is reset afterwards:

```powershell
[Environment]::SetEnvironmentVariable('NKS_DISPOSABLE_MACHINE', 'install-and-remove-everything', 'Machine')
.\scripts\test-upgrade.ps1 -PreviousSetup <old setup> -NewSetup <new setup> -ExpectedVersion <x.y.z> -Smoke
```

`-Smoke` runs the self-check of the installed build once in each language of the application (cs, en, de, sk, pl), because a check that compares a translated text can pass in one language and fail in another. A run has no fixed time limit: it is stopped when its trace file has not grown for 180 seconds or after 900 seconds. An elevated copy of the application ignores `--smoke`, so with administrator rights the script reports the self-check as `NOT MEASURED`.

Add `-AllUsers` in an elevated shell to test the Program Files installation and the registration as the replacement of Task Manager. A release is therefore tested twice: for the current user with `-Smoke`, and from an elevated shell with `-AllUsers`. The script prints a `PASS` or `FAIL` line per step, a `NOT MEASURED` line for a check it could not make, and ends with exit code 0 only when nothing failed. The header of the script lists the steps.

## After a bad release

Installed copies only move to a higher version, so a release cannot be taken back from the copies that installed it; a fix is a new release with a higher version. What can be stopped is the offer:

1. Make the release stop being the latest. Either mark it as a prerelease (`gh release edit vX.Y.Z --prerelease`) or delete it (`gh release delete vX.Y.Z --yes`). The channel then offers the newest remaining published release.
2. Clients that already downloaded the bad setup throw it away: when the Updates window finds that the offered version is the installed one or older, it deletes the downloaded setups of higher versions and says so. A client that has not opened the Updates window since keeps the file until it does; before a downloaded setup is started, the window asks the channel again and does not start it when the channel no longer offers that version.
3. Publish the fix as a new tag with a higher version than the bad one. The release job verifies it against the release that is offered at that moment.
