using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>Checks of the Prostředky page that need no window: the choice of quantities, the points and shapes of the graph, the notices and the reading of a store of its own.</summary>
internal static class HistoryResourcesChecks
{
    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        HistoryWindow.Check(); HistoryProcessLines.Check();
        long now = 1_900_000_000_000;

        // The quantities offered: told apart by the series recorded under a resource, named by the device that runs now.
        static NksTaskMgr.Native.HistorySeries Series(HistoryChannel channel, string resource, string detail = "") => new(new(channel, 0, 0, resource, detail), "");
        NksTaskMgr.Native.HistorySeries[] recorded = [Series(HistoryChannel.Primary, "cpu"), Series(HistoryChannel.Kernel, "cpu"), Series(HistoryChannel.Processor, "cpu"), Series(HistoryChannel.Primary, "memory"), Series(HistoryChannel.PageFile, "memory"),
            Series(HistoryChannel.Primary, "gpu-x"), Series(HistoryChannel.Dedicated, "gpu-x"), Series(HistoryChannel.Engine, "gpu-x", "engine"), Series(HistoryChannel.Primary, "net-x"), Series(HistoryChannel.Upload, "net-x"),
            Series(HistoryChannel.Primary, "disk-b"), Series(HistoryChannel.DiskRead, "disk-b"), Series(HistoryChannel.DiskWrite, "disk-b"), Series(HistoryChannel.Primary, "disk-a"), Series(HistoryChannel.DiskRead, "disk-a"),
            Series(HistoryChannel.Primary, "mystery"), Series(HistoryChannel.Upload, "only-upload")];
        (string Title, ResourceKind Kind, double Capacity)? Live(string id) => id switch {
            "memory" => ("Memory", ResourceKind.Memory, 8e9), "disk-a" => ("Disk A", ResourceKind.Disk, 0), "mystery" => ("Mystery", ResourceKind.Gpu, 0), _ => null
        };
        var choices = HistoryChoices.Build(recorded, Live);
        Require(choices.Select(choice => choice.Title).SequenceEqual(["CPU", "Memory", "Disk A", Loc.F("{0} – čtení", "Disk A"), Loc.F("Disk {0}", 2), Loc.F("{0} – čtení", Loc.F("Disk {0}", 2)), Loc.F("{0} – zápis", Loc.F("Disk {0}", 2)),
            Loc.F("{0} – příjem", Loc.T("Síť")), Loc.F("{0} – odesílání", Loc.T("Síť")), "GPU 1", Loc.F("{0} – vyhrazená paměť", "GPU 1"), "Mystery"]),
            "The quantities of the store were not listed by kind, or a series that is not a resource was.");
        Require(choices.Length == 12 && choices[0].Key == new HistorySeriesKey(HistoryChannel.Primary, 0, 0, "cpu", "") && choices[0].Unit == ChartUnit.Percent && choices[0].Capacity == 100
            && choices[1].Unit == ChartUnit.Bytes && choices[1].Capacity == 8e9 && choices[3].Unit == ChartUnit.BytesPerSecond && choices[6].Key.Channel == HistoryChannel.DiskWrite
            && choices[7].Unit == ChartUnit.BitsPerSecond && choices[8].Key.Channel == HistoryChannel.Upload && choices[8].Key.ResourceId == "net-x" && choices[10].Unit == ChartUnit.Bytes
            && choices.Select(choice => choice.Key).Distinct().Count() == choices.Length && choices.All(choice => choice.Color != 0) && choices[2].Color == Display.ResourceColor(ResourceKind.Disk),
            "A quantity lost its key, its unit, its scale or its colour.");
        var powers = HistoryChoices.Build([Series(HistoryChannel.Primary, "cpu"), Series(HistoryChannel.Power, "cpu"), Series(HistoryChannel.Primary, "gpu-x"), Series(HistoryChannel.Engine, "gpu-x", "engine"),
            Series(HistoryChannel.Power, "gpu-x"), Series(HistoryChannel.Primary, "battery:1"), Series(HistoryChannel.Power, "battery:1")], _ => null);
        Require(powers.Select(choice => choice.Title).SequenceEqual(["CPU", Loc.F("{0} – příkon", "CPU"), "GPU", Loc.F("{0} – příkon", "GPU"), Loc.T("Baterie"), Loc.F("{0} – příkon", Loc.T("Baterie"))])
            && powers[1].Unit == ChartUnit.Watts && powers[3] is { Unit: ChartUnit.Percent, Capacity: 0 } && powers[4] is { Unit: ChartUnit.Percent, Capacity: 100 } && powers[5].Unit == ChartUnit.Watts,
            "The power of a device was not offered, or not in its unit.");
        Require(HistoryChoices.Build([], Live).Length == 0 && HistoryChoices.Build([Series(HistoryChannel.Kernel, "cpu")], Live).Length == 0, "An empty store offered a quantity.");

