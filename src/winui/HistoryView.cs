using System.Globalization;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>The history on disk in the main window: its settings, the store behind them and the long windows of the graphs.</summary>
public sealed partial class MainWindow
{
    private const string HistoryStateRow = "history-delete";
    private readonly HistoryRanges historyRanges = new();
    private HistorySettings historySettings = HistorySettings.Parse(SessionState.Read());
    private HistoryDisk? historyDisk;
    private NativeHistoryStore? historyAttached;
    private HistoryDiskState? historyStateShown;
    private string? historyNoticeNoted;
    private long historyStateAt;
    private bool historyClosed, historyDeleting;

    /// <summary>
    /// Adds the Historie section and opens the store beside the session file. A QA or diagnostic launch never opens it, as
    /// it never writes the session; its graphs then draw long windows from memory alone.
    /// </summary>
    private void RegisterHistorySettings()
    {
        settings.Add(new ToggleSetting(HistorySettings.EnabledKey, SettingSection.History, Loc.T("Zaznamenávat historii na disk"),
            Loc.T("Do vašeho profilu se ukládá průběh zátěže a názvy nejvytíženějších procesů."), () => historySettings.Enabled,
            on => ApplyHistorySettings(historySettings with { Enabled = on }), true) {
            Tip = Loc.T("Z uložené historie čtou grafy Výkonu rozsahy 3 h, 24 h a 7 d. Vypnutí zastaví zápis a uložené ponechá.")
        });
        settings.Add(new ChoiceSetting(HistorySettings.DaysKey, SettingSection.History, Loc.T("Uchovávat historii"), Loc.T("Starší dny se mažou samy; dnešek zůstává vždy."),
            [.. HistorySettings.Choices(HistorySettings.DayChoices, historySettings.Days).Select(days => new SettingOption(days.ToString(CultureInfo.InvariantCulture),
                CountText((int)days, Loc.T("{0} den"), Loc.T("{0} dny"), Loc.T("{0} dní"))))],
            () => historySettings.Days.ToString(CultureInfo.InvariantCulture),
            id => ApplyHistorySettings(historySettings with { Days = uint.Parse(id, CultureInfo.InvariantCulture) }), HistorySettings.DefaultDays.ToString(CultureInfo.InvariantCulture)));
        settings.Add(new ChoiceSetting(HistorySettings.SizeKey, SettingSection.History, Loc.T("Největší velikost historie"), Loc.T("Nad tuto velikost se mažou nejstarší dny."),
            [.. HistorySettings.Choices(HistorySettings.SizeChoices, historySettings.Megabytes).Select(size => new SettingOption(size.ToString(CultureInfo.InvariantCulture), HistorySettings.SizeText(size)))],
            () => historySettings.Megabytes.ToString(CultureInfo.InvariantCulture),
            id => ApplyHistorySettings(historySettings with { Megabytes = uint.Parse(id, CultureInfo.InvariantCulture) }), HistorySettings.DefaultMegabytes.ToString(CultureInfo.InvariantCulture)));
        settings.Add(new ButtonSetting(HistoryStateRow, SettingSection.History, Loc.T("Smazat zaznamenanou historii"), Loc.T("Kolik historie je uloženo a od kdy."),
            Loc.T("Smazat…"), () => DeleteHistory()) {
            SentenceId = "settings-history-state", Opened = () => RefreshHistoryState(), Available = () => historyDisk?.State is { Readable: true, Info.Days: > 0 }
        });
        historyRanges.KeyOf = series => model.StoredKey(series);
        performanceTimeline.History = historyRanges;
        if (SessionState.Enabled) {
            historyDisk = new HistoryDisk(Path.Combine(SessionState.Folder, "history"), historySettings);
            historyRanges.Disk = model.HistoryDisk = historyDisk;
        } else SetSettingNote(HistoryStateRow, HistoryDiskState.Absent.Text());
        Closed += (_, _) => CloseHistory();
    }

    private void ApplyHistorySettings(HistorySettings next)
    {
        historySettings = next;
        historyDisk?.Apply(next);
    }

    private void RefreshHistoryState()
    {
        historyStateAt = Environment.TickCount64;
        historyDisk?.Refresh();
    }

    /// <summary>
    /// Runs on every tick and never waits for the disk: attaches the store to the monitor once the worker has opened it,
    /// shows a new state under the settings row and takes in what the worker read for the graphs.
    /// </summary>
    private void FollowHistory()
    {
        if (historyClosed || historyDisk is not { } disk) return;
        historyRanges.FollowClock();
        if (disk.Opened is { } store && !ReferenceEquals(store, historyAttached)) {
            historyAttached = store;
            // A library without the store keeps its history in memory only.
            try { model.AttachHistoryStore(store); }
            catch (Exception error) when (HistoryDisk.Expected(error)) { }
        }
        var state = disk.State;
        if (!ReferenceEquals(state, historyStateShown)) {
            historyStateShown = state;
            SetSettingNote(HistoryStateRow, state.Text());
            RefreshSettings();
        }
        // The line counts down to the next attempt to write and grows with what is stored, so it is read again while it is
        // on screen. A folder that could not be opened is tried again twice a minute, as the store does with a failed write.
        long since = Environment.TickCount64 - historyStateAt;
        if (secondTick && (settingsOpen ? since >= 5000 : state.Stage == HistoryDiskStage.Failed && since >= 30_000)) RefreshHistoryState();
        if (historyRanges.Poll() && performance && !WindowResting) RefreshPerformance();
    }

