using System.Buffers;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using NksTaskMgr.Native;

namespace NksTaskMgr.Mcp;

/// <summary>A tool call that cannot be answered; the text goes to the client as the content of an error result.</summary>
internal sealed class McpToolException(string message) : Exception(message);

/// <summary>
/// One JSON object of an answer. Numbers carry their unit in the field name; a value that is not available is left out and
/// named in the object <c>missing</c> with the reason, never written as zero. Every string passes <see cref="McpPrivacy.Text"/>.
/// </summary>
internal sealed class Obj(Utf8JsonWriter writer)
{
    private readonly List<KeyValuePair<string, string>> missing = [];
    internal Utf8JsonWriter W { get; } = writer;

    internal Obj Begin(string? name = null)
    {
        if (name is null) W.WriteStartObject(); else W.WriteStartObject(name);
        missing.Clear();
        return this;
    }

    internal void End()
    {
        if (missing.Count > 0) {
            W.WriteStartObject("missing");
            foreach (var pair in missing) W.WriteString(pair.Key, pair.Value);
            W.WriteEndObject();
        }
        W.WriteEndObject();
    }

    internal static string Reason(SampleState state) => state switch {
        SampleState.Valid => "valid", SampleState.First => "first-sample", SampleState.Unavailable => "unavailable",
        SampleState.AccessDenied => "access-denied", SampleState.Unsupported => "unsupported", SampleState.Stale => "stale",
        SampleState.Error => "error", SampleState.Gap => "gap", _ => "unknown"
    };

    internal void Missing(string name, string reason) => missing.Add(new(name, reason));

    internal void Num(string name, double value, SampleState state = SampleState.Valid)
    {
        if (state == SampleState.Valid && double.IsFinite(value)) W.WriteNumber(name, Math.Round(value, 3));
        else Missing(name, state == SampleState.Valid ? "unavailable" : Reason(state));
    }

    internal void Num(string name, ulong value, SampleState state = SampleState.Valid)
    {
        if (state == SampleState.Valid) W.WriteNumber(name, value); else Missing(name, Reason(state));
    }

    internal void Num(string name, Metric metric) => Num(name, metric.Value, metric.State);
    internal void Num(string name, long value) => W.WriteNumber(name, value);
    internal void Int(string name, uint value) => W.WriteNumber(name, value);
    internal void Bool(string name, bool value) => W.WriteBoolean(name, value);
    internal void Str(string name, string value) => W.WriteString(name, McpPrivacy.Text(value).Trim());
    internal void Literal(string name, string value) => W.WriteString(name, value);
    internal void Time(string name, long unixMs) => W.WriteString(name, McpJson.Iso(unixMs));
}

internal static class McpJson
{
    internal static string Iso(long unixMs) => DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(unixMs, -62135596800000L, 253402300799000L))
        .UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    internal static string UnitName(MeasurementUnit unit) => unit switch {
        MeasurementUnit.Percent => "percent", MeasurementUnit.Bytes => "bytes", MeasurementUnit.BytesPerSecond => "bytesPerSecond",
        MeasurementUnit.BitsPerSecond => "bitsPerSecond", MeasurementUnit.Celsius => "celsius", MeasurementUnit.Seconds => "seconds",
        MeasurementUnit.Count => "count", MeasurementUnit.OperationsPerSecond => "operationsPerSecond", MeasurementUnit.Watts => "watts", _ => "unknown"
    };

    internal static string NormalizationName(MeasurementNormalization value) => value switch {
        MeasurementNormalization.WholeMachine => "whole machine, 100 percent is all logical processors",
        MeasurementNormalization.LogicalProcessor => "one logical processor, 100 percent is one processor",
        MeasurementNormalization.BusiestGpuEngine => "busiest engine of the adapter",
        MeasurementNormalization.DeviceActiveTime => "share of time the device was busy",
        _ => "none"
    };

    /// <summary>Starts an answer: a writer over a growing buffer. Letters stay letters; the protocol message around the answer escapes them.</summary>
    internal static (ArrayBufferWriter<byte> Buffer, Utf8JsonWriter Writer) Start()
    {
        var buffer = new ArrayBufferWriter<byte>(4096);
        return (buffer, new Utf8JsonWriter(buffer, new JsonWriterOptions { SkipValidation = false, Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }
}

/// <summary>The arguments of one tool call, checked against what the tool declares. Anything else is an error the client can read and fix.</summary>
internal sealed class ToolArgs
{
    private readonly JsonElement values;
    private readonly bool present;

    internal ToolArgs(JsonElement? arguments, params string[] allowed)
    {
        if (arguments is not { } element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return;
        if (element.ValueKind != JsonValueKind.Object) throw new McpToolException("The arguments must be a JSON object.");
        foreach (var property in element.EnumerateObject())
            if (Array.IndexOf(allowed, property.Name) < 0) throw new McpToolException($"Unknown argument '{McpPrivacy.Line(property.Name, 40)}'. Accepted: {(allowed.Length == 0 ? "none" : string.Join(", ", allowed))}.");
        values = element; present = true;
    }

    private bool TryGet(string name, out JsonElement value)
    {
        value = default;
        if (!present || !values.TryGetProperty(name, out value)) return false;
        return value.ValueKind != JsonValueKind.Null;
    }

    internal bool Has(string name) => TryGet(name, out _);

    internal string? String(string name, int maximumLength)
    {
        if (!TryGet(name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.String) throw new McpToolException($"'{name}' must be a string.");
        string text = value.GetString() ?? "";
        if (text.Length > maximumLength) throw new McpToolException($"'{name}' is longer than {maximumLength} characters.");
        return text;
    }

    internal int Int(string name, int fallback, int minimum, int maximum)
    {
        if (!TryGet(name, out var value)) return fallback;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int number)) throw new McpToolException($"'{name}' must be an integer.");
        if (number < minimum || number > maximum) throw new McpToolException($"'{name}' must be from {minimum} to {maximum}.");
        return number;
    }

    internal int? OptionalInt(string name, int minimum, int maximum) => Has(name) ? Int(name, 0, minimum, maximum) : null;

    internal string Choice(string name, string[] options, string fallback)
    {
        string? text = String(name, 32);
        if (text is null) return fallback;
        foreach (string option in options) if (string.Equals(option, text, StringComparison.OrdinalIgnoreCase)) return option;
        throw new McpToolException($"'{name}' must be one of: {string.Join(", ", options)}.");
    }

    internal long? Instant(string name)
    {
        string? text = String(name, 40);
        if (text is null) return null;
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            throw new McpToolException($"'{name}' must be a date and time such as 2026-01-31T14:30:00Z.");
        return parsed.ToUnixTimeMilliseconds();
    }

    /// <summary>The window of a history question: from and to, or the last minutes, ending now when to is not given.</summary>
    internal (long FromMs, long ToMs) Window(int defaultMinutes, int maximumDays = 366)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long? from = Instant("from"), to = Instant("to");
        int? last = OptionalInt("lastMinutes", 1, maximumDays * 1440);
        if (last is not null && (from is not null || to is not null)) throw new McpToolException("Give lastMinutes or from and to, not both.");
        long end = to ?? now, start = from ?? (last is { } minutes ? end - minutes * 60_000L : end - defaultMinutes * 60_000L);
        if (end <= start) throw new McpToolException("'to' must be later than 'from'.");
        if (end - start > maximumDays * 86_400_000L) throw new McpToolException($"The window is longer than {maximumDays} days.");
        if (end > now + 86_400_000L) throw new McpToolException("'to' lies more than a day in the future.");
        return (start, end);
    }
}