        // The points of a window: a bucket stands for its time, a gap is neither a zero nor crossed by a line, and says why.
        static HistoryBucket Value(double average, double maximum) => new() { State = HistoryBucketState.Valid, Average = average, Minimum = average, Maximum = maximum, CoveragePermille = 1000 };
        const long step = 15_000;
        var grid = new HistoryGrid(step, 126_666_666, 10);
        HistoryBucket[] buckets = [Value(10, 30), Value(20, 40), HistoryStored.Empty, HistoryStored.Empty, Value(50, 60), HistoryStored.Empty, new() { State = HistoryBucketState.Unavailable, SampleState = SampleState.AccessDenied },
            Value(70, 80), Value(80, 90), Value(90, 95)];
        var join = new HistoryJoin();
        join.Run(grid, new HistoryStored(step, grid.First, buckets), [], [], [], 0);
        var points = HistoryPoints.From(join, step);
        var marked = new List<HistoryGapSegment>();
        HistoryGaps.Segments([new() { StartMs = grid.FromMs + 31_000, EndMs = grid.FromMs + 59_000, Reason = HistoryGapReason.Sleep }], grid, join.Filled.AsSpan(0, grid.Count), grid.ToMs, marked);
        var picture = new HistoryPicture(points, [.. marked], grid.FromMs, grid.ToMs, step);
        Require(points.Count == 7 && points.TimeAt(0) == grid.FromMs + step / 2 && points.ValueAt(0) == 10 && points.PeakAt(0) == 30 && points.BreakAt(2) && !points.BreakAt(1) && !points.BreakAt(4) && points.StateAt(3) == SampleState.AccessDenied
            && !points.Valid(3) && points.Valid(4) && points.Maximum() == 90, "The buckets were not turned into points, or a bucket without a value kept one.");
        Require(points.IndexAt(grid.FromMs + 1) == 0 && points.IndexAt(grid.FromMs + 2 * step - 1) == 1 && points.IndexAt(grid.FromMs + 2 * step + 1) == -1 && points.IndexAt(grid.FromMs + 5 * step - 1) == 2
            && points.IndexAt(grid.FromMs - step) == -1 && points.IndexAt(grid.ToMs + step) == -1 && HistoryPoints.Empty.IndexAt(5) == -1, "The cursor did not read the bucket it is in, or read one inside a gap.");
        string percent = HistoryReadout.Format(37.5, ChartUnit.Percent, 100);
        Require(percent == Display.Number(37.5, " %") && HistoryReadout.Format(50, ChartUnit.Percent, 100) == Display.Number(50, " %", 0) && HistoryReadout.Format(3 << 20, ChartUnit.Bytes, 3 << 20) == Display.Number(3, " MiB") && HistoryReadout.Format(8UL << 30, ChartUnit.Bytes, 8UL << 30) == Display.Number(8, " GiB")
            && HistoryReadout.Format(2_500_000, ChartUnit.BitsPerSecond, 100_000_000) == Display.Number(2.5, " Mbit/s"), "A value was not written in its unit.");
        string Moment(long time) => HistoryRange.Moment(time, now, true);
        string Stretch(double average, double peak) => Loc.F("Ve výběru Ø {0} · max {1}", Display.Number(average, " %", 0), Display.Number(peak, " %", 0));
        double first = points.ValueAt(0);
        double firstPeak = double.IsFinite(points.PeakAt(0)) ? Math.Max(first, points.PeakAt(0)) : first;
        Require(HistoryReadout.Stretch(picture, points.TimeAt(0), points.TimeAt(0), ChartUnit.Percent) == Stretch(first, firstPeak)
            && HistoryReadout.Stretch(picture, points.TimeAt(0) - 100 * step, points.TimeAt(0) - 50 * step, ChartUnit.Percent) == "" && HistoryReadout.Stretch(null, 0, 1, ChartUnit.Percent) == "",
            "The average and the peak of a stretch were not taken from its own points.");
        Require(HistoryReadout.Describe(picture, grid.FromMs + 1, now, ChartUnit.Percent) == Display.Number(10, " %", 0) + "  ·  " + Moment(points.TimeAt(0))
            && HistoryReadout.Describe(picture, null, now, ChartUnit.Percent) == Display.Number(90, " %", 0) + "  ·  " + Moment(points.TimeAt(6))
            && HistoryReadout.Describe(picture, grid.FromMs + 6 * step + 1, now, ChartUnit.Percent) == Loc.T("Nedostupné") + "  ·  " + Moment(points.TimeAt(3))
            && HistoryReadout.Describe(picture, grid.FromMs + 2 * step + 1, now, ChartUnit.Percent).StartsWith(HistoryGaps.Reason(HistoryGapReason.Sleep), StringComparison.Ordinal)
            && HistoryReadout.Describe(picture, grid.FromMs + 5 * step + 1, now, ChartUnit.Percent).StartsWith(Loc.T("Bez záznamu"), StringComparison.Ordinal)
            && HistoryReadout.Describe(null, 5, now, ChartUnit.Percent).Length == 0 && HistoryReadout.Describe(picture with { Points = HistoryPoints.Empty }, null, now, ChartUnit.Percent) == Loc.T("Bez záznamu"),
            "The read-out did not name the value under the pointer, the newest one, a value that is not available, or the reason that nothing was recorded.");
        var shape = HistoryShape.Build(points, grid.FromMs, grid.ToMs, 1000, 100, 100, false);
        var filled = HistoryShape.Build(points, grid.FromMs, grid.ToMs, 1000, 100, 100, true);
        Require(shape.Figures.Count == 3 && shape.Figures[0].Points.Length == 1 && shape.Figures[1].Points.Length == 1 && shape.Figures[2].Points.Length == 2 && shape.Figures.All(figure => figure.Start.Y is >= 0 and <= 100 && figure.Points.All(point => point.Y is >= 0 and <= 100))
            && shape.Figures[1].Start.X > shape.Figures[0].Points[^1].X + 100 && filled.Figures.Count == 3 && filled.Figures.All(figure => figure.Closed && figure.Start.Y == 100 && figure.Points[^1].Y == 100),
            "A gap was drawn as a zero or crossed by a line, a bucket alone was not drawn, or the area was not closed at the bottom.");
        Require(HistoryShape.Build(points, grid.FromMs, grid.ToMs, 0, 100, 100, false).Figures.Count == 0 && HistoryShape.Build(points, grid.FromMs, grid.ToMs, 1000, 100, double.NaN, false).Figures.Count == 0
            && HistoryShape.Build(points, grid.ToMs, grid.FromMs, 1000, 100, 100, false).Figures.Count == 0 && HistoryShape.Build(HistoryPoints.Empty, grid.FromMs, grid.ToMs, 1000, 100, 100, true).Figures.Count == 0
            && HistoryShape.Build(points, grid.FromMs + 4 * step, grid.FromMs + 6 * step, 1000, 100, 100, false).Figures.Count == 1, "A window that cannot be drawn, or a plot of no size, gave a shape.");

