using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;

namespace NksTaskMgr.WinUI;

/// <summary>"Exportovat zobrazené jako CSV…": the table of the open view with its visible columns and rows in their order.</summary>
public sealed partial class MainWindow
{
    private sealed record CsvTable(string Name, string[] Headers, List<CsvCell[]> Rows);
    private bool csvExporting;

    private void ConfigureCsvExport()
    {
        var menu = new MenuFlyout();
        var save = new MenuFlyoutItem { Text = Loc.T("Uložit snímek…") };
        AutomationProperties.SetAutomationId(save, "snapshot-export-save");
        save.Click += async (_, _) => await ExportSnapshotAsync();
        menu.Items.Add(save);
        menu.Items.Add(CsvMenuItem());
        exportSnapshot.Flyout = menu;
        foreach (var list in new ListView[] { appHistoryList, historyPageList, historyPageEventList }) list.ContextRequested += HistoryContextRequested;
        root.PreviewKeyDown += (_, args) => {
            if (args.Handled || args.Key != Windows.System.VirtualKey.E || !ShortcutModifier(Windows.System.VirtualKey.Control) || !ShortcutModifier(Windows.System.VirtualKey.Shift)
                || ShortcutModifier(Windows.System.VirtualKey.Menu)) return;
            args.Handled = true; _ = ExportCsvAsync();
        };
    }

    private MenuFlyoutItem CsvMenuItem()
    {
        var item = ContextItem(Loc.T("Exportovat zobrazené jako CSV…"), "context-export-csv", true, () => _ = ExportCsvAsync());
        item.KeyboardAcceleratorTextOverride = Loc.T("Ctrl+Shift+E");
        return item;
    }

    /// <summary>Appends the CSV command to a context menu, after a separator.</summary>
    private void AddCsvItem(MenuFlyout menu)
    {
        if (menu.Items.Count > 0 && menu.Items[^1] is not MenuFlyoutSeparator) menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(CsvMenuItem());
    }

