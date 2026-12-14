using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Text;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>
/// A device of the Performance list as the saved layout knows it: its kind, the untranslated name its driver reports and its
/// place among the devices that report the same name. It stays the same after unplugging, a reboot and a change of the UI language.
/// </summary>
internal readonly record struct DeviceKey(ResourceKind Kind, string Name, int Ordinal);

/// <summary>
/// Which devices the Performance list hides and in which order it shows the others. A device that is not connected keeps its
/// place and its hidden flag for its return.
/// </summary>
internal sealed class DeviceLayout
{
    internal const string HiddenKey = "perfhidden", OrderKey = "perforder";
    internal const int MaxEntries = 128, MaxOrderText = 4096, MaxHiddenText = 3072;
    private const string PlainPunctuation = " !#$&'()*+,-./:<>?@[]^_`{|}~";
    // Empty until the user moves a tile: the list then follows the default order.
    private readonly List<DeviceKey> order = [];
    private readonly HashSet<DeviceKey> hidden = [], present = [];
    private DeviceKey[] natural = [];

    internal bool IsDefault => order.Count == 0 && hidden.Count == 0;
    internal string HiddenText => Format(hidden.OrderBy(Text, StringComparer.Ordinal), MaxHiddenText);
    internal string OrderText => Format(order, MaxOrderText);

    /// <summary>
    /// The name a device keeps on every start: nothing for the processor and the memory, the model with the capacity for a disk,
    /// whose number follows the port, and the adapter description otherwise. Titles are numbered or translated and do not qualify.
    /// </summary>
    internal static string Name(ResourceKind kind, string description, string? capacity = null) => kind switch {
        ResourceKind.Cpu or ResourceKind.Memory => "",
        ResourceKind.Disk when capacity is { Length: > 0 } => description + " | " + capacity,
        _ => description
    };

    /// <summary>
    /// The name the layout knows a device by. The capacity of a disk arrives after the disk itself and is missing without media,
    /// so a disk without a capacity takes the name of the only remembered disk of its model, and a disk whose own name is not
    /// remembered takes the remembered name without a capacity.
    /// </summary>
    internal string Resolve(ResourceKind kind, string description, string? capacity = null)
    {
        string exact = Name(kind, description, capacity);
        if (kind != ResourceKind.Disk || Remembers(exact)) return exact;
        if (capacity is { Length: > 0 }) return Remembers(description) ? description : exact;
        string prefix = description + " | ";
        string? only = null;
        foreach (var keys in (IEnumerable<DeviceKey>[])[order, hidden])
            foreach (var key in keys) {
                if (key.Kind != ResourceKind.Disk || key.Name == only || !key.Name.StartsWith(prefix, StringComparison.Ordinal)) continue;
                if (only is not null) return exact;
                only = key.Name;
            }
        return only ?? exact;
    }

    private bool Remembers(string disk)
    {
        foreach (var key in order) if (key.Kind == ResourceKind.Disk && key.Name == disk) return true;
        foreach (var key in hidden) if (key.Kind == ResourceKind.Disk && key.Name == disk) return true;
        return false;
    }

    /// <summary>Numbers the devices, given in the default order, that share a kind and a name.</summary>
    internal static DeviceKey[] Keys(IReadOnlyList<(ResourceKind Kind, string Name)> devices)
    {
        var keys = new DeviceKey[devices.Count];
        var seen = new Dictionary<(ResourceKind, string), int>();
        for (int i = 0; i < keys.Length; ++i) {
            seen.TryGetValue(devices[i], out int ordinal);
            keys[i] = new DeviceKey(devices[i].Kind, devices[i].Name, ordinal);
            seen[devices[i]] = ordinal + 1;
        }
        return keys;
    }

    /// <summary>
    /// Returns the positions of <paramref name="devices"/>, given in the default order, in the order of the list. A device the
    /// user's order does not know joins the end of its kind, or follows its default neighbour when it is the first of its kind.
    /// </summary>
    internal int[] Arrange(DeviceKey[] devices)
    {
        natural = devices; present.Clear();
        var positions = new Dictionary<DeviceKey, int>(devices.Length);
        for (int i = 0; i < devices.Length; ++i) { present.Add(devices[i]); positions[devices[i]] = i; }
        var arranged = new int[devices.Length];
        if (order.Count == 0) {
            for (int i = 0; i < arranged.Length; ++i) arranged[i] = i;
            return arranged;
        }
        var known = new HashSet<DeviceKey>(order);
        for (int i = 0; i < devices.Length; ++i) {
            if (!known.Add(devices[i])) continue;
            var kind = devices[i].Kind;
            int at = order.FindLastIndex(other => other.Kind == kind);
            if (at < 0 && i > 0) at = order.IndexOf(devices[i - 1]);
            order.Insert(at + 1, devices[i]);
        }
        int count = 0;
        foreach (var key in order) if (positions.TryGetValue(key, out int position) && count < arranged.Length) arranged[count++] = position;
        return count == arranged.Length ? arranged : arranged[..count];
    }

