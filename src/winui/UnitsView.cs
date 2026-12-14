namespace NksTaskMgr.WinUI;

/// <summary>The unit settings of the section Vzhled and what a change of them refreshes.</summary>
public sealed partial class MainWindow
{
    private void RegisterUnitSettings()
    {
        settings.Add(new ChoiceSetting("size-units", SettingSection.Appearance, Loc.T("Jednotky velikosti"), Loc.T("Paměť a data se ukazují po 1024 (MiB, GiB) nebo po 1000 (MB, GB)."),
            [new("binary", Loc.T("Dvojkové (MiB, GiB)")), new("decimal", Loc.T("Desítkové (MB, GB)"))],
            () => Display.SizeText(Display.Sizes), id => Display.SetUnits(Display.ParseSizes(id), Display.Network), "binary") { AutomationId = "setting-size-units" });
        settings.Add(new ChoiceSetting("network-units", SettingSection.Appearance, Loc.T("Jednotky sítě"), Loc.T("Rychlost sítě se ukazuje v bitech (Mb/s) nebo v bajtech za sekundu."),
            [new("bits", Loc.T("Bity (Mb/s)")), new("bytes", Loc.T("Bajty (MiB/s nebo MB/s)"))],
            () => Display.NetworkText(Display.Network), id => Display.SetUnits(Display.Sizes, Display.ParseNetwork(id)), "bits") { AutomationId = "setting-network-units" });
    }

    /// <summary>
    /// Writes the texts of sizes and speeds again after a choice of units changed: every process and resource row, the open table and the
    /// recorded lists, which keep texts they made before.
    /// </summary>
    private void ApplyUnits()
    {
        foreach (var row in model.Processes) row.UnitsChanged();
        foreach (var resource in model.AllResources) resource.UnitsChanged();
        historyPageLinesDirty = true; historyPageSeriesAtMs = 0;
        if (appHistoryRows.Length > 0) ReloadAppHistory();
        if (view is DesktopView.Processes or DesktopView.Applications) RefreshProcesses();
        else if (performance) RefreshPerformance();
        nextSecondTick = 0;
    }
}
