using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace NksTaskMgr.WinUI;

/// <summary>What a key pressed while the shortcut is being captured does.</summary>
internal enum HotkeyCapture { Wait, Cancel, CancelAndPass, Clear, Accept, NeedsModifier, Unusable }

/// <summary>A key and the modifiers held with it, in the form RegisterHotKey takes them.</summary>
internal readonly record struct KeyCombination(uint Modifiers, uint Key)
{
    // MOD_ALT, MOD_CONTROL and MOD_SHIFT. The Windows key is not offered: Windows reserves its combinations for itself.
    internal const uint Alt = 0x1, Control = 0x2, Shift = 0x4;
    private const uint Backspace = 0x08, Tab = 0x09, Escape = 0x1B, F4 = 0x73;

    private static readonly (uint Key, string Name)[] Named = [
        (0x0D, "Enter"), (0x13, "Pause"), (0x20, "Space"), (0x21, "PageUp"), (0x22, "PageDown"), (0x23, "End"), (0x24, "Home"),
        (0x25, "Left"), (0x26, "Up"), (0x27, "Right"), (0x28, "Down"), (0x2D, "Insert"), (0x2E, "Delete"),
        (0x6A, "NumMultiply"), (0x6B, "NumAdd"), (0x6D, "NumSubtract"), (0x6E, "NumDecimal"), (0x6F, "NumDivide"),
        (0xBA, "Oem1"), (0xBB, "OemPlus"), (0xBC, "OemComma"), (0xBD, "OemMinus"), (0xBE, "OemPeriod"), (0xBF, "Oem2"), (0xC0, "Oem3"),
        (0xDB, "Oem4"), (0xDC, "Oem5"), (0xDD, "Oem6"), (0xDE, "Oem7"), (0xE2, "Oem102")];

    internal bool IsNone => Key == 0;

    /// <summary>
    /// True for a combination that may become the global shortcut: a key with a name and Ctrl or Alt. Shift alone would
    /// take a character away from every other program, and Alt+F4 is how windows are closed.
    /// </summary>
    internal bool Valid => KeyName(Key) is not null && (Modifiers & (Alt | Control)) != 0 && (Modifiers & ~(Alt | Control | Shift)) == 0 && !ClosesWindows;

    private bool ClosesWindows => Key == F4 && (Modifiers & (Alt | Control)) == Alt;

    /// <summary>The name a virtual-key code is stored under, or null for a key that cannot be part of the shortcut.</summary>
    internal static string? KeyName(uint key)
    {
        if (key is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A) return ((char)key).ToString();
        if (key is >= 0x70 and <= 0x87) return "F" + (key - 0x6F);
        if (key is >= 0x60 and <= 0x69) return "Num" + (key - 0x60);
        foreach (var (code, name) in Named) if (code == key) return name;
        return null;
    }

    private static uint? KeyFromName(string name)
    {
        for (uint key = 0x08; key <= 0xE2; ++key)
            if (string.Equals(KeyName(key), name, StringComparison.OrdinalIgnoreCase)) return key;
        return null;
    }

    /// <summary>The stored form, such as Ctrl+Alt+T, and empty for no shortcut; <see cref="Parse"/> reads it back.</summary>
    internal string Text => Format("Ctrl", "Alt", "Shift", KeyName(Key) ?? "");

    internal string Format(string control, string alt, string shift, string key) => IsNone ? ""
        : ((Modifiers & Control) != 0 ? control + "+" : "") + ((Modifiers & Alt) != 0 ? alt + "+" : "") + ((Modifiers & Shift) != 0 ? shift + "+" : "") + key;

    /// <summary>Reads the stored form: no shortcut for empty text and null for anything that is not a valid combination.</summary>
    internal static KeyCombination? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return default(KeyCombination);
        string[] parts = text.Split('+');
        uint modifiers = 0;
        for (int i = 0; i < parts.Length - 1; ++i) {
            uint modifier = parts[i].ToUpperInvariant() switch { "CTRL" => Control, "ALT" => Alt, "SHIFT" => Shift, _ => 0 };
            if (modifier == 0 || (modifiers & modifier) != 0) return null;
            modifiers |= modifier;
        }
        if (KeyFromName(parts[^1]) is not { } key) return null;
        var combination = new KeyCombination(modifiers, key);
        return combination.Valid ? combination : null;
    }

    /// <summary>
    /// Decides what a pressed key does while the shortcut is being captured. <paramref name="modifiers"/> are the
    /// modifiers held and <paramref name="windowsKey"/> tells that a Windows key is held as well.
    /// </summary>
    internal static HotkeyCapture Capture(uint key, uint modifiers, bool windowsKey, out KeyCombination combination)
    {
        combination = default;
        // A modifier on its own waits for the key that follows.
        if (key is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or >= 0xA0 and <= 0xA5) return HotkeyCapture.Wait;
        if (key == Escape) return HotkeyCapture.Cancel;
        var wanted = new KeyCombination(modifiers, key);
        // Tab moves the focus and Alt+F4 closes the window, as they do everywhere else.
        if (key == Tab || wanted.ClosesWindows) return HotkeyCapture.CancelAndPass;
        if (key == Backspace && modifiers == 0 && !windowsKey) return HotkeyCapture.Clear;
        if (windowsKey || KeyName(key) is null) return HotkeyCapture.Unusable;
        if (!wanted.Valid) return HotkeyCapture.NeedsModifier;
        combination = wanted;
        return HotkeyCapture.Accept;
    }
}

