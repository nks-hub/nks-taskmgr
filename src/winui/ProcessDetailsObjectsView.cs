using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

internal sealed partial class ProcessDetailsView
{
    private ProcessHandleObservation? observation;
    private ProcessHandleInfo? observationHandle;
    private DateTimeOffset? observationTime;
    private readonly ulong created100ns;
    private readonly string processName;
    private readonly Func<ProcessActionsRequest, bool, CancellationToken, Task<ProcessActionsBatch>>? executeAction;

    private void ClearObservation() { observation = null; observationHandle = null; observationTime = null; }

    private bool UpdateObjectDetail()
    {
        if (mode is not (ProcessDetailsCommand.Memory or ProcessDetailsCommand.Handles)) return false;
        var text = new StringBuilder();
        if (SelectedRow is ProcessMemoryRegion region) {
            text.Append(Loc.F("Základní adresa: 0x{0}", MonoText.Mark(region.BaseAddress.ToString("X16")))).AppendLine();
            text.Append(Loc.F("Konec oblasti: 0x{0}", MonoText.Mark((region.BaseAddress + region.RegionSize).ToString("X16")))).AppendLine();
            text.Append(Loc.F("Velikost: {0} B", region.RegionSize.ToString("N0", Czech))).AppendLine();
            text.Append(Loc.F("Stav: {0}", ProcessMemoryRegion.StateText(region.State))).AppendLine();
            text.Append(Loc.F("Typ: {0}", ProcessMemoryRegion.TypeText(region.Type))).AppendLine();
            text.Append(Loc.F("Ochrana: {0}", region.State == 0x1000 ? Protection(region.Protection, true) : Loc.T("Pro tento stav není určena"))).AppendLine();
            text.Append(Loc.F("Základní adresa alokace: {0}", region.State == 0x10000 ? Loc.T("Volná oblast") : MonoText.Mark("0x" + region.AllocationBase.ToString("X16")))).AppendLine();
            text.Append(Loc.F("Původní ochrana alokace: {0}", region.State == 0x10000 ? Loc.T("Volná oblast") : Protection(region.AllocationProtection, true)));
        } else if (SelectedHandle is { } handle) {
            text.Append(Loc.F("Hodnota handle: 0x{0}", MonoText.Mark(handle.Value.ToString("X")))).AppendLine();
            text.Append(Loc.F("Přístup ve snímku: 0x{0}", MonoText.Mark(handle.GrantedAccess.ToString("X8")))).AppendLine();
            text.Append(Loc.F("Typ objektu: {0} (index {1})", ProcessFacts.ObjectTypeName(handle.TypeIndex), handle.TypeIndex.ToString(Czech))).AppendLine();
            text.Append(Loc.F("Atributy ve snímku: 0x{0}", MonoText.Mark(handle.Attributes.ToString("X8")))).AppendLine().AppendLine();
            if (observation is not null && ReferenceEquals(observationHandle, handle)) {
                text.Append(Loc.F("Aktuálně zachycený typ: {0}", ObjectText(observation.Type, observation.TypeState, observation.TypeNtStatus, false))).AppendLine();
                text.Append(Loc.F("Aktuálně zachycený název: {0}", ObjectText(observation.Name, observation.NameState, observation.NameNtStatus, true))).AppendLine();
                if (observation.Fingerprint.Present) text.Append(Loc.F("Otisk objektu: {0}", MonoText.Mark(observation.Fingerprint.Text))).AppendLine();
                text.Append(Loc.F("Pozorováno: {0}", observationTime?.LocalDateTime.ToString("g", Czech))).AppendLine();
            } else text.AppendLine(Loc.T("Typ a název objektu zatím nebyly zjištěné."));
            text.AppendLine().Append(Loc.T("Dotaz zachytí objekt aktuálně duplikovaný pod touto hodnotou. Po uzavření a opětovném použití handle může jít o jiný objekt než ve snímku."));
        } else text.Append(Loc.T("Vyberte řádek ze seznamu."));
        detail.Text = text.ToString(); return true;
    }

