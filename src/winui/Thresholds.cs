using System.Globalization;

namespace NksTaskMgr.WinUI;

/// <summary>The readings that have limits. The order is the order of the dialog, of the session text and of the arrays below.</summary>
internal enum ThresholdReading : byte { Cpu, Memory, Disk, Gpu, GpuTemperature }

/// <summary>The state of a reading: under its limits, over the high limit or over the critical one.</summary>
internal enum AlertLevel : byte { Normal, High, Critical }

/// <summary>The limits of one reading, in percent or in degrees Celsius for the GPU temperature.</summary>
internal readonly record struct ReadingLimits(bool Enabled, int High, int Critical);

/// <summary>What the user typed for one reading in the limits dialog.</summary>
internal readonly record struct ThresholdInputRow(bool Enabled, string High, string Critical);

internal enum ThresholdProblem { None, NotANumber, OutOfRange, Order, Delay }

/// <summary>The outcome of checking the dialog: the new configuration, or the first problem and the row it belongs to (-1 for the delay).</summary>
internal readonly record struct ThresholdInputResult(ThresholdConfig? Config, ThresholdProblem Problem, int Row);

/// <summary>
/// The limits, the delay and the notification switch. The session keeps them as
/// "enabled:high:critical" for each of the five readings joined by commas, then the delay in seconds and the notification switch,
/// the three parts joined by semicolons. A damaged part falls back to its defaults without touching the others.
/// </summary>
internal sealed class ThresholdConfig
{
    internal const int Count = 5, DefaultDelaySeconds = 10, MaximumDelaySeconds = 600, MinimumLimit = 5;
    /// <summary>How far under a limit a reading has to fall before its state is left: 3 points, or 3 degrees for the temperature.</summary>
    internal const int Hysteresis = 3;
    internal ReadingLimits[] Limits { get; } = new ReadingLimits[Count];
    internal int DelaySeconds { get; set; } = DefaultDelaySeconds;
    /// <summary>Whether a rise of a reading is also announced by a Windows notification; off unless the user turns it on.</summary>
    internal bool Notify { get; set; }

    /// <summary>
    /// The processor, the memory and the GPU temperature only colour the icon; the disk and the GPU have limits ready but are off,
    /// because a busy disk or a game on the GPU is normal use. Nothing sends a notification until the user asks for it.
    /// </summary>
    internal static ThresholdConfig Defaults()
    {
        var config = new ThresholdConfig();
        config.Limits[(int)ThresholdReading.Cpu] = new(true, 85, 95);
        config.Limits[(int)ThresholdReading.Memory] = new(true, 85, 95);
        config.Limits[(int)ThresholdReading.Disk] = new(false, 90, 98);
        config.Limits[(int)ThresholdReading.Gpu] = new(false, 90, 98);
        config.Limits[(int)ThresholdReading.GpuTemperature] = new(true, 80, 90);
        return config;
    }

    internal ThresholdConfig Clone()
    {
        var copy = new ThresholdConfig { DelaySeconds = DelaySeconds, Notify = Notify };
        Limits.CopyTo(copy.Limits, 0);
        return copy;
    }

    internal static int Maximum(ThresholdReading reading) => reading == ThresholdReading.GpuTemperature ? 130 : 100;

    internal static bool ValidLimits(ThresholdReading reading, int high, int critical)
        => high >= MinimumLimit && high < critical && critical <= Maximum(reading);

    internal string Serialize() => FormattableString.Invariant(
        $"{string.Join(',', Limits.Select(limit => FormattableString.Invariant($"{(limit.Enabled ? 1 : 0)}:{limit.High}:{limit.Critical}")))};{DelaySeconds};{(Notify ? 1 : 0)}");