    /// <summary>The menu of the lists of Historie: the row under the pointer to the clipboard and the export of the list.</summary>
    private void HistoryContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (args.Handled || view != DesktopView.AppHistory || sender is not ListView list) return;
        if ((args.OriginalSource as FrameworkElement)?.DataContext is { } under && list.Items.Contains(under)) list.SelectedItem = under;
        var menu = new MenuFlyout();
        if (HistoryRowText(list.SelectedItem) is { } row) menu.Items.Add(ContextItem(Loc.T("Kopírovat řádek"), "context-history-copy", true, () => CopyText(row)));
        menu.Items.Add(CsvMenuItem());
        ShowContextMenu(menu, list, args);
    }

    private async Task ExportCsvAsync()
    {
        if (csvExporting) return;
        csvExporting = true;
        try {
            var table = CurrentCsv();
            if (table is null) { Note(Loc.T("Tento pohled nemá tabulku, kterou jde exportovat.")); return; }
            var culture = CultureInfo.CurrentCulture;
            byte[] data = CsvExport.Encode(CsvExport.Build(table.Headers, table.Rows, culture));
            var picker = new FileSavePicker(AppWindow.Id) { SuggestedFileName = "nks-" + table.Name + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture), DefaultFileExtension = ".csv" };
            picker.FileTypeChoices.Add("CSV", new List<string> { ".csv" });
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;
            await Task.Run(() => CsvExport.Save(file.Path, data));
            Note(Loc.F("Uloženo do souboru {0}: {1} řádků", Path.GetFileName(file.Path), table.Rows.Count));
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or ArgumentException) {
            Note(Loc.F("Soubor CSV se nepodařilo uložit: {0}", error.Message));
        } finally { csvExporting = false; }
    }

    private CsvTable? CurrentCsv() => view switch {
        DesktopView.Processes => ProcessesCsv(),
        DesktopView.Applications => ApplicationsCsv(),
        DesktopView.Users => UsersCsv(),
        DesktopView.Services => ServicesCsv(),
        DesktopView.Connections => ConnectionsCsv(),
        DesktopView.Startup => StartupCsv(),
        DesktopView.AppHistory => historyPageShowsResources ? historyPageEventList.Visibility == Visibility.Visible ? HistoryEventsCsv() : HistoryProcessesCsv() : HistoryAppsCsv(),
        _ => null
    };

    private CsvTable ProcessesCsv()
    {
        var culture = CultureInfo.CurrentCulture;
        var columns = processTable.Columns.Items.Where(column => column.Visible).ToArray();
        var rows = new List<CsvCell[]>(model.VisibleProcesses.Count);
        foreach (var process in model.VisibleProcesses) {
            var cells = new CsvCell[columns.Length];
            for (int i = 0; i < columns.Length; ++i) {
                int id = columns[i].Id;
                // The counts are numbers, not grouped texts, so that a spreadsheet can add them up.
                cells[i] = process.Ended ? CsvExport.Text("") : id switch {
                    1 => CsvExport.Whole(process.Key.Pid, culture), 8 => CsvExport.Whole(process.Threads, culture), 9 => CsvExport.Whole(process.Handles, culture),
                    _ => CsvExport.Text(process.CellText(id))
                };
            }
            rows.Add(cells);
        }
        return new("processes", columns.Select(column => column.Title).ToArray(), rows);
    }

    /// <summary>The lines of Aplikace as they are listed now: applications, and what is unfolded under them, with their values.</summary>
    private CsvTable ApplicationsCsv()
    {
        var culture = CultureInfo.CurrentCulture;
        var rows = appItems.Select(line => new[] { CsvExport.Text(line.Title), CsvExport.Text(line.IsGroup ? Loc.T("Aplikace") : line.Window is not null ? Loc.T("Okno") : Loc.T("Proces")),
            line.Process is { } process ? CsvExport.Whole(process.Key.Pid, culture) : CsvExport.Text(""), CsvExport.Text(line.Cpu), CsvExport.Text(line.Memory),
            CsvExport.Text(line.Disk), CsvExport.Text(line.Network), CsvExport.Text(line.Gpu) }).ToList();
        return new("applications", [Loc.T("Aplikace"), Loc.T("Druh"), "PID", "CPU", Loc.T("Paměť"), Loc.T("Disk"), Loc.T("Síť"), "GPU"], rows);
    }

    /// <summary>The lines of Uživatelé as they are listed now: sessions, and the processes unfolded under them.</summary>
    private CsvTable UsersCsv()
    {
        var culture = CultureInfo.CurrentCulture;
        var rows = userItems.Select(line => new[] { CsvExport.Text(line.Title), CsvExport.Text(line.Process is null ? Loc.T("Relace") : Loc.T("Proces")),
            line.Group is uint session ? CsvExport.Whole(session, culture) : CsvExport.Text(""), line.Process is { } process ? CsvExport.Whole(process.Key.Pid, culture) : CsvExport.Text(""),
            CsvExport.Text(line.State), CsvExport.Text(line.Cpu), CsvExport.Text(line.Memory), CsvExport.Text(line.Disk), CsvExport.Text(line.Network) }).ToList();
        return new("users", [Loc.T("Uživatel"), Loc.T("Druh"), Loc.T("Relace"), "PID", Loc.T("Stav"), "CPU", Loc.T("Paměť"), Loc.T("Disk"), Loc.T("Síť")], rows);
    }

    private CsvTable? ServicesCsv()
    {
        if (servicesModel is null) return null;
        var culture = CultureInfo.CurrentCulture;
        var rows = servicesModel.Visible.Select(row => new[] { CsvExport.Text(row.Title), CsvExport.Text(row.Name), CsvExport.Text(row.StateText), CsvExport.Text(row.Startup),
            row.Pid == 0 ? CsvExport.Text("") : CsvExport.Whole(row.Pid, culture), CsvExport.Text(row.Account) }).ToList();
        return new("services", [Loc.T("Služba"), Loc.T("Název služby"), Loc.T("Stav"), Loc.T("Spouštění"), "PID", Loc.T("Účet")], rows);
    }

    private CsvTable ConnectionsCsv()
    {
        var culture = CultureInfo.CurrentCulture;
        var rows = connectionShown.Select(line => new[] { CsvExport.Text(line.ProcessText), CsvExport.Whole(line.Entry.Pid, culture), CsvExport.Text(line.ProtocolText),
            CsvExport.Text(line.LocalText), CsvExport.Whole(line.Entry.LocalPort, culture), CsvExport.Text(line.RemoteText),
            line.Entry.HasRemote ? CsvExport.Whole(line.Entry.RemotePort, culture) : CsvExport.Text(""), CsvExport.Text(line.StateText) }).ToList();
        return new("connections", Enumerable.Range(0, 8).Select(column => ConnectionHeading(column)).ToArray(), rows);
    }

    private CsvTable StartupCsv()
    {
        var rows = new List<CsvCell[]>();
        foreach (var row in startupRows) {
            if (!StartupMatches(row)) continue;
            rows.Add(startupColumns.Select(id => CsvExport.Text(StartupCellText(row, id))).ToArray());
        }
        return new("startup", startupColumns.Select(StartupHeading).ToArray(), rows);
    }

    private CsvTable HistoryAppsCsv() => new("history-apps", [Loc.T("Název"), Loc.T("Podrobnosti"), Loc.T("Čas CPU"), Loc.T("Síť"), Loc.T("Měřená síť")],
        appHistoryRows.Select(row => new[] { CsvExport.Text(row.Name), CsvExport.Text(row.Detail), CsvExport.Text(row.CpuText), CsvExport.Text(row.NetworkText), CsvExport.Text(row.MeteredText) }).ToList());

    private CsvTable HistoryProcessesCsv()
    {
        var culture = CultureInfo.CurrentCulture;
        var rows = historyPageRows.Select(line => new[] { CsvExport.Text(line.NameText), CsvExport.Whole(line.Key.Pid, culture), CsvExport.Text(line.CpuText),
            CsvExport.Text(line.MemoryText), CsvExport.Text(line.DiskText), CsvExport.Text(line.NetworkText) }).ToList();
        return new("history-resources", [Loc.T("Proces"), "PID", "CPU", Loc.T("Paměť"), Loc.T("Disk"), Loc.T("Síť")], rows);
    }

    private CsvTable HistoryEventsCsv()
    {
        var rows = (historyPageEventList.ItemsSource as System.Collections.IEnumerable ?? Array.Empty<object>()).OfType<ProcessEventRow>().Select(row => new[] {
            CsvExport.Text(row.TimeText), CsvExport.Text(row.EventText), CsvExport.Text(row.NameText), CsvExport.Text(row.PidText), CsvExport.Text(row.ParentText),
            CsvExport.Text(row.DurationText), CsvExport.Text(row.ExitText) }).ToList();
        return new("history-events", [Loc.T("Čas"), Loc.T("Událost"), Loc.T("Proces"), "PID", Loc.T("Rodič"), Loc.T("Doba"), Loc.T("Kód")], rows);
    }
}
