using System.Globalization;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>
/// The time windows of the Performance graphs. Windows up to ten minutes are drawn from memory; longer ones are read from
/// the history on disk in buckets and joined with what memory holds of the newest time. Nothing in this file touches XAML
/// or the disk.
/// </summary>
internal static class HistoryRange
{
    internal static readonly int[] Seconds = [60, 600, 10_800, 86_400, 604_800];
    internal const int LongestLive = 600;

    internal static bool IsLong(int seconds) => seconds > LongestLive;

    /// <summary>The window saved in the session; anything but a known window is the shortest one.</summary>
    internal static int Parse(string? text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && Array.IndexOf(Seconds, value) >= 0 ? value : Seconds[0];

    /// <summary>The short label of a choice; h and d are unit symbols in every language of the application.</summary>
    internal static string Label(int seconds) => seconds switch { 60 => "60 s", 600 => "10 min", 10_800 => "3 h", 86_400 => "24 h", _ => "7 d" };

    internal static string Name(int seconds) => seconds switch {
        60 => Loc.T("60 sekund"), 600 => Loc.T("10 minut"), 10_800 => Loc.T("3 hodiny"), 86_400 => Loc.T("24 hodin"), _ => Loc.T("7 dní")
    };

    internal static string Id(int seconds) => seconds switch {
        60 => "chart-range-60s", 600 => "chart-range-10min", 10_800 => "chart-range-3h", 86_400 => "chart-range-24h", _ => "chart-range-7d"
    };

    /// <summary>A moment as the graphs name it: the time alone when it falls on the day of <paramref name="nowMs"/>, with the date otherwise.</summary>
    internal static string Moment(long unixMs, long nowMs, bool seconds)
    {
        var local = DateTimeOffset.FromUnixTimeMilliseconds(unixMs).LocalDateTime;
        string time = local.ToString(seconds ? "T" : "t", Loc.Culture);
        return local.Date == DateTimeOffset.FromUnixTimeMilliseconds(nowMs).LocalDateTime.Date ? time : Day(local) + " " + time;
    }

    internal static string Day(DateTime local) => local.ToString(Loc.Language == "cs" ? "d. M. yyyy" : "d", Loc.Culture);

    /// <summary>A length of time in its two largest units.</summary>
    internal static string Duration(long milliseconds)
    {
        long seconds = Math.Max(0, milliseconds) / 1000;
        return seconds < 120 ? Loc.F("{0} s", seconds) : seconds < 7200 ? Loc.F("{0} min", seconds / 60)
            : seconds < 172_800 ? Loc.F("{0} h {1} min", seconds / 3600, seconds % 3600 / 60) : Loc.F("{0} d {1} h", seconds / 86_400, seconds % 86_400 / 3600);
    }

    internal static long FloorDivide(long value, long divisor)
    {
        long quotient = value / divisor;
        return value % divisor != 0 && value < 0 != divisor < 0 ? quotient - 1 : quotient;
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(Parse("600") == 600 && Parse("10800") == 10_800 && Parse("86400") == 86_400 && Parse("604800") == 604_800 && Parse("60") == 60
            && Parse(null) == 60 && Parse("") == 60 && Parse("601") == 60 && Parse("-600") == 60 && Parse("7d") == 60 && Parse("99999999999") == 60,
            "A saved graph window was not restored, or an unknown one was accepted.");
        Require(!IsLong(60) && !IsLong(600) && IsLong(10_800) && IsLong(604_800) && Seconds.Select(Id).Distinct().Count() == Seconds.Length
            && Seconds.Select(Label).Distinct().Count() == Seconds.Length && Id(10_800) == "chart-range-3h" && Id(86_400) == "chart-range-24h" && Id(604_800) == "chart-range-7d",
            "The graph windows lost their order, their names or their automation ids.");
        Require(FloorDivide(7, 5) == 1 && FloorDivide(-7, 5) == -2 && FloorDivide(-10, 5) == -2 && FloorDivide(0, 5) == 0 && FloorDivide(-1, 5) == -1,
            "Division towards minus infinity is wrong.");
        Require(Duration(0) == Loc.F("{0} s", 0L) && Duration(119_999) == Loc.F("{0} s", 119L) && Duration(120_000) == Loc.F("{0} min", 2L)
            && Duration(7_199_000) == Loc.F("{0} min", 119L) && Duration(7_260_000) == Loc.F("{0} h {1} min", 2L, 1L)
            && Duration(172_800_000 + 3_600_000) == Loc.F("{0} d {1} h", 2L, 1L) && Duration(-5) == Loc.F("{0} s", 0L), "A length of time was not shown in its two largest units.");
        // A day in June: no time zone moves its clock around it.
        long noon = new DateTimeOffset(new DateTime(2031, 6, 10, 12, 0, 0, DateTimeKind.Local)).ToUnixTimeMilliseconds();
        Require(Moment(noon - 3_600_000, noon, false) == new DateTime(2031, 6, 10, 11, 0, 0).ToString("t", Loc.Culture)
            && Moment(noon - 86_400_000, noon, true) == Day(new DateTime(2031, 6, 9)) + " " + new DateTime(2031, 6, 9, 12, 0, 0).ToString("T", Loc.Culture)
            && Moment(noon + 43_200_000, noon, false).StartsWith(Day(new DateTime(2031, 6, 11)), StringComparison.Ordinal) && Day(new DateTime(2031, 6, 9)).Contains("2031", StringComparison.Ordinal),
            "A moment of another day lost its date, or one of today gained it.");
        HistoryGrid.Check(); HistoryStored.Check(); HistoryJoin.Check(); HistoryGaps.Check(); HistoryMoment.Check(); HistoryClock.Check();
    }
}

/// <summary>
/// What has to be added to the monotonic clock of the graphs to get the wall clock, and since when. The wall clock can be
/// set while the application runs. The history on disk stamped every moment with the wall clock as it stood then, so a
/// moment before the change is looked up by the offset that held before it, and a later one by the offset of now.
/// </summary>
internal sealed class HistoryClock
{
    /// <summary>The two clocks are read a moment apart; the offset counts as moved only beyond this.</summary>
    internal const long ToleranceNs = 250_000_000;
    private const int Kept = 8;
    private readonly List<(long SinceNs, long OffsetNs)> steps = new(Kept);

