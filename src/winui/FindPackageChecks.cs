namespace NksTaskMgr.WinUI;

/// <summary>The runtime checks of the search, filtering, window finder, CSV and unit features, called from the smoke run.</summary>
internal static class FindPackageChecks
{
    internal static void Run()
    {
        ProcessSearch.Check();
        ProcessVisibility.Check();
        WindowFinder.Check();
        WindowCommands.Check();
        CsvExport.Check();
        Display.CheckUnits();
    }
}
