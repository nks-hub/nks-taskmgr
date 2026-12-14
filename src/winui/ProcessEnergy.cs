using System.ComponentModel;

namespace NksTaskMgr.WinUI;

/// <summary>
/// Energy level of a process like Task Manager's "Power usage" columns. Windows does not publish that formula, so this is an
/// estimate from the values the process rows already hold: busy logical processors, I/O throughput and GPU use. The kernel's
/// ProcessEnergyValues were not used: their cycle counters equal the CPU time the rows have, they carry no GPU use, and a
/// standard user cannot read them for protected processes.
/// </summary>
internal static class ProcessEnergy
{
    /// <summary>Scores below zero are states: no level because an input is missing, and a trend whose history is still too short.</summary>
    internal const double Unknown = -2, Pending = -1;
    // One I/O unit is 200 MiB/s and a device counts for at most half a processor; a fully used GPU engine counts for two.
    private const double IoBytesPerUnit = 200d * 1048576, IoLimit = 0.5, GpuWeight = 2;

    /// <summary>Busy logical processors, plus I/O throughput and GPU use converted to the same unit.</summary>
    internal static double Score(double cpuPercent, uint processors, double ioBytesPerSecond, double gpuPercent)
        => cpuPercent / 100 * Math.Max(1u, processors) + Math.Min(ioBytesPerSecond / IoBytesPerUnit, IoLimit) + gpuPercent / 100 * GpuWeight;

    /// <summary>Level 0 (very low) to 4 (very high) of a score; a state below zero is returned as it is.</summary>
    internal static int Level(double score) => score < 0 ? (int)score : score < 0.05 ? 0 : score < 0.2 ? 1 : score < 0.5 ? 2 : score < 1 ? 3 : 4;

    internal static string LevelText(int level) => level switch {
        < -1 => "—", -1 => "", 0 => Loc.T("Velmi nízká"), 1 => Loc.T("Nízká"), 2 => Loc.T("Střední"), 3 => Loc.T("Vysoká"), _ => Loc.T("Velmi vysoká")
    };

    /// <summary>Heading help of the columns from <see cref="ProcessColumns.FirstMeasured"/> on.</summary>
    internal static string Help(int column) => column switch {
        32 => Loc.T("Adaptér a druh nejvytíženějšího enginu GPU procesu, jako ve Správci úloh Windows; číslo GPU je stejné jako ve Výkonu. Prázdné, když proces GPU právě nepoužívá."),
        33 => Loc.T("Paměť grafické karty vyhrazená procesu, sečtená přes všechny adaptéry."),
        34 => Loc.T("Systémová paměť RAM, kterou proces používá pro grafiku, sečtená přes všechny adaptéry."),
        35 => Loc.T("Odhad, ne měření: vzorec Správce úloh Windows není zveřejněný. Skóre = vytížené logické procesory + I/O procesu (100 MiB/s = 0,5, víc se nepočítá) + využití GPU (100 % = 2). Pod 0,05 velmi nízká, pod 0,2 nízká, pod 0,5 střední, pod 1 vysoká, jinak velmi vysoká. Pomlčka: některý vstup chybí."),
        ProcessColumns.ContextSwitches => Loc.T("Kolikrát za sekundu Windows přidělil procesor některému vláknu procesu. Zdroj: seznam procesů Windows; starší Windows než 11 24H2 hodnotu neuvádějí a buňka ukazuje „—“."),
        _ => Loc.T("Průměr skóre spotřeby energie za poslední dvě minuty, se stejnými úrovněmi. Vyplní se po půl minutě; historie se sbírá, jen když je sloupec zobrazený.")
    };

    /// <summary>Two minutes of scores of one process in 5 s slots; a slot older than the window empties as time advances.</summary>
    internal sealed class Trend
    {
        internal const int Slots = 24, MinimumSlots = 6;
        internal const long SlotNs = 5_000_000_000;
        private readonly float[] sums = new float[Slots];
        private readonly ushort[] counts = new ushort[Slots];
        private long newest = long.MinValue;

        private int Advance(long timeNs)
        {
            long slot = timeNs / SlotNs;
            if (newest == long.MinValue || slot - newest >= Slots) { Array.Clear(sums); Array.Clear(counts); }
            else for (long next = newest + 1; next <= slot; ++next) { sums[next % Slots] = 0; counts[next % Slots] = 0; }
            if (slot > newest) newest = slot;
            return (int)(newest % Slots);
        }

        internal void Add(long timeNs, double score)
        {
            int slot = Advance(timeNs);
            if (counts[slot] == ushort.MaxValue) return;
            sums[slot] += (float)score; ++counts[slot];
        }

        /// <summary>Mean score of the samples in the window that ends at <paramref name="timeNs"/>; null until six slots (half a minute) hold samples.</summary>
        internal double? Average(long timeNs)
        {
            Advance(timeNs);
            double sum = 0; int samples = 0, filled = 0;
            for (int i = 0; i < Slots; ++i) {
                if (counts[i] == 0) continue;
                sum += sums[i]; samples += counts[i]; ++filled;
            }
            return filled >= MinimumSlots ? sum / samples : null;
        }
    }