internal enum HotkeyResult { Done, Taken, Failed }

/// <summary>
/// The system-wide shortcut of the main window. WM_HOTKEY arrives through a subclass of that window, the way the
/// notification area icon gets its messages, so the shortcut needs no window of its own.
/// </summary>
internal static unsafe partial class GlobalHotkey
{
    private const uint HotKeyMessage = 0x0312, NoRepeat = 0x4000, VirtualKeyToCharacter = 2;
    private const int AlreadyRegistered = 1409;
    private const nuint SubclassId = 0x4E4B484B;
    // Two identifiers from the application range: a new combination is registered before the old one is given up.
    private static readonly int[] Ids = [0x4E4B, 0x4E4C];
    private static nint window;
    private static bool attached;
    private static int active = -1;
    /// <summary>Runs in the window procedure when the shortcut is pressed; it must only queue the work.</summary>
    internal static Action? Pressed;
    internal static KeyCombination Current { get; private set; }
    internal static bool Registered => active >= 0;

    /// <summary>
    /// Makes <paramref name="wanted"/> the shortcut of <paramref name="owner"/>, on the thread that created the window.
    /// A refused combination leaves the previous one registered.
    /// </summary>
    internal static HotkeyResult Set(nint owner, KeyCombination wanted)
    {
        if (wanted.IsNone) { Stop(); return HotkeyResult.Done; }
        if (!wanted.Valid) return HotkeyResult.Failed;
        if (active >= 0 && wanted == Current) return HotkeyResult.Done;
        if (!attached) {
            if (!SetWindowSubclass(owner, &Procedure, SubclassId, 0)) return HotkeyResult.Failed;
            window = owner; attached = true;
        }
        int next = active == 0 ? 1 : 0;
        if (!RegisterHotKey(window, Ids[next], wanted.Modifiers | NoRepeat, wanted.Key))
            return Marshal.GetLastPInvokeError() == AlreadyRegistered ? HotkeyResult.Taken : HotkeyResult.Failed;
        if (active >= 0) UnregisterHotKey(window, Ids[active]);
        active = next; Current = wanted;
        return HotkeyResult.Done;
    }

    /// <summary>Gives the combination up for a while, for a copy of the application that takes over; <see cref="Resume"/> takes it back.</summary>
    internal static void Suspend()
    {
        if (active < 0) return;
        UnregisterHotKey(window, Ids[active]);
        active = -1;
    }

    internal static void Resume()
    {
        if (!attached || active >= 0 || Current.IsNone) return;
        if (RegisterHotKey(window, Ids[0], Current.Modifiers | NoRepeat, Current.Key)) active = 0;
    }