    /// <summary>The offset at the last reading, in nanoseconds; zero before the first one.</summary>
    internal long OffsetNs => steps.Count > 0 ? steps[^1].OffsetNs : 0;

    /// <summary>
    /// Takes one reading of both clocks. An offset that moved holds from this reading on, so the readings have to follow
    /// one another closely: a change is dated by the reading that first saw it. Only the newest changes are kept.
    /// </summary>
    internal void Observe(long monotonicNs, long wallMs)
    {
        long offset = wallMs * 1_000_000 - monotonicNs;
        if (steps.Count > 0 && Math.Abs(offset - steps[^1].OffsetNs) <= ToleranceNs) return;
        if (steps.Count == Kept) steps.RemoveAt(0);
        steps.Add((monotonicNs, offset));
    }

    /// <summary>The offset that held at a moment: the one of the last change up to it, and the oldest one kept for anything earlier.</summary>
    internal long OffsetAt(long monotonicNs)
    {
        for (int i = steps.Count - 1; i > 0; --i) if (steps[i].SinceNs <= monotonicNs) return steps[i].OffsetNs;
        return steps.Count > 0 ? steps[0].OffsetNs : 0;
    }

    /// <summary>The wall clock, in milliseconds since 1970, as it stood at a moment of the monotonic clock.</summary>
    internal long WallMsAt(long monotonicNs) => HistoryRange.FloorDivide(monotonicNs + OffsetAt(monotonicNs), 1_000_000);

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        const long second = 1_000_000_000, start = 5_000 * second, wall = 1_900_000_000_000, hour = 3_600_000;
        var clock = new HistoryClock();
        Require(clock.OffsetNs == 0 && clock.WallMsAt(start) == 5_000_000, "A clock that was never read claims an offset.");
        clock.Observe(start, wall);
        long offset = clock.OffsetNs;
        Require(offset == wall * 1_000_000 - start && clock.WallMsAt(start) == wall && clock.WallMsAt(start - 600 * second) == wall - 600_000
            && clock.WallMsAt(start + 60 * second) == wall + 60_000 && clock.WallMsAt(-second) == wall - 5_001_000, "A moment was not named by the offset between the two clocks.");
        clock.Observe(start + second, wall + 1200);
        clock.Observe(start + 2 * second, wall + 1800);
        Require(clock.OffsetNs == offset && clock.WallMsAt(start + second) == wall + 1000, "Two readings a moment apart moved the offset.");

        // The wall clock is set ahead an hour: what was recorded before keeps the stamp of the old clock.
        clock.Observe(start + 100 * second, wall + 100_000 + hour);
        Require(clock.OffsetNs == offset + hour * 1_000_000 && clock.WallMsAt(start + 99 * second) == wall + 99_000 && clock.WallMsAt(start + 100 * second) == wall + 100_000 + hour
            && clock.WallMsAt(start + 400 * second) == wall + 400_000 + hour && clock.WallMsAt(start - 300 * second) == wall - 300_000,
            "A moment before the wall clock was set is not looked up by the clock of that moment, or a later one is.");
        // And back by two hours: three stretches, each with its own clock.
        clock.Observe(start + 200 * second, wall + 200_000 - hour);
        Require(clock.WallMsAt(start + 50 * second) == wall + 50_000 && clock.WallMsAt(start + 150 * second) == wall + 150_000 + hour && clock.WallMsAt(start + 250 * second) == wall + 250_000 - hour,
            "A second change of the wall clock lost the first.");
        // Only the newest changes are kept; anything older is named by the oldest of them.
        for (int i = 0; i < 20; ++i) clock.Observe(start + (300 + i) * second, wall + (300 + i) * 1000 + (i + 2) * 10 * hour);
        Require(clock.WallMsAt(start + 319 * second) == wall + 319_000 + 210 * hour && clock.WallMsAt(start + 315 * second) == wall + 315_000 + 170 * hour
            && clock.WallMsAt(start + 311 * second) == wall + 311_000 + 140 * hour && clock.WallMsAt(start) == wall + 140 * hour, "The changes of the wall clock are not bounded.");
    }
}

