using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Windows.Graphics;

namespace NksTaskMgr.WinUI;

internal sealed partial class UpdateWindow : Window
{
    private readonly Grid root = new() { Padding = new Thickness(22), RowSpacing = 14, Background = Display.Brush(0x171d21) };
    private readonly TextBlock status = Text(Loc.T("Načítání…")), result = Text(""), location = Text(""), recoveryDetail = Text("");
    private readonly TextBlock emptyTitle = Text(Loc.T("Ověřuji dostupnost aktualizací"), 17), emptyMessage = Text(Loc.T("Načítám přehled místních instalačních balíčků."));
    private readonly TextBlock manualUpdate = Text(Loc.T("Novou verzi nainstalujte ručně jejím instalátorem po zavření aplikace."));
    private readonly Border emptyState = new() { Padding = new Thickness(18), CornerRadius = new CornerRadius(8),
        Background = Display.Brush(0x1d252a), BorderBrush = Display.Brush(0x303b42), BorderThickness = new Thickness(1) };
    private readonly StackPanel recoveryPanel = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly ComboBox recoveryChoices = new() { HorizontalAlignment = HorizontalAlignment.Stretch, FontFamily = UiTypography.Font, FontSize = 13 };
    private readonly ListView packages = new() { MinHeight = 100, MaxHeight = 240, SelectionMode = ListViewSelectionMode.Single,
        FontFamily = UiTypography.Font, FontSize = 13, Visibility = Visibility.Collapsed };
    private readonly Button refresh = Command(Loc.T("Načíst balíčky")), add = Command(Loc.T("Přidat instalátor…")), cleanup = Command(Loc.T("Vyčistit cache…")), install = Command(Loc.T("Nainstalovat vybraný…")), rollback = Command(Loc.T("Vrátit předchozí verzi…")), repair = Command(Loc.T("Obnovit nedokončenou instalaci…")), cancel = Command(Loc.T("Zrušit dotaz")), close = Command(Loc.T("Zavřít"));
    private readonly UpdateWorkerClient client = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Action requestShutdown;
    private CancellationTokenSource? operation;
    private UpdateSession? prepared;
    private UpdateCleanupSession? preparedCleanup;
    private ContentDialog? confirmation;
    private UpdateInventory? inventory;
    private bool opened, closed, busy, handoffUncertain, cleanupUncertain, onlineBusy;
    private readonly TextBlock onlineStatus = Text(Loc.T("Hledám novou verzi na GitHubu…"));
    private readonly Button onlineAction = Command(Loc.T("Zkontrolovat znovu"));
    private readonly StackPanel localTools = new() { Orientation = Orientation.Horizontal, Spacing = 8 }, localActions = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private OnlineRelease? onlineRelease;
    // Set while the setup is being downloaded; the button of the check then cancels the download.
    private CancellationTokenSource? download;
    // The update helper serves per-user and portable copies only; a Program Files install updates through the downloaded setup.
    private static bool LocalPackages => UpdateWorkerClient.IsConfigured && OnlineUpdate.Kind != InstallKind.Machine;