    /// <summary>
    /// The arranged devices the list shows: those <paramref name="listed"/> by the network filter that are not hidden. When that
    /// leaves none, the first listed device is shown although it is hidden, so the list is never empty.
    /// </summary>
    internal List<int> Shown(DeviceKey[] devices, int[] arranged, bool[] listed)
    {
        var shown = new List<int>(arranged.Length);
        foreach (int index in arranged) if (listed[index] && !hidden.Contains(devices[index])) shown.Add(index);
        if (shown.Count == 0) foreach (int index in arranged) if (listed[index]) { shown.Add(index); break; }
        return shown;
    }

    /// <summary>
    /// Puts a connected device directly before or after another one. The first move turns the default order into the user's
    /// order; a move that restores the default order follows it again.
    /// </summary>
    internal bool Place(DeviceKey moved, DeviceKey anchor, bool after)
    {
        if (moved == anchor || !present.Contains(moved) || !present.Contains(anchor)) return false;
        if (order.Count == 0) order.AddRange(natural);
        order.Remove(moved);
        order.Insert(order.IndexOf(anchor) + (after ? 1 : 0), moved);
        if (order.SequenceEqual(natural)) order.Clear();
        return true;
    }

    /// <summary>Hides one of the <paramref name="shown"/> devices; the last one stays.</summary>
    internal bool Hide(DeviceKey key, IReadOnlyList<DeviceKey> shown) => shown.Count > 1 && shown.Contains(key) && hidden.Add(key);

    internal bool Show(DeviceKey key) => hidden.Remove(key);

    internal bool Reset()
    {
        if (IsDefault) return false;
        order.Clear(); hidden.Clear();
        return true;
    }

    /// <summary>Takes the layout from the session values; a damaged value leaves its part at the default.</summary>
    internal void Restore(string? hiddenText, string? orderText)
    {
        order.Clear(); hidden.Clear();
        if (Parse(orderText, MaxOrderText) is { } places) order.AddRange(places);
        if (Parse(hiddenText, MaxHiddenText) is { } flags) hidden.UnionWith(flags);
    }

    /// <summary>Adds the layout to the session values; the default layout adds nothing.</summary>
    internal void Save(Dictionary<string, string> values)
    {
        if (HiddenText is { Length: > 0 } flags) values[HiddenKey] = flags;
        if (OrderText is { Length: > 0 } places) values[OrderKey] = places;
    }

