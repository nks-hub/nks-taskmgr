using System.Globalization;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

internal enum RuleEfficiency { Keep, On, Off }
internal enum RuleProblem { None, Name, Path, Publisher, Priority, Processors, NoAction, Own, Duplicate, Full, Unsaved }
internal enum RuleOutcome { Applied, Denied, Failed, Gone }
internal enum RuleVerdict { None, Chosen, PathUnreadable, PublisherUnverifiable }
internal enum RulePublisherState { Verified, None, Unverifiable }

/// <summary>Logical processors of one processor group as a bit mask.</summary>
internal readonly record struct RuleProcessors(ushort Group, ulong Mask);

/// <summary>Who signed a file: a verified publisher, a file without a valid signature, or a check that did not finish.</summary>
internal readonly record struct RulePublisher(RulePublisherState State, string Name);

/// <summary>What happened to the processes a rule was chosen for since the application started, and why the last one was not reached.</summary>
internal readonly record struct RuleCounts(int Applied, int Denied, int Failed, string LastReason);

/// <summary>
/// What Windows says of the rules file without opening it: whether the file is there, when it was last written and how
/// long it is. A look that failed for another reason than a missing file is not known.
/// </summary>
internal readonly record struct RuleFileStamp(bool Known, bool Exists, ulong Written, ulong Length);

/// <summary>
/// The lines of the rules file and the look at the file taken before they were read; unreadable when the file exists and
/// could not be read whole, so it must not be replaced.
/// </summary>
internal sealed record RuleFile(string[] Lines, bool Unreadable, RuleFileStamp Stamp = default);

/// <summary>
/// One rule for processes: the program it names and what it sets on a process of that program. An empty path or publisher
/// is not part of the condition; priority 0, affinity 0 and no CPU sets leave that setting alone. The id tells the rules
/// of one run apart and is not stored.
/// </summary>
internal sealed record ProcessRule(int Id, bool Enabled, string Name, string Path, string Publisher, uint Priority, RuleEfficiency Efficiency,
    ulong Affinity, RuleProcessors[] CpuSets)
{
    /// <summary>
    /// When the rule was created or last switched on, as a UTC file time. On its own the rule reaches only processes that
    /// started later; 0 is a rule without the mark, which reaches every process.
    /// </summary>
    internal ulong Since { get; init; }
    internal bool HasAction => Priority != 0 || Efficiency != RuleEfficiency.Keep || Affinity != 0 || CpuSets.Length > 0;
    /// <summary>A path outranks a name, and a publisher decides between two rules of the same kind.</summary>
    internal int Specificity => (Path.Length > 0 ? 2 : 0) + (Publisher.Length > 0 ? 1 : 0);
}

/// <summary>What rules are made of: the stored form of their texts, their file lines, the choice among them and their words for the user.</summary>
internal static partial class ProcessRules
{
    internal const int MaximumRules = 64, MaximumName = 255, MaximumPath = 520, MaximumPublisher = 128, MaximumGroups = 8, MaximumLine = 2048;
    /// <summary>More than the limits above can produce; a larger file is not one this application wrote.</summary>
    internal const long MaximumFileBytes = 256 * 1024;
    internal const string FileName = "rules.txt";
    /// <summary>Session key of the time up to which the last run of the application saw the processes, see <see cref="ProcessRuleEngine"/>.</summary>
    internal const string SessionKey = "rulesseen";
    private const string Header = "# NKS Task Manager process rules";
    private static readonly char[] ListSeparators = [',', ';', ' '];

    /// <summary>The priority classes a rule may set, with their words in the file. Realtime is not among them.</summary>
    internal static readonly (uint Value, string Word)[] Priorities = [(0x40, "idle"), (0x4000, "below"), (0x20, "normal"), (0x8000, "above"), (0x80, "high")];

    internal static bool PriorityAllowed(uint value) => Array.Exists(Priorities, priority => priority.Value == value);