    /// <summary>
    /// Stops feeding the store, then lets the worker write what is pending and close it, and waits for that only so long
    /// that a disk that does not answer cannot hold the exit.
    /// </summary>
    private void CloseHistory()
    {
        historyClosed = true;
        if (historyDisk is not { } disk) return;
        model.HistoryDisk = null;
        if (historyAttached is not null) {
            try { model.DetachHistoryStore(); }
            catch (Exception error) when (HistoryDisk.Expected(error)) { }
        }
        disk.Close(2500);
    }

    /// <summary>
    /// Deletes the stored days after a confirmation. Only one ContentDialog can be open, so the question holds the flag of
    /// the shortcut overview; the deleting itself, which may wait behind a long read, holds only its own.
    /// </summary>
    private async void DeleteHistory()
    {
        if (historyDisk is not { } disk || historyDeleting || shortcutsOpen || runTaskOpen || processActionBusy || serviceActionBusy || userActionBusy || replacementBusy) return;
        bool confirmed = false;
        shortcutsOpen = true;
        try {
            confirmed = await Appearance.Dialog(new ContentDialog {
                Title = Loc.T("Smazat zaznamenanou historii?"), XamlRoot = root.XamlRoot,
                Content = ServiceActionText(Loc.T("Smažou se všechny uložené dny. Nastavení záznamu zůstane, jak je."), 0xe9eef0),
                PrimaryButtonText = Loc.T("Smazat"), CloseButtonText = Loc.T("Zrušit"), DefaultButton = ContentDialogButton.Close
            }).ShowAsync() == ContentDialogResult.Primary;
        } catch (Exception) {
            // Another dialog was already open, or the window is closing: nothing was asked, so nothing is deleted.
        } finally { shortcutsOpen = false; }
        if (!confirmed || historyClosed) return;
        historyDeleting = true;
        try {
            var result = await disk.DeleteAll();
            if (historyClosed) return;
            historyRanges.Reset();
            Note(result.FailedFiles == 0 ? Loc.T("Zaznamenaná historie je smazaná.") : Loc.F("Část historie se smazat nepodařila: souborů, které drží jiný program, je {0}.", result.FailedFiles));
        } catch (Exception) {
            // The store closed or refused; the state line tells what is left.
            if (!historyClosed) Note(Loc.T("Historii se nepodařilo smazat."));
        } finally { historyDeleting = false; }
    }

    /// <summary>
    /// Says in the status bar, once, why a long window shows less than it should when no graph of the page could say so
    /// in the place of its legend: the tiles of the logical processors have none.
    /// </summary>
    private void NoteHistoryNotice()
    {
        if (!historyRanges.HasNotice) { historyNoticeNoted = null; return; }
        if (historyRanges.Notice(historyRanges) is not { } text || text == historyNoticeNoted) return;
        historyNoticeNoted = text;
        Note(text);
    }

    /// <summary>
    /// Shows the processes of the chosen moment or stretch: from memory while memory still holds its start, otherwise from
    /// the history on disk. A store that can be read need not have recorded the stretch, so the window also gets what
    /// memory holds of it and shows that when the disk has nothing. Times are on the monotonic clock of the graphs.
    /// </summary>
    private void ShowHistoricalProcesses(long start, long end)
    {
        var selection = model.SelectProcessHistory(start, end);
        bool disk = historyDisk?.State.Readable == true;
        var source = HistoryMoment.Source(start, selection.RetainedFrames > 0, selection.FirstRetainedNs, MonitorModel.StaleAfterNs, disk);
        bool memory = source == HistoryMomentSource.Memory;
        string system = start == end || !memory && selection.FrameCount == 0 ? "" : SystemSummary(start, end);
        if (historicalProcessesWindow is null) {
            var window = new HistoricalProcessesWindow(selection, memory ? system : "", processTimeline); historicalProcessesWindow = window;
            window.Closed += (_, _) => { if (ReferenceEquals(historicalProcessesWindow, window)) historicalProcessesWindow = null; };
        } else if (memory) historicalProcessesWindow.ShowSelection(selection, system);
        if (source == HistoryMomentSource.Disk) {
            bool longRange = HistoryRange.IsLong(rangeSeconds);
            // A point of a long window stands for a whole bucket, so the frame may lie that far before the cursor.
            long tolerance = Math.Max(60_000, longRange ? historyRanges.StepNs / 1_000_000 : 0);
            // A long window is drawn on the wall clock of its pass and read back by the same. A window from memory shows
            // monotonic time, and the store stamped such a moment with the wall clock as it stood then.
            long from = longRange ? historyRanges.WallMs(start) : historyRanges.StampMs(start);
            long to = start == end ? from : longRange ? historyRanges.WallMs(end) : historyRanges.StampMs(end);
            historicalProcessesWindow.ShowStored(historyDisk!, from, to, tolerance, selection, system);
        }
        historicalProcessesWindow.Activate();
    }