    /// <summary>
    /// Brings a bound collection to the wanted rows without touching the rows that keep their place. A row changes places by a
    /// removal and an insertion: a move notification makes the list rebuild every row, which drops the selection and the focus.
    /// </summary>
    internal static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> wanted) where T : class
    {
        for (int i = target.Count - 1; i >= 0; --i) if (!wanted.Contains(target[i])) target.RemoveAt(i);
        for (int i = 0; i < wanted.Count; ++i) {
            if (i < target.Count && ReferenceEquals(target[i], wanted[i])) continue;
            // A row that moved down is taken out here and put back when its place comes, so the rows behind it are not touched.
            if (i + 1 < target.Count && ReferenceEquals(target[i + 1], wanted[i])) { target.RemoveAt(i); continue; }
            int found = target.IndexOf(wanted[i]);
            if (found >= 0) target.RemoveAt(found);
            target.Insert(i, wanted[i]);
        }
    }

    /// <summary>
    /// Keeps ASCII letters, digits and common punctuation and writes every other character as % with four hexadecimal digits,
    /// so that a name cannot break the line or the list it is saved in.
    /// </summary>
    internal static string Escape(string name)
    {
        StringBuilder? text = null;
        for (int i = 0; i < name.Length; ++i) {
            char letter = name[i];
            if (char.IsAsciiLetterOrDigit(letter) || PlainPunctuation.Contains(letter)) { text?.Append(letter); continue; }
            text ??= new StringBuilder(name.Length + 16).Append(name, 0, i);
            text.Append('%').Append(((int)letter).ToString("X4", CultureInfo.InvariantCulture));
        }
        return text?.ToString() ?? name;
    }

    /// <summary>Reverses <see cref="Escape"/>; null for a text with a damaged escape.</summary>
    internal static string? Unescape(ReadOnlySpan<char> text)
    {
        if (!text.Contains('%')) return text.ToString();
        var name = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; ++i) {
            if (text[i] != '%') { name.Append(text[i]); continue; }
            if (i + 4 >= text.Length || !ushort.TryParse(text.Slice(i + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort code)) return null;
            name.Append((char)code); i += 4;
        }
        return name.ToString();
    }

    /// <summary>Reads a saved list; null when it is damaged, longer than this application writes or names a device twice.</summary>
    internal static List<DeviceKey>? Parse(string? text, int limit)
    {
        var keys = new List<DeviceKey>();
        if (string.IsNullOrEmpty(text)) return keys;
        if (text.Length > limit) return null;
        var seen = new HashSet<DeviceKey>();
        foreach (var range in text.AsSpan().Split(';')) {
            var entry = text.AsSpan()[range];
            int colon = entry.IndexOf(':');
            if (colon < 2 || colon > 10 || Kind(entry[0]) is not { } kind || keys.Count == MaxEntries
                || !int.TryParse(entry[1..colon], NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal)
                || Unescape(entry[(colon + 1)..]) is not { } name || !seen.Add(new DeviceKey(kind, name, ordinal))) return null;
            keys.Add(new DeviceKey(kind, name, ordinal));
        }
        return keys;
    }

    private static string Text(DeviceKey key) => Letter(key.Kind) + key.Ordinal.ToString(CultureInfo.InvariantCulture) + ":" + Escape(key.Name);

    private static string Letter(ResourceKind kind) => kind switch {
        ResourceKind.Cpu => "c", ResourceKind.Memory => "m", ResourceKind.Disk => "d", ResourceKind.Gpu => "g", ResourceKind.Battery => "b", _ => "n" };

    private static ResourceKind? Kind(char letter) => letter switch {
        'c' => ResourceKind.Cpu, 'm' => ResourceKind.Memory, 'd' => ResourceKind.Disk, 'g' => ResourceKind.Gpu, 'b' => ResourceKind.Battery, 'n' => ResourceKind.Network, _ => null };

    // Over the limits, devices that are not connected go first, from the end of the list; then the end of the list itself.
    private string Format(IEnumerable<DeviceKey> keys, int limit)
    {
        var entries = new List<(string Text, bool Present)>();
        int length = -1;
        foreach (var key in keys) { entries.Add((Text(key), present.Contains(key))); length += entries[^1].Text.Length + 1; }
        while (entries.Count > MaxEntries || length > limit) {
            int last = entries.FindLastIndex(entry => !entry.Present);
            if (last < 0) last = entries.Count - 1;
            length -= entries[last].Text.Length + 1; entries.RemoveAt(last);
        }
        return string.Join(';', entries.Select(entry => entry.Text));
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        const ResourceKind Cpu = ResourceKind.Cpu, Memory = ResourceKind.Memory, Disk = ResourceKind.Disk, Gpu = ResourceKind.Gpu, Network = ResourceKind.Network;
        Require(Name(Cpu, "Example CPU 3000") == "" && Name(Memory, "Example memory") == "" && Name(Disk, "Example SSD 1TB", "931,5 GiB") == "Example SSD 1TB | 931,5 GiB"
            && Name(Disk, "Example SSD 1TB") == "Example SSD 1TB" && Name(Disk, "Example SSD 1TB", "") == "Example SSD 1TB"
            && Name(Network, "Example Ethernet Adapter #2", "1") == "Example Ethernet Adapter #2" && Name(Gpu, "Example GPU") == "Example GPU",
            "A device name used a part that changes between starts, or lost the part that tells two devices apart.");
        var twins = Keys([(Cpu, ""), (Memory, ""), (Disk, "Twin | 1"), (Disk, "Twin | 1"), (Disk, "Twin | 2"), (Network, "Twin | 1"), (Disk, "Twin | 1")]);
        Require(twins.SequenceEqual([new(Cpu, "", 0), new(Memory, "", 0), new(Disk, "Twin | 1", 0), new(Disk, "Twin | 1", 1), new(Disk, "Twin | 2", 0),
            new(Network, "Twin | 1", 0), new(Disk, "Twin | 1", 2)]) && twins.Distinct().Count() == twins.Length,
            "Identical devices were not told apart by their order, or different devices shared a number.");

        // A disk is named before its capacity arrives and a card reader has none without a card.
        var late = new DeviceLayout();
        DeviceKey[] drives = [new(Disk, "Example SSD | 931 GiB", 0), new(Disk, "Example reader", 0), new(Disk, "Twin stick | 14 GiB", 0), new(Disk, "Twin stick | 29 GiB", 0)];
        Require(late.Resolve(Disk, "Example SSD") == "Example SSD" && late.Resolve(Disk, "Example SSD", "931 GiB") == "Example SSD | 931 GiB"
            && late.Resolve(Network, "Example SSD") == "Example SSD", "A layout that remembers nothing renamed a device.");
        late.Arrange(drives);
        Require(late.Hide(drives[0], drives) && late.Hide(drives[1], drives) && late.Hide(drives[2], drives), "The layout with late capacities was not built.");
        Require(late.Resolve(Disk, "Example SSD") == "Example SSD | 931 GiB" && late.Resolve(Disk, "Example SSD", "931 GiB") == "Example SSD | 931 GiB",
            "A hidden disk lost its name while its capacity was not read yet.");
        Require(late.Resolve(Disk, "Example reader") == "Example reader" && late.Resolve(Disk, "Example reader", "29 GiB") == "Example reader",
            "A card reader hidden without a card got another name with a card.");
        Require(late.Resolve(Disk, "Example SSD", "465 GiB") == "Example SSD | 465 GiB" && late.Resolve(Disk, "Twin stick", "29 GiB") == "Twin stick | 29 GiB"
            && late.Resolve(Disk, "Twin stick") == "Twin stick | 14 GiB" && late.Resolve(Disk, "Example") == "Example" && late.Resolve(Gpu, "Example SSD") == "Example SSD",
            "A disk of another capacity, another model or another kind took the name of a remembered disk.");
        Require(late.Place(drives[3], drives[0], false) && late.Resolve(Disk, "Twin stick") == "Twin stick" && late.Resolve(Disk, "Twin stick", "14 GiB") == "Twin stick | 14 GiB",
            "A disk without a capacity took one of two remembered names of its model.");

        DeviceKey cpu = new(Cpu, "", 0), memory = new(Memory, "", 0), diskA = new(Disk, "Disk A", 0), diskB = new(Disk, "Disk B", 0), diskC = new(Disk, "Disk C", 0),
            gpu = new(Gpu, "Adapter G", 0), netA = new(Network, "Adapter A", 0), netB = new(Network, "Adapter B", 0), netC = new(Network, "Adapter C", 0);
        DeviceKey[] all = [cpu, memory, diskA, diskB, netA, netB];
        static bool[] Listed(int count, int except = -1) { var listed = new bool[count]; for (int i = 0; i < count; ++i) listed[i] = i != except; return listed; }
        DeviceKey[] Visible(DeviceLayout source, DeviceKey[] devices, int unlisted = -1) =>
            source.Shown(devices, source.Arrange(devices), Listed(devices.Length, unlisted)).Select(index => devices[index]).ToArray();

        var layout = new DeviceLayout();
        Require(layout.IsDefault && layout.Arrange(all).SequenceEqual([0, 1, 2, 3, 4, 5]) && Visible(layout, all).SequenceEqual(all)
            && layout.OrderText == "" && layout.HiddenText == "" && !layout.Reset(), "A new layout did not show every device in the default order.");
        Require(!layout.Place(netB, netB, true) && !layout.Place(netB, netC, true) && !layout.Place(netC, cpu, false) && layout.IsDefault,
            "A move onto itself or with a device that is not connected changed the order.");
        Require(layout.Place(netB, cpu, false) && !layout.IsDefault && layout.Arrange(all).SequenceEqual([5, 0, 1, 2, 3, 4]),
            "Moving the last device to the top did not become the user's order.");
        Require(layout.Hide(diskA, Visible(layout, all)) && !layout.Hide(diskA, Visible(layout, all)) && !layout.Hide(netC, Visible(layout, all))
            && Visible(layout, all).SequenceEqual([netB, cpu, memory, diskB, netA]), "A hidden device stayed in the list, or a device outside the list was hidden.");
        Require(Visible(layout, all, 5).SequenceEqual([cpu, memory, diskB, netA]), "A device the network filter leaves out was listed.");

        DeviceKey[] fewer = [cpu, memory, diskA, netA];
        Require(layout.Arrange(fewer).SequenceEqual([0, 1, 2, 3]) && Visible(layout, fewer).SequenceEqual([cpu, memory, netA])
            && layout.Arrange(all).SequenceEqual([5, 0, 1, 2, 3, 4]) && Visible(layout, all).SequenceEqual([netB, cpu, memory, diskB, netA]),
            "A disconnected device lost its place, or a hidden one its flag, before it returned.");
        DeviceKey[] none = [];
        Require(Visible(layout, none).Length == 0 && layout.Arrange(all).SequenceEqual([5, 0, 1, 2, 3, 4]) && !layout.IsDefault,
            "An empty device list, as before the first sample, cleared the layout.");

        DeviceKey[] more = [cpu, memory, diskA, diskB, diskC, gpu, netA, netB, netC];
        Require(layout.Arrange(more).SequenceEqual([7, 0, 1, 2, 3, 4, 5, 6, 8]) && Visible(layout, more).SequenceEqual([netB, cpu, memory, diskB, diskC, gpu, netA, netC]),
            "A new device did not join the end of its kind, or the first of a kind did not follow its default neighbour.");
        var leading = new DeviceLayout();
        leading.Arrange([memory, diskA]); leading.Place(diskA, memory, false);
        Require(leading.Arrange([cpu, memory, diskA, gpu]).SequenceEqual([0, 2, 3, 1]), "A new first device of the default order did not lead the user's order.");

        var single = new DeviceLayout();
        DeviceKey[] pair = [cpu, memory];
        Require(single.Hide(memory, Visible(single, pair)) && !single.Hide(cpu, Visible(single, pair)) && Visible(single, pair).SequenceEqual([cpu]),
            "The last visible device was hidden.");
        single.Restore("c0:;m0:", null);
        Require(Visible(single, pair).SequenceEqual([cpu]) && Visible(single, pair, 0).SequenceEqual([memory]) && !single.Hide(cpu, Visible(single, pair))
            && single.Show(cpu) && !single.Show(cpu) && Visible(single, pair).SequenceEqual([cpu]) && single.HiddenText == "m0:",
            "A layout that hides every device left the list empty, or showing a device again did not clear its flag.");

        Require(layout.Reset() && layout.IsDefault && layout.Arrange(more).SequenceEqual([0, 1, 2, 3, 4, 5, 6, 7, 8]) && Visible(layout, more).SequenceEqual(more),
            "Reset did not return every device in the default order.");
        layout.Arrange(all);
        Require(layout.Place(cpu, memory, true) && layout.OrderText == "m0:;c0:;d0:Disk A;d0:Disk B;n0:Adapter A;n0:Adapter B" && layout.Place(cpu, memory, false)
            && layout.IsDefault && layout.OrderText == "", "Moving a device back to its default place did not return to the default order.");

        string[] awkward = ["Adaptér ž=š;x|y%z \"q\" \\ \t\r\n #2", "", " ", "%0041", "\ud800", "síť 🙂 网络", new string(';', 40), "n0:c0:;", "Example(R) Wi-Fi 6 Adapter 160MHz"];
        foreach (string name in awkward)
            Require(Unescape(Escape(name)) == name && Escape(name).All(letter => letter is >= ' ' and <= '~' and not (';' or '=' or '"' or '\\')),
                "A device name did not survive escaping, or its escaped form can break the session line.");
        Require(Escape("Example(R) Wi-Fi 6 Adapter 160MHz") == "Example(R) Wi-Fi 6 Adapter 160MHz" && Escape("a;b=c%") == "a%003Bb%003Dc%0025" && Unescape("%017E%0020x") == "ž x",
            "Escaping changed plain characters or did not use four hexadecimal digits.");
        var named = awkward.Select((name, index) => new DeviceKey(index % 2 == 0 ? Network : Disk, name, index % 3)).ToArray();
        var saved = new DeviceLayout();
        saved.Arrange(named);
        Require(saved.Place(named[^1], named[0], false) && saved.Hide(named[0], named) && saved.Hide(named[4], named), "The layout with awkward names was not built.");
        var session = SessionState.Parse([HiddenKey + "=" + saved.HiddenText, OrderKey + "=" + saved.OrderText]);
        var restored = new DeviceLayout();
        restored.Restore(session.GetValueOrDefault(HiddenKey), session.GetValueOrDefault(OrderKey));
        Require(restored.OrderText == saved.OrderText && restored.HiddenText == saved.HiddenText && saved.OrderText.Length > 0 && saved.HiddenText.Length > 0
            && restored.Arrange(named).SequenceEqual(saved.Arrange(named)) && restored.Arrange(named)[0] == named.Length - 1
            && Visible(restored, named).SequenceEqual(Visible(saved, named)) && Visible(restored, named).Length == named.Length - 2,
            "A layout with awkward device names did not survive the session file.");
        var values = new Dictionary<string, string>();
        saved.Save(values); new DeviceLayout().Save(values);
        Require(values.Count == 2 && values[HiddenKey] == saved.HiddenText && values[OrderKey] == saved.OrderText, "The session values did not get the layout, or the default layout wrote one.");

        foreach (string damaged in new[] { "x0:a", "n:a", "n0", "n0a", ":a", "n0:a;", ";n0:a", "n0:%12", "n0:%zzzz", "n0:a%", "n0:a;n0:a", "n-1:a", "n+1:a", "n 1:a",
            "n12345678901:a", "N0:a", "n0:a;;d0:b", new string('a', MaxOrderText + 1) })
            Require(Parse(damaged, MaxOrderText) is null, "A damaged list was read: " + damaged);
        Require(Parse(null, 8) is { Count: 0 } && Parse("", 8) is { Count: 0 } && Parse("n0:a;d12:b", 8) is null
            && Parse("n0:a;d12:b|c;c0:;n1:a", 64) is [{ Kind: Network, Name: "a", Ordinal: 0 }, { Kind: Disk, Name: "b|c", Ordinal: 12 }, { Kind: Cpu, Name: "", Ordinal: 0 }, { Ordinal: 1 }],
            "A valid list was not read, or the length limit was not enforced.");
        string crowd = string.Join(';', Enumerable.Range(0, MaxEntries + 1).Select(index => "n" + index.ToString(CultureInfo.InvariantCulture) + ":a"));
        Require(Parse(crowd, MaxOrderText) is null && Parse(crowd[..crowd.LastIndexOf(';')], MaxOrderText) is { Count: MaxEntries }, "The number of saved devices was not limited.");
        restored.Restore("n0:a;broken", saved.OrderText);
        Require(restored.HiddenText == "" && restored.OrderText == saved.OrderText, "A damaged hidden list was applied, or it also dropped the valid order.");
        restored.Restore(saved.HiddenText, "broken");
        Require(restored.OrderText == "" && restored.HiddenText == saved.HiddenText && !restored.IsDefault, "A damaged order was applied, or it also dropped the valid hidden list.");
        restored.Restore("broken", "n0:a;n0:a");
        Require(restored.IsDefault, "Damaged session values did not fall back to the default layout.");

        var crowded = new DeviceLayout();
        var gone = Enumerable.Range(0, 100).Select(index => new DeviceKey(Disk, "Unplugged disk with a long model name", index)).ToArray();
        var here = Enumerable.Range(0, 100).Select(index => new DeviceKey(Network, "Virtual adapter with a long description", index)).ToArray();
        crowded.Arrange([.. gone, .. here]);
        Require(crowded.Place(here[^1], gone[0], false) && crowded.Hide(here[0], here) && crowded.Hide(gone[0], gone), "The crowded layout was not built.");
        crowded.Arrange(here);
        var kept = Parse(crowded.OrderText, MaxOrderText);
        Require(kept is { Count: > 80 and <= MaxEntries } && crowded.OrderText.Length <= MaxOrderText && kept[0] == here[^1] && kept.All(key => key.Kind == Network)
            && crowded.HiddenText == "d0:Unplugged disk with a long model name;n0:Virtual adapter with a long description",
            "A list over the limits was not cut to them, or connected devices were cut before disconnected ones.");
        crowded.Arrange([]);
        Require(Parse(crowded.OrderText, MaxOrderText) is { Count: > 80 and <= MaxEntries } cut && cut[0] == here[^1] && cut[1] == gone[0],
            "A layout saved before the first sample was not cut from its end.");

        var rows = new ObservableCollection<string>(["a", "b", "c", "d"]);
        var changes = new List<(NotifyCollectionChangedAction Action, string? Row)>();
        rows.CollectionChanged += (_, args) => changes.Add((args.Action, (args.NewItems ?? args.OldItems)?[0] as string));
        bool Synced(params string[] wanted) { changes.Clear(); Sync(rows, wanted); return rows.SequenceEqual(wanted); }
        const NotifyCollectionChangedAction Add = NotifyCollectionChangedAction.Add, Remove = NotifyCollectionChangedAction.Remove;
        Require(Synced("a", "b", "c", "d") && changes.Count == 0, "An unchanged device list was touched.");
        Require(Synced("a", "c", "d") && changes is [(Remove, "b")], "Hiding one device touched other rows.");
        Require(Synced("a", "b", "c", "d") && changes is [(Add, "b")], "Showing one device touched other rows.");
        Require(Synced("a", "c", "b", "d") && changes is [(Remove, "b"), (Add, "b")], "A device that moved down was not the only row touched.");
        Require(Synced("b", "a", "c", "d") && changes is [(Remove, "b"), (Add, "b")], "A device that moved up was not the only row touched.");
        Require(Synced("a", "c", "d", "b") && changes is [(Remove, "b"), (Add, "b")] && Synced("b", "a", "c", "d") && changes is [(Remove, "b"), (Add, "b")],
            "A device that moved to the other end was not the only row touched.");
        Require(Synced("e", "d") && changes is [(Remove, "c"), (Remove, "a"), (Remove, "b"), (Add, "e")] && Synced() && rows.Count == 0, "A replaced device list was not followed.");

        string[] tiles = ["cpu", "memory", "disk a", "disk b", "net a", "net b"];
        var shown = new ObservableCollection<string>();
        var list = new DeviceList<string>(shown);
        changes.Clear();
        shown.CollectionChanged += (_, args) => {
            changes.Add((args.Action, (args.NewItems ?? args.OldItems)?[0] as string));
            Require(args.Action is Add or Remove, "The device list got a notification that makes it rebuild every tile.");
        };
        bool Tiles(params string[] wanted) => shown.SequenceEqual(wanted);
        bool Changed(params (NotifyCollectionChangedAction, string?)[] wanted) { bool same = changes.SequenceEqual(wanted); changes.Clear(); return same; }
        list.Update(tiles, all, Listed(all.Length));
        Require(Tiles(tiles) && list.Listed.SequenceEqual(tiles) && list.Hidden == 0 && changes.Count == tiles.Length && !list.Syncing, "The device list did not start with every device.");
        changes.Clear();
        list.Update(tiles, all, Listed(all.Length)); list.Refresh();
        Require(Changed(), "A refresh of an unchanged device set touched the tiles.");
        Require(list.CanMove("net b", -1) && !list.CanMove("net b", 1) && !list.CanMove("cpu", -1) && !list.CanMove("ghost", 1) && !list.Move("net b", 1)
            && !list.Move("cpu", -1) && !list.Move("ghost", 1) && !list.Move("net b", -2) && Changed() && list.Layout.IsDefault, "A move past the end of the list or of an unknown row was accepted.");
        Require(list.Move("net b", -1) && Tiles("cpu", "memory", "disk a", "disk b", "net b", "net a") && Changed((Remove, "net a"), (Add, "net a")),
            "Moving a tile up did not leave its own row in place and move the neighbour.");
        Require(list.Move("net b", 1) && Tiles(tiles) && Changed((Remove, "net a"), (Add, "net a")) && list.Layout.IsDefault,
            "Moving a tile back down did not leave its own row in place, or the default order was not recognised.");
        Require(list.CanHide("disk a") && !list.CanHide("ghost") && list.Hide("disk a") && !list.Hide("disk a") && !list.Hide("ghost") && Changed((Remove, "disk a"))
            && Tiles("cpu", "memory", "disk b", "net a", "net b") && list.Listed.SequenceEqual(tiles) && list.Hidden == 1, "Hiding a device did not take only its tile out.");
        Require(list.Move("disk b", -1) && Tiles("cpu", "disk b", "memory", "net a", "net b") && Changed((Remove, "memory"), (Add, "memory"))
            && list.Listed.SequenceEqual(["cpu", "disk b", "memory", "disk a", "net a", "net b"]), "A move across a hidden device did not follow the visible tiles.");

        // The list reorders by taking the dragged row out of the collection and putting it back at the drop place.
        void Drag(string row, int to) { shown.Remove(row); shown.Insert(to, row); changes.Clear(); list.Adopt(row); list.Refresh(); }
        Drag("net b", 0);
        Require(Tiles("net b", "cpu", "disk b", "memory", "net a") && Changed() && list.Listed.SequenceEqual(["net b", "cpu", "disk b", "memory", "disk a", "net a"]),
            "A tile dragged to the top was put elsewhere by the layout.");
        Drag("cpu", 4);
        Require(Tiles("net b", "disk b", "memory", "net a", "cpu") && Changed() && list.Listed.SequenceEqual(["net b", "disk b", "memory", "disk a", "net a", "cpu"]),
            "A tile dragged to the end was put elsewhere by the layout.");
        Drag("net a", 1);
        Require(Tiles("net b", "net a", "disk b", "memory", "cpu") && Changed(), "A tile dragged into the middle was put elsewhere by the layout.");
        list.Adopt("ghost");
        Require(list.Show("disk a") && !list.Show("disk a") && !list.Show("ghost") && Tiles("net b", "net a", "disk b", "memory", "disk a", "cpu") && Changed((Add, "disk a"))
            && list.Hidden == 0, "A device shown again did not return to its place.");

        list.Update(tiles, all, Listed(all.Length, 4));
        Require(Tiles("net b", "disk b", "memory", "disk a", "cpu") && Changed((Remove, "net a")) && list.Listed.Count == 5 && list.Hidden == 0, "A device the network filter leaves out stayed listed.");
        list.Update(tiles, all, Listed(all.Length));
        Require(Tiles("net b", "net a", "disk b", "memory", "disk a", "cpu") && Changed((Add, "net a")), "A device the network filter lists again did not return to its place.");
        string[] unplugged = ["cpu", "memory", "disk a", "net a", "net b"];
        list.Update(unplugged, [cpu, memory, diskA, netA, netB], Listed(5));
        Require(Tiles("net b", "net a", "memory", "disk a", "cpu") && Changed((Remove, "disk b")) && !list.Hide("disk b"), "An unplugged device stayed in the list.");
        list.Update(tiles, all, Listed(all.Length));
        Require(Tiles("net b", "net a", "disk b", "memory", "disk a", "cpu") && Changed((Add, "disk b")), "A device plugged in again did not return to its place.");

        string orderText = list.Layout.OrderText;
        var again = new ObservableCollection<string>();
        var next = new DeviceList<string>(again);
        Require(list.Hide("memory") && Changed((Remove, "memory")), "A device was not hidden before the restart.");
        next.Restore(list.Layout.HiddenText, list.Layout.OrderText);
        Require(again.Count == 0 && next.Listed.Count == 0 && !next.Layout.IsDefault, "A layout restored before the first sample listed a device.");
        next.Update(tiles, all, Listed(all.Length));
        Require(again.SequenceEqual(shown) && next.Listed.SequenceEqual(list.Listed) && next.Hidden == 1 && next.Layout.OrderText == orderText && orderText.Length > 0,
            "The list after a restart did not show the saved order without the hidden device.");

        foreach (string tile in new[] { "net b", "net a", "disk b", "disk a" }) Require(list.Hide(tile), "A device could not be hidden while others were visible.");
        Require(Tiles("cpu") && !list.CanHide("cpu") && !list.Hide("cpu") && list.Hidden == 5 && list.Listed.Count == 6, "The last visible device was hidden.");
        changes.Clear();
        Require(list.Reset() && !list.Reset() && Tiles(tiles) && list.Hidden == 0 && list.Layout.IsDefault
            && Changed((Add, "memory"), (Add, "disk a"), (Add, "disk b"), (Add, "net a"), (Add, "net b")), "Reset did not bring every device back in the default order.");
    }
}

