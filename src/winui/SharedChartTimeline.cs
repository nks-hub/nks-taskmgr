namespace NksTaskMgr.WinUI;

public readonly record struct ChartTimelineRange(long StartNs, long EndNs)
{
    public long DurationNs => EndNs - StartNs;
}

public readonly record struct ChartTimelineState(long? CursorTimeNs, bool IsPinned, long? RangeAnchorNs, long? RangeEndNs)
{
    internal object? SourceOwner { get; init; }
    public ChartTimelineRange? Interval => RangeAnchorNs is { } a && RangeEndNs is { } b && a != b
        ? new(Math.Min(a, b), Math.Max(a, b)) : null;
}

public sealed class ChartTimelineChangedEventArgs(ChartTimelineState state) : EventArgs
{
    public ChartTimelineState State { get; } = state;
}

// A timeline belongs to its views' UI thread. It never queries a current process or a clock.
// Times are on the monotonic clock; a moment before the start of that clock, which a long window reaches, is negative.
public sealed class SharedChartTimeline
{
    private object? hoverOwner;
    /// <summary>Where the charts on this timeline get their lines for a window longer than memory holds; null leaves them with memory alone.</summary>
    internal HistoryRanges? History { get; set; }
    public ChartTimelineState State { get; private set; }
    public ChartTimelineRange? Interval => State.Interval;
    public event EventHandler<ChartTimelineChangedEventArgs>? Changed;
    public event EventHandler<ChartTimelineChangedEventArgs>? RangeChanged;
    /// <summary>The time under the pointer while a time is pinned, and the chart it is over; the pin, the range and the cards that belong to them do not move with it.</summary>
    internal (long Time, object Owner)? PinnedHover { get; private set; }
    /// <summary>Raised when <see cref="PinnedHover"/> changes; <see cref="Changed"/> is not.</summary>
    internal event EventHandler? HoverChanged;
    private void SetPinnedHover((long Time, object Owner)? value)
    {
        if (PinnedHover == value) return;
        PinnedHover = value; HoverChanged?.Invoke(this, EventArgs.Empty);
    }
    /// <summary>Raised when a mouse drag on any attached chart finishes with a range selected.</summary>
    public event EventHandler? RangeDragged;
    internal void FinishDrag() { if (Interval is not null) RangeDragged?.Invoke(this, EventArgs.Empty); }

    public void SetCursor(long? timeNs, bool pinned = false)
    {
        hoverOwner = null;
        Publish(new(timeNs, timeNs is not null && pinned, null, null));
    }
    public void SetRange(long startNs, long endNs)
    {
        if (startNs == endNs) throw new ArgumentException("Konce intervalu musí být různé.");
        hoverOwner = null; Publish(new(endNs, true, startNs, endNs));
    }
    public void Clear() { hoverOwner = null; Publish(default); }
    public void ClearRange() => Publish(State with { RangeAnchorNs = null, RangeEndNs = null });

    internal void Hover(object owner, long timeNs)
    {
        if (State.IsPinned) { SetPinnedHover((timeNs, owner)); return; }
        hoverOwner = owner; Publish(State with { CursorTimeNs = timeNs, SourceOwner = owner });
    }
    internal void Leave(object owner)
    {
        if (PinnedHover is { } over && ReferenceEquals(over.Owner, owner)) SetPinnedHover(null);
        if (!ReferenceEquals(hoverOwner, owner)) return;
        hoverOwner = null;
        if (!State.IsPinned) Publish(State with { CursorTimeNs = null, SourceOwner = null });
    }
    internal bool IsSource(object owner) => ReferenceEquals(State.SourceOwner, owner);
    internal void Focus(object owner) => Publish(State with { SourceOwner = owner });
    internal void SelectCursor(object owner, long timeNs, bool pinned)
    {
        hoverOwner = pinned ? null : owner;
        Publish(new(timeNs, pinned, null, null) { SourceOwner = owner });
    }
    internal void Navigate(object owner, long timeNs)
    {
        hoverOwner = null;
        // The first endpoint survives keyboard navigation until Shift+Enter picks the second.
        Publish(new(timeNs, true, State.RangeEndNs is null ? State.RangeAnchorNs : null, null) { SourceOwner = owner });
    }
    internal void SelectRangePoint(object owner, long timeNs)
    {
        hoverOwner = null;
        if (State.RangeAnchorNs is not { } start || State.RangeEndNs is not null)
            Publish(new(timeNs, true, timeNs, null) { SourceOwner = owner });
        else Publish(new(timeNs, true, start, timeNs == start ? null : timeNs) { SourceOwner = owner });
    }
    internal void Drag(object owner, long startNs, long endNs)
    {
        hoverOwner = null;
        Publish(new(endNs, true, startNs, endNs == startNs ? null : endNs) { SourceOwner = owner });
    }
    private void Publish(ChartTimelineState value)
    {
        if (value == State) return;
        if (!value.IsPinned) PinnedHover = null;
        bool rangeChanged = value.RangeAnchorNs != State.RangeAnchorNs || value.RangeEndNs != State.RangeEndNs;
        State = value;
        var args = new ChartTimelineChangedEventArgs(value);
        Changed?.Invoke(this, args);
        if (rangeChanged) RangeChanged?.Invoke(this, args);
    }
}
