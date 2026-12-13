using System.Globalization;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>What the user attached to one row: a pin to the top of its list and a short note.</summary>
internal readonly record struct RowNote(bool Pinned, string Text)
{
    internal static readonly RowNote None = new(false, "");
    internal bool IsEmpty => !Pinned && Text.Length == 0;
}

internal enum RowNoteSave { Saved, Full, Failed }

/// <summary>
/// Pins and notes of Services and Startup rows, one row per line in notes.txt beside the session file: view, tab, row identity,
/// then tab-separated name=value fields (pin=1, note=text). Backslash, tab and line breaks are escaped with a backslash; a value
/// may hold '=' as it stands, because a field splits at its first one. Like the session, QA and diagnostic launches neither read
/// nor write the file. Notes are the user's own text: they stay out of logs, reports and exported snapshots. UI thread only.
/// </summary>
internal static class RowNotes
{
    internal const int MaxText = 200, MaxEntries = 2000, MaxIdentity = 400;
    // More than the limits above can produce; a larger file is not one this application wrote.
    private const long MaxFileBytes = 8 * 1024 * 1024;
    private static readonly string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NksTaskMgr", "notes.txt");
    private static Dictionary<string, RowNote>? entries;
    private static bool unreadable;

    /// <summary>Services are told apart by their service name; the display name is translated and can change.</summary>
    internal static string ServiceKey(string name) => "service\t" + name;

    internal static string StartupKey(StartupSource source, string name) => "startup\t" + StartupKind(source) + "|" + name;

    /// <summary>The place a startup item lives in as a fixed word, so a stored key does not depend on how the native interface names it.</summary>
    internal static string StartupKind(StartupSource source) => source switch {
        StartupSource.UserRun => "user-run", StartupSource.UserRunOnce => "user-runonce", StartupSource.MachineRun => "machine-run",
        StartupSource.MachineRunOnce => "machine-runonce", StartupSource.MachineRun32 => "machine-run32", StartupSource.MachineRunOnce32 => "machine-runonce32",
        StartupSource.UserFolder => "user-folder", StartupSource.CommonFolder => "common-folder", StartupSource.ScheduledTask => "task",
        StartupSource.PackagedApp => "package", _ => "source-" + ((uint)source).ToString(CultureInfo.InvariantCulture)
    };