/// <summary>
/// The tiles of the Performance list under a <see cref="DeviceLayout"/>: keeps the bound collection at the devices the layout
/// shows and turns what the user does with a tile into the layout.
/// </summary>
internal sealed class DeviceList<T>(ObservableCollection<T> shown) where T : class
{
    private readonly Dictionary<T, DeviceKey> keyOf = [];
    private readonly List<T> listed = [];
    private T[] rows = [];
    private DeviceKey[] keys = [];
    private bool[] included = [];

    internal DeviceLayout Layout { get; } = new();
    /// <summary>Every device the network filter lists, hidden ones included, in the order of the list.</summary>
    internal IReadOnlyList<T> Listed => listed;
    internal int Hidden => Math.Max(0, listed.Count - shown.Count);
    /// <summary>True while this class changes the collection; any other change is the list moving a tile the user dragged.</summary>
    internal bool Syncing { get; private set; }

    /// <summary>Takes the devices in the default order with their keys and whether the network filter lists them.</summary>
    internal void Update(T[] devices, DeviceKey[] deviceKeys, bool[] deviceListed)
    {
        rows = devices; keys = deviceKeys; included = deviceListed;
        keyOf.Clear();
        for (int i = 0; i < rows.Length; ++i) keyOf[rows[i]] = keys[i];
        Refresh();
    }