    private static string ObjectText(string value, SampleState state, int status, bool name)
        => state == SampleState.Valid ? value.Length == 0 ? name ? Loc.T("Nepojmenovaný objekt") : Loc.T("Prázdný typ") : name ? MonoText.MarkPath(value) : value
            : MetricState(state, 0) + (status == 0 ? "" : " (NT " + MonoText.Mark("0x" + unchecked((uint)status).ToString("X8")) + ")");

    /// <summary>Names the protection and appends its mask; <paramref name="marked"/> sets the mask in the monospaced face of the detail text.</summary>
    private static string Protection(uint value, bool marked = false)
    {
        string basis = (value & 0xff) switch {
            1 => Loc.T("Bez přístupu"), 2 => Loc.T("Čtení"), 4 => Loc.T("Čtení / zápis"), 8 => Loc.T("Kopie při zápisu"),
            0x10 => Loc.T("Pouze spuštění"), 0x20 => Loc.T("Spuštění / čtení"), 0x40 => Loc.T("Spuštění / čtení / zápis"), 0x80 => Loc.T("Spuštění / kopie při zápisu"), _ => Loc.T("Neuvedena")
        };
        if ((value & 0x100) != 0) basis += " · GUARD";
        if ((value & 0x200) != 0) basis += " · NOCACHE";
        if ((value & 0x400) != 0) basis += " · WRITECOMBINE";
        string mask = "0x" + value.ToString("X8");
        return basis + " (" + (marked ? MonoText.Mark(mask) : mask) + ")";
    }

    private void ConfigureHandleClose() => list.ContextRequested += (_, args) => {
        if (mode != ProcessDetailsCommand.Handles || args.Handled) return;
        bool pointer = args.TryGetPosition(list, out var point);
        var source = pointer ? args.OriginalSource as DependencyObject : FocusManager.GetFocusedElement(list.XamlRoot) as DependencyObject;
        if (ContextListSelection.FromSource(list, source, !pointer) is not ProcessDetailsRow { Source: ProcessHandleInfo handle }) return;
        args.Handled = true;
        bool enabled = executeAction is not null && operation is null && !targetChanged && isCurrent();
        var menu = new MenuFlyout();
        foreach (bool elevated in new[] { false, true }) {
            var item = new MenuFlyoutItem { Text = elevated ? Loc.T("Zavřít handle jako správce…") : Loc.T("Zavřít handle v procesu…"), IsEnabled = enabled };
            Identify(item, elevated ? "process-details-close-handle-elevated" : "process-details-close-handle",
                elevated ? Loc.T("Zavřít vybraný handle v cílovém procesu se zvýšenými právy") : Loc.T("Zavřít vybraný handle v cílovém procesu"));
            item.Click += async (_, _) => await CloseHandleAsync(handle, elevated, null);
            if (elevated) menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(item);
        }
        if (pointer) menu.ShowAt(list, new FlyoutShowOptions { Position = point });
        else menu.ShowAt(list.ContainerFromItem(list.SelectedItem) as FrameworkElement ?? list);
    };

    private bool closingHandle;

    /// <summary>
    /// Closes a handle that a file users search found in this process: shows the handles, selects the one with the value
    /// of the finding and continues with the list's own command, so the confirmation and the checks before closing are
    /// the same. The value alone does not name the object: the process can have closed the handle since the search and
    /// opened something else under the same value. The command goes on only while the object under the value is the
    /// one the finding describes. Returns why nothing was offered for closing; null once the command has taken over.
    /// </summary>
    internal async Task<string?> CloseFoundHandleAsync(FileUserHandle found)
    {
        // The first activation reads the threads; that read has to end before the handles can be shown.
        for (int wait = 0; (!activated || operation is not null) && wait < 100 && !closed; ++wait) await Task.Delay(50);
        if (closed || !activated || operation is not null || closingHandle) return Loc.T("Objekt pod hodnotou handle teď nejde ověřit. Handle nebyl zavřen.");
        ShowOverview(false);
        // A filter left in the list could hide the handle, so the filters start again.
        configuredMode = null;
        await ReadAsync(ProcessDetailsCommand.Handles);
        if (closed || mode != ProcessDetailsCommand.Handles || handlesSnapshot is null) return Loc.T("Objekt pod hodnotou handle teď nejde ověřit. Handle nebyl zavřen.");
        var item = (list.ItemsSource as ProcessDetailsRow[])?.FirstOrDefault(row => row.Source is ProcessHandleInfo listed && listed.Value == found.Handle);
        if (item?.Source is not ProcessHandleInfo handle) return state.Text = Loc.T("Handle s touto hodnotou už v procesu není.");
        list.SelectedItem = item; list.ScrollIntoView(item);
        return await CloseHandleAsync(handle, false, found);
    }

