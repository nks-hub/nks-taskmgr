using System.Text;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>One labelled value of the inventory, already in the UI language.</summary>
internal readonly record struct HardwareFact(string Label, string Value);

/// <summary>A disk, adapter or UPS of a section; sections about one thing have a single group with an empty id and title.</summary>
internal sealed record HardwareDevice(string Id, string Title, IReadOnlyList<HardwareFact> Facts);

internal sealed record HardwareSection(string Key, string Title, IReadOnlyList<HardwareDevice> Devices);

/// <summary>What Sestava is built from: native facts by group id, Windows facts and the resources the Performance view shows.</summary>
internal sealed record HardwareSources(IReadOnlyDictionary<string, Dictionary<string, string>> Facts, IReadOnlyDictionary<string, string> System,
    bool ProcessReady, bool ResourcesReady, string CpuModel, uint LogicalProcessors, MemoryInfo Memory,
    IReadOnlyCollection<ResourceRow> Resources, IEnumerable<KeyValuePair<string, string>>? CpuSensors);

/// <summary>The sections of Sestava as one model; the view renders it, the copy commands write it as text and the summary names the machine.</summary>
internal static class HardwareInventory
{
    internal static readonly (string Key, string Title)[] Sections = [
        ("system", Loc.T("Systém")), ("cpu", Loc.T("Procesor")), ("memory", Loc.T("Paměť")), ("board", Loc.T("Základní deska a firmware")),
        ("storage", Loc.T("Úložiště")), ("graphics", Loc.T("Grafika")), ("network", Loc.T("Síť")), ("ups", Loc.T("Záložní zdroj UPS"))];

    // Rows in the order they are shown, by the Czech name of the native fact or of the value computed here.
    private static readonly string[] SystemRows = ["Windows", "Verze", "Sestavení", "Architektura", "Název počítače", "Nainstalováno", "Spuštěno", "Doba provozu"];
    private static readonly string[] CpuRows = ["Model", "Fyzická jádra", "Logické procesory", "Patice", "Základní rychlost", "Maximum (CPUID)",
        "Mezipaměť L1 / L2 / L3", "Instrukce CPU (CPUID)", "Virtualizace", "Rodina / model / revize"];
    private static readonly string[] MemoryRows = ["Instalováno", "Typ paměti", "Rychlost RAM", "Použité sloty", "Provedení", "Rezervováno hardwarem"];
    private static readonly string[] BoardRows = ["Výrobce desky", "Model desky", "Verze desky", "Výrobce BIOS", "Verze BIOS", "Datum BIOS",
        "Režim firmwaru", "Výrobce systému", "Model systému"];
    private static readonly string[] DiskRows = ["Model", "Typ", "Rozhraní", "Kapacita disku", "Formátovaná kapacita", "Systémový disk",
        "Stránkovací soubor", "SMART", "Využitá životnost", "Parametry disku"];
    private static readonly string[] GpuRows = ["Model", "Verze ovladače", "Datum ovladače", "Verze DirectX", "Umístění", "Kapacita VRAM", "Limit sdílené paměti"];
    private static readonly string[] NetworkRows = ["Model", "Připojení", "Stav", "Rychlost linky", "Název sítě", "Adresa IPv4", "Adresa IPv6"];
    // Rows Windows reports only for some devices; a missing one is left out instead of read as unavailable.
    private static readonly HashSet<string> Optional = ["Maximum (CPUID)", "Rodina / model / revize", "Verze desky", "Využitá životnost", "Parametry disku",
        "Název sítě", "Adresa IPv4", "Adresa IPv6"];
    // Facts folded into another row, or changing every second, which an inventory leaves out.
    private static readonly HashSet<string> Folded = ["Rychlost", "Základní rychlost (CPUID)", "Mezipaměť L1", "Mezipaměť L2", "Mezipaměť L3"];
    private const string Separator = "  ·  ";