    internal void Refresh()
    {
        var arranged = Layout.Arrange(keys);
        listed.Clear();
        foreach (int index in arranged) if (included[index]) listed.Add(rows[index]);
        var wanted = Layout.Shown(keys, arranged, included).ConvertAll(index => rows[index]);
        Syncing = true;
        try { DeviceLayout.Sync(shown, wanted); } finally { Syncing = false; }
    }

    internal void Restore(string? hidden, string? order) { Layout.Restore(hidden, order); Refresh(); }

    internal bool Reset()
    {
        if (!Layout.Reset()) return false;
        Refresh();
        return true;
    }

    internal bool CanHide(T row) => shown.Count > 1 && shown.Contains(row);

    internal bool Hide(T row)
    {
        if (!keyOf.TryGetValue(row, out var key)) return false;
        var visible = new List<DeviceKey>(shown.Count);
        foreach (var tile in shown) if (keyOf.TryGetValue(tile, out var other)) visible.Add(other);
        if (!Layout.Hide(key, visible)) return false;
        Refresh();
        return true;
    }

    internal bool Show(T row)
    {
        if (!keyOf.TryGetValue(row, out var key) || !Layout.Show(key)) return false;
        Refresh();
        return true;
    }

    internal bool CanMove(T row, int step)
    {
        int index = shown.IndexOf(row);
        return index >= 0 && index + step >= 0 && index + step < shown.Count;
    }

    /// <summary>Moves a tile one place up (-1) or down (1) among the shown ones.</summary>
    internal bool Move(T row, int step)
    {
        int index = shown.IndexOf(row), other = index + step;
        if (step is not (-1 or 1) || !CanMove(row, step) || !keyOf.TryGetValue(row, out var key)
            || !keyOf.TryGetValue(shown[other], out var anchor) || !Layout.Place(key, anchor, step > 0)) return false;
        // The neighbour changes places, so the moved tile keeps its container and with it the selection and the keyboard focus.
        var neighbour = shown[other];
        Syncing = true;
        try { shown.RemoveAt(other); shown.Insert(index, neighbour); } finally { Syncing = false; }
        Refresh();
        return true;
    }

    /// <summary>Takes over the place the list gave a tile the user dragged there.</summary>
    internal void Adopt(T row)
    {
        int index = shown.IndexOf(row);
        if (index < 0 || shown.Count < 2 || !keyOf.TryGetValue(row, out var key)
            || !keyOf.TryGetValue(shown[index > 0 ? index - 1 : 1], out var anchor)) return;
        Layout.Place(key, anchor, index > 0);
    }
}