    /// <summary>Checks what joins the history on disk to the window: the samples of processes, the settings rows and the choices of the window of the graphs.</summary>
    private void CheckHistoryWiring()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static ProcessRow Row(uint pid, double cpu, ulong memory, SampleState io, bool stale = false)
        {
            var row = new ProcessRow(new(new(1, 2), pid, GenerationKind.CreationTime, pid + 1));
            row.Update(new ProcessInfo {
                CpuPercent = new Metric { Value = cpu, State = SampleState.Valid }, WorkingSetBytes = memory, PrivateBytes = memory / 2,
                ReadIoBytesPerSecond = new Metric { Value = 4096, State = io }, WriteIoBytesPerSecond = new Metric { Value = 8192, State = io }
            }, false);
            row.SetStatus(false, stale, false);
            return row;
        }
        var busy = Row(10, 12.5, 3 << 20, SampleState.Valid);
        busy.SetNetwork(new(1000, 3000, 4000), false, false, false);
        ProcessRow quiet = Row(11, double.NaN, 1 << 20, SampleState.Unavailable), gone = Row(12, 50, 5 << 20, SampleState.Valid, stale: true);
        var samples = new HistoryProcessSample[2];
        const uint memoryOnly = 1u << HistoryDisk.WorkingSet | 1u << HistoryDisk.PrivateBytes;
        Require(MonitorModel.FillStoredProcesses([busy, gone, quiet], samples) == 2 && samples[0].Identity == new HistoryProcessIdentity(new(1, 2), 10, GenerationKind.CreationTime, 11)
            && samples[0].Name == busy.Name && samples[0].ValidMask == 0b111111 && samples[0].Values[HistoryDisk.Cpu] == 12.5 && samples[0].Values[HistoryDisk.WorkingSet] == 3 << 20
            && samples[0].Values[HistoryDisk.PrivateBytes] == 3 << 19 && samples[0].Values[HistoryDisk.Read] == 4096 && samples[0].Values[HistoryDisk.Write] == 8192
            && samples[0].Values[HistoryDisk.Network] == 4000 && samples[1].Identity.Pid == 11 && samples[1].ValidMask == memoryOnly && samples[1].Values[HistoryDisk.Cpu] == 0,
            "The processes handed to the history on disk carry a stale row, or a value that was not measured.");
        Require(MonitorModel.FillStoredProcesses([busy, quiet, busy], samples) == 2 && MonitorModel.FillStoredProcesses([], samples) == 0 && MonitorModel.FillStoredProcesses([gone], samples) == 0
            && HistoryDisk.ProcessMetrics.Length <= NativeHistoryStore.MaximumProcessMetrics, "More processes were handed over than the buffer holds, or a stale one was.");

        string[] keys = [HistorySettings.EnabledKey, HistorySettings.DaysKey, HistorySettings.SizeKey, HistoryStateRow];
        var rows = keys.Select(key => settings.Rows.FirstOrDefault(row => row.Key == key)).ToArray();
        Require(rows.All(row => row?.Section.Key == "history") && rows[0] is ToggleSetting { Default: true, ControlId: "settings-history" }
            && rows[1] is ChoiceSetting { Default: "30", ControlId: "settings-history-days" } days && days.Options.Any(option => option.Id == days.Get())
            && rows[2] is ChoiceSetting { Default: "2048", ControlId: "settings-history-size" } size && size.Options.Any(option => option.Id == size.Get())
            && rows[3] is ButtonSetting { ControlId: "settings-history-delete", SentenceId: "settings-history-state" },
            "The Historie section lacks a row, a default or an automation id.");
        Require(rangeButtons.Count == HistoryRange.Seconds.Length
            && rangeButtons.Select(button => AutomationProperties.GetAutomationId(button)).SequenceEqual(HistoryRange.Seconds.Select(seconds => HistoryRange.Id(seconds)))
            && rangeButtons.Select(button => button.Content?.ToString()).SequenceEqual(HistoryRange.Seconds.Select(seconds => HistoryRange.Label(seconds))),
            "The graphs do not offer every window, in order, under its automation id.");
        // A QA launch, as this one, never opens the store; the state line then says so.
        Require(ReferenceEquals(performanceTimeline.History, historyRanges) && (historyDisk is null) == !SessionState.Enabled && ReferenceEquals(model.HistoryDisk, historyDisk)
            && (historyDisk is not null || settingNotes.GetValueOrDefault(HistoryStateRow) == HistoryDiskState.Absent.Text()),
            "The history on disk was opened by a launch that must not, or its state is not shown.");
        App.Trace($"History on disk passed: windows, join of disk and memory, gaps, settings, a store of its own; open={historyDisk is not null}");
    }
}
