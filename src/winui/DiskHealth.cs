using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>
/// The two switches for reading the health and temperature of disks. They are read from the session before the monitor
/// takes its first sample, so a reading the user switched off does not run even once at start. Nothing here touches XAML.
/// </summary>
internal static class DiskHealth
{
    internal const string ReadKey = "disk-health", UnverifiedKey = "disk-health-unverified";
    private static bool read, unverified;

    static DiskHealth()
    {
        var saved = SessionState.Read();
        read = ParseRead(saved.GetValueOrDefault(ReadKey));
        unverified = ParseUnverified(saved.GetValueOrDefault(UnverifiedKey));
    }

    /// <summary>Health and temperature are read at all. A change raises <see cref="Changed"/> on the calling thread, which must be the UI thread.</summary>
    internal static bool Read {
        get => read;
        set { if (read == value) return; read = value; Changed?.Invoke(); }
    }

    /// <summary>Disks on storage controller drivers outside the verified list are read as well.</summary>
    internal static bool Unverified {
        get => unverified;
        set { if (unverified == value) return; unverified = value; Changed?.Invoke(); }
    }

    internal static event Action? Changed;

    internal static string Title => Loc.T("Číst zdraví a teplotu disků");
    internal static string Description => Loc.T("SMART a teplota disků ve Výkonu. Uspané disky se kvůli tomu nebudí.");
    internal static string Tip => Loc.T("Pevné disky se čtou jen po aktivitě, disky přes USB vůbec. Když dotaz selže, čtení se samo vypne.");
    internal static string UnverifiedTitle => Loc.T("Číst zdraví disků i na neověřených řadičích");
    internal static string UnverifiedDescription => Loc.T("Dotazy půjdou i na řadiče s jiným ovladačem než stornvme, storahci a atapi.");
    internal static string UnverifiedTip => Loc.T("Některé ovladače řadičů na dotaz na zdraví disku reagují zamrznutím nebo pádem systému. Disky přes USB se nečtou ani tak.");
    internal static string FailureNote => Loc.T("Čtení se vypnulo po selhání dotazu na disk. Zapnutím ho obnovíte.");

    /// <summary>Only "0" switches the reading off, so a session saved before the setting existed keeps it on.</summary>
    internal static bool ParseRead(string? text) => text != "0";
    /// <summary>Only "1" allows unverified controllers.</summary>
    internal static bool ParseUnverified(string? text) => text == "1";
    internal static string Text(bool value) => value ? "1" : "0";

    internal static void Save(Dictionary<string, string> values)
    {
        values[ReadKey] = Text(read); values[UnverifiedKey] = Text(unverified);
    }

    /// <summary>A recorded failure keeps the reading off, whatever the setting says.</summary>
    internal static bool Failed(ResourceFlags flags) => (flags & ResourceFlags.DiskHealthFailed) != 0;

    /// <summary>
    /// True when a sample collected with the reading on reports a recorded failure: the setting then goes off. Turning it
    /// back on is what clears the failure, so a sample collected with the reading off decides nothing.
    /// </summary>
    internal static bool SwitchesOff(bool read, ResourceFlags flags) =>
        read && Failed(flags) && (flags & ResourceFlags.DiskHealthRequested) != 0;

    /// <summary>The sentence under the main switch: the reason the reading went off while a failure is recorded.</summary>
    internal static string Note(ResourceFlags flags) => Failed(flags) ? FailureNote : Description;

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(ParseRead(null) && ParseRead("") && ParseRead("1") && ParseRead("x") && !ParseRead("0"), "Disk health reading is not on unless the session switches it off.");
        Require(!ParseUnverified(null) && !ParseUnverified("") && !ParseUnverified("0") && !ParseUnverified("x") && ParseUnverified("1"),
            "Unverified controllers are not off unless the session switches them on.");
        var values = new Dictionary<string, string>();
        Save(values);
        Require(values.Count == 2 && ParseRead(values[ReadKey]) == Read && ParseUnverified(values[UnverifiedKey]) == Unverified, "The disk health switches do not survive the session.");

        const ResourceFlags requested = ResourceFlags.DiskHealthRequested, failed = ResourceFlags.DiskHealthFailed;
        Require(SwitchesOff(true, requested | failed) && !SwitchesOff(true, failed) && !SwitchesOff(true, requested) && !SwitchesOff(true, 0)
            && !SwitchesOff(false, requested | failed), "The reading is not switched off exactly by a failure seen with the reading on.");
        Require(Note(failed) == FailureNote && Note(requested | failed) == FailureNote && Note(requested) == Description && Note(0) == Description
            && FailureNote != Description, "The settings row does not say why the reading went off.");

