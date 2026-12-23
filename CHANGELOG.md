# Changelog

What changed in each release of NKS Task Manager, written for people who use it. Česky: [CHANGELOG.cs.md](CHANGELOG.cs.md).

Dates are release dates. Each release is on the [Releases page](https://github.com/nks-hub/nks-taskmgr/releases) with a signed installer.

## 0.2.32 (2026-12-23)

### Fixed

- The Started and ended processes window stays open while the main window is minimized or hidden beside the clock. "Show in Processes" then selected the process in a window that was not on screen, and "Run as administrator" opened its question there. Both commands now bring the main window back first.
- The "Run as administrator" button of that window appeared only at the first refresh of the list. It is there as soon as the window opens.
- Processes that ended at the same moment traded places in the list from one refresh to the next. They now keep their order.
- When a process ran across a change of daylight saving time, its run time came out an hour off and its end could sort before its start. Times now carry their offset from UTC, so the run time and the order are right.
- The German status line of that window said that without administrator rights the processes that ended "about a second after start" are not visible. It means the processes that ended within about one second.
- The application could crash on exit when you closed it within a second of switching pages and the list had not taken the focus yet. The timers of the main window now do nothing once the window is closed.
- When two cleanups of downloaded updates removed the same package at once, the slower one reported "Access to the item was denied". Nothing was denied; the file was being deleted. The cleanup now reports a file error.

## 0.2.31 (2026-12-23)

### Fixed

- While every processor was busy, the devices stopped being read: the status line showed "Collector operation timed out", Performance listed only the processor and memory, and the graphs had gaps of several seconds. The helper processes that read the data now run at high priority, as the Windows Task Manager does, and a helper that starts slowly is waited for instead of being started over. A sample no longer waits for the network services of Windows, for the drivers of unconnected network interfaces, or for counters that a busy graphics adapter or network driver gives late; it shows the last reading until the new one arrives, and what the late reading measured goes into the next one. Measurements are in [docs/performance.md](docs/performance.md).
- The status line reported a failed reading with an English error text. It now says in the language of the application that the processes, the devices or the services could not be read and whether it is trying again; the original text is in the tooltip. The note shows in every view, and the empty list of services says the same.
- The MCP server sent the description of a dial-up connection, which is the name its user gave it, and could send that of a VPN connection in the moment before Windows reported it as one. The description of a tunnel or PPP interface is now always left out.

### Changed

- A sample is taken one interval after the previous one was asked for, so the time a sample takes no longer stretches the interval. Only a sample that took more than a quarter of the interval is followed three quarters of an interval after it arrived.
- On a busy machine a network adapter can show without its network name and addresses for a moment. A VPN connection is marked once Windows reports it: the network services are asked when an interface appears or connects, and every five seconds otherwise.

## 0.2.30 (2026-12-14)

### New

- Access for AI clients: `nks-taskmgr-mcp.exe` next to the application answers nine read-only questions about the computer over the Model Context Protocol: the load, processes, one process, services, startup entries, hardware, the recorded history and the use of applications. It is off until you turn it on in Settings, Rights, and the switch takes effect at once. Command lines, account names, addresses, connections, serial numbers and window titles are never sent. How to connect a client is in [docs/mcp.md](docs/mcp.md).

### Changed

- The quick overview has one rounded edge, and a reading without a value is a dash.
- The hint "Search (Ctrl+F)" no longer stays over the window while you type; the box shows the shortcut itself.

### Faster

- Sorting the table of processes: the first changed picture after 153 ms instead of 185 ms, measured in a virtual machine ([docs/performance.md](docs/performance.md)).

## 0.2.29 (2026-12-14)

### New

- Performance, graphics card: fan speed, power draw in percent of the card's limit, clocks of the core and the memory, where the driver reports them. Performance, CPU: power draw where Windows measures it. A value the hardware does not offer takes no line.
- Battery of a laptop: its own page with the charge, the state, the power it is charged or discharged with, the time left, the wear and the capacities. A computer without a battery shows nothing of it.
- Processors with performance and efficiency cores mark them P and E in the graphs and in the affinity and CPU Sets dialogs.
- History keeps the power of the processor, of graphics cards and of batteries.
- Processes: I/O priority and memory priority can be set in "Run and priority", and shown as columns.
- "Debug…" starts the debugger registered in Windows, when there is one.
- Services and Startup: an entry can be deleted. Everything that belongs to it is written to a backup first, and "Restore deleted…" puts it back. Services and drivers of Windows are refused. A startup entry whose program is gone says so.
- Settings can be exported to a file and imported again; what will change is shown before, and the present settings are kept.
- Limits for CPU, memory, disk, graphics card and its temperature colour the icon in the notification area; a Windows notification is optional.
- "Quick overview" in the menu of the notification icon: four readings with their last minute and the three busiest processes.
- The summary window can stay on the desktop as a monitor: opacity, locked position, clicks passing through it.

### Changed

- Performance: the processes under a graph belong to the time you click in it, not to the present; the line above them names the quantity and the time, and a cross returns to now. They stand right under the graph, with their icons, and their caption opens Processes sorted by the same quantity.
- Performance: the page of every device fits the default window without scrolling; the graphs give way to the values, or take spare room.
- Performance, graphics card: the three processes that hold the most of its memory.
- History opens on the quantity of the graph you came from, can be searched, and offers the memory of graphics cards and the reading and writing of disks.
- Services: one line a row, and the list has the whole page until a service is selected. The link to the process of a service works without administrator rights too.
- A jump to a process goes past the filter that hides it and leaves the others alone; an empty search names the filter that hides the rest.
- A process leads to its startup entry and back, a connection to its service, a service with Enter to its process.
- Delete on an application ends all of it, as its row says; on a connection that cannot be closed it says why.
- A rule made from a process applies to it at once, and rules can be edited.
- Two snapshots: the last two saved ones are offered, the present can be one of them; new and ended processes come first, then the biggest changes.
- Copy with Ctrl+C in every list, keys in the object search, CSV also from Apps and Users.
- "Copy report" in the settings puts the version and the last errors on the clipboard, without paths of your profile, accounts or command lines.

### Fixed

- The check box of a limit did not react to a screen reader.
- The readout of a low graph was cut off at its right edge.
- Performance opened on a disk instead of the processor when the computer was busy.
- In English, the capacity and the response time of a disk and other values of the collectors had a decimal comma.

### Faster

- The window shows a sample a few milliseconds after it was taken. Until now it waited for its next turn, up to a quarter of a second.

## 0.2.28 (2026-12-14)

### New

- The search in Processes and Apps also finds a program by its path, by the services it runs and by the titles of its windows; the tooltip of the name says by what it was found. Digits stay a search for the PID.
- Processes: "Without system ones" leaves out the processes of Windows itself. The status bar says how many are hidden, the sums in the headers stay those of the whole computer.
- "Find process by window" in the menu of the object search: click a window and its process is selected.
- Apps: an application with several windows can be unfolded to them, and each window can be switched to, minimized, maximized or asked to close.
- "Export shown as CSV…" (Ctrl+Shift+E) saves the table on screen in Processes, Services, Connections, Startup and both pages of History, with the separator and number format of your Windows region.
- Settings: sizes in binary (MiB, GiB) or decimal (MB, GB) units, network speed in bits or bytes.
- A downloaded setup of a release that was withdrawn is deleted, and the Updates window says so.

### Fixed

- History: while the window was minimized, the processes of a peak were stored with the next five seconds, so the table under the graph did not explain the peak. They now belong to the time they were measured in. What was recorded before this version stays shifted.
- In the smallest window the overview of keyboard shortcuts can be scrolled to its end, and the source line of History is visible.
- Closing the application while the dialog for choosing a file was open ended with an error.
- History: the list of quantities takes over the names of network adapters and disks as soon as they are known, and the selection disappears after zooming to it.

## 0.2.27 (2026-12-14)

### New

- History, page Resources: the recorded history in one place. A graph of the chosen quantity, below it a strip of the whole period (1 hour to 30 days) with a frame that can be moved and resized, and the processes of the chosen moment or stretch. Drag over the graph to select a stretch, "Zoom to selection" narrows the view to it, and the line above tells its average and peak. A third choice lists the processes that started and ended in it. This replaces the separate window "Processes at a time".

### Changed

- The menu of a process keeps ending the process, its details and its file location at the top; state and priority, investigation and copying are in submenus. The menus in Performance are shorter in the same way.
- Connections and ports: one row of filters (All, Listening, Connected, UDP), the searched port or text is highlighted, a row without a remote end shows a dash, and the row menu offers closing the connection, ending the process and copying either address directly.

## 0.2.26 (2026-12-14)

### New

- Connections and ports: a ninth view (Ctrl+9) lists TCP connections and the listening TCP and UDP ports with the process that owns them, the services behind a shared host, both addresses and ports and the state. Filters by protocol, address family and state, search by port, address or process, and "Go to process". A TCP connection over IPv4 can be closed after a confirmation; that needs administrator rights.
- What uses a file: drop a file or a folder on the window, or use "Find what uses a file…" in the object search. Windows Restart Manager is asked first, then the open handles of all processes are searched. Each process is listed with how it holds the file (Restart Manager, a handle, its working folder, the same file under another name), and can be shown in Processes, ended, or have that handle closed. A search that could not read every process says what it missed instead of "nothing uses it".
- Rules for processes: "Create a rule for this program…" in the menu of a process, or Settings, section Rules. A rule names a program by file name, optionally by full path and signature publisher, and sets priority, efficiency mode, affinity or CPU Sets once for every process of the program that starts after it. "Apply now" reaches the processes that are already running, and each rule shows how often it was applied, refused or failed.
- Leak reports: a process whose handles, private memory, threads or GDI and USER objects keep growing for at least ten minutes, a process over 100 000 handles, a parent that piles up child processes and processes left idle without a parent get a mark by their name; the tooltip says what grows, from how much to how much. "Do not report this program" in the menu and a switch in Settings turn the reports off.

## 0.2.25 (2026-12-14)

### New

- History on disk: while it runs, the application records the resources and the busiest processes every 5 seconds. The graphs of Performance get the ranges 3 hours, 24 hours and 7 days and show what was recorded in earlier runs too. A stretch without data stays empty and the readout says why: the application was not running, the computer slept or recording was paused.
- "Processes at a time…" lists the processes of a pinned moment or of a selected stretch from the history on disk when memory no longer holds them, and says which source it shows.
- Settings, section History: switch recording off, choose how long it is kept (30 days by default) and how much space it may take (2 GiB by default), and delete it. The recorded history contains process names and stays in your profile on this computer.

## 0.2.24 (2026-12-14)

### New

- Background: "Start after sign-in" in Settings starts the application hidden, with only its icon by the clock, and "Close to the notification area" makes the close button hide the window instead of exiting. A global shortcut of your choice shows the window from any program and hides it again.
- Processes on Windows 11 24H2 and later: disk reads and writes and the network traffic of every process, system processes included, come from the Windows process list and need no administrator rights. The header tooltips name the source in use. Older Windows keep the previous sources.
- Processes: an optional column "Context switches/s". It shows numbers on Windows 11 24H2 and later.
- Disks: health and temperature are not read from a sleeping disk, from a hard disk that has done no work since the last reading, from disks over USB, or on storage controllers with a driver other than stornvme, storahci and atapi. Two switches in Settings, section Devices, turn the reading off or allow other controllers. When a health query hangs, or the computer crashes during one, the reading stays off until you switch it on again.
- Graphics: the temperature of a sleeping graphics adapter is not read, so the query does not wake it.
- After ten minutes hidden or minimized the application frees its cached icons and chart drawings.
- Setup and the uninstaller close a running copy before they touch its files, and uninstalling removes the start after sign-in.

## 0.2.23 (2026-12-13)

### New

- Processes: the Name column shows the program description followed by the file name, for example "Windows Explorer  explorer.exe". Search and sorting use both. To see file names only, switch off "Name as description and file" in the column menu or in Settings.
- Processes: an optional side panel for the selected process with its parent, start time, user, integrity level, command line, CPU and memory curves and the End and Details actions. It is off by default; switch it on in Settings or in the column menu. It hides in windows narrower than 900 px.
- Tables: zeros and values that cannot be measured are greyed in Processes, Applications and Users, so rows that do something stand out. High contrast keeps the system colours.
- Search: while the search filters a table, the box has an accent border and the status bar reads "N of M". The empty box shows Ctrl+F and names what it searches in each view.
- Processes: while the pointer holds the order of the list, the sorted heading shows a pause mark instead of the arrow.
- Processes: double-click the edge of a column heading to fit the column to its content; the heading menu has the same command. Right-click a cell to copy only that cell.
- Startup apps: an on/off switch in every row, search by name, publisher, command or note, and the number of enabled items.
- Services and Startup apps: pin a row to the top and give it a short note. Notes are searched too and are kept between runs.
- Performance: hide devices and change their order by dragging, with Alt+Up and Alt+Down, or from the tile menu. "Restore default visibility and order" brings back the default list.
- Settings: all settings on one page with search, opened with Ctrl+comma or from the gear menu. A changed setting has a button that returns its default.
- Status bar: a badge says whether the app runs as a standard user or as administrator; for a standard user it offers a restart as administrator.
- Paths, command lines and addresses use a monospaced font in the process table, process details and Startup apps.

### Fixed

- Light theme: secondary text is darker, so it stays readable on selected and hovered rows.

## 0.2.22 (2026-12-09)

### Fixed

- Processes: under heavy disk traffic, thousands of operations per second, the disk write and network columns no longer turn unknown for every process at once. Only the operations that did not fit into processing stay unattributed.

## 0.2.21 (2026-12-09)

### New

- System: a full overview of the computer in sections System, Processor, Memory, Motherboard and firmware, Storage, Graphics, Network and UPS. Every disk, graphics card and network adapter has its own block. In a wide window the sections sit in two columns. You can copy the whole overview or one section.
- Users: connect to another user's session with their password, switch user account, and the account picture next to the name. Disconnect, Sign off and Send message work on several selected sessions at once.

### Fixed

- Processes: while the pointer is over the list and the order is held, an ended process no longer fills every column with "Ended"; the word "ended" stays next to the name only. The process count shows running processes and adds how many ended ones disappear when the pointer leaves the list.
- Processes: a program without its own icon gets a window outline, as in Windows Task Manager, instead of a document icon.
- Startup apps: OneDrive's scheduled task is named "OneDrive Startup Task", without the long account identifier after the name.
- Charts: a value that could not be measured shows as a gap and can no longer break drawing the chart.

## 0.2.20 (2026-12-09)

### New

- Processes: each resource column header shows the system total above its name (CPU 16 %, memory 44 %, disk and network throughput, GPU).
- Processes: cells are tinted by how heavy the value is, in four steps. Turn it off under Columns → Heat map of values.
- Processes: memory, disk and network can show percent instead of values (Columns → Resource values). Memory is a share of physical memory; disk and network are a share of the total of all processes at that moment.
- Processes: optional columns GPU engine (for example "GPU 0 - 3D"), dedicated GPU memory and shared GPU memory.
- Processes: optional columns Power usage and Power usage trend with five levels from very low to very high. The level is our own estimate from CPU, disk and GPU activity. Windows does not publish the formula Task Manager uses, so the two can differ.

### Fixed

- The idle process is no longer tinted as if it were load.

## 0.2.19 (2026-12-09)

### New

- App history: a new view (Ctrl+8) with CPU time, network and metered network per app for the last 30 days, from the same Windows records Task Manager uses. Works without administrator rights. "Delete usage history" starts a new period; it does not delete the Windows records.
- Processes: a Memory column that matches Task Manager's Memory (private working set). The older Private memory column (commit size) stays.
- Processes: 20 optional columns from Task Manager's Details tab: CPU time, start time, session ID, peak working set, page faults, paged and nonpaged pool, base priority, read, write and other I/O operations, user, command line, path, description, platform, elevated, UAC virtualization, GDI objects and USER objects.
- Performance, memory: what the memory is used for (in use, modified, standby, free, compressed), as values and as a bar.
- Performance, disk: type (SSD or HDD), formatted capacity, whether it is the system disk and whether it holds a pagefile.
- Performance, network: IPv4 and IPv6 addresses, the network name and, on Wi-Fi, signal strength.
- Performance, GPU: driver version and date, DirectX level and the PCI location.
- Notification area: the icon shows current CPU use as a bar.
- Startup: optional columns (startup type, CPU and disk at startup, running now, disabled time, command line). Right-click the table header to choose them.
- Settings: default start page, and "minimize on use" which minimizes the window after you switch to another app.
- Ctrl+Tab and Ctrl+Shift+Tab move between views.

### Fixed

- Startup: icons were missing on some rows after visiting other views.
- Startup: clicking a column header beside its text did nothing, so sorting only worked on the text itself.
- Startup: with many columns the last ones were cut off; the table now scrolls sideways.
- A tampered "disabled time" value in the registry could break the Startup view.
- The notification area icon could stop updating after a display scale change.

### Security

- File descriptions are read only from local disks, never from a network path taken from another account's process.
- Reading App history checks every record before using it, so an unexpected Windows build ends with a message instead of a crash.

## 0.2.18 (2026-12-09)

### New

- Processes and Applications: a GPU column with each process's busiest GPU engine.
- Performance, CPU: up time and the total number of handles.
- Hardware: Windows edition, version, build, architecture, computer name, install date and last start.
- Applications: the number of apps and processes above the list.
- Startup: the detail panel hides in a narrow window so the State and Impact columns stay visible.

### Fixed

- Efficiency mode can be turned off again and gives control back to Windows.
- Changing the refresh interval no longer leaves a spike in the graphs.
- Startup lists only the scheduled tasks that start for the signed-in user.
- Two dialogs opening at the same time no longer cause an error.
- Typing in search updates the list at once, even with a 5 s refresh interval.
- Screen reader names for process rows include their state; several translations were corrected.

### Security

These matter when the app runs as administrator, which is the usual case when it replaces Task Manager.

- Windows tools (Services, Resource Monitor) start by their full system path, so a program without rights cannot redirect them.
- "Run new task" as administrator starts in the system folder, so a planted file in your profile is not picked up.
- A standard program can no longer block the administrator's copy from starting.
- Settings, the crash log and downloaded updates are written in a way that cannot be redirected to another place on disk.
- Startup and process file actions (icon, properties, open location) ignore network paths and links that lead to one.

### Faster

- Fewer table rebuilds and fewer text updates while nothing changes; the efficiency check keeps its handles between refreshes.

## 0.2.17 (2026-12-08)

### New

- Applications: "Switch to" brings an app's window to the front.
- Processes: "Analyze wait chain" shows which process a hung app is waiting for.
- Processes in efficiency mode are marked in the list.
- Performance, CPU: optional kernel time in the graph (dashed line).
- Startup: last BIOS time and whether an item is running now, plus file properties and online search for an item.
- Resource Monitor can be opened from the Performance view.

### Fixed

- Button colours on hover and press now follow the app's palette in both themes.

## 0.2.16 (2026-12-08)

### New

- Startup: the view also lists logon tasks from Task Scheduler and Store app startup tasks, and shows the startup impact that Windows measured. Tasks and Store apps are enabled and disabled the way Windows does it; nothing is deleted.
- Keyboard: Ctrl+1 to Ctrl+7 switch views, Delete ends the selected process, Enter opens details, Ctrl+C copies the selected rows, Esc clears search, Ctrl+N runs a new task, Ctrl+P pauses, F1 lists the shortcuts, and typing jumps to a row.
- The window position, size, view, sort order and column layout are remembered between starts.
- "Run new task" dialog, optionally as administrator.
- Processes: optional Threads and Handles columns; suspended processes are marked.
- Efficiency mode for a process, as in Task Manager.
- Refresh intervals of 2 s and 5 s next to 250 ms and 1 s.
- Services: change the startup type (automatic, delayed, manual, disabled).
- "Always on top", a summary view, and an icon in the notification area with "hide when minimized".
- Restart Windows Explorer from the process menu.

### Fixed

- A crash when closing the window.

## 0.2.15 (2026-11-17)

- Maintenance release without visible changes.

## 0.2.14 (2026-11-17)

### New

- Performance: the "processes by network" and "processes by disk" lists show only processes that use the selected adapter or disk.

## 0.2.13 (2026-11-16)

### Fixed

- Network per process now also works on Windows builds that number processes differently.

## 0.2.12 (2026-11-16)

### New

- Network per process works without administrator rights.
- Setting "Always run as administrator" for people who want the extra data that Windows only gives to administrators.

### Fixed

- Graph axis labels are no longer cut off; the disk active time is explained in a tooltip.

## 0.2.11 (2026-11-16)

### New

- Timeline of started and ended processes with parent, command line, run time and repeated starts.
- Network per process as its own column, separate from disk I/O, in every view and in history.
- Process details: I/O and Network tiles.
- Applications is the first item in the navigation, Processes comes second.

### Fixed

- Repeated starts are recognized even when several copies run at once.
- Leftover tracing sessions are cleaned up after a crash.

## 0.2.10 (2026-11-15)

### New

- Drag in any graph to select a time range and see a summary of processes and of the system for that range.

### Fixed

- Texts were proofread in all five languages.

## 0.2.9 (2026-11-09)

- Maintenance release without visible changes.

## 0.2.8 (2026-11-09)

### New

- Updates from GitHub: the app checks for a new release, downloads the signed installer and installs it, including installs in Program Files.

## 0.2.7 (2026-11-09)

### Fixed

- Applications and Users no longer flicker when processes start and end.
- The memory slot count is shown without a stray Czech word in other languages.

## 0.2.6 (2026-11-08)

### Fixed

- The process tree in Applications no longer jumps while it updates.
- The disk page shows its processes and the SMART values in a grid.

## 0.2.5 (2026-11-07)

### Fixed

- A crash when the app was started directly into Processes, Applications or Users.

## 0.2.4 (2026-11-07)

### Fixed

- Clicking a process on the Performance view selects it in Processes.
- Performance tiles show their description again.

## 0.2.3 (2026-11-07)

### Improved

- A more compact Performance view without repeated labels.

## 0.2.2 (2026-11-07)

### New

- Replacing Windows Task Manager (Ctrl+Shift+Esc) can be turned on from any machine-wide install; it asks through the Windows administrator prompt. The previous setting can be restored.

## 0.2.1 (2026-11-07)

### Improved

- Performance tiles show the CPU speed and short values; the default window is smaller.

## 0.2.0 (2026-11-07)

### New

- The interface is available in Czech, English, German, Slovak and Polish. It follows the Windows display language and can be set by hand.

### Fixed

- Object search no longer gives up on a process because of handles it may not read.
- Exported files are named by local time.
- An error message in your language when a helper process ends early.
- Each resource mini graph keeps its own scale.

## 0.1.0 (2026-11-06)

First public release.

- Processes as a table, a tree and application groups, with search, sorting and column layout.
- Process details: threads, modules, memory map, handles and file signatures.
- Process actions: close, end, end tree, suspend, resume, priority, affinity, CPU Sets and memory dumps.
- Performance: CPU per logical processor, memory, pagefile, disks with SMART and NVMe health, GPU and network adapters, with history graphs.
- Services: state filters, dependencies, start, stop and restart.
- Users: signed-in sessions with resource totals, disconnect, log off and send message.
- Hardware inventory of the computer.
- Startup: programs started after sign-in from Run keys and Startup folders, with publisher signatures; enable or disable them.
- A window with process starts and ends.
- Optional replacement of Windows Task Manager for signed machine-wide installs.
- Updates from a local signed installer.
- Snapshots: export to JSON and comparison of two snapshots.
- Installer for one user or for the whole computer.
