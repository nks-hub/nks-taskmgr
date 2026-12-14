namespace NksTaskMgr.WinUI;

public sealed partial class MainWindow
{
    private static readonly SettingSection ReportSection = new("report", Loc.T("Hlášení chyb"));
    private bool reportBusy;

    private void RegisterReportSettings()
    {
        settings.Add(new ButtonSetting("copy-report", ReportSection, Loc.T("Zkopírovat hlášení"),
            Loc.T("Verze, sestavení Windows, jazyk a poslední chyby bez cest, účtů a příkazových řádků."), Loc.T("Zkopírovat"), () => _ = CopyReportAsync()) {
            Tip = Loc.T("Chyby se zapisují do souboru crash.log ve složce NksTaskMgr v místních datech uživatele. Nic se neodesílá.")
        });
    }

    private async Task CopyReportAsync()
    {
        if (reportBusy) return;
        reportBusy = true;
        try {
            string report = await Task.Run(() => {
                var facts = SystemFacts.Read();
                string product = facts.GetValueOrDefault("Windows") ?? "Windows", release = facts.GetValueOrDefault("Verze") is { } shown ? " " + shown : "";
                string build = facts.GetValueOrDefault("Sestavení") ?? Environment.OSVersion.Version.Build.ToString(System.Globalization.CultureInfo.InvariantCulture);
                string? version = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(App).Assembly)?.InformationalVersion;
                return CrashLog.Report(version, $"{product}{release} build {build}", Loc.Language, CrashLog.ReadEntries(CrashLog.DefaultFolder(), 5), CrashLog.Names.Current());
            });
            CopyText(report);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
            Note(Loc.T("Hlášení se nepodařilo sestavit."));
        } finally { reportBusy = false; }
    }
}