    /// <summary><paramref name="found"/> is set when the command comes from a search result; see <see cref="CloseSelectedHandleAsync"/>.</summary>
    private async Task<string?> CloseHandleAsync(ProcessHandleInfo handle, bool elevated, FileUserHandle? found)
    {
        // One confirmation at a time: a second dialog in this window cannot open.
        if (closingHandle) return found is null ? null : Loc.T("Objekt pod hodnotou handle teď nejde ověřit. Handle nebyl zavřen.");
        closingHandle = true;
        try { return await CloseSelectedHandleAsync(handle, elevated, found); }
        finally { closingHandle = false; }
    }

    /// <summary>
    /// Confirms and closes a handle of the list. With <paramref name="found"/> the handle was chosen by a search result
    /// and not in this list, so the object observed under its value has to be the one the search found; the same
    /// observation then names the object in the confirmation and is what the worker rechecks before it closes.
    /// Returns why the confirmation was not offered, null otherwise.
    /// </summary>
    private async Task<string?> CloseSelectedHandleAsync(ProcessHandleInfo handle, bool elevated, FileUserHandle? found)
    {
        string unverified = Loc.T("Objekt pod hodnotou handle teď nejde ověřit. Handle nebyl zavřen.");
        if (executeAction is null || closed || operation is not null) return found is null ? null : unverified;
        // The dialog names the object observed under this value right now; the worker rechecks it before closing.
        await ReadAsync(ProcessDetailsCommand.HandleInfo, handle: handle);
        if (closed || targetChanged || !isCurrent()) return found is null ? null : Loc.T("Proces už není aktuální. Handle nebyl zavřen.");
        if (!ReferenceEquals(observationHandle, handle) || observation is not { } seen) return found is null ? null : unverified;
        if (seen.TypeState != SampleState.Valid) return state.Text = Loc.T("Typ objektu nelze ověřit, proto handle nelze bezpečně zavřít.");
        if (seen.Type == "File" && seen.NameState != SampleState.Valid) return state.Text = Loc.T("Název souboru nelze přečíst, proto handle nelze bezpečně zavřít.");
        if (found is not null && !found.SameObject(handle, seen)) return state.Text = Loc.T("Pod hodnotou handle je teď jiný objekt než při hledání. Handle nebyl zavřen.");
        var spec = new ProcessHandleSpec(handle.Value, handle.GrantedAccess, handle.TypeIndex, seen.Type,
            seen.NameState == SampleState.Valid ? seen.Name : null, seen.Fingerprint);
        if (!await ConfirmHandleCloseAsync(spec, elevated) || closed) return null;
        if (targetChanged || !isCurrent() || operation is not null) { state.Text = Loc.T("Proces už není aktuální. Handle nebyl zavřen."); return null; }
        using var current = new CancellationTokenSource(); operation = current; UpdateAvailability();
        state.Text = elevated ? Loc.T("Čekám na UAC, potvrzení správce a výsledek…") : Loc.T("Zavírám handle a čekám na výsledek pracovníka…");
        string result; bool confirmed = false;
        try {
            var batch = await executeAction(new ProcessActionsRequest(ProcessActionCommand.CloseHandle,
                [new ProcessActionTarget(Key, created100ns)], Handle: spec), elevated, current.Token);
            string broker = ElevationBrokerClient.Status(batch.Error);
            result = (broker.Length > 0 ? broker + "\n" : "") + (batch.Frame == ProcessActionFrame.Results && batch.Results.Length == 1
                ? MainWindow.ActionResultText(batch.Results[0], ProcessActionCommand.CloseHandle)
                : batch.Accepted ? Loc.T("Výsledek není známý. Handle mohl být zavřen.") : Loc.T("Pracovník požadavek nepřijal. Handle nebyl zavřen."));
            confirmed = batch.Results is [{ Outcome: ProcessActionOutcome.Applied }];
        } catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or OperationCanceledException or ArgumentException) {
            result = Loc.T("Výsledek není známý. Handle mohl být zavřen.") + " " + (error is OperationCanceledException ? Loc.T("Čekání bylo zrušeno.") : error.Message);
        } finally { operation = null; if (!closed) UpdateAvailability(); }
        if (closed) return null;
        state.Text = result.Replace('\n', ' ');
        await HandleDialog(Loc.T("Výsledek zavření handle"), HandleSummary(spec) + "\n\n" + result).ShowAsync();
        if (confirmed && !closed) await ReadAsync(ProcessDetailsCommand.Handles);
        return null;
    }

    private async Task<bool> ConfirmHandleCloseAsync(ProcessHandleSpec spec, bool elevated)
    {
        var acknowledge = new CheckBox { Content = Loc.T("Rozumím, že proces může spadnout nebo přijít o data."), FontSize = 12 };
        var dialog = HandleDialog(Loc.T("Zavřít handle v cizím procesu"), HandleSummary(spec) + "\n\n"
            + Loc.T("Proces o zavření neví a s handlem může dál počítat. Může spadnout, přestat fungovat nebo ztratit či poškodit neuložená data. Zavření nelze vrátit.") + "\n\n"
            + Loc.F("Těsně před zavřením se znovu ověří identita procesu a to, že pod hodnotou je objekt stejného typu a přístupu{0}{1}. Pokud se cokoli změnilo, zavření se odmítne.",
                spec.Name is { Length: > 0 } ? Loc.T(", se stejným názvem") : "", spec.Fingerprint.Present ? Loc.T(", se stejným otiskem") : "")
            + (spec.Name is { Length: > 0 } || spec.Fingerprint.Present ? "" : " " + Loc.T("Objekt nemá název ani otisk, takže jeho totožnost s tímto řádkem prokázat nelze; ověří se jen typ a přístup."))
            + (elevated ? "\n\n" + Loc.T("Následuje UAC a vlastní potvrzení správce. Nepotvrzený požadavek se neopakuje.") : ""), acknowledge);
        dialog.PrimaryButtonText = Loc.T("Zavřít handle"); dialog.CloseButtonText = Loc.T("Zrušit"); dialog.IsPrimaryButtonEnabled = false;
        acknowledge.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = true;
        acknowledge.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = false;
        return await dialog.ShowAsync() == ContentDialogResult.Primary && acknowledge.IsChecked == true;
    }

    private string HandleSummary(ProcessHandleSpec spec) => Loc.F("Proces: {0} · PID {1}", processName, Key.Pid.ToString(Czech))
        + "\n" + Loc.F("Handle: 0x{0} · přístup 0x{1}", MonoText.Mark(spec.Value.ToString("X")), MonoText.Mark(spec.GrantedAccess.ToString("X8")))
        + "\n" + Loc.F("Objekt: {0} · {1}", spec.Type, spec.Name is null ? Loc.T("název nelze ověřit") : spec.Name.Length == 0 ? Loc.T("nepojmenovaný") : MonoText.MarkPath(Flat(spec.Name)))
        + (spec.Fingerprint.Present ? "\n" + Loc.F("Otisk: {0}", MonoText.Mark(spec.Fingerprint.Text)) : "");

    private ContentDialog HandleDialog(string heading, string text, UIElement? extra = null)
    {
        var content = new StackPanel { Spacing = 10, MinWidth = 320 };
        var block = new TextBlock { FontFamily = UiTypography.Font, FontSize = 12, TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true, Foreground = Display.Brush(0xe9eef0) };
        MonoText.Fill(block, text); content.Children.Add(block);
        if (extra is not null) content.Children.Add(extra);
        return Appearance.Dialog(new ContentDialog { Title = heading, XamlRoot = layout.XamlRoot, CloseButtonText = Loc.T("Zavřít"),
            DefaultButton = ContentDialogButton.Close, Content = new ScrollViewer { Content = content, MaxHeight = 460,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } });
    }
}