    /// <summary>Unregisters the shortcut and leaves the window procedure chain.</summary>
    internal static void Stop()
    {
        Suspend();
        if (attached) { RemoveWindowSubclass(window, &Procedure, SubclassId); attached = false; }
        Current = default;
    }

    /// <summary>The key as the keyboard labels it; a key whose character depends on the layout shows that character.</summary>
    internal static string KeyLabel(uint key) => key switch {
        0x0D => Loc.T("Enter"), 0x13 => Loc.T("Pause"), 0x20 => Loc.T("Mezerník"), 0x21 => Loc.T("Page Up"), 0x22 => Loc.T("Page Down"), 0x23 => Loc.T("End"),
        0x24 => Loc.T("Home"), 0x25 => "←", 0x26 => "↑", 0x27 => "→", 0x28 => "↓", 0x2D => Loc.T("Insert"), 0x2E => Loc.T("Delete"),
        >= 0x60 and <= 0x69 => "Num " + (key - 0x60), 0x6A => "Num *", 0x6B => "Num +", 0x6D => "Num -", 0x6F => "Num /",
        0x6E => "Num " + (Character(key) ?? "."),
        >= 0xBA => Character(key) ?? KeyCombination.KeyName(key) ?? "",
        _ => KeyCombination.KeyName(key) ?? ""
    };

