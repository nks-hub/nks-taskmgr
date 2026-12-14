using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace NksTaskMgr.WinUI;

/// <summary>What the last request of an AI client was: when, who it said it was, and whether it was answered.</summary>
internal sealed record McpLastRequest(DateTimeOffset Time, bool Answered, string Client);

/// <summary>
/// The permission for AI clients and the record of their last request. The permission is the file <c>mcp-access.txt</c> in the
/// folder of the session file: one line <c>enabled=1</c>, written when the switch changes and read by <c>nks-taskmgr-mcp.exe</c>
/// at every tool call. The program writes <c>mcp-last.txt</c> (<c>time</c> in Unix seconds, <c>allowed</c>, <c>client</c>).
/// A launch that does not keep the session (QA and diagnostic launches) neither reads nor writes either file.
/// </summary>
internal static class McpSettings
{
    internal const string AccessFile = "mcp-access.txt", LastFile = "mcp-last.txt", ProgramName = "nks-taskmgr-mcp.exe", ServerName = "nks-taskmgr";
    private const int MaximumFileBytes = 4096;

    internal static string Program => Path.Combine(AppContext.BaseDirectory, ProgramName);

    /// <summary>True only for a line <c>enabled=1</c>; anything else, a damaged text included, is off.</summary>
    internal static bool ParseEnabled(string? text)
    {
        if (text is null) return false;
        foreach (string line in text.Split('\n'))
            if (line.StartsWith("enabled=", StringComparison.Ordinal)) return line.AsSpan(8).Trim() is "1";
        return false;
    }