    /// <summary>Reads the session text; anything missing or malformed gives the default of that part.</summary>
    internal static ThresholdConfig Parse(string? text)
    {
        var config = Defaults();
        if (text?.Split(';') is not { Length: 3 } parts) return config;
        if (parts[0].Split(',') is { Length: Count } items) {
            var parsed = new ReadingLimits[Count];
            bool valid = true;
            for (int i = 0; i < Count && valid; ++i) valid = TryLimit(items[i], (ThresholdReading)i, out parsed[i]);
            if (valid) parsed.CopyTo(config.Limits, 0);
        }
        if (int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int delay) && delay <= MaximumDelaySeconds) config.DelaySeconds = delay;
        config.Notify = parts[2] == "1";
        return config;
    }

    private static bool TryLimit(string text, ThresholdReading reading, out ReadingLimits limit)
    {
        limit = default;
        if (text.Split(':') is not [var flag and ("0" or "1"), var high, var critical]
            || !int.TryParse(high, NumberStyles.None, CultureInfo.InvariantCulture, out int highValue)
            || !int.TryParse(critical, NumberStyles.None, CultureInfo.InvariantCulture, out int criticalValue)
            || !ValidLimits(reading, highValue, criticalValue)) return false;
        limit = new(flag == "1", highValue, criticalValue);
        return true;
    }

    /// <summary>
    /// Checks what the dialog holds. A switched-off row keeps what the user typed when it is valid and the current limits when
    /// it is not, so a half-typed value in a row nobody uses never blocks the dialog.
    /// </summary>
    internal static ThresholdInputResult FromInput(ThresholdConfig current, ReadOnlySpan<ThresholdInputRow> rows, string delay, bool notify)
    {
        var config = current.Clone();
        config.Notify = notify;
        for (int i = 0; i < Count && i < rows.Length; ++i) {
            var reading = (ThresholdReading)i; var row = rows[i];
            var problem = ParseRow(reading, row, out int high, out int critical);
            if (problem == ThresholdProblem.None) config.Limits[i] = new(row.Enabled, high, critical);
            else if (row.Enabled) return new(null, problem, i);
            else config.Limits[i] = current.Limits[i] with { Enabled = false };
        }
        if (!int.TryParse(delay.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int seconds) || seconds > MaximumDelaySeconds)
            return new(null, ThresholdProblem.Delay, -1);
        config.DelaySeconds = seconds;
        return new(config, ThresholdProblem.None, -1);
    }

    private static ThresholdProblem ParseRow(ThresholdReading reading, ThresholdInputRow row, out int high, out int critical)
    {
        critical = 0;
        if (!int.TryParse(row.High.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out high)
            || !int.TryParse(row.Critical.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out critical)) return ThresholdProblem.NotANumber;
        if (high < MinimumLimit || high > Maximum(reading) || critical < MinimumLimit || critical > Maximum(reading)) return ThresholdProblem.OutOfRange;
        return high < critical ? ThresholdProblem.None : ThresholdProblem.Order;
    }

    internal static string ProblemText(ThresholdProblem problem, int row) => problem switch {
        ThresholdProblem.NotANumber => Loc.T("Zadejte celá čísla."),
        ThresholdProblem.OutOfRange => Loc.F("Práh je od {0} do {1}.", MinimumLimit, Maximum((ThresholdReading)Math.Clamp(row, 0, Count - 1))),
        ThresholdProblem.Order => Loc.T("Vysoký práh musí být menší než kritický."),
        ThresholdProblem.Delay => Loc.F("Prodleva je od 0 do {0} s.", MaximumDelaySeconds),
        _ => ""
    };
}

/// <summary>
/// The state of one reading, with the time passed in. A state is entered only after the value stayed at or over the limit for the
/// delay, and left only once the value is <see cref="ThresholdConfig.Hysteresis"/> under it. A missing value keeps no state at all.
/// What happens when time misbehaves: a sample that comes more than <see cref="MaximumGapMs"/> after the previous one (the computer
/// slept, the process was suspended, the application was paused) or earlier than it (the clock went back) says nothing about the
/// time in between, so the time spent over a limit starts again; the state itself stays until a value takes it away. The state lives
/// in memory only and nothing is written, so there is no record that could fail to be saved, and no time limit of a caller to end first.
/// </summary>
internal sealed class ThresholdState
{
    internal const long MaximumGapMs = 30_000;
    private long? overHigh, overCritical;
    private long last;
    private bool seen;
    internal AlertLevel Level { get; private set; }

    internal void Reset() { Level = AlertLevel.Normal; overHigh = overCritical = null; seen = false; }

    internal AlertLevel Step(double? value, long nowMs, in ReadingLimits limits, long delayMs)
    {
        if (!limits.Enabled || value is not { } reading || !double.IsFinite(reading)) { Reset(); return Level; }
        if (seen && (nowMs < last || nowMs - last > MaximumGapMs)) overHigh = overCritical = null;
        last = nowMs; seen = true;
        overHigh = reading >= limits.High ? overHigh ?? nowMs : null;
        overCritical = reading >= limits.Critical ? overCritical ?? nowMs : null;
        if (Level < AlertLevel.Critical && overCritical is { } critical && nowMs - critical >= delayMs) Level = AlertLevel.Critical;
        else if (Level < AlertLevel.High && overHigh is { } high && nowMs - high >= delayMs) Level = AlertLevel.High;
        if (Level == AlertLevel.Critical && reading <= limits.Critical - ThresholdConfig.Hysteresis)
            Level = reading <= limits.High - ThresholdConfig.Hysteresis ? AlertLevel.Normal : AlertLevel.High;
        else if (Level == AlertLevel.High && reading <= limits.High - ThresholdConfig.Hysteresis) Level = AlertLevel.Normal;
        return Level;
    }
}