/// <summary>
/// Equal buckets on the wall clock. Their edges are multiples of the step, so a bucket keeps its place while the window
/// moves over it; <see cref="First"/> is the number of the first bucket counted from 1970.
/// </summary>
internal readonly record struct HistoryGrid(long StepMs, long First, int Count)
{
    internal const int MaximumBuckets = 2000;
    private static readonly int[] StepSeconds = [5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600];

    internal long FromMs => First * StepMs;
    internal long ToMs => (First + Count) * StepMs;

    /// <summary>The shortest step that gives a window no more buckets than the plot is wide; the store keeps nothing finer than five seconds.</summary>
    internal static long StepFor(int seconds, double width)
    {
        double wanted = double.IsFinite(width) ? Math.Clamp(width, 240, MaximumBuckets) : 240;
        foreach (int step in StepSeconds) if (seconds / (double)step <= wanted) return step * 1000L;
        return StepSeconds[^1] * 1000L;
    }

    /// <summary>The buckets that a window ending now touches, the unfinished newest one included.</summary>
    internal static HistoryGrid For(int seconds, double width, long nowMs)
    {
        long step = StepFor(seconds, width), first = HistoryRange.FloorDivide(nowMs - seconds * 1000L, step);
        return new(step, first, (int)(HistoryRange.FloorDivide(nowMs, step) - first + 1));
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(StepFor(10_800, 900) == 15_000 && StepFor(10_800, 2500) == 10_000 && StepFor(86_400, 900) == 120_000 && StepFor(604_800, 900) == 900_000
            && StepFor(604_800, 100) == 3_600_000 && StepFor(10_800, double.NaN) == 60_000 && StepFor(10_800, -1) == 60_000 && StepFor(604_800, 1e9) == 600_000,
            "The bucket step does not follow the width of the plot.");
        foreach (int seconds in HistoryRange.Seconds.Where(HistoryRange.IsLong))
            foreach (double width in new[] { 0d, 240, 617, 1000, 1999, 4000 }) {
                var grid = For(seconds, width, 1_900_000_123_456);
                Require(grid.Count <= MaximumBuckets + 2 && grid.Count >= 100 && grid.FromMs <= 1_900_000_123_456 - seconds * 1000L
                    && grid.FromMs > 1_900_000_123_456 - seconds * 1000L - grid.StepMs && grid.ToMs > 1_900_000_123_456 && grid.ToMs <= 1_900_000_123_456 + grid.StepMs
                    && grid.FromMs % grid.StepMs == 0, "A window is not covered by whole aligned buckets: " + seconds + " s at " + width);
            }
        var early = For(10_800, 900, 1_900_000_000_000);
        var later = For(10_800, 900, 1_900_000_000_000 + 4 * early.StepMs + 7);
        Require(later.StepMs == early.StepMs && later.First == early.First + 4 && later.FromMs == early.FromMs + 4 * early.StepMs,
            "Buckets moved under a window that advanced by whole steps.");
    }
}

/// <summary>Buckets of one series as read from disk; the bucket at position i has the number <see cref="First"/> + i of its grid.</summary>
internal sealed class HistoryStored(long stepMs, long first, HistoryBucket[] buckets)
{
    internal static readonly HistoryBucket Empty = new() { State = HistoryBucketState.NoData, SampleState = SampleState.Gap };
    internal long StepMs => stepMs;
    internal long First => first;
    internal long End => first + buckets.Length;

    internal HistoryBucket At(long number) => number >= first && number < End ? buckets[number - first] : Empty;

    /// <summary>
    /// True when these buckets were read from the first bucket of the window on, so that only its newest part has to be
    /// read again. They are not after the wall clock was set back, or when a longer window of the same step was chosen.
    /// </summary>
    internal bool Covers(in HistoryGrid grid) => stepMs == grid.StepMs && first <= grid.First;

