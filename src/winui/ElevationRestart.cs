using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace NksTaskMgr.WinUI;

/// <summary>
/// Restarts the whole application with an administrator token through the normal UAC prompt. The single-instance
/// name differs per elevation level, so the elevated copy starts on its own and this copy closes after it launched.
/// </summary>
public sealed partial class MainWindow
{
    internal static bool RunningElevated { get; } = LaunchArguments.IsElevated();

    private string CurrentViewArgument() => LaunchArguments.ViewName(view);

    /// <summary>Starts an elevated copy in the current view and closes this one; false when the UAC prompt was declined or failed.</summary>
    internal bool RestartElevated()
    {
        if (RunningElevated || Environment.ProcessPath is not { } path) return false;
        // The elevated copy registers the global shortcut while this one is still closing.
        GlobalHotkey.Suspend();
        try {
            Process.Start(new ProcessStartInfo(path, "--view=" + CurrentViewArgument()) { UseShellExecute = true, Verb = "runas" })?.Dispose();
        } catch (Win32Exception error) when (error.NativeErrorCode == 1223) {
            GlobalHotkey.Resume();
            return false;
        } catch (Win32Exception error) {
            GlobalHotkey.Resume();
            _ = ShowElevationFailureAsync(error.Message);
            return false;
        }
        Quit();
        return true;
    }

    /// <summary>Explains why a feature needs an administrator and offers the restart; the user decides in the dialog.</summary>
    internal async Task<bool> OfferRestartElevatedAsync(string reason)
    {
        if (RunningElevated) return false;
        var dialog = Appearance.Dialog(new ContentDialog {
            Title = Loc.T("Vyžaduje oprávnění správce"), XamlRoot = root.XamlRoot,
            Content = ServiceActionText(reason + "\n" + Loc.T("NKS Task Manager se zavře a spustí znovu jako správce ve stejném pohledu. Windows zobrazí výzvu UAC."), 0xe9eef0),
            PrimaryButtonText = Loc.T("Spustit jako správce"), CloseButtonText = Loc.T("Zrušit"), DefaultButton = ContentDialogButton.Primary
        });
        // Only one ContentDialog may be open; with another one on screen the reason goes to the status line.
        try { return await dialog.ShowAsync() == ContentDialogResult.Primary && RestartElevated(); }
        catch (System.Runtime.InteropServices.COMException) { Note(reason); return false; }
    }

    /// <summary>The button of a view whose values need an administrator: asks the same question as the status bar badge, without clashing with an open dialog.</summary>
    private async Task OfferElevationFromViewAsync(string reason)
    {
        if (shortcutsOpen || runTaskOpen || processActionBusy || serviceActionBusy || userActionBusy || replacementBusy) return;
        shortcutsOpen = true;
        try { await OfferRestartElevatedAsync(reason); }
        finally { shortcutsOpen = false; }
    }

    private async Task ShowElevationFailureAsync(string message)
    {
        try {
            await Appearance.Dialog(new ContentDialog {
                Title = Loc.T("Spuštění jako správce selhalo"), XamlRoot = root.XamlRoot, Content = ServiceActionText(message, 0xe9eef0), CloseButtonText = Loc.T("Zavřít")
            }).ShowAsync();
        } catch (System.Runtime.InteropServices.COMException) { Note(Loc.T("Spuštění jako správce selhalo") + ": " + message); }
    }

    private readonly Button elevationBadge = new() {
        MinWidth = 0, MinHeight = 0, Height = 16, Padding = new Thickness(5, 0, 5, 0), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(3),
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Foreground = Display.Brush(RunningElevated ? 0xe9eef0u : 0x95a4adu),
        // Top-aligned like the summary beside it, so both texts share a line; the focus frame stays inside the bar.
        VerticalAlignment = VerticalAlignment.Top, FocusVisualMargin = new Thickness(0)
    };
    private readonly TextBlock elevationBadgeText = new() {
        Text = ElevationBadge.Text(RunningElevated), FontFamily = UiTypography.Font, FontSize = 11, VerticalAlignment = VerticalAlignment.Center
    };
    private bool? compactElevationBadge;

