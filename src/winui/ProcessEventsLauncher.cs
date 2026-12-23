using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Windowing;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    private readonly Button processEventsButton = Button("");
    private readonly ProcessTimeline processTimeline = new();
    private ProcessCapture? processCapture;
    private ProcessEventsWindow? processEventsWindow;
    private bool waitingForEventsStop, allowMainEventsClose;

    private void ConfigureProcessEvents()
    {
        processCapture = new ProcessCapture(DispatcherQueue, processTimeline, () => (model.ProcessTime, model.BootIdentity.Identifier, model.BootIdentity.State));
        if (RunningElevated) processCapture.Start();
        processEventsButton.Width = 35; processEventsButton.Padding = new Thickness(0);
        processEventsButton.Content = UiIcon.Create("events", 0x95a4ad, 19);
        AutomationProperties.SetName(processEventsButton, Loc.T("Události: spuštěné a ukončené procesy"));
        AutomationProperties.SetAutomationId(processEventsButton, "process-events");
        ToolTipService.SetToolTip(processEventsButton, Loc.T("Události: spuštěné a ukončené procesy"));
        processEventsButton.Click += (_, _) => {
            if (waitingForEventsStop || allowMainEventsClose) return;
            if (processEventsWindow is null) {
                var window = new ProcessEventsWindow(processTimeline, processCapture) { RequestElevation = OfferElevationFromEvents, RevealProcess = RevealFromEvents };
                processEventsWindow = window;
                window.Closed += (_, _) => { if (ReferenceEquals(processEventsWindow, window)) processEventsWindow = null; };
            }
            processEventsWindow.Activate();
        };
        AppWindow.Closing += OnMainEventsClosing;
        Closed += (_, _) => { allowMainEventsClose = true; processEventsWindow?.Close(); processCapture?.Dispose(); };
    }

    // The events window has no owner: it stays on screen while the main window is minimized or hidden beside the clock.
    // What it asks of the main window therefore brings that window back first.
    private void OfferElevationFromEvents()
    {
        RestoreFromTray();
        _ = OfferRestartElevatedAsync(Loc.T("Návratové kódy a velmi krátké procesy zachytí jen sledování ETW, které vyžaduje práva správce."));
    }

    private bool RevealFromEvents(ProcessKey key)
    {
        if (model.Processes.FirstOrDefault(row => row.Key == key) is not { } row) return false;
        RestoreFromTray(); RevealProcess(row);
        return true;
    }

    /// <summary>The last step of the self-check: a process shown from the events window restores a minimized main window.</summary>
    private void CheckEventsRestoreMain()
    {
        var own = model.Processes.First(row => row.Key.Pid == Environment.ProcessId);
        ShowView(DesktopView.Performance); ShowWindow(windowHandle, 6);
        if (!IsIconic(windowHandle)) throw new InvalidOperationException("The main window did not minimize for the check of the events window.");
        if (!RevealFromEvents(own.Key) || IsIconic(windowHandle) || view != DesktopView.Processes)
            throw new InvalidOperationException("Showing a process from the events window left the main window minimized or on another page.");
        App.Trace("Events window passed: a process shown from it restores the minimized main window");
    }

    private void OnMainEventsClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        // The close button may only hide the window; the capture then goes on with the application.
        if (KeepRunningOnClose()) { args.Cancel = true; DispatcherQueue.TryEnqueue(() => { if (KeepRunningOnClose()) HideToTray(); }); return; }
        if (!systemDialogsGone && SystemDialogs.Any()) { args.Cancel = true; RequestMainClose(); return; }
        if (allowMainEventsClose || processCapture is not { Active: true } && liveCpuProfile is null) return;
        args.Cancel = true;
        RequestMainClose();
    }

    private void RequestMainClose() => DispatcherQueue.TryEnqueue(async () => await CloseMainAsync());

    private async Task CloseMainAsync()
    {
        if (waitingForEventsStop) return;
        var capture = processCapture;
        if (capture is not { Active: true } && liveCpuProfile is null) { Quit(); return; }
        waitingForEventsStop = true; processEventsButton.IsEnabled = false;
        bool clean = capture is null || await capture.StopForCloseAsync();
        if (allowMainEventsClose) return;
        if (!clean) {
            // Exit from the notification area icon reaches here with the window hidden; the question needs it on screen.
            if (!AppWindow.IsVisible) RestoreFromTray();
            var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = Loc.T("Zastavení a dočtení záznamu nebylo potvrzené"),
                PrimaryButtonText = Loc.T("Zavřít i tak"), CloseButtonText = Loc.T("Ponechat aplikaci otevřenou"),
                Content = Loc.T("Nepodařilo se potvrdit úklid vlastní relace ETW nebo dočíst její události. Relace může dál zaznamenávat a při zavření se mohou ztratit dosud nepřečtené události. Aplikaci lze ponechat otevřenou a zkusit zastavení znovu.") };
            Appearance.Dialog(dialog);
            try { clean = await dialog.ShowAsync() == ContentDialogResult.Primary; }
            catch (InvalidOperationException) { clean = false; }
        }
        if (clean) {
            if (!await FlushLiveCpuProfileAsync()) {
                if (Environment.ExitCode == 0) Environment.ExitCode = 2;
                System.Diagnostics.Debug.WriteLine("Tick CPU profile incomplete; persistence HRESULT=" + liveCpuProfile?.PersistenceError);
            }
            allowMainEventsClose = true; DispatcherQueue.TryEnqueue(() => { processEventsWindow?.Close(); Quit(); });
        } else { waitingForEventsStop = quitting = false; capture?.Resume(); processEventsButton.IsEnabled = true; }
    }
}
