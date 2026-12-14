using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace NksTaskMgr.WinUI;

internal enum AutostartState { Off, On, OtherPath }

/// <summary>
/// Start after sign-in through the Run key of the signed-in user. The registry is the only record of the setting: a value
/// removed by the user, by a cleanup tool or by the uninstaller simply reads as off, and so does a value that Windows
/// Settings, Task Manager or the Startup apps page disabled. The value is written only when the user switches the
/// setting, never during start, because Windows is still working through the key then.
/// </summary>
internal static unsafe partial class Autostart
{
    internal const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string ValueName = "NksTaskMgr";
    /// <summary>Where Windows keeps, under the name of a Run value, the mark that disables it without deleting it.</summary>
    internal const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    // Windows documents 260 characters as the longest command line of a Run value.
    internal const int MaximumCommand = 260;
    private const int UserName = 5, DomainName = 7;
    private const uint CurrentSession = uint.MaxValue;

    /// <summary>The command line of the Run value: the quoted executable and the hidden start.</summary>
    internal static string Command(string path) => "\"" + path + "\" " + LaunchArguments.HiddenSwitch;

    internal static bool Fits(string path) => Command(path).Length <= MaximumCommand;

    /// <summary>The executable a command line starts: its quoted first part, or the text up to the first space.</summary>
    internal static string Executable(string command)
    {
        string text = command.Trim();
        if (text.StartsWith('"')) {
            int end = text.IndexOf('"', 1);
            return end < 0 ? text[1..] : text[1..end];
        }
        int space = text.IndexOf(' ');
        return space < 0 ? text : text[..space];
    }

    /// <summary>What a Run value means for the executable at <paramref name="path"/>; a value for another file is still a start after sign-in.</summary>
    internal static AutostartState State(string? command, string path) => string.IsNullOrWhiteSpace(command) ? AutostartState.Off
        : string.Equals(Executable(command), path, StringComparison.OrdinalIgnoreCase) ? AutostartState.On : AutostartState.OtherPath;

    /// <summary>True when the mark Windows keeps beside a Run value disables it: the lowest bit of its first byte.</summary>
    internal static bool Disabled(object? mark) => mark is byte[] { Length: > 0 } bytes && (bytes[0] & 1) != 0;