/// <summary>The states of all readings, and which of them is the worst one; the first reading wins a tie.</summary>
internal sealed class ThresholdTracker
{
    private readonly ThresholdState[] states = new ThresholdState[ThresholdConfig.Count];
    private readonly bool[] raised = new bool[ThresholdConfig.Count];
    internal ThresholdReading? Worst { get; private set; }
    internal AlertLevel WorstLevel { get; private set; }

    internal ThresholdTracker() { for (int i = 0; i < states.Length; ++i) states[i] = new(); }

    internal AlertLevel Level(ThresholdReading reading) => states[(int)reading].Level;
    /// <summary>True when the reading went to a higher state in the last <see cref="Update"/>.</summary>
    internal bool Raised(ThresholdReading reading) => raised[(int)reading];

    internal void Reset()
    {
        foreach (var state in states) state.Reset();
        Array.Clear(raised); Worst = null; WorstLevel = AlertLevel.Normal;
    }

    internal void Update(ReadOnlySpan<double?> values, long nowMs, ThresholdConfig config)
    {
        long delay = config.DelaySeconds * 1000L;
        Worst = null; WorstLevel = AlertLevel.Normal;
        for (int i = 0; i < states.Length; ++i) {
            var before = states[i].Level;
            var level = states[i].Step(i < values.Length ? values[i] : null, nowMs, config.Limits[i], delay);
            raised[i] = level > before;
            if (level > WorstLevel) { WorstLevel = level; Worst = (ThresholdReading)i; }
        }
    }
}

/// <summary>
/// Lets one notification per reading through in a quarter of an hour. The record is in memory: a restart may announce again, and the
/// quarter of an hour is counted on the monotonic clock of the caller. After a sleep or a suspended process the old time is simply
/// long over, so the next rise is announced; a clock that went back restarts the quarter of an hour instead of staying silent for
/// the whole jump.
/// </summary>
internal sealed class ThresholdAlertLimiter
{
    internal const long IntervalMs = 15 * 60 * 1000;
    private readonly long[] last = new long[ThresholdConfig.Count];
    private readonly bool[] sent = new bool[ThresholdConfig.Count];

    internal bool Allow(ThresholdReading reading, long nowMs)
    {
        int i = (int)reading;
        if (sent[i]) {
            if (nowMs < last[i]) { last[i] = nowMs; return false; }
            if (nowMs - last[i] < IntervalMs) return false;
        }
        sent[i] = true; last[i] = nowMs;
        return true;
    }
}

/// <summary>The words of thresholds: the name of a reading, its value and the lines of the tooltip and of the notification.</summary>
internal static class ThresholdText
{
    internal const int NotificationTitleLimit = 63, NotificationBodyLimit = 255;

    internal static string Name(ThresholdReading reading) => reading switch {
        ThresholdReading.Cpu => Loc.T("Procesor"), ThresholdReading.Memory => Loc.T("Paměť"), ThresholdReading.Disk => Loc.T("Disk"),
        ThresholdReading.Gpu => "GPU", _ => Loc.T("Teplota GPU")
    };

    internal static string Value(ThresholdReading reading, double value)
        => Display.Number(Math.Round(value), reading == ThresholdReading.GpuTemperature ? " °C" : " %", 0);

    /// <summary>The tooltip line of the icon for the worst reading.</summary>
    internal static string Tip(ThresholdReading reading, AlertLevel level, double value) => level == AlertLevel.Critical
        ? Loc.F("Kritický práh: {0} {1}", Name(reading), Value(reading, value)) : Loc.F("Překročený práh: {0} {1}", Name(reading), Value(reading, value));

    internal static string Title(ThresholdReading reading, AlertLevel level) => Clip(level == AlertLevel.Critical
        ? Loc.F("{0}: kritická hodnota", Name(reading)) : Loc.F("{0}: vysoká hodnota", Name(reading)), NotificationTitleLimit);

    /// <summary>The value, then up to three consumers as "name value"; clipped to what a notification can hold.</summary>
    internal static string Body(string value, IReadOnlyList<(string Name, string Value)> consumers)
    {
        var text = new System.Text.StringBuilder(value);
        for (int i = 0; i < consumers.Count && i < 3; ++i) text.Append(i == 0 ? " · " : ", ").Append(consumers[i].Name).Append(' ').Append(consumers[i].Value);
        return Clip(text.ToString(), NotificationBodyLimit);
    }

    private static string Clip(string text, int limit) => text.Length <= limit ? text : text[..(limit - 1)] + "…";
}
