using System.Collections.ObjectModel;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed class ServiceModel : IDisposable
{
    private readonly NativeServices monitor = NativeServices.Open();
    private readonly Dictionary<string, ServiceRow> rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, List<ServiceRow>> reportedHosts = [];
    private readonly Dictionary<uint, string> hostedNames = [];
    private string selected = "", nativeSelected = "";
    private bool active, paused;
    private int sortColumn;
    private bool descending;
    public ObservableCollection<ServiceRow> Visible { get; } = [];
    public IReadOnlyCollection<ServiceRow> All => rows.Values;
    public string Query { get; private set; } = "";
    public ServiceFilter Filter { get; private set; }
    public bool SharedHostsOnly { get; private set; }
    public int SharedHostCount => reportedHosts.Values.Count(group => group.Count > 1);
    public ServiceRow? Selected => rows.TryGetValue(selected, out var row) && Matches(row) ? row : null;
    public ServiceDetailData? Detail { get; private set; }
    public string Error { get; private set; } = "";
    public string DetailError { get; private set; } = "";
    public long Time { get; private set; }
    public bool Stale => !paused && Time > 0 && NativeMonitor.MonotonicNowNs - Time > 3_000_000_000;
    public bool Paused => paused;

    public void SetActivity(bool visible, bool pause)
    {
        if (pause != paused) { monitor.SetPaused(pause); paused = pause; }
        if (visible != active) { monitor.SetActive(visible); active = visible; }
    }
    public void SetQuery(string value) { Query = value; Rebuild(); }
    public void SetFilter(ServiceFilter value) { Filter = value; Rebuild(); }
    public void SetSharedHostsOnly(bool value) { SharedHostsOnly = value; Rebuild(); }
    public void Sort(int column) { descending = sortColumn == column ? !descending : column == 3; sortColumn = column; Rebuild(); }
    public int SortColumn => sortColumn;
    public bool SortDescending => descending;
    /// <summary>Applies a saved filter and sort; values outside the five columns and four filters are ignored.</summary>
    public void Restore(int filter, int column, bool reverse)
    {
        if (filter is < 0 or > 3 || column is < 0 or > 4) return;
        Filter = (ServiceFilter)filter; sortColumn = column; descending = reverse; Rebuild();
    }
    public void Select(string name) { if (rows.ContainsKey(name)) { selected = name; SyncSelection(); } }
    public ServiceRow? Find(string name) => rows.GetValueOrDefault(name);
    /// <summary>Takes over the pin and note the user set for a service; the list is ordered and filtered again when they changed.</summary>
    public void Annotate(string name) { if (rows.TryGetValue(name, out var row) && row.SetNote(RowNotes.Get(RowNotes.ServiceKey(row.Name)))) Rebuild(); }
    public IReadOnlyList<ServiceRow> ReportedHostServices(ServiceRow row) => row.Pid != 0 && reportedHosts.TryGetValue(row.Pid, out var group) ? group : [];
    /// <summary>
    /// Names of the services the service manager reports for a process, in alphabetical order and joined by ", "; empty when it
    /// hosts none. The same text object is returned until the hosts change.
    /// </summary>
    public string HostedServiceNames(uint pid)
    {
        if (pid == 0 || !reportedHosts.TryGetValue(pid, out var group)) return "";
        if (hostedNames.TryGetValue(pid, out var names)) return names;
        return hostedNames[pid] = string.Join(", ", group.Select(row => row.Name).Order(StringComparer.OrdinalIgnoreCase));
    }
    public bool Tick()
    {
        if (!active || paused) return false;
        using var frame = monitor.Read();
        if (frame is null) return false;
        frame.Read(view => Apply(view, frame)); return true;
    }
    private unsafe void Apply(ServiceFrameView view, NativeServiceFrame frame)
    {
        if (view.AbiVersion != 1) throw new NativeMonitorException(NativeResult.AbiMismatch);
        if ((view.Flags & ServiceFrameFlags.ErrorChanged) != 0) Error = view.Error.Copy();
        if ((view.Flags & ServiceFrameFlags.DetailErrorChanged) != 0) DetailError = view.DetailError.Copy();
        if ((view.Flags & ServiceFrameFlags.Data) != 0) {
            if (view.Data.ServiceCount > 16_384) throw new NativeMonitorException(NativeResult.AbiMismatch);
            Time = view.Data.MeasuredAtNs;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool changed = false;
            for (uint i = 0; i < view.Data.ServiceCount; ++i) {
                var value = view.Data.Services[i]; string name = value.Name.Copy(); seen.Add(name);
                if (!rows.TryGetValue(name, out var row)) {
                    rows.Add(name, row = new ServiceRow(name)); row.SetNote(RowNotes.Get(RowNotes.ServiceKey(name))); changed = true;
                }
                changed |= row.Update(value);
            }
            foreach (string name in rows.Keys.Where(name => !seen.Contains(name)).ToArray()) { rows.Remove(name); changed = true; }
            if (changed) { UpdateReportedHosts(); Rebuild(); }
        }
        if ((view.Flags & ServiceFrameFlags.Detail) != 0 && Selected is { } selectedRow && ServiceConfiguration.Same(selectedRow.Name, view.Detail.Name))
            Detail = ServiceDetailData.Copy(view.Detail) with {
                HostCreationIdentity = frame.ReadHostIdentity(GenerationKind.CreationTime),
                HostSequenceIdentity = frame.ReadHostIdentity(GenerationKind.SequenceNumber)
            };
    }
    private void SyncSelection()
    {
        string name = Selected?.Name ?? "";
        if (StringComparer.OrdinalIgnoreCase.Equals(name, nativeSelected)) return;
        nativeSelected = name; Detail = null; DetailError = ""; monitor.Select(name);
    }
    private void Rebuild()
    {
        var visible = rows.Values.Where(Matches).ToList();
        visible.Sort((a, b) => {
            if (RowNotes.PinnedFirst(a.Pinned, b.Pinned) is not 0 and var pinned) return pinned;
            int value = sortColumn switch { 1 => a.State.CompareTo(b.State), 2 => StringComparer.OrdinalIgnoreCase.Compare(a.Startup, b.Startup),
                3 => a.Pid.CompareTo(b.Pid), 4 => StringComparer.OrdinalIgnoreCase.Compare(a.Account, b.Account), _ => StringComparer.OrdinalIgnoreCase.Compare(a.Title, b.Title) };
            if (value == 0) value = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            return descending ? -value : value;
        });
        var wanted = visible.ToHashSet();
        for (int i = Visible.Count - 1; i >= 0; --i) if (!wanted.Contains(Visible[i])) Visible.RemoveAt(i);
        for (int i = 0; i < visible.Count; ++i) {
            if (i < Visible.Count && ReferenceEquals(Visible[i], visible[i])) continue;
            int found = Visible.IndexOf(visible[i]);
            if (found >= 0) Visible.Move(found, i); else Visible.Insert(i, visible[i]);
        }
        SyncSelection();
    }
    private bool Matches(ServiceRow row) => row.Matches(Filter, Query) && (!SharedHostsOnly || row.ReportedHostCount > 1);
    private void UpdateReportedHosts()
    {
        reportedHosts.Clear(); hostedNames.Clear();
        foreach (var row in rows.Values) {
            if (row.Pid == 0) continue;
            if (!reportedHosts.TryGetValue(row.Pid, out var group)) reportedHosts.Add(row.Pid, group = []);
            group.Add(row);
        }
        foreach (var row in rows.Values) row.SetReportedHostCount(row.Pid != 0 ? reportedHosts[row.Pid].Count : 0);
    }
    /// <summary>The process of the selected service, proved by the creation time that both the service manager and the process list give; null when that cannot be read.</summary>
    public ProcessRow? Host(MonitorModel processes) => Detail is { HostError: 0, HostCreated: not 0 } detail && Reported(processes)
        ? processes.Processes.FirstOrDefault(candidate => detail.MatchesHost(Selected!, candidate) && processes.IsCurrent(candidate)) : null;

    /// <summary>
    /// The process to go to from the selected service: the proved one, or the one that runs under the PID the service manager reports.
    /// A standard user may not read a process of the system, so there is nothing better to lead them to it; actions need the proved one.
    /// </summary>
    public ProcessRow? HostToShow(MonitorModel processes) => Host(processes)
        ?? (Reported(processes) ? processes.Processes.FirstOrDefault(candidate => candidate.Key.Pid == Selected!.Pid && processes.IsCurrent(candidate)) : null);

    private bool Reported(MonitorModel processes)
    {
        var row = Selected; var detail = Detail; long now = NativeMonitor.MonotonicNowNs;
        return !(paused || Stale || Error.Length > 0 || DetailError.Length > 0 || row is null || detail is null || !StringComparer.OrdinalIgnoreCase.Equals(row.Name, detail.Name)
            || row.State != 4 || detail.State != 4 || row.Pid == 0 || row.Pid != detail.Pid || detail.StatusError != 0
            || now - detail.Time > 3_000_000_000 || now - processes.ProcessTime > 3_000_000_000);
    }
    public void Dispose() => monitor.Dispose();
}
