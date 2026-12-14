using System.Text;
using System.Text.RegularExpressions;

namespace NksTaskMgr.Mcp;

/// <summary>
/// What may leave the computer in an answer. Every string the tools write passes <see cref="Text"/>: paths under a user
/// profile become <c>%USERPROFILE%</c>, and addresses (IPv4, IPv6, MAC), security identifiers, GUIDs and the names of the computer and the account are replaced.
/// Fields that identify a person or a machine are never read into an answer in the first place: command lines, account
/// names, connections, serial numbers, window titles, notes and contents of handles.
/// </summary>
internal static partial class McpPrivacy
{
    internal const string Removed = "[removed]", Profile = "%USERPROFILE%";
    private static readonly string[] SharedProfiles = ["Public", "Default", "Default User", "All Users"];
    private static readonly string[] SensitiveFactWords = ["serial", "sériové", "seriove", "uuid", "guid", "address", "adresa", "ssid", "název sítě", "nazev site", "instance", "mac ", "token"];
    private static readonly string[] OwnProfiles = OwnProfileRoots();

    [GeneratedRegex(@"(?i)(?:\\\\\?\\)?(?:[A-Z]:|\\Device\\HarddiskVolume\d+|\\Device\\Volume\{[0-9a-f-]+\})\\(?:Users|Documents and Settings)\\([^\\/:*?""<>|\r\n]+)")]
    private static partial Regex ProfilePath();

    [GeneratedRegex(@"\b(?:25[0-5]|2[0-4]\d|1?\d?\d)(?:\.(?:25[0-5]|2[0-4]\d|1?\d?\d)){3}\b")]
    private static partial Regex Ipv4();

    [GeneratedRegex(@"\b[0-9A-Fa-f]{2}(?:[-:][0-9A-Fa-f]{2}){5}\b")]
    private static partial Regex Mac();

    [GeneratedRegex(@"\bS-1-\d+(?:-\d+){1,15}\b")]
    private static partial Regex Sid();

    [GeneratedRegex(@"\b[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\b")]
    private static partial Regex Guid();

    [GeneratedRegex(@"(?<![0-9A-Za-z:])[0-9A-Fa-f:]*:[0-9A-Fa-f:]*(?![0-9A-Za-z:])")]
    private static partial Regex ColonRun();

    private static string[] OwnProfileRoots()
    {
        var roots = new List<string>();
        foreach (string? value in new[] { Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetEnvironmentVariable("USERPROFILE") })
            if (!string.IsNullOrWhiteSpace(value) && value.Length > 3 && !roots.Contains(value.TrimEnd('\\'), StringComparer.OrdinalIgnoreCase)) roots.Add(value.TrimEnd('\\'));
        return [.. roots];
    }

    // A service or a program can carry the name of the computer or of the account in its own name. A name of one or two letters would hit ordinary text.
    private static readonly string[] OwnNames = new[] { Environment.MachineName, Environment.GetEnvironmentVariable("COMPUTERNAME") ?? "", Environment.UserName }
        .Where(name => name.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Adds names of a computer or an account for a self-test; the ones found in the environment stay.</summary>
    internal static string[] ExtraNames { get; set; } = [];

    private static bool WordPart(char letter) => char.IsLetterOrDigit(letter) || letter is '_' or '-';

    private static string WithoutNames(string text)
    {
        foreach (string name in OwnNames.Concat(ExtraNames)) {
            for (int at = text.IndexOf(name, StringComparison.OrdinalIgnoreCase); at >= 0; at = at >= text.Length ? -1 : text.IndexOf(name, at, StringComparison.OrdinalIgnoreCase)) {
                int end = at + name.Length;
                if (at > 0 && WordPart(text[at - 1]) || end < text.Length && WordPart(text[end])) { at = end; continue; }
                text = text[..at] + Removed + text[end..]; at += Removed.Length;
            }
        }
        return text;
    }

    /// <summary>Adds profile roots for a self-test; the roots found in the environment stay.</summary>
    internal static string[] ExtraProfiles { get; set; } = [];

    /// <summary>A path with the user profile folder, whoever's it is, written as %USERPROFILE%.</summary>
    internal static string Path(string path)
    {
        if (path.Length == 0) return path;
        foreach (string root in OwnProfiles.Concat(ExtraProfiles))
            if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && (path.Length == root.Length || path[root.Length] == '\\'))
                path = Profile + path[root.Length..];
        return ProfilePath().Replace(path, match => IsShared(match.Groups[1].Value) ? match.Value : Profile);
    }

    private static bool IsShared(string name) => SharedProfiles.Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>Free text with every kind of address and identifier replaced and profile paths masked.</summary>
    internal static string Text(string text)
    {
        if (text.Length == 0) return text;
        text = WithoutNames(Path(text));
        text = Sid().Replace(text, Removed);
        text = Guid().Replace(text, Removed);
        text = Mac().Replace(text, Removed);
        text = Ipv4().Replace(text, Removed);
        return ColonRun().Replace(text, match => IsIpv6(match.Value) ? Removed : match.Value);
    }

    private static bool IsIpv6(string run)
    {
        if (run.Length < 3) return false;
        int colons = 0;
        foreach (char letter in run) if (letter == ':') ++colons;
        bool compressed = run.Contains("::", StringComparison.Ordinal);
        if (!compressed && colons != 7) return false;
        foreach (string group in run.Split(':')) if (group.Length > 4) return false;
        return true;
    }

    /// <summary>The program of a command line without its arguments, with the profile masked; empty when there is none.</summary>
    internal static string Executable(string command)
    {
        string text = command.Trim();
        if (text.Length == 0) return "";
        string path;
        if (text[0] == '"') {
            int end = text.IndexOf('"', 1);
            path = end < 0 ? text[1..] : text[1..end];
        } else {
            int exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exe >= 0) path = text[..(exe + 4)];
            else {
                int space = text.IndexOf(' ');
                path = space < 0 ? text : text[..space];
            }
        }
        return Path(path.Trim());
    }

    /// <summary>The last segment of a path, with the NT, DOS and URL separators all accepted.</summary>
    internal static string FileName(string path)
    {
        int cut = path.AsSpan().LastIndexOfAny('\\', '/');
        return cut < 0 ? path : path[(cut + 1)..];
    }

    /// <summary>True for a hardware fact that names an address, a serial number or a network the computer joined.</summary>
    internal static bool SensitiveFact(string name)
    {
        string lower = name.ToLowerInvariant();
        foreach (string word in SensitiveFactWords) if (lower.Contains(word, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>Text of a client or a user entered string reduced to one short line.</summary>
    internal static string Line(string text, int limit)
    {
        var builder = new StringBuilder(Math.Min(text.Length, limit));
        foreach (char letter in text) {
            if (builder.Length >= limit) break;
            builder.Append(char.IsControl(letter) ? ' ' : letter);
        }
        return builder.ToString();
    }
}