    internal static bool Read()
    {
        if (!SessionState.Enabled) return false;
        try {
            var info = new FileInfo(Path.Combine(SessionState.Folder, AccessFile));
            return info.Exists && info.Length <= MaximumFileBytes && ParseEnabled(File.ReadAllText(info.FullName));
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Saves the permission through a temporary file like the other settings; false when it could not be saved.</summary>
    internal static bool Write(bool enabled) => SessionState.Enabled && SettingsFile.Write(Path.Combine(SessionState.Folder, AccessFile), "enabled=" + (enabled ? "1" : "0") + "\n");

    internal static McpLastRequest? ReadLast()
    {
        if (!SessionState.Enabled) return null;
        try {
            var info = new FileInfo(Path.Combine(SessionState.Folder, LastFile));
            return info.Exists && info.Length <= MaximumFileBytes ? ParseLast(File.ReadAllText(info.FullName)) : null;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static McpLastRequest? ParseLast(string? text)
    {
        if (text is null) return null;
        long seconds = 0; bool answered = false; string client = "";
        foreach (string line in text.Split('\n')) {
            int split = line.IndexOf('=');
            if (split <= 0) continue;
            string value = line[(split + 1)..].TrimEnd('\r');
            switch (line[..split]) {
                case "time": long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out seconds); break;
                case "allowed": answered = value == "1"; break;
                case "client": client = value.Length > 80 ? value[..80] : value; break;
            }
        }
        // The largest value DateTimeOffset can hold in Unix seconds is far above any real time; a value that large is damaged.
        if (seconds is <= 0 or > 253_402_300_799) return null;
        return new McpLastRequest(DateTimeOffset.FromUnixTimeSeconds(seconds), answered, client);
    }

    /// <summary>The sentence under the copy button: nothing asked yet, or who asked last and whether it was answered.</summary>
    internal static string LastText(McpLastRequest? last)
    {
        if (last is null) return Loc.T("Zatím se žádný klient neptal.");
        string client = last.Client.Length > 0 ? last.Client : Loc.T("neznámý");
        string when = last.Time.ToLocalTime().ToString("g", Loc.Culture);
        return last.Answered ? Loc.F("Naposledy se ptal klient „{0}“ v {1}.", client, when) : Loc.F("Klient „{0}“ se ptal v {1}, přístup byl vypnutý.", client, when);
    }

    /// <summary>The settings of an AI client for this installation: the program to start, with no arguments.</summary>
    internal static string ClientConfig(string programPath)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) {
            writer.WriteStartObject();
            writer.WriteStartObject("mcpServers");
            writer.WriteStartObject(ServerName);
            writer.WriteString("command", programPath);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(ParseEnabled("enabled=1\n") && ParseEnabled("x=2\r\nenabled=1\r\n") && !ParseEnabled("enabled=0") && !ParseEnabled("enabled=true") && !ParseEnabled("") && !ParseEnabled(null)
            && !ParseEnabled("Enabled=1") && !ParseEnabled("garbage"), "The permission for AI clients is not read as off unless a line says enabled=1.");
        var last = ParseLast("time=1767262800\nallowed=1\nclient=Test client 2.1\n");
        Require(last is { Answered: true, Client: "Test client 2.1" } && last.Time == DateTimeOffset.FromUnixTimeSeconds(1767262800), "The last request of an AI client was not read.");
        Require(ParseLast("time=0\n") is null && ParseLast("time=-5\nallowed=1") is null && ParseLast("time=99999999999999\n") is null && ParseLast("") is null && ParseLast(null) is null
            && ParseLast("time=1767262800\nallowed=0\n") is { Answered: false, Client: "" }, "A damaged record of the last request was accepted.");
        Require(LastText(null).Length > 0 && LastText(last).Contains("Test client 2.1", StringComparison.Ordinal) && LastText(last! with { Answered = false }) != LastText(last),
            "The sentence about the last request does not tell an answered request from a refused one.");
        string path = @"C:\Program Files\Příklad\" + ProgramName;
        using var document = JsonDocument.Parse(ClientConfig(path));
        Require(document.RootElement.GetProperty("mcpServers").GetProperty(ServerName).GetProperty("command").GetString() == path
            && !document.RootElement.GetProperty("mcpServers").GetProperty(ServerName).TryGetProperty("args", out _), "The settings for an AI client do not name the program.");
    }
}

/// <summary>The settings rows for AI clients in the Oprávnění section.</summary>
public sealed partial class MainWindow
{
    private bool mcpEnabled = McpSettings.Read();

    /// <summary>
    /// Adds the switch for AI clients and the copy button. A launch that does not keep the session cannot save the switch, so the
    /// row is disabled there. The program reads the file at each call, so turning the switch off is effective at once.
    /// </summary>
    private void RegisterMcpSettings()
    {
        settings.Add(new ToggleSetting("mcp-access", SettingSection.Rights, Loc.T("Přístup pro AI klienty (MCP)"),
            Loc.T("Klient AI smí číst údaje o tomto počítači a může je poslat své službě."), () => mcpEnabled, on => SetMcpEnabled(on)) {
            Tip = Loc.T("Jen čtení: zatížení, procesy, služby, spouštění, hardware a historie. Příkazové řádky, jména účtů, adresy a spojení, sériová čísla a názvy oken se neposílají. Dokud je přepínač vypnutý, každý dotaz skončí chybou."),
            Available = () => SessionState.Enabled
        });
        if (!SessionState.Enabled) SetSettingNote("mcp-access", Loc.T("V tomto spuštění se nastavení neukládá, přepínač tu nejde změnit."));
        settings.Add(new ButtonSetting("mcp-copy", SettingSection.Rights, Loc.T("Zkopírovat nastavení klienta"), McpSettings.LastText(null), Loc.T("Zkopírovat"), () => CopyMcpConfig()) {
            SentenceId = "settings-mcp-last", Opened = () => _ = RefreshMcpNoteAsync(), Available = () => File.Exists(McpSettings.Program)
        });
    }

    private void SetMcpEnabled(bool on)
    {
        if (!McpSettings.Write(on)) { Note(Loc.T("Volbu se nepodařilo uložit.")); RefreshSettings(); return; }
        mcpEnabled = on;
    }

    private void CopyMcpConfig()
    {
        if (!File.Exists(McpSettings.Program)) { Note(Loc.T("Program pro AI klienty v této instalaci není.")); return; }
        CopyText(McpSettings.ClientConfig(McpSettings.Program));
    }

    private async Task RefreshMcpNoteAsync()
    {
        try {
            var last = await Task.Run(McpSettings.ReadLast);
            DispatcherQueue.TryEnqueue(() => SetSettingNote("mcp-copy", McpSettings.LastText(last)));
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { }
    }
}
