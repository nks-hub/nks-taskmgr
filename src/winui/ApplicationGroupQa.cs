namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    private bool applicationTableCheckRunning;

    internal async void BeginApplicationGroupChecks()
    {
        try {
            model.SetPaused(true);
            await CheckApplicationNavigationAsync();
            applicationTableCheckRunning = true;
            try { await CheckApplicationTableAsync(); } finally { applicationTableCheckRunning = false; }
            ShowApplications(true);
            ShowView(DesktopView.Applications);
            model.SetPaused(false);
            await CheckApplicationInventoryRecoveryAsync();
            if (App.ApplicationGroupsUnhandledError) throw new InvalidOperationException("Application group rendering raised an unhandled error.");
            App.Trace("Application group checks passed");
        } catch (Exception error) {
            App.Trace(error.ToString());
            Environment.ExitCode = 1;
        } finally { Close(); }
    }
}