    /// <summary>
    /// The status bar content: the live summary on the left and the privilege badge at the right end. A standard user opens
    /// the restart offer with the badge; in an elevated copy it only names the state.
    /// </summary>
    private Grid BuildStatusLine()
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        content.Children.Add(new FontIcon { Glyph = "", FontSize = 12 });
        content.Children.Add(elevationBadgeText);
        elevationBadge.Content = content;
        AutomationProperties.SetAutomationId(elevationBadge, "status-elevation");
        AutomationProperties.SetName(elevationBadge, ElevationBadge.Name(RunningElevated));
        AutomationProperties.SetHelpText(elevationBadge, ElevationBadge.Hint(RunningElevated));
        ToolTipService.SetToolTip(elevationBadge, ElevationBadge.ToolTip(RunningElevated, false));
        if (!RunningElevated) elevationBadge.Click += async (_, _) => await OfferElevationFromBadgeAsync();
        root.SizeChanged += (_, _) => ResizeElevationBadge();
        var line = new Grid { ColumnSpacing = 8 };
        line.ColumnDefinitions.Add(new ColumnDefinition()); line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.Children.Add(footer); Grid.SetColumn(elevationBadge, 1); line.Children.Add(elevationBadge);
        return line;
    }

    private void ResizeElevationBadge()
    {
        if (root.ActualWidth <= 0) return;
        bool compact = ElevationBadge.Compact(root.ActualWidth);
        if (compactElevationBadge == compact) return;
        compactElevationBadge = compact;
        elevationBadgeText.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(elevationBadge, ElevationBadge.ToolTip(RunningElevated, compact));
    }

    /// <summary>Offers the restart as administrator from the status bar; it holds the guard of the shortcuts overview, so no second dialog opens over it.</summary>
    private async Task OfferElevationFromBadgeAsync()
    {
        if (shortcutsOpen || runTaskOpen || processActionBusy || serviceActionBusy || userActionBusy || replacementBusy) return;
        shortcutsOpen = true;
        try { await OfferRestartElevatedAsync(ElevationBadge.Hint(false)); }
        finally { shortcutsOpen = false; }
    }

    private static string AlwaysElevatedHint => Loc.T("Při každém spuštění, i přes Ctrl+Shift+Esc, se Windows zeptá na práva správce (výzva UAC). Bez nich chybí návratové kódy a velmi krátké procesy, síť není rozdělená na příjem a odeslání a podrobnosti cizích procesů nejsou dostupné.");

    /// <summary>Stores the choice to start every launch elevated; the gear menu and the settings page both change it here.</summary>
    private void SetAlwaysElevated(bool always)
    {
        if (!ElevationPreference.Select(always)) { Note(Loc.T("Volbu se nepodařilo uložit.")); return; }
        // Turning the choice off ends the note about the next start; the live summary returns with the next tick.
        if (always && !RunningElevated) Note(Loc.T("Od příštího spuštění poběží NKS jako správce.")); else footerNoteUntil = 0;
    }

    private void AddElevationMenu(MenuFlyout menu)
    {
        menu.Items.Add(new MenuFlyoutSeparator());
        var always = new ToggleMenuFlyoutItem { Text = Loc.T("Spouštět vždy jako správce"), IsChecked = ElevationPreference.Always };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(always, "always-elevated");
        ToolTipService.SetToolTip(always, AlwaysElevatedHint);
        always.Click += (_, _) => { SetAlwaysElevated(always.IsChecked); always.IsChecked = ElevationPreference.Always; };
        // The settings page changes the same choice.
        menu.Opening += (_, _) => always.IsChecked = ElevationPreference.Always;
        menu.Items.Add(always);
        if (RunningElevated) return;
        var item = new MenuFlyoutItem { Text = Loc.T("Spustit znovu jako správce"), Icon = new FontIcon { Glyph = "" } };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, "restart-elevated");
        item.Click += (_, _) => RestartElevated();
        menu.Items.Add(item);
    }
}

/// <summary>Texts and the compact rule of the privilege badge in the status bar; pure, so they are checked without a window.</summary>
internal static class ElevationBadge
{
    /// <summary>Up to this window width in DIP the badge keeps only its icon; the sidebar used the same limit for its icon-only buttons.</summary>
    internal const double CompactWidth = 1000;