    /// <summary>A note as it is stored: one line without control characters, trimmed, at most <see cref="MaxText"/> characters.</summary>
    internal static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var clean = new StringBuilder(text.Length);
        foreach (char letter in text) {
            // A pasted line break or tab becomes one space; the other control characters go.
            if (letter is '\r' or '\n' or '\t' or '\u0085' or '\u2028' or '\u2029') { if (clean.Length > 0 && clean[^1] != ' ') clean.Append(' '); }
            else if (!char.IsControl(letter)) clean.Append(letter);
        }
        string line = clean.ToString().Trim();
        if (line.Length <= MaxText) return line;
        return line[..(char.IsHighSurrogate(line[MaxText - 1]) ? MaxText - 1 : MaxText)].TrimEnd();
    }

    private static string Escape(string value)
    {
        if (value.AsSpan().IndexOfAny("\\\t\r\n") < 0) return value;
        var text = new StringBuilder(value.Length + 8);
        foreach (char letter in value) {
            if (letter is '\\' or '\t' or '\r' or '\n') text.Append('\\').Append(letter switch { '\t' => 't', '\r' => 'r', '\n' => 'n', _ => '\\' });
            else text.Append(letter);
        }
        return text.ToString();
    }

    private static string Unescape(string value)
    {
        if (!value.Contains('\\')) return value;
        var text = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; ++i) {
            if (value[i] != '\\' || i + 1 == value.Length) { text.Append(value[i]); continue; }
            text.Append(value[++i] switch { 't' => '\t', 'r' => '\r', 'n' => '\n', _ => value[i] });
        }
        return text.ToString();
    }

    private static bool ViewName(string view) => view.Length is > 0 and <= 32 && view.AsSpan().IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789-") < 0;

    /// <summary>Reads the lines of a notes file. Lines that are not entries, unknown fields and entries past the limits are skipped.</summary>
    internal static Dictionary<string, RowNote> Parse(IEnumerable<string> lines)
    {
        var table = new Dictionary<string, RowNote>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines) {
            if (table.Count >= MaxEntries) break;
            string[] fields = line.Split('\t');
            if (fields.Length < 3) continue;
            string view = Unescape(fields[0]), identity = Unescape(fields[1]);
            if (!ViewName(view) || identity.Length is 0 or > MaxIdentity) continue;
            bool pinned = false; string text = "";
            for (int i = 2; i < fields.Length; ++i) {
                int split = fields[i].IndexOf('=');
                if (split <= 0) continue;
                string value = fields[i][(split + 1)..];
                switch (fields[i][..split]) {
                    case "pin": pinned = value == "1"; break;
                    case "note": text = Clean(Unescape(value)); break;
                }
            }
            var note = new RowNote(pinned, text);
            if (!note.IsEmpty) table[view + "\t" + identity] = note;
        }
        return table;
    }

    internal static string Serialize(IEnumerable<KeyValuePair<string, RowNote>> table)
    {
        var text = new StringBuilder();
        foreach (var (key, note) in table.OrderBy(pair => pair.Key, StringComparer.Ordinal)) {
            int split = key.IndexOf('\t');
            if (split <= 0 || note.IsEmpty) continue;
            text.Append(Escape(key[..split])).Append('\t').Append(Escape(key[(split + 1)..]));
            if (note.Pinned) text.Append("\tpin=1");
            if (note.Text.Length > 0) text.Append("\tnote=").Append(Escape(note.Text));
            text.Append(Environment.NewLine);
        }
        return text.ToString();
    }

    /// <summary>Puts one change into a table: an empty entry leaves it, a new one needs room and an identity short enough to store.</summary>
    internal static RowNoteSave Apply(Dictionary<string, RowNote> table, string key, RowNote note)
    {
        note = note with { Text = Clean(note.Text) };
        if (note.IsEmpty) { table.Remove(key); return RowNoteSave.Saved; }
        if (!table.ContainsKey(key)) {
            int split = key.IndexOf('\t');
            if (split <= 0 || !ViewName(key[..split]) || key.Length - split - 1 is 0 or > MaxIdentity) return RowNoteSave.Failed;
            if (table.Count >= MaxEntries) return RowNoteSave.Full;
        }
        table[key] = note;
        return RowNoteSave.Saved;
    }

    private static Dictionary<string, RowNote> Entries => entries ??= Load();

    private static Dictionary<string, RowNote> Load()
    {
        if (!SessionState.Enabled) return new(StringComparer.OrdinalIgnoreCase);
        try {
            var info = new FileInfo(path);
            if (!info.Exists) return new(StringComparer.OrdinalIgnoreCase);
            if (info.Length <= MaxFileBytes) return Parse(File.ReadAllLines(path));
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        // Saving now would replace notes that only could not be read this time.
        unreadable = true;
        return new(StringComparer.OrdinalIgnoreCase);
    }

    internal static RowNote Get(string key) => Entries.GetValueOrDefault(key, RowNote.None);

    /// <summary>Stores the pin and note of one row and saves the file at once; a change that could not be saved is taken back.</summary>
    internal static RowNoteSave Set(string key, RowNote note)
    {
        var table = Entries;
        // The file may only have been held by another program at the first read.
        if (unreadable) { unreadable = false; entries = table = Load(); }
        if (unreadable) return RowNoteSave.Failed;
        bool known = table.TryGetValue(key, out var previous);
        note = note with { Text = Clean(note.Text) };
        if (note == (known ? previous : RowNote.None)) return RowNoteSave.Saved;
        var result = Apply(table, key, note);
        if (result != RowNoteSave.Saved || !SessionState.Enabled || SettingsFile.Write(path, Serialize(table))) return result;
        // The file keeps the earlier state, and the lists must not show one that the next start would not.
        if (known) table[key] = previous; else table.Remove(key);
        return RowNoteSave.Failed;
    }

    /// <summary>Order of two rows ahead of the column sort: a pinned row stands above an unpinned one in either sort direction.</summary>
    internal static int PinnedFirst(bool first, bool second) => first == second ? 0 : first ? -1 : 1;

    /// <summary>What the accessible name of a row adds about its pin and note.</summary>
    internal static string Spoken(RowNote note) =>
        (note.Pinned ? ", " + Loc.T("připnuto") : "") + (note.Text.Length > 0 ? ", " + Loc.F("poznámka: {0}", note.Text) : "");

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        const string task = @"\Demo\Sync-S-1-5-21-1111111111-2222222222-3333333333-1001";
        Require(ServiceKey("DemoSvc") == "service\tDemoSvc" && StartupKey(StartupSource.UserRun, "Demo") == "startup\tuser-run|Demo"
            && StartupKey(StartupSource.ScheduledTask, task) == "startup\ttask|" + task && StartupKey(StartupSource.PackagedApp, "Demo.App_abc!Login") == "startup\tpackage|Demo.App_abc!Login"
            && StartupKey((StartupSource)77, "x") == "startup\tsource-77|x", "A row key was not composed from the view and the row identity.");
        var kinds = Enum.GetValues<StartupSource>().Select(StartupKind).ToArray();
        Require(kinds.Distinct(StringComparer.Ordinal).Count() == kinds.Length && kinds.All(kind => ViewName(kind) && !kind.StartsWith("source-", StringComparison.Ordinal)),
            "A startup location has no fixed word of its own in the key.");

        Require(Clean(null) == "" && Clean(" \t ") == "" && Clean("  a\r\nb\tc\u0001d\u2028e  ") == "a b cd e" && Clean("a=b\\c") == "a=b\\c",
            "A note was not reduced to one trimmed line without control characters.");
        Require(Clean(new string('x', MaxText + 50)).Length == MaxText && Clean(new string('x', MaxText - 1) + "\U0001F600") == new string('x', MaxText - 1)
            && Clean(new string('x', MaxText - 1) + " y") == new string('x', MaxText - 1), "A note was not cut to the limit, or was cut inside a character.");
        foreach (string text in new[] { "", "plain", "a\\b\tc\nd\re=f", "\\", "\\\\t", "end\\" })
            Require(Unescape(Escape(text)) == text, "Escaping did not round trip.");
        Require(Unescape("a\\qb\\") == "aqb\\", "An unknown or unfinished escape was not tolerated.");

        var table = new Dictionary<string, RowNote>(StringComparer.OrdinalIgnoreCase);
        string odd = StartupKey(StartupSource.UserRun, "Tab\tName=1\\x\r\n");
        Require(Apply(table, ServiceKey("DemoSvc"), new(true, " a=b\\c\td ")) == RowNoteSave.Saved && Apply(table, odd, new(false, "second")) == RowNoteSave.Saved
            && Apply(table, ServiceKey("Other"), new(true, "")) == RowNoteSave.Saved && Apply(table, ServiceKey("Empty"), new(false, " \r\n ")) == RowNoteSave.Saved
            && table.Count == 3, "Entries were not stored, or an empty one was.");
        string saved = Serialize(table);
        var loaded = Parse(saved.Split(Environment.NewLine));
        Require(loaded.Count == 3 && loaded[ServiceKey("demosvc")] == new RowNote(true, "a=b\\c d") && loaded[odd] == new RowNote(false, "second")
            && loaded[ServiceKey("Other")] == new RowNote(true, "") && Serialize(loaded) == saved, "Pins and notes did not survive a round trip.");
        Require(saved.Split(Environment.NewLine).Length == 4 && !saved.Contains("Empty", StringComparison.Ordinal), "The file has a line that is not one entry.");
        Require(Apply(table, ServiceKey("DEMOSVC"), RowNote.None) == RowNoteSave.Saved && table.Count == 2, "Clearing the pin and note did not remove the entry.");

        var parsed = Parse(["", "garbage", "service", "service\t", "service\t\tpin=1", "bad view\tx\tpin=1", "Service\tx\tpin=1",
            "service\tA\tpin=1\tcolor=red\tnote=hello\tbroken\t=x", "service\tB\tpin=0", "service\tC\tnote=", "service\tD\tnote=x\\ty\\\\z\\n",
            "startup\tuser-run|E\tpin=yes\tnote=  spaced  ", "service\t" + new string('n', MaxIdentity + 1) + "\tpin=1", "service\tA\tnote=later"]);
        Require(parsed.Count == 3 && parsed[ServiceKey("A")] == new RowNote(false, "later") && parsed[ServiceKey("D")] == new RowNote(false, "x y\\z")
            && parsed[StartupKey(StartupSource.UserRun, "E")] == new RowNote(false, "spaced"), "Damaged lines or unknown fields were not skipped.");
        Require(Parse([new string('x', 5000), "service\tA\tnote=" + new string('y', 5000)])[ServiceKey("A")].Text.Length == MaxText, "A note longer than the limit was loaded whole.");

        var full = Parse(Enumerable.Range(0, MaxEntries + 50).Select(index => "service\tS" + index.ToString(CultureInfo.InvariantCulture) + "\tpin=1"));
        Require(full.Count == MaxEntries && Apply(full, ServiceKey("New"), new(true, "")) == RowNoteSave.Full && full.Count == MaxEntries
            && Apply(full, ServiceKey("S0"), new(true, "kept")) == RowNoteSave.Saved && full[ServiceKey("S0")].Text == "kept"
            && Apply(full, ServiceKey("S1"), RowNote.None) == RowNoteSave.Saved && Apply(full, ServiceKey("New"), new(true, "")) == RowNoteSave.Saved,
            "The entry limit was not kept, or blocked a change of an existing entry.");
        Require(Apply(table, ServiceKey(new string('n', MaxIdentity + 1)), new(true, "")) == RowNoteSave.Failed && Apply(table, "nokey", new(true, "")) == RowNoteSave.Failed
            && Apply(table, "service\t", new(true, "")) == RowNoteSave.Failed && table.Count == 2, "An entry without a storable identity was accepted.");

        var rows = new List<(string Name, bool Pinned)> { ("b", false), ("a", true), ("d", false), ("c", true) };
        foreach (int sign in new[] { 1, -1 }) {
            rows.Sort((first, second) => PinnedFirst(first.Pinned, second.Pinned) is not 0 and var pinned ? pinned : sign * string.CompareOrdinal(first.Name, second.Name));
            Require(string.Concat(rows.Select(row => row.Name)) == (sign > 0 ? "acbd" : "cadb"), "Pinned rows were not listed first in the order of the current sort.");
        }

        Require(Spoken(RowNote.None) == "" && Spoken(new(true, "")) == ", " + Loc.T("připnuto")
            && Spoken(new(true, "x")) == ", " + Loc.T("připnuto") + ", " + Loc.F("poznámka: {0}", "x"), "The accessible name does not say the pin and the note.");
        var service = new ServiceRow("DemoSvc");
        Require(!service.Pinned && service.Note.Length == 0 && service.AccessibleName == "DemoSvc (DemoSvc)" && !service.Matches(ServiceFilter.All, "kancel")
            && service.SetNote(new(true, "Tiskárna v kanceláři")) && !service.SetNote(new(true, "Tiskárna v kanceláři")) && service.Pinned
            && service.Matches(ServiceFilter.All, "KANCEL") && !service.Matches(ServiceFilter.Running, "kancel") && !service.Matches(ServiceFilter.All, "sklad")
            && service.AccessibleName == "DemoSvc (DemoSvc)" + Spoken(new(true, "Tiskárna v kanceláři")), "A service row does not carry its pin and note, or the search misses the note.");
        Require(MainWindow.StartupMatches("", "Demo", "Firma", "demo.exe /s", "") && MainWindow.StartupMatches("FIRMA", "Demo", "Firma", "demo.exe /s", "")
            && MainWindow.StartupMatches("/s", "Demo", "Firma", "demo.exe /s", "") && MainWindow.StartupMatches("po úpravě", "Demo", "Firma", "demo.exe", "Vypnuto po úpravě")
            && !MainWindow.StartupMatches("sklad", "Demo", "Firma", "demo.exe /s", "Vypnuto po úpravě"), "The startup search does not cover the name, publisher, command and note.");
    }
}

