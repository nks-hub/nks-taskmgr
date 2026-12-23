# Access for AI clients (MCP)

`nks-taskmgr-mcp.exe` sits next to the application and speaks the [Model Context Protocol](https://modelcontextprotocol.io)
over standard input and output. An AI client starts it as a local program and asks it about this computer. It only reads.
Nothing it offers starts, stops, changes or deletes anything.

Access is off until you turn it on. Until then every tool call returns an error that says where the switch is.

## Turn it on

Settings, section Oprávnění (Rights), switch **Přístup pro AI klienty (MCP)** ("Access for AI clients (MCP)" in English).
The client may send what it reads to its own service, so decide per client whether you want that.

The program reads the permission again at every call, so turning the switch off takes effect at once, also while a client
is connected. The permission is kept in `%LOCALAPPDATA%\NksTaskMgr\mcp-access.txt` (one line, `enabled=1`). It is not part of
exported settings. The program records the time and name of the last client that asked in `mcp-last.txt` in the same folder;
the settings page shows it under **Zkopírovat nastavení klienta** ("Copy client settings").

## Connect a client

The button **Zkopírovat nastavení klienta** puts this JSON on the clipboard, with the path of your installation:

```json
{
  "mcpServers": {
    "nks-taskmgr": {
      "command": "C:\\Users\\<you>\\AppData\\Local\\Programs\\NKS Task Manager\\nks-taskmgr-mcp.exe"
    }
  }
}
```

- A client with a JSON configuration file: add the `nks-taskmgr` entry to its `mcpServers` and restart the client.
- A client with a command to add servers: give it the path of `nks-taskmgr-mcp.exe` as the command, without arguments
  (for example `<client> mcp add nks-taskmgr -- "<path>"`).
- Any client that starts a local MCP server over stdio takes the same command.

The program does not open a port and does not need administrator rights. It runs with the rights of the client that started
it, so it sees what a standard user sees; values that need more are reported as `access-denied`.

## Tools

All tools are marked `readOnlyHint`. Numbers carry their unit in the field name (`workingSetBytes`, `cpuPercent`,
`readBytesPerSecond`). A value that could not be measured is left out and named in a `missing` object with the reason, never
written as zero:

| Reason | Meaning |
|---|---|
| `first-sample` | A rate needs two samples; the process or device was seen for the first time. |
| `unavailable` | Windows or the driver gave no value. |
| `access-denied` | The standard user may not read it. |
| `unsupported` | This Windows version has no such counter. |
| `stale`, `error`, `gap` | The sample is old, failed, or the counter went backwards. |

| Tool | Answer |
|---|---|
| `system_overview` | Processor (utilization and what 100 percent means), memory, disks, connected network adapters, GPUs (engines, temperature, fan, clocks) and batteries. |
| `processes` | Processes of the newest sample, sorted by `cpu`, `memory`, `privateMemory`, `io`, `network`, `handles`, `threads`, `pid` or `name`, with `limit` (up to 200) and `nameContains`. |
| `process` | One process by `pid`: memory counters, I/O, priority, session number, parent name and the services it hosts. |
| `services` | Services with state, start type, type and the program that runs them, filtered by `state` and `nameContains`. |
| `startup_entries` | Run keys, Startup folders and scheduled tasks with their enabled state. Packaged (Store) app startup tasks are not included. |
| `hardware` | Processor, memory, board and firmware, disks, GPUs, network adapters and batteries as the system describes them. |
| `history_series` | Without `series`: the quantities recorded on disk in a time range. With a series id: up to 240 averages, minimums and maximums, and the periods when the computer slept, was off or the application did not run. |
| `history_processes` | From the history on disk: the processes at one moment (`at`), or the heaviest ones over a range ranked by a metric. |
| `app_history` | Processor time and network traffic per application over up to 30 days, from the System Resource Usage Monitor of Windows (the source of the App history page). |

History tools read the store that the application writes when **Zaznamenávat historii na disk** is on. Time ranges are
ISO 8601 UTC (`from`, `to`) or `lastMinutes`. Without history on disk they return an error that says so.

## What it never sends

- Command lines, account and domain names, session users. The names of the computer and of the account are also taken out of
  other text, such as the name of a service that holds one.
- Network addresses (IPv4, IPv6, MAC), connections and sockets, names of wireless networks and of VPN connections. A
  tunnel or PPP interface is described by the name its user gave the connection, so its description is left out whether
  Windows reports it as a VPN connection or not.
- Serial numbers, security identifiers (SID), GUIDs, device paths.
- Window titles, notes, contents of handles or files.
- A path below a user profile starts with `%USERPROFILE%`, whoever's profile it is.

Every string of an answer passes the same filter, and the built-in test (`nks-taskmgr-mcp.exe --self-test`) feeds all tools an
invented machine that contains each of these and fails when one gets through. Disk health (SMART) is not read by this program.

## Limits

- One JSON message per line, at most 1 MiB. A longer line is refused with an error and the session goes on.
- An answer is at most 256 KiB; a larger one is replaced by an error that asks for fewer items.
- The monitor starts with the first allowed call, samples once a second and is closed after 45 seconds without a call. The
  first call after that waits a few seconds for a second sample, because rates need two.
- Requests are answered one at a time, in order. Batches are not supported. Standard output carries only protocol messages.

## Protocol

JSON-RPC 2.0 messages separated by newlines. Supported protocol versions: `2025-11-25`, `2025-06-18`, `2025-03-26`,
`2024-11-05`; the version a client asks for is used when known, otherwise `2025-11-25`. Methods: `initialize`, `ping`,
`tools/list`, `tools/call`. Unknown methods answer `-32601`, an unknown tool `-32602`, a line that is not JSON `-32700`.
Wrong arguments of a known tool come back as a tool result with `isError: true` and a text the client can read.

The program implements this subset itself and does not use the C# SDK: the SDK works with Native AOT (a trial build had no
warnings), but it needs the generic host and several more packages, the executable was 13 MB against 3 MB here, it logs to
standard output by default, and it offers no limit on line length.

## Updates and removal

Setup and the uninstaller run `nks-taskmgr-mcp.exe --quit`, which asks the servers started from the installation to stop
(and ends the ones that do not), so a connected client does not block the replacement of files. The client starts the
program again at its next use. The data files in `%LOCALAPPDATA%\NksTaskMgr` stay, like the other settings.

`nks-taskmgr-mcp.exe --version` prints the version, `--self-test` runs the checks. The self-test starts a copy of the program
and talks to it over pipes; it opens no window and removes what it creates.
