using System.ComponentModel;
using Microsoft.UI.Xaml.Media;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed partial class ResourceRow : INotifyPropertyChanged
{
    private const double PreviewWidth = 62, PreviewHeight = 36;
    public IReadOnlyDictionary<string, string> HardwareFacts { get; internal set; } = new Dictionary<string, string>();
    public ResourceRow(string id, ResourceKind kind)
    {
        Id = id; Kind = kind; Gpu = kind == ResourceKind.Gpu ? new GpuModel() : null; Battery = kind == ResourceKind.Battery ? new BatteryModel() : null;
    }
    public string Id { get; }
    public ResourceKind Kind { get; }
    public double PreviewRowHeight => Kind == ResourceKind.Network ? 60 : 50;
    public bool IsVirtualNetwork => Kind == ResourceKind.Network && HardwareFacts.TryGetValue("Druh rozhraní", out var type)
        && type is "Virtuální" or "Pomocné / virtuální";
    public bool IsNetworkConnected => Kind == ResourceKind.Network && (HardwareFacts.TryGetValue("Stav rozhraní Windows", out var state)
        ? state == "1" : IsNativeStatus(Status, "Připojeno"));
    public GpuModel? Gpu { get; }
    public BatteryModel? Battery { get; }
    public string Title { get; private set; } = string.Empty;
    public string Description { get; private set; } = string.Empty;
    public string Status { get; private set; } = string.Empty;
    public Metric Primary { get; private set; }
    public Metric Secondary { get; private set; }
    public Metric Tertiary { get; private set; }
    public double Capacity { get; private set; }
    public bool Stale { get; private set; }
    private SolidColorBrush? color;
    public SolidColorBrush Color => color ??= Display.Brush(Display.ResourceColor(Kind));
    public HistorySeries History { get; private set; } = new();
    public HistorySeries Upload { get; private set; } = new();
    internal void AttachHistory(HistorySeries series, bool upload) { if (upload) Upload = series; else History = series; }
    public GraphShape? Preview { get; private set; }
    public GraphShape? PreviewFill { get; private set; }
    public GraphShape? UploadPreview { get; private set; }
    private readonly record struct PreviewState(HistorySeries History, HistorySeries? Upload, long Last, long UploadLast, double Maximum);
    private PreviewState? previewState;
    private readonly record struct PublishedState(string Title, string Description, string Status,
        (double, SampleState, MetricSource) Primary, (double, SampleState, MetricSource) Secondary,
        (double, SampleState, MetricSource) Tertiary, double Capacity, bool Stale, bool VirtualNetwork, bool NetworkConnected,
        IReadOnlyDictionary<string, string> Facts, (double, SampleState, MetricSource) Temperature, string Extra);
    private PublishedState? publishedState;
    private static (double, SampleState, MetricSource) MetricState(Metric value) => (value.Value, value.State, value.Source);
    public string Value => Stale ? Loc.T("Zastaralá data") : Kind == ResourceKind.Network && Primary.State == SampleState.Valid
        ? "↓ " + Display.Metric(Primary, "", Display.ResourceNetworkUnit("").Divisor) + "  ↑ " + Display.Metric(Secondary, Display.ResourceNetworkUnit(" Mbit/s").Unit, Display.ResourceNetworkUnit("").Divisor)
        : Kind == ResourceKind.Network && IsNativeStatus(Status, "Odpojeno") ? Status
        : Display.Metric(Primary, Kind == ResourceKind.Memory ? Display.GigaUnit : " %", Kind == ResourceKind.Memory ? Display.Giga : 1);
    /// <summary>Tile line: the value with the speed, used share, transfer rate or temperature Task Manager shows beside it.</summary>
    public string Summary => Stale || Primary.State != SampleState.Valid ? Value : Kind switch {
        ResourceKind.Cpu when HardwareFacts.TryGetValue("Rychlost", out var speed) => Value + " · " + Display.Frequency(speed),
        ResourceKind.Memory when Capacity > 0 => Display.Number(Primary.Value / Display.Giga, "") + "/" + Display.Number(Capacity / Display.Giga, Display.GigaUnit)
            + " · " + Display.Number(Primary.Value / Capacity * 100, " %"),
        ResourceKind.Disk when Secondary.State == SampleState.Valid && Tertiary.State == SampleState.Valid
            => Value + " · " + Display.MegabytesPerSecond(Secondary.Value + Tertiary.Value),
        ResourceKind.Gpu when Gpu is { Temperature.State: SampleState.Valid } => Value + " · " + Display.Metric(Gpu.Temperature, " °C"),
        ResourceKind.Battery when Battery is { } battery => Value + " · " + battery.StateText,
        _ => Value
    };
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool SetStale(bool value, bool notify = true)
    {
        if (Stale == value) return false;
        Stale = value;
        if (notify) {
            // This event leaves other unpublished fields pending for RefreshPreview.
            if (publishedState is { } previous) publishedState = previous with { Stale = value };
            // The tile binds Summary, which includes Value.
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Summary)));
        }
        return true;
    }

    public void Update(string title, string description, string status, Metric primary, Metric secondary, Metric tertiary, double capacity, long time, bool notify = true, bool recordHistory = true)
    {
        Title = title; Description = description; Status = status;
        Primary = primary; Secondary = secondary; Tertiary = tertiary; Capacity = capacity;
        if (recordHistory) {
            History.Append(time, primary);
            if (Kind is ResourceKind.Network or ResourceKind.Battery) Upload.Append(time, secondary);
            RecordDiskHistory(time, secondary, tertiary);
        }
        if (notify) RefreshPreview();
    }

    internal void Update(in ResourceInfo source, long time, bool notify, bool recordHistory)
    {
        // Native titles and states are Czech: keep the native text to skip allocations and translate only when it changes.
        string title = RetainText(source.Title, nativeTitle), status = RetainText(source.Status, nativeStatus);
        if (!ReferenceEquals(title, nativeTitle)) { nativeTitle = title; translatedTitle = Kind == ResourceKind.Battery ? BatteryModel.Title(title) : Loc.Native(title); }
        if (!ReferenceEquals(status, nativeStatus)) { nativeStatus = status; translatedStatus = Loc.Native(status); }
        Update(translatedTitle, RetainText(source.Description, Description), translatedStatus,
            source.Primary, source.Secondary, source.Tertiary, source.Capacity, time, notify, recordHistory);
    }

    /// <summary>Compares a displayed state with a fixed Czech native state in any UI language.</summary>
    internal static bool IsNativeStatus(string status, string czech) => status == czech || status == Loc.Native(czech);

    private string nativeTitle = string.Empty, translatedTitle = string.Empty, nativeStatus = string.Empty, translatedStatus = string.Empty;

    private static unsafe string RetainText(String16 source, string current)
    {
        var value = source.Length == 0 ? ReadOnlySpan<char>.Empty : new ReadOnlySpan<char>(source.Data, checked((int)source.Length));
        return value.SequenceEqual(current) ? current : value.ToString();
    }

    public void RefreshPreview()
    {
        long time = History.LastTime;
        double maximum = Maximum(time, 60);
        var state = new PreviewState(History, Kind == ResourceKind.Network ? Upload : null, time,
            Kind == ResourceKind.Network ? Upload.LastTime : 0, maximum);
        bool previewChanged = previewState != state;
        if (previewChanged) {
            Preview = History.BuildShape(PreviewWidth, PreviewHeight, time, 60, maximum);
            PreviewFill = History.BuildShape(PreviewWidth, PreviewHeight, time, 60, maximum, true);
            if (Kind == ResourceKind.Network) UploadPreview = Upload.BuildShape(PreviewWidth, PreviewHeight, time, 60, maximum);
            previewState = state;
        }
        var published = new PublishedState(Title, Description, Status, MetricState(Primary), MetricState(Secondary),
            MetricState(Tertiary), Capacity, Stale, IsVirtualNetwork, IsNetworkConnected, HardwareFacts, MetricState(Gpu?.Temperature ?? default), Battery?.StateText ?? "");
        if (!previewChanged && publishedState == published) return;
        publishedState = published;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    public double Maximum(long now, int seconds)
    {
        if (Kind == ResourceKind.Memory) return Math.Max(1, Capacity);
        if (Kind != ResourceKind.Network) return 100;
        long start = now - seconds * 1_000_000_000L;
        return Math.Max(History.Maximum(start, 1_000_000), Upload.Maximum(start, 1_000_000));
    }
}
