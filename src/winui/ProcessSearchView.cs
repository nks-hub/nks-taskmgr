using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>Sources of the wider search of Procesy and Aplikace: the services the service manager lists and the window inventory.</summary>
public sealed partial class MainWindow
{
    private bool searchServicesSeen;

    /// <summary>True while a search text in Procesy or Aplikace needs the window titles; they come from the application inventory.</summary>
    private bool WindowSearchWanted => processQuery.Length > 0 && view is DesktopView.Processes or DesktopView.Applications;

    /// <summary>
    /// Keeps the service list alive while a search text is typed in a process view, so the search finds the services a process hosts,
    /// and filters again once the first list arrived. True while the services are wanted for the search.
    /// </summary>
    private bool FollowSearchSources()
    {
        if (!WindowSearchWanted) { searchServicesSeen = false; return false; }
        model.HostedServices ??= pid => servicesModel?.HostedServiceNames(pid) ?? "";
        if (servicesModel is null) {
            try { servicesModel = new ServiceModel(); } catch (NativeMonitorException) { return false; }
            if (SessionState.Numbers(savedServices) is [int filter, int column, int reverse and (0 or 1)]) servicesModel.Restore(filter, column, reverse == 1);
        }
        if (!searchServicesSeen && servicesModel.Time != 0) {
            searchServicesSeen = true; model.RefilterSearch(); RefreshProcesses();
        }
        return true;
    }
}