    internal UpdateWindow(Action requestShutdown)
    {
        this.requestShutdown = requestShutdown;
        Title = Loc.T("Aktualizace · NKS Task Manager");
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "app.ico"));
        if (LocalPackages) AppWindow.ResizeDip(920, 760); else AppWindow.ResizeDip(640, 500);
        Appearance.Attach(this, root);
        foreach (var height in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto })
            root.RowDefinitions.Add(new RowDefinition { Height = height });
        var heading = new StackPanel { Spacing = 7 };
        heading.Children.Add(Text(Loc.T("Aktualizace a návrat k předchozí verzi"), 23));
        heading.Children.Add(Text(Loc.F("Aktuální sestavení: {0}", CurrentVersion())));
        if (!UpdateWorkerClient.IsConfigured) heading.Children.Add(Text(StatusText(UpdateStatus.TrustMissing) + " " + Loc.T("Balíčky se bez něj neověřují ani nespouštějí.")));
        else if (LocalPackages) heading.Children.Add(Text(Loc.T("Vyberte podepsaný instalátor. Ověřená instalace i přenosná kopie zachovají svůj režim. Nastavení mimo soubory aplikace se nepřepisuje.")));
        heading.Children.Add(location);
        var online = new StackPanel { Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
        online.Children.Add(Text(Loc.T("Nová verze na GitHubu"), 16)); online.Children.Add(onlineStatus); online.Children.Add(onlineAction);
        heading.Children.Add(online);
        root.Children.Add(heading);
        Grid.SetRow(status, 1); root.Children.Add(status);
        var tools = localTools;
        tools.Children.Add(refresh); tools.Children.Add(add); tools.Children.Add(cleanup); tools.Children.Add(cancel);
        Grid.SetRow(tools, 2); root.Children.Add(tools);
        Grid.SetRow(packages, 3); root.Children.Add(packages);
        var emptyContent = new StackPanel { Spacing = 10 };
        emptyTitle.Foreground = Display.Brush(0xe9eef0); emptyContent.Children.Add(emptyTitle); emptyContent.Children.Add(emptyMessage);
        manualUpdate.Visibility = Visibility.Collapsed; emptyContent.Children.Add(manualUpdate); emptyState.Child = emptyContent;
        Grid.SetRow(emptyState, 3); root.Children.Add(emptyState);
        var actions = localActions;
        actions.Children.Add(install); actions.Children.Add(rollback); Grid.SetRow(actions, 4); root.Children.Add(actions);
        root.SizeChanged += (_, args) => {
            tools.Orientation = actions.Orientation = args.NewSize.Width < 560 ? Orientation.Vertical : Orientation.Horizontal;
        };
        recoveryPanel.Children.Add(Text(Loc.T("Nedokončené instalace"), 16));
        recoveryPanel.Children.Add(recoveryChoices); recoveryPanel.Children.Add(recoveryDetail); recoveryPanel.Children.Add(repair);
        var outcomes = new StackPanel { Spacing = 12 }; outcomes.Children.Add(recoveryPanel); outcomes.Children.Add(result);
        Grid.SetRow(outcomes, 5); root.Children.Add(outcomes);
        close.HorizontalAlignment = HorizontalAlignment.Right; Grid.SetRow(close, 6); root.Children.Add(close);
        AutomationProperties.SetName(packages, Loc.T("Ověřené instalační balíčky v místní cache"));
        AutomationProperties.SetAutomationId(packages, "update-packages");
        AutomationProperties.SetAutomationId(add, "update-add-installer");
        AutomationProperties.SetAutomationId(install, "update-install-selected");
        AutomationProperties.SetAutomationId(rollback, "update-rollback");
        AutomationProperties.SetAutomationId(cleanup, "update-cleanup");
        AutomationProperties.SetAutomationId(emptyState, "update-empty-state");
        AutomationProperties.SetAutomationId(close, "update-close");
        ToolTipService.SetToolTip(cleanup, Loc.T("Nejdříve zobrazí náhled odstranitelné cache. Balíčky potřebné pro návrat a nejasné záznamy zůstanou zachované."));
        AutomationProperties.SetName(recoveryChoices, Loc.T("Nejasné výsledky instalace v této složce"));
        AutomationProperties.SetAutomationId(repair, "update-repair");
        refresh.Click += async (_, _) => await RunAsync(ReadInventoryAsync);
        add.Click += async (_, _) => await RunAsync(AddInstallerAsync);
        cleanup.Click += async (_, _) => await RunAsync(CleanupAsync);
        install.Click += async (_, _) => { if (SelectedPackage is { } package) await RunAsync(token => PrepareAsync(package.Sha256, token)); };
        rollback.Click += async (_, _) => await RunAsync(token => PrepareAsync(null, token));
        repair.Click += async (_, _) => {
            if (SelectedRecovery is { CanRepair: true } candidate)
                await RunAsync(token => PrepareAsync(null, token, candidate.CandidateId));
        };
        recoveryChoices.SelectionChanged += (_, _) => {
            recoveryDetail.Text = SelectedRecovery is { } candidate ? RecoveryReason(candidate) : "";
            RefreshButtons();
        };
        cancel.Click += (_, _) => operation?.Cancel();
        close.Click += (_, _) => Close();
        onlineAction.Click += async (_, _) => { if (download is not null) download.Cancel(); else await OnlineAsync(); };
        AutomationProperties.SetAutomationId(onlineAction, "update-online-action");
        AutomationProperties.SetAutomationId(onlineStatus, "update-online-status");
        packages.SelectionChanged += (_, _) => RefreshButtons();
        timer.Tick += (_, _) => RefreshButtons();
        Activated += async (_, _) => {
            if (opened) return;
            opened = true;
            location.Text = Loc.F("Složka aplikace: {0}", AppContext.BaseDirectory);
            _ = OnlineAsync();
            if (!LocalPackages) {
                localTools.Visibility = localActions.Visibility = Visibility.Collapsed;
                if (UpdateWorkerClient.IsConfigured) { emptyState.Visibility = Visibility.Collapsed; status.Visibility = Visibility.Collapsed; return; }
                ShowUnavailable(Loc.T("Toto sestavení používá ruční aktualizace."),
                    Loc.T("Aktualizace přímo z aplikace nejsou pro toto sestavení dostupné."), true);
                status.Text = Loc.T("Ruční aktualizace"); RefreshButtons(); return;
            }
            timer.Start(); await RunAsync(ReadInventoryAsync);
        };
        SystemDialogs.Guard(this);
        Closed += (_, _) => { closed = true; operation?.Cancel(); confirmation?.Hide(); timer.Stop(); client.Dispose(); };
        Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        RefreshButtons();
    }

    private UpdatePackage? SelectedPackage => (packages.SelectedItem as ListViewItem)?.Tag as UpdatePackage;
    private UpdateRecoveryCandidate? SelectedRecovery => (recoveryChoices.SelectedItem as ComboBoxItem)?.Tag as UpdateRecoveryCandidate;

    internal void ShowOwned(Window owner)
    {
        ObjectDisposedException.ThrowIf(closed, this);
        WindowOwnership.Set(this, owner); WindowOwnership.Restore(this); Activate();
    }

    private void ShowUnavailable(string title, string message, bool manual)
    {
        inventory = null; packages.ItemsSource = null; recoveryChoices.ItemsSource = null; recoveryPanel.Visibility = Visibility.Collapsed;
        emptyTitle.Text = title; emptyMessage.Text = message; emptyState.Visibility = Visibility.Visible; packages.Visibility = Visibility.Collapsed;
        manualUpdate.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
        location.Text = Loc.F("Složka aplikace: {0}", AppContext.BaseDirectory);
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (closed || busy || client.IsBusy || handoffUncertain || !LocalPackages) return;
        busy = true;
        using var cancellation = new CancellationTokenSource(); operation = cancellation;
        result.Text = ""; RefreshButtons();
        try { await action(cancellation.Token); }
        catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException or Win32Exception or UnauthorizedAccessException
            or CryptographicException or COMException or InvalidOperationException or NksTaskMgr.Native.NativeMonitorException) {
            if (prepared?.CommitSent == true) handoffUncertain = true;
            if (preparedCleanup?.CommitSent == true) cleanupUncertain = true;
            if (!closed) {
                ShowUnavailable(error is CryptographicException || error is UpdateException { Status: UpdateStatus.TrustMissing or UpdateStatus.Rejected }
                    ? Loc.T("Aktualizace přes aplikaci není dostupná.") : Loc.T("Přehled balíčků se nepodařilo načíst."),
                    handoffUncertain ? Loc.T("Výsledek předání není potvrzený. Neopakujte instalaci, dokud neověříte její stav.")
                        : cleanupUncertain ? Loc.T("Výsledek úklidu není potvrzený. Po skončení pomocníka načtěte přehled znovu.")
                        : error is OperationCanceledException ? Loc.T("Načítání bylo zrušené. Přehled můžete načíst znovu.")
                        : Loc.T("Operace nebyla dokončená. Podrobnosti jsou uvedené níže; načtení můžete zopakovat."), !handoffUncertain && !cleanupUncertain);
                status.Text = handoffUncertain ? Loc.T("Předání nemá potvrzený výsledek.")
                    : cleanupUncertain ? Loc.T("Úklid nemá potvrzený výsledek.")
                    : error is UpdateException nativeError ? StatusText(nativeError.Status)
                    : error is OperationCanceledException ? Loc.T("Operace byla zrušena.") : Loc.T("Operaci nelze dokončit.");
                result.Text = handoffUncertain
                    ? Loc.T("Aplikace zůstává otevřená. Neopakujte instalaci; po skončení pomocníka znovu otevřete přehled a ověřte jeho stav.")
                    : cleanupUncertain ? Loc.T("Část souborů už mohla být odstraněná. Po skončení pomocníka načtěte aktuální přehled; úklid se neopakuje automaticky.")
                    : error is OperationCanceledException ? "" : Bound(WorkerDetail(error.Message));
            }
        } finally {
            prepared = null; preparedCleanup = null; operation = null; busy = false;
            if (!closed) RefreshButtons();
        }
    }

    private async Task ReadInventoryAsync(CancellationToken token)
    {
        status.Text = Loc.T("Ověřuji místní balíčky…");
        var value = await client.ListAsync(token);
        if (closed) return;
        ShowInventory(value);
        status.Text = StatusText(value.Status) + "\n" + JournalText(value.JournalState);
        result.Text = value.Status == UpdateStatus.Ok ? Loc.T("Nová instalace začne až po kontrole plánu, vašem potvrzení a skutečném zavření této aplikace.") : Bound(value.Detail);
    }

    private async Task AddInstallerAsync(CancellationToken token)
    {
        var picker = new FileOpenPicker(AppWindow.Id); picker.FileTypeFilter.Add(".exe");
        var file = await picker.PickSingleFileAsync();
        if (file is null || closed || token.IsCancellationRequested) return;
        status.Text = Loc.T("Ověřuji a ukládám vybraný instalátor…");
        UpdateInventory value;
        // A rejected file (bad signature, foreign publisher, wrong role) leaves the verified inventory as it is.
        try { value = await client.CacheAsync(file.Path, token); }
        catch (Exception error) when (error is SignatureRejectedException or CryptographicException or InvalidDataException or Win32Exception or UpdateException { Status: UpdateStatus.Rejected }) {
            if (closed) return;
            status.Text = Loc.T("Instalátor nebyl přidán.");
            result.Text = Bound(error.Message);
            return;
        }
        if (closed) return;
        ShowInventory(value);
        status.Text = StatusText(value.Status) + "\n" + JournalText(value.JournalState);
        result.Text = value.Status == UpdateStatus.Ok ? Loc.T("Instalátor je uložený. Samotné přidání balíčku nic neinstaluje.") : Bound(value.Detail);
    }

    private void ShowInventory(UpdateInventory value)
    {
        inventory = value;
        cleanupUncertain = false;
        packages.ItemsSource = value.Packages.Select(package => new ListViewItem { Tag = package,
            Content = VersionLabel(package.Version) + " · " + Display.Megabytes(package.Bytes)
                + " · " + (package.Flags.HasFlag(UpdatePackageFlags.Current) ? Loc.T("současná verze") : package.Flags.HasFlag(UpdatePackageFlags.Previous) ? Loc.T("předchozí verze") : Loc.T("připravený balíček")) }).ToArray();
        bool empty = value.Packages.Length == 0;
        packages.Visibility = empty ? Visibility.Collapsed : Visibility.Visible; emptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        emptyTitle.Text = value.Status == UpdateStatus.Ok ? Loc.T("Žádné místní instalační balíčky") : Loc.T("Přehled balíčků není dostupný");
        emptyMessage.Text = value.Status == UpdateStatus.Ok
            ? Loc.T("Přidejte instalátor od nastaveného vydavatele. Nejdříve se ověří; samotné přidání nic neinstaluje.")
            : StatusText(value.Status);
        manualUpdate.Visibility = value.Status == UpdateStatus.Ok ? Visibility.Collapsed : Visibility.Visible;
        location.Text = (value.Mode switch { UpdateInstallMode.Installed => Loc.T("Registrovaná instalace"), UpdateInstallMode.Portable => Loc.T("Přenosná kopie"), _ => Loc.T("Režim složky není ověřený") })
            + (value.InstallDirectory.Length == 0 ? "" : " · " + DisplayPath(value.InstallDirectory));
        if (value.CompatibilityDetail.Length > 0) location.Text += "\n" + Bound(value.CompatibilityDetail);
        recoveryChoices.ItemsSource = value.RecoveryCandidates.Select(candidate => new ComboBoxItem { Tag = candidate,
            Content = VersionLabel(candidate.OriginalVersion) + " · " + (candidate.CanRepair ? Loc.T("lze připravit obnovu") : Loc.T("obnova zatím není ověřená")) }).ToArray();
        recoveryPanel.Visibility = value.RecoveryCandidates.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        recoveryDetail.Text = "";
        if (value.RecoveryCandidates.Length > 0) recoveryChoices.SelectedIndex = 0;
    }

    private async Task PrepareAsync(string? packageSha256, CancellationToken token, string? recoveryCandidateId = null)
    {
        status.Text = Loc.T("Připravuji ověřený plán…");
        UpdateSession session;
        // A missing prerequisite (for example the current version's installer) is a plan refusal, not a lost inventory.
        try { session = recoveryCandidateId is null ? await client.PrepareAsync(packageSha256, token) : await client.PrepareRecoveryAsync(recoveryCandidateId, token); }
        catch (UpdateException error) when (error.Status is UpdateStatus.NotFound or UpdateStatus.Rejected or UpdateStatus.Conflict) {
            if (closed) return;
            status.Text = Loc.T("Plán nebyl připraven.");
            result.Text = StatusText(error.Status);
            return;
        }
        using var preparedSession = session;
        prepared = session;
        if (closed || token.IsCancellationRequested) return;
        var plan = session.Plan;
        var content = new StackPanel { Spacing = 12, MinWidth = 320, MaxWidth = 620 };
        content.Children.Add(Text(Loc.F("Současná verze: {0}", VersionLabel(plan.CurrentVersion))));
        content.Children.Add(Text(Loc.F("Vybraná verze: {0}", VersionLabel(plan.SelectedVersion))));
        if (!plan.IsRecovery) content.Children.Add(Text(Loc.F("Uložený návrat po změně: {0}", VersionLabel(plan.PreviousVersion))));
        content.Children.Add(Text(Loc.F("Cílová instalace: {0}", DisplayPath(plan.InstallDirectory))));
        content.Children.Add(Text(plan.Mode == UpdateInstallMode.Portable
            ? Loc.T("Zůstane přenosná kopie. Nevytváří se registrace odinstalátoru ani zástupci aplikace.")
            : Loc.T("Zůstane instalace pro aktuálního uživatele.")));
        if (plan.IsRecovery) content.Children.Add(Text(Loc.T("Znovu se nainstaluje ověřená původní verze. Dřívější nejasný výsledek se považuje za vyřešený až po dokončení a ověření nové instalace.")));
        content.Children.Add(Text(Loc.T("Po potvrzení se tento program zavře a otevře se ověřený instalátor. Pomocník počká, až proces opravdu skončí. Pokud program zůstane otevřený, instalace se po 30 sekundách nespustí. Nastavení mimo instalační složku se nepřepisuje.")));
        var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = plan.IsRecovery ? Loc.T("Obnovit nedokončenou instalaci") : plan.Action == UpdateAction.Rollback ? Loc.T("Vrátit předchozí verzi") : Loc.T("Nainstalovat aktualizaci"),
            Content = content, PrimaryButtonText = Loc.T("Zavřít program a pokračovat"), CloseButtonText = Loc.T("Zrušit"), DefaultButton = ContentDialogButton.Close };
        Appearance.Dialog(dialog); confirmation = dialog;
        dialog.PrimaryButtonClick += (_, args) => { if (token.IsCancellationRequested || UpdateProtocol.NowMs >= session.CommitDeadlineMonotonicMs) args.Cancel = true; };
        RefreshButtons();
        ContentDialogResult choice;
        try { choice = await dialog.ShowAsync(); }
        finally { confirmation = null; }
        if (choice != ContentDialogResult.Primary || closed || token.IsCancellationRequested) { status.Text = Loc.T("Instalace nebyla předaná."); return; }
        var handoff = await session.CommitAsync(token);
        if (closed) return;
        if (handoff.Accepted) {
            handoffUncertain = true;
            status.Text = Loc.T("Instalátor čeká na uzavření aplikace…");
            result.Text = Loc.T("Předání je potvrzené. Případné odmítnutí zavření ponechá aplikaci otevřenou; pomocník potom ukončí čekání bez spuštění instalace.");
            RefreshButtons(); requestShutdown();
        } else {
            handoffUncertain = handoff.MayHaveCommitted;
            status.Text = StatusText(handoff.Status);
            result.Text = handoff.MayHaveCommitted ? Loc.T("Výsledek předání není známý. Instalaci neopakujte, dokud neověříte stav předchozího požadavku.") : Bound(handoff.Detail);
        }
    }

    private static bool CanInstallOnline => PublisherTrust.IsConfigured(PublisherPolicy.Update) && OnlineUpdate.Kind != InstallKind.Portable;

    /// <summary>Checks GitHub on first use; once a newer release is known the same button installs it or opens its page.</summary>
    private async Task OnlineAsync()
    {
        if (closed || onlineBusy) return;
        if (onlineRelease is { } known) {
            if (CanInstallOnline) await InstallOnlineAsync(known);
            else _ = Windows.System.Launcher.LaunchUriAsync(known.Page);
            return;
        }
        onlineBusy = true; onlineAction.IsEnabled = false; onlineStatus.Text = Loc.T("Hledám novou verzi na GitHubu…");
        try {
            var current = OnlineUpdate.CurrentVersion() ?? throw new InvalidDataException(Loc.T("Verzi této aplikace nelze zjistit."));
            var answer = await OnlineUpdate.CheckAsync(current, CancellationToken.None);
            var withdrawn = await DiscardWithdrawnAsync(answer);
            if (!closed) ShowChannel(answer, current, withdrawn);
        } catch (Exception error) when (error is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException
            or InvalidDataException or KeyNotFoundException or InvalidOperationException or IOException or UriFormatException) {
            onlineRelease = null;
            if (!closed) { onlineStatus.Text = Loc.F("Kontrola na GitHubu selhala: {0}", Bound(error.Message)); onlineAction.Content = Loc.T("Zkontrolovat znovu"); }
        } finally { onlineBusy = false; if (!closed) onlineAction.IsEnabled = true; }
    }

    private static Task<List<Version>> DiscardWithdrawnAsync(ChannelAnswer answer) =>
        answer.Offered is { } offered ? Task.Run(() => OnlineUpdate.DiscardWithdrawn(offered)) : Task.FromResult(new List<Version>());

    /// <summary>Shows what the channel offers and keeps a newer release for the action button.</summary>
    private void ShowChannel(ChannelAnswer answer, Version current, List<Version> withdrawn)
    {
        onlineRelease = answer.Newer;
        if (answer.Newer is not { } release) {
            onlineStatus.Text = OnlineUpdate.NothingNewerText(answer.Offered, current, withdrawn); onlineAction.Content = Loc.T("Zkontrolovat znovu");
        } else if (!CanInstallOnline) {
            onlineStatus.Text = Loc.F("K dispozici je verze {0}.", release.Version) + " " + (OnlineUpdate.Kind == InstallKind.Portable
                ? Loc.T("Přenosnou kopii nahraďte obsahem nového balíčku ZIP.") : Loc.T("Toto sestavení nemá ověřitelný podpis vydavatele, novou verzi nainstalujte ručně."));
            onlineAction.Content = Loc.T("Otevřít stránku vydání");
        } else {
            onlineStatus.Text = Loc.F("K dispozici je verze {0}. Instalátor se stáhne z GitHubu, ověří se jeho podpis NKS a nainstaluje se ve stejném režimu jako tato kopie.", release.Version);
            onlineAction.Content = Loc.F("Stáhnout a nainstalovat {0}", release.Version);
        }
    }

    private async Task InstallOnlineAsync(OnlineRelease release)
    {
        var kind = OnlineUpdate.Kind;
        var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = Loc.F("Nainstalovat verzi {0}", release.Version),
            Content = Text(kind == InstallKind.Machine
                ? Loc.T("Aplikace se zavře. Instalátor požádá o oprávnění správce, nainstaluje novou verzi pro všechny uživatele a aplikaci znovu spustí.")
                : Loc.T("Aplikace se zavře, instalátor nainstaluje novou verzi a aplikaci znovu spustí.")),
            PrimaryButtonText = Loc.T("Stáhnout a nainstalovat"), CloseButtonText = Loc.T("Zrušit"), DefaultButton = ContentDialogButton.Primary };
        Appearance.Dialog(dialog); confirmation = dialog;
        ContentDialogResult choice;
        try { choice = await dialog.ShowAsync(); } finally { confirmation = null; }
        if (choice != ContentDialogResult.Primary || closed) return;
        onlineBusy = true; onlineAction.IsEnabled = true;
        using var cancellation = new CancellationTokenSource();
        Closed += (_, _) => cancellation.Cancel();
        download = cancellation; onlineAction.Content = Loc.T("Zrušit stahování");
        try {
            var progress = new Progress<double>(value => { if (!closed) onlineStatus.Text = Loc.F("Stahuji instalátor… {0} %", (int)(value * 100)); });
            string setup = await OnlineUpdate.DownloadAsync(release, progress, cancellation.Token);
            if (closed) return;
            // A release withdrawn after it was found can still be downloaded, so the channel is asked again before its setup starts.
            var current = OnlineUpdate.CurrentVersion() ?? throw new InvalidDataException(Loc.T("Verzi této aplikace nelze zjistit."));
            var answer = await OnlineUpdate.CheckAsync(current, cancellation.Token);
            if (answer.Newer?.Version != release.Version) {
                var withdrawn = await DiscardWithdrawnAsync(answer);
                if (!closed) ShowChannel(answer, current, withdrawn);
                return;
            }
            if (closed) return;
            download = null; onlineAction.IsEnabled = false;
            onlineStatus.Text = Loc.T("Ověřuji podpis instalátoru…");
            if (!await Task.Run(() => OnlineUpdate.Start(setup, release.Version, kind))) {
                onlineStatus.Text = Loc.T("Spuštění instalátoru bylo odmítnuto. Aplikace zůstává otevřená."); onlineAction.Content = Loc.F("Stáhnout a nainstalovat {0}", release.Version); return;
            }
            onlineStatus.Text = Loc.T("Instalátor běží, aplikace se zavírá.");
            requestShutdown();
        } catch (Exception error) when (error is OperationCanceledException && cancellation.IsCancellationRequested) {
            if (!closed) { onlineStatus.Text = Loc.T("Stahování bylo zrušeno."); onlineAction.Content = Loc.F("Stáhnout a nainstalovat {0}", release.Version); }
        } catch (Exception error) when (error is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidDataException
            or IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException or CryptographicException
            or System.Text.Json.JsonException or KeyNotFoundException or UriFormatException) {
            if (!closed) { onlineStatus.Text = Loc.F("Aktualizaci nelze dokončit: {0}", Bound(error.Message)); onlineAction.Content = Loc.F("Stáhnout a nainstalovat {0}", release.Version); }
        } finally { download = null; onlineBusy = false; if (!closed) onlineAction.IsEnabled = true; }
    }

    private void RefreshButtons()
    {
        bool idle = !closed && !busy && !client.IsBusy && !handoffUncertain;
        bool trusted = idle && inventory?.Status is UpdateStatus.Ok or UpdateStatus.Conflict;
        bool ready = trusted && inventory!.StandardOperationsAllowed;
        bool hasInventory = inventory?.Status is UpdateStatus.Ok or UpdateStatus.Conflict;
        refresh.IsEnabled = idle && UpdateWorkerClient.IsConfigured; add.IsEnabled = trusted; cleanup.IsEnabled = trusted;
        refresh.Visibility = UpdateWorkerClient.IsConfigured ? Visibility.Visible : Visibility.Collapsed;
        add.Visibility = cleanup.Visibility = hasInventory ? Visibility.Visible : Visibility.Collapsed;
        install.Visibility = rollback.Visibility = hasInventory && inventory!.Packages.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        cancel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        install.IsEnabled = ready && SelectedPackage is { } package && !package.Flags.HasFlag(UpdatePackageFlags.Current);
        rollback.IsEnabled = ready && inventory!.Packages.Any(package => package.Flags.HasFlag(UpdatePackageFlags.Previous));
        recoveryChoices.IsEnabled = idle;
        repair.IsEnabled = trusted && SelectedRecovery is { CanRepair: true };
        cancel.IsEnabled = busy && prepared?.CommitSent != true && preparedCleanup?.CommitSent != true;
        if (confirmation is { } dialog && prepared is { } session)
            dialog.IsPrimaryButtonEnabled = !closed && operation?.IsCancellationRequested != true && UpdateProtocol.NowMs < session.CommitDeadlineMonotonicMs;
        if (confirmation is { } cleanupDialog && preparedCleanup is { } cleanupSession) {
            ulong now = UpdateProtocol.NowMs, deadline = cleanupSession.CommitDeadlineMonotonicMs;
            cleanupDialog.IsPrimaryButtonEnabled = !closed && operation?.IsCancellationRequested != true && now < deadline;
            if (cleanupDeadline is { } label) label.Text = now < deadline
                ? Loc.F("Náhled platí ještě {0} s.", (deadline - now + 999) / 1000)
                : Loc.T("Platnost náhledu vypršela. Zavřete dialog a připravte nový náhled.");
        }
    }

    private static string StatusText(UpdateStatus value) => value switch {
        UpdateStatus.Ok => Loc.T("Místní balíčky jsou ověřené."), UpdateStatus.TrustMissing => Loc.T("Toto sestavení nemá nastaveného důvěryhodného vydavatele aktualizací."),
        UpdateStatus.Rejected => Loc.T("Původ balíčku nebo instalace nebyl ověřen."), UpdateStatus.InvalidRequest => Loc.T("Požadavek neodpovídá připravenému plánu."),
        UpdateStatus.CacheFull => Loc.T("Cache dosáhla svého limitu."), UpdateStatus.Conflict => Loc.T("Předchozí operace nebo stav instalace brání pokračování."),
        UpdateStatus.NotFound => Loc.T("Chybí požadovaný ověřený balíček. Pro návrat je nutný také instalátor současné verze."),
        UpdateStatus.Io => Loc.T("Soubor nebo záznam aktualizace není dostupný."), UpdateStatus.GuiAlive => Loc.T("Program zůstal otevřený; instalace nebyla spuštěná."),
        UpdateStatus.InstallerFailed => Loc.T("Instalátor neskončil úspěšně."), UpdateStatus.VerificationFailed => Loc.T("Výsledek instalace nebyl ověřený."),
        UpdateStatus.Busy => Loc.T("Předchozí aktualizační požadavek ještě není uzavřený."), _ => Loc.T("Výsledek předchozí operace není známý.")
    };
    private static string JournalText(UpdateJournalState value) => value switch {
        UpdateJournalState.None => Loc.T("Zatím není zaznamenaná žádná aktualizace."), UpdateJournalState.Cached => Loc.T("Instalátor je připravený v cache."),
        UpdateJournalState.Planned => Loc.T("Existuje připravený plán."), UpdateJournalState.Committed or UpdateJournalState.WaitingGui => Loc.T("Pomocník čeká na uzavření programu."),
        UpdateJournalState.Installing => Loc.T("Instalace nemá potvrzený konečný výsledek."), UpdateJournalState.Verified => Loc.T("Poslední změna verze byla ověřená."),
        UpdateJournalState.Rejected => Loc.T("Předchozí požadavek byl odmítnutý."), UpdateJournalState.GuiAlive => Loc.T("Program zůstal otevřený a čekání skončilo."),
        UpdateJournalState.InstallerFailed => Loc.T("Poslední instalace selhala."), UpdateJournalState.VerificationFailed => Loc.T("Poslední výsledek nebyl ověřený."),
        _ => Loc.T("Předchozí stav vyžaduje ověření; instalace se neopakuje automaticky.")
    };
    private static string VersionLabel(string version) {
        if (string.IsNullOrWhiteSpace(version)) return Loc.T("Neověřená verze");
        int plus = version.IndexOf('+');
        return plus >= 0 && version.Length > plus + 8 ? version[..plus] + " · " + version.Substring(plus + 1, 7) : version;
    }
    private static string RecoveryReason(UpdateRecoveryCandidate candidate) => candidate.Safety switch {
        UpdateRecoverySafety.Ready => Loc.T("Lze připravit opravu z ověřeného původního instalátoru. Samotný výběr nic neinstaluje."),
        UpdateRecoverySafety.WorkerAlive => Loc.T("Původní aktualizační pomocník ještě běží. Obnova zatím není povolená."),
        UpdateRecoverySafety.InstallerAlive => Loc.T("Původní instalátor ještě běží. Vyčkejte na jeho ukončení."),
        UpdateRecoverySafety.LifetimeUnknown => Loc.T("Nelze ověřit, zda předchozí instalátor skončil. Soubory zůstávají zachované."),
        UpdateRecoverySafety.OriginalSetupMissing => Loc.T("Chybí ověřený instalátor původní verze. Přidejte jej do místních balíčků a obnovte přehled."),
        UpdateRecoverySafety.ScopeMismatch => Loc.T("Záznam není ověřený pro tuto složku aplikace."),
        UpdateRecoverySafety.Resolved => Loc.T("Tuto operaci už vyřešila jiná ověřená obnova."),
        UpdateRecoverySafety.LegacySameBoot => Loc.T("Starý záznam neobsahuje životnost instalátoru. V tomto spuštění Windows nelze prokázat jeho ukončení."),
        _ => Bound(candidate.Detail)
    };
    private static string CurrentVersion() {
        try { return VersionLabel(FileVersionInfo.GetVersionInfo(Environment.ProcessPath!).ProductVersion ?? Loc.T("Neznámá verze")); }
        catch (Exception error) when (error is IOException or Win32Exception) { return Loc.T("Neznámá verze"); }
    }
    /// <summary>Shows a volume GUID path (how the helper reports verified folders) under its drive letter when the volume has one.</summary>
    internal static string DisplayPath(string path)
    {
        int end = path.IndexOf("}\\", StringComparison.Ordinal);
        if (!path.StartsWith(@"\\?\Volume{", StringComparison.Ordinal) || end < 0) return path;
        var names = new char[1024];
        if (!GetVolumePathNames(path[..(end + 2)], names, (uint)names.Length, out _) || names[0] == '\0') return path;
        return new string(names, 0, Array.IndexOf(names, '\0')) + path[(end + 2)..];
    }
    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNamesForVolumeNameW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumePathNames(string volume, [Out] char[] names, uint length, out uint needed);
    /// <summary>The worker explains refusals in English; the ones an ordinary user can meet and act on are shown in the UI language.</summary>
    private static string WorkerDetail(string value) => value switch {
        "Application root is not owned by the current user" => Loc.T("Složku s aplikací nevlastní přihlášený uživatel, proto ji aktualizace přes aplikaci nesmí měnit. Použijte instalátor."),
        "Application root cannot be a volume root" => Loc.T("Aplikace leží přímo v kořeni disku; aktualizace přes aplikaci potřebuje vlastní složku."),
        "Updater requires an ordinary interactive user" => Loc.T("Aktualizace přes aplikaci funguje jen pro běžně přihlášeného uživatele."),
        _ => value
    };

    private static string Bound(string value) => value.Length <= 600 ? value : value[..(char.IsHighSurrogate(value[599]) ? 599 : 600)] + "…";
    private static TextBlock Text(string value, double size = 13) => new() { Text = value, FontSize = size, FontFamily = UiTypography.Font,
        Foreground = Display.Brush(0x95a4ad), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private static Button Command(string label) => new() { Content = label, FontSize = 12, FontFamily = UiTypography.Font, Height = 32, MinHeight = 0,
        Padding = new Thickness(12, 0, 12, 0), Background = Display.Brush(0x1d252a) };
}