    /// <summary>
    /// What is known after a newer read, cut down to the <paramref name="count"/> buckets of the window that starts at
    /// <paramref name="first"/>: the buckets of the read, and before them those known so far where the read continues
    /// them with no unread bucket between. Nothing outside the window is kept, however far what was known reaches.
    /// Null when nothing of the window is known. A read with another step replaces everything.
    /// </summary>
    internal static HistoryStored? Splice(HistoryStored? old, long stepMs, long first, int count, long from, ReadOnlySpan<HistoryBucket> fresh)
    {
        long start = from, end = from + fresh.Length;
        if (old is not null && old.StepMs == stepMs && old.First < from && old.End >= from) start = old.First; else old = null;
        start = Math.Max(start, first); end = Math.Min(end, first + count);
        if (end <= start) return null;
        var joined = new HistoryBucket[end - start];
        for (long number = start; number < end; ++number) joined[number - start] = number >= from ? fresh[(int)(number - from)] : old!.At(number);
        return new(stepMs, start, joined);
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static HistoryBucket Value(double average) => new() { State = HistoryBucketState.Valid, Average = average, Minimum = average, Maximum = average, CoveragePermille = 1000 };
        var first = Splice(null, 15_000, 100, 8, 100, [Value(1), Value(2), Value(3), Empty]);
        Require(first is { First: 100, End: 104 } && first.At(101).Average == 2 && first.At(103).State == HistoryBucketState.NoData
            && first.At(99).State == HistoryBucketState.NoData && first.At(104).State == HistoryBucketState.NoData, "A first read was not kept as read.");
        var next = Splice(first, 15_000, 101, 8, 102, [Value(30), Value(40), Value(50)]);
        Require(next is { First: 101, End: 105 } && next.At(100).State == HistoryBucketState.NoData && next.At(101).Average == 2 && next.At(102).Average == 30
            && next.At(103).Average == 40 && next.At(104).Average == 50, "A newer read did not replace its part and keep the rest from the start of the window.");
        var apart = Splice(next, 15_000, 110, 8, 112, [Value(7)]);
        Require(apart is { First: 112, End: 113 } && apart.At(111).State == HistoryBucketState.NoData && apart.At(112).Average == 7,
            "A read past the end of what was known claimed the buckets between, which nobody read.");
        var behind = Splice(next, 15_000, 101, 8, 98, [Value(8), Value(9), Value(10), Value(11), Value(12), Value(13), Value(14), Value(15)]);
        Require(behind is { First: 101, End: 106 } && behind.At(101).Average == 11 && behind.At(105).Average == 15 && behind.At(100).State == HistoryBucketState.NoData,
            "A read that starts before the window was not cut down to it.");
        var other = Splice(next, 60_000, 25, 8, 25, [Value(6)]);
        Require(other is { StepMs: 60_000, First: 25, End: 26 } && other.At(25).Average == 6, "Buckets of another step were mixed in.");
        Require(Splice(next, 15_000, 200, 8, 98, [Value(8), Value(9)]) is null && Splice(null, 15_000, 100, 8, 108, [Value(1)]) is null && Splice(next, 15_000, 101, 0, 101, [Value(1)]) is null,
            "Buckets outside the window were kept.");
        Require(default(HistoryBucket).State == HistoryBucketState.Valid && Empty.State == HistoryBucketState.NoData, "An unread bucket would count as a measured zero.");

        // The wall clock is set back an hour under the 3 h window: what was read starts later than the window now, so it
        // no longer counts as covering it, and neither does the newest part read again on top of it.
        const long now = 1_900_000_000_000;
        HistoryGrid before = HistoryGrid.For(10_800, 900, now), back = HistoryGrid.For(10_800, 900, now - 3_600_000), ahead = HistoryGrid.For(10_800, 900, now + 3_600_000);
        var kept = Splice(null, before.StepMs, before.First, before.Count, before.First, new HistoryBucket[before.Count]);
        Require(kept is not null && kept.Covers(before) && kept.Covers(ahead) && !kept.Covers(back) && !kept.Covers(HistoryGrid.For(86_400, 900, now)),
            "Buckets that start later than the window, or have another step, count as covering it.");
        var newest = Splice(kept, back.StepMs, back.First, back.Count, back.First + back.Count - 3, [Value(1), Value(2), Value(3)]);
        Require(newest is not null && newest.First == before.First && newest.End == back.First + back.Count && !newest.Covers(back) && newest.At(newest.End - 1).Average == 3,
            "The newest part of a window was taken for the whole of it after the clock was set back.");
        var whole = Splice(newest, back.StepMs, back.First, back.Count, back.First, new HistoryBucket[back.Count]);
        Require(whole is not null && whole.Covers(back) && whole.First == back.First && whole.End == back.First + back.Count, "A window read from its start does not count as covered.");
        // Set back a year: what was known lies far ahead of the window, and nothing of it is carried along.
        var year = HistoryGrid.For(10_800, 900, now - 365L * 86_400_000);
        var far = Splice(kept, year.StepMs, year.First, year.Count, year.First, new HistoryBucket[year.Count]);
        Require(far is not null && far.First == year.First && far.End - far.First == year.Count && Splice(kept, year.StepMs, year.First, year.Count, kept!.End - 3, new HistoryBucket[3]) is null
            && Splice(far, year.StepMs, year.First, year.Count, year.First + year.Count - 2, new HistoryBucket[4])!.End == year.First + year.Count,
            "More buckets than the window has were kept after the clock was set back.");
    }
}

/// <summary>
/// Joins the buckets read from disk with the samples memory still holds into the points of one line. Every bucket of the
/// window gives at most one point: from memory where memory covers the whole bucket, from disk before that, and from the
/// other source when the preferred one has nothing. A clock that differs by seconds between the two therefore neither
/// doubles nor drops the point at the seam.
/// </summary>
internal sealed class HistoryJoin
{
    private double[] sum = [], peak = [];
    private int[] valid = [];
    private long[] last = [];
    private bool[] seen = [], broken = [];
    private SampleState[] other = [];

    /// <summary>The points of the last run, oldest first; only the first <see cref="Count"/> items hold them.</summary>
    internal long[] Times { get; private set; } = [];
    internal Metric[] Values { get; private set; } = [];
    /// <summary>Highest sample of the bucket behind each point; not a number where the point carries no value.</summary>
    internal double[] Peaks { get; private set; } = [];
    /// <summary>True for a point that no line leads to from the point before it.</summary>
    internal bool[] Breaks { get; private set; } = [];
    /// <summary>Per bucket of the grid: whether it gave a point.</summary>
    internal bool[] Filled { get; private set; } = [];
    internal int Count { get; private set; }

