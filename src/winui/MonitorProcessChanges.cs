using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

public sealed partial class MonitorModel
{
    private ulong processRevision;
    private bool changesApiMissing;
    private readonly HashSet<ProcessKey> changeKeys = [];
    private readonly HashSet<uint> changeIndices = [];
    /// <summary>The frame's Details-tab counters, valid only while <see cref="ApplyFrame"/> applies that frame.</summary>
    private ProcessExtraData processExtra;
    /// <summary>True while the applied frame carries the snapshot entry of at least one process.</summary>
    private bool processExtensions;

    private static unsafe bool HasExtensions(ProcessExtraData data)
    {
        if (data.Extensions == null) return false;
        // Windows lists the entry for every process or for none, so the first one usually decides.
        for (uint i = 0; i < data.ProcessCount; ++i) if (data.Extensions[i].State == SampleState.Valid) return true;
        return false;
    }

    private void ApplyFrame(NativeFrame frame, FrameView view)
    {
        void ApplyChanges(ProcessChangesData? changes) {
            bool applied = false;
            if ((view.Flags & FrameFlags.ProcessData) != 0)
                frame.ReadProcessCreationTimes(creation => frame.ReadProcessExtra(extra => {
                    processExtra = extra; processExtensions = HasExtensions(extra);
                    try { Apply(view, creation, false, changes); } finally { processExtra = default; processExtensions = false; }
                    applied = true;
                }));
            if (!applied) Apply(view, default, false, changes);
        }
        if ((view.Flags & FrameFlags.ProcessData) != 0) processHistory.AddDropped(frame.ReadDroppedProcessSnapshots());
        if (!changesApiMissing && (view.Flags & FrameFlags.ProcessData) != 0) {
            try { if (frame.ReadProcessChanges(data => ApplyChanges(data))) return; }
            catch (EntryPointNotFoundException) { changesApiMissing = true; }
            catch (NativeMonitorException) { processRevision = 0; }
        }
        ApplyChanges(null);
    }

    private unsafe bool ApplyProcessChanges(FrameView view, ProcessCreationData creation, ProcessChangesData? optional, out bool orderChanged)
    {
        orderChanged = true;
        if (optional is not { } changes || (changes.Flags & 1) != 0 || changes.BaseRevision != processRevision
            || changes.ProcessCount != view.Processes.ProcessCount) return false;
        changeKeys.Clear(); changeIndices.Clear();
        for (uint i = 0; i < changes.ChangeCount; ++i) {
            var change = changes.Changes[i];
            var key = new ProcessKey(BootIdentity.Identifier, change.Pid, change.GenerationKind, change.Generation);
            if (!changeKeys.Add(key) || (change.Kind == ProcessChangeKind.Added ? processes.ContainsKey(key) : !processes.ContainsKey(key))) return false;
            if (change.Kind != ProcessChangeKind.Removed) {
                if (!changeIndices.Add(change.CurrentIndex) || change.CurrentIndex >= view.Processes.ProcessCount) return false;
                var row = view.Processes.Processes[change.CurrentIndex];
                if (row.Pid != key.Pid || row.GenerationKind != key.Kind || row.Generation != key.Generation) return false;
            }
        }
        orderChanged = false;
        for (uint i = 0; i < changes.ChangeCount; ++i) {
            var change = changes.Changes[i];
            var key = new ProcessKey(BootIdentity.Identifier, change.Pid, change.GenerationKind, change.Generation);
            if (change.Kind == ProcessChangeKind.Removed) {
                processes[key].SetStatus(true, false, ProcessVisualUpdates); processes.Remove(key); orderChanged = true;
            } else {
                orderChanged |= UpdateProcess(view.Processes.Processes[change.CurrentIndex], key, change.CurrentIndex, creation);
            }
        }
        return true;
    }

    private unsafe bool UpdateProcess(in ProcessInfo source, ProcessKey key, uint index, ProcessCreationData creation)
    {
        bool added = !processes.TryGetValue(key, out var row);
        if (added) processes.Add(key, row = new ProcessRow(key));
        ulong created = key.Kind == GenerationKind.CreationTime ? key.Generation : 0;
        if (index < creation.ProcessCount && creation.Processes != null) {
            var item = creation.Processes[index];
            created = item.Pid == key.Pid && item.Kind == key.Kind && item.Generation == key.Generation && item.State == SampleState.Valid ? item.Created100ns : 0;
        }
        var current = row!;
        bool known = index < processExtra.ProcessCount && processExtra.Processes != null;
        var extra = known ? processExtra.Processes[index] : default;
        known &= extra.Pid == key.Pid && extra.Kind == key.Kind && extra.Generation == key.Generation;
        // The snapshot entries are parallel to the Details counters, which name the process they belong to.
        var extension = known && processExtra.Extensions != null ? processExtra.Extensions[index] : ProcessExtensionInfo.Missing;
        var shown = source;
        (shown.ReadIoBytesPerSecond, shown.WriteIoBytesPerSecond) = ProcessNetwork.ShownIo(source, extension);
        bool active = Active(current);
        bool order = added || current.ParentPid != source.ParentPid || current.Created100ns != created
            // The sort column belongs to a table that Applications mode does not show, so live values must not rebuild it.
            || Mode != ProcessMode.Applications && (sortColumn switch {
            1 => false, 2 => !current.Cpu.Value.Equals(source.CpuPercent.Value), 3 => current.WorkingBytes != source.WorkingSetBytes,
            4 => current.PrivateBytes != source.PrivateBytes, 5 => !current.ReadIo.Value.Equals(shown.ReadIoBytesPerSecond.Value),
            6 => !current.WriteIo.Value.Equals(shown.WriteIoBytesPerSecond.Value),
            8 => current.Threads != source.Threads, 9 => current.Handles != source.Handles, _ => false
        });
        string oldName = current.Name;
        bool extraSort = Mode != ProcessMode.Applications && sortColumn is >= ProcessColumns.FirstExtra and < ProcessColumns.FirstQueried or ProcessColumns.ContextSwitches or ProcessColumns.IoPriority or ProcessColumns.MemoryPriority;
        double sortBefore = extraSort ? current.ExtraSortValue(sortColumn) : 0;
        // The entry is stored first, so every notification below already reads it.
        bool switched = current.SetExtension(extension);
        current.Update(shown, ProcessVisualUpdates); current.SetCreatedTime(created);
        bool extraChanged = current.SetExtra(extra, known, source.Kernel100ns + source.User100ns, ProcessVisualUpdates);
        if (switched && !extraChanged && ProcessVisualUpdates) current.NotifyExtraColumns();
        if ((switched || extraChanged || sortColumn is ProcessColumns.IoPriority or ProcessColumns.MemoryPriority) && extraSort) order |= current.ExtraSortValue(sortColumn) != sortBefore;
        return order || !StringComparer.OrdinalIgnoreCase.Equals(oldName, current.Name) || Mode == ProcessMode.Active && active != Active(current);
    }
    private static bool Active(ProcessRow row) => row.Cpu.State == SampleState.Valid && row.Cpu.Value > 0
        || row.ReadIo.State == SampleState.Valid && row.ReadIo.Value > 0 || row.WriteIo.State == SampleState.Valid && row.WriteIo.Value > 0;
}
