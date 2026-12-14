using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed class HistorySeries
{
    private const int Capacity = 2401;
    internal const int MaximumPoints = Capacity;
    private long[] times = [];
    private Metric[] values = [];
    private bool[] breaks = [];
    // Only in a series loaded with the points of a long window: the highest sample behind each point, and half its bucket.
    private double[] peaks = [];
    private long reach;
    private bool breakNext;
    private int first, count;
    public int Count => count;
    /// <summary>Changes whenever the content does, so a chart knows when to draw again.</summary>
    internal long Revision { get; private set; }
    public long LastTime => count == 0 ? 0 : times[(first + count - 1) % Capacity];
    public long FirstTime => count == 0 ? 0 : times[first];
    public Metric LastValue => count == 0 ? new Metric { State = SampleState.First } : values[(first + count - 1) % Capacity];

    public void Append(long time, Metric value)
    {
        if (count > 0 && time <= LastTime) return;
        long previous = count > 0 ? LastTime : 0;
        if (times.Length == 0) { times = new long[Capacity]; values = new Metric[Capacity]; breaks = new bool[Capacity]; }
        int slot = (first + count) % Capacity;
        if (count == Capacity) first = (first + 1) % Capacity;
        else ++count;
        // The gap is judged against the refresh interval in force now, so older samples keep their lines after the interval changes.
        times[slot] = time; values[slot] = value; breaks[slot] = breakNext || previous > 0 && time - previous > MonitorModel.GapAfterNs; breakNext = false;
        ++Revision;
    }

    /// <summary>Copies the samples, oldest first, into spans that hold at least <see cref="Count"/> items, and returns their number.</summary>
    internal int CopyTo(Span<long> time, Span<Metric> value, Span<bool> broken)
    {
        for (int i = 0; i < count; ++i) {
            int slot = (first + i) % Capacity;
            time[i] = times[slot]; value[i] = values[slot]; broken[i] = breaks[slot];
        }
        return count;
    }

    /// <summary>
    /// Replaces the content with the points of a long window: one point per bucket of <paramref name="stepNs"/>, oldest
    /// first, each with the highest sample of its bucket. Times may lie before the start of the monotonic clock.
    /// </summary>
    internal void Load(ReadOnlySpan<long> time, ReadOnlySpan<Metric> value, ReadOnlySpan<double> peak, ReadOnlySpan<bool> broken, long stepNs)
    {
        int length = Math.Min(time.Length, Capacity);
        if (times.Length == 0) { times = new long[Capacity]; values = new Metric[Capacity]; breaks = new bool[Capacity]; }
        if (peaks.Length == 0) peaks = new double[Capacity];
        time[..length].CopyTo(times); value[..length].CopyTo(values); peak[..length].CopyTo(peaks); broken[..length].CopyTo(breaks);
        first = 0; count = length; breakNext = false; reach = Math.Max(1, stepNs / 2);
        ++Revision;
    }

    /// <summary>The highest sample behind the point at exactly this time; null in a series of plain samples and where the point has no value.</summary>
    internal double? Peak(long time)
    {
        if (reach == 0) return null;
        int index = Array.BinarySearch(times, 0, count, time);
        return index >= 0 && double.IsFinite(peaks[index]) ? peaks[index] : null;
    }

    public void BreakNext() => breakNext = true;

    public double Maximum(long start, double minimum)
    {
        double maximum = minimum;
        for (int i = 0; i < count; ++i) {
            int slot = (first + i) % Capacity;
            if (times[slot] >= start && values[slot].State == SampleState.Valid)
                maximum = Math.Max(maximum, values[slot].Value * 1.1);
        }
        return maximum;
    }

    /// <summary>Average and peak of valid samples within [start, end]; null when none is valid.</summary>
    public (double Average, double Peak)? Summary(long start, long end)
    {
        double sum = 0, peak = double.NegativeInfinity; int valid = 0;
        for (int i = 0; i < count; ++i) {
            int slot = (first + i) % Capacity;
            if (times[slot] < start || times[slot] > end || values[slot].State != SampleState.Valid || !double.IsFinite(values[slot].Value)) continue;
            sum += values[slot].Value; peak = Math.Max(peak, values[slot].Value); ++valid;
        }
        return valid == 0 ? null : (sum / valid, peak);
    }

    public (long Time, Metric Value)? At(long time)
    {
        // A point of a long window stands for its whole bucket; a sample only for half the gap that breaks a line.
        bool points = this.reach > 0;
        long reach = points ? this.reach : MonitorModel.GapAfterNs / 2;
        if (count == 0 || time < FirstTime - (points ? reach : 0) || time > LastTime + reach) return null;
        int low = 0, high = count - 1;
        while (low < high) {
            int middle = (low + high) / 2;
            if (times[(first + middle) % Capacity] < time) low = middle + 1; else high = middle;
        }
        int slot = (first + low) % Capacity;
        if (low > 0) {
            int previous = (slot + Capacity - 1) % Capacity;
            if (!points && breaks[slot] && time > times[previous] && time < times[slot]) return null;
            if (Math.Abs(time - times[previous]) < Math.Abs(times[slot] - time)) slot = previous;
        }
        return Math.Abs(times[slot] - time) <= reach ? (times[slot], values[slot]) : null;
    }

    public Geometry Build(double width, double height, long now, int seconds, double maximum, bool fill = false)
        => GraphShape.ToGeometry(BuildShape(width, height, now, seconds, maximum, fill))!;

    /// <summary>Computes the polyline outline without creating any XAML object, so every consumer can own a private geometry.</summary>
    public GraphShape BuildShape(double width, double height, long now, int seconds, double maximum, bool fill = false)
    {
        var figures = new List<GraphShape.Figure>();
        // NaN passes every comparison and Math.Clamp keeps it, and a NaN point makes WinUI reject the geometry (suspected cause of F131).
        if (!(width > 0) || !(height > 0) || !(maximum > 0) || !double.IsFinite(width + height + maximum)) return new GraphShape(figures);
        long duration = seconds * 1_000_000_000L, start = now - duration, prior = 0;
        Point figureStart = default;
        var points = new List<Point>();
        bool open = false;
        Point last = default;
        void Close()
        {
            if (!open) return;
            if (fill) points.Add(new Point(last.X, height));
            figures.Add(new GraphShape.Figure(figureStart, points.ToArray(), fill));
            points.Clear(); open = false;
        }
        for (int i = 0; i < count; ++i) {
            int slot = (first + i) % Capacity;
            if (times[slot] < start) continue;
            var value = values[slot];
            bool usable = value.State == SampleState.Valid && double.IsFinite(value.Value);
            if (breaks[slot] || !usable) Close();
            prior = times[slot];
            if (!usable) continue;
            last = new Point(Math.Clamp((double)(times[slot] - start) / duration, 0, 1) * width,
                height * (1 - Math.Clamp(value.Value / maximum, 0, 1)));
            if (!open) {
                open = true;
                figureStart = fill ? new Point(last.X, height) : last;
                if (fill) points.Add(last);
            } else points.Add(last);
        }
        Close();
        return new GraphShape(figures);
    }

    internal static unsafe void ReplacePoints(PointCollection collection, ReadOnlySpan<Point> points)
    {
        // IVector<Point>::ReplaceAll is slot 17; its ABI points contain two 32-bit floats.
        var values = new VectorPoint[points.Length];
        for (int i = 0; i < values.Length; ++i) values[i] = new VectorPoint(points[i]);
        using var vector = ((WinRT.IWinRTObject)collection).NativeObject.As(ABI.System.Collections.Generic.IListMethods<Point>.IID);
        int result;
        fixed (VectorPoint* data = values) {
            var replace = (delegate* unmanaged[Stdcall]<nint, uint, VectorPoint*, int>)(*(nint**)vector.ThisPtr)[17];
            result = replace(vector.ThisPtr, (uint)values.Length, data);
        }
        GC.KeepAlive(collection);
        WinRT.ExceptionHelpers.ThrowExceptionForHR(result);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private readonly struct VectorPoint(Point value)
    {
        internal readonly float X = (float)value.X, Y = (float)value.Y;
    }
}

/// <summary>Immutable outline of a history graph. Each x:Bind target materializes its own geometry because a XAML geometry cannot be shared by several shapes.</summary>
public sealed class GraphShape(List<GraphShape.Figure> figures)
{
    public readonly record struct Figure(Point Start, Point[] Points, bool Closed);
    public IReadOnlyList<Figure> Figures => figures;

    public static Geometry? ToGeometry(GraphShape? shape)
    {
        if (shape is null) return null;
        var geometry = new PathGeometry();
        foreach (var item in shape.Figures) {
            var line = new PolyLineSegment();
            var figure = new PathFigure { StartPoint = item.Start, IsFilled = item.Closed, IsClosed = item.Closed };
            figure.Segments.Add(line);
            HistorySeries.ReplacePoints(line.Points, item.Points);
            geometry.Figures.Add(figure);
        }
        return geometry;
    }
}