    internal static List<HardwareSection> Build(HardwareSources sources)
    {
        var result = new List<HardwareSection>(Sections.Length);
        foreach (var (key, title) in Sections) {
            IReadOnlyList<HardwareDevice> devices = key switch {
                "system" => Single(Rows(SystemRows, sources.System, native: false)),
                "cpu" => sources.ProcessReady ? Single(Processor(sources)) : Pending(),
                "memory" => sources.ProcessReady ? Single(Memory(sources)) : Pending(),
                "board" => sources.ProcessReady ? Single(Rows(BoardRows, Facts(sources, "board"), rest: true)) : Pending(),
                "storage" => Devices(sources, ResourceKind.Disk, Disk),
                "graphics" => Devices(sources, ResourceKind.Gpu, Graphics),
                "network" => Devices(sources, ResourceKind.Network, Network),
                _ => Ups(sources)
            };
            if (devices.Count > 0) result.Add(new(key, title, devices));
        }
        return result;
    }

    /// <summary>One line naming the machine: processor, memory, board and Windows; parts Windows does not report are left out.</summary>
    internal static string Summary(HardwareSources sources)
    {
        string Fact(string group, string name) => Facts(sources, group)?.GetValueOrDefault(name) ?? "";
        string Join(params string[] parts) => string.Join(" ", parts.Where(part => part.Length > 0));
        var memory = sources.Memory;
        string installed = memory.State == SampleState.Valid && memory.InstalledBytes > 0 ? Gib(memory.InstalledBytes) : "";
        string board = Fact("board", "Model desky") is { Length: > 0 } model ? model : Fact("board", "Model systému");
        var parts = new[] { sources.CpuModel, installed.Length > 0 ? Join(installed, Fact("memory", "Typ paměti")) : "", board,
            Join(sources.System.GetValueOrDefault("Windows") ?? "", sources.System.GetValueOrDefault("Verze") ?? "") };
        return string.Join(Separator, parts.Where(part => part.Length > 0));
    }

    /// <summary>The sections as indented plain text: a title line, device lines, then "label: value" lines.</summary>
    internal static string Text(string summary, IEnumerable<HardwareSection> sections)
    {
        var text = new StringBuilder();
        if (summary.Length > 0) text.AppendLine(summary);
        foreach (var section in sections) {
            if (text.Length > 0) text.AppendLine();
            text.AppendLine(section.Title);
            foreach (var device in section.Devices) {
                string indent = "  ";
                if (device.Title.Length > 0) { text.Append(indent).AppendLine(device.Title); indent = "    "; }
                foreach (var fact in device.Facts)
                    text.Append(indent).Append(fact.Label).Append(": ").AppendLine(fact.Value.ReplaceLineEndings(Environment.NewLine + indent + "  "));
            }
        }
        return text.ToString();
    }