    /// <summary>
    /// Fills the points for <paramref name="grid"/>. Live times are on the monotonic clock, and so are the times of the
    /// points; <paramref name="offsetNs"/> is what has to be added to a monotonic time to get nanoseconds since 1970.
    /// </summary>
    internal void Run(in HistoryGrid grid, HistoryStored? stored, ReadOnlySpan<long> liveTimes, ReadOnlySpan<Metric> liveValues, ReadOnlySpan<bool> liveBreaks, long offsetNs)
    {
        int size = grid.Count;
        if (sum.Length < size) {
            sum = new double[size]; peak = new double[size]; valid = new int[size]; last = new long[size]; seen = new bool[size]; broken = new bool[size];
            other = new SampleState[size]; Times = new long[size]; Values = new Metric[size]; Peaks = new double[size]; Breaks = new bool[size]; Filled = new bool[size];
        }
        Array.Clear(sum, 0, size); Array.Clear(valid, 0, size); Array.Clear(seen, 0, size);
        long stepNs = grid.StepMs * 1_000_000, originNs = grid.First * stepNs - offsetNs;
        for (int i = 0; i < liveTimes.Length; ++i) {
            long slot = HistoryRange.FloorDivide(liveTimes[i] - originNs, stepNs);
            if (slot < 0 || slot >= size) continue;
            if (!seen[slot]) { seen[slot] = true; broken[slot] = liveBreaks[i]; }
            last[slot] = liveTimes[i];
            var metric = liveValues[i];
            if (metric.State == SampleState.Valid && double.IsFinite(metric.Value)) {
                sum[slot] += metric.Value;
                peak[slot] = valid[slot]++ == 0 ? metric.Value : Math.Max(peak[slot], metric.Value);
            } else other[slot] = metric.State == SampleState.Valid ? SampleState.Error : metric.State;
        }
        // The first bucket that starts no earlier than the oldest sample in memory.
        long liveFrom = liveTimes.Length == 0 ? long.MaxValue : -HistoryRange.FloorDivide(originNs - liveTimes[0], stepNs);
        if (stored is not null && stored.StepMs != grid.StepMs) stored = null;
        Count = 0;
        long previous = long.MinValue;
        bool previousLive = false;
        for (int slot = 0; slot < size; ++slot) {
            var disk = stored?.At(grid.First + slot) ?? HistoryStored.Empty;
            bool diskValid = disk.State == HistoryBucketState.Valid && double.IsFinite(disk.Average), liveValid = valid[slot] > 0;
            bool diskSilent = disk.State == HistoryBucketState.Unavailable, liveSilent = seen[slot] && !liveValid;
            int source = slot >= liveFrom ? liveValid ? 1 : diskValid ? 2 : liveSilent ? 3 : diskSilent ? 4 : 0
                : diskValid ? 2 : liveValid ? 1 : diskSilent ? 4 : liveSilent ? 3 : 0;
            Filled[slot] = source != 0;
            if (source == 0) continue;
            bool live = source is 1 or 3;
            long start = originNs + slot * stepNs, middle = start + stepNs / 2;
            // The newest bucket is still filling: its point follows the newest sample until that passes the middle.
            Times[Count] = live ? Math.Clamp(last[slot], start, middle) : middle;
            Values[Count] = source switch {
                1 => new Metric { Value = sum[slot] / valid[slot], State = SampleState.Valid },
                2 => new Metric { Value = disk.Average, State = SampleState.Valid },
                3 => new Metric { State = other[slot] },
                _ => new Metric { State = disk.SampleState == SampleState.Valid ? SampleState.Unavailable : disk.SampleState }
            };
            Peaks[Count] = source == 1 ? peak[slot] : source == 2 ? disk.Maximum : double.NaN;
            // Neighbouring buckets are joined by a line; across an empty bucket only samples that memory holds without a break are.
            Breaks[Count] = Count > 0 && slot != previous + 1 && !(live && previousLive && !broken[slot]);
            previous = slot; previousLive = live; ++Count;
        }
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static HistoryBucket Value(double average, double maximum) => new() { State = HistoryBucketState.Valid, Average = average, Minimum = average, Maximum = maximum, CoveragePermille = 1000 };
        static Metric Sample(double value) => new() { Value = value, State = SampleState.Valid };
        const long step = 15_000, stepNs = step * 1_000_000, offset = 1_900_000_000_000_000_000 - 5_000_000_000_000;
        // Twenty buckets; the disk holds the first twelve, memory one sample a second from the start of the eleventh.
        var grid = new HistoryGrid(step, HistoryRange.FloorDivide(1_900_000_000_000, step), 20);
        long origin = grid.First * stepNs - offset;
        var disk = new HistoryBucket[12];
        for (int i = 0; i < disk.Length; ++i) disk[i] = Value(10 + i, 50 + i);
        var stored = new HistoryStored(step, grid.First, disk);
        // Enough samples to reach past the window, so that a clock behind by a bucket still fills the newest one.
        long[] times = new long[11 * 15]; var values = new Metric[times.Length]; var breaks = new bool[times.Length];
        const int partial = 9 * 15 + 4;
        var join = new HistoryJoin();
        foreach (long skew in new[] { 0L, 3_000_000_000, -3_000_000_000, 14_999_000_000, -14_999_000_000 }) {
            for (int i = 0; i < times.Length; ++i) { times[i] = origin + 10 * stepNs + i * 1_000_000_000L + skew + 500_000_000; values[i] = Sample(100 + i / 15); }
            join.Run(grid, stored, times, values, breaks, offset);
            Require(join.Count == 20 && join.Filled.Take(20).All(filled => filled), "The join lost or doubled a bucket with clocks apart by " + skew / 1_000_000_000d + " s.");
            for (int i = 1; i < join.Count; ++i)
                Require(join.Times[i] - join.Times[i - 1] is > 0 and <= 2 * stepNs && !join.Breaks[i], "The line is torn or folded at the seam with clocks apart by " + skew / 1_000_000_000d + " s.");
            Require(join.Values[0].Value == 10 && join.Peaks[0] == 50 && join.Values[9].Value == 19 && join.Values[19].Value >= 100 && join.Values.Take(20).All(value => value.State == SampleState.Valid),
                "The join mixed the values of disk and memory.");
        }
        for (int i = 0; i < times.Length; ++i) { times[i] = origin + 10 * stepNs + i * 1_000_000_000L + 500_000_000; values[i] = Sample(i % 15 == 14 ? 300 : 100); }
        join.Run(grid, stored, times.AsSpan(0, partial), values.AsSpan(0, partial), breaks.AsSpan(0, partial), offset);
        Require(join.Count == 20 && join.Values[10].Value == 19 + 1 && join.Values[11].Value == (14 * 100 + 300) / 15d && join.Peaks[11] == 300 && join.Values[12].Value == (14 * 100 + 300) / 15d
            && join.Times[11] == origin + 11 * stepNs + stepNs / 2, "A bucket that memory covers whole did not take the average and the peak of its samples.");
        // The newest bucket holds four samples: its point sits at the newest one, not in the middle that lies ahead.
        Require(join.Times[19] == times[partial - 1] && join.Values[19].Value == 100 && join.Times[19] < origin + 19 * stepNs + stepNs / 2, "The point of the unfinished bucket ran ahead of its newest sample.");

        // Memory starts in the middle of a bucket the disk knows nothing about, and the disk lacks one bucket in between.
        disk[5] = HistoryStored.Empty; disk[11] = HistoryStored.Empty; disk[10] = HistoryStored.Empty; disk[3] = new() { State = HistoryBucketState.Unavailable, SampleState = SampleState.AccessDenied };
        for (int i = 0; i < times.Length; ++i) { times[i] = origin + 10 * stepNs + 6_000_000_000 + i * 1_000_000_000L; values[i] = Sample(40); }
        join.Run(grid, stored, times.AsSpan(0, partial), values.AsSpan(0, partial), breaks.AsSpan(0, partial), offset);
        Require(join.Count == 19 && !join.Filled[5] && join.Filled[10] && join.Breaks[5] && !join.Breaks[4] && join.Values[3].State == SampleState.AccessDenied && double.IsNaN(join.Peaks[3])
            && join.Values[9].Value == 40 && !join.Breaks[9] && !join.Breaks[10], "A bucket without data did not break the line, or a part bucket at the seam was dropped.");

        // A pause in memory longer than a bucket breaks the line; a single bucket that memory skipped without a break does not.
        var sparse = new long[] { origin + 12 * stepNs + 1, origin + 14 * stepNs + 1, origin + 17 * stepNs + 1 };
        join.Run(grid, null, sparse, [Sample(1), Sample(2), Sample(3)], [false, false, true], offset);
        Require(join.Count == 3 && !join.Breaks[0] && !join.Breaks[1] && join.Breaks[2] && join.Filled[12] && !join.Filled[13] && join.Filled[14] && !join.Filled[0],
            "Samples in memory were joined across a break, or torn where memory has none.");
        join.Run(grid, null, sparse, [new() { State = SampleState.Unavailable }, new() { Value = double.NaN, State = SampleState.Valid }, Sample(3)], [false, false, false], offset);
        Require(join.Count == 3 && join.Values[0].State == SampleState.Unavailable && join.Values[1].State == SampleState.Error && join.Values[2].State == SampleState.Valid,
            "A sample without a value became a value.");
        join.Run(grid, null, [], [], [], offset);
        Require(join.Count == 0 && !join.Filled.Take(20).Any(filled => filled), "An empty window gave points.");
        join.Run(grid, new HistoryStored(60_000, grid.First, disk), [], [], [], offset);
        Require(join.Count == 0, "Buckets of another step were drawn.");
    }
}