/// <summary>
/// A row title followed by a pin glyph and the row's note as a subtle one-line tag. The title takes the width it needs and the
/// note the rest, so the note is cut short before the title is.
/// </summary>
public sealed partial class RowTitleCell : Grid
{
    private const double PinSlot = 18;
    private readonly TextBlock title = new() { FontFamily = UiTypography.Font, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly FontIcon pin = new() { Glyph = "\uE718", FontSize = 11, Foreground = Display.Brush(0x95a4ad), Margin = new Thickness(6, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
    private readonly TextBlock note = new() { FontFamily = UiTypography.Font, FontSize = 11, Foreground = Display.Brush(0x95a4ad),
        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border tag = new() { Background = Display.Brush(0x222d34), CornerRadius = new CornerRadius(3), Padding = new Thickness(5, 0, 5, 1),
        Margin = new Thickness(8, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };

    public RowTitleCell()
    {
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition());
        tag.Child = note;
        AutomationProperties.SetAutomationId(note, "row-note-text");
        ToolTipService.SetToolTip(pin, Loc.T("Připnuto"));
        Children.Add(title); Children.Add(pin); Children.Add(tag); SetColumn(pin, 1); SetColumn(tag, 2);
        SizeChanged += (_, _) => FitTitle();
    }

    public string Title { get => title.Text; set { value ??= ""; if (title.Text != value) title.Text = value; } }

    public bool Pinned {
        get => pin.Visibility == Visibility.Visible;
        set {
            if (Pinned == value) return;
            pin.Visibility = value ? Visibility.Visible : Visibility.Collapsed; FitTitle();
        }
    }

    public string Note {
        get => note.Text;
        set {
            value ??= "";
            if (note.Text == value) return;
            note.Text = value; tag.Visibility = value.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            ToolTipService.SetToolTip(tag, value.Length > 0 ? value : null);
        }
    }

    internal TextBlock TitleLabel => title;

    /// <summary>A column sized to its content never cuts the text short, so the title is told how wide it may get: the cell less the pin.</summary>
    private void FitTitle()
    {
        if (ActualWidth <= 0) return;
        double width = Math.Max(0, ActualWidth - (Pinned ? PinSlot : 0));
        if (title.MaxWidth != width) title.MaxWidth = width;
    }
}

public sealed partial class MainWindow
{
    /// <summary>Adds the pin and note commands of one row to its context menu; <paramref name="view"/> completes their AutomationIds.</summary>
    private void AddRowNoteItems(MenuFlyout menu, string view, string key, string title, Action applied)
    {
        var note = RowNotes.Get(key);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(ContextItem(note.Pinned ? Loc.T("Odepnout") : Loc.T("Připnout"), "context-" + view + "-pin", true,
            () => SetRowNote(key, RowNotes.Get(key) with { Pinned = !note.Pinned }, applied)));
        menu.Items.Add(ContextItem(note.Text.Length > 0 ? Loc.T("Upravit poznámku…") : Loc.T("Přidat poznámku…"), "context-" + view + "-note", true,
            () => EditRowNote(key, title, applied)));
        if (note.Text.Length > 0)
            menu.Items.Add(ContextItem(Loc.T("Smazat poznámku"), "context-" + view + "-note-delete", true,
                () => SetRowNote(key, RowNotes.Get(key) with { Text = "" }, applied)));
    }

    /// <summary>Stores the pin and note of one row and lets its view redraw; a change that was not kept is said in the status bar.</summary>
    private void SetRowNote(string key, RowNote note, Action applied)
    {
        switch (RowNotes.Set(key, note)) {
            case RowNoteSave.Saved: applied(); break;
            case RowNoteSave.Full: Note(Loc.F("Poznámku nebo připnutí může mít nejvýše {0} řádků.", RowNotes.MaxEntries)); break;
            default: Note(Loc.T("Poznámky a připnutí se nepodařilo uložit.")); break;
        }
    }

    /// <summary>
    /// Asks for the note of one row in a dialog. Only one ContentDialog can be open, so it waits behind the flags of the other
    /// dialogs and holds the one of the service dialogs while it is open.
    /// </summary>
    private async void EditRowNote(string key, string title, Action applied)
    {
        if (serviceActionBusy || processActionBusy || runTaskOpen || shortcutsOpen || userActionBusy || replacementBusy || exporting) return;
        serviceActionBusy = true;
        try {
            RefreshServiceActions();
            var input = new TextBox { Text = RowNotes.Get(key).Text, MaxLength = RowNotes.MaxText, FontFamily = UiTypography.Font, FontSize = 12, MinWidth = 360,
                PlaceholderText = Loc.T("Krátká poznámka k řádku") };
            AutomationProperties.SetAutomationId(input, "row-note-input"); AutomationProperties.SetName(input, Loc.T("Poznámka"));
            var dialog = Appearance.Dialog(new ContentDialog {
                Title = Loc.F("Poznámka: {0}", title), XamlRoot = root.XamlRoot, Content = input, PrimaryButtonText = Loc.T("Uložit"),
                CloseButtonText = Loc.T("Zrušit"), DefaultButton = ContentDialogButton.Primary
            });
            dialog.Opened += (_, _) => { input.Focus(FocusState.Programmatic); input.SelectionStart = input.Text.Length; };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary) SetRowNote(key, RowNotes.Get(key) with { Text = input.Text }, applied);
        } catch (Exception) {
            // Another dialog was already open, or the window is closing. The message carries no text of the note.
            if (!serviceActionsClosed) Note(Loc.T("Poznámku teď nelze upravit."));
        } finally { serviceActionBusy = false; if (!serviceActionsClosed) RefreshServiceActions(); }
    }
}