    internal static void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        Require(Score(0, 8, 0, 0) == 0 && Score(12.5, 8, 0, 0) == 1 && Score(50, 1, 0, 0) == 0.5 && Score(100, 0, 0, 0) == 1
            && Score(0, 8, 100d * 1048576, 0) == 0.5 && Score(0, 8, 1e12, 0) == 0.5 && Score(0, 8, 0, 50) == 1 && Score(6.25, 16, 50d * 1048576, 12.5) == 1.5,
            "The energy score did not add up busy processors, capped I/O and GPU use.");
        Require(Level(0) == 0 && Level(0.0499) == 0 && Level(0.05) == 1 && Level(0.1999) == 1 && Level(0.2) == 2 && Level(0.4999) == 2
            && Level(0.5) == 3 && Level(0.9999) == 3 && Level(1) == 4 && Level(64) == 4 && Level(Unknown) == -2 && Level(Pending) == -1,
            "The energy level thresholds moved.");
        Require(Enumerable.Range(0, 5).Select(LevelText).Distinct().Count() == 5 && LevelText(0) == Loc.T("Velmi nízká") && LevelText(4) == Loc.T("Velmi vysoká")
            && LevelText(Level(Unknown)) == "—" && LevelText(Level(Pending)) == "", "The energy levels were not named.");
        const long second = 1_000_000_000;
        var trend = new Trend();
        Require(trend.Average(0) is null, "An empty energy trend had a value.");
        for (int i = 0; i < 25; ++i) trend.Add(i * second, 1);
        Require(trend.Average(24 * second) is null, "An energy trend appeared before half a minute of history.");
        for (int i = 25; i < 60; ++i) trend.Add(i * second, 1);
        Require(trend.Average(59 * second) == 1, "An energy trend did not appear after half a minute of history.");
        for (int i = 60; i < 120; ++i) trend.Add(i * second, 0);
        Require(trend.Average(119 * second) == 0.5, "The energy trend is not the mean of two minutes.");
        for (int i = 120; i < 180; ++i) trend.Add(i * second, 0);
        Require(trend.Average(179 * second) == 0, "Samples older than two minutes stayed in the energy trend.");
        // A pause shorter than the window keeps the samples that are still inside it; a longer one empties the ring.
        trend.Add(180 * second, 3);
        Require(trend.Average(260 * second) is { } kept && Math.Abs(kept - 3d / 36) < 1e-9 && trend.Average(1000 * second) is null,
            "An energy trend did not keep exactly the samples inside its window across a gap.");
        trend.Add(1000 * second, 2);
        Require(trend.Average(1000 * second) is null, "An energy trend restarted with old samples.");
        for (int i = 1001; i < 1030; ++i) trend.Add(i * second, 2);
        Require(trend.Average(1029 * second) == 2, "An energy trend did not restart after a gap.");
    }
}

public sealed partial class ProcessRow
{
    private ProcessEnergy.Trend? energyTrend;
    /// <summary>Energy score now and its mean over the trend window, or a state of <see cref="ProcessEnergy"/> below zero.</summary>
    internal double EnergyScore { get; private set; } = ProcessEnergy.Unknown;
    internal double EnergyTrendScore { get; private set; } = ProcessEnergy.Unknown;

    /// <summary>Records the score at <paramref name="timeNs"/>, or <see cref="ProcessEnergy.Unknown"/> when an input is missing; true when a value changed.</summary>
    internal bool SetEnergy(double score, long timeNs, bool notify)
    {
        if (score >= 0) (energyTrend ??= new()).Add(timeNs, score);
        double trend = energyTrend?.Average(timeNs) ?? (score < 0 ? ProcessEnergy.Unknown : ProcessEnergy.Pending);
        if (score == EnergyScore && trend == EnergyTrendScore) return false;
        // The score moves with every sample while the level, which is all the cells show, rarely does.
        bool text = ProcessEnergy.Level(score) != ProcessEnergy.Level(EnergyScore) || ProcessEnergy.Level(trend) != ProcessEnergy.Level(EnergyTrendScore);
        EnergyScore = score; EnergyTrendScore = trend;
        if (notify && text) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(ExtraColumnsProperty));
        return true;
    }

    /// <summary>Drops the trend history, for when the energy columns are hidden.</summary>
    internal void ClearEnergy(bool notify) { energyTrend = null; SetEnergy(ProcessEnergy.Unknown, 0, notify); }

    /// <summary>Cell text of a column from <see cref="ProcessColumns.FirstMeasured"/> on: a dash when not measured.</summary>
    internal string MeasuredText(int id) => id switch {
        32 => GpuEngine ?? "—",
        33 => GpuDedicated < 0 ? "—" : Display.Number(GpuDedicated / 1048576, " MiB"),
        34 => GpuShared < 0 ? "—" : Display.Number(GpuShared / 1048576, " MiB"),
        35 => ProcessEnergy.LevelText(ProcessEnergy.Level(EnergyScore)),
        ProcessColumns.ContextSwitches => Stale ? Loc.T("Zastaralé") : ContextSwitchRate is { } rate ? rate.ToString("N0", Loc.Culture) : "—",
        _ => ProcessEnergy.LevelText(ProcessEnergy.Level(EnergyTrendScore))
    };

    internal double MeasuredSortValue(int id) => id switch {
        33 => GpuDedicated, 34 => GpuShared, 35 => EnergyScore, 36 => EnergyTrendScore, ProcessColumns.ContextSwitches => ContextSwitchRate ?? -1, _ => 0
    };

    /// <summary>Context switches per second between the last two snapshots; null without the snapshot entry, on the first sample and after a counter that went backwards.</summary>
    internal double? ContextSwitchRate => Extension.State == NksTaskMgr.Native.SampleState.Valid
        && Extension.ContextSwitchesPerSecond.State == NksTaskMgr.Native.SampleState.Valid ? Extension.ContextSwitchesPerSecond.Value : null;
}