        // Without the store the graph is drawn from the samples memory holds, on the wall clock; a changed sample is drawn again.
        const long offsetNs = 123_000_000_000;
        static HistoryLive Samples(long nowMs, double value, long offsetNs, long revision)
        {
            var samples = new HistoryLive { OffsetNs = offsetNs, Revision = revision, Count = 10 };
            samples.Ensure(10);
            for (int i = 0; i < 10; ++i) { samples.Times[i] = (nowMs - (10 - i) * 1000) * 1_000_000 - offsetNs; samples.Values[i] = new Metric { Value = value, State = SampleState.Valid }; }
            return samples;
        }
        HistorySeriesKey liveKey = new(HistoryChannel.Primary, 0, 0, "check-live", "");
        var memoryOnly = new HistoryCurve(true);
        memoryOnly.Want(liveKey, HistoryGrid.For(600, 900, now));
        var drawn = memoryOnly.Picture(now - 600_000, now, now, Samples(now, 42, offsetNs, 1), true);
        Require(drawn is not null && drawn.Points.Count is >= 2 and <= 3 && drawn.Points.Valid(drawn.Points.Count - 1) && drawn.Points.ValueAt(drawn.Points.Count - 1) == 42 && drawn.Gaps.Length == 0
            && Math.Abs(drawn.Points.TimeAt(drawn.Points.Count - 1) - (now - 1000)) <= 5000 && drawn.StartMs == now - 600_000, "Memory alone was not drawn on the wall clock when the store cannot be read.");
        var changed = memoryOnly.Picture(now - 600_000, now, now, Samples(now, 43, offsetNs, 2), true);
        Require(changed is not null && !ReferenceEquals(changed.Points, drawn!.Points) && changed.Points.ValueAt(changed.Points.Count - 1) == 43 && ReferenceEquals(memoryOnly.Picture(now - 600_000, now, now, Samples(now, 43, offsetNs, 2), true)!.Points, changed.Points),
            "A changed sample was not drawn, or an unchanged one was joined again.");
        Require(new HistoryCurve(true).Picture(now - 600_000, now, now, Samples(now, 1, offsetNs, 1), true) is null && memoryOnly.Picture(now - 600_000, now, now, null, true)!.Points.Count == changed!.Points.Count,
            "A picture was drawn for no quantity, or the last picture was lost when memory had no samples.");