    private static string? Character(uint key)
    {
        // The top bit marks a dead key; the character itself is in the low word.
        char character = (char)(MapVirtualKey(key, VirtualKeyToCharacter) & 0xFFFF);
        return char.IsControl(character) || char.IsWhiteSpace(character) ? null : character.ToString();
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        const uint control = KeyCombination.Control, alt = KeyCombination.Alt, shift = KeyCombination.Shift;
        Require(new KeyCombination(control | alt, 'T').Text == "Ctrl+Alt+T" && new KeyCombination(control | alt | shift, 0x70).Text == "Ctrl+Alt+Shift+F1"
            && new KeyCombination(alt, 0x20).Text == "Alt+Space" && new KeyCombination(control, 0xC0).Text == "Ctrl+Oem3" && new KeyCombination(control | shift, 0x6B).Text == "Ctrl+Shift+NumAdd"
            && new KeyCombination(alt, 0x87).Text == "Alt+F24" && new KeyCombination(control, 0x65).Text == "Ctrl+Num5" && default(KeyCombination).Text == "",
            "A key combination is not stored as its modifiers and the name of the key.");
        Require(KeyCombination.Parse("Ctrl+Alt+T") == new KeyCombination(control | alt, 'T') && KeyCombination.Parse("alt+CTRL+t") == new KeyCombination(control | alt, 'T')
            && KeyCombination.Parse("Shift+Ctrl+pagedown") == new KeyCombination(control | shift, 0x22) && KeyCombination.Parse("Ctrl+9") == new KeyCombination(control, '9')
            && KeyCombination.Parse("") == default(KeyCombination) && KeyCombination.Parse(null) == default(KeyCombination), "A stored key combination was not read back.");
        int valid = 0;
        for (uint key = 0; key <= 0xFF; ++key) {
            for (uint modifiers = 0; modifiers < 16; ++modifiers) {
                var combination = new KeyCombination(modifiers, key);
                if (!combination.Valid) continue;
                ++valid;
                Require(KeyCombination.Parse(combination.Text) == combination && !combination.Text.EndsWith('+') && KeyLabel(key).Length > 0,
                    "A key combination did not survive its stored form: " + combination.Text);
            }
        }
        // 100 keys with a name, six sets of modifiers with Ctrl or Alt, less Alt+F4 with and without Shift.
        Require(valid == 100 * 6 - 2, "The set of keys the global shortcut accepts changed: " + valid);
        foreach (string text in new[] { "T", "Shift+T", "F5", "Shift+F5", "Ctrl", "Ctrl+", "+T", "Ctrl++T", "Ctrl+Ctrl+T", "Win+T", "Ctrl+Win+T", "Ctrl+Esc", "Ctrl+Tab", "Ctrl+Backspace",
            "Alt+F4", "Alt+Shift+F4", "Ctrl+F25", "Ctrl+Num10", "Ctrl+TT", "Ctrl+Alt+T ", " Ctrl+T", "Ctrl+Č", "garbage" })
            Require(KeyCombination.Parse(text) is null, "A text that is not a valid key combination was accepted: " + text);
        Require(!new KeyCombination(0, 'T').Valid && !new KeyCombination(shift, 'T').Valid && !new KeyCombination(shift, 0x74).Valid && !new KeyCombination(0x8 | control, 'T').Valid
            && !new KeyCombination(control, 0x5B).Valid && !new KeyCombination(control, 0).Valid && !new KeyCombination(alt, 0x73).Valid && !new KeyCombination(alt | shift, 0x73).Valid
            && new KeyCombination(control | alt, 0x73).Valid && new KeyCombination(control, 0x73).Valid && new KeyCombination(alt, 'T').Valid,
            "A combination without Ctrl or Alt, with the Windows key or closing windows counts as a shortcut.");

        static HotkeyCapture Step(uint key, uint modifiers, bool windowsKey = false) => KeyCombination.Capture(key, modifiers, windowsKey, out _);
        Require(KeyCombination.Capture('T', control | alt, false, out var taken) == HotkeyCapture.Accept && taken == new KeyCombination(control | alt, 'T')
            && KeyCombination.Capture(0x2E, control | alt | shift, false, out taken) == HotkeyCapture.Accept && taken.Text == "Ctrl+Alt+Shift+Delete",
            "A pressed combination with Ctrl or Alt was not taken as the shortcut.");
        Require(Step('T', 0) == HotkeyCapture.NeedsModifier && Step('T', shift) == HotkeyCapture.NeedsModifier && Step(0x74, 0) == HotkeyCapture.NeedsModifier
            && Step(0x0D, 0) == HotkeyCapture.NeedsModifier && Step(0x20, shift) == HotkeyCapture.NeedsModifier && Step(0x2E, 0) == HotkeyCapture.NeedsModifier,
            "A key without Ctrl or Alt was not refused with the reason.");
        Require(Step(0x1B, 0) == HotkeyCapture.Cancel && Step(0x1B, control | shift) == HotkeyCapture.Cancel && Step(0x08, 0) == HotkeyCapture.Clear
            && Step(0x09, 0) == HotkeyCapture.CancelAndPass && Step(0x09, control) == HotkeyCapture.CancelAndPass && Step(0x73, alt) == HotkeyCapture.CancelAndPass
            && Step(0x73, control | alt) == HotkeyCapture.Accept, "Esc, Backspace, Tab or Alt+F4 lost its meaning while a shortcut is captured.");
        foreach (uint modifier in new uint[] { 0x10, 0x11, 0x12, 0x5B, 0x5C, 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5 })
            Require(Step(modifier, control | alt) == HotkeyCapture.Wait && Step(modifier, 0) == HotkeyCapture.Wait, "A modifier pressed on its own ended the capture.");
        Require(Step('T', control, true) == HotkeyCapture.Unusable && Step(0x08, 0, true) == HotkeyCapture.Unusable && Step(0x08, control) == HotkeyCapture.Unusable
            && Step(0x14, control) == HotkeyCapture.Unusable && Step(0x2C, control | alt) == HotkeyCapture.Unusable && Step(0xAD, control) == HotkeyCapture.Unusable,
            "A Windows key combination or a key without a name was offered as the shortcut.");
        Require(Ids.All(id => id is >= 0 and <= 0xBFFF) && Ids.Distinct().Count() == Ids.Length && Current.IsNone && !Registered,
            "The hot key identifiers left the application range, or a check registered a shortcut.");
    }