    /// <summary>The firmware and the display driver report their dates as MM/dd/yyyy and the caches in KiB; both are shown the way the rest of the UI writes them.</summary>
    internal static string Value(string name, string value)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        if (name is "Datum BIOS" or "Datum ovladače" && DateTime.TryParseExact(value, "MM/dd/yyyy", invariant, System.Globalization.DateTimeStyles.None, out var date))
            return date.ToString("d", Loc.Culture);
        if (name.StartsWith("Mezipaměť L", StringComparison.Ordinal) && value.EndsWith(" KiB", StringComparison.Ordinal)
            && ulong.TryParse(value.AsSpan(0, value.Length - 4), System.Globalization.NumberStyles.None, invariant, out ulong kib) && kib >= 1024)
            return kib % 1024 == 0 ? (kib / 1024).ToString(Loc.Culture) + " MiB" : Display.Bytes(kib * 1024);
        return value;
    }

    private static Dictionary<string, string>? Facts(HardwareSources sources, string group) => sources.Facts.GetValueOrDefault(group);

    private static string Gib(double bytes) => Display.Number(bytes / 1073741824d, " GiB");

    private static HardwareDevice[] Single(IReadOnlyList<HardwareFact> facts) => [new("", "", facts)];

    private static HardwareDevice[] Pending() => Single([new(Loc.T("Dostupnost"), Loc.T("Údaje zatím nejsou dostupné"))]);

    private static List<HardwareFact> Processor(HardwareSources sources)
    {
        var facts = Facts(sources, "cpu");
        string? Speed(string name) => facts?.GetValueOrDefault(name) is { } value ? Display.Frequency(value) : null;
        var rows = Rows(CpuRows, facts, new() {
            ["Model"] = sources.CpuModel.Length > 0 ? sources.CpuModel : null,
            ["Logické procesory"] = sources.LogicalProcessors > 0 ? sources.LogicalProcessors.ToString(Loc.Culture) : null,
            ["Základní rychlost"] = Speed("Základní rychlost") ?? Speed("Základní rychlost (CPUID)"),
            ["Maximum (CPUID)"] = Speed("Maximum (CPUID)"),
            ["Mezipaměť L1 / L2 / L3"] = facts is null ? null : MainWindow.CacheSizes(facts)
        }, rest: true);
        if (sources.CpuSensors is not null) rows.AddRange(sources.CpuSensors.Select(pair => new HardwareFact(pair.Key, pair.Value)));
        return rows;
    }

    private static List<HardwareFact> Memory(HardwareSources sources)
    {
        var memory = sources.Memory;
        bool valid = memory.State == SampleState.Valid;
        return Rows(MemoryRows, Facts(sources, "memory"), new() {
            ["Instalováno"] = !valid ? null : memory.InstalledBytes > 0 ? Gib(memory.InstalledBytes) : Loc.T("Windows nehlásí"),
            ["Rezervováno hardwarem"] = valid && memory.InstalledBytes > 0 && memory.InstalledBytes >= memory.PhysicalBytes
                ? Display.Number((memory.InstalledBytes - memory.PhysicalBytes) / 1048576d, " MiB") : null
        }, rest: true);
    }

    private static List<HardwareFact> Disk(ResourceRow disk) => Rows(DiskRows, disk.HardwareFacts, new() { ["Model"] = Known(disk.Description) });

    private static List<HardwareFact> Graphics(ResourceRow gpu) => Rows(GpuRows, gpu.HardwareFacts, new() {
        ["Model"] = Known(gpu.Description), ["Kapacita VRAM"] = Gib(gpu.Capacity),
        ["Limit sdílené paměti"] = gpu.Gpu is { } adapter ? Gib(adapter.SharedCapacity) : null
    });

    private static List<HardwareFact> Network(ResourceRow adapter) => Rows(NetworkRows, adapter.HardwareFacts, new() {
        ["Model"] = Known(adapter.Description), ["Stav"] = Known(adapter.Status), ["Rychlost linky"] = MainWindow.LinkSpeed(adapter.HardwareFacts)
    });

    private static string? Known(string value) => value.Length > 0 ? value : null;

    /// <summary>One group per resource of a kind; network lists only physical adapters, the hardware of the machine.</summary>
    private static IReadOnlyList<HardwareDevice> Devices(HardwareSources sources, ResourceKind kind, Func<ResourceRow, List<HardwareFact>> rows)
    {
        if (!sources.ResourcesReady) return Pending();
        static uint DiskNumber(ResourceRow row) => uint.TryParse(row.HardwareFacts.GetValueOrDefault("Číslo disku"), out uint number) ? number : uint.MaxValue;
        var devices = sources.Resources
            .Where(row => row.Kind == kind && (kind != ResourceKind.Network || row.HardwareFacts.GetValueOrDefault("Druh rozhraní") == "Fyzické"))
            .OrderBy(row => kind == ResourceKind.Disk ? DiskNumber(row) : 0).ThenBy(row => row.Title, StringComparer.Ordinal).ThenBy(row => row.Id, StringComparer.Ordinal)
            .Select(row => new HardwareDevice(row.Id, row.Title, rows(row))).ToList();
        return devices.Count > 0 ? devices : Single([new(Loc.T("Dostupnost"), Loc.T("Windows nehlásí"))]);
    }

    /// <summary>The UPS facts, one group per device when Windows reports several ("UPS 2 · Model"); nothing when no UPS is present.</summary>
    private static IReadOnlyList<HardwareDevice> Ups(HardwareSources sources)
    {
        if (Facts(sources, "ups") is not { Count: > 0 } facts || facts.ContainsKey("Dostupnost")) return [];
        var groups = new SortedDictionary<int, List<HardwareFact>>();
        foreach (var (name, value) in facts) {
            int number = 1, dot = name.IndexOf(" · ", StringComparison.Ordinal);
            string label = name;
            if (name.StartsWith("UPS ", StringComparison.Ordinal) && dot > 4 && int.TryParse(name.AsSpan(4, dot - 4), out int parsed)) { number = parsed; label = name[(dot + 3)..]; }
            if (!groups.TryGetValue(number, out var list)) groups.Add(number, list = []);
            list.Add(new(Loc.T(label), Loc.Native(value)));
        }
        return groups.Count == 1 ? Single(groups.First().Value) : groups.Select(group => new HardwareDevice("ups:" + group.Key, "UPS " + group.Key, group.Value)).ToList();
    }

    /// <summary>The rows of <paramref name="spec"/>: a computed value first, else the native fact; a missing required row reads "nedostupné".
    /// With <paramref name="rest"/> the facts the spec does not name follow, so a new native fact is never hidden.</summary>
    private static List<HardwareFact> Rows(string[] spec, IReadOnlyDictionary<string, string>? facts, Dictionary<string, string?>? computed = null,
        bool rest = false, bool native = true)
    {
        string Shown(string name, string raw) => Value(name, native ? Loc.Native(raw) : raw);
        var rows = new List<HardwareFact>(spec.Length);
        foreach (string name in spec) {
            string? value = computed is not null && computed.TryGetValue(name, out var own) ? own
                : facts is not null && facts.TryGetValue(name, out var raw) ? Shown(name, raw) : null;
            if (value is not null || !Optional.Contains(name)) rows.Add(new(Loc.T(name), value ?? Loc.T("nedostupné")));
        }
        if (rest && facts is not null)
            foreach (var (name, raw) in facts)
                if (!spec.Contains(name) && !Folded.Contains(name)) rows.Add(new(Loc.T(name), Shown(name, raw)));
        return rows;
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(Value("Mezipaměť L3", "32768 KiB") == "32 MiB" && Value("Mezipaměť L1", "512 KiB") == "512 KiB"
            && Value("Mezipaměť L3", "garbage KiB") == "garbage KiB" && Value("Model", "32768 KiB") == "32768 KiB",
            "A cache size was not converted to MiB.");
        Require(Value("Datum BIOS", "03/07/2024") == new DateTime(2024, 3, 7).ToString("d", Loc.Culture)
            && Value("Datum BIOS", "13/45/2024") == "13/45/2024" && Value("Verze BIOS", "03/07/2024") == "03/07/2024"
            && Value("Datum ovladače", "11/28/2026") == new DateTime(2026, 11, 28).ToString("d", Loc.Culture)
            && Value("Datum ovladače", "nedostupné") == "nedostupné",
            "The BIOS or GPU driver date was not shown in the UI culture.");

        const double gib = 1073741824d;
        string unavailable = Loc.T("nedostupné"), pending = Loc.T("Údaje zatím nejsou dostupné");
        static ResourceRow Resource(string id, ResourceKind kind, string title, string description, Dictionary<string, string> facts, double capacity = 0, string status = "")
        {
            var row = new ResourceRow(id, kind) { HardwareFacts = facts };
            row.Update(title, description, status, default, default, default, capacity, 0, notify: false, recordHistory: false);
            return row;
        }
        var facts = new Dictionary<string, Dictionary<string, string>> {
            ["cpu"] = new() { ["Rychlost"] = "3100 MHz", ["Základní rychlost"] = "3600 MHz", ["Fyzická jádra"] = "8", ["Patice"] = "1", ["Mezipaměť L1"] = "640 KiB",
                ["Mezipaměť L2"] = "10240 KiB", ["Mezipaměť L3"] = "32768 KiB", ["Virtualizace"] = "Povoleno", ["QA údaj"] = "1" },
            ["memory"] = new() { ["Použité sloty"] = "2 / 4", ["Rychlost RAM"] = "3200 MT/s", ["Typ paměti"] = "DDR4" },
            ["board"] = new() { ["Výrobce desky"] = "Firma", ["Verze BIOS"] = "1.0", ["Datum BIOS"] = "03/07/2024", ["Model systému"] = "PC A" },
            ["ups"] = new() { ["Dostupnost"] = "Windows nehlásí podporovanou UPS" }
        };
        var system = new Dictionary<string, string> { ["Windows"] = "Windows 11 Pro", ["Verze"] = "24H2", ["Název počítače"] = "Síť" };
        var secondDisk = Resource("disk:b", ResourceKind.Disk, "Disk 1", "Disk B", new() { ["Číslo disku"] = "1", ["Typ"] = "HDD" });
        var firstDisk = Resource("disk:a", ResourceKind.Disk, "Disk 0 C:", "Disk A", new() { ["Číslo disku"] = "0", ["Typ"] = "SSD", ["Využitá životnost"] = "3 %" });
        var gpu = Resource("gpu:a", ResourceKind.Gpu, "GPU 0", "Grafika A", new() { ["Verze ovladače"] = "1.2", ["Datum ovladače"] = "11/28/2026" }, 8 * gib);
        gpu.Gpu!.Apply(new GpuInfo { SharedCapacity = 16 * gib }, gpu, 0, recordHistory: false);
        var wired = Resource("network:1", ResourceKind.Network, "Ethernet", "Adaptér A", new() { ["Druh rozhraní"] = "Fyzické", ["Připojení"] = "Ethernet",
            ["Rychlost linky ↓"] = "1 Gbit/s", ["Rychlost linky ↑"] = "1 Gbit/s", ["Adresa IPv4"] = "192.0.2.10", ["LUID rozhraní"] = "7" }, status: "Připojeno");
        var bridge = Resource("network:2", ResourceKind.Network, "vEthernet", "Virtuální adaptér", new() { ["Druh rozhraní"] = "Pomocné / virtuální" });
        var memory = new MemoryInfo { State = SampleState.Valid, InstalledBytes = 16UL << 30, PhysicalBytes = (16UL << 30) - (64UL << 20) };
        var sources = new HardwareSources(facts, system, true, true, "CPU A", 16, memory, [secondDisk, gpu, wired, bridge, firstDisk], null);
        var sections = Build(sources);
        string? Find(HardwareSection section, string czech, int device = 0) =>
            section.Devices[device].Facts.Where(fact => fact.Label == Loc.T(czech)).Select(fact => fact.Value).FirstOrDefault();
        Require(sections.Select(section => section.Key).SequenceEqual(["system", "cpu", "memory", "board", "storage", "graphics", "network"])
            && sections.Select(section => section.Title).SequenceEqual(Sections.Take(7).Select(section => section.Title)),
            "Sestava sections are out of order, or a UPS Windows does not report was listed.");
        var (cpu, ram, board, storage, graphics, network) = (sections[1], sections[2], sections[3], sections[4], sections[5], sections[6]);
        Require(sections[0].Devices is [{ Id: "", Title: "" }] && Find(sections[0], "Název počítače") == "Síť" && Find(sections[0], "Sestavení") == unavailable,
            "System facts were translated as native text or a missing one was left out.");
        Require(cpu.Devices[0].Facts.Select(fact => fact.Label).SequenceEqual(new[] { "Model", "Fyzická jádra", "Logické procesory", "Patice", "Základní rychlost",
                "Mezipaměť L1 / L2 / L3", "Instrukce CPU (CPUID)", "Virtualizace", "QA údaj" }.Select(Loc.T))
            && Find(cpu, "Model") == "CPU A" && Find(cpu, "Základní rychlost") == Display.Frequency("3600 MHz")
            && Find(cpu, "Mezipaměť L1 / L2 / L3") == "640 KiB / 10 MiB / 32 MiB" && Find(cpu, "Instrukce CPU (CPUID)") == unavailable
            && Find(cpu, "Virtualizace") == Loc.Native("Povoleno"),
            "Processor rows lost their order, folded facts, unavailable values or a new native fact.");
        Require(Find(ram, "Instalováno") == Display.Number(16, " GiB") && Find(ram, "Rezervováno hardwarem") == Display.Number(64, " MiB")
            && Find(ram, "Provedení") == unavailable, "Memory rows were computed wrongly.");
        Require(Find(board, "Model desky") == unavailable && Find(board, "Verze desky") is null
            && Find(board, "Datum BIOS") == new DateTime(2024, 3, 7).ToString("d", Loc.Culture), "Board rows did not mark missing or optional values.");
        Require(storage.Devices.Select(device => (device.Id, device.Title)).SequenceEqual([("disk:a", "Disk 0 C:"), ("disk:b", "Disk 1")])
            && Find(storage, "Model") == "Disk A" && Find(storage, "Využitá životnost") == "3 %" && Find(storage, "Využitá životnost", 1) is null
            && Find(storage, "Systémový disk", 1) == unavailable && Find(storage, "Číslo disku") is null,
            "Disks were not grouped per device in disk order with their own facts.");
        Require(graphics.Devices is [{ Id: "gpu:a", Title: "GPU 0" }] && Find(graphics, "Kapacita VRAM") == Display.Number(8, " GiB")
            && Find(graphics, "Limit sdílené paměti") == Display.Number(16, " GiB") && Find(graphics, "Datum ovladače") == new DateTime(2026, 11, 28).ToString("d", Loc.Culture)
            && Find(graphics, "Umístění") == unavailable, "Graphics rows were wrong.");
        Require(network.Devices is [{ Id: "network:1" }] && Find(network, "Rychlost linky") == Loc.Native("1 Gbit/s")
            && Find(network, "Stav") == "Připojeno" && Find(network, "Adresa IPv4") == "192.0.2.10" && Find(network, "Adresa IPv6") is null
            && Find(network, "LUID rozhraní") is null, "Network listed a virtual adapter or raw Windows codes.");
        Require(Summary(sources) == string.Join(Separator, "CPU A", Display.Number(16, " GiB") + " DDR4", "PC A", "Windows 11 Pro 24H2"),
            "The machine summary did not fall back to the system model.");

        var waiting = Build(sources with { ProcessReady = false, ResourcesReady = false });
        Require(waiting.Select(section => section.Key).SequenceEqual(["system", "cpu", "memory", "board", "storage", "graphics", "network"])
            && waiting.Skip(1).All(section => section.Devices is [{ Facts: [{ Value: var value }] }] && value == pending),
            "Sections without a first sample did not say the data is not available yet.");
        var empty = Build(sources with { Resources = [] });
        Require(empty[5].Devices is [{ Facts: [{ Value: var none }] }] && none == Loc.T("Windows nehlásí"), "A machine without adapters showed no state.");
        facts["ups"] = new() { ["Model"] = "UPS A", ["Nabití"] = "100 %", ["UPS 2 · Model"] = "UPS B" };
        var ups = Build(sources)[^1];
        Require(ups.Key == "ups" && ups.Devices.Select(device => (device.Id, device.Title, device.Facts.Count)).SequenceEqual([("ups:1", "UPS 1", 2), ("ups:2", "UPS 2", 1)])
            && ups.Devices[1].Facts[0] == new HardwareFact(Loc.T("Model"), "UPS B"), "Several UPS devices were not grouped.");

        string n = Environment.NewLine;
        string text = Text("Stroj", [new("a", "Oddíl", Single([new("A", "1")])), new("b", "Zařízení", [new("d", "Disk 0", [new("B", "x\ny")])])]);
        Require(text == $"Stroj{n}{n}Oddíl{n}  A: 1{n}{n}Zařízení{n}  Disk 0{n}    B: x{n}      y{n}", "The copied inventory text changed its format.");

        var labels = new[] { SystemRows, CpuRows, MemoryRows, BoardRows, DiskRows, GpuRows, NetworkRows }.SelectMany(rows => rows).Append("Dostupnost").Distinct().ToArray();
        foreach (string language in Loc.Languages.Where(language => language != "cs")) {
            var table = Loc.Load(language).Table;
            var missing = labels.Where(label => !table.ContainsKey(label)).ToArray();
            Require(missing.Length == 0, $"Sestava row labels without a {language} translation: {string.Join(", ", missing)}");
        }
        App.Trace("Hardware inventory passed: section order, per-device grouping, unavailable and optional rows, UPS groups, copy text and row translations");
    }
}