        // The sentences that stand in the place of the page.
        var open = new HistoryDiskState(HistoryDiskStage.Open, true, true, HistoryStoreErrorKind.None, 0, HistoryWriterState.Running, 0, 0, new() { Days = 2, Bytes = 5000, FirstMs = now, LastMs = now + 1 }, 0);
        Require(HistoryResourcesNotice.Of(open) is null && HistoryResourcesNotice.Of(HistoryDiskState.Absent) == HistoryDiskState.Absent.Text() && HistoryResourcesNotice.Of(HistoryDiskState.Absent with { Stage = HistoryDiskStage.Opening }) == Loc.T("Zjišťuji stav historie…")
            && HistoryResourcesNotice.Of(open with { Info = default }) == Loc.T("Nic není uloženo.") && HistoryResourcesNotice.Of(open with { Info = default, Enabled = false, Writer = HistoryWriterState.Off })!.StartsWith(Loc.T("Záznam je vypnutý."), StringComparison.Ordinal)
            && HistoryResourcesNotice.Of(open with { Enabled = false, Writer = HistoryWriterState.Off }) is null && HistoryResourcesNotice.Of(open with { Stage = HistoryDiskStage.Failed, Readable = false, Error = HistoryStoreErrorKind.Io, WindowsError = 5 })!.Contains('5')
            && HistoryResourcesNotice.Of(open with { Stage = HistoryDiskStage.Open, Enabled = false, Readable = false, Info = default }) is { Length: > 0 }, "The page did not say plainly that nothing is recorded, or hid a history that is there.");

        // What is kept in the session.
        Require(MainWindow.HistoryPageResourcesName == "resources" && MainWindow.HistoryPageAppsName == "apps" && MainWindow.HistoryPeriodName(3600) != MainWindow.HistoryPeriodName(10_800)
            && HistoryWindow.PeriodSeconds.Select(MainWindow.HistoryPeriodName).Distinct().Count() == HistoryWindow.PeriodSeconds.Length, "The pages or the periods of Historie lost their names.");