    internal static string Text(bool elevated) => elevated ? Loc.T("Správce") : Loc.T("Běžný uživatel");

    internal static string Hint(bool elevated) => elevated ? Loc.T("Aplikace běží s právy správce.")
        : Loc.T("Některé hodnoty a akce u procesů jiných uživatelů vyžadují práva správce.");

    internal static string Name(bool elevated) => Loc.F("Oprávnění aplikace: {0}", Text(elevated));

    /// <summary>The icon-only badge moves its text into the tooltip.</summary>
    internal static string ToolTip(bool elevated, bool compact) => compact ? Text(elevated) + "\n" + Hint(elevated) : Hint(elevated);

    internal static bool Compact(double width) => width <= CompactWidth;

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(Text(false) == Loc.T("Běžný uživatel") && Text(true) == Loc.T("Správce") && Text(false) != Text(true), "The privilege badge names both states alike.");
        Require(Name(false).Contains(Text(false), StringComparison.Ordinal) && Name(true).Contains(Text(true), StringComparison.Ordinal) && Name(false) != Name(true),
            "The accessible name of the privilege badge lost its state.");
        Require(Hint(false) != Hint(true) && ToolTip(false, false) == Hint(false) && ToolTip(true, false) == Hint(true), "The full badge repeats its text in the tooltip.");
        Require(ToolTip(false, true) == Text(false) + "\n" + Hint(false) && ToolTip(true, true) == Text(true) + "\n" + Hint(true), "The icon-only badge lost its text.");
        Require(Compact(760) && Compact(CompactWidth) && !Compact(CompactWidth + 1) && !Compact(1920), "The privilege badge switches to its icon at the wrong width.");
    }
}

/// <summary>The per-user choice to start every launch elevated; a standard token then relaunches itself through UAC before any window opens.</summary>
internal static class ElevationPreference
{
    private const string Marker = "--elevation-requested";
    private static readonly string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NksTaskMgr", "elevation.txt");
    internal static bool Always { get; private set; } = Read();

    internal static bool Select(bool always)
    {
        if (!SettingsFile.Write(path, always ? "always" : "never")) return false;
        Always = always; return true;
    }

    private static bool Read()
    {
        try { return File.Exists(path) && File.ReadAllText(path).Trim() == "always"; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Arguments for the elevated relaunch, or null when this launch stays as it is. The marker stops a loop when UAC
    /// is off for a standard user and the relaunch comes back without elevation.
    /// </summary>
    internal static string[]? RelaunchArguments(bool always, bool elevated, string[] args) =>
        !always || elevated || args.Contains(Marker) || LaunchArguments.Parse(args).Independent ? null : [.. args.Skip(1), Marker];

    /// <summary>True when an elevated copy was started and this process should exit; a declined UAC prompt keeps this launch.</summary>
    internal static bool TryRelaunch()
    {
        if (RelaunchArguments(Always, MainWindow.RunningElevated, LaunchArguments.Current) is not { } arguments || Environment.ProcessPath is not { } exe) return false;
        var start = new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        try { Process.Start(start)?.Dispose(); return true; }
        catch (Win32Exception) { return false; }
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(RelaunchArguments(true, false, ["gui"]) is [Marker], "An always-elevated launch did not relaunch.");
        Require(RelaunchArguments(true, false, ["gui", "--view=processes"]) is ["--view=processes", Marker], "The relaunch lost the requested view.");
        Require(RelaunchArguments(false, false, ["gui"]) is null && RelaunchArguments(true, true, ["gui"]) is null, "A launch relaunched without the choice or while elevated.");
        Require(RelaunchArguments(true, false, ["gui", Marker]) is null, "A relaunch that came back without elevation relaunched again.");
        Require(RelaunchArguments(true, false, ["gui", "--smoke=x"]) is null, "A QA launch relaunched elevated.");
        Require(LaunchArguments.Parse(["gui", Marker]) == new LaunchRequest(false, null), "The relaunch marker changed the launch.");
    }
}