        var awake = new Dictionary<string, string> { ["Verze ovladače"] = "1.0" };
        var asleep = new Dictionary<string, string>(awake) { [GpuPower.Fact] = GpuPower.Asleep };
        var other = new Dictionary<string, string>(awake) { [GpuPower.Fact] = "D0" };
        Require(GpuPower.Text(awake) is null && GpuPower.Text(other) is null && GpuPower.Text(asleep) == Loc.Native(GpuPower.Asleep),
            "A sleeping adapter does not show its state in place of the temperature.");
        // Texts the collector composes; each has to be in the table of every language, because the UI looks them up whole.
        string[] native = ["Uspaný", "Uspaná", "Stav napájení nezjištěn", "Čeká na aktivitu disku", "Nepodporováno přes USB", "Nepodporováno na tomto řadiči",
            "Vypnuto v nastavení", "Čtení vypnuto po selhání na tomto disku", "Čtení vypnuto po selhání na jiném disku", "Nastavení → Číst zdraví a teplotu disků",
            "30 s při aktivitě disku", "Aktivitu disku nelze změřit", "Ovladač řadiče", "Stáří údajů SMART", "Obnovení čtení", "Parametry disku", GpuPower.Fact];
        foreach (string language in Loc.Languages.Where(language => language != "cs")) {
            var table = Loc.Load(language).Table;
            Require(native.All(table.ContainsKey), language + " lacks a disk health text of the collector: " + native.FirstOrDefault(text => !table.ContainsKey(text)));
        }
    }
}

public sealed partial class MainWindow
{
    private bool diskHealthClosed, diskHealthFailureShown;
    private long diskHealthSample;

    /// <summary>Adds the two rows and keeps the monitor in step with the switches, whoever changes them.</summary>
    private void RegisterDiskHealthSettings()
    {
        settings.Add(new ToggleSetting(DiskHealth.ReadKey, SettingSection.Devices, DiskHealth.Title, DiskHealth.Description,
            () => DiskHealth.Read, on => DiskHealth.Read = on, true) { Tip = DiskHealth.Tip });
        settings.Add(new ToggleSetting(DiskHealth.UnverifiedKey, SettingSection.Devices, DiskHealth.UnverifiedTitle, DiskHealth.UnverifiedDescription,
            () => DiskHealth.Unverified, on => DiskHealth.Unverified = on) { Tip = DiskHealth.UnverifiedTip });
        DiskHealth.Changed += ApplyDiskHealth;
        Closed += (_, _) => { diskHealthClosed = true; DiskHealth.Changed -= ApplyDiskHealth; };
    }

    private void ApplyDiskHealth()
    {
        if (!diskHealthClosed) model.SetDiskHealth(DiskHealth.Read, DiskHealth.Unverified);
    }

    /// <summary>
    /// Looks at each new resource sample once: a failure the collector recorded switches the setting off and is named
    /// under it, and the sentence returns once the failure is cleared.
    /// </summary>
    private void FollowDiskHealth()
    {
        if (model.ResourceTime == diskHealthSample) return;
        diskHealthSample = model.ResourceTime;
        var flags = model.ResourceFlags;
        if (DiskHealth.SwitchesOff(DiskHealth.Read, flags)) {
            DiskHealth.Read = false;
            RefreshSettings(); Note(DiskHealth.FailureNote);
        }
        bool failed = DiskHealth.Failed(flags);
        if (failed == diskHealthFailureShown) return;
        diskHealthFailureShown = failed;
        SetSettingNote(DiskHealth.ReadKey, DiskHealth.Note(flags));
    }
}

/// <summary>What the GPU page shows for the temperature of an adapter that is powered down and therefore not asked.</summary>
internal static class GpuPower
{
    /// <summary>Name and value of the fact the collector adds to a sleeping adapter.</summary>
    internal const string Fact = "Stav napájení", Asleep = "Uspaná";

    /// <summary>The text to show in place of the temperature, or null while the adapter is powered up.</summary>
    internal static string? Text(IReadOnlyDictionary<string, string> facts) =>
        facts.TryGetValue(Fact, out string? state) && state == Asleep ? Loc.Native(state) : null;
}
