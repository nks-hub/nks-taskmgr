using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using NksTaskMgr.Native;

namespace NksTaskMgr.Mcp;

/// <summary>
/// Splits a byte stream into lines of at most <c>maximum</c> bytes. A longer line is dropped up to its newline and reported
/// once as <see cref="Kind.TooLong"/>, so one bad message can neither grow the memory nor end the session.
/// </summary>
internal sealed class LineReader(Stream stream, int maximum)
{
    internal enum Kind { Line, TooLong, End }
    private readonly byte[] chunk = new byte[16384];
    private readonly ArrayBufferWriter<byte> pending = new(1024);
    private int start, end;
    private bool overflow, finished;

    internal Kind Next(out ReadOnlyMemory<byte> line)
    {
        line = default;
        for (;;) {
            if (start == end) {
                if (finished) return Kind.End;
                int read = stream.Read(chunk, 0, chunk.Length);
                if (read <= 0) {
                    finished = true;
                    if (overflow) { overflow = false; pending.Clear(); return Kind.TooLong; }
                    if (pending.WrittenCount == 0) return Kind.End;
                    line = Take();
                    return Kind.Line;
                }
                start = 0; end = read;
            }
            int newline = Array.IndexOf(chunk, (byte)'\n', start, end - start);
            int stop = newline < 0 ? end : newline;
            if (!overflow) {
                if (pending.WrittenCount + (stop - start) > maximum) { overflow = true; pending.Clear(); }
                else pending.Write(chunk.AsSpan(start, stop - start));
            }
            start = newline < 0 ? end : newline + 1;
            if (newline < 0) continue;
            if (overflow) { overflow = false; return Kind.TooLong; }
            line = Take();
            return Kind.Line;
        }
    }

    private ReadOnlyMemory<byte> Take()
    {
        var bytes = pending.WrittenSpan;
        if (bytes.Length > 0 && bytes[^1] == '\r') bytes = bytes[..^1];
        var copy = bytes.ToArray();
        pending.Clear();
        return copy;
    }
}

/// <summary>
/// The Model Context Protocol over standard input and output, one JSON-RPC message per line. Only <c>initialize</c>, <c>ping</c>,
/// <c>tools/list</c> and <c>tools/call</c> exist; everything else answers "method not found". Requests are answered one at a time,
/// in order. Standard output carries nothing but protocol messages. The permission is read again on every tool call.
/// </summary>
internal sealed class McpServer(IMcpData data, McpAccess access, Stream input, Stream output)
{
    internal const int MaximumLineBytes = 1 << 20, MaximumAnswerBytes = 256 * 1024;
    internal static readonly string[] SupportedVersions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
    private const int ParseError = -32700, InvalidRequest = -32600, MethodNotFound = -32601, InvalidParams = -32602, InternalError = -32603;
    internal const string Disabled = "Access for AI clients is turned off. The user can turn it on in NKS Task Manager: Settings, section Rights (Oprávnění), "
        + "switch \"Access for AI clients (MCP)\" (\"Přístup pro AI klienty (MCP)\").";

    private readonly object processing = new(), writing = new();
    private string client = "unknown";
    private bool initialized;

    /// <summary>Held while a message is handled; whoever must stop the process takes it first so no answer is cut in half.</summary>
    internal object Processing => processing;
    internal static string Version { get; } = ReadVersion();