/// <summary>One stretch of a window that the graphs mark as a gap, and why nothing was recorded in it.</summary>
internal readonly record struct HistoryGapSegment(long StartMs, long EndMs, HistoryGapReason Reason);

internal static class HistoryGaps
{
    internal const int MaximumSegments = 256;

    /// <summary>
    /// The stretches of the window to mark: the gaps the store reports, cut down to the buckets that gave no point. A gap
    /// that memory covers, or one shorter than the bucket around it, is therefore not marked.
    /// </summary>
    internal static void Segments(ReadOnlySpan<HistoryGap> gaps, in HistoryGrid grid, ReadOnlySpan<bool> filled, long nowMs, List<HistoryGapSegment> result)
    {
        result.Clear();
        long from = grid.FromMs, to = Math.Min(grid.ToMs, nowMs);
        foreach (ref readonly var gap in gaps) {
            long start = Math.Max(gap.StartMs, from), end = Math.Min(gap.EndMs, to);
            if (end <= start) continue;
            int first = (int)((start - from) / grid.StepMs), last = (int)((end - 1 - from) / grid.StepMs), run = -1;
            for (int slot = first; slot <= last + 1; ++slot) {
                if (slot <= last && slot < filled.Length && !filled[slot]) { if (run < 0) run = slot; continue; }
                if (run < 0) continue;
                if (result.Count == MaximumSegments) return;
                result.Add(new(Math.Max(start, from + run * grid.StepMs), Math.Min(end, from + slot * grid.StepMs), gap.Reason));
                run = -1;
            }
        }
    }

