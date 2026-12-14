using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace NksTaskMgr.WinUI;

/// <summary>The "Bez systémových" toggle of the process filter, its status bar note and its place in the session file.</summary>
public sealed partial class MainWindow
{
    private readonly ToggleButton hideSystemToggle = Choice(Loc.T("Bez systémových"));

    private void AddHideSystemToggle(StackPanel filters)
    {
        hideSystemToggle.Height = 28;
        AutomationProperties.SetAutomationId(hideSystemToggle, "process-hide-system");
        AutomationProperties.SetName(hideSystemToggle, Loc.T("Skrýt systémové procesy"));
        ToolTipService.SetToolTip(hideSystemToggle, Loc.T("Skryje procesy relace 0 a systémových účtů. Součty v záhlaví zůstávají za celý systém."));
        hideSystemToggle.Click += (_, _) => {
            model.SetHideSystem(hideSystemToggle.IsChecked == true);
            nextSecondTick = 0; RefreshProcesses();
        };
        filters.Children.Add(hideSystemToggle);
    }

    /// <summary>Shows the toggle in Procesy only and keeps its state in line with the model, which a restored session sets.</summary>
    private void SyncHideSystemToggle()
    {
        var shown = view == DesktopView.Applications ? Visibility.Collapsed : Visibility.Visible;
        if (hideSystemToggle.Visibility != shown) hideSystemToggle.Visibility = shown;
        if (hideSystemToggle.IsChecked != model.HideSystem) hideSystemToggle.IsChecked = model.HideSystem;
    }

    /// <summary>Part of the status bar that says how many system processes the table leaves out.</summary>
    private string HiddenSystemNote() => view == DesktopView.Processes && model.HideSystem && model.HiddenSystemCount > 0 ? " · " + ProcessVisibility.Hidden(model.HiddenSystemCount) : "";

    private void RestoreFindSession(IReadOnlyDictionary<string, string> saved)
    {
        model.SetHideSystem(ProcessVisibility.Parse(saved.GetValueOrDefault(ProcessVisibility.SessionKey)));
        Display.SetUnits(Display.ParseSizes(saved.GetValueOrDefault(Display.SizeSessionKey)), Display.ParseNetwork(saved.GetValueOrDefault(Display.NetworkSessionKey)), false);
        Display.UnitsChanged += ApplyUnits;
        Closed += (_, _) => Display.UnitsChanged -= ApplyUnits;
    }

    private void SaveFindSession(Dictionary<string, string> values)
    {
        values[ProcessVisibility.SessionKey] = ProcessVisibility.Text(model.HideSystem);
        values[Display.SizeSessionKey] = Display.SizeText(Display.Sizes); values[Display.NetworkSessionKey] = Display.NetworkText(Display.Network);
    }
}
