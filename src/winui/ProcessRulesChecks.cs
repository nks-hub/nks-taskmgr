using System.Text;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

internal static partial class ProcessRules
{
    private const string CheckPath = @"C:\Apps\Demo\demo.exe", OtherPath = @"D:\Tools\demo.exe";

    /// <summary>Checks the rules without a window, a file or a real process: every answer of the system is an invented one.</summary>
    internal static void Check()
    {
        IReadOnlySet<string> own = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "nks-gui.exe", "nks-helper.exe" };
        CheckForms(own); CheckChoice(); CheckFile(own); CheckDisk(own); CheckCopies(own); CheckEngine(own); CheckBackground(own); CheckClosing(own);
    }

    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    private static ProcessRule Rule(int id, string name, string path = "", string publisher = "", uint priority = 0x40)
        => Normalize(new(id, true, name, path, publisher, priority, RuleEfficiency.Keep, 0, []), true, out _) ?? throw new InvalidOperationException("The rule of a check is not a rule: " + name);

    private static ProcessCpuSet Cpu(uint id, uint group, uint cpu, uint flags = 0) => new(id, group, cpu, cpu, 0, 0, 0, flags);

    private static void CheckForms(IReadOnlySet<string> own)
    {
        Require(NormalizeName(" Demo.EXE ", true) == "Demo.EXE" && NormalizeName("\"demo\"", true) == "demo.exe" && NormalizeName("demo", false) == "demo"
            && NormalizeName("demo.tool", true) == "demo.tool" && NormalizeName("", true) is null && NormalizeName(@"C:\demo.exe", true) is null
            && NormalizeName("de*mo.exe", true) is null && NormalizeName("demo.", true) is null && NormalizeName("a\tb.exe", true) is null
            && NormalizeName(new string('n', MaximumName - 4), true)?.Length == MaximumName && NormalizeName(new string('n', MaximumName - 3), true) is null,
            "A program name was not brought to its stored form, or a text that is not a file name was taken.");
        Require(NormalizePath("") == "" && NormalizePath("  ") == "" && NormalizePath("\"c:/apps//Demo\\demo.exe\" ") == @"c:\apps\Demo\demo.exe"
            && NormalizePath(@"\\?\C:\Apps\Demo\demo.exe") == CheckPath && NormalizePath(@"\\?\UNC\server\share\demo.exe") == @"\\server\share\demo.exe"
            && NormalizePath(@"\\server\\share\demo.exe") == @"\\server\share\demo.exe", "A path was not brought to its stored form.");
        foreach (string text in new[] { "demo.exe", @"C:\", @"C:demo.exe", @"C:\Apps\demo.exe:stream", @"C:\Apps\de?mo.exe", @"C:\Apps\Demo\", @"\\", "C:\\a\tb.exe",
            @"C:\" + new string('p', MaximumPath) })
            Require(NormalizePath(text) is null, "A text that is not the full path of a file was taken as one: " + text);
        Require(NormalizePublisher("  Demo Works ") == "Demo Works" && NormalizePublisher("") == "" && NormalizePublisher("a\nb") is null
            && NormalizePublisher(new string('p', MaximumPublisher + 1)) is null, "A publisher was not trimmed, or one that cannot be stored was taken.");

        Require(ParseProcessors("", false) is { Length: 0 } && ParseProcessors("0-3, 6", false) is [{ Group: 0, Mask: 0x4f }]
            && ParseProcessors("63", false) is [{ Mask: 0x8000000000000000 }] && ParseProcessors("1:0-1;0:2 1:4", true) is [{ Group: 0, Mask: 4 }, { Group: 1, Mask: 0x13 }],
            "A list of processors was not read.");
        foreach (string text in new[] { "64", "3-1", "a", "0-", "-1", "+1", "1-2-3", "0:1:2", "x:0" })
            Require(ParseProcessors(text, true) is null, "A text that is not a list of processors was read as one: " + text);
        Require(ParseProcessors("1:0", false) is null && ParseProcessors(string.Join(',', Enumerable.Range(0, MaximumGroups + 1).Select(group => group + ":0")), true) is null
            && ParseProcessors(string.Join(',', Enumerable.Range(0, MaximumGroups).Select(group => group + ":0")), true) is { Length: MaximumGroups },
            "An affinity took a processor group, or a rule took more groups than it may hold.");
        Require(ProcessorsText(ParseProcessors("6,0-3,1:8-9,1:0", true)!) == "0-3,6,1:0,1:8-9" && ProcessorsText([]) == "" && ProcessorsText([new(0, ulong.MaxValue)]) == "0-63",
            "Processors were not written the way they are read.");
        var machine = new[] { Cpu(256, 0, 0), Cpu(257, 0, 1), Cpu(258, 0, 2, 2), Cpu(300, 1, 0) };
        Require(CpuSetIds([new(0, 3), new(1, 1)], machine) is [256, 257, 300] && CpuSetIds([new(0, 4)], machine) is null && CpuSetIds([new(0, 8)], machine) is null
            && CpuSetIds([new(2, 1)], machine) is null && CpuSetIds([], machine) is null, "The processors of a rule were not found among the CPU sets, or a missing or reserved one was taken.");

        var draft = new ProcessRule(0, true, "demo", "", "", 0x40, RuleEfficiency.Keep, 0, []);
        Require(Normalize(draft, true, out var none) is { Name: "demo.exe", Path: "", Publisher: "" } && none == RuleProblem.None
            && Normalize(draft with { Name = "", Path = "c:/apps/demo//Demo.EXE" }, true, out _) is { Name: "Demo.EXE", Path: @"c:\apps\demo\Demo.EXE" }
            && Normalize(draft with { Name = "", Path = @"C:\Apps\demo" }, true, out _) is { Name: "demo" }
            && Normalize(draft with { Name = "DEMO.exe", Path = CheckPath, Publisher = " Demo Works " }, true, out _) is { Name: "DEMO.exe", Publisher: "Demo Works" }
            && Normalize(draft with { Priority = 0, CpuSets = [new(1, 1), new(0, 2)] }, true, out _) is { CpuSets: [{ Group: 0 }, { Group: 1 }] }
            && Normalize(draft with { Priority = 0, Efficiency = RuleEfficiency.Off }, true, out _) is not null && Normalize(draft with { Priority = 0, Affinity = 1 }, true, out _) is not null,
            "A rule was not brought to its stored form.");
        foreach (var (rule, expected) in new (ProcessRule, RuleProblem)[] {
            (draft with { Name = "" }, RuleProblem.Name), (draft with { Name = @"C:\demo.exe" }, RuleProblem.Name), (draft with { Path = "demo.exe" }, RuleProblem.Path),
            (draft with { Path = @"C:\Apps\Demo\other.exe" }, RuleProblem.Path), (draft with { Publisher = "a\nb" }, RuleProblem.Publisher),
            (draft with { Priority = 0x100 }, RuleProblem.Priority), (draft with { Priority = 0x41 }, RuleProblem.Priority), (draft with { Efficiency = (RuleEfficiency)7 }, RuleProblem.Priority),
            (draft with { CpuSets = [new(0, 0)] }, RuleProblem.Processors), (draft with { CpuSets = [new(1, 1), new(1, 2)] }, RuleProblem.Processors),
            (draft with { CpuSets = [.. Enumerable.Range(0, MaximumGroups + 1).Select(group => new RuleProcessors((ushort)group, 1))] }, RuleProblem.Processors),
            (draft with { Priority = 0 }, RuleProblem.NoAction) })
            Require(Normalize(rule, true, out var found) is null && found == expected, "A draft that is not a rule was taken, or refused for another reason: " + expected);
        Require(!PriorityAllowed(0x100) && !PriorityAllowed(0) && Priorities.All(priority => PriorityAllowed(priority.Value) && PriorityText(priority.Value).Length > 0)
            && Priorities.Select(priority => priority.Word).Distinct().Count() == Priorities.Length, "A rule may set the realtime priority, or a priority lacks its word.");

        var sixtyFour = Enumerable.Range(0, MaximumRules).Select(index => Rule(0, "p" + index)).ToArray();
        // A program with a name of the application's own is refused wherever it runs from.
        Require(Problem(Rule(0, "nks-helper.exe"), [], own) == RuleProblem.Own && Problem(Rule(0, "NKS-GUI.EXE", @"D:\Tools\NKS-GUI.EXE"), [], own) == RuleProblem.Own
            && Problem(Rule(0, "DEMO.EXE"), [Rule(0, "demo")], own) == RuleProblem.Duplicate && Problem(Rule(0, "demo", CheckPath), [Rule(0, "demo")], own) == RuleProblem.None
            && Problem(Rule(0, "demo", publisher: "DEMO WORKS"), [Rule(0, "demo", publisher: "Demo Works")], own) == RuleProblem.Duplicate
            && Problem(Rule(0, "demo"), sixtyFour, own) == RuleProblem.Full && Problem(Rule(0, "demo"), sixtyFour[1..], own) == RuleProblem.None,
            "A rule for the application itself, a repeated condition or a rule past the limit was let into the list.");
    }

    private static void CheckChoice()
    {
        var byName = Rule(1, "demo"); var byPublisher = Rule(2, "DEMO.exe", publisher: " Demo Works "); var byPath = Rule(3, "", "c:/apps/demo//demo.exe");
        var byBoth = Rule(4, "demo.exe", CheckPath, "demo works"); var off = Rule(5, "demo.exe", OtherPath) with { Enabled = false }; var foreign = Rule(6, "other.exe");
        var twin = Rule(7, "demo", @"C:\Other\demo.exe");
        var candidates = Candidates([byName, foreign, byPublisher, off, byPath, twin, byBoth], "Demo.exe");
        Require(candidates.Select(rule => rule.Id).SequenceEqual([4, 3, 7, 2, 1]) && Candidates([byName, foreign], "other.EXE") is [{ Id: 6 }] && Candidates([off], "demo.exe").Count == 0,
            "The rules of a program were not ordered from the most specific one, or one that is off or of another program was among them.");
        var signed = new RulePublisher(RulePublisherState.Verified, "DEMO WORKS"); var unsigned = new RulePublisher(RulePublisherState.None, "");
        var unknown = new RulePublisher(RulePublisherState.Unverifiable, "");
        Require(Choose(candidates, NormalizePath(@"C:\APPS\DEMO\DEMO.EXE"), signed) == (byBoth, RuleVerdict.Chosen) && Choose(candidates, CheckPath, unsigned) == (byPath, RuleVerdict.Chosen)
            && Choose(candidates, CheckPath, new(RulePublisherState.Verified, "Other Works")).Rule == byPath && Choose(candidates, OtherPath, signed).Rule == byPublisher
            && Choose(candidates, OtherPath, unsigned).Rule == byName && Choose(candidates, OtherPath, new(RulePublisherState.Verified, "Other Works")).Rule == byName
            && Choose(candidates, @"C:\Other\demo.exe", signed).Rule == twin,
            "The most specific rule did not win: a path stands above a name and a publisher decides between rules of the same kind.");
        // A name signed by anyone is not a publisher; only a signature Windows trusts is.
        Require(Choose([byPublisher], OtherPath, new(RulePublisherState.None, "Demo Works")) == (null, RuleVerdict.None) && Choose([byPath], OtherPath, signed) == (null, RuleVerdict.None)
            && Choose([], CheckPath, signed) == (null, RuleVerdict.None), "A rule whose condition does not hold was chosen.");
        Require(Choose(candidates, null, signed) == (byBoth, RuleVerdict.PathUnreadable) && Choose(candidates, CheckPath, unknown) == (byBoth, RuleVerdict.PublisherUnverifiable)
            && Choose(candidates, OtherPath, unknown) == (byPublisher, RuleVerdict.PublisherUnverifiable) && Choose([byName], null, unknown) == (byName, RuleVerdict.Chosen),
            "A condition that could not be checked handed the process to a less specific rule, or kept a rule without one from it.");
        Require(NeedsPublisher(candidates, CheckPath) && NeedsPublisher(candidates, OtherPath) && !NeedsPublisher(candidates, null) && !NeedsPublisher([byPath, byPublisher, byName], CheckPath)
            && NeedsPublisher([byPath, byPublisher, byName], OtherPath) && !NeedsPublisher([byName], CheckPath) && !NeedsPublisher([], CheckPath),
            "The publisher is read when no rule asks for it, or is not read when the choice depends on it.");
    }

    private static void CheckFile(IReadOnlySet<string> own)
    {
        var full = Normalize(new(0, false, "demo.exe", CheckPath, "Demo Works", 0x8000, RuleEfficiency.Off, 0xf0, [new(1, 3), new(0, 0x8000000000000001)]) { Since = 0x1dc0de }, true, out _)!;
        string line = Line(full);
        Require(line == "rule\toff\tname=demo.exe\tpath=" + CheckPath + "\tpublisher=Demo Works\tpriority=above\tefficiency=off\taffinity=f0\tsets=0:8000000000000001,1:3\tsince=1dc0de"
            && ParseLine(line) is { Enabled: false, Priority: 0x8000, Efficiency: RuleEfficiency.Off, Affinity: 0xf0, CpuSets: [{ Group: 0 }, { Group: 1, Mask: 3 }], Since: 0x1dc0de } back
            && Line(back) == line && ParseLine(Line(Rule(0, "demo"))) is { Since: 0 },
            "A rule did not survive its line of the file.");
        string good = Line(Rule(0, "demo"));
        string saved = Serialize([Rule(0, "demo"), full, Rule(0, "other.exe", publisher: "Demo Works")]);
        var (loaded, lost) = Parse(saved.Split(Environment.NewLine), own);
        Require(good == "rule\ton\tname=demo.exe\tpriority=idle" && saved.StartsWith('#') && lost == 0 && loaded.Count == 3 && Serialize(loaded) == saved, "The rules did not survive a round trip through the file.");

        string[] lines = ["", "# note", "garbage", "rule", "rule\ton", "rule\ton\tpriority=idle", "rule\tyes\tname=a.exe\tpriority=idle", good, "rule\ton\tname=b.exe",
            "rule\ton\tname=c.exe\tpriority=realtime", "rule\ton\tname=c.exe\tpriority=256", "rule\ton\tname=d.exe\tpriority=idle\tpriority=high",
            "rule\ton\tname=e.exe\tpriority=idle\twindow=Demo", "rule\ton\tname=f.exe\taffinity=0", "rule\ton\tname=f.exe\taffinity=xyz", "rule\ton\tname=g.exe\tsets=0:0",
            "rule\ton\tname=g.exe\tsets=1", "rule\ton\tname=h.exe\tpath=h.exe\tpriority=idle", "rule\ton\tname=\tpriority=idle", "rule\ton\tname=nks-helper.exe\tpriority=idle",
            good.ToUpperInvariant(), "rule\toff\tname=DEMO.EXE\tefficiency=on", "rule\ton\tname=j.exe\tpriority=idle\tsince=zz", "rule\ton\tname=j.exe\tpriority=idle\tsince=0", "rule\ton\tname=i.exe\tpriority=idle\tpublisher=" + new string('p', MaximumLine),
            "rule\toff\tname=z.exe\tefficiency=on\taffinity=3\tsets=0:3"];
        var (kept, skipped) = Parse(lines, own);
        Require(kept is [{ Name: "demo.exe", Enabled: true, Priority: 0x40 }, { Name: "z.exe", Enabled: false, Efficiency: RuleEfficiency.On, Affinity: 3, CpuSets: [{ Mask: 3 }] }]
            && skipped == lines.Length - 4, "A damaged line was not skipped, or took a rule beside it away.");
        var many = Parse(Enumerable.Range(0, MaximumRules + 5).Select(index => "rule\ton\tname=p" + index + ".exe\tpriority=idle"), own);
        Require(many.Rules.Count == MaximumRules && many.Skipped == 5, "The file gave more rules than the list may hold.");
        // The longest texts a rule may hold, in letters of three bytes each.
        var largest = Enumerable.Range(0, MaximumRules).Select(index => Normalize(new(0, true, "",
            @"C:\" + new string('€', MaximumPath - MaximumName - 4) + "\\" + new string('€', MaximumName - 6) + index.ToString("00") + ".exe", new string('€', MaximumPublisher),
            0x4000, RuleEfficiency.On, ulong.MaxValue, [.. Enumerable.Range(0, MaximumGroups).Select(group => new RuleProcessors((ushort)(65000 + group), ulong.MaxValue))]) { Since = ulong.MaxValue },
            true, out _)
            ?? throw new InvalidOperationException("The largest rule is not a rule.")).ToArray();
        string largestFile = Serialize(largest);
        Require(largest.All(rule => rule.Name.Length == MaximumName && rule.Path.Length == MaximumPath && Line(rule).Length <= MaximumLine)
            && Encoding.UTF8.GetByteCount(largestFile) <= MaximumFileBytes && Parse(largestFile.Split(Environment.NewLine), own) is { Skipped: 0, Rules.Count: MaximumRules },
            "The largest list of rules does not fit the limits of its file.");

        string disk = string.Join(Environment.NewLine, good, "garbage", ""); bool writable = true, readable = true; int writes = 0, changes = 0; ulong time = 500;
        string[] Lines() => disk.Split(Environment.NewLine);
        var store = new ProcessRuleStore(() => new(readable ? Lines() : [], !readable), text => { ++writes; if (writable) disk = text; return writable; }, () => own, () => time);
        store.Changed += () => ++changes;
        int began = store.Revision;
        store.Load(new(Lines(), false), began);
        // A read that began before the list was read must not replace it.
        store.Load(new([], false), began);
        Require(store.Loaded && !store.Unreadable && store.Rules is [{ Name: "demo.exe", Id: > 0 }] && store.Skipped == 1 && changes == 1 && writes == 0,
            "The lines read at start did not become the list.");
        int first = store.Rules[0].Id;
        Require(store.Add(Rule(0, "other")) == RuleProblem.None && store.Rules is [{ Since: 0 }, { Since: 500 }] && store.Rules[0].Id == first && store.Rules[1].Id != first && store.Skipped == 0
            && disk == Serialize(store.Rules) && changes > 1 && store.Add(Rule(0, "OTHER.exe")) == RuleProblem.Duplicate && store.Add(Rule(0, "nks-helper.exe")) == RuleProblem.Own
            && writes == 1 && store.Rules.Count == 2, "A new rule was not saved at once, or one that may not join the list was.");
        int second = store.Rules[1].Id;
        writable = false;
        Require(store.Add(Rule(0, "third")) == RuleProblem.Unsaved && !store.SetEnabled(first, false) && !store.Remove(second) && store.Rules is [{ Enabled: true }, { Enabled: true }]
            && store.Rules[1].Id == second && disk == Serialize(store.Rules), "A change that could not be saved stayed in the list.");
        writable = true;
        Require(store.SetEnabled(first, false) && store.Rules[0] is { Enabled: false } switched && switched.Id == first && store.Remove(second)
            && Parse(Lines(), own).Rules is [{ Enabled: false, Name: "demo.exe", Since: 0 }], "Switching or removing a rule did not reach the file.");
        time = 700;
        bool on = store.SetEnabled(first, true);
        time = 800;
        Require(on && store.Rules[0] is { Enabled: true, Since: 700 } && store.SetEnabled(first, true) && store.Rules[0].Since == 700
            && Parse(Lines(), own).Rules is [{ Enabled: true, Since: 700 }], "A rule that is switched on does not count from that moment, or one that was on already does.");
        // Another copy of the application switched the first rule off and added one meanwhile; a change here starts from its file.
        disk = Serialize([store.Rules[0] with { Enabled = false }, Rule(0, "foreign") with { Since = 900 }]);
        Require(store.Add(Rule(0, "mine")) == RuleProblem.None
            && store.Rules is [{ Name: "demo.exe", Enabled: false }, { Name: "foreign.exe", Since: 900 }, { Name: "mine.exe", Since: 800 }] && store.Rules[0].Id == first
            && store.Rules.Select(rule => rule.Id).Distinct().Count() == 3 && disk == Serialize(store.Rules),
            "A change overwrote what another copy of the application had saved, or a rule lost its id.");
        for (int i = store.Rules.Count; i < MaximumRules; ++i) Require(store.Add(Rule(0, "p" + i)) == RuleProblem.None, "A rule within the limit was refused.");
        Require(store.Add(Rule(0, "last")) == RuleProblem.Full && store.Rules.Count == MaximumRules, "The list took more rules than it may hold.");

        string other = "kept";
        var locked = new ProcessRuleStore(() => new(readable ? other.Split(Environment.NewLine) : [], !readable), text => { other = text; return true; }, () => own, () => time);
        readable = false; locked.Load(new([], true), locked.Revision);
        Require(locked.Unreadable && !locked.Loaded && locked.Add(Rule(0, "demo")) == RuleProblem.Unsaved && !locked.Remove(1) && locked.Rules.Count == 0 && other == "kept",
            "A file that could not be read was replaced.");
        readable = true;
        Require(locked.Add(Rule(0, "demo")) == RuleProblem.None && !locked.Unreadable && locked.Loaded && locked.Rules.Count == 1 && other == Serialize(locked.Rules),
            "A file that can be read again still blocks the rules.");
        // A file that another program holds for a moment refuses the change and leaves the rules at work.
        readable = false;
        Require(locked.Add(Rule(0, "second")) == RuleProblem.Unsaved && locked.Unreadable && locked.Loaded && locked.Rules is [{ Name: "demo.exe" }],
            "A file that could not be read for a moment took the rules at work away.");
        readable = true;
        locked.Load(new(other.Split(Environment.NewLine), false), locked.Revision);
        Require(!locked.Unreadable && locked.Rules is [{ Name: "demo.exe" }], "A later read did not bring the rules back.");

        // A QA or diagnostic launch has no file. Its list lives in memory, and every change starts from that list.
        bool touched = false;
        var unstored = ProcessRuleStore.Open(null, (_, _) => touched = true, () => own, () => time);
        int shown = 0;
        unstored.Changed += () => ++shown;
        Require(unstored.Loaded && !unstored.Unreadable && unstored.Rules.Count == 0 && unstored.Add(Rule(0, "first")) == RuleProblem.None
            && unstored.Add(Rule(0, "second")) == RuleProblem.None && unstored.Rules is [{ Name: "first.exe", Since: 800 }, { Name: "second.exe", Enabled: true }]
            && unstored.Rules[0].Id != unstored.Rules[1].Id && shown == 2, "A rule added without a file took the rules before it away.");
        int stays = unstored.Rules[0].Id, turned = unstored.Rules[1].Id;
        time = 900;
        Require(unstored.SetEnabled(turned, false) && unstored.Rules is [{ Name: "first.exe", Enabled: true }, { Name: "second.exe", Enabled: false }]
            && unstored.SetEnabled(turned, true) && unstored.Rules[1] is { Enabled: true, Since: 900 } && unstored.Rules[0].Id == stays && unstored.Rules[1].Id == turned
            && unstored.Add(Rule(0, "FIRST.exe")) == RuleProblem.Duplicate && unstored.Add(Rule(0, "nks-helper.exe")) == RuleProblem.Own,
            "A rule switched without a file took the other rules away, or a rule that may not join the list was taken.");
        Require(unstored.Remove(stays) && unstored.Rules is [{ Name: "second.exe" }] && unstored.Rules[0].Id == turned, "A rule removed without a file took another rule with it.");
        for (int i = unstored.Rules.Count; i < MaximumRules; ++i) Require(unstored.Add(Rule(0, "m" + i)) == RuleProblem.None, "A rule within the limit was refused without a file.");
        Require(unstored.Add(Rule(0, "last")) == RuleProblem.Full && unstored.Rules.Count == MaximumRules && unstored.Skipped == 0 && !touched,
            "A list without a file took more rules than it may hold, or a file was written for it.");

        // The other running copy of the application saves a change: the file is no longer the one the list was read from.
        string shared = Serialize([Rule(0, "demo"), Rule(0, "gone")]); var look = new RuleFileStamp(true, true, 1, (ulong)shared.Length); bool held = false, still = false; int looks = 0;
        RuleFile Shared() => held ? new([], true) : new(shared.Split(Environment.NewLine), false, look);
        // A file saved twice within one step of the file system's clock, with the same length, looks the same both times.
        void Save(string text) { shared = text; if (!still) look = new(true, true, look.Written + 1, (ulong)text.Length); }
        var watched = new ProcessRuleStore(Shared, text => { Save(text); return true; }, () => own, () => time, () => { ++looks; return look; });
        Require(!watched.Outdated() && looks == 0, "A list that was not read yet asked for its file.");
        watched.Load(Shared(), watched.Revision);
        int demo = watched.Rules[0].Id, gone = watched.Rules[1].Id;
        Require(!watched.Outdated() && !watched.Outdated() && looks == 2 && watched.Rules.Count == 2, "A file that did not change reads as changed, or each look is not one question.");
        Save(Serialize([Rule(0, "demo"), Rule(0, "fresh") with { Since = 950 }]));
        held = true;
        Require(watched.Outdated(), "A file the other copy saved does not read as changed.");
        watched.Load(Shared(), watched.Revision);
        Require(watched.Unreadable && watched.Outdated() && watched.Rules is [{ Name: "demo.exe" }, { Name: "gone.exe" }] && watched.Rules[1].Id == gone,
            "A changed file that could not be read took the rules at work away, or is not read again.");
        held = false;
        watched.Load(Shared(), watched.Revision);
        Require(!watched.Unreadable && !watched.Outdated() && watched.Rules is [{ Name: "demo.exe" }, { Name: "fresh.exe", Since: 950 }] && watched.Rules[0].Id == demo
            && watched.Rules[1].Id != gone, "The change the other copy saved did not become the list, or a rule that stayed lost its id.");
        var answer = look;
        look = default;
        Require(!watched.Outdated(), "A look at the file that failed reads as a change.");
        look = answer;
        // A change of this copy's own is read back, whatever the file looks like, and a read that began before it is dropped.
        int before = watched.Revision; var early = Shared();
        still = true;
        Require(watched.SetEnabled(demo, false) && watched.Outdated(), "The file this copy saved is not read back.");
        still = false;
        watched.Load(early, before);
        Require(watched.Rules[0] is { Enabled: false } && watched.Outdated(), "A read that began before a change replaced it.");
        watched.Load(Shared(), watched.Revision);
        Require(!watched.Outdated() && watched.Rules is [{ Name: "demo.exe", Enabled: false }, { Name: "fresh.exe" }] && watched.Rules[0].Id == demo, "The file this copy saved was not read back as it is.");
        Require(SameLine(Rule(1, "demo"), Rule(1, "demo") with { Enabled = false, Since = 5 }) && !SameLine(Rule(1, "demo"), Rule(2, "demo"))
            && !SameLine(Rule(1, "demo"), Rule(1, "demo", priority: 0x80)) && !SameLine(Rule(1, "demo"), Rule(1, "demo", CheckPath)),
            "A line of the list is kept for a rule that reads differently, or built again for one that was only switched.");

        Require(ParseSeen(SeenText(133_000_000_000_000_000)) == 133_000_000_000_000_000 && SeenText(7) == "7" && ParseSeen(null) == 0 && ParseSeen("") == 0 && ParseSeen("-1") == 0
            && ParseSeen("1x") == 0 && ParseSeen(" 5") == 0, "The time the last run looked at the processes did not survive the session, or a damaged one was taken.");
    }

    /// <summary>The reader of the file and the resolver of a typed path, on a folder of their own under the temporary one.</summary>
    private static void CheckDisk(IReadOnlySet<string> own)
    {
        string folder = Path.Combine(Path.GetTempPath(), "nks-rules-check-" + Environment.ProcessId + "-" + Environment.TickCount64);
        Directory.CreateDirectory(folder);
        try {
            string file = Path.Combine(folder, FileName);
            Require(ProcessRuleStore.ReadFile(file) is { Unreadable: false, Lines.Length: 0 }, "A missing rules file is not an empty list.");
            var listed = new[] { Rule(0, "demo"), Rule(0, "", CheckPath, "Žluťoučký kůň") };
            File.WriteAllText(file, "# note\r\n" + Line(listed[0]) + "\n\n" + Line(listed[1]), new UTF8Encoding(true));
            var read = ProcessRuleStore.ReadFile(file);
            Require(!read.Unreadable && read.Lines is ["# note", _, "", _] && Parse(read.Lines, own) is { Skipped: 0, Rules: [{ Name: "demo.exe" }, { Publisher: "Žluťoučký kůň" }] },
                "A file with a byte order mark and mixed line ends was not read.");
            using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Require(ProcessRuleStore.ReadFile(file) is { Unreadable: true, Lines.Length: 0 }, "A file that another program holds was read as an empty list.");
            File.WriteAllText(file, new string('#', (int)MaximumFileBytes + 1));
            Require(ProcessRuleStore.ReadFile(file) is { Unreadable: true }, "A file over the limit was read.");
            File.WriteAllText(Path.Combine(folder, "Demo.exe"), "");
            Require(FinalPath(Path.Combine(folder.ToUpperInvariant(), "DEMO.EXE")) is { } final && final.EndsWith(@"\Demo.exe", StringComparison.Ordinal) && NormalizePath(final) == final
                && FinalPath(Path.Combine(folder, "missing.exe")) is null, "A typed path was not resolved to the name Windows gives its file.");
        } finally { Directory.Delete(folder, true); }
    }

    /// <summary>
    /// Two copies of the application on one rules file, in a folder of their own under the temporary one: what one saves,
    /// the other finds by a look at the file and hands to its engine.
    /// </summary>
    private static void CheckCopies(IReadOnlySet<string> own)
    {
        static ProcessSeen Seen(uint pid, string name) => new(new(new(1, 2), pid, GenerationKind.CreationTime, 200), 0, name, 200);
        string folder = Path.Combine(Path.GetTempPath(), "nks-rules-copies-" + Environment.ProcessId + "-" + Environment.TickCount64);
        Directory.CreateDirectory(folder);
        try {
            string file = Path.Combine(folder, FileName);
            var sent = new List<string>();
            var host = new RuleHost((request, cancellation) => {
                sent.Add(string.Join(',', request.Targets.Select(target => target.Key.Pid)));
                return Task.FromResult(new ProcessActionsBatch(request.Command, ProcessActionFrame.Results, 0,
                    [.. request.Targets.Select(target => new ProcessActionResult(target, target.Created100ns, ProcessActionOutcome.Applied, ProcessActionReason.None, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0))],
                    DateTimeOffset.UnixEpoch) { Accepted = true });
            }, key => (CheckPath, false), (key, image, cancellation) => Task.FromResult(new RulePublisher(RulePublisherState.None, "")), key => false, () => own, () => 0, () => 1_000_000);
            using var engine = new ProcessRuleEngine(host, 4242, background: false);
            var here = ProcessRuleStore.Open(file, SettingsFile.Write, () => own, () => 100);
            var there = ProcessRuleStore.Open(file, SettingsFile.Write, () => own, () => 100);
            here.Changed += () => engine.SetRules(here.Rules);
            void Read(ProcessRuleStore store) => store.Load(ProcessRuleStore.ReadFile(file), store.Revision);

            Require(Stamp(file) == new RuleFileStamp(true, false, 0, 0) && !here.Outdated(), "A missing rules file was not told to be missing.");
            Read(here); Read(there);
            Require(here.Loaded && !here.Outdated() && !there.Outdated(), "A file that is still missing reads as changed.");
            Require(there.Add(Rule(0, "kept")) == RuleProblem.None && there.Add(Rule(0, "removed")) == RuleProblem.None && here.Outdated() && here.Rules.Count == 0,
                "The first rules the other copy saved do not read as a change.");
            Require(Stamp(file) is { Known: true, Exists: true } told && told.Length == (ulong)new FileInfo(file).Length
                && told.Written == (ulong)File.GetLastWriteTimeUtc(file).ToFileTimeUtc(), "The look at the file tells another length or time than the file has.");
            Read(here);
            engine.Observe([Seen(100, "kept.exe"), Seen(104, "removed.exe")]);
            int kept = here.Rules[0].Id, removed = here.Rules[1].Id;
            Require(!here.Outdated() && here.Rules is [{ Name: "kept.exe" }, { Name: "removed.exe" }] && sent is ["100", "104"] && engine.Counts(removed).Applied == 1,
                "The rules the other copy saved were not read, or not applied.");

            // The other copy removes the rule for one program and adds a rule for another, while a third program holds the file.
            Require(there.Remove(there.Rules[1].Id) && there.Add(Rule(0, "added")) == RuleProblem.None && here.Outdated(), "A change the other copy saved does not read as one.");
            using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) {
                Read(here);
                Require(here.Unreadable && here.Outdated() && here.Rules is [{ Name: "kept.exe" }, { Name: "removed.exe" }], "A changed file that is held took the rules at work away, or is not read again.");
            }
            Read(here);
            Require(!here.Unreadable && !here.Outdated() && here.Rules is [{ Name: "kept.exe" }, { Name: "added.exe" }] && here.Rules[0].Id == kept
                && engine.Counts(kept) == new RuleCounts(1, 0, 0, "") && engine.Counts(removed) == new RuleCounts(0, 0, 0, ""),
                "The change the other copy saved did not reach the list, a rule that stayed lost its counts, or a removed one kept them.");
            engine.Observe([Seen(100, "kept.exe"), Seen(104, "removed.exe"), Seen(108, "removed.exe"), Seen(112, "added.exe")]);
            Require(sent is ["100", "104", "112"] && engine.Counts(here.Rules[1].Id).Applied == 1, "A removed rule was applied in the next snapshot, or the new rule was not.");

            // A change of this copy's own is read back by both copies; the text saved again at another time is a change as well.
            Require(here.SetEnabled(kept, false) && here.Outdated() && there.Outdated(), "The file this copy saved is not read back.");
            Read(here); Read(there);
            Require(!here.Outdated() && !there.Outdated() && there.Rules is [{ Name: "kept.exe", Enabled: false }, { Name: "added.exe" }] && here.Rules[0].Id == kept,
                "The two copies do not hold the same list after each read the file.");
            File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddSeconds(2));
            Require(here.Outdated(), "A file written at another time with the same length does not read as changed.");
            Read(here);
            int began = here.Revision; var early = ProcessRuleStore.ReadFile(file);
            Require(!here.Outdated() && here.Add(Rule(0, "late")) == RuleProblem.None, "A rule was not added to a file read a moment ago.");
            here.Load(early, began);
            Require(here.Rules is [_, _, { Name: "late.exe" }] && here.Outdated(), "A read that began before a change of this copy's own replaced it.");
            File.Delete(file);
            Require(there.Outdated(), "A file that was removed does not read as changed.");
            Read(there);
            Require(!there.Unreadable && !there.Outdated() && there.Rules.Count == 0, "A file that was removed is not an empty list.");
        } finally { Directory.Delete(folder, true); }
    }

    /// <summary>The engine with its own background task, as the application runs it: frames arrive while requests are on their way.</summary>
    private static void CheckBackground(IReadOnlySet<string> own)
    {
        int sent = 0;
        using var done = new ManualResetEventSlim();
        var host = new RuleHost(async (request, cancellation) => {
            await Task.Yield();
            Interlocked.Add(ref sent, request.Targets.Length);
            return new ProcessActionsBatch(request.Command, ProcessActionFrame.Results, 0,
                [.. request.Targets.Select(target => new ProcessActionResult(target, target.Created100ns, ProcessActionOutcome.Applied, ProcessActionReason.None, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0))],
                DateTimeOffset.UnixEpoch) { Accepted = true };
        }, key => (CheckPath, false), (key, image, cancellation) => Task.FromResult(new RulePublisher(RulePublisherState.None, "")), key => false, () => own, () => 0, () => 1_000_000);
        using var engine = new ProcessRuleEngine(host, 4242);
        engine.SetRules([Rule(1, "demo")]);
        engine.Changed += () => { if (engine.Counts(1).Applied == 300) done.Set(); };
        var running = new List<ProcessSeen>();
        for (int frame = 0; frame < 3; ++frame) {
            for (int i = 0; i < 100; ++i) running.Add(new(new(new(1, 2), (uint)(1000 + 4 * running.Count), GenerationKind.CreationTime, 7), 0, "demo.exe", 7));
            engine.Observe(running);
        }
        Require(done.Wait(5000) && engine.Counts(1) == new RuleCounts(300, 0, 0, "") && Volatile.Read(ref sent) == 300,
            "The engine on its background task lost a process, sent one twice or did not report its counts.");
    }

    /// <summary>
    /// The window closes in the middle of a batch whose helper does not answer. The mark the run leaves for the next one
    /// must not lie after the start of a process whose rule was cut off or still waited.
    /// </summary>
    private static void CheckClosing(IReadOnlySet<string> own)
    {
        const ulong last = 1_000_000_000, first = 2_000_000_000, taken = 9_000_000_000, now = 10_000_000_000, frame = taken - ProcessRuleEngine.SeenMargin;
        static ProcessSeen Seen(int index, ulong created, string name = "demo.exe") => new(new(new(1, 2), (uint)(1000 + 4 * index), GenerationKind.CreationTime, created), 0, name, created);
        static ProcessActionsBatch Applied(ProcessActionsRequest request) => new(request.Command, ProcessActionFrame.Results, 0,
            [.. request.Targets.Select(target => new ProcessActionResult(target, target.Created100ns, ProcessActionOutcome.Applied, ProcessActionReason.None, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0))],
            DateTimeOffset.UnixEpoch) { Accepted = true };
        static async Task<ProcessActionsBatch> Silent(ManualResetEventSlim asked, ProcessActionsRequest request, CancellationToken cancellation)
        {
            asked.Set();
            await Task.Delay(Timeout.Infinite, cancellation).ConfigureAwait(false);
            return Applied(request);
        }
        RuleHost Host(Func<ProcessActionsRequest, CancellationToken, Task<ProcessActionsBatch>> execute) => new(execute, key => (CheckPath, false),
            (key, image, cancellation) => Task.FromResult(new RulePublisher(RulePublisherState.None, "")), key => false, () => own, () => 0, () => now);

        // The first frame after a start finds a hundred processes of the program. One batch is on its way to the helper, the
        // rest waits behind it; the one that started first is in the batch, then behind it. One more ran before the last run ended.
        foreach (bool behind in new[] { false, true }) {
            using var asked = new ManualResetEventSlim();
            var engine = new ProcessRuleEngine(Host((request, cancellation) => Silent(asked, request, cancellation)), 4242);
            engine.SetRules([Rule(1, "demo")]);
            engine.SetPreviousRun(last);
            var running = Enumerable.Range(0, 100).Select(index => Seen(index, first + (ulong)(behind ? 99 - index : index))).Append(Seen(100, last - 1)).ToArray();
            engine.Observe(running, taken);
            Require(asked.Wait(5000) && !engine.Idle, "The engine did not send its first batch, or does not tell that it is at work.");
            ulong waiting = engine.SeenUntil;
            engine.Dispose();
            ulong closed = engine.SeenUntil;
            Require(SpinWait.SpinUntil(() => engine.Idle, 5000), "The engine did not stop when the window closed.");
            Require(waiting == first && closed == first && engine.SeenUntil == first && engine.Counts(1) == new RuleCounts(0, 0, 0, ""),
                "The mark of a run lies after the start of a process whose rule was not finished: " + waiting + ", " + closed + ", " + engine.SeenUntil);
            // The next run takes that mark: each of them gets its rule, and what the run before had looked at stays alone.
            var sent = new List<uint>();
            using var next = new ProcessRuleEngine(Host((request, cancellation) => { sent.AddRange(request.Targets.Select(target => target.Key.Pid)); return Task.FromResult(Applied(request)); }),
                4242, background: false);
            next.SetRules([Rule(1, "demo")]);
            next.SetPreviousRun(closed);
            next.Observe(running, taken + 1);
            Require(sent.Count == 100 && sent.Distinct().Count() == 100 && !sent.Contains(1400) && next.Counts(1).Applied == 100 && next.SeenUntil == frame + 1,
                "A process whose rule was cut off when the window closed did not get it in the next run, or a run that finished its work keeps its mark back.");
        }

        // Apply now is the user's to repeat, so a process it was cut off for does not hold the mark back. A process that is
        // seen after the window closed gets no rule in this run and does.
        using var pressed = new ManualResetEventSlim();
        var manual = new ProcessRuleEngine(Host((request, cancellation) => Silent(pressed, request, cancellation)), 4242);
        manual.SetRules([Rule(1, "demo")]);
        manual.Observe([Seen(0, first, "other.exe")], taken);
        Require(manual.ApplyNow(1, [Seen(1, first)]) == 1 && pressed.Wait(5000) && manual.SeenUntil == frame, "Apply now on its way holds the mark of the run back.");
        manual.Dispose();
        Require(SpinWait.SpinUntil(() => manual.Idle, 5000) && manual.SeenUntil == frame, "Apply now that was cut off holds the mark of the run back.");
        manual.Observe([Seen(2, first + 7)], taken + 5);
        Require(manual.SeenUntil == first + 7, "A process seen after the window closed does not hold the mark back.");
    }

    private static void CheckEngine(IReadOnlySet<string> own)
    {
        static ProcessKey Key(uint pid, ulong created) => new(new(1, 2), pid, GenerationKind.CreationTime, created);
        static ProcessSeen Seen(uint pid, ulong created = 1, string name = "demo.exe") => new(Key(pid, created), 0, name, created);
        static bool Refused(Action act) { try { act(); } catch (ArgumentException) { return true; } return false; }
        static ProcessActionResult Answer(ProcessActionOutcome outcome, ProcessActionReason reason = ProcessActionReason.None, uint error = 0)
            => new(new(Key(1, 1), 1), 1, outcome, reason, error, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        string unusable = Loc.T("Pravidlo jmenuje procesor, který tento proces použít nemůže.");
        Require(Classify(Answer(ProcessActionOutcome.Applied), ProcessActionCommand.Priority) == (RuleOutcome.Applied, "")
            && Classify(Answer(ProcessActionOutcome.AlreadyExited), ProcessActionCommand.Priority).Outcome == RuleOutcome.Gone
            && Classify(Answer(ProcessActionOutcome.IdentityChanged), ProcessActionCommand.Efficiency).Outcome == RuleOutcome.Gone
            && Classify(Answer(ProcessActionOutcome.Refused, ProcessActionReason.IdentityUnverifiable, 87), ProcessActionCommand.Priority).Outcome == RuleOutcome.Gone
            && Classify(Answer(ProcessActionOutcome.Refused, ProcessActionReason.IdentityUnverifiable, 5), ProcessActionCommand.Priority).Outcome == RuleOutcome.Denied
            && Classify(Answer(ProcessActionOutcome.Refused, ProcessActionReason.Critical, 5), ProcessActionCommand.Priority) is (RuleOutcome.Denied, var critical)
            && critical.Contains(Loc.T("Kritický proces systému."), StringComparison.Ordinal)
            && Classify(Answer(ProcessActionOutcome.Unverified, ProcessActionReason.ReadbackMismatch), ProcessActionCommand.Priority).Outcome == RuleOutcome.Failed
            && Classify(Answer(ProcessActionOutcome.Error, error: 5), ProcessActionCommand.Efficiency).Outcome == RuleOutcome.Failed
            && Classify(Answer(ProcessActionOutcome.Unsupported), ProcessActionCommand.Affinity).Outcome == RuleOutcome.Failed
            && Classify(Answer(ProcessActionOutcome.Refused, ProcessActionReason.InvalidArgument, 87), ProcessActionCommand.Affinity) == (RuleOutcome.Denied, unusable),
            "An answer of the helper was counted as something else than it says.");

        var requests = new List<ProcessActionsRequest>();
        var images = new Dictionary<uint, string?>();
        var gone = new HashSet<uint>(); var above = new HashSet<uint>(); var vanished = new HashSet<uint>();
        var answers = new Dictionary<uint, (ProcessActionOutcome Outcome, ProcessActionReason Reason, uint Error)>();
        Exception? fault = null; bool rejected = false; ulong today = 1_000_000; Action? during = null;
        var signer = new RulePublisher(RulePublisherState.Verified, "Demo Works"); int signatureReads = 0; long clock = 1000;
        var cpus = new ProcessCpuSetsSnapshot(true, new string('A', 64), [Cpu(256, 0, 0), Cpu(257, 0, 1), Cpu(258, 0, 2), Cpu(259, 0, 3)], []);
        Task<ProcessActionsBatch> Execute(ProcessActionsRequest request, CancellationToken cancellation)
        {
            requests.Add(request);
            var hook = during; during = null; hook?.Invoke();
            if (fault is not null) throw fault;
            if (rejected) return Task.FromResult(new ProcessActionsBatch(request.Command, ProcessActionFrame.Rejected, 87, [], DateTimeOffset.UnixEpoch));
            bool query = request.Command is ProcessActionCommand.Query or ProcessActionCommand.QueryCpuSets, sets = request.Command is ProcessActionCommand.QueryCpuSets or ProcessActionCommand.CpuSets;
            var results = request.Targets.Select(target => {
                var (outcome, reason, error) = answers.GetValueOrDefault(target.Key.Pid, (query ? ProcessActionOutcome.Inspected : ProcessActionOutcome.Applied, ProcessActionReason.None, 0u));
                return new ProcessActionResult(target, target.Created100ns, outcome, reason, error, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            }).ToArray();
            return Task.FromResult(new ProcessActionsBatch(request.Command, sets ? ProcessActionFrame.CpuSets : ProcessActionFrame.Results, 0, results, DateTimeOffset.UnixEpoch) {
                Accepted = true, CpuSets = sets ? cpus : null });
        }
        (string? Path, bool Gone) Image(ProcessKey key) => gone.Contains(key.Pid) ? (null, true) : (images.GetValueOrDefault(key.Pid, CheckPath), false);
        var host = new RuleHost(Execute, Image, (key, image, cancellation) => { ++signatureReads; return Task.FromResult(signer); }, key => vanished.Contains(key.Pid) ? null : above.Contains(key.Pid),
            () => own, () => clock, () => today);
        var engine = new ProcessRuleEngine(host, 4242, background: false);
        int reports = 0; engine.Changed += () => ++reports;
        var none = new RuleCounts(0, 0, 0, "");

        // At start every running process is seen for the first time; the application itself and the system are never looked at.
        var idle = Rule(1, "demo");
        engine.SetRules([idle]);
        engine.Observe([Seen(100, 10), Seen(101, 11, "other.exe"), Seen(4242, 12), Seen(4, 13)]);
        Require(requests is [{ Command: ProcessActionCommand.Priority, Argument: 0x40, Group: 0, Targets: [{ Key.Pid: 100, Created100ns: 10 }] }]
            && engine.Counts(1) == new RuleCounts(1, 0, 0, "") && reports == 1, "A process seen for the first time did not get its rule through the helper, or another one did.");
        engine.Observe([Seen(100, 10), Seen(101, 11, "other.exe")]);
        Require(requests.Count == 1 && engine.Counts(1).Applied == 1, "The same process lifetime got its rule twice.");
        // The frames between these two never came, as when the computer sleeps or the application is suspended: PID 102 started
        // and ended unseen, PID 100 was given to a new process and PID 103 still runs.
        engine.Observe([Seen(100, 20), Seen(103, 21)]);
        Require(requests.Count == 2 && requests[1].Targets is [{ Key.Pid: 100, Created100ns: 20 }, { Key.Pid: 103 }] && engine.Counts(1).Applied == 3,
            "A reused PID with a new start time, or a process first seen after a gap, did not get the rule once.");

        var later = Rule(2, "other.exe");
        engine.SetRules([idle, later]);
        engine.Observe([Seen(100, 20), Seen(103, 21), Seen(101, 11, "other.exe")]);
        Require(requests.Count == 2 && engine.Counts(2) == none && engine.Counts(1).Applied == 3, "A new rule touched a process that already ran, or took the counts of another rule.");
        Require(engine.ApplyNow(2, [Seen(100, 20), Seen(101, 11, "other.exe"), Seen(101, 11, "other.exe"), Seen(4242, 5, "other.exe")]) == 2 && requests.Count == 3
            && requests[2].Targets is [{ Key.Pid: 101 }] && engine.Counts(2).Applied == 1 && engine.ApplyNow(99, [Seen(101, 11, "other.exe")]) == 0 && requests.Count == 3,
            "Apply now did not reach the running processes of its program once each, or reached another one.");

        answers[110] = (ProcessActionOutcome.Refused, ProcessActionReason.Protected, 5); answers[111] = (ProcessActionOutcome.Error, ProcessActionReason.None, 5);
        answers[112] = (ProcessActionOutcome.AlreadyExited, ProcessActionReason.None, 0); answers[113] = (ProcessActionOutcome.Refused, ProcessActionReason.IdentityUnverifiable, 87);
        answers[114] = (ProcessActionOutcome.Refused, ProcessActionReason.OwnerMismatch, 5);
        engine.Observe([Seen(110), Seen(111), Seen(112), Seen(113), Seen(114), Seen(116)]);
        Require(requests[^1].Targets.Length == 6 && engine.Counts(1) is { Applied: 4, Denied: 2, Failed: 1 } counted
            && counted.LastReason.Contains(Loc.T("Cíl patří jinému uživateli nebo relaci."), StringComparison.Ordinal),
            "Applied, denied and failed processes were not counted apart with the last reason, or a process that ended was counted.");

        fault = new TimeoutException("limit");
        engine.Observe([Seen(120)]);
        int sent = requests.Count;
        engine.Observe([Seen(120)]);
        Require(engine.Counts(1) is { Failed: 2, LastReason: "limit" } && requests.Count == sent, "A request that ran into its time limit was not counted as failed, or was tried again.");
        fault = new IOException("pipe");
        engine.Observe([Seen(121)]);
        fault = null; rejected = true;
        engine.Observe([Seen(122)]);
        rejected = false;
        Require(engine.Counts(1) is { Failed: 4, Applied: 4 } && engine.Counts(1).LastReason == Loc.T("Pracovník požadavek nepřijal; akce nebyla provedena."),
            "A helper that could not be reached or refused the request was not counted as failed.");
        fault = new OperationCanceledException();
        engine.Observe([Seen(123)]);
        fault = null;
        engine.Observe([Seen(124)]);
        Require(engine.Counts(1) is { Failed: 4, Applied: 5 }, "A cancelled request was counted, or stopped the rules for good.");

        // A rule for a helper of the application cannot be made; even one that reached the engine stays away from it,
        // whatever the path of the process says and whether it can be read at all.
        var rogue = new ProcessRule(7, true, "nks-helper.exe", "", "", 0x40, RuleEfficiency.Keep, 0, []);
        engine.SetRules([rogue, idle]);
        images[130] = @"C:\Program Files\Nks\nks-helper.exe"; images[131] = null; images[132] = @"D:\Tools\nks-helper.exe";
        sent = requests.Count;
        engine.Observe([Seen(130, 1, "nks-helper.exe"), Seen(131, 1, "NKS-HELPER.EXE"), Seen(132, 1, "nks-helper.exe"), Seen(133)]);
        Require(requests.Count == sent + 1 && requests[^1].Targets is [{ Key.Pid: 133 }] && engine.Counts(7) == none
            && engine.ApplyNow(7, [Seen(130, 1, "nks-helper.exe")]) == 1 && requests.Count == sent + 1 && engine.Counts(7) == none,
            "A rule reached a program of the application itself, on its own or by Apply now.");
        Require(Refused(() => engine.SetRules([rogue with { Priority = 0x100 }])) && Refused(() => engine.SetRules([idle, rogue with { Priority = 0x41 }])),
            "The engine took a rule that raises a process to realtime.");

        var everything = Normalize(new(8, true, "demo.exe", "", "", 0x4000, RuleEfficiency.On, 0x3, [new(0, 0x6)]), true, out _)!;
        engine.SetRules([everything]);
        answers[141] = (ProcessActionOutcome.Refused, ProcessActionReason.Critical, 5);
        sent = requests.Count;
        engine.Observe([Seen(140), Seen(141)]);
        Require(requests.Skip(sent).Select(request => request.Command).SequenceEqual([ProcessActionCommand.Efficiency, ProcessActionCommand.Priority, ProcessActionCommand.Affinity,
                ProcessActionCommand.QueryCpuSets, ProcessActionCommand.CpuSets])
            && requests[sent] is { Argument: 1, Targets.Length: 2 } && requests[sent + 1] is { Argument: 0x4000, Targets: [{ Key.Pid: 140 }] } && requests[sent + 2] is { Argument: 3, Group: 0 }
            && requests[sent + 4].CpuSets is { Baseline.Length: 64, Ids: [257, 258] } && engine.Counts(8) is { Applied: 1, Denied: 1, Failed: 0 },
            "The settings of a rule were not sent in their order, or went on for a process the helper refused.");
        engine.SetRules([everything with { Id = 9, Efficiency = RuleEfficiency.Keep, Priority = 0, Affinity = 0, CpuSets = [new(0, 0x100)] },
            everything with { Id = 13, Name = "other.exe", Efficiency = RuleEfficiency.Keep, Priority = 0, CpuSets = [] }]);
        answers[143] = (ProcessActionOutcome.Refused, ProcessActionReason.InvalidArgument, 87);
        sent = requests.Count;
        engine.Observe([Seen(142), Seen(143, 1, "other.exe")]);
        Require(requests.Count == sent + 2 && requests[sent].Command == ProcessActionCommand.QueryCpuSets && engine.Counts(9) == new RuleCounts(0, 0, 1, unusable)
            && engine.Counts(13) == new RuleCounts(0, 1, 0, unusable), "A processor the process cannot use was set, or was not said to be the reason.");

        var named = Rule(10, "demo"); var placed = Rule(11, "demo.exe", CheckPath, priority: 0x20); var signed = Rule(12, "demo.exe", publisher: "demo works", priority: 0x80);
        engine.SetRules([named, signed, placed]);
        images[150] = @"c:\APPS\demo\DEMO.EXE";
        foreach (uint pid in new uint[] { 151, 152, 153, 154, 155, 156 }) images[pid] = OtherPath;
        sent = requests.Count; signatureReads = 0;
        engine.Observe([Seen(150, 1, "Demo.exe"), Seen(151), Seen(152)]);
        Require(signatureReads == 1 && requests.Count == sent + 2 && requests[sent] is { Argument: 0x20, Targets: [{ Key.Pid: 150 }] }
            && requests[sent + 1] is { Argument: 0x80, Targets.Length: 2 } && engine.Counts(10) == none,
            "The engine did not choose by path and publisher, or read the publisher of one file twice.");
        signer = new(RulePublisherState.Verified, "Other Works"); clock += ProcessRuleEngine.PublisherLifetimeMs;
        engine.Observe([Seen(153)]);
        signer = new(RulePublisherState.Verified, "Demo Works");
        engine.Observe([Seen(154)]);
        Require(signatureReads == 2 && requests[^1] is { Argument: 0x40 } && engine.Counts(10).Applied == 2, "A publisher was kept longer than its time, or read again within it.");
        signer = new(RulePublisherState.Unverifiable, ""); clock += ProcessRuleEngine.PublisherLifetimeMs;
        sent = requests.Count;
        engine.Observe([Seen(155)]);
        Require(requests.Count == sent && engine.Counts(12) is { Applied: 2, Failed: 1 } && engine.Counts(12).LastReason == Loc.T("Podpis souboru se nepodařilo ověřit.") && engine.Counts(10).Applied == 2,
            "A publisher that could not be checked handed the process to a less specific rule.");
        signer = new(RulePublisherState.Verified, "Demo Works");
        engine.Observe([Seen(156)]);
        Require(signatureReads == 4 && engine.Counts(12).Applied == 3, "A check of the publisher that did not finish was remembered.");
        images[157] = null; gone.Add(159);
        sent = requests.Count;
        engine.Observe([Seen(157), Seen(159)]);
        Require(requests.Count == sent && engine.Counts(11) is { Applied: 1, Denied: 1 } && engine.Counts(12) is { Applied: 3, Failed: 1 } && engine.Counts(10).Applied == 2 && engine.Counts(11).LastReason == Loc.T("Windows nedovolil přečíst cestu k souboru procesu."),
            "A process whose path cannot be read was handed to a rule without a path, or one that ended before its turn was counted.");
        sent = requests.Count;
        Require(engine.ApplyNow(10, [Seen(150, 1, "Demo.exe")]) == 1 && requests.Count == sent && engine.ApplyNow(11, [Seen(150, 1, "Demo.exe")]) == 1
            && requests.Count == sent + 1 && requests[^1] is { Argument: 0x20, Targets: [{ Key.Pid: 150 }] } && engine.Counts(10).Applied == 2,
            "Apply now of a rule reached a process that a more specific rule wins.");

        // An elevated copy on its own leaves alone what a copy with standard rights could not change; Apply now is the user's own word.
        engine.SetRules([named]);
        images[158] = null; above.Add(160); vanished.Add(162);
        sent = requests.Count;
        engine.Observe([Seen(158), Seen(160), Seen(161), Seen(162)]);
        Require(requests.Count == sent + 1 && requests[^1].Targets is [{ Key.Pid: 158 }, { Key.Pid: 161 }] && engine.Counts(10) is { Applied: 4, Denied: 1 }
            && engine.Counts(10).LastReason == Loc.T("Proces má vyšší práva než běžné programy, pravidlo na něj použije jen tlačítko Použít teď.")
            && engine.ApplyNow(10, [Seen(160)]) == 1 && requests[^1].Targets is [{ Key.Pid: 160 }] && engine.Counts(10).Applied == 5,
            "An elevated copy changed a process above standard rights on its own, counted one that ended, or Apply now could not reach one.");

        engine.SetRules([named with { Enabled = false }]);
        sent = requests.Count;
        engine.Observe([Seen(170)]);
        Require(requests.Count == sent && engine.ApplyNow(10, [Seen(170)]) == 0 && engine.Counts(10).Applied == 5, "A rule that is off was applied, or lost its counts.");
        engine.SetRules([]);
        Require(engine.Counts(10) == none, "A removed rule kept its counts.");
        // The user removes the rule while its request is on its way.
        engine.SetRules([named]);
        during = () => engine.SetRules([]);
        sent = requests.Count;
        engine.Observe([Seen(171)]);
        Require(requests.Count == sent + 1 && engine.Counts(10) == none, "A rule removed during its request left counts behind.");

        // On its own a rule reaches only what started after it was made or switched on, also in the first frame after a start.
        var marked = Rule(14, "demo") with { Since = 5000 };
        var fresh = new ProcessRuleEngine(host, 4242, background: false);
        fresh.SetRules([marked]);
        requests.Clear();
        fresh.Observe([Seen(200, 4999), Seen(201, 5000), Seen(202, 6000)]);
        Require(requests is [{ Targets: [{ Key.Pid: 201 }, { Key.Pid: 202 }] }] && fresh.Counts(14) == new RuleCounts(2, 0, 0, ""),
            "A rule reached a process that ran before the rule was made, or missed one that started after it.");
        Require(fresh.ApplyNow(14, [Seen(200, 4999)]) == 1 && requests[^1].Targets is [{ Key.Pid: 200 }] && fresh.Counts(14).Applied == 3,
            "Apply now did not reach a process that ran before its rule.");
        // A mark in the future was written by a clock that has been set back since; it cannot tell what ran before the rule.
        today = 4000;
        fresh.Observe([Seen(203, 3000)]);
        today = 1_000_000;
        Require(requests[^1].Targets is [{ Key.Pid: 203 }] && fresh.Counts(14).Applied == 4, "A rule marked by a clock that was set back reaches no process.");

        // What the last run of the application looked at has had its turn. What started later, while it did not run, gets its rule.
        var resumed = new ProcessRuleEngine(host, 4242, background: false);
        resumed.SetRules([Rule(15, "demo")]);
        resumed.SetPreviousRun(7000);
        requests.Clear();
        ulong kept = resumed.SeenUntil;
        resumed.Observe([Seen(210, 6999), Seen(211, 7000), Seen(212, 9000)], 5 * ProcessRuleEngine.SeenMargin);
        Require(kept == 7000 && requests is [{ Targets: [{ Key.Pid: 211 }, { Key.Pid: 212 }] }] && resumed.Counts(15) == new RuleCounts(2, 0, 0, "")
            && resumed.SeenUntil == 4 * ProcessRuleEngine.SeenMargin && resumed.ApplyNow(15, [Seen(210, 6999)]) == 1 && requests[^1].Targets is [{ Key.Pid: 210 }],
            "A process the last run had looked at got its rule again, one that started later did not, or the mark of this run is not kept behind its last frame.");
        // A start that is not known cannot be told to lie before the mark; its process is counted like any that cannot be verified.
        resumed.Observe([new ProcessSeen(new(new(1, 2), 213, GenerationKind.Missing, 0), 0, "demo.exe", 0)]);
        Require(resumed.Counts(15) is { Applied: 3, Failed: 1 } && resumed.Counts(15).LastReason == Loc.T("Identitu nelze ověřit."), "A process without a known start was taken for one the last run had looked at.");
        // The session was not written, or its mark comes from a clock that was set back: the processes get their rule again.
        var unmarked = new ProcessRuleEngine(host, 4242, background: false);
        unmarked.SetRules([Rule(16, "demo")]);
        unmarked.SetPreviousRun(2 * today);
        requests.Clear();
        unmarked.Observe([Seen(220, 6999)]);
        Require(requests is [{ Targets: [{ Key.Pid: 220 }] }] && unmarked.SeenUntil == 2 * today, "A mark of the last run that lies in the future kept a rule from a process.");

        var flood = new ProcessRuleEngine(host, 4242, background: false);
        flood.SetRules([idle]);
        requests.Clear();
        flood.Observe(Enumerable.Range(0, ProcessRuleEngine.MaximumPending + 40).Select(index => Seen((uint)(1000 + index * 4))).ToArray());
        Require(requests.Count == ProcessRuleEngine.MaximumPending / ProcessRuleEngine.BatchTargets && requests.TrueForAll(request => request.Targets.Length == ProcessRuleEngine.BatchTargets)
            && flood.Counts(1) is { Applied: ProcessRuleEngine.MaximumPending, Failed: 40 } && flood.Counts(1).LastReason == Loc.T("Příliš mnoho procesů najednou; na tento se pravidlo nepoužilo."),
            "More processes than the queue holds were not counted as failed, or a request named more processes than the helper takes.");
        flood.Observe([new ProcessSeen(new(new(1, 2), 9000, GenerationKind.Missing, 0), 0, "demo.exe", 0)]);
        Require(flood.Counts(1) is { Failed: 41 } && flood.Counts(1).LastReason == Loc.T("Identitu nelze ověřit."), "A process without a verifiable identity was sent to the helper, or not counted.");

        // The table of lifetimes drops the PIDs that no longer run once it outgrew the process list; the running one keeps its turn.
        var crowd = Enumerable.Range(0, ProcessRuleEngine.LifetimeSlack + 8).Select(index => Seen((uint)(20000 + index * 4), 1, "other.exe")).Append(Seen(180)).ToArray();
        requests.Clear();
        flood.Observe(crowd);
        int before = flood.Tracked;
        flood.Observe([Seen(180)]);
        flood.Observe([Seen(180)]);
        Require(before > ProcessRuleEngine.LifetimeSlack && flood.Tracked == 1 && requests.Count == 1, "The table of lifetimes kept growing, or forgot a process that still runs.");

        Require(ConditionText(Rule(0, "demo", CheckPath, "Demo Works")) == "demo.exe · " + CheckPath + " · " + Loc.F("vydavatel {0}", "Demo Works") && ConditionText(idle) == "demo.exe"
            && ActionText(everything) == string.Join(" · ", Loc.T("Režim efektivity: zapnout"), Loc.F("Priorita: {0}", Loc.T("Podprůměrná")), Loc.F("Spřažení: CPU {0}", "0-1"), Loc.F("CPU sets: {0}", "1-2"))
            && CountsText(new(3, 1, 0, "")) == Loc.F("Použito {0} · odmítnuto {1} · selhalo {2}", 3, 1, 0) && CountsText(new(0, 0, 1, "why")).EndsWith(" · why", StringComparison.Ordinal),
            "A rule or its counts were not put into words.");
    }
}
