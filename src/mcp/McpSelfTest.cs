using System.Diagnostics;
using System.Text;
using System.Text.Json;
using NksTaskMgr.Native;

namespace NksTaskMgr.Mcp;

/// <summary>
/// <c>--self-test</c>: the protocol and every tool with invented data (including values that must never leave), then the real
/// program as a child process over real pipes. It opens no window and changes nothing outside a temporary folder it removes.
/// </summary>
internal static class McpSelfTest
{
    /// <summary>Everything the invented machine contains that must never appear in an answer.</summary>
    internal static readonly string[] Poison = [
        "jdoe", "SECRET-ARGS", "svc.account", "192.0.2.44", "2001:db8", "HomeWifi-SSID-POISON", "SERIAL-POISON", "Jane-Home-Alias-POISON",
        "00:11:22:33:44:55", "S-1-5-21-1111111111", "DEVICE-PATH-POISON", "WINDOW-TITLE-POISON", "NOTE-POISON", "HANDLE-POISON", "0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0", "VPN-PROFILE-POISON", "LUID-POISON-777", "TUNNEL-PROFILE-POISON", "DIALUP-PROFILE-POISON"
    ];

    private static int checks;
    private static readonly List<string> failures = [];

    private static void Check(bool condition, string what)
    {
        ++checks;
        if (!condition) failures.Add(what);
    }