    /// <summary>
    /// Reads the state from <paramref name="subKey"/> of <paramref name="root"/>. A value Windows will not start, because
    /// <paramref name="approvedKey"/> marks it disabled, is off whatever it names; a key that cannot be read counts as off.
    /// </summary>
    internal static AutostartState Read(RegistryKey root, string subKey, string approvedKey, string path)
    {
        try {
            using var approved = root.OpenSubKey(approvedKey);
            if (Disabled(approved?.GetValue(ValueName))) return AutostartState.Off;
            using var key = root.OpenSubKey(subKey);
            return State(key?.GetValue(ValueName) as string, path);
        } catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return AutostartState.Off; }
    }

    /// <summary>
    /// Writes the value for <paramref name="path"/>, replacing one that names another file, or removes it. Either way the
    /// mark in <paramref name="approvedKey"/> goes: switched on, the value has to start; switched off, nothing is left to
    /// mark. Returns false when the registry refused or the command line is longer than Windows accepts.
    /// </summary>
    internal static bool Write(RegistryKey root, string subKey, string approvedKey, string path, bool enabled)
    {
        try {
            if (enabled) {
                if (!Fits(path)) return false;
                using var key = root.CreateSubKey(subKey, true);
                key.SetValue(ValueName, Command(path), RegistryValueKind.String);
            } else {
                using var key = root.OpenSubKey(subKey, true);
                key?.DeleteValue(ValueName, false);
            }
            using var approved = root.OpenSubKey(approvedKey, true);
            approved?.DeleteValue(ValueName, false);
            return true;
        } catch (Exception error) when (error is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return false; }
    }

    /// <summary>
    /// True when the process runs under the account that is signed in to its session. Started with another account's
    /// credentials, as a standard user does at a UAC prompt, it sees that account's registry, and a value written there
    /// would start nothing for the signed-in user.
    /// </summary>
    internal static bool OwnAccount { get; } = SameAccount(SessionAccount(), Environment.UserName, Environment.UserDomainName);

    /// <summary>Compares the session's account with the process account; an unknown session account does not block the setting.</summary>
    internal static bool SameAccount((string User, string Domain)? session, string user, string domain)
    {
        if (session is not { } signedIn || signedIn.User.Length == 0) return true;
        return string.Equals(signedIn.User, user, StringComparison.OrdinalIgnoreCase)
            && (signedIn.Domain.Length == 0 || string.Equals(signedIn.Domain, domain, StringComparison.OrdinalIgnoreCase));
    }

    private static (string User, string Domain)? SessionAccount()
    {
        return Query(UserName) is { } user && Query(DomainName) is { } domain ? (user, domain) : null;

        static string? Query(int information)
        {
            if (!WTSQuerySessionInformation(0, CurrentSession, information, out nint buffer, out _)) return null;
            try { return Marshal.PtrToStringUni(buffer); }
            finally { WTSFreeMemory(buffer); }
        }
    }

    /// <summary>Splits a command line the way Windows does for the started program.</summary>
    private static string[] Arguments(string command)
    {
        nint* list = CommandLineToArgv(command, out int count);
        if (list is null) return [];
        try {
            var arguments = new string[count];
            for (int i = 0; i < count; ++i) arguments[i] = Marshal.PtrToStringUni(list[i]) ?? "";
            return arguments;
        } finally { LocalFree((nint)list); }
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        const string plain = @"D:\Tools\Monitor\app.exe", spaced = @"D:\Program Files\Task Monitor (x64)\app.exe";
        Require(Command(plain) == "\"" + plain + "\" --hidden" && Command(spaced) == "\"" + spaced + "\" --hidden", "The Run command line is not the quoted path and the hidden start.");
        foreach (string path in new[] { plain, spaced, @"D:\A&B, C\app (1).exe", @"\\server\share\one two\app.exe" }) {
            Require(Arguments(Command(path)) is [var image, LaunchArguments.HiddenSwitch] && image == path && LaunchArguments.Parse(Arguments(Command(path))).Hidden
                && Executable(Command(path)) == path, "Windows does not split the Run command line into the path and the hidden start: " + path);
        }
        Require(Executable(plain + " --hidden") == plain && Executable("  \"" + spaced + "\"  ") == spaced && Executable("\"" + plain) == plain && Executable("") == ""
            && Executable(spaced) == @"D:\Program", "The executable of a Run command line was not found.");
        Require(State(null, plain) == AutostartState.Off && State("", plain) == AutostartState.Off && State("  ", plain) == AutostartState.Off
            && State(Command(plain), plain) == AutostartState.On && State(Command(plain.ToUpperInvariant()), plain) == AutostartState.On
            && State("\"" + plain + "\"", plain) == AutostartState.On && State(plain + " --view=services", plain) == AutostartState.On
            && State(Command(spaced), plain) == AutostartState.OtherPath && State("other.exe", plain) == AutostartState.OtherPath,
            "A Run value was not read as off, on or on for another file.");
        Require(Fits(new string('a', MaximumCommand - 11)) && !Fits(new string('a', MaximumCommand - 10)) && Command(new string('a', MaximumCommand - 11)).Length == MaximumCommand,
            "The longest Run command line Windows accepts is not the limit.");
        Require(SameAccount(("testing", "PC"), "TESTING", "pc") && !SameAccount(("testing", "PC"), "administrator", "PC") && !SameAccount(("testing", "PC"), "testing", "DOMAIN")
            && SameAccount(null, "administrator", "PC") && SameAccount(("", ""), "administrator", "PC") && SameAccount(("testing", ""), "Testing", "PC")
            && !SameAccount(("testing", ""), "administrator", "PC"), "The signed-in account was not compared with the account of the process.");
        Require(!Disabled(null) && !Disabled("3") && !Disabled(Array.Empty<byte>()) && !Disabled(new byte[] { 2, 0, 0, 0 }) && !Disabled(new byte[] { 6 })
            && Disabled(new byte[] { 3, 0, 0, 0 }) && Disabled(new byte[] { 7 }), "The mark that disables a Run value was not told from one that enables it.");

        // The registry part runs under a key of its own, never under the Run key.
        string subKey = @"Software\NksTaskMgr.Check." + Guid.NewGuid().ToString("N");
        string approval = subKey + @"\Approved";
        var user = Registry.CurrentUser;
        try {
            Require(Read(user, subKey, approval, plain) == AutostartState.Off && Write(user, subKey, approval, plain, false) && user.OpenSubKey(subKey) is null,
                "A missing key read as on, or switching off created it.");
            Require(Write(user, subKey, approval, spaced, true) && Read(user, subKey, approval, spaced) == AutostartState.On && Read(user, subKey, approval, plain) == AutostartState.OtherPath,
                "The written Run value was not read back for its own and for another path.");
            using (var key = user.OpenSubKey(subKey, true) ?? throw new InvalidOperationException("The key of the check cannot be opened.")) {
                Require(key.GetValue(ValueName) as string == Command(spaced) && key.GetValueKind(ValueName) == RegistryValueKind.String && key.ValueCount == 1,
                    "The Run value is not one string with the command line.");
                key.SetValue("Other", "\"" + plain + "\"", RegistryValueKind.String);
            }
            Require(Write(user, subKey, approval, plain, true) && Read(user, subKey, approval, plain) == AutostartState.On && Read(user, subKey, approval, spaced) == AutostartState.OtherPath,
                "A value that named another path was not replaced.");
            Require(!Write(user, subKey, approval, new string('a', MaximumCommand), true) && Read(user, subKey, approval, plain) == AutostartState.On, "A command line that is too long replaced the working value.");
            Require(Write(user, subKey, approval, plain, false) && Read(user, subKey, approval, plain) == AutostartState.Off && Write(user, subKey, approval, plain, false), "The Run value was not removed, or removing it twice failed.");
            using (var key = user.OpenSubKey(subKey))
                Require(key is not null && key.ValueCount == 1 && key.GetValue("Other") as string == "\"" + plain + "\"", "Switching the start after sign-in touched another value of the key.");
            // Windows disables a Run value by a mark of twelve bytes whose first byte is odd.
            Require(Write(user, subKey, approval, plain, true) && user.OpenSubKey(approval) is null, "Switching on created the key of the disabling marks.");
            using (var marks = user.CreateSubKey(approval, true)) {
                marks.SetValue(ValueName, new byte[] { 3, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8 }, RegistryValueKind.Binary);
                marks.SetValue("Other", new byte[] { 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
            }
            Require(Read(user, subKey, approval, plain) == AutostartState.Off && Read(user, subKey, approval, spaced) == AutostartState.Off,
                "A value Windows will not start was read as a start after sign-in.");
            Require(Write(user, subKey, approval, plain, true) && Read(user, subKey, approval, plain) == AutostartState.On, "Switching on did not clear the mark that disables the value.");
            using (var marks = user.CreateSubKey(approval, true)) {
                Require(marks.GetValue(ValueName) is null && marks.GetValue("Other") is byte[], "Clearing the mark of this value touched the mark of another one, or left its own.");
                marks.SetValue(ValueName, new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RegistryValueKind.Binary);
            }
            Require(Read(user, subKey, approval, plain) == AutostartState.On, "A mark that enables the value was read as disabling it.");
            using (var marks = user.CreateSubKey(approval, true)) marks.SetValue(ValueName, new byte[] { 7 }, RegistryValueKind.Binary);
            Require(Write(user, subKey, approval, plain, false) && Read(user, subKey, approval, plain) == AutostartState.Off, "Switching off left the value in place.");
            using (var marks = user.OpenSubKey(approval))
                Require(marks is not null && marks.GetValue(ValueName) is null, "Switching off left the mark of the removed value.");
        } finally { user.DeleteSubKeyTree(subKey, false); }
        Require(user.OpenSubKey(subKey) is null, "The check left its registry key behind.");
    }

    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQuerySessionInformation(nint server, uint session, int information, out nint buffer, out uint bytes);
    [LibraryImport("wtsapi32.dll")]
    private static partial void WTSFreeMemory(nint memory);
    [LibraryImport("shell32.dll", EntryPoint = "CommandLineToArgvW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint* CommandLineToArgv(string command, out int count);
    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);
}

public sealed partial class MainWindow
{
    private AutostartState autostart;

    private static string AutostartSentence => Loc.T("Po přihlášení k Windows se spustí skrytě, jen s ikonou u hodin.");

    private void RegisterAutostartSetting() => settings.Add(new ToggleSetting("autostart", SettingSection.Window, Loc.T("Spustit po přihlášení"), AutostartSentence,
        () => autostart != AutostartState.Off, on => SetAutostart(on)) {
        AutomationId = "setting-autostart", Available = () => AutostartAvailable, Opened = () => ReadAutostart()
    });

    // A QA or diagnostic launch leaves the Run key alone, as it leaves the session file.
    private static bool AutostartAvailable => Autostart.OwnAccount && SessionState.Enabled;

    /// <summary>Reads the Run value when the settings open, so the page shows what Windows will do at the next sign-in.</summary>
    private void ReadAutostart()
    {
        if (!SessionState.Enabled) return;
        if (!Autostart.OwnAccount) {
            autostart = AutostartState.Off;
            SetSettingNote("autostart", Loc.T("Program běží pod jiným účtem než přihlášený uživatel, jeho spouštění tak nastavit nelze."));
        } else {
            autostart = Environment.ProcessPath is { } path ? Autostart.Read(Registry.CurrentUser, Autostart.RunKey, Autostart.ApprovedKey, path) : AutostartState.Off;
            SetSettingNote("autostart", autostart == AutostartState.OtherPath
                ? Loc.T("Po přihlášení se spouští jiná kopie programu; vypnutím a zapnutím ji nahradíte touto.") : AutostartSentence);
        }
        RefreshSettings();
    }

    private void SetAutostart(bool on)
    {
        if (!AutostartAvailable || Environment.ProcessPath is not { } path) return;
        if (on && !Autostart.Fits(path)) Note(Loc.T("Cesta k programu je pro spuštění po přihlášení příliš dlouhá."));
        else if (!Autostart.Write(Registry.CurrentUser, Autostart.RunKey, Autostart.ApprovedKey, path, on)) Note(Loc.T("Spuštění po přihlášení se nepodařilo zapsat do registru."));
        ReadAutostart();
    }
}