    [UnmanagedCallersOnly]
    private static nint Procedure(nint hwnd, uint message, nint wParam, nint lParam, nuint id, nuint data)
    {
        if (message == HotKeyMessage && active >= 0 && wParam == Ids[active]) { Pressed?.Invoke(); return 0; }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnregisterHotKey(nint window, int id);
    [LibraryImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
    private static partial uint MapVirtualKey(uint code, uint type);
    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowSubclass(nint window, delegate* unmanaged<nint, uint, nint, nint, nuint, nuint, nint> procedure, nuint id, nuint data);
    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveWindowSubclass(nint window, delegate* unmanaged<nint, uint, nint, nint, nuint, nuint, nint> procedure, nuint id);
    [LibraryImport("comctl32.dll")]
    private static partial nint DefSubclassProc(nint window, uint message, nint wParam, nint lParam);
}

public sealed partial class MainWindow
{
    // The combination the user chose. It stays the choice while another program holds it, so it works again once that program is gone.
    private KeyCombination hotkeyChoice;
    private string? hotkeyProblem, hotkeyShown;
    private bool hotkeyCapture;
    private Button? hotkeyButton;

    private static string HotkeySentence => Loc.T("Zobrazí okno odkudkoli; je-li v popředí, skryje ho.");

    private static string HotkeyText(KeyCombination combination) => combination.Format(Loc.T("Ctrl"), "Alt", Loc.T("Shift"), GlobalHotkey.KeyLabel(combination.Key));

    /// <summary>Connects the shortcut to the window; the keys of a combination being captured are taken before any other shortcut sees them.</summary>
    private void ConfigureHotkey()
    {
        // The window procedure only queues the work; an exception there would end the process without a trace.
        GlobalHotkey.Pressed = () => DispatcherQueue.TryEnqueue(() => ToggleByHotkey());
        Closed += (_, _) => GlobalHotkey.Stop();
        root.PreviewKeyDown += (_, args) => {
            if (!hotkeyCapture || args.Handled) return;
            // The key that started the capture repeats while it is held.
            if (args.KeyStatus.WasKeyDown) { args.Handled = true; return; }
            uint modifiers = (ShortcutModifier(VirtualKey.Control) ? KeyCombination.Control : 0) | (ShortcutModifier(VirtualKey.Menu) ? KeyCombination.Alt : 0)
                | (ShortcutModifier(VirtualKey.Shift) ? KeyCombination.Shift : 0);
            bool windowsKey = ShortcutModifier(VirtualKey.LeftWindows) || ShortcutModifier(VirtualKey.RightWindows);
            switch (KeyCombination.Capture((uint)args.Key, modifiers, windowsKey, out var combination)) {
                case HotkeyCapture.Wait: break;
                case HotkeyCapture.Cancel: EndHotkeyCapture(); break;
                case HotkeyCapture.CancelAndPass: EndHotkeyCapture(); return;
                case HotkeyCapture.Clear: EndHotkeyCapture(); ApplyHotkey(default); break;
                case HotkeyCapture.Accept: EndHotkeyCapture(); ApplyHotkey(combination); break;
                case HotkeyCapture.NeedsModifier: HotkeyHint(Loc.T("Zkratka musí obsahovat Ctrl nebo Alt.")); break;
                default: HotkeyHint(Loc.T("Tuto klávesu nebo kombinaci nelze použít.")); break;
            }
            args.Handled = true;
        };
    }

    private void RegisterHotkeySetting() => settings.Add(new CustomSetting("hotkey", SettingSection.Keyboard, Loc.T("Globální zkratka"), HotkeySentence,
        () => BuildHotkeyButton(), () => ShowHotkey(), () => hotkeyChoice.IsNone, () => ApplyHotkey(default)) {
        AutomationId = "setting-hotkey", ResetId = "setting-hotkey-clear", ResetLabel = Loc.T("Vymazat zkratku"),
        Tip = Loc.T("Klikněte a stiskněte kombinaci s Ctrl nebo Alt. Ctrl+Alt+písmeno spustí i pravý Alt (AltGr).")
    });

    private Button BuildHotkeyButton()
    {
        var button = Button("");
        button.MinWidth = 140;
        button.Click += (_, _) => { if (hotkeyCapture) EndHotkeyCapture(); else BeginHotkeyCapture(); };
        button.LostFocus += (_, _) => EndHotkeyCapture();
        hotkeyButton = button; hotkeyShown = null;
        return button;
    }

    private void BeginHotkeyCapture()
    {
        // What an earlier attempt reported is over; a choice that still waits for another program keeps its note.
        if (GlobalHotkey.Registered || hotkeyChoice.IsNone) hotkeyProblem = null;
        hotkeyCapture = true;
        ShowHotkey();
    }

    private void EndHotkeyCapture()
    {
        if (!hotkeyCapture) return;
        hotkeyCapture = false;
        ShowHotkey();
    }

    /// <summary>Shows the choice, or the prompt while a combination is being captured, in the button and in the sentence of the row.</summary>
    private void ShowHotkey()
    {
        string text = hotkeyCapture ? Loc.T("Stiskněte zkratku…") : hotkeyChoice.IsNone ? Loc.T("Žádná") : HotkeyText(hotkeyChoice);
        string note = hotkeyCapture ? Loc.T("Esc zruší, Backspace zkratku vymaže.") : hotkeyProblem ?? HotkeySentence;
        if (hotkeyButton is { } button && hotkeyShown != text) {
            bool changed = hotkeyShown is not null;
            hotkeyShown = text; button.Content = text;
            // The row names its control by the title alone, which would hide the combination from a screen reader.
            AutomationProperties.SetName(button, Loc.T("Globální zkratka") + ": " + text);
            if (changed) SayHotkey(hotkeyCapture ? text + " " + note : text);
        }
        SetSettingNote("hotkey", note);
    }

    /// <summary>Tells why a pressed key was not taken, in the sentence of the row and to a screen reader.</summary>
    private void HotkeyHint(string text)
    {
        SetSettingNote("hotkey", text); SayHotkey(text);
    }

    /// <summary>Reads a change of the row aloud; a screen reader does not read a focused button again when its text changes.</summary>
    private void SayHotkey(string text)
    {
        if (hotkeyButton is { } button)
            FrameworkElementAutomationPeer.CreatePeerForElement(button)?.RaiseNotificationEvent(AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent, text, "nks-hotkey");
    }

    private static string HotkeyProblem(HotkeyResult result, KeyCombination wanted) => result != HotkeyResult.Taken ? Loc.F("Zkratku {0} se nepodařilo zaregistrovat.", HotkeyText(wanted))
        : GlobalHotkey.Registered ? Loc.F("Zkratku {0} už používá jiný program, dál platí {1}.", HotkeyText(wanted), HotkeyText(GlobalHotkey.Current))
        : Loc.F("Zkratku {0} už používá jiný program.", HotkeyText(wanted));

    /// <summary>Registers the combination the user picked, or none; a refused one is reported and the previous one stays.</summary>
    private void ApplyHotkey(KeyCombination wanted)
    {
        var result = GlobalHotkey.Set(windowHandle, wanted);
        if (result == HotkeyResult.Done) { hotkeyChoice = wanted; hotkeyProblem = null; SaveSession(); }
        else { string problem = HotkeyProblem(result, wanted); hotkeyProblem = problem; Note(problem); }
        ShowHotkey(); RefreshSettings();
    }

    /// <summary>Registers the combination saved in the session; text that is not a combination means no shortcut.</summary>
    private void RestoreHotkey(string? saved)
    {
        if (KeyCombination.Parse(saved) is not { IsNone: false } wanted) return;
        hotkeyChoice = wanted;
        var result = GlobalHotkey.Set(windowHandle, wanted);
        if (result == HotkeyResult.Done) return;
        string problem = HotkeyProblem(result, wanted);
        hotkeyProblem = problem; SetSettingNote("hotkey", problem);
        // The status bar is not on screen yet; a hidden start reports it when the window first shows.
        DispatcherQueue.TryEnqueue(() => { if (!hiddenStart) Note(problem); });
    }

    /// <summary>The global shortcut brings the window up, or puts it away when it already is the foreground window.</summary>
    private void ToggleByHotkey()
    {
        // The registered combination pressed while another one is being captured keeps it.
        if (hotkeyCapture) { EndHotkeyCapture(); return; }
        if (WindowResting || !AppWindow.IsVisible) RestoreFromTray();
        else if (GetForegroundWindow() != windowHandle) ActivateExisting();
        else if (TrayReachable) HideToTray();
        else windowPresenter.Minimize();
    }
}