    /// <summary>The marked gap at a moment, also when the moment misses it by no more than <paramref name="reachMs"/>.</summary>
    internal static HistoryGapSegment? At(List<HistoryGapSegment> segments, long timeMs, long reachMs = 0)
    {
        foreach (var segment in segments) if (timeMs >= segment.StartMs - reachMs && timeMs < segment.EndMs + reachMs) return segment;
        return null;
    }

    /// <summary>Left edge and width of a gap in a plot that shows [fromMs, toMs) over <paramref name="width"/>; null when less than a pixel of it would show.</summary>
    internal static (double Left, double Width)? Band(in HistoryGapSegment segment, long fromMs, long toMs, double width)
    {
        if (!(width > 0) || !double.IsFinite(width) || toMs <= fromMs) return null;
        double span = toMs - fromMs;
        double left = Math.Clamp((segment.StartMs - fromMs) * width / span, 0, width), right = Math.Clamp((segment.EndMs - fromMs) * width / span, 0, width);
        return right - left >= 1 ? (left, right - left) : null;
    }

    /// <summary>Why nothing was recorded, as the tooltip over a gap says it.</summary>
    internal static string Reason(HistoryGapReason reason) => reason switch {
        HistoryGapReason.Sleep => Loc.T("Počítač spal"),
        HistoryGapReason.PowerOff => Loc.T("Počítač byl vypnutý nebo se restartoval"),
        HistoryGapReason.NotRunning => Loc.T("Aplikace neběžela"),
        HistoryGapReason.NotRecorded => Loc.T("Záznam byl pozastavený nebo vypnutý"),
        HistoryGapReason.ClockChange => Loc.T("Změnil se systémový čas"),
        _ => Loc.T("Bez záznamu")
    };

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static HistoryGap Gap(long start, long end, HistoryGapReason reason) => new() { StartMs = start, EndMs = end, Reason = reason };
        var grid = new HistoryGrid(10_000, 100, 10);
        long from = grid.FromMs;
        bool[] filled = [true, false, false, true, true, false, true, false, false, false];
        var segments = new List<HistoryGapSegment>();
        Segments([Gap(from + 12_000, from + 31_000, HistoryGapReason.Sleep), Gap(from + 41_000, from + 44_000, HistoryGapReason.NotRunning),
            Gap(from + 52_000, from + 58_000, HistoryGapReason.PowerOff), Gap(from + 65_000, from + 500_000, HistoryGapReason.NoHistory),
            Gap(from - 90_000, from - 1, HistoryGapReason.ClockChange)], grid, filled, from + 93_000, segments);
        Require(segments.Count == 3 && segments[0] == new HistoryGapSegment(from + 12_000, from + 30_000, HistoryGapReason.Sleep)
            && segments[1] == new HistoryGapSegment(from + 52_000, from + 58_000, HistoryGapReason.PowerOff)
            && segments[2] == new HistoryGapSegment(from + 70_000, from + 93_000, HistoryGapReason.NoHistory),
            "Recorded gaps were not cut down to the empty buckets of the window: " + string.Join("; ", segments));
        Require(At(segments, from + 12_000)?.Reason == HistoryGapReason.Sleep && At(segments, from + 29_999)?.Reason == HistoryGapReason.Sleep && At(segments, from + 30_000) is null
            && At(segments, from + 11_999) is null && At(segments, from + 11_000, 1000)?.Reason == HistoryGapReason.Sleep && At(segments, from + 55_000)?.Reason == HistoryGapReason.PowerOff
            && At(segments, from + 92_999)?.Reason == HistoryGapReason.NoHistory && At(segments, from + 45_000) is null, "The gap under the cursor is not the marked one.");
        Segments([Gap(from, from + 100_000, HistoryGapReason.NotRecorded)], grid, new bool[10], from + 100_000, segments);
        Require(segments is [{ } whole] && whole == new HistoryGapSegment(from, from + 100_000, HistoryGapReason.NotRecorded), "A gap over the whole window was split.");
        Segments([Gap(from, from + 100_000, HistoryGapReason.NotRecorded)], grid, [true, true, true, true, true, true, true, true, true, true], from + 100_000, segments);
        Require(segments.Count == 0, "A gap was marked over buckets that have points.");
        var many = new HistoryGap[400];
        var none = new bool[2000];
        for (int i = 0; i < many.Length; ++i) many[i] = Gap(i * 20_000L, i * 20_000L + 10_000, HistoryGapReason.Sleep);
        Segments(many, new HistoryGrid(10_000, 0, 2000), none, 20_000_000, segments);
        Require(segments.Count == MaximumSegments, "The number of marked gaps is not bounded.");

