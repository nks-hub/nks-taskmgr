# Performance measurements

Back to [README](../README.md). Measured on 14 December 2026; [collection under full load](#collection-under-full-load) on 23 December 2026.

## Method

- **Machine:** a virtual machine with Windows 11 22H2 (build 22621), 10 logical processors, 16 GB of memory, a standard user in a remote desktop session (1280x1100, Czech). Nothing but one row of [collection under full load](#collection-under-full-load) was measured on a development PC.
- **Builds:** version 0.2.27 plus the measuring switches below (before), and the same code with the data wake of this package (after). Native AOT, Release.
- **Reaction of the interface:** `nks-ui-latency` (`benchmarks/ui_latency.cpp`, built on request: `cmake --build build/msvc --target nks-ui-latency`) sends the input with `SendInput` and reads the frames of the window with Windows.Graphics.Capture. A frame is a change when at least 1500 pixels of the region differ from the previous frame. "First" is the time from just before the input to the first changed frame, "settled" the time to the last frame of the first burst of changes (a gap of 200 ms ends it). Our window and the Windows Task Manager (Czech 22H2) alternate in every repeat; 15 repeats after 2 warm-up repeats, median and 90th percentile.
- **What the remote session adds:** the session composes about 31 frames per second (the gap between changed frames is 31 ms). One letter typed into Notepad shows after a median of 32 ms (p90 40 ms), so every value below includes about 32 ms that no program can beat here. The same floor applies to both programs.
- **Data:** `--perf-log=<file>` (with `--perf-probe` for the UI thread latency probe) writes the time of every refresh tick and of its parts, the age of the newest process and resource data when the tick ends, the period between data frames, garbage collections, allocated bytes, working set, private bytes, and the round time of the sources the window reads itself. `nks-source-bench` (`benchmarks/source_bench.cpp`) times one round of each collector source the way the collector worker calls it. The built-in `--bench-sort` covers the sort handler and layout.
- **Cost:** processor time of all processes of the application (window, collector worker, icon worker) sampled from outside, 120 s per state after a warm-up of three minutes; normalized to the whole machine.

## Reaction of the interface (ms, first changed frame, median / p90)

| Action | NKS Task Manager | Windows Task Manager | Runs |
|---|---|---|---|
| Switch to Performance (Výkon) | 146 / 159 | 182 / 188 | 30 |
| Switch to Services | 126 / 143 | not reachable by UI Automation in this run | 15 |
| Switch to App history | 121 / 128 | not reachable by UI Automation in this run | 15 |
| Switch to Connections and ports | 157 / 180 (settled 190) | no such page | 15 |
| Sort by CPU | 250 / 259 (settled 344) | 88 / 98 | 15 |
| Sort by name | 252 / 270 | 93 / 99 | 15 |
| Search, one letter | 196 / 215 | 871 / 936 (the box waits before it filters) | 15 |
| Select a row | 95 / 124 | not measurable, the highlight is below the pixel threshold | 15 |
| Scroll 8 notches | first 67 / 76, settled 522 / 671 | first 82 / 95, settled 339 / 347 | 15 |
| Restore from minimized | first 22 / 35, settled 275 / 283 | first 13 / 30, settled 168 / 176 | 15 |
| Start: window visible | 369 / 396 | 368 / 394 | 12 |
| Start: content settled | 1973 / 2008 | 1659 / 1687 | 12 |
| Floor: one letter in Notepad | 32 / 40 | | 15 |

These rows come from runs that alternated between the two programs, so every trial began right after the window had been activated. That cost our window time: measured alone, the same actions are faster (next table). Rows not repeated alone (pages, search, select, scroll, start) may be too high by the same effect, and so may the Windows Task Manager column.

Where the time goes: the sort handler takes 17 ms and the layout of the rows 77 ms (`--bench-sort`, 173 live rows), the two frames after it 100 ms in total. A page switch spends 9 to 25 ms in the handler and the rest in layout and rendering.

### Our window alone (fresh start, no other program in front, 15 runs, median / p90 of the first changed frame)

| Action | Alternating (above) | Alone | After the change |
|---|---|---|---|
| Sort by CPU | 250 / 259 | 190 / 212 | 153 / 171 |
| Sort by name | 252 / 270 | 202 / 217 | not repeated |
| Open the row menu (20 runs) | 408 / 566 | 93 / 98 | unchanged |
| Restore from minimized, settled | 275 / 283 | 155 / 186 | unchanged |
| Second start while minimized (12 runs, alternating) | | 120 / 125, settled 277 | unchanged |
| Scroll 8 notches, settled | 522 / 671 | 589 / 680 | 545 / 655 |

The change is the cache of the process list: it realized one viewport of rows beyond each edge, now half a viewport (sorting 185 to 153 ms at the median in the same run of the same tool, 0.25 gave 156 ms). Scrolling did not change. The row menu builds in 1.9 ms and shows in 8 ms. A second start brings up a minimized window (106 ms) and a window that was started hidden (122 ms); an earlier measurement that said otherwise had a mistake in its script.

## Data

Refresh interval 1 s, Processes view, 130 s windows, process and resource data, age when the tick ends (median / p90, ms):

| | Before | After | Frames |
|---|---|---|---|
| Process data, 1 s | 157 / 237 | 3.8 / 4.5 | 129 |
| Resource data, 1 s | 81 / 234 | 3.3 / 19 | 128 |
| Process data, 5 s | 142 / 251 | 4.2 / 5.9 | 26 |
| Resource data, 5 s | 139 / 250 | 19 / 20 | 26 |
| Process data, 250 ms | 91 / 126 | unchanged (wake off below 1 s) | 489 |

Cause: the window polled the newest frame every 250 ms, so a frame waited up to 250 ms. The collector now sets an event after each published sample and the window ticks at once (`nks_monitor_set_wake_event`). With the wake at 250 ms the processor time of all processes rose from 87.8 to 102.3 ms/s (one run), so the wake works from 1 s up.

Rounds: no round was late (above 1.25 x the interval) or skipped at 250 ms, 1 s or 5 s; the measured periods are 266, 1009 and 5013 ms, because the collector of that version waited one interval after each round instead of keeping a fixed rate. Since 0.2.31 a sample is asked for one interval after the previous one was asked for. The UI thread answered a queued item within 1 ms in 99.4 to 99.9 % of the probes in every view except Connections and ports (9 of 2644 probes took 52 to 96 ms).

One round of a source (ms, median / p90 / max, 60 rounds):

| Source | Median / p90 / max |
|---|---|
| Process list, collect and apply | 2.8 / 3.1 / 3.6 |
| System counters only | 0.26 / 0.39 / 0.46 |
| Disks, network, GPU counters | 2.5 / 2.8 / 21 |
| The same with processor sensors | 2.5 / 3.1 / 19 |
| The same with disk health (180 rounds) | 2.5 / 3.1 / 20 |
| Services list | 28 / 30 / 210 |
| Connections tables (TCP and UDP, 155 rows) | 0.49 / 0.56 / 0.70 |
| GPU process counters (in the window) | 0.5 / 0.6 / 4 |
| Application windows (read in the window) | 0.7 / 0.8 / 0.9 |

## Cost

Processor time of all processes of the application, 1 s interval:

| State | Before | After | Runs |
|---|---|---|---|
| Processes visible | 32.4 ms/s (0.32 % of the machine) | not measured without the probe; with the probe on 43.9 before, 38.6 after | 1 |
| Performance visible | 43.4 ms/s (0.43 %) | not measured without the probe; with the probe on 54.3 before, 52.7 after | 1 |
| Minimized | 6.3 ms/s (0.06 %) | not measured, the wake does nothing while minimized | 1 |
| Hidden | 6.9 ms/s (0.07 %) | not measured, the wake does nothing while hidden | 1 |

Of the 32.4 ms/s visible, the window takes 24.5 and the collector worker 7.9; minimized 0.8 and 5.5. Private memory is 154 MB visible, 171 MB minimized and 95 MB hidden. At 1 s the window allocates about 12 MB per minute (1.5 collections of generation 0 per minute, none of generation 2). The 30 minute growth measurement was not run.

## Priority under load

Ten busy programs on the ten processors, the test session's own priority (below normal) for the window and its collector workers, 10 runs each (median first frame, ms):

| Variant | Sort by CPU | Switch to Performance |
|---|---|---|
| Idle machine | 152 | 89 |
| Busy machine | 150 | 100 |
| Window above normal | 177 | 110 |
| Workers above normal | 152 | 86 |

The load did not slow the reaction of the interface, and a higher priority did not help it, so nothing was changed then. The tick periods of these runs were lost with the output folder and are not reported. What the load does to the collection itself was not measured here; it is in the next section, and that did need a change.

## Collection under full load

Reported on a PC whose 24 logical processors a renderer kept at 100 %: version 0.2.30 showed "Collector operation timed out" in the status line, Performance listed only the processor and the memory, and the graphs had gaps of several seconds. The stacks of the collector worker, sampled while a request took over 600 ms, gave four causes:

- The collector workers ran at normal priority and waited for a processor behind the load.
- A worker that was starting took over 5 s, the limit of one request, so it was ended and started again, over and over. The processor and the memory come with the process sample, which is why only they stayed in the list.
- A device sample waited inside Windows: `GetIfTable2` with statistics asks every network driver, addresses and VPN connections are calls into services, and `PdhCollectQueryData` asks the providers of the counters.
- The next sample was asked for one interval after the previous one arrived, so a slow sample stretched the period.

What was changed is in [architecture.md](architecture.md). Measured before (0.2.30) and after (0.2.31):

- **Load:** a busy loop on 20 threads at normal priority in the virtual machine with 10 logical processors, and on 24 threads on the PC with 24 logical processors and about 1,300 processes. The PC did other work as well: it was 100 % busy before the loop was added in the run of 0.2.30 and 37 % in the run of 0.2.31.
- **Requests:** a measuring program that is not in the repository links `nks_native`, starts the collector workers through `CollectorClient` as the window does, and asks for a process sample and a device sample once a second for 160 s, each on a thread of its own. One run per row.
- **Window:** `--view=performance --diagnose-gaps=<file>` runs the window for 300 s at the 1 s interval and writes every tick, every point of the graphs and every error it showed. A standard user in the remote desktop session of the virtual machine, the window at normal priority, one run of each version. Task Scheduler starts a task below normal priority unless its settings say otherwise; a window started that way did not get to draw under this load.

One request (ms, median / p90 / max):

| Machine | Sample | 0.2.30 | 0.2.31 |
|---|---|---|---|
| Virtual machine | Devices | 1377 / 2344 / 4874; 47 requests, 25 over 1 s | 69 / 204 / 951; 159 requests, none over 1 s |
| Virtual machine | Processes | 8 / 9 / 4710; 82 requests | 11 / 18 / 391; 159 requests |
| PC | Devices | 615 / 1510 / 2227; 78 requests, 21 over 1 s, 1 timed out | 14 / 31 / 896; 159 requests, none over 1 s |
| PC | Processes | 299 / 536 / 1209; 103 requests | 15 / 16 / 330; 159 requests |

In 0.2.31 the longest request is the first one of each run: the first device sample waits up to two seconds for the names and addresses of the network interfaces. The measuring program cancels a request that is under way when its 160 s are over; that happened once, in the virtual machine with 0.2.31, and is not a failure of the collector. One more run of 0.2.31 in the virtual machine gave 56 / 79 / 1525 for devices; in it both threads of the measuring program stood still at the same moments, for up to 1.5 s, while no request but the first took 250 ms.

The window in the virtual machine, 300 s:

| | 0.2.30 | 0.2.31 |
|---|---|---|
| Errors in the status line | 2, both "Collector operation timed out" | none |
| Ticks of the window | 1415 | 1736 |
| Points of one processor series | 276 | 299 |
| Series interrupted because a point came late | 2 times | never |
| Longest step between two points | 3.10 s | 1.43 s |
| Steps over 2.5 s, 13 series together | 26 | none |
| Age of the device data when a tick ends (ms, median / p90 / max) | 1750 / 3489 / 9718 | 285 / 878 / 1730 |
| Ticks with device data older than 2.5 s | 421 | none |
| Ticks without device data | 24 | none |
| Age of the process data when a tick ends (ms, median / p90 / max) | 381 / 929 / 3831 | 506 / 933 / 1018 |

With 0.2.31 the two collector workers ran the whole 300 s without a restart, and the list showed eight devices: the processor, the memory, two disks, a graphics adapter and three network interfaces. Not measured: the window on the PC (windows are tested in the virtual machine only), Windows 10, and intervals other than 1 s.

## Not kept

- Smooth lines of the graphs (an offset animation by the compositor, one drawing per sample): written and reverted before it could be measured against the limit on processor time.
- The start writes its phases into `--perf-log` (`phase` lines: app-ctor, launch, before-window, window-built, window-activated, first-data, first-rows, first-render). They were not measured, and no cost of the start was removed.

## Found slow and not changed

- Sorting still takes 153 ms alone against 90 ms in the Windows Task Manager (in the alternating runs); layout of about 350 cells is the largest part. Fewer cells per row or reusing the text layout is a larger change of the table.
- Restoring from minimized settles after 155 ms alone; start settles after 1.97 s against 1.66 s.
- Connections and ports costs the window 71 ms/s at 1 s with the probe on (services 33, applications 22 in the same measurement) and blocks the UI thread up to 96 ms.
- Performance at 250 ms costs the window 131 ms/s, mostly redrawing the graphs.
