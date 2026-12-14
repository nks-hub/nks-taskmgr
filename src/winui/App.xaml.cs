using Microsoft.UI.Xaml;

namespace NksTaskMgr.WinUI;

public partial class App : Application
{
    internal static string? SmokePath { get; } = LaunchArguments.Value(LaunchArguments.Current, "--smoke=");
    internal static string? SortBenchmarkPath { get; } = LaunchArguments.Value(LaunchArguments.Current, "--bench-sort=");
    internal static string? EventsCheckPath { get; } = LaunchArguments.Value(LaunchArguments.Current, "--check-events=");
    internal static string? ActionsCheckPath { get; } = LaunchArguments.Value(LaunchArguments.Current, "--check-actions=");
    internal static string? DumpCheckPath { get; } = LaunchArguments.Value(LaunchArguments.Current, "--check-dump=");
    internal static string? ApplicationGroupsCheckPath { get; } = LaunchArguments.Value(LaunchArguments.Current, "--check-applications=");
    internal static string? ProcessDetailsCheckPath { get; } = LaunchArguments.Value(LaunchArguments.Current, "--check-details=");
    internal static string? LayoutCheckPath { get; } = LaunchArguments.Value(LaunchArguments.Current, "--check-layout=");
    /// <summary>The folder that gets a picture of every stop of the layout walk.</summary>
    internal static string? LayoutPictures { get; } = LaunchArguments.Value(LaunchArguments.Current, "--check-layout-pictures=");
    /// <summary>The first unhandled UI exception of a layout walk, which ends the run with an error instead of stopping it.</summary>
    internal static string? LayoutUnhandledError { get; private set; }
    internal static bool ProcessDetailsUnhandledError { get; private set; }
    internal static bool ApplicationGroupsUnhandledError { get; private set; }
    internal static void Trace(string stage) { if ((SmokePath ?? EventsCheckPath ?? ActionsCheckPath ?? DumpCheckPath ?? ApplicationGroupsCheckPath ?? ProcessDetailsCheckPath) is { } path) File.AppendAllText(path, stage + Environment.NewLine); }
    private Window? window;

    /// <summary>
    /// Appends an unhandled UI-thread exception to a local, size-bounded log; nothing is sent anywhere.
    /// Without it a release build without Sentry leaves only a minidump that lacks the managed exception.
    /// </summary>
    private static void RecordCrash(Exception error)
    {
        try {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NksTaskMgr");
            Directory.CreateDirectory(folder);
            using var guard = SettingsFile.Hold(folder);
            string path = Path.Combine(folder, "crash.log");
            var info = new FileInfo(path);
            if (info.Exists && info.Length > 256 * 1024) File.Move(path, path + ".1", true);
            SettingsFile.Append(path, $"{DateTimeOffset.Now:O} {System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(App).Assembly)?.InformationalVersion} {error}{Environment.NewLine}{Environment.NewLine}");
        } catch (Exception logError) when (logError is IOException or UnauthorizedAccessException) { }
    }

    public App()
    {
        SentryDiagnostics.Initialize();
        UnhandledException += (_, args) => {
            Trace(args.Exception.ToString());
            RecordCrash(args.Exception);
            if (ApplicationGroupsCheckPath is not null) {
                ApplicationGroupsUnhandledError = true;
                Environment.ExitCode = 1;
                args.Handled = true;
            }
            if (ProcessDetailsCheckPath is not null) {
                ProcessDetailsUnhandledError = true;
                Environment.ExitCode = 1;
                args.Handled = true;
            }
            if (LayoutCheckPath is not null) {
                LayoutUnhandledError ??= args.Exception.GetType().Name + ": " + args.Exception.Message;
                Environment.ExitCode = 1;
                args.Handled = true;
            }
            SentryDiagnostics.Capture(args.Exception, "Microsoft.UI.Xaml.UnhandledException", args.Handled);
        };
#if NKS_SENTRY
        try { InitializeComponent(); }
        catch (Exception error) {
            SentryDiagnostics.Capture(error, "Application.Startup", false);
            throw;
        }
#else
        InitializeComponent();
#endif
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
#if NKS_SENTRY
        try { LaunchApplication(); }
        catch (Exception error) {
            SentryDiagnostics.Capture(error, "Application.Launch", false);
            throw;
        }
#else
        LaunchApplication();
#endif
    }

    private void LaunchApplication()
    {
        var launch = LaunchArguments.Parse(LaunchArguments.Current);
        // A request to close the running copy ends here: it never elevates and never opens a window.
        if (launch.Quit) {
            bool closed;
            // Setup removes or replaces files on exit code 0. A request that failed before it could tell must not look
            // like a damaged installation, which is what any other code than 1 means to Setup.
            try { closed = SingleInstance.RequestQuit(); } catch (Exception) { closed = false; }
            Environment.Exit(closed ? 0 : 1);
        }
        bool shared = !launch.Independent;
        if (shared && ElevationPreference.TryRelaunch()) Environment.Exit(0);
        if (shared && !SingleInstance.TryBecomePrimary()) Environment.Exit(0);
        if (EventsCheckPath is { } path) {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            window = ProcessEventsWindow.BeginUiChecks(path); window.Activate(); return;
        }
        if (ActionsCheckPath is { } actionsPath) {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(actionsPath))!);
            window = new ProcessActionsUiChecks(actionsPath); window.Activate(); return;
        }
        if (DumpCheckPath is { } dumpPath) {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dumpPath))!);
            window = new ProcessDumpQaWindow(dumpPath); window.Activate(); return;
        }
        if (ApplicationGroupsCheckPath is { } applicationPath)
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(applicationPath))!);
        if (ProcessDetailsCheckPath is { } detailsPath)
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(detailsPath))!);
        if (LayoutCheckPath is { } layoutPath)
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(layoutPath))!);
        Trace("Constructing window");
        var main = new MainWindow();
        window = main;
        if (!main.StartHidden()) main.Activate();
        if (shared) {
            SingleInstance.Listen(main.DispatcherQueue, main.ActivateExisting);
            main.Closed += (_, _) => SingleInstance.Stop();
        }
        if (ApplicationGroupsCheckPath is not null) main.BeginApplicationGroupChecks();
        if (ProcessDetailsCheckPath is { } processDetailsPath) main.BeginProcessDetailsChecks(processDetailsPath, () => ProcessDetailsUnhandledError);
        if (LayoutCheckPath is { } layoutResult) main.BeginLayoutWalk(layoutResult);
    }
}