        var hour = new HistoryGapSegment(3_600_000, 7_200_000, HistoryGapReason.Sleep);
        Require(Band(hour, 0, 36_000_000, 1000) is { Left: 100, Width: 100 } && Band(hour, 5_400_000, 9_000_000, 1000) is { Left: 0, Width: 500 }
            && Band(hour, 0, 5_400_000, 900) is { Left: 600, Width: 300 } && Band(hour, 7_200_000, 9_000_000, 1000) is null && Band(hour, 0, 3_600_000, 1000) is null
            && Band(new(0, 60_000, HistoryGapReason.Sleep), 0, 604_800_000, 1000) is null && Band(hour, 0, 36_000_000, 0) is null && Band(hour, 0, 36_000_000, double.NaN) is null
            && Band(hour, 10, 10, 1000) is null, "A gap was not mapped to its part of the plot, or one thinner than a pixel was drawn.");
        var reasons = Enum.GetValues<HistoryGapReason>().Select(Reason).ToArray();
        Require(reasons.All(text => text.Length > 0) && reasons.Distinct().Count() == reasons.Length - 1 && Reason(HistoryGapReason.Unknown) == Reason(HistoryGapReason.NoHistory)
            && Reason(HistoryGapReason.Sleep) != Reason(HistoryGapReason.PowerOff) && Reason(HistoryGapReason.NotRunning) != Reason(HistoryGapReason.NotRecorded)
            && Reason((HistoryGapReason)99) == Reason(HistoryGapReason.NoHistory), "A reason of a gap has no text of its own.");
    }
}

internal enum HistoryMomentSource { Memory, Disk }

/// <summary>Which of the two process histories answers for a chosen moment or stretch.</summary>
internal static class HistoryMoment
{
    /// <summary>
    /// Memory answers while it still holds the start of what was asked, within <paramref name="reachNs"/> before its oldest
    /// snapshot; anything older comes from disk when a store is open. Times are on the monotonic clock and may be negative.
    /// </summary>
    internal static HistoryMomentSource Source(long startNs, bool memoryHolds, long firstRetainedNs, long reachNs, bool disk) =>
        !disk || memoryHolds && startNs >= firstRetainedNs - Math.Max(0, reachNs) ? HistoryMomentSource.Memory : HistoryMomentSource.Disk;

    /// <summary>
    /// What is shown once the disk has answered. A store that is open need not have recorded what was asked: the
    /// recording may be off, or the writer failing. The disk is shown when it has a frame for it; otherwise the frames
    /// that memory holds of it; and when neither has any, the empty answer of the disk, which names the gap.
    /// </summary>
    internal static HistoryMomentSource Shown(bool diskFrames, int memoryFrames) =>
        diskFrames || memoryFrames <= 0 ? HistoryMomentSource.Disk : HistoryMomentSource.Memory;

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        const long first = 500_000_000_000, second = 1_000_000_000;
        Require(Source(first, true, first, second, true) == HistoryMomentSource.Memory && Source(first + 60 * second, true, first, second, true) == HistoryMomentSource.Memory
            && Source(first - second, true, first, second, true) == HistoryMomentSource.Memory && Source(first - second - 1, true, first, second, true) == HistoryMomentSource.Disk
            && Source(first - 3600 * second, true, first, second, true) == HistoryMomentSource.Disk && Source(-7 * 86_400 * second, true, first, second, true) == HistoryMomentSource.Disk,
            "A moment was not answered by memory exactly while memory holds it.");
        Require(Source(first - 3600 * second, true, first, second, false) == HistoryMomentSource.Memory && Source(first, false, 0, second, false) == HistoryMomentSource.Memory
            && Source(first, false, 0, second, true) == HistoryMomentSource.Disk && Source(-5, false, 0, second, true) == HistoryMomentSource.Disk
            && Source(first - 2 * second, true, first, -second, true) == HistoryMomentSource.Disk, "Without a store, or without snapshots in memory, the wrong history was asked.");
        // A stretch from eight minutes ago, of which memory holds the last four, with a store that recorded none of it.
        Require(Source(first - 240 * second, true, first, second, true) == HistoryMomentSource.Disk && Shown(false, 240) == HistoryMomentSource.Memory
            && Shown(false, 1) == HistoryMomentSource.Memory && Shown(true, 240) == HistoryMomentSource.Disk && Shown(true, 0) == HistoryMomentSource.Disk
            && Shown(false, 0) == HistoryMomentSource.Disk && Shown(false, -1) == HistoryMomentSource.Disk,
            "A store without a frame for the stretch was shown in place of the frames memory holds, or memory without any in place of the store.");
    }
}