    /// <summary>
    /// The file names of the application's own programs: its image and the helpers it starts from its folder. A process is
    /// told by its name alone, so no form of its path can hide one of them from the rules.
    /// </summary>
    internal static IReadOnlySet<string> ReadOwnNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Environment.ProcessPath is { } image) names.Add(Path.GetFileName(image));
        try { foreach (string helper in Directory.EnumerateFiles(AppContext.BaseDirectory, "nks-*.exe").Take(64)) names.Add(Path.GetFileName(helper)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return names;
    }

    internal static string SeenText(ulong time) => time.ToString(CultureInfo.InvariantCulture);

    /// <summary>Reads the session value of <see cref="SessionKey"/>; a missing or damaged one is no mark at all.</summary>
    internal static ulong ParseSeen(string? text) => ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ulong time) ? time : 0;

    private static bool HasControl(string text)
    {
        foreach (char letter in text) if (char.IsControl(letter)) return true;
        return false;
    }

    /// <summary>
    /// The file name a rule compares with the name of a process, or null when the text is not one file name.
    /// <paramref name="complete"/> adds .exe to a typed name without an extension.
    /// </summary>
    internal static string? NormalizeName(string text, bool complete)
    {
        string name = text.Trim().Trim('"').Trim();
        if (name.Length == 0 || name.AsSpan().IndexOfAny("\\/:*?\"<>|") >= 0 || HasControl(name) || name[^1] == '.') return null;
        if (complete && !name.Contains('.')) name += ".exe";
        return name.Length <= MaximumName ? name : null;
    }

    /// <summary>
    /// A full path in the form rules compare: backslashes, no doubled separators, no quotes and no \\?\ prefix.
    /// Empty for no path, null when the text is not the full path of a file.
    /// </summary>
    internal static string? NormalizePath(string text)
    {
        string path = text.Trim().Trim('"').Trim().Replace('/', '\\');
        if (path.Length == 0) return "";
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        bool share = path.StartsWith(@"\\", StringComparison.Ordinal);
        var clean = new StringBuilder(path.Length);
        if (share) clean.Append(@"\\");
        foreach (char letter in path.AsSpan(share ? 2 : 0)) {
            if (letter == '\\' && clean.Length > 0 && clean[^1] == '\\') continue;
            clean.Append(letter);
        }
        path = clean.ToString();
        bool drive = path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';
        // A second colon would name an alternate data stream.
        if (!drive && !(share && path.Length > 2) || path[^1] == '\\' || path.Length > MaximumPath || path.IndexOf(':', 2) >= 0
            || path.AsSpan().IndexOfAny("*?\"<>|") >= 0 || HasControl(path)) return null;
        return path;
    }

    internal static string? NormalizePublisher(string text)
    {
        string publisher = text.Trim();
        return publisher.Length <= MaximumPublisher && !HasControl(publisher) ? publisher : null;
    }

    /// <summary>
    /// The rule with its texts in the stored form, or null with the first thing that keeps it from being a rule.
    /// A rule without a name takes the file name of its path.
    /// </summary>
    internal static ProcessRule? Normalize(ProcessRule rule, bool complete, out RuleProblem problem)
    {
        problem = Shape(rule, complete, out var result);
        return problem == RuleProblem.None ? result : null;
    }

    private static RuleProblem Shape(ProcessRule rule, bool complete, out ProcessRule? result)
    {
        result = null;
        if (NormalizePath(rule.Path) is not { } path) return RuleProblem.Path;
        bool fromPath = rule.Name.Trim().Length == 0 && path.Length > 0;
        if (NormalizeName(fromPath ? path[(path.LastIndexOf('\\') + 1)..] : rule.Name, complete && !fromPath) is not { } name) return RuleProblem.Name;
        // The process list names a process by its image file, so a path to a file of another name could never match.
        if (path.Length > 0 && !path.EndsWith("\\" + name, StringComparison.OrdinalIgnoreCase)) return RuleProblem.Path;
        if (NormalizePublisher(rule.Publisher) is not { } publisher) return RuleProblem.Publisher;
        if (rule.Priority != 0 && !PriorityAllowed(rule.Priority) || !Enum.IsDefined(rule.Efficiency)) return RuleProblem.Priority;
        if (NormalizeSets(rule.CpuSets) is not { } sets) return RuleProblem.Processors;
        result = rule with { Name = name, Path = path, Publisher = publisher, CpuSets = sets };
        return result.HasAction ? RuleProblem.None : RuleProblem.NoAction;
    }

    private static RuleProcessors[]? NormalizeSets(RuleProcessors[] sets)
    {
        if (sets.Length > MaximumGroups) return null;
        var ordered = sets.OrderBy(set => set.Group).ToArray();
        for (int i = 0; i < ordered.Length; ++i)
            if (ordered[i].Mask == 0 || i > 0 && ordered[i].Group == ordered[i - 1].Group) return null;
        return ordered;
    }

    /// <summary>What keeps a normalized rule out of the list: it names the application itself, repeats a condition or finds the list full.</summary>
    internal static RuleProblem Problem(ProcessRule rule, IReadOnlyList<ProcessRule> existing, IReadOnlySet<string> ownNames)
    {
        if (ownNames.Contains(rule.Name)) return RuleProblem.Own;
        foreach (var other in existing) if (SameCondition(other, rule)) return RuleProblem.Duplicate;
        return existing.Count >= MaximumRules ? RuleProblem.Full : RuleProblem.None;
    }

    internal static bool SameCondition(ProcessRule first, ProcessRule second) => string.Equals(first.Name, second.Name, StringComparison.OrdinalIgnoreCase)
        && string.Equals(first.Path, second.Path, StringComparison.OrdinalIgnoreCase) && string.Equals(first.Publisher, second.Publisher, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The path Windows gives the file that a typed path leads to, through substituted drives, links and another letter
    /// case. That is the form the image path of a process has, so the two can be compared. Null when the file cannot be opened.
    /// </summary>
    internal static unsafe string? FinalPath(string path)
    {
        try {
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            char[] text = new char[32768];
            fixed (char* buffer = text) {
                uint length = GetFinalPathNameByHandle(file, buffer, (uint)text.Length, 0);
                return length > 0 && length < text.Length ? NormalizePath(new string(buffer, 0, (int)length)) : null;
            }
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW")]
    private static unsafe partial uint GetFinalPathNameByHandle(SafeFileHandle file, char* name, uint length, uint flags);

    /// <summary>
    /// Asks Windows by the path alone when a file was last written and how long it is. That is one query of the file's
    /// attributes: no handle is opened and nothing of the file is read.
    /// </summary>
    internal static RuleFileStamp Stamp(string path)
    {
        if (GetFileAttributesEx(path, 0, out var found))
            return new(true, true, (ulong)found.WrittenHigh << 32 | found.WrittenLow, (ulong)found.LengthHigh << 32 | found.LengthLow);
        // ERROR_FILE_NOT_FOUND and ERROR_PATH_NOT_FOUND: no such file is an answer as well.
        return System.Runtime.InteropServices.Marshal.GetLastPInvokeError() is 2 or 3 ? new(true, false, 0, 0) : default;
    }

    /// <summary>WIN32_FILE_ATTRIBUTE_DATA, each 64-bit value in the two halves Windows writes.</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct FileAttributeData
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh, LengthHigh, LengthLow;
    }

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll", EntryPoint = "GetFileAttributesExW", SetLastError = true,
        StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool GetFileAttributesEx(string name, int level, out FileAttributeData data);

    /// <summary>
    /// Reads a list of logical processors such as "0-3,6". With <paramref name="groups"/> an entry may name its processor
    /// group, as in "1:0-3". An empty text names no processor; a text that is not such a list gives null.
    /// </summary>
    internal static RuleProcessors[]? ParseProcessors(string text, bool groups)
    {
        static bool Cpu(string text, out int value) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value < 64;
        var masks = new SortedDictionary<ushort, ulong>();
        foreach (string entry in text.Split(ListSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            string range = entry; ushort group = 0;
            int colon = entry.IndexOf(':');
            if (colon >= 0) {
                if (!groups || !ushort.TryParse(entry[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out group)) return null;
                range = entry[(colon + 1)..];
            }
            int dash = range.IndexOf('-');
            if (!Cpu(dash < 0 ? range : range[..dash], out int first) || !Cpu(dash < 0 ? range : range[(dash + 1)..], out int last) || last < first) return null;
            ulong mask = masks.GetValueOrDefault(group);
            for (int cpu = first; cpu <= last; ++cpu) mask |= 1ul << cpu;
            masks[group] = mask;
        }
        return masks.Count > MaximumGroups ? null : masks.Select(pair => new RuleProcessors(pair.Key, pair.Value)).ToArray();
    }

    /// <summary>Writes processors the way <see cref="ParseProcessors"/> reads them.</summary>
    internal static string ProcessorsText(IReadOnlyList<RuleProcessors> sets)
    {
        var text = new StringBuilder();
        foreach (var set in sets)
            for (int cpu = 0; cpu < 64; ++cpu) {
                if ((set.Mask >> cpu & 1) == 0) continue;
                int last = cpu;
                while (last < 63 && (set.Mask >> (last + 1) & 1) != 0) ++last;
                if (text.Length > 0) text.Append(',');
                if (set.Group != 0) text.Append(set.Group.ToString(CultureInfo.InvariantCulture)).Append(':');
                text.Append(cpu.ToString(CultureInfo.InvariantCulture));
                if (last > cpu) text.Append('-').Append(last.ToString(CultureInfo.InvariantCulture));
                cpu = last;
            }
        return text.ToString();
    }

    /// <summary>The CPU set ids of the processors a rule names, or null when one of them is missing here or reserved for another process.</summary>
    internal static uint[]? CpuSetIds(IReadOnlyList<RuleProcessors> sets, IReadOnlyList<ProcessCpuSet> processors)
    {
        var ids = new List<uint>();
        foreach (var set in sets)
            for (int cpu = 0; cpu < 64; ++cpu) {
                if ((set.Mask >> cpu & 1) == 0) continue;
                ProcessCpuSet? found = null;
                foreach (var item in processors) if (item.Group == set.Group && item.LogicalProcessor == (uint)cpu) { found = item; break; }
                if (found is not { Available: true }) return null;
                ids.Add(found.Id);
            }
        ids.Sort();
        return ids.Count > 0 ? ids.ToArray() : null;
    }

    /// <summary>One rule as a line of the file: the word "rule", the switch, then tab-separated name=value fields.</summary>
    internal static string Line(ProcessRule rule)
    {
        var text = new StringBuilder("rule\t").Append(rule.Enabled ? "on" : "off").Append("\tname=").Append(rule.Name);
        if (rule.Path.Length > 0) text.Append("\tpath=").Append(rule.Path);
        if (rule.Publisher.Length > 0) text.Append("\tpublisher=").Append(rule.Publisher);
        if (rule.Priority != 0) text.Append("\tpriority=").Append(Array.Find(Priorities, priority => priority.Value == rule.Priority).Word);
        if (rule.Efficiency != RuleEfficiency.Keep) text.Append("\tefficiency=").Append(rule.Efficiency == RuleEfficiency.On ? "on" : "off");
        if (rule.Affinity != 0) text.Append("\taffinity=").Append(rule.Affinity.ToString("x", CultureInfo.InvariantCulture));
        if (rule.CpuSets.Length > 0)
            text.Append("\tsets=").AppendJoin(',', rule.CpuSets.Select(set => set.Group.ToString(CultureInfo.InvariantCulture) + ":" + set.Mask.ToString("x", CultureInfo.InvariantCulture)));
        if (rule.Since != 0) text.Append("\tsince=").Append(rule.Since.ToString("x", CultureInfo.InvariantCulture));
        return text.ToString();
    }

    /// <summary>Reads one line of the file; null for a line that is not a whole rule this version understands.</summary>
    internal static ProcessRule? ParseLine(string line)
    {
        static bool Hex(string text, out ulong value) => ulong.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value) && value != 0;
        if (line.Length > MaximumLine) return null;
        string[] fields = line.Split('\t');
        if (fields.Length < 4 || fields[0] != "rule" || fields[1] is not ("on" or "off")) return null;
        string name = "", path = "", publisher = "";
        uint priority = 0; var efficiency = RuleEfficiency.Keep; ulong affinity = 0, since = 0; var sets = new List<RuleProcessors>();
        int seen = 0;
        for (int i = 2; i < fields.Length; ++i) {
            int split = fields[i].IndexOf('='), bit;
            if (split <= 0 || split == fields[i].Length - 1) return null;
            string value = fields[i][(split + 1)..];
            switch (fields[i][..split]) {
                case "name": bit = 1; name = value; break;
                case "path": bit = 2; path = value; break;
                case "publisher": bit = 4; publisher = value; break;
                case "priority": bit = 8; priority = Array.Find(Priorities, known => known.Word == value).Value; if (priority == 0) return null; break;
                case "efficiency": bit = 16; if (value is not ("on" or "off")) return null; efficiency = value == "on" ? RuleEfficiency.On : RuleEfficiency.Off; break;
                case "affinity": bit = 32; if (!Hex(value, out affinity)) return null; break;
                case "sets":
                    bit = 64;
                    foreach (string set in value.Split(',')) {
                        int colon = set.IndexOf(':');
                        if (colon <= 0 || !ushort.TryParse(set[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out ushort group) || !Hex(set[(colon + 1)..], out ulong mask)) return null;
                        sets.Add(new(group, mask));
                    }
                    break;
                case "since": bit = 128; if (!Hex(value, out since)) return null; break;
                // A condition or a setting this version does not know would change what the rule means.
                default: return null;
            }
            if ((seen & bit) != 0) return null;
            seen |= bit;
        }
        return (seen & 1) == 0 ? null : Normalize(new(0, fields[1] == "on", name, path, publisher, priority, efficiency, affinity, [.. sets]) { Since = since }, false, out _);
    }

    /// <summary>Reads the lines of a rules file. A line that is not a rule is counted and skipped, the others are kept, up to the limit.</summary>
    internal static (List<ProcessRule> Rules, int Skipped) Parse(IEnumerable<string> lines, IReadOnlySet<string> ownNames)
    {
        var rules = new List<ProcessRule>();
        int skipped = 0;
        foreach (string line in lines) {
            if (line.Length == 0 || line[0] == '#') continue;
            if (ParseLine(line) is { } rule && Problem(rule, rules, ownNames) == RuleProblem.None) rules.Add(rule); else ++skipped;
        }
        return (rules, skipped);
    }

    internal static string Serialize(IEnumerable<ProcessRule> rules)
    {
        var text = new StringBuilder(Header).Append(Environment.NewLine);
        foreach (var rule in rules) text.Append(Line(rule)).Append(Environment.NewLine);
        return text.ToString();
    }

    /// <summary>The enabled rules for a program name, the most specific first; rules of the same kind keep the order of the list.</summary>
    internal static List<ProcessRule> Candidates(IReadOnlyList<ProcessRule> rules, string name)
    {
        var found = new List<ProcessRule>();
        foreach (var rule in rules) if (rule.Enabled && string.Equals(rule.Name, name, StringComparison.OrdinalIgnoreCase)) found.Add(rule);
        // An insertion sort keeps the list order among equals, which List.Sort does not promise.
        for (int i = 1; i < found.Count; ++i) {
            var rule = found[i]; int at = i;
            for (; at > 0 && found[at - 1].Specificity < rule.Specificity; --at) found[at] = found[at - 1];
            found[at] = rule;
        }
        return found;
    }

    /// <summary>True when the choice among the candidates depends on who signed the file at the path.</summary>
    internal static bool NeedsPublisher(IReadOnlyList<ProcessRule> candidates, string? path)
    {
        foreach (var rule in candidates) {
            if (path is null || rule.Path.Length == 0 && rule.Publisher.Length == 0) return false;
            if (rule.Path.Length == 0 || string.Equals(rule.Path, path, StringComparison.OrdinalIgnoreCase)) return rule.Publisher.Length > 0;
        }
        return false;
    }

    /// <summary>
    /// Picks the rule for one process from the candidates of its program name: the first, so the most specific, whose whole
    /// condition holds. A condition that cannot be checked stops the choice at its rule instead of handing the process to a
    /// less specific one. The path is normalized, null when it could not be read.
    /// </summary>
    internal static (ProcessRule? Rule, RuleVerdict Verdict) Choose(IReadOnlyList<ProcessRule> candidates, string? path, RulePublisher publisher)
    {
        foreach (var rule in candidates) {
            if (rule.Path.Length == 0 && rule.Publisher.Length == 0) return (rule, RuleVerdict.Chosen);
            if (path is null) return (rule, RuleVerdict.PathUnreadable);
            if (rule.Path.Length > 0 && !string.Equals(rule.Path, path, StringComparison.OrdinalIgnoreCase)) continue;
            if (rule.Publisher.Length == 0) return (rule, RuleVerdict.Chosen);
            if (publisher.State == RulePublisherState.Unverifiable) return (rule, RuleVerdict.PublisherUnverifiable);
            // Only a signature Windows trusts counts; anyone can sign a file with any name.
            if (publisher.State == RulePublisherState.Verified && string.Equals(publisher.Name.Trim(), rule.Publisher, StringComparison.OrdinalIgnoreCase)) return (rule, RuleVerdict.Chosen);
        }
        return (null, RuleVerdict.None);
    }

    /// <summary>
    /// What one answer of the actions helper means for a rule. A process that ended before the rule reached it is counted
    /// nowhere: there was nothing left to set.
    /// </summary>
    internal static (RuleOutcome Outcome, string Reason) Classify(ProcessActionResult result, ProcessActionCommand command)
    {
        if (result.Outcome == ProcessActionOutcome.Applied) return (RuleOutcome.Applied, "");
        // The helper answers a PID that no process has any more with ERROR_INVALID_PARAMETER.
        if (result.Outcome is ProcessActionOutcome.AlreadyExited or ProcessActionOutcome.IdentityChanged
            || result is { Outcome: ProcessActionOutcome.Refused, Reason: ProcessActionReason.IdentityUnverifiable, Error: 87 }) return (RuleOutcome.Gone, "");
        string reason = command == ProcessActionCommand.Affinity && result.Reason == ProcessActionReason.InvalidArgument
            ? Loc.T("Pravidlo jmenuje procesor, který tento proces použít nemůže.") : MainWindow.ActionResultText(result, command);
        return (result.Outcome == ProcessActionOutcome.Refused ? RuleOutcome.Denied : RuleOutcome.Failed, reason);
    }

    internal static string PriorityText(uint value) => value switch {
        0x40 => Loc.T("Nízká"), 0x4000 => Loc.T("Podprůměrná"), 0x20 => Loc.T("Normální"), 0x8000 => Loc.T("Nadprůměrná"), 0x80 => Loc.T("Vysoká"), _ => ""
    };

    /// <summary>The condition of a rule in one line: the program, then its path and publisher when the rule has them.</summary>
    internal static string ConditionText(ProcessRule rule) => rule.Name + (rule.Path.Length > 0 ? " · " + rule.Path : "")
        + (rule.Publisher.Length > 0 ? " · " + Loc.F("vydavatel {0}", rule.Publisher) : "");

    /// <summary>What a rule sets, in the order it is set.</summary>
    internal static string ActionText(ProcessRule rule)
    {
        var parts = new List<string>(4);
        if (rule.Efficiency != RuleEfficiency.Keep) parts.Add(rule.Efficiency == RuleEfficiency.On ? Loc.T("Režim efektivity: zapnout") : Loc.T("Režim efektivity: vypnout"));
        if (rule.Priority != 0) parts.Add(Loc.F("Priorita: {0}", PriorityText(rule.Priority)));
        if (rule.Affinity != 0) parts.Add(Loc.F("Spřažení: CPU {0}", ProcessorsText([new(0, rule.Affinity)])));
        if (rule.CpuSets.Length > 0) parts.Add(Loc.F("CPU sets: {0}", ProcessorsText(rule.CpuSets)));
        return string.Join(" · ", parts);
    }

    internal static string CountsText(RuleCounts counts) => Loc.F("Použito {0} · odmítnuto {1} · selhalo {2}", counts.Applied, counts.Denied, counts.Failed)
        + (counts.LastReason.Length > 0 ? " · " + counts.LastReason : "");

    /// <summary>
    /// True when a line of the list built for one rule shows the other as it is: the same rule of this run with the same
    /// words. A rule another copy of the application made again with another setting keeps its id, not its words.
    /// </summary>
    internal static bool SameLine(ProcessRule shown, ProcessRule current) => shown.Id == current.Id && ConditionText(shown) == ConditionText(current)
        && ActionText(shown) == ActionText(current);
}

/// <summary>
/// The user's rules and their file beside the session file: one rule per line. A line that is not a rule is skipped and the
/// others are kept. The file is read again before every change, so a change made by another copy of the application is kept.
/// A change that cannot be saved is taken back, so the list never shows what the next start would not. Like the session,
/// QA and diagnostic launches neither read nor write the file: their store has no reader and no writer, and its list lives
/// in memory until the application ends, where rules are added, switched and removed like in a stored one. A rule that is
/// added or switched on is marked with the time of <paramref name="now"/>, a UTC file time. UI thread only, except
/// <see cref="ReadFile"/>.
///
/// Two copies of the application may run at once, one of them as administrator, and both keep this file. A copy learns
/// of a change the other one saved from <see cref="Outdated"/>, which its owner asks once a second: the answer of
/// <paramref name="stamp"/> is compared with the one taken before the list was read. The owner then reads the file off the
/// UI thread and hands it to <see cref="Load"/>.
/// - A file that cannot be read at that moment leaves the rules at work and the remembered answer as it was, so the file
///   still reads as changed and is read again.
/// - A change of this copy's own forgets the remembered answer instead of asking for a new one, and the file is read
///   back. An answer asked after the write could belong to a file the other copy saved right after it, whose rules would
///   then never be read.
/// - Two changes that leave the file with the same length within one step of the file system's clock read as one; the
///   second one is found with the next change of the file.
/// </summary>
internal sealed class ProcessRuleStore(Func<RuleFile>? read, Func<string, bool>? write, Func<IReadOnlySet<string>> ownNames, Func<ulong> now,
    Func<RuleFileStamp>? stamp = null)
{
    private List<ProcessRule> rules = [];
    private int nextId = 1;
    // What Windows said of the file before the list was read from it; not known after a change of this copy's own.
    private RuleFileStamp seen;

    internal IReadOnlyList<ProcessRule> Rules => rules;
    /// <summary>Lines of the file that were not rules; they leave the file with the next saved change.</summary>
    internal int Skipped { get; private set; }
    /// <summary>True once the file was read, or found missing. A store without a file has nothing to wait for.</summary>
    internal bool Loaded { get; private set; } = read is null;
    /// <summary>True while the last read failed. The rules of the last good read stay at work and no change is saved.</summary>
    internal bool Unreadable { get; private set; }
    /// <summary>Counts the times the list was read or changed. A read made elsewhere is taken only if none happened meanwhile.</summary>
    internal int Revision { get; private set; }
    internal event Action? Changed;

    /// <summary>
    /// The store of one launch: on the rules file at <paramref name="file"/>, which <paramref name="write"/> replaces with
    /// a new text, or with null on no file at all.
    /// </summary>
    internal static ProcessRuleStore Open(string? file, Func<string, string, bool> write, Func<IReadOnlySet<string>> ownNames, Func<ulong> now)
        => file is null ? new(null, null, ownNames, now) : new(() => ReadFile(file), text => write(file, text), ownNames, now, () => ProcessRules.Stamp(file));

    /// <summary>
    /// True when the file is not the one the list was read from: another copy of the application saved a change, or this
    /// one did and has not read the file back. One query of the file's attributes; false when that query fails, for a
    /// store without a file and before the first read.
    /// </summary>
    internal bool Outdated() => Loaded && stamp is not null && stamp() is { Known: true } current && current != seen;

    /// <summary>
    /// Reads the file without parsing it; safe off the UI thread. The size is asked of the handle the text is read through
    /// and no more than that is read, so a link put in place of the file cannot make the application read without end.
    /// The file is looked at before it is read: one that changes in between reads as changed once more.
    /// </summary>
    internal static RuleFile ReadFile(string path)
    {
        var look = ProcessRules.Stamp(path);
        try {
            if (!File.Exists(path)) return new([], false, look);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length <= ProcessRules.MaximumFileBytes) {
                using var reader = new StreamReader(stream, Encoding.UTF8);
                // One more than the bytes of the file, so a file that grew meanwhile shows.
                var text = new char[(int)stream.Length + 1];
                int length = reader.ReadBlock(text, 0, text.Length);
                if (length < text.Length) {
                    var lines = new List<string>();
                    using var split = new StringReader(new string(text, 0, length));
                    while (split.ReadLine() is { } line) lines.Add(line);
                    return new([.. lines], false, look);
                }
            }
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return new([], true);
    }

    /// <summary>
    /// Takes a read made off the UI thread: at start, after one that failed, or of a file found changed.
    /// <paramref name="revision"/> is <see cref="Revision"/> at the moment the read began. A read that finishes after the
    /// list was read or changed here is dropped, since it may be older than the list.
    /// </summary>
    internal void Load(RuleFile file, int revision)
    {
        if (revision == Revision) Take(file);
    }

    private void Take(RuleFile file)
    {
        Unreadable = file.Unreadable;
        if (!file.Unreadable) {
            // A list without lines needs no look at the application's own programs, which costs a read of its folder.
            var (parsed, skipped) = file.Lines.Length == 0 ? ([], 0) : ProcessRules.Parse(file.Lines, ownNames());
            // A rule that was in the list before keeps its id, and with it its counts.
            for (int i = 0; i < parsed.Count; ++i) {
                var rule = parsed[i];
                parsed[i] = rule with { Id = rules.Find(known => ProcessRules.SameCondition(known, rule))?.Id ?? nextId++ };
            }
            rules = parsed; Skipped = skipped; Loaded = true; seen = file.Stamp; ++Revision;
        }
        Changed?.Invoke();
    }

    /// <summary>Adds a normalized rule and saves the file at once.</summary>
    internal RuleProblem Add(ProcessRule rule)
    {
        if (!Writable()) return RuleProblem.Unsaved;
        var problem = ProcessRules.Problem(rule, rules, ownNames());
        if (problem != RuleProblem.None) return problem;
        return Replace([.. rules, rule with { Id = nextId++, Since = now() }]) ? RuleProblem.None : RuleProblem.Unsaved;
    }

    internal bool Remove(int id) => Writable() && Replace(rules.Where(rule => rule.Id != id).ToList());

    /// <summary>
    /// Replaces the condition and the action of one rule and saves the file at once. The rule keeps its id, its counts and whether it is
    /// switched on; a new condition counts from this moment like a new rule. The condition may equal the old one but no other rule's.
    /// </summary>
    internal RuleProblem Update(int id, ProcessRule changed)
    {
        if (!Writable()) return RuleProblem.Unsaved;
        if (rules.Find(rule => rule.Id == id) is not { } old) return RuleProblem.Unsaved;
        var others = rules.Where(rule => rule.Id != id).ToList();
        var problem = ProcessRules.Problem(changed, others, ownNames());
        if (problem != RuleProblem.None) return problem;
        var next = rules.Select(rule => rule.Id != id ? rule
            : changed with { Id = id, Enabled = old.Enabled, Since = ProcessRules.SameCondition(old, changed) ? old.Since : now() }).ToList();
        return Replace(next) ? RuleProblem.None : RuleProblem.Unsaved;
    }

    /// <summary>
    /// Replaces the whole list with rules that were read and checked as a file's lines are, and saves the file at once. A rule whose condition
    /// was in the list keeps its id and with it its counts. False when the file could not be read or written; the list then stays as it was.
    /// </summary>
    internal bool ReplaceAll(IEnumerable<ProcessRule> imported)
    {
        if (!Writable()) return false;
        var next = new List<ProcessRule>();
        foreach (var rule in imported) next.Add(rule with { Id = rules.Find(known => ProcessRules.SameCondition(known, rule))?.Id ?? nextId++ });
        return Replace(next);
    }

    /// <summary>Switches a rule; one that is switched on counts from this moment, like a new one.</summary>
    internal bool SetEnabled(int id, bool enabled) => Writable() && Replace(rules.Select(rule => rule.Id != id ? rule
        : rule with { Enabled = enabled, Since = enabled && !rule.Enabled ? now() : rule.Since }).ToList());

    // Every change starts from the file as it is now: another copy of the application may have changed it, and saving over
    // a file that cannot be read would lose its rules. Without a file the list itself is what a change starts from.
    private bool Writable()
    {
        if (read is null) return true;
        Take(read());
        return !Unreadable;
    }

    private bool Replace(List<ProcessRule> next)
    {
        if (write is not null && !write(ProcessRules.Serialize(next))) return false;
        rules = next; Skipped = 0; seen = default; ++Revision;
        Changed?.Invoke();
        return true;
    }
}

/// <summary>What the engine asks of the system. Checks replace every member with an invented one.</summary>
/// <param name="Execute">Sends one request to the actions helper.</param>
/// <param name="ImagePath">Resolved image path of the exact process, and whether the process is gone.</param>
/// <param name="Publisher">Who signed the file at the path of the process.</param>
/// <param name="AboveStandardRights">
/// True for a process this copy must not change on its own, see <see cref="ProcessRuleEngine"/>; null for one that is gone.
/// </param>
/// <param name="OwnNames">File names of the application's own programs, which no rule may reach.</param>
/// <param name="Clock">Milliseconds that keep counting through sleep.</param>
/// <param name="Now">The time of day as a UTC file time, the scale of a process start.</param>
internal sealed record RuleHost(
    Func<ProcessActionsRequest, CancellationToken, Task<ProcessActionsBatch>> Execute,
    Func<ProcessKey, (string? Path, bool Gone)> ImagePath,
    Func<ProcessKey, string, CancellationToken, Task<RulePublisher>> Publisher,
    Func<ProcessKey, bool?> AboveStandardRights,
    Func<IReadOnlySet<string>> OwnNames,
    Func<long> Clock,
    Func<ulong> Now);

/// <summary>
/// Applies the rules to processes. Each process lifetime is looked at once, in the first process frame that contains it,
/// against the rules that are on at that moment. On its own a rule reaches only a process that started after the rule was
/// created or last switched on (<see cref="ProcessRule.Since"/>): the processes that ran at that moment are left to
/// <see cref="ApplyNow"/>, also after the application starts again, while a program that started before the application
/// did still gets the rules made before it.
///
/// The lifetimes are kept in memory, so the session keeps a mark (<see cref="SeenUntil"/>): the time of the last process
/// frame a run looked at, but never a time after the start of a process this run still owes its rule, be it one that
/// waits in the queue, one on its way to the helper or one dropped when the window closed. The next run leaves alone what
/// started before the mark: those processes have had their turn, and what the user set by hand since then stays. A
/// process whose rule was cut off gets it in the next run, and so does everything that started after it; setting the same
/// values twice changes nothing. A mark that lies in the future, of a rule or of the last run, was written by a clock
/// that has been set back since and tells nothing; it is not used, and a process may get its rule once more.
/// - The computer sleeps or the application is suspended before it ends: the mark saved last stays. It was taken with
///   the queue of that moment, so it does not lie after a process that still waited then.
/// - The session cannot be written, or the application ends without closing: the older mark stays, or none, and the next
///   run gives the processes that started since then their rule again.
/// - Nothing waits for the mark, so no time limit can end first. The helper may still carry out a request the closing
///   window stopped waiting for; its process then gets the rule once more in the next run.
///
/// The program name is compared on the UI thread; the path, the publisher and the requests to
/// the actions helper are the work of one background task at a time, so nothing here waits on the UI thread. The helper
/// keeps its own refusals (critical, protected, system and other-session targets), and they are counted as denied.
///
/// The engine never retries, and it has no time limit of its own; the helper client ends a request after five seconds.
/// - The computer sleeps in the middle: a request in flight runs into that limit and is counted as failed with the
///   client's text. Processes that started before the sleep and were not seen yet are seen in the first frame after it.
/// - The application is suspended or its refresh is paused: no frame arrives, so nothing is applied. A process that still
///   runs afterwards gets its rule in the next frame; one that started and ended meanwhile never does.
/// - The rules file cannot be written: the store takes the change back, so the engine keeps the rules of the file.
/// - The limit of a request ends first: the process is counted as failed and the change may have been made; the lifetime
///   stays looked at, so it is not tried again.
///
/// State and its lifetime: the lifetime last seen per PID lives until the PID is seen with another start, or until the
/// table outgrows the process list by <see cref="LifetimeSlack"/> and the PIDs that no longer run are dropped. Counts live
/// until their rule is removed or the application ends. A publisher is remembered per path for ten minutes. Queued
/// processes leave the queue when they are handled or when the window closes. The earliest start in the batch on its way
/// is kept until the batch is finished, and the earliest start among the processes dropped without their rule until the
/// application ends; both only hold the mark back.
///
/// A copy that runs as administrator beside programs with standard rights reads rules from a file those programs can
/// write. On its own it therefore changes only processes a standard copy could change as well; the rest is counted as
/// denied, and the user's own Apply now reaches them.
/// </summary>
internal sealed class ProcessRuleEngine(RuleHost host, uint ownPid, bool background = true) : IDisposable
{
    internal const int MaximumPending = 512, BatchTargets = 64, PublisherEntries = 256, LifetimeSlack = 8192;
    internal const long PublisherLifetimeMs = 10 * 60 * 1000;

    private readonly record struct Lifetime(ProcessKey Key, ulong Created);
    private readonly record struct Work(ProcessKey Key, ulong Created, string Name, int Forced);

    private readonly CancellationTokenSource closing = new();
    private readonly object sync = new();
    private readonly Queue<Work> pending = new();
    private readonly Dictionary<int, RuleCounts> counts = [];
    private readonly Dictionary<uint, Lifetime> lifetimes = [];
    private readonly HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (RulePublisher Publisher, long Until)> publishers = new(StringComparer.OrdinalIgnoreCase);
    private ProcessRule[] rules = [];
    private long lastProcessTime;
    private ulong seenUntil, previousRun;
    // The earliest start among the processes that wait for a rule on their own: in the batch on its way, and dropped for good.
    private ulong flying = ulong.MaxValue, dropped = ulong.MaxValue;
    private bool pumping, disposed, countsChanged;

    /// <summary>
    /// Ten seconds as file time: how far the mark stays behind a frame. A process that started that shortly before a
    /// frame was taken may be missing from it, so it rather gets its rule twice than never.
    /// </summary>
    internal const ulong SeenMargin = 100_000_000;

    /// <summary>
    /// The mark this run leaves for the next one, as a UTC file time: the time up to which it has looked at the processes,
    /// and no later than the start of the earliest process whose rule it has not finished. The mark of the last run until
    /// this one has looked at a frame.
    /// </summary>
    internal ulong SeenUntil
    {
        get {
            if (seenUntil == 0) return Volatile.Read(ref previousRun);
            lock (sync) return Math.Min(seenUntil, Math.Min(Earliest(pending), Math.Min(flying, dropped)));
        }
    }

    /// <summary>True while no task works on the queue.</summary>
    internal bool Idle
    {
        get { lock (sync) return !pumping; }
    }

    /// <summary>Takes the mark the last run of the application left in the session.</summary>
    internal void SetPreviousRun(ulong time) => Volatile.Write(ref previousRun, time);

    /// <summary>Raised after counts changed, on the background task or on the thread that fed the engine.</summary>
    internal event Action? Changed;

    /// <summary>How many PIDs the table of lifetimes holds.</summary>
    internal int Tracked => lifetimes.Count;

    /// <summary>Takes the current list. A rule that would raise a process to realtime is a programming error and throws.</summary>
    internal void SetRules(IReadOnlyList<ProcessRule> next)
    {
        var list = next.ToArray();
        if (Array.Exists(list, rule => rule.Priority != 0 && !ProcessRules.PriorityAllowed(rule.Priority)))
            throw new ArgumentException("A rule may only set a priority class below realtime.", nameof(next));
        names.Clear();
        foreach (var rule in list) if (rule.Enabled) names.Add(rule.Name);
        // The list changes under the lock of the counts, so a count that is just being added cannot outlive its rule.
        lock (sync) {
            foreach (int id in counts.Keys.Where(id => !Array.Exists(list, rule => rule.Id == id)).ToArray()) counts.Remove(id);
            Volatile.Write(ref rules, list);
        }
    }

    internal RuleCounts Counts(int id)
    {
        lock (sync) return counts.GetValueOrDefault(id, new(0, 0, 0, ""));
    }

    /// <summary>Feeds the model's process list once per new process frame.</summary>
    internal void Observe(MonitorModel model)
    {
        if (model.ProcessTime == lastProcessTime || model.Processes.Count == 0) return;
        lastProcessTime = model.ProcessTime;
        foreach (var row in model.Processes) See(row.Key, row.Name, row.Created100ns);
        // Runs only after thousands of PIDs have come and gone.
        if (lifetimes.Count > model.Processes.Count + LifetimeSlack) Forget(model.Processes.Select(row => row.Key.Pid));
        // The frame carries the time it was taken at in nanoseconds since 1970; file time counts from 1601.
        Mark(model.ProcessWallTimeUnixNs > 0 ? (ulong)(model.ProcessWallTimeUnixNs / 100) + 116_444_736_000_000_000 : host.Now());
        Pump(); Report();
    }

    /// <summary>Feeds one snapshot of the process list, taken at the given UTC file time.</summary>
    internal void Observe(IReadOnlyCollection<ProcessSeen> seen, ulong taken = 0)
    {
        foreach (var item in seen) See(item.Key, item.Name, item.Created100ns);
        if (lifetimes.Count > seen.Count + LifetimeSlack) Forget(seen.Select(item => item.Key.Pid));
        if (taken != 0) Mark(taken);
        Pump(); Report();
    }

    private void Mark(ulong taken) => seenUntil = taken > SeenMargin ? taken - SeenMargin : 0;

    /// <summary>
    /// Queues the rule for the processes of its program that run now and returns how many there are. The usual choice still
    /// decides: a process that a more specific rule wins is left to that rule.
    /// </summary>
    internal int ApplyNow(int id, IEnumerable<ProcessSeen> running)
    {
        if (Array.Find(Volatile.Read(ref rules), rule => rule.Id == id) is not { Enabled: true } rule) return 0;
        int queued = 0;
        foreach (var item in running) {
            if (item.Key.Pid is 0 or 4 || item.Key.Pid == ownPid || !string.Equals(item.Name, rule.Name, StringComparison.OrdinalIgnoreCase)) continue;
            Enqueue(new(item.Key, item.Created100ns, item.Name, id)); ++queued;
        }
        Pump(); Report();
        return queued;
    }

    public void Dispose()
    {
        lock (sync) {
            if (disposed) return;
            disposed = true;
            // What waits never gets its rule in this run.
            dropped = Math.Min(dropped, Earliest(pending));
            pending.Clear();
        }
        closing.Cancel();
    }

    /// <summary>The earliest start among the processes that wait for a rule on their own. Apply now is the user's to repeat.</summary>
    private static ulong Earliest(IEnumerable<Work> waiting)
    {
        ulong earliest = ulong.MaxValue;
        foreach (var work in waiting) if (work.Forced == 0 && work.Created < earliest) earliest = work.Created;
        return earliest;
    }

    private void See(in ProcessKey key, string name, ulong created)
    {
        if (lifetimes.TryGetValue(key.Pid, out var known) && (known.Created != 0 && known.Created == created || known.Key == key)) return;
        lifetimes[key.Pid] = new(key, created);
        if (names.Count == 0 || key.Pid is 0 or 4 || key.Pid == ownPid || !names.Contains(name)) return;
        // What started before the mark of the last run had its turn then. It is not queued, so every process queued here
        // is one this run owes a rule. A start that is not known goes on to be counted as not verifiable.
        if (created != 0 && Earlier(created, Volatile.Read(ref previousRun))) return;
        Enqueue(new(key, created, name, 0));
    }

    private void Forget(IEnumerable<uint> running)
    {
        var present = running.ToHashSet();
        foreach (uint pid in lifetimes.Keys.Where(pid => !present.Contains(pid)).ToArray()) lifetimes.Remove(pid);
    }

    private void Enqueue(Work work)
    {
        // The helper takes only a process whose identity it can verify.
        string? problem = work.Key.Boot.IsEmpty || work.Key.Kind is not (GenerationKind.CreationTime or GenerationKind.SequenceNumber)
            || work.Key.Generation == 0 || work.Created == 0 ? Loc.T("Identitu nelze ověřit.") : null;
        lock (sync) {
            if (disposed) {
                if (problem is null && work.Forced == 0) dropped = Math.Min(dropped, work.Created);
                return;
            }
            if (problem is null && pending.Count < MaximumPending) { pending.Enqueue(work); return; }
        }
        // Which rule would have won is not known yet, so the most specific rule of the program carries the count.
        var current = Volatile.Read(ref rules);
        var rule = work.Forced != 0 ? Array.Find(current, item => item.Id == work.Forced) : ProcessRules.Candidates(current, work.Name).FirstOrDefault();
        if (rule is not null) Count(rule.Id, RuleOutcome.Failed, problem ?? Loc.T("Příliš mnoho procesů najednou; na tento se pravidlo nepoužilo."));
    }

    private void Pump()
    {
        lock (sync) {
            if (pumping || disposed || pending.Count == 0) return;
            pumping = true;
        }
        if (!background) { DrainAsync().GetAwaiter().GetResult(); return; }
        _ = Task.Run(DrainAsync).ContinueWith(task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task DrainAsync()
    {
        bool running = true;
        try {
            var batch = new List<Work>(BatchTargets);
            while (true) {
                batch.Clear();
                lock (sync) {
                    // The batch before this one is finished.
                    flying = ulong.MaxValue;
                    while (!disposed && batch.Count < BatchTargets && pending.TryDequeue(out var work)) batch.Add(work);
                    // Decided under the lock that guards the queue, so a process queued right now starts the next task.
                    if (batch.Count == 0) { pumping = running = false; return; }
                    flying = Earliest(batch);
                }
                await ApplyAsync(batch, closing.Token).ConfigureAwait(false);
                Report();
            }
        } catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException) {
            // The window is closing; what was queued goes with it.
        } finally {
            // A batch that did not reach its end never gets its rules in this run.
            if (running) lock (sync) { pumping = false; dropped = Math.Min(dropped, flying); flying = ulong.MaxValue; }
            Report();
        }
    }

    private async Task ApplyAsync(List<Work> batch, CancellationToken cancellation)
    {
        var current = Volatile.Read(ref rules);
        var chosen = new List<(ProcessRule Rule, List<ProcessActionTarget> Targets)>();
        foreach (var work in batch) {
            if (await ChooseAsync(current, work, cancellation).ConfigureAwait(false) is not { } rule) continue;
            int at = chosen.FindIndex(item => item.Rule.Id == rule.Id);
            if (at < 0) { at = chosen.Count; chosen.Add((rule, [])); }
            // The helper refuses a request that names one process twice, as an automatic turn and Apply now together would.
            if (!chosen[at].Targets.Exists(target => target.Key.Pid == work.Key.Pid)) chosen[at].Targets.Add(new(work.Key, work.Created));
        }
        foreach (var (rule, targets) in chosen) await RunAsync(rule, targets, cancellation).ConfigureAwait(false);
    }

    private async Task<ProcessRule?> ChooseAsync(ProcessRule[] current, Work work, CancellationToken cancellation)
    {
        var candidates = ProcessRules.Candidates(current, work.Name);
        if (candidates.Count == 0 || host.OwnNames().Contains(work.Name)) return null;
        string? image = null; bool gone = false;
        // Rules by name alone need no look at the process; the helper tells what it is.
        if (candidates.Exists(rule => rule.Path.Length > 0 || rule.Publisher.Length > 0)) {
            try { (image, gone) = host.ImagePath(work.Key); }
            catch (NativeMonitorException) { }
        }
        if (gone) return null;
        string? path = image is not null && ProcessRules.NormalizePath(image) is { Length: > 0 } normalized ? normalized : null;
        var publisher = new RulePublisher(RulePublisherState.Unverifiable, "");
        if (ProcessRules.NeedsPublisher(candidates, path)) publisher = await PublisherAsync(work.Key, image!, path!, cancellation).ConfigureAwait(false);
        var (rule, verdict) = ProcessRules.Choose(candidates, path, publisher);
        if (rule is null || work.Forced != 0 && rule.Id != work.Forced) return null;
        if (work.Forced == 0 && Earlier(work.Created, rule.Since)) return null;
        bool? above = verdict == RuleVerdict.Chosen && work.Forced == 0 ? host.AboveStandardRights(work.Key) : false;
        if (above is null) return null;
        string? denied = verdict == RuleVerdict.PathUnreadable ? Loc.T("Windows nedovolil přečíst cestu k souboru procesu.")
            : above == true ? Loc.T("Proces má vyšší práva než běžné programy, pravidlo na něj použije jen tlačítko Použít teď.") : null;
        if (denied is not null) Count(rule.Id, RuleOutcome.Denied, denied);
        else if (verdict == RuleVerdict.PublisherUnverifiable) Count(rule.Id, RuleOutcome.Failed, Loc.T("Podpis souboru se nepodařilo ověřit."));
        return verdict == RuleVerdict.Chosen && denied is null ? rule : null;
    }

    /// <summary>True for a process that started before a mark. A mark in the future tells nothing.</summary>
    private bool Earlier(ulong created, ulong mark) => created < mark && mark <= host.Now();

    private async Task<RulePublisher> PublisherAsync(ProcessKey key, string image, string path, CancellationToken cancellation)
    {
        long now = host.Clock();
        if (publishers.TryGetValue(path, out var known) && now < known.Until) return known.Publisher;
        var read = await host.Publisher(key, image, cancellation).ConfigureAwait(false);
        // A check that did not finish is asked again for the next process.
        if (read.State == RulePublisherState.Unverifiable) return read;
        if (publishers.Count >= PublisherEntries) publishers.Clear();
        publishers[path] = (read, now + PublisherLifetimeMs);
        return read;
    }

    /// <summary>Sets what the rule names in a fixed order and stops for a process at the first step that is not confirmed.</summary>
    private async Task RunAsync(ProcessRule rule, List<ProcessActionTarget> targets, CancellationToken cancellation)
    {
        // Efficiency mode sets the priority class as well, so a priority of the rule goes after it.
        if (rule.Efficiency != RuleEfficiency.Keep)
            targets = await StepAsync(rule, new(ProcessActionCommand.Efficiency, [.. targets], rule.Efficiency == RuleEfficiency.On ? 1ul : 0ul), cancellation).ConfigureAwait(false);
        if (rule.Priority != 0 && targets.Count > 0)
            targets = await StepAsync(rule, new(ProcessActionCommand.Priority, [.. targets], rule.Priority), cancellation).ConfigureAwait(false);
        if (rule.Affinity != 0) {
            var kept = new List<ProcessActionTarget>(targets.Count);
            // The helper takes one process per affinity request and refuses a process that spans processor groups.
            foreach (var target in targets) kept.AddRange(await StepAsync(rule, new(ProcessActionCommand.Affinity, [target], rule.Affinity), cancellation).ConfigureAwait(false));
            targets = kept;
        }
        if (rule.CpuSets.Length > 0) {
            var kept = new List<ProcessActionTarget>(targets.Count);
            foreach (var target in targets) if (await CpuSetsAsync(rule, target, cancellation).ConfigureAwait(false)) kept.Add(target);
            targets = kept;
        }
        for (int i = 0; i < targets.Count; ++i) Count(rule.Id, RuleOutcome.Applied, "");
    }

    /// <summary>Sends one request and returns the processes it was confirmed for; the others are counted.</summary>
    private async Task<List<ProcessActionTarget>> StepAsync(ProcessRule rule, ProcessActionsRequest request, CancellationToken cancellation)
    {
        var kept = new List<ProcessActionTarget>(request.Targets.Length);
        if (await RequestAsync(rule, request, ProcessActionFrame.Results, cancellation).ConfigureAwait(false) is not { } batch) return kept;
        for (int i = 0; i < batch.Results.Length; ++i) {
            var (outcome, reason) = ProcessRules.Classify(batch.Results[i], request.Command);
            if (outcome == RuleOutcome.Applied) kept.Add(request.Targets[i]); else Count(rule.Id, outcome, reason);
        }
        return kept;
    }

    /// <summary>Reads the CPU sets of one process, finds the processors of the rule among them and sets them as its default.</summary>
    private async Task<bool> CpuSetsAsync(ProcessRule rule, ProcessActionTarget target, CancellationToken cancellation)
    {
        if (await RequestAsync(rule, new(ProcessActionCommand.QueryCpuSets, [target]), ProcessActionFrame.CpuSets, cancellation).ConfigureAwait(false) is not { } query) return false;
        if (query.Results[0].Outcome != ProcessActionOutcome.Inspected) {
            var (outcome, reason) = ProcessRules.Classify(query.Results[0], ProcessActionCommand.QueryCpuSets);
            Count(rule.Id, outcome, reason); return false;
        }
        if (query.CpuSets is not { Valid: true } snapshot || ProcessRules.CpuSetIds(rule.CpuSets, snapshot.Processors) is not { } ids) {
            Count(rule.Id, RuleOutcome.Failed, Loc.T("Pravidlo jmenuje procesor, který tento proces použít nemůže.")); return false;
        }
        var request = new ProcessActionsRequest(ProcessActionCommand.CpuSets, [target]) { CpuSets = new(snapshot.Baseline, ids) };
        if (await RequestAsync(rule, request, ProcessActionFrame.CpuSets, cancellation).ConfigureAwait(false) is not { } set) return false;
        var (result, why) = ProcessRules.Classify(set.Results[0], ProcessActionCommand.CpuSets);
        if (result != RuleOutcome.Applied) Count(rule.Id, result, why);
        return result == RuleOutcome.Applied;
    }

    /// <summary>The answer to one request, or null after every process of the request was counted as failed.</summary>
    private async Task<ProcessActionsBatch?> RequestAsync(ProcessRule rule, ProcessActionsRequest request, ProcessActionFrame frame, CancellationToken cancellation)
    {
        string problem;
        try {
            var batch = await host.Execute(request, cancellation).ConfigureAwait(false);
            if (batch.Frame == frame && batch.Results.Length == request.Targets.Length) return batch;
            problem = batch.Accepted ? Loc.T("Výsledek není známý. Akce se mohla provést.") : Loc.T("Pracovník požadavek nepřijal; akce nebyla provedena.");
        } catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or ArgumentException) { problem = error.Message; }
        for (int i = 0; i < request.Targets.Length; ++i) Count(rule.Id, RuleOutcome.Failed, problem);
        return null;
    }

    private void Count(int id, RuleOutcome outcome, string reason)
    {
        if (outcome == RuleOutcome.Gone) return;
        lock (sync) {
            if (!Array.Exists(rules, rule => rule.Id == id)) return;
            var now = counts.GetValueOrDefault(id, new(0, 0, 0, ""));
            counts[id] = outcome switch {
                RuleOutcome.Applied => now with { Applied = now.Applied + 1 },
                RuleOutcome.Denied => now with { Denied = now.Denied + 1, LastReason = reason },
                _ => now with { Failed = now.Failed + 1, LastReason = reason }
            };
            countsChanged = true;
        }
    }

    private void Report()
    {
        bool changed;
        lock (sync) { changed = countsChanged; countsChanged = false; }
        if (changed) Changed?.Invoke();
    }
}

internal static partial class ProcessFacts
{
    /// <summary>
    /// True when this process has the only token of its user: an administrator without User Account Control, or a
    /// standard user. False for the elevated half of a split token, and when the token cannot be read.
    /// </summary>
    internal static bool HasUndividedToken()
    {
        if (!OpenProcessToken(new SafeProcessHandle(-1, false), 8, out var token)) return false;
        // TokenElevationType: 1 is the default token, 2 the full and 3 the limited half of a split one.
        using (token) return GetTokenInformation(token, 18, out uint type, 4, out _) && type == 1;
    }
}