    private static string ReadVersion()
    {
        try {
            if (Environment.ProcessPath is { } path && FileVersionInfo.GetVersionInfo(path).ProductVersion is { Length: > 0 } text)
                return text.Split('+')[0];
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        return "0.0.0";
    }

    /// <summary>Reads messages until the end of the input. Returns 0 at the end of the input and 1 when the output cannot be written.</summary>
    internal int Run()
    {
        var reader = new LineReader(input, MaximumLineBytes);
        try {
            for (;;) {
                var kind = reader.Next(out var line);
                if (kind == LineReader.Kind.End) return 0;
                lock (processing) {
                    if (kind == LineReader.Kind.TooLong) SendError(null, InvalidRequest, "The message is longer than " + MaximumLineBytes + " bytes.");
                    else if (!line.IsEmpty && !IsBlank(line.Span)) Handle(line);
                }
            }
        } catch (IOException) { return 1; }
    }

    private static bool IsBlank(ReadOnlySpan<byte> line)
    {
        foreach (byte value in line) if (value is not ((byte)' ' or (byte)'\t')) return false;
        return true;
    }

    private void Handle(ReadOnlyMemory<byte> line)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 32 }); }
        catch (JsonException) { SendError(null, ParseError, "The message is not valid JSON."); return; }
        using (document) {
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array) { SendError(null, InvalidRequest, "Batches are not supported."); return; }
            if (root.ValueKind != JsonValueKind.Object) { SendError(null, InvalidRequest, "The message must be a JSON object."); return; }
            bool hasId = root.TryGetProperty("id", out var id);
            if (hasId && id.ValueKind is not (JsonValueKind.Number or JsonValueKind.String or JsonValueKind.Null)) { SendError(null, InvalidRequest, "The id must be a number or a string."); return; }
            if (!root.TryGetProperty("method", out var methodElement)) {
                // An answer to a request of ours; the server sends none.
                if (root.TryGetProperty("result", out _) || root.TryGetProperty("error", out _)) return;
                SendError(hasId ? id : null, InvalidRequest, "The message has no method.");
                return;
            }
            if (methodElement.ValueKind != JsonValueKind.String || !root.TryGetProperty("jsonrpc", out var version) || version.ValueKind != JsonValueKind.String || version.GetString() != "2.0") {
                SendError(hasId ? id : null, InvalidRequest, "The message is not a JSON-RPC 2.0 request.");
                return;
            }
            string method = methodElement.GetString() ?? "";
            JsonElement? parameters = root.TryGetProperty("params", out var p) ? p : null;
            if (!hasId || id.ValueKind == JsonValueKind.Null) {
                if (hasId) SendError(null, InvalidRequest, "A request needs an id.");
                return;
            }
            try { Dispatch(id, method, parameters); }
            catch (Exception error) when (error is not (OutOfMemoryException or IOException)) { SendError(id, InternalError, "Internal error."); }
        }
    }

    private void Dispatch(JsonElement id, string method, JsonElement? parameters)
    {
        if (method == "ping") { SendResult(id, w => { w.WriteStartObject(); w.WriteEndObject(); }); return; }
        if (method == "initialize") { Initialize(id, parameters); return; }
        if (method is "tools/list" or "tools/call") {
            if (!initialized) { SendError(id, InvalidRequest, "The server is not initialized. Send initialize first."); return; }
            if (method == "tools/list") ListTools(id); else CallTool(id, parameters);
            return;
        }
        SendError(id, MethodNotFound, "Method not found: " + McpPrivacy.Line(method, 64));
    }

    private void Initialize(JsonElement id, JsonElement? parameters)
    {
        if (initialized) { SendError(id, InvalidRequest, "The server is already initialized."); return; }
        if (parameters is not { ValueKind: JsonValueKind.Object } p || !p.TryGetProperty("protocolVersion", out var requested) || requested.ValueKind != JsonValueKind.String) {
            SendError(id, InvalidParams, "initialize needs params.protocolVersion.");
            return;
        }
        string asked = requested.GetString() ?? "";
        string chosen = Array.IndexOf(SupportedVersions, asked) >= 0 ? asked : SupportedVersions[0];
        if (p.TryGetProperty("clientInfo", out var info) && info.ValueKind == JsonValueKind.Object) {
            string name = info.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
            string number = info.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            string text = McpAccess.CleanClient((name + " " + number).Trim());
            if (text.Length > 0) client = text;
        }
        initialized = true;
        SendResult(id, w => {
            w.WriteStartObject();
            w.WriteString("protocolVersion", chosen);
            w.WriteStartObject("capabilities"); w.WriteStartObject("tools"); w.WriteBoolean("listChanged", false); w.WriteEndObject(); w.WriteEndObject();
            w.WriteStartObject("serverInfo"); w.WriteString("name", "nks-taskmgr"); w.WriteString("title", "NKS Task Manager"); w.WriteString("version", Version); w.WriteEndObject();
            w.WriteString("instructions", "Read-only information about this Windows computer: load, processes, services, startup entries, hardware and recorded history. "
                + "The user must allow access in NKS Task Manager settings; until then every tool call returns an error that says so. A value that could not be measured is reported as missing with a reason, never as zero.");
            w.WriteEndObject();
        });
    }

    private void ListTools(JsonElement id) => SendResult(id, w => {
        w.WriteStartObject();
        w.WriteStartArray("tools");
        foreach (var tool in McpTools.All) {
            w.WriteStartObject();
            w.WriteString("name", tool.Name); w.WriteString("title", tool.Title); w.WriteString("description", tool.Description);
            w.WritePropertyName("inputSchema"); w.WriteRawValue(tool.Schema, true);
            w.WriteStartObject("annotations");
            w.WriteString("title", tool.Title); w.WriteBoolean("readOnlyHint", true); w.WriteBoolean("destructiveHint", false);
            w.WriteBoolean("idempotentHint", true); w.WriteBoolean("openWorldHint", false);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    });

    private void CallTool(JsonElement id, JsonElement? parameters)
    {
        if (parameters is not { ValueKind: JsonValueKind.Object } p || !p.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String) {
            SendError(id, InvalidParams, "tools/call needs params.name.");
            return;
        }
        string name = nameElement.GetString() ?? "";
        var tool = McpTools.Find(name);
        if (tool is null) { SendError(id, InvalidParams, "Unknown tool: " + McpPrivacy.Line(name, 64)); return; }
        JsonElement? arguments = p.TryGetProperty("arguments", out var a) ? a : null;
        bool allowed = access.Enabled();
        access.NoteRequest(client, allowed);
        if (!allowed) {
            data.Release();
            SendToolResult(id, Disabled, true);
            return;
        }
        string text;
        try {
            var args = new ToolArgs(arguments, tool.Arguments);
            var (buffer, writer) = McpJson.Start();
            using (writer) {
                tool.Run(args, data, writer);
                writer.Flush();
            }
            if (buffer.WrittenCount > MaximumAnswerBytes) { SendToolResult(id, "The answer would be larger than " + MaximumAnswerBytes / 1024 + " KiB. Ask for fewer items or narrow the range.", true); return; }
            SendToolResult(id, buffer.WrittenSpan, false);
            return;
        } catch (McpToolException error) { text = error.Message; }
        catch (McpDataException error) { text = McpPrivacy.Text(error.Message); }
        catch (Exception error) when (error is DllNotFoundException or BadImageFormatException) { text = "The native monitor library of NKS Task Manager could not be loaded."; }
        catch (EntryPointNotFoundException) { text = "The native monitor library next to this program is older than the program and lacks a function it needs."; }
        catch (NativeMonitorException error) { text = "The native monitor reported an error (" + error.Result + ")."; }
        catch (NativeHistoryStoreException error) { text = "The history on disk could not be read (" + error.Kind + ")."; }
        catch (Exception error) when (error is not OutOfMemoryException) { text = "The data could not be read (" + error.GetType().Name + ")."; }
        SendToolResult(id, text, true);
    }

    private void SendToolResult(JsonElement id, string text, bool isError) => SendToolResult(id, Encoding.UTF8.GetBytes(text), isError);

    private void SendToolResult(JsonElement id, ReadOnlySpan<byte> utf8, bool isError)
    {
        var copy = utf8.ToArray();
        SendResult(id, w => {
            w.WriteStartObject();
            w.WriteStartArray("content");
            w.WriteStartObject(); w.WriteString("type", "text"); w.WriteString("text", copy); w.WriteEndObject();
            w.WriteEndArray();
            w.WriteBoolean("isError", isError);
            w.WriteEndObject();
        });
    }

    private void SendResult(JsonElement id, Action<Utf8JsonWriter> result)
    {
        var buffer = new ArrayBufferWriter<byte>(1024);
        using (var w = new Utf8JsonWriter(buffer)) {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id"); w.WriteRawValue(id.GetRawText());
            w.WritePropertyName("result"); result(w);
            w.WriteEndObject();
        }
        Write(buffer.WrittenSpan);
    }

    private void SendError(JsonElement? id, int code, string message)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer)) {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            if (id is { } value) w.WriteRawValue(value.GetRawText()); else w.WriteNullValue();
            w.WriteStartObject("error"); w.WriteNumber("code", code); w.WriteString("message", message); w.WriteEndObject();
            w.WriteEndObject();
        }
        Write(buffer.WrittenSpan);
    }

    private void Write(ReadOnlySpan<byte> message)
    {
        lock (writing) {
            output.Write(message);
            output.WriteByte((byte)'\n');
            output.Flush();
        }
    }
}