        CheckStore();
    }

    /// <summary>Records into a store of its own in a temporary folder and reads a quantity and the processes back through the curves and the reader of the page.</summary>
    private static void CheckStore()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        static T Wait<T>(Task<T> task) => task.Wait(10_000) ? task.Result : throw new TimeoutException("The history worker did not answer.");
        string root = Path.Combine(Path.GetTempPath(), "nks-history-page-" + Environment.ProcessId + "-" + Environment.TickCount64);
        HistoryDisk? disk = null;
        try {
            disk = new HistoryDisk(Path.Combine(root, "history"), HistorySettings.Default);
            SpinWait.SpinUntil(() => disk.State.Stage != HistoryDiskStage.Opening, 10_000);
            HistorySeriesKey key = new(HistoryChannel.Primary, 0, 0, "check-page", "");
            HistoryProcessIdentity busy = new(new BootIdentifier(0x1111, 0x2222), 5252, GenerationKind.CreationTime, 91), idle = new(new BootIdentifier(0x1111, 0x2222), 5253, GenerationKind.SequenceNumber, 92);
            var samples = new HistoryProcessSample[2];
            samples[0] = new() { Identity = busy, Name = "page-busy.exe", ValidMask = 0b111111 };
            samples[0].Values[HistoryDisk.Cpu] = 50; samples[0].Values[HistoryDisk.WorkingSet] = 3 << 20; samples[0].Values[HistoryDisk.PrivateBytes] = 2 << 20; samples[0].Values[HistoryDisk.Read] = 4096; samples[0].Values[HistoryDisk.Write] = 8192; samples[0].Values[HistoryDisk.Network] = 1000;
            samples[1] = new() { Identity = idle, Name = "page-idle.exe", ValidMask = 0b000011 };
            samples[1].Values[HistoryDisk.Cpu] = 1.5; samples[1].Values[HistoryDisk.WorkingSet] = 9 << 20;
            Wait(disk.Run(store => { store.SubmitSeries([new(key, "", new Metric { Value = 77, State = SampleState.Valid })]); return true; }));
            disk.Submit(samples);
            Require(Wait(disk.Run(store => store.Flush(10_000))), "The recording of the check was not written.");
            disk.Refresh();
            var info = Wait(disk.Run(store => store.GetInfo()));
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            // The graph: the picture of the window is drawn once the buckets are in, with the time before the recording as a gap.
            var curve = new HistoryCurve(true);
            var grid = HistoryGrid.For(3600, 900, now);
            curve.Want(key, grid);
            curve.Pump(disk, now);
            Require(curve.Picture(now - 3_600_000, now, now) is null && curve.Reading, "A picture was drawn before anything was read.");
            HistoryPicture? first = null;
            Require(SpinWait.SpinUntil(() => { curve.Pump(disk, now); return (first = curve.Picture(now - 3_600_000, now, now)) is not null; }, 10_000) && !curve.Failed, "The window was not read from the store.");
            Require(first!.Points.Count >= 1 && first.Points.Valid(first.Points.Count - 1) && first.Points.ValueAt(first.Points.Count - 1) == 77 && first.Points.PeakAt(first.Points.Count - 1) == 77
                && first.Gaps.Any(gap => gap.Reason == HistoryGapReason.NoHistory) && first.StartMs == now - 3_600_000 && first.StepMs == grid.StepMs, "The window did not show the recorded value, or the time before the recording was not a gap.");
            // The newest minutes are not on disk yet: samples of memory after the recorded frame join the points read from the store.
            long later = now + 30_000, offset = 123_000_000_000;
            var joined = new HistoryCurve(true);
            joined.Want(key, HistoryGrid.For(3600, 900, later));
            Require(SpinWait.SpinUntil(() => { joined.Pump(disk, now); return joined.Picture(later - 3_600_000, later, later, null) is not null; }, 10_000), "The window with a newer end was not read.");
            var recent = new HistoryLive { OffsetNs = offset, Revision = 1, Count = 1 };
            recent.Ensure(1); recent.Times[0] = (now + 20_000) * 1_000_000 - offset; recent.Values[0] = new Metric { Value = 5, State = SampleState.Valid };
            var both = joined.Picture(later - 3_600_000, later, later, recent)!;
            Require(both.Points.Count >= 2 && both.Points.Valid(both.Points.Count - 1) && both.Points.ValueAt(both.Points.Count - 1) == 5 && Math.Abs(both.Points.TimeAt(both.Points.Count - 1) - (now + 20_000)) <= 5000
                && Enumerable.Range(0, both.Points.Count).Any(index => both.Points.ValueAt(index) == 77) && both.Points.BreakAt(both.Points.Count - 1), "Memory was not joined with the points of the store, or the sample that memory holds past the store was not drawn.");
            // A grid that the buckets read so far do not cover keeps the picture that is drawn, with its own window, until the new one is in.
            var longer = HistoryGrid.For(86_400, 900, now);
            curve.Want(key, longer);
            Require(ReferenceEquals(curve.Picture(now - 86_400_000, now, now), first), "The picture of the window before was dropped before the next one could be drawn.");
            Require(SpinWait.SpinUntil(() => { curve.Pump(disk, now); return !ReferenceEquals(curve.Picture(now - 86_400_000, now, now), first); }, 10_000), "The longer window was not read.");
            var wider = curve.Picture(now - 86_400_000, now, now)!;
            Require(wider.StartMs == now - 86_400_000 && wider.StepMs == longer.StepMs && wider.Points.Count >= 1, "The longer window did not get its own picture.");
            // Another quantity drops the picture, as a quantity must not pass for another.
            curve.Want(new HistorySeriesKey(HistoryChannel.Primary, 0, 0, "check-absent", ""), longer);
            Require(curve.Picture(now - 86_400_000, now, now) is null, "The picture of one quantity stayed for another.");
            var strip = new HistoryCurve(false);
            strip.Want(key, longer);
            Require(SpinWait.SpinUntil(() => { strip.Pump(disk, now); return strip.Picture(now - 86_400_000, now, now) is not null; }, 10_000) && strip.Picture(now - 86_400_000, now, now)!.Gaps.Length == 0, "The strip read gaps, or was not drawn.");
            // The newest part of a window that reaches the present is read again, and a read that fails says so.
            var broken = new HistoryCurve(false);
            broken.Want(new HistorySeriesKey(HistoryChannel.Primary, 0, 0, new string('x', 40_000), ""), grid);
            Require(SpinWait.SpinUntil(() => { broken.Pump(disk, now); return broken.Failed; }, 10_000) && broken.Picture(now - 3_600_000, now, now) is null, "A read that failed was not reported.");
            curve.Want(key, grid); curve.Reset();
            Require(curve.Picture(now - 3_600_000, now, now) is null, "A picture stayed after the history was dropped.");

            // The processes: a moment, a stretch ranked by a quantity, and the newest request that wins.
            var reader = new HistoryProcessReader();
            var moment = new HistoryScope(HistoryScopeMode.Moment, info.LastMs, info.LastMs, true);
            reader.Want(moment, 60_000, HistoryProcessReader.RankCpu, false);
            Require(reader.Reading && reader.Answer is null, "A moment was answered before it was read.");
            Require(SpinWait.SpinUntil(() => { reader.Pump(disk, now); return reader.Answer is not null; }, 10_000) && reader.Answer is { Failed: false, Result.Processes.Length: 2 } && reader.Answer.Result!.Processes.Any(record => record.Name == "page-busy.exe")
                && !reader.Reading, "The processes of the recorded moment were not read.");
            var stretch = new HistoryScope(HistoryScopeMode.Stretch, info.FirstMs, info.LastMs, true);
            reader.Want(stretch, 60_000, HistoryProcessReader.RankMemory, false);
            reader.Pump(disk, now);
            reader.Want(new HistoryScope(HistoryScopeMode.Stretch, info.FirstMs - 120_000, info.FirstMs - 60_000, true), 60_000, HistoryProcessReader.RankCpu, false);
            reader.Want(stretch, 60_000, HistoryProcessReader.RankDisk, false);
            Require(SpinWait.SpinUntil(() => { reader.Pump(disk, now); return !reader.Reading; }, 10_000) && reader.Answer is { Scope.Mode: HistoryScopeMode.Stretch, Rank: HistoryProcessReader.RankDisk } && reader.Answer.Scope == stretch
                && reader.Answer.Result is { Processes.Length: 1 } && reader.Answer.Result.Processes[0].Name == "page-busy.exe", "The newest request did not win, or a stretch was not ranked by the quantity of the column.");
            reader.Want(new HistoryScope(HistoryScopeMode.Stretch, info.FirstMs - 120_000, info.FirstMs - 60_000, true), 60_000, HistoryProcessReader.RankCpu, false);
            Require(SpinWait.SpinUntil(() => { reader.Pump(disk, now); return !reader.Reading; }, 10_000) && reader.Answer is { Result: null, Failed: false } && reader.Answer.Gaps.Length > 0
                && HistoryProcessLines.Source(reader.Answer, false).Contains(HistoryGaps.Reason(reader.Answer.Gaps[^1].Reason), StringComparison.Ordinal), "A stretch without frames was not answered with the reason.");
            reader.Stop(); reader.Reset();
            Require(!reader.Reading && reader.Answer is null, "A reader that was stopped went on reading.");
            Require(disk.Close(10_000), "The store of the check did not close.");
            disk = null;
        } finally {
            disk?.Close(10_000);
            try { if (Directory.Exists(root)) Directory.Delete(root, true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
