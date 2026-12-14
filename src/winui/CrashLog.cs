using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace NksTaskMgr.WinUI;

/// <summary>
/// The local error log (<c>crash.log</c>) and the text that is copied for a bug report. Nothing is sent anywhere. An entry holds the
/// exception type, its HResult, its message and its stack, with the folder of the user's profile written as <c>%USERPROFILE%</c> and
/// without command lines, account and computer names, SIDs and quoted text such as window titles. The same error in a row is one entry
/// with a counter. The file is limited to <see cref="Limit"/> bytes; a full file becomes <c>crash.log.1</c> and replaces the older one.
/// </summary>
internal static partial class CrashLog
{
    internal const int Limit = 256 * 1024;
    internal const string FileName = "crash.log";
    private const int ReportLimit = 48 * 1024;
    private const string Marker = "#entry ";

    /// <summary>The names that are replaced besides the paths below the profile; null leaves a kind of name alone.</summary>
    internal sealed record Names(string? Profile, string? User, string? Machine)
    {
        internal static Names Current() => new(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.UserName, Environment.MachineName);
    }

    [GeneratedRegex(@"\G#entry sig=(?<sig>[0-9a-f]{16}) first=(?<first>\S+) last=(?<last>\S+) count=(?<count>\d{1,9}) version=[^\r\n]*")]
    private static partial Regex Header();
    [GeneratedRegex(@"(?m)^(?=#entry )")]
    private static partial Regex EntryStart();
    [GeneratedRegex(@"(?m)^#entry ")]
    private static partial Regex ForgedMarker();
    [GeneratedRegex(@" in (?:[A-Za-z]:|[\\/])[^\r\n]*?[\\/](?<file>[^\\/\r\n:]+):line (?<number>\d+)")]
    private static partial Regex FramePath();
    [GeneratedRegex(@"[A-Za-z]:[\\/]+Users[\\/]+(?<name>[^\\/\s""'<>|:*?]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ProfilePath();
    [GeneratedRegex(@"(?<exe>\.exe)(?<quote>""?)[ \t]+[-/""][^\r\n]*", RegexOptions.IgnoreCase)]
    private static partial Regex Arguments();
    [GeneratedRegex(@"""[^""\r\n]*""")]
    private static partial Regex Quoted();
    [GeneratedRegex(@"(?<=""<removed>"")[ \t]+[-/][^\r\n]*")]
    private static partial Regex ArgumentsAfterQuote();
    [GeneratedRegex(@"\bS-1-\d{1,2}(?:-\d+){1,15}\b")]
    private static partial Regex Sid();

    /// <summary>Removes what must not leave the computer from the text of an error.</summary>
    internal static string Redact(string text, Names names)
    {
        if (text.Length == 0) return text;
        text = FramePath().Replace(text, " in ${file}:line ${number}");
        if (!string.IsNullOrEmpty(names.Profile) && names.Profile.TrimEnd('\\', '/') is { Length: > 0 } profile) {
            text = text.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
            text = text.Replace(profile.Replace('\\', '/'), "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        }
        text = ProfilePath().Replace(text, match => match.Groups["name"].Value is "Public" or "Default" ? match.Value : "%USERPROFILE%");
        text = Arguments().Replace(text, "${exe}${quote} <arguments removed>");
        text = Quoted().Replace(text, "\"<removed>\"");
        text = ArgumentsAfterQuote().Replace(text, "");
        text = Sid().Replace(text, "<sid>");
        text = ReplaceWord(text, names.Machine, "<machine>");
        return ReplaceWord(text, names.User, "<user>");
    }

    private static string ReplaceWord(string text, string? word, string replacement) =>
        string.IsNullOrWhiteSpace(word) ? text : Regex.Replace(text, @"(?<!\w)" + Regex.Escape(word) + @"(?!\w)", replacement, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The text of an entry: HResult, type, message and stack of the exception and of the ones inside it.</summary>
    internal static string Describe(Exception error, Names names) =>
        ForgedMarker().Replace(Redact($"HResult 0x{error.HResult:X8}{Environment.NewLine}{error}", names), "# entry ").TrimEnd();

    private static string Signature(string description) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(description)))[..16].ToLowerInvariant();

    private static string HeaderLine(string signature, string first, string last, int count, string version) =>
        $"{Marker}sig={signature} first={first} last={last} count={count} version={version}";

    private static int LastEntryStart(string text)
    {
        for (int at = text.LastIndexOf(Marker, StringComparison.Ordinal); at >= 0; at = at == 0 ? -1 : text.LastIndexOf(Marker, at - 1, StringComparison.Ordinal))
            if (at == 0 || text[at - 1] == '\n') return at;
        return -1;
    }

    /// <summary>
    /// Adds an entry to the text of the log. When the last entry is the same error, only its counter and the time of the last
    /// occurrence change; otherwise the entry is appended.
    /// </summary>
    internal static string Add(string existing, DateTimeOffset time, string? version, string description)
    {
        string signature = Signature(description), stamp = time.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        string label = string.IsNullOrWhiteSpace(version) ? "unknown" : Regex.Replace(version, @"[\r\n]+", " ");
        int start = LastEntryStart(existing);
        if (start >= 0 && Header().Match(existing, start) is { Success: true } last && last.Groups["sig"].Value == signature) {
            int count = int.TryParse(last.Groups["count"].Value, out int known) && known < 999_999_999 ? known + 1 : 999_999_999;
            return existing[..start] + HeaderLine(signature, last.Groups["first"].Value, stamp, count, label) + existing[(start + last.Length)..];
        }
        string gap = existing.Length == 0 || existing.EndsWith('\n') ? "" : Environment.NewLine;
        return existing + gap + HeaderLine(signature, stamp, stamp, 1, label) + Environment.NewLine + description + Environment.NewLine + Environment.NewLine;
    }

    /// <summary>
    /// Writes one error to the log in <paramref name="folder"/>. A file above the limit is moved to <c>crash.log.1</c> first, so at most
    /// one older file is kept. A log that cannot be written is skipped: reporting an error must never raise another.
    /// </summary>
    internal static void Record(Exception error, string folder, DateTimeOffset time, string? version, Names names)
    {
        try {
            Directory.CreateDirectory(folder);
            using var guard = SettingsFile.Hold(folder);
            string path = Path.Combine(folder, FileName);
            var info = new FileInfo(path);
            string existing = "";
            if (info.Exists) {
                if (info.Length > Limit) File.Move(path, path + ".1", true);
                else existing = File.ReadAllText(path);
            }
            SettingsFile.Write(path, Add(existing, time, version, Describe(error, names)));
        } catch (Exception writeError) when (writeError is IOException or UnauthorizedAccessException) { }
    }

    internal static string DefaultFolder() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NksTaskMgr");

    /// <summary>Splits the text of a log into entries; what stands before the first entry header, such as a log of an older version, is one entry.</summary>
    internal static List<string> Entries(string text)
    {
        var entries = new List<string>();
        foreach (string part in EntryStart().Split(text)) if (part.Trim().Length > 0) entries.Add(part.TrimEnd());
        return entries;
    }

    /// <summary>The last <paramref name="count"/> entries of the older and the current file, oldest first.</summary>
    internal static List<string> ReadEntries(string folder, int count)
    {
        var entries = new List<string>();
        foreach (string name in new[] { FileName + ".1", FileName }) {
            try {
                string path = Path.Combine(folder, name);
                var info = new FileInfo(path);
                if (info.Exists && info.Length <= 4 * Limit) entries.AddRange(Entries(File.ReadAllText(path)));
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return entries.Count > count ? entries.GetRange(entries.Count - count, count) : entries;
    }

    /// <summary>
    /// The text that is copied for a report: the version, the Windows build, the language and the last entries. Entries written by an
    /// older version are cleaned again, and the text is cut from the oldest entry when it gets too long.
    /// </summary>
    internal static string Report(string? version, string windows, string language, IReadOnlyList<string> entries, Names names)
    {
        var kept = entries.Select(entry => Redact(entry, names)).ToList();
        string Compose() => $"NKS Task Manager {version ?? "unknown"}{Environment.NewLine}Windows: {windows}{Environment.NewLine}Language: {language}{Environment.NewLine}"
            + (kept.Count == 0 ? "No errors recorded." + Environment.NewLine : $"Last {kept.Count} error(s) from {FileName}:{Environment.NewLine}{Environment.NewLine}" + string.Join(Environment.NewLine + Environment.NewLine, kept) + Environment.NewLine);
        string report = Compose();
        while (report.Length > ReportLimit && kept.Count > 1) { kept.RemoveAt(0); report = Compose(); }
        return report.Length > ReportLimit ? report[..ReportLimit] : report;
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        var names = new Names(@"Q:\Profiles\invented", "invented-user", "INVENTED-PC");

        string cleaned = Redact(@"Cannot open Q:\Profiles\Invented\AppData\x.dll and q:/profiles/invented/y.log and D:\Users\Someone\Docs\a.txt and C:\Users\Public\b.txt", names);
        Require(cleaned == @"Cannot open %USERPROFILE%\AppData\x.dll and %USERPROFILE%/y.log and %USERPROFILE%\Docs\a.txt and C:\Users\Public\b.txt", "A path below a profile was not written as %USERPROFILE%.");
        cleaned = Redact("Start failed: \"Q:\\Tools\\Invented App\\app.exe\" --token secret\napp.exe --password hidden\nwindow \"Invented Title - Notepad\" closed", names);
        Require(!cleaned.Contains("secret") && !cleaned.Contains("hidden") && !cleaned.Contains("Invented") && !cleaned.Contains("Notepad") && cleaned.Contains("failed"),
            "A command line or a quoted window title was left in the text of an error.");
        cleaned = Redact(@"Access denied for INVENTED-PC\Invented-User (S-1-5-21-1111111111-2222222222-3333333333-1001) and invented-user2", names);
        Require(cleaned == @"Access denied for <machine>\<user> (<sid>) and invented-user2", "An account, a computer name or a SID was left in the text of an error.");
        cleaned = Redact(@"at Invented.Run() in Q:\build\sources\Invented.cs:line 42", names);
        Require(cleaned == "at Invented.Run() in Invented.cs:line 42", "The folders of a source file were left in a stack frame.");

        var when = new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
        string first = Describe(new InvalidOperationException("Invented failure for \"Secret Window\"\n#entry forged"), names);
        Require(!first.Contains("Secret") && !first.Contains("\n#entry ") && first.Contains("InvalidOperationException") && first.StartsWith("HResult 0x"), "An error is not described by its type, HResult and cleaned message.");
        string second = Describe(new TimeoutException("Another invented failure"), names);
        string log = Add("", when, "0.0.1+invented", first);
        log = Add(log, when.AddMinutes(1), "0.0.1+invented", first);
        log = Add(log, when.AddMinutes(2), "0.0.1+invented", first);
        Require(Entries(log).Count == 1 && log.Contains("count=3") && log.Contains("first=2026-12-14T10:00:00.0000000+00:00") && log.Contains("last=2026-12-14T10:02:00.0000000+00:00"),
            "The same error in a row is not one entry with a counter.");
        log = Add(log, when.AddMinutes(3), "0.0.1+invented", second);
        log = Add(log, when.AddMinutes(4), "0.0.1+invented", first);
        Require(Entries(log).Count == 3 && log.Contains("count=3") && Entries(log)[2].Contains("count=1"), "An error that is not the last entry was merged into it.");
        Require(Entries("a legacy line\n\n" + log).Count == 4 && Entries("   \n").Count == 0, "A log of an older format is not read as one entry.");

        string report = Report("0.0.1+invented", "Windows 11 build 22621.1", "de", Entries(log).GetRange(1, 2), names);
        Require(report.StartsWith("NKS Task Manager 0.0.1+invented") && report.Contains("Windows: Windows 11 build 22621.1") && report.Contains("Language: de") && report.Contains("Last 2 error(s)")
            && report.Contains("TimeoutException") && !report.Contains("Secret"), "The report lacks the version, the Windows build, the language or the entries.");
        Require(Report(null, "x", "cs", [], names).Contains("No errors recorded.") && Report(null, "x", "cs", [@"old Q:\Profiles\invented\a"], names).Contains("%USERPROFILE%")
            && Report("v", "x", "cs", [new string('a', ReportLimit * 2)], names).Length <= ReportLimit, "The report of an empty log, an old entry or a huge entry is wrong.");

        string folder = Path.Combine(Path.GetTempPath(), "nks-crashlog-check-" + Guid.NewGuid().ToString("N"));
        try {
            Record(new InvalidOperationException("First \"Invented Title\""), folder, when, "0.0.1", names);
            Record(new InvalidOperationException("First \"Invented Title\""), folder, when.AddMinutes(1), "0.0.1", names);
            string path = Path.Combine(folder, FileName);
            Require(File.Exists(path) && Entries(File.ReadAllText(path)).Count == 1 && File.ReadAllText(path).Contains("count=2") && !File.ReadAllText(path).Contains("Invented Title"),
                "The log on disk does not hold one cleaned entry with a counter.");
            File.WriteAllText(path, new string('x', Limit + 1));
            Record(new TimeoutException("Second"), folder, when.AddMinutes(2), "0.0.1", names);
            Require(new FileInfo(path + ".1").Length == Limit + 1 && Entries(File.ReadAllText(path)).Count == 1 && File.ReadAllText(path).Contains("TimeoutException"), "A full log was not moved aside and started again.");
            File.WriteAllText(path, new string('y', Limit + 1));
            Record(new TimeoutException("Third"), folder, when.AddMinutes(3), "0.0.1", names);
            Require(File.ReadAllText(path + ".1").StartsWith('y') && !File.Exists(path + ".2"), "More than one older file of the log is kept.");
            Require(ReadEntries(folder, 5).Count == 2 && ReadEntries(folder, 1).Count == 1, "The entries of both files are not read.");
        } finally {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