    internal static int Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "nks-mcp-check-" + Environment.ProcessId + "-" + Environment.TickCount64);
        Directory.CreateDirectory(root);
        try {
            Protocol(root);
            Tools(root);
            Reader();
            Privacy();
            LiveProgram(root);
        } catch (Exception error) {
            failures.Add("The checks stopped: " + error.GetType().Name + " " + error.Message);
        } finally {
            try { Directory.Delete(root, true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        Console.Out.WriteLine(failures.Count == 0 ? $"MCP-SELFTEST-OK checks={checks}" : $"MCP-SELFTEST-FAILED checks={checks} failures={failures.Count}");
        foreach (string failure in failures) Console.Out.WriteLine("  " + failure);
        return failures.Count == 0 ? 0 : 1;
    }

    // ---- in-process runs ----

    private static string Line(object id, string method, string? parameters = null)
        => $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"{method}\"{(parameters is null ? "" : ",\"params\":" + parameters)}}}";

    private const string InitializeParameters = "{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{},\"clientInfo\":{\"name\":\"check\\u0001client\",\"version\":\"1.0\"}}";

    private static List<JsonDocument> Ask(IMcpData data, McpAccess access, params string[] lines)
    {
        var input = new MemoryStream(Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"));
        return Ask(data, access, input);
    }

    private static List<JsonDocument> Ask(IMcpData data, McpAccess access, Stream input, int? expectedExit = 0)
    {
        var output = new MemoryStream();
        int exit = new McpServer(data, access, input, output).Run();
        Check(exit == expectedExit, "The server ended with exit code " + exit);
        var documents = new List<JsonDocument>();
        foreach (string text in Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)) documents.Add(JsonDocument.Parse(text));
        return documents;
    }

    private static string Text(JsonDocument answer) => answer.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString() ?? "";
    private static bool IsError(JsonDocument answer) => answer.RootElement.GetProperty("result").GetProperty("isError").GetBoolean();
    private static int ErrorCode(JsonDocument answer) => answer.RootElement.TryGetProperty("error", out var error) ? error.GetProperty("code").GetInt32() : 0;

    private static McpAccess Allowed(string root, bool on)
    {
        var access = new McpAccess(root);
        string path = Path.Combine(root, McpAccess.PermissionFile);
        if (on) File.WriteAllText(path, "enabled=1\n"); else if (File.Exists(path)) File.Delete(path);
        return access;
    }

    private static void Guard(string what, Action action)
    {
        try { action(); }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException or JsonException or IndexOutOfRangeException or ArgumentOutOfRangeException or FormatException)
        { Check(false, what + " could not be checked: " + error.GetType().Name + " " + error.Message); }
    }

    private static void Protocol(string root)
    {
        var access = Allowed(root, true);
        var data = new FakeData();
        var answers = Ask(data, access, Line(1, "tools/list"), Line(2, "initialize", InitializeParameters), Line(3, "ping"), "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}",
            Line("\"abc\"", "tools/list"), Line(4, "initialize", InitializeParameters), Line(5, "resources/list"), Line(6, "tools/call", "{}"), Line(7, "tools/call", "{\"name\":\"nothing\"}"),
            Line(8, "tools/call", "{\"name\":\"processes\",\"arguments\":[1]}"));
        Check(answers.Count == 9, "A notification got an answer or a request got none: " + answers.Count);
        Check(ErrorCode(answers[0]) == -32600, "tools/list before initialize was not refused.");
        var init = answers[1].RootElement.GetProperty("result");
        Check(init.GetProperty("protocolVersion").GetString() == "2025-06-18" && init.GetProperty("serverInfo").GetProperty("name").GetString() == "nks-taskmgr"
            && init.GetProperty("capabilities").TryGetProperty("tools", out _) && !init.GetProperty("capabilities").TryGetProperty("resources", out _), "initialize answered wrongly.");
        Check(answers[2].RootElement.GetProperty("result").ValueKind == JsonValueKind.Object, "ping failed.");
        Check(answers[3].RootElement.GetProperty("id").GetString() == "abc" && answers[3].RootElement.GetProperty("result").GetProperty("tools").GetArrayLength() == McpTools.All.Length, "tools/list or a string id failed.");
        Check(ErrorCode(answers[4]) == -32600, "A second initialize was accepted.");
        Check(ErrorCode(answers[5]) == -32601, "An unknown method was not -32601.");
        Check(ErrorCode(answers[6]) == -32602, "tools/call without a name was not -32602.");
        Check(ErrorCode(answers[7]) == -32602 && answers[7].RootElement.GetProperty("error").GetProperty("message").GetString()!.Contains("Unknown tool"), "An unknown tool was not -32602.");
        Check(ErrorCode(answers[8]) == -32602 || IsError(answers[8]), "Arguments that are not an object were accepted.");
        foreach (string version in new[] { "2025-11-25", "2025-03-26", "2024-11-05" }) {
            var reply = Ask(data, access, Line(1, "initialize", $"{{\"protocolVersion\":\"{version}\"}}"));
            Check(reply[0].RootElement.GetProperty("result").GetProperty("protocolVersion").GetString() == version, "The version " + version + " was not echoed.");
        }
        var newer = Ask(data, access, Line(1, "initialize", "{\"protocolVersion\":\"2099-01-01\"}"));
        Check(newer[0].RootElement.GetProperty("result").GetProperty("protocolVersion").GetString() == McpServer.SupportedVersions[0], "An unknown version was not answered with the newest one.");
        Check(ErrorCode(Ask(data, access, Line(1, "initialize", "{}"))[0]) == -32602, "initialize without a version was accepted.");

        // Broken and oversized lines end one message, never the session.
        var broken = Ask(data, access, "{not json", "[1,2]", "42", "{\"jsonrpc\":\"1.0\",\"id\":1,\"method\":\"ping\"}", "{\"jsonrpc\":\"2.0\",\"id\":{},\"method\":\"ping\"}", "   ",
            "{\"jsonrpc\":\"2.0\",\"id\":9}", Line(1, "initialize", InitializeParameters), Line(2, "ping"));
        Check(broken.Count == 8 && ErrorCode(broken[0]) == -32700 && ErrorCode(broken[1]) == -32600 && ErrorCode(broken[2]) == -32600 && ErrorCode(broken[3]) == -32600
            && ErrorCode(broken[4]) == -32600 && ErrorCode(broken[5]) == -32600 && ErrorCode(broken[6]) == 0 && broken[7].RootElement.GetProperty("id").GetInt32() == 2, "A broken line changed the session: " + broken.Count);
        Check(broken[0].RootElement.GetProperty("id").ValueKind == JsonValueKind.Null, "A parse error carried an id.");
        var longLine = new byte[McpServer.MaximumLineBytes + 100];
        Array.Fill(longLine, (byte)'a');
        var oversized = new MemoryStream();
        oversized.Write(longLine); oversized.WriteByte((byte)'\n');
        oversized.Write(Encoding.UTF8.GetBytes(Line(1, "initialize", InitializeParameters) + "\r\n" + Line(2, "ping")));
        oversized.Position = 0;
        var afterLong = Ask(data, access, oversized);
        Check(afterLong.Count == 3 && ErrorCode(afterLong[0]) == -32600 && afterLong[1].RootElement.GetProperty("id").GetInt32() == 1 && afterLong[2].RootElement.GetProperty("id").GetInt32() == 2,
            "A line over the limit, a CRLF ending or a last line without a newline was handled wrongly: " + afterLong.Count);
        Check(Ask(data, access, new MemoryStream([])).Count == 0, "An empty input produced output.");
        var endless = new MemoryStream(longLine);
        var cut = Ask(data, access, endless);
        Check(cut.Count == 1 && ErrorCode(cut[0]) == -32600, "An oversized last line without a newline was not reported.");

        // The answer is limited.
        var big = new FakeData { NameLength = 6000 };
        var tooBig = Ask(big, access, Line(1, "initialize", InitializeParameters), Line(2, "tools/call", "{\"name\":\"processes\",\"arguments\":{\"limit\":200}}"));
        Check(IsError(tooBig[1]) && Text(tooBig[1]).Contains("larger than"), "An answer over the limit was sent.");
        var small = Ask(big, access, Line(1, "initialize", InitializeParameters), Line(2, "tools/call", "{\"name\":\"processes\",\"arguments\":{\"limit\":3}}"));
        Check(!IsError(small[1]) && Text(small[1]).Length < McpServer.MaximumAnswerBytes, "A small answer was refused.");

        // A broken source of data is an error result, not the end of the server.
        var failing = Ask(new FakeData { Fail = true }, access, Line(1, "initialize", InitializeParameters), Line(2, "tools/call", "{\"name\":\"services\"}"), Line(3, "ping"));
        Check(IsError(failing[1]) && !Text(failing[1]).Contains("jdoe") && failing[2].RootElement.TryGetProperty("result", out _), "A failing source ended the session or leaked its text.");
        foreach (var document in answers.Concat(broken).Concat(afterLong).Concat(tooBig).Concat(small).Concat(failing)) document.Dispose();
    }

    private static void Tools(string root)
    {
        var data = new FakeData();
        string deniedFolder = Path.Combine(root, "denied");
        Directory.CreateDirectory(deniedFolder);
        var denied = Allowed(deniedFolder, false);
        var allowed = Allowed(root, true);
        var calls = new List<(string Tool, string Arguments)>();
        foreach (var tool in McpTools.All) if (tool.Name != "process") calls.Add((tool.Name, "{}"));
        calls.AddRange([
            ("processes", "{\"sort\":\"memory\",\"limit\":2}"), ("processes", "{\"sort\":\"privateMemory\"}"), ("processes", "{\"sort\":\"io\"}"), ("processes", "{\"sort\":\"network\"}"),
            ("processes", "{\"sort\":\"handles\"}"), ("processes", "{\"sort\":\"threads\"}"), ("processes", "{\"sort\":\"pid\"}"), ("processes", "{\"sort\":\"name\"}"),
            ("processes", "{\"nameContains\":\"POISON\"}"), ("process", "{\"pid\":4242}"), ("process", "{\"pid\":4243}"), ("services", "{\"state\":\"running\"}"), ("services", "{\"state\":\"stopped\",\"nameContains\":\"svc\"}"),
            ("startup_entries", "{\"limit\":1}"), ("history_series", "{\"lastMinutes\":60}"), ("history_series", "{\"series\":\"" + FakeData.CpuSeriesId + "\",\"maxPoints\":4,\"lastMinutes\":60}"),
            ("history_series", "{\"series\":\"" + FakeData.DiskSeriesId + "\",\"from\":\"2026-01-01T00:00:00Z\",\"to\":\"2026-01-02T00:00:00Z\"}"),
            ("history_processes", "{\"at\":\"2026-01-01T10:00:00Z\"}"), ("history_processes", "{\"metric\":\"memory\",\"order\":\"maximum\",\"lastMinutes\":30}"),
            ("history_processes", "{\"metric\":\"networkRate\",\"order\":\"total\",\"limit\":2}"), ("app_history", "{\"days\":7,\"sort\":\"network\"}"), ("app_history", "{\"sort\":\"metered\",\"limit\":1}")]);
        var requests = new List<string> { Line(1, "initialize", InitializeParameters) };
        for (int i = 0; i < calls.Count; ++i) requests.Add(Line(i + 2, "tools/call", $"{{\"name\":\"{calls[i].Tool}\",\"arguments\":{calls[i].Arguments}}}"));

        var off = Ask(data, denied, [.. requests]);
        for (int i = 0; i < calls.Count; ++i)
            Check(IsError(off[i + 1]) && Text(off[i + 1]).Contains("turned off") && Text(off[i + 1]).Contains("Settings"), "The tool " + calls[i].Tool + " answered without the permission.");

        var on = Ask(data, allowed, [.. requests]);
        for (int i = 0; i < calls.Count; ++i) {
            string text = Text(on[i + 1]);
            Check(!IsError(on[i + 1]), $"The tool {calls[i].Tool} {calls[i].Arguments} failed: {text}");
            Check(text.Length <= McpServer.MaximumAnswerBytes, "An answer is over the limit.");
            try { using var _ = JsonDocument.Parse(text); } catch (JsonException) { Check(false, "The answer of " + calls[i].Tool + " is not JSON."); }
            foreach (string token in Poison) Check(!text.Contains(token, StringComparison.OrdinalIgnoreCase) && !text.Replace("\\\\", "\\").Contains(token, StringComparison.OrdinalIgnoreCase),
                $"The answer of {calls[i].Tool} {calls[i].Arguments} contains '{token}'.");
            Check(!text.Contains("C:\\\\Users\\\\", StringComparison.OrdinalIgnoreCase) && !text.Contains("\\\\Users\\\\", StringComparison.OrdinalIgnoreCase), "A path below a user folder was not masked in " + calls[i].Tool);
        }

        // The leak scan itself must notice a leak.
        Check(Poison.Any(token => "found 192.0.2.44 in an answer".Contains(token)) && !Poison.Any(token => "nothing to see".Contains(token)), "The leak scan does not detect a leak.");

        // What the tools do say.
        string overview = Text(on[1]);
        Check(overview.Contains("missing"), "An unavailable value was not named.");
        Guard("the overview", () => {
            using var parsed = JsonDocument.Parse(overview);
            var memory = parsed.RootElement.GetProperty("memory");
            Check(memory.TryGetProperty("physicalBytes", out _) && parsed.RootElement.GetProperty("cpu").GetProperty("model").GetString() == "Invented CPU", "The overview lost the memory or the processor.");
            Check(parsed.RootElement.GetProperty("cpu").GetProperty("missing").TryGetProperty("packagePowerWatts", out _), "A missing power reading was written as a value.");
            Check(memory.GetProperty("missing").TryGetProperty("pageFileBytes", out _) && !memory.TryGetProperty("pageFileBytes", out _), "A page file that could not be read was written as a value.");
            bool disk = false, network = false;
            foreach (var device in parsed.RootElement.GetProperty("devices").EnumerateArray()) {
                string kind = device.GetProperty("kind").GetString()!;
                disk |= kind == "disk" && device.GetProperty("model").GetString() == "Invented Disk 1TB" && device.TryGetProperty("readBytesPerSecond", out _);
                network |= kind == "network" && device.TryGetProperty("adapter", out var adapter) && adapter.GetString() == "Contoso Ethernet" && device.GetProperty("link").GetString() == "connected";
            }
            Check(disk && network, "The overview lost a disk or an adapter.");
            bool vpn = false;
            foreach (var device in parsed.RootElement.GetProperty("devices").EnumerateArray())
                vpn |= device.GetProperty("kind").GetString() == "network" && device.GetProperty("class").GetString() == "vpn" && !device.TryGetProperty("adapter", out _);
            Check(vpn && parsed.RootElement.GetProperty("inactiveVirtualAdaptersLeftOut").GetInt32() == 1, "A VPN connection shows its name, or an unused virtual adapter was listed.");
            // Windows marks a VPN connection a moment after its interface appears; until then only its type tells.
            int described = 0, links = 0;
            foreach (var device in parsed.RootElement.GetProperty("devices").EnumerateArray()) {
                if (device.GetProperty("kind").GetString() != "network") continue;
                ++links;
                if (device.TryGetProperty("adapter", out _)) ++described;
            }
            Check(links == 5 && described == 2, "A tunnel or dial-up connection that is not marked as VPN yet shows its name, or a described adapter lost its description.");
        });
        Guard("the process list", () => {
            using var processes = JsonDocument.Parse(Text(on[calls.FindIndex(c => c.Tool == "processes") + 1]));
            var list = processes.RootElement.GetProperty("processes");
            Check(list.GetArrayLength() == 3 && list[0].GetProperty("pid").GetInt32() == 4242 && list[0].TryGetProperty("networkBytesPerSecond", out _) && !list[0].TryGetProperty("missing", out _) && list[1].GetProperty("missing").TryGetProperty("networkBytesPerSecond", out _), "The process list is wrong.");
            Check(list[0].TryGetProperty("cpuPercent", out _) && !list[2].TryGetProperty("cpuPercent", out _) && list[2].GetProperty("missing").GetProperty("cpuPercent").GetString() == "first-sample"
                && list[2].GetProperty("missing").GetProperty("readBytesPerSecond").GetString() == "access-denied", "A rate of a first sample was written as a number.");
            Check(list[2].GetProperty("name").GetString()!.StartsWith("%USERPROFILE%", StringComparison.Ordinal), "A profile path in a name was not masked.");
            Check(processes.RootElement.GetProperty("cpuPercentBasis").GetString()!.Contains("one logical processor"), "The basis of the processor percentage is not stated.");
        });
        Guard("the services", () => {
            using var services = JsonDocument.Parse(Text(on[calls.FindIndex(c => c.Tool == "services" && c.Arguments == "{}") + 1]));
            bool masked = false, denied = false;
            foreach (var service in services.RootElement.GetProperty("services").EnumerateArray()) {
                masked |= service.TryGetProperty("executable", out var executable) && executable.GetString() == "%USERPROFILE%\\AppData\\Roaming\\App\\svc.exe";
                denied |= service.GetProperty("name").GetString() == "svc-denied" && service.GetProperty("missing").GetProperty("configuration").GetString() == "access-denied";
            }
            Check(masked, "The program of a service is not its path without arguments and with the profile masked.");
            Check(denied, "A service whose configuration is denied does not say so.");
        });
        Guard("the startup entries", () => {
            using var startup = JsonDocument.Parse(Text(on[calls.FindIndex(c => c.Tool == "startup_entries") + 1]));
            var entry = startup.RootElement.GetProperty("entries")[0];
            Check(entry.GetProperty("executable").GetString() == "%USERPROFILE%\\run.exe" && entry.GetProperty("location").GetString()!.StartsWith("%USERPROFILE%", StringComparison.Ordinal), "A startup entry shows its arguments or its profile path.");
        });
        Guard("the hardware", () => {
            using var hardware = JsonDocument.Parse(Text(on[calls.FindIndex(c => c.Tool == "hardware") + 1]));
            Check(hardware.RootElement.GetProperty("board").GetProperty("facts").GetProperty("System model").GetString()!.Contains("[removed]"), "An address inside a fact was not replaced.");
            foreach (var device in hardware.RootElement.GetProperty("devices").EnumerateArray())
                if (device.GetProperty("kind").GetString() == "network") {
                    var facts = device.GetProperty("facts");
                    Check(facts.EnumerateObject().All(fact => fact.Name == "Signal strength"), "A network adapter shows more than its signal.");
                }
        });
        Guard("the history course", () => {
            using var series = JsonDocument.Parse(Text(on[calls.FindIndex(c => c.Tool == "history_series" && c.Arguments.StartsWith("{\"series\":\"" + FakeData.CpuSeriesId, StringComparison.Ordinal)) + 1]));
            var points = series.RootElement.GetProperty("points");
            Check(points.GetArrayLength() == 4 && points[0].TryGetProperty("average", out _) && points[1].GetProperty("missing").GetString() == "no data recorded"
                && series.RootElement.GetProperty("gaps")[0].GetProperty("reason").GetString() == "computer was asleep", "The history course lost a value, a reason or a gap.");
        });

        // Bad parameters are errors the client can read.
        string[][] bad = [
            ["processes", "{\"sort\":\"colour\"}"], ["processes", "{\"limit\":0}"], ["processes", "{\"limit\":201}"], ["processes", "{\"limit\":\"ten\"}"], ["processes", "{\"extra\":1}"],
            ["processes", "{\"nameContains\":5}"], ["processes", "[1]"], ["process", "{}"], ["process", "{\"pid\":-1}"], ["process", "{\"pid\":999999}"], ["services", "{\"state\":\"gone\"}"],
            ["history_series", "{\"from\":\"yesterday\"}"], ["history_series", "{\"from\":\"2026-02-01T00:00:00Z\",\"to\":\"2026-01-01T00:00:00Z\"}"], ["history_series", "{\"lastMinutes\":5,\"from\":\"2026-01-01T00:00:00Z\"}"],
            ["history_series", "{\"series\":\"nope\"}"], ["history_series", "{\"maxPoints\":1000}"], ["history_processes", "{\"at\":\"2026-01-01T10:00:00Z\",\"lastMinutes\":5}"], ["history_processes", "{\"metric\":\"sound\"}"],
            ["app_history", "{\"days\":31}"], ["system_overview", "{\"x\":1}"]];
        var badRequests = new List<string> { Line(1, "initialize", InitializeParameters) };
        for (int i = 0; i < bad.Length; ++i) badRequests.Add(Line(i + 2, "tools/call", $"{{\"name\":\"{bad[i][0]}\",\"arguments\":{bad[i][1]}}}"));
        var rejected = Ask(data, allowed, [.. badRequests]);
        for (int i = 0; i < bad.Length; ++i) Check(IsError(rejected[i + 1]) && Text(rejected[i + 1]).Length > 10, $"Wrong parameters {bad[i][0]} {bad[i][1]} were not an error.");
        Check(IsError(Ask(new FakeData { NoHistory = true }, allowed, Line(1, "initialize", InitializeParameters), Line(2, "tools/call", "{\"name\":\"history_series\"}"))[1]), "A missing history was not an error.");

        // The permission is read again at every call: turning it off works at once and the last request is recorded.
        string lastPath = Path.Combine(root, McpAccess.LastFile);
        if (File.Exists(lastPath)) File.Delete(lastPath);
        string[] flipLines = [Line(1, "initialize", InitializeParameters), Line(2, "tools/call", "{\"name\":\"hardware\"}")];
        File.WriteAllText(Path.Combine(root, McpAccess.PermissionFile), "enabled=1\n");
        var fresh = new McpAccess(root);
        var first = Ask(data, fresh, flipLines);
        Check(!IsError(first[1]), "The first call after enabling failed.");
        string recorded = File.Exists(lastPath) ? File.ReadAllText(lastPath) : "";
        Check(recorded.Contains("allowed=1") && recorded.Contains("client=check client") && !recorded.Contains('\u0001') && long.TryParse(recorded.Split('\n')[0].Replace("time=", ""), out long stamp)
            && Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - stamp) < 30, "The last request was not recorded: " + recorded);
        File.WriteAllText(Path.Combine(root, McpAccess.PermissionFile), "enabled=0\n");
        Check(IsError(Ask(data, fresh, flipLines)[1]) && File.ReadAllText(lastPath).Contains("allowed=0"), "Turning the permission off did not stop the answers at once, or the refusal was not recorded.");
        foreach (string content in new[] { "enabled=true\n", "", "garbage", "enabled=1" + new string('x', 9000) }) {
            File.WriteAllText(Path.Combine(root, McpAccess.PermissionFile), content);
            Check(!allowed.Enabled(), "A damaged permission file counted as on.");
        }
        File.Delete(Path.Combine(root, McpAccess.PermissionFile));
        Check(!allowed.Enabled() && !new McpAccess(Path.Combine(root, "missing")).Enabled(), "A missing permission file counted as on.");
        foreach (var document in off.Concat(on).Concat(rejected).Concat(first)) document.Dispose();
    }

    private static void Reader()
    {
        // A line that arrives in pieces of one byte is still one line.
        var slow = new SlowStream(Encoding.UTF8.GetBytes("one\ntwo\r\n\nlast"));
        var reader = new LineReader(slow, 16);
        var seen = new List<string>();
        while (reader.Next(out var line) is var kind && kind != LineReader.Kind.End) seen.Add(kind == LineReader.Kind.Line ? Encoding.UTF8.GetString(line.Span) : "<long>");
        Check(string.Join("|", seen) == "one|two||last", "The reader split lines wrongly: " + string.Join("|", seen));
        var limited = new LineReader(new SlowStream(Encoding.UTF8.GetBytes("0123456789012345678901234567890\nok\n")), 16);
        Check(limited.Next(out _) == LineReader.Kind.TooLong && limited.Next(out var ok) == LineReader.Kind.Line && Encoding.UTF8.GetString(ok.Span) == "ok" && limited.Next(out _) == LineReader.Kind.End, "The reader did not drop a long line.");
    }

    private sealed class SlowStream(byte[] bytes) : Stream
    {
        private int position;
        public override int Read(byte[] buffer, int offset, int count) { if (position >= bytes.Length || count == 0) return 0; buffer[offset] = bytes[position++]; return 1; }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static void Privacy()
    {
        McpPrivacy.ExtraProfiles = [@"D:\Accounts\someone"];
        try {
            Check(McpPrivacy.Path(@"D:\Accounts\someone\Documents\a.txt") == @"%USERPROFILE%\Documents\a.txt", "A custom profile root was not masked.");
            Check(McpPrivacy.Path(@"C:\Users\jdoe\a.txt") == @"%USERPROFILE%\a.txt" && McpPrivacy.Path(@"\Device\HarddiskVolume3\Users\jdoe\AppData\x.exe") == @"%USERPROFILE%\AppData\x.exe"
                && McpPrivacy.Path(@"\\?\C:\Users\jdoe\x") == @"%USERPROFILE%\x" && McpPrivacy.Path(@"C:\Users\Public\Desktop\x") == @"C:\Users\Public\Desktop\x"
                && McpPrivacy.Path(@"C:\Windows\System32\a.exe") == @"C:\Windows\System32\a.exe", "Profile paths were masked wrongly.");
            Check(McpPrivacy.Text("a 192.0.2.44 b 2001:db8::5 c fe80::1 d 00-11-22-33-44-55 e S-1-5-21-1111111111-2-3-1001 f 0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0")
                == "a [removed] b [removed] c [removed] d [removed] e [removed] f [removed]", "Addresses or identifiers were not replaced: " + McpPrivacy.Text("a 192.0.2.44 b 2001:db8::5"));
            McpPrivacy.ExtraNames = ["OFFICE-PC7", "someone"];
            Check(McpPrivacy.Text("Remote client (office-pc7) of Someone, someone's") == "Remote client ([removed]) of [removed], [removed]'s", "The name of the computer or of the account was not replaced: " + McpPrivacy.Text("Remote client (office-pc7) of Someone, someone's"));
            Check(McpPrivacy.Text("OFFICE-PC70 someones x-someone") == "OFFICE-PC70 someones x-someone", "A longer word that holds a name was changed.");
            Check(McpPrivacy.Text("12:30:45 std::string C: 1.2.3 v10.0.1") == "12:30:45 std::string C: 1.2.3 v10.0.1", "Ordinary text was changed.");
            Check(McpPrivacy.Executable("\"C:\\Program Files\\App\\a.exe\" -x --y") == @"C:\Program Files\App\a.exe" && McpPrivacy.Executable(@"C:\Program Files\App\a.exe /s")
                == @"C:\Program Files\App\a.exe" && McpPrivacy.Executable("cmd /c x") == "cmd" && McpPrivacy.Executable("  ") == "", "The program of a command line was cut wrongly.");
            Check(McpPrivacy.SensitiveFact("Adresa IPv4") && McpPrivacy.SensitiveFact("Sériové číslo") && McpPrivacy.SensitiveFact("Název sítě") && !McpPrivacy.SensitiveFact("Teplota"), "Facts were classified wrongly.");
        } finally { McpPrivacy.ExtraProfiles = []; McpPrivacy.ExtraNames = []; }
        var schema = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in McpTools.All) {
            Check(schema.Add(tool.Name) && tool.Description.Length > 40 && tool.Name == tool.Name.ToLowerInvariant(), "A tool name repeats or is malformed: " + tool.Name);
            try { using var parsed = JsonDocument.Parse(tool.Schema); Check(parsed.RootElement.GetProperty("type").GetString() == "object" && parsed.RootElement.GetProperty("additionalProperties").ValueKind == JsonValueKind.False, "The schema of " + tool.Name + " is not a closed object."); }
            catch (JsonException) { Check(false, "The schema of " + tool.Name + " is not JSON."); }
            using var properties = JsonDocument.Parse(tool.Schema);
            var declared = properties.RootElement.GetProperty("properties").EnumerateObject().Select(property => property.Name).Order().ToArray();
            Check(declared.SequenceEqual(tool.Arguments.Order()), "The arguments of " + tool.Name + " differ from its schema.");
        }
        foreach (var document in Ask(new FakeData(), Allowed(Path.GetTempPath(), false), Line(1, "initialize", InitializeParameters), Line(2, "tools/list")).Skip(1)) {
            foreach (var tool in document.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()) {
                var hints = tool.GetProperty("annotations");
                Check(hints.GetProperty("readOnlyHint").GetBoolean() && !hints.GetProperty("destructiveHint").GetBoolean() && !hints.GetProperty("openWorldHint").GetBoolean(), "A tool is not marked read-only: " + tool.GetProperty("name").GetString());
            }
            document.Dispose();
        }
    }

    // ---- the real program over real pipes ----

    private static void LiveProgram(string root)
    {
        string? self = Environment.ProcessPath;
        if (self is null || !Path.GetFileName(self).Equals("nks-taskmgr-mcp.exe", StringComparison.OrdinalIgnoreCase)) { Console.Out.WriteLine("Process checks skipped: not running as the published program."); return; }
        string data = Path.Combine(root, "child-data"), copyFolder = Path.Combine(root, "copy");
        Directory.CreateDirectory(data); Directory.CreateDirectory(copyFolder);

        string[] session = [Line(1, "initialize", InitializeParameters), "{broken", Line(2, "tools/list"), Line(3, "tools/call", "{\"name\":\"system_overview\"}")];
        var offAnswers = Child(self, data, session, 30_000, out int offExit);
        Check(offExit == 0 && offAnswers.Length == 4 && offAnswers[1].Contains("-32700") && offAnswers[3].Contains("turned off"), "The program without permission answered wrongly (exit " + offExit + ").");

        File.WriteAllText(Path.Combine(data, McpAccess.PermissionFile), "enabled=1\n");
        string[] live = [Line(1, "initialize", InitializeParameters), Line(2, "tools/call", "{\"name\":\"system_overview\"}"), Line(3, "tools/call", "{\"name\":\"processes\",\"arguments\":{\"limit\":200}}"),
            Line(4, "tools/call", "{\"name\":\"process\",\"arguments\":{\"pid\":" + Environment.ProcessId + "}}"), Line(5, "tools/call", "{\"name\":\"services\",\"arguments\":{\"state\":\"running\",\"limit\":20}}"),
            Line(6, "tools/call", "{\"name\":\"startup_entries\",\"arguments\":{\"limit\":20}}"), Line(7, "tools/call", "{\"name\":\"hardware\"}"),
            Line(8, "tools/call", "{\"name\":\"history_series\"}"), Line(9, "tools/call", "{\"name\":\"history_processes\"}"), Line(10, "tools/call", "{\"name\":\"app_history\",\"arguments\":{\"limit\":5}}"),
            Line(11, "tools/call", "{\"name\":\"processes\",\"arguments\":{\"sort\":\"bogus\"}}")];
        var onAnswers = Child(self, data, live, 90_000, out int onExit);
        Check(onExit == 0 && onAnswers.Length == live.Length, "The program with permission ended wrongly (exit " + onExit + ", " + onAnswers.Length + " answers).");
        if (onAnswers.Length == live.Length) {
            for (int i = 1; i <= 6; ++i) {
                using var answer = JsonDocument.Parse(onAnswers[i]);
                Check(!IsError(answer), $"Live tool {i} failed: {Text(answer)}");
            }
            using (var overview = JsonDocument.Parse(onAnswers[1])) {
                if (!IsError(overview)) {
                    using var body = JsonDocument.Parse(Text(overview));
                    Check(body.RootElement.GetProperty("memory").TryGetProperty("physicalBytes", out var physical) && physical.GetUInt64() > 0 && body.RootElement.GetProperty("cpu").GetProperty("logicalProcessors").GetInt32() > 0,
                        "The live overview has no memory or processors.");
                }
            }
            using (var processes = JsonDocument.Parse(onAnswers[2])) {
                if (!IsError(processes)) {
                    using var body = JsonDocument.Parse(Text(processes));
                    Check(body.RootElement.GetProperty("totalProcesses").GetInt32() > 10, "The live process list is nearly empty.");
                }
            }
            using (var one = JsonDocument.Parse(onAnswers[3])) {
                if (!IsError(one)) {
                    using var body = JsonDocument.Parse(Text(one));
                    Check(body.RootElement.GetProperty("name").GetString()!.StartsWith("nks-taskmgr-mcp", StringComparison.OrdinalIgnoreCase), "The live process answer is not the program itself.");
                }
            }
            // History and application history depend on the machine: an answer or a readable error, never a crash.
            for (int i = 7; i <= 9; ++i) { using var answer = JsonDocument.Parse(onAnswers[i]); Check(Text(answer).Length > 0, $"Live tool {i} answered nothing."); }
            using (var bogus = JsonDocument.Parse(onAnswers[10])) Check(IsError(bogus), "A wrong parameter was accepted by the program.");
            string everything = string.Concat(onAnswers);
            foreach (string leak in new[] { Environment.UserName, Environment.MachineName })
                Check(leak.Length < 5 || !everything.Contains(leak, StringComparison.OrdinalIgnoreCase), "The user or machine name appears in the live answers.");
        }

        // The stop request: a copy of the program that waits on its input ends at once, and nothing else is touched.
        string copy = Path.Combine(copyFolder, "nks-taskmgr-mcp.exe");
        File.Copy(self, copy, true);
        Check(McpAccess.StopRunning(copy, 3000) == 0, "A stop request found a server that is not running.");
        var info = new ProcessStartInfo(copy, "--self-test-child --data-dir \"" + data + "\"") { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        using var held = Process.Start(info)!;
        held.StandardInput.WriteLine(Line(1, "initialize", InitializeParameters));
        held.StandardInput.Flush();
        string? reply = held.StandardOutput.ReadLine();
        Check(reply is not null && reply.Contains("protocolVersion"), "The held server did not answer initialize.");
        var timer = Stopwatch.StartNew();
        int stopped = McpAccess.StopRunning(copy, 8000);
        Check(stopped == 1 && held.WaitForExit(5000) && held.ExitCode == 0 && timer.ElapsedMilliseconds < 7000, $"The stop request did not end the server: stopped={stopped} exited={held.HasExited} after {timer.ElapsedMilliseconds} ms.");
        if (!held.HasExited) held.Kill();
    }

    private static string[] Child(string exe, string dataFolder, string[] requests, int timeoutMs, out int exitCode)
    {
        var info = new ProcessStartInfo(exe, "--self-test-child --data-dir \"" + dataFolder + "\"") {
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = new UTF8Encoding(false)
        };
        using var process = Process.Start(info)!;
        var output = Task.Run(() => process.StandardOutput.ReadToEnd());
        foreach (string request in requests) process.StandardInput.Write(request + "\n");
        process.StandardInput.Close();
        if (!process.WaitForExit(timeoutMs)) {
            process.Kill();
            failures.Add("The program did not end within " + timeoutMs / 1000 + " s after the end of its input.");
            exitCode = -1;
            return [];
        }
        exitCode = process.ExitCode;
        return output.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    // ---- an invented computer ----

    private sealed class FakeData : IMcpData
    {
        internal const string CpuSeriesId = "s00c0ffee", DiskSeriesId = "s00d15c0d";
        internal int NameLength;
        internal bool Fail, NoHistory;

        private static Metric Ok(double value) => new() { Value = value, State = SampleState.Valid };
        private static Metric Not(SampleState state) => new() { State = state };
        private static string Name(string name, int length) => length <= name.Length ? name : name + new string('x', length - name.Length);

        public ProcessSet Processes()
        {
            ProcessRow Row(uint pid, string name, Metric cpu, Metric read) => new(pid, 4, Name(name, NameLength), 12, 300, pid == 4242 ? 0u : 2u, 1_000_000 + pid, 2_000_000, 12_000_000, 34_000_000, cpu, read, Ok(10),
                new ProcessExtraInfo { Pid = pid, PrivateWorkingSetBytes = 500, PeakWorkingSetBytes = 900, PageFaults = 7, SessionId = 1, BasePriority = 8 },
                pid == 4242 ? new ProcessExtensionInfo { State = SampleState.Valid, DiskReadBytesPerSecond = Ok(1), DiskWriteBytesPerSecond = Ok(2), NetworkBytesPerSecond = Ok(3), ContextSwitchesPerSecond = Ok(4) } : ProcessExtensionInfo.Missing);
            var rows = new List<ProcessRow> { Row(4242, "poison-check.exe", Ok(12.5), Ok(100)), Row(4243, @"C:\Users\jdoe\AppData\Local\Tool\tool.exe", Not(SampleState.First), Not(SampleState.AccessDenied)), Row(4244, "svchost.exe", Ok(0.5), Ok(2)) };
            for (uint i = 0; NameLength > 0 && i < 300; ++i) rows.Add(Row(5000 + i, "long", Ok(i), Ok(1)));
            var measurements = new ProcessMeasurements { ProcessCpu = new MeasurementMetadata { Unit = MeasurementUnit.Percent, Normalization = MeasurementNormalization.LogicalProcessor } };
            return new ProcessSet(1_767_262_800_000_000_000, 400, 8, "Invented CPU", Ok(33), new MemoryInfo { PhysicalBytes = 16_000_000_000, AvailableBytes = 6_000_000_000, CommittedBytes = 9_000_000_000, CommitLimitBytes = 30_000_000_000,
                InstalledBytes = 16_000_000_000, State = SampleState.Valid, PageFileState = SampleState.Unavailable, ListState = SampleState.Valid, CompressedState = SampleState.Unsupported }, measurements,
                [0, 0, 1, 1], Not(SampleState.Unavailable), [.. rows], null);
        }

        public ResourceSet Resources()
        {
            ResourceRow Resource(ResourceKind kind, string id, string title, string description, string status, double capacity, Metric a, Metric b, Metric c)
                => new(kind, id, title, description, status, capacity, a, b, c, null, null, null, null);
            return new ResourceSet(1_767_262_800_000_000_000, 700, [
                Resource(ResourceKind.Cpu, "cpu", "Procesor", "Invented CPU", "", 100, Ok(33), Ok(0), Ok(0)),
                Resource(ResourceKind.Disk, @"disk:\\?\scsi#DEVICE-PATH-POISON#SERIAL-POISON", "Disk 0", "Invented Disk 1TB", "", 100, Ok(12), Ok(1000), Not(SampleState.First)),
                Resource(ResourceKind.Network, "network:77", "Jane-Home-Alias-POISON", "Contoso Ethernet", "Připojeno", 1e9, Ok(5000), Ok(7000), Not(SampleState.Valid)),
                Resource(ResourceKind.Network, "network:78", "VPN · Company link", "VPN-PROFILE-POISON", "Připojeno", 1e8, Ok(1), Ok(2), Not(SampleState.Valid)),
                Resource(ResourceKind.Network, "network:79", "Virtuální · hidden", "Virtual Switch", "Odpojeno", 0, Not(SampleState.Unavailable), Not(SampleState.Unavailable), Not(SampleState.Valid)),
                Resource(ResourceKind.Network, "network:80", "Virtuální · Office", "TUNNEL-PROFILE-POISON", "Připojeno", 1e8, Ok(3), Ok(4), Not(SampleState.Valid)),
                Resource(ResourceKind.Network, "network:81", "Dial link", "DIALUP-PROFILE-POISON", "Připojeno", 1e8, Ok(5), Ok(6), Not(SampleState.Valid)),
                Resource(ResourceKind.Network, "network:82", "Virtuální · Switch", "Contoso Virtual Ethernet", "Připojeno", 1e10, Ok(7), Ok(8), Not(SampleState.Valid)),
                Resource(ResourceKind.Gpu, "gpu-0", "GPU 0", "Invented GPU", "", 8e9, Ok(9), Ok(1e9), Ok(2e8)),
                Resource(ResourceKind.Battery, "battery:1", "Baterie", "", "", 100, Ok(80), Not(SampleState.Unavailable), Ok(0))],
                [new GpuRow("gpu-0", 4e9, Ok(55), [new GpuEngineRow("engtype_3D", "3D", Ok(9))], new GpuSensorInfo { FanRpm = Ok(1200), FanPercent = Not(SampleState.Unsupported) })],
                [new BatteryRow("battery:1", BatteryState.Discharging, BatteryFlags.OnLine, Ok(3600), Ok(7), Ok(120), Ok(40), Ok(50))],
                [new FactRow("cpu", "Fyzická jádra", "4"), new FactRow("board", "Model systému", "Vendor 00:11:22:33:44:55 0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0"), new FactRow("board", "Sériové číslo", "SERIAL-POISON-1"),
                    new FactRow("network:77", "Název sítě", "HomeWifi-SSID-POISON"), new FactRow("network:77", "Adresa IPv4", "192.0.2.44"), new FactRow("network:77", "Adresa IPv6", "2001:db8::5"),
                    new FactRow("network:77", "Síla signálu", "80 %"), new FactRow("network:77", "LUID rozhraní", "LUID-POISON-777"),
                    new FactRow("network:77", "Typ rozhraní Windows", "6"), new FactRow("network:78", "Typ rozhraní Windows", "131"), new FactRow("network:79", "Typ rozhraní Windows", "6"),
                    new FactRow("network:80", "Typ rozhraní Windows", "131"), new FactRow("network:81", "Typ rozhraní Windows", "23"), new FactRow("network:82", "Typ rozhraní Windows", "6"), new FactRow(@"disk:\\?\scsi#DEVICE-PATH-POISON#SERIAL-POISON", "Typ", "SSD"), new FactRow(@"disk:\\?\scsi#DEVICE-PATH-POISON#SERIAL-POISON", "Sériové číslo", "SERIAL-POISON-2")],
                0, null);
        }

        public ServiceRow[] Services()
        {
            if (Fail) throw new McpDataException(@"Windows did not return the list: C:\Users\jdoe\x");
            return [new ServiceRow("svc-check", "Check Service", 4, 4242, 0x10, 0, 2, true, @"CORP\svc.account", "Group", "\"C:\\Users\\jdoe\\AppData\\Roaming\\App\\svc.exe\" --password=SECRET-ARGS 192.0.2.44", ["Dep1", "Dep2"]),
                new ServiceRow("svc-stopped", "Stopped Service", 1, 0, 0x20, 0, 3, false, "LocalSystem", "", "svchost.exe -k netsvcs", []),
                new ServiceRow("svc-denied", "Denied Service", 1, 0, 0x10, 5, 0, false, "", "", "", [])];
        }

        public StartupRow[] Startup() => [new StartupRow(StartupSource.UserFolder, StartupState.Enabled, 133_800_000_000_000_000,
            @"Run Check", @"C:\Users\jdoe\run.exe /key SECRET-ARGS", @"C:\Users\jdoe\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup", @"C:\Users\jdoe\t.exe -x SECRET-ARGS"),
            new StartupRow(StartupSource.MachineRun, StartupState.Disabled, 0, "Machine", "\"C:\\Program Files\\M\\m.exe\" -silent", @"HKLM\Software\Microsoft\Windows\CurrentVersion\Run", "")];

        public HistoryInfoRow? HistoryInfo() => NoHistory ? null : new HistoryInfoRow(1_767_000_000_000, 1_767_262_800_000, 3, null);

        public SeriesRow[] HistorySeries(long fromMs, long toMs) => NoHistory ? [] : [
            new SeriesRow(CpuSeriesId, HistoryChannel.Primary, "cpu", "CPU"), new SeriesRow("s00000002", HistoryChannel.Primary, "memory", "Memory"),
            new SeriesRow(DiskSeriesId, HistoryChannel.DiskRead, @"disk:\\?\scsi#DEVICE-PATH-POISON#SERIAL-POISON", "Disk 192.0.2.44"), new SeriesRow("s00000004", HistoryChannel.Primary, @"disk:\\?\scsi#DEVICE-PATH-POISON#SERIAL-POISON", "Disk"),
            new SeriesRow("s00000005", HistoryChannel.Processor, "cpu", "Logical processor")];

        public SeriesData? HistoryRead(string seriesId, long fromMs, long toMs, int buckets)
        {
            var rows = new BucketRow[buckets];
            for (int i = 0; i < rows.Length; ++i)
                rows[i] = i == 1 ? new BucketRow(HistoryBucketState.NoData, SampleState.Valid, 0, 0, 0, 0) : new BucketRow(HistoryBucketState.Valid, SampleState.Valid, 1 + i, 9 + i, 5 + i, 900);
            return new SeriesData(rows, [new GapRow(fromMs, fromMs + 600_000, HistoryGapReason.Sleep)], false);
        }

        public HistoryProcessResult? HistoryProcessesAt(long atMs, long toleranceMs) => Fake();
        public HistoryProcessResult? HistoryTopProcesses(long fromMs, long toMs, ushort metric, HistoryProcessOrder order, uint limit) => Fake();

        private HistoryProcessResult? Fake()
        {
            if (NoHistory) return null;
            return new HistoryProcessResult(1_767_000_000_000, 1_767_000_060_000, 12, false, [1, 2],
                [new HistoryProcessRecord(new HistoryProcessIdentity(new BootIdentifier(1, 2), 4242, GenerationKind.CreationTime, 5), @"C:\Users\jdoe\h.exe", 60_000, 12, 3, [5.5, 1000], [9, 2000]),
                    new HistoryProcessRecord(new HistoryProcessIdentity(new BootIdentifier(1, 2), 4243, GenerationKind.CreationTime, 6), "other.exe", 30_000, 6, 1, [1, 0], [2, 0])]);
        }

        public AppUsageSet AppHistory(DateTime fromUtc, DateTime toUtc) => new(fromUtc, toUtc, 3e9, [
            new AppUsageRow(@"\Device\HarddiskVolume3\Users\jdoe\AppData\Local\Prog\prog.exe", 0, 9_000_000_000, 100, 200, 0), new AppUsageRow("DiagTrack", 1, 3_000_000_000, 5, 6, 7),
            new AppUsageRow("Vendor.App_1.0.0.0_x64__abc", 2, 0, 9, 9, 9)]);

        public void Release() { }
        public void ReleaseIfIdle(long idleMilliseconds) { }
        public void Dispose() { }
    }
}
