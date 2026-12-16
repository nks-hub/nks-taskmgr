# NKS Task Manager
[![Indexed on TensorBlock MCP Index](https://mcp-index.tensorblock.co/v1/servers/github-nks-hub-nks-taskmgr-df46a19a/badge.svg)](https://www.tensorblock.co/mcp/servers/github-nks-hub-nks-taskmgr-df46a19a)


[![CI](https://github.com/nks-hub/nks-taskmgr/actions/workflows/ci.yml/badge.svg)](https://github.com/nks-hub/nks-taskmgr/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/nks-hub/nks-taskmgr?include_prereleases)](https://github.com/nks-hub/nks-taskmgr/releases)
![Development](https://img.shields.io/badge/status-in%20development-8b6f47)
![Windows](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-0078d4)
![C++](https://img.shields.io/badge/C%2B%2B-20-00599c)
![.NET](https://img.shields.io/badge/.NET-10-512BD4)
![License](https://img.shields.io/badge/license-MIT-green)

A Windows process and system monitor with a C#/WinUI 3 Native AOT interface and a C++20 core. The interface is available in Czech, English, German, Slovak and Polish.

![Performance view with a time clicked in the CPU graph and the processes of that time below it](docs/screenshots/performance.png)

## Features

- 🔎 **Processes** - Table, tree and application groups with search, sorting, column layout, branch totals and process details (threads, modules, memory map, handles, signatures); a Memory column with the private working set as in Task Manager, a GPU column and 20 optional columns (CPU time, start time, session, pools, page faults, I/O operations, user, command line, path, platform, elevation, GDI and USER objects); switch to an application's window and analyze a process's wait chain.
- 📊 **Performance** - CPU per logical processor with optional kernel time, up time and handle count, memory with its composition (in use, modified, standby, free, compressed), pagefile, disks with type, system disk, pagefile and SMART/NVMe health, GPU engines, memory, driver version and DirectX level, network adapters with IP addresses, network name and totals since start.
- 🛠️ **Services** - State filters, accounts, dependencies, shared host processes, start/stop/restart with a dependency plan and startup type changes.
- 👥 **Users** - Logged-on sessions with resource totals, disconnect, log off and send message.
- 🚀 **Startup** - Run keys, Startup folders, logon tasks and Store app startup tasks with publisher signatures and startup impact; enable or disable them the way Windows does. Shows the last BIOS time and whether an item is running; optional columns for startup type, CPU and disk at startup, disabled time and command line.
- 📅 **App history** - CPU time, network and metered network per app over the last 30 days from the Windows resource usage monitor (SRUM), read without administrator rights like Task Manager's App history.
- 🧰 **Process actions** - Close, end, end tree, suspend, resume, priority, efficiency mode, affinity, CPU Sets and dumps (x64 and WOW64), each checked against the process lifetime before acting; suspended, hung and efficiency-mode processes are marked.
- 🔌 **Connections** - TCP connections and listening TCP and UDP ports with the owning process and the services of a shared host; filters, search by port or address, and closing a TCP IPv4 connection as administrator.
- 🔍 **Diagnosis** - Drop a file or folder on the window to see which processes hold it (Restart Manager, then open handles); marks on processes whose handles, memory, threads or child processes keep growing; rules that set priority, efficiency mode, affinity or CPU Sets for every new process of a program.
- ⏱️ **History** - Shared graph cursor, time ranges from 60 seconds to 7 days and the processes recorded at a chosen moment, kept on disk for 30 days by default; refresh every 250 ms to 5 s, summary view and a notification area icon that shows CPU use.
- 🌙 **Background** - Start after sign-in without a window, a global shortcut that shows and hides the window, and a close button that hides it to the notification area; all three are off by default.
- 📄 **Export** - The table on screen as CSV in the format of your region, a JSON snapshot without names by default, and comparison of two snapshots.
- 🕒 **Process starts and ends** - Timeline with parent, command line, run time and repeated starts; exit codes, very short processes and disk attribution when run as administrator.
- 🔁 **Task Manager replacement** - Optional IFEO registration for a machine-wide install, with restore of the previous value; an opt-in setting starts every launch elevated through UAC.
- 🤖 **AI clients** - A read-only [MCP server](docs/mcp.md) answers questions about load, processes, services, startup entries, hardware and the recorded history over standard input and output. Off until you turn it on in the settings; command lines, account names and addresses never leave it.
- 🌐 **Languages** - Czech, English, German, Slovak and Polish, chosen from the Windows display language or set manually.
- 📦 **Updates** - Checks GitHub Releases, downloads the signed setup and installs it in the same mode, including Program Files installs through UAC. What changed in each release is in [CHANGELOG.md](CHANGELOG.md).

Helpers run as separate processes with the user's own rights. Missing data is shown as unavailable, never as zero.

## Requirements

- Windows 10 or 11, x64. No administrator rights needed for normal use.
- To build: Visual Studio 2022 with C++ desktop tools (MSVC 14.44, x64 and x86), Windows SDK 10.0.26100.0, CMake 3.31+, PowerShell 7.2+, .NET SDK 10.0.403.
- To package: Inno Setup 7.1.1.

## Installation

Download the setup or the portable ZIP from [Releases](https://github.com/nks-hub/nks-taskmgr/releases). The installer runs without administrator rights. Releases from 0.2.8 are signed with a self-signed NKS Hub certificate, so SmartScreen still asks on first start. In-app updates verify that signature against the key built into the application and need the certificate trusted on the machine; as administrator run `Import-Certificate docs\nks-hub-codesign.cer -CertStoreLocation Cert:\LocalMachine\Root` and the same for `Cert:\LocalMachine\TrustedPublisher`.

Build from source:

```powershell
pwsh -NoProfile -File scripts/build.ps1 -Configuration Release -WinUI -Test
./build/winui-aot/NksTaskMgr.WinUI.exe
```

Build the installer and portable ZIP into `build/packages`:

```powershell
pwsh -NoProfile -File scripts/package.ps1 -Compiler ISCC.exe
```

Optional build parameters:

- `-SentryDsn` enables crash reports through Sentry; without it the SDK is not included.
- `-SigningCertificateThumbprint` and `-SignTool` sign the NKS binaries and setup and pin the broker and updater to that publisher key.

See [docs/building.md](docs/building.md) for all build, packaging and signing options, and [docs/releasing.md](docs/releasing.md) for how a release is made and what to do after a bad one.

## Screenshots

| Processes | History |
| --- | --- |
| ![Process table sorted by memory, with the totals in the header](docs/screenshots/processes.png) | ![Processor load of the last three hours from the history on disk, with the busiest processes](docs/screenshots/history.png) |
| **System** | **Services** |
| ![System view with processor, memory, disks and graphics](docs/screenshots/hardware.png) | ![Services with state filters and shared PID filter](docs/screenshots/services.png) |

Captured on a Windows 11 virtual machine under a standard account with the interface set to English. Service and device names come from Windows itself, which is Czech on that machine. The name of the computer is covered.

## Usage

- Left navigation switches views; `--view=processes|performance|services|users|startup|hardware|applications|apphistory|connections` opens one directly; `--hidden` starts without the window and `--quit` closes the running copy.
- Ctrl+F searches by name or PID. Ctrl/Shift selects several rows; the context menu holds process actions.
- Ctrl+1 to Ctrl+9 switch views, Delete ends the selected process, Enter opens its details, Ctrl+C copies the rows and Ctrl+N runs a new task. F1 lists every shortcut.
- In graphs, click pins a time, Shift-click selects a range and Escape returns to live data.
- CPU temperature can be read from a running LibreHardwareMonitor-compatible API on `127.0.0.1:8085` (off by default).
- Appearance follows Windows or can be set to light or dark; Settings also keeps the window always on top.
- The language follows the Windows display language; Settings → Language overrides it after a restart.

The application sends nothing over the network except the optional sensor read and, in builds with `-SentryDsn`, crash reports. [docs/architecture.md](docs/architecture.md) describes each view, helper process and the native API.

## Testing

```powershell
pwsh -NoProfile -File scripts/build.ps1 -Configuration Release -Test
pwsh -NoProfile -File scripts/build.ps1 -Configuration Release -Benchmark
./build/winui-aot/NksTaskMgr.WinUI.exe --smoke=$env:TEMP\nks-smoke.txt
```

`-Test` runs the native test suite, `--smoke` runs the in-app UI checks and exits with code 0 on success. `benchmarks/desktop_bench.ps1` measures CPU, memory and handles of a running instance. [docs/testing.md](docs/testing.md) lists every test and benchmark; acceptance status is tracked in [TODO.md](TODO.md).

Process enumeration and NT declarations come from [System Informer](https://github.com/winsiderss/systeminformer/tree/99a0d28e091878967a804ac9ea2fe22f2c1fdadb); the license is in `third_party/phnt/LICENSE`.

## Contributing

1. Fork the repository.
2. Create a branch for the change.
3. Commit the change with a message such as `feat: add a process filter`.
4. Push the branch to your fork.
5. Open a pull request with the behavior change and verification results.

## Support

- 📧 **Email:** dev@nks-hub.cz
- 🐛 **Bug reports:** [GitHub Issues](https://github.com/nks-hub/nks-taskmgr/issues)
- ⭐ **Stars:** if you use NKS Task Manager, a star on GitHub helps other people find it.

## License

MIT License — see [LICENSE](LICENSE) for details.

## Star history

[![Star History Chart](https://api.star-history.com/svg?repos=nks-hub/nks-taskmgr&type=Date)](https://www.star-history.com/?repos=nks-hub%2Fnks-taskmgr&type=date)

---

<p align="center">Made with ❤️ by <a href="https://github.com/nks-hub">NKS Hub</a></p>
