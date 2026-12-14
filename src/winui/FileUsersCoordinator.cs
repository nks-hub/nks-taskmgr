using System.ComponentModel;
using System.Diagnostics;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>What changed since the last update: the users that are new or found by one more source, and the state of the search.</summary>
internal sealed record FileUsersUpdate(FileUser[] Changed, FileUsersOutcome Outcome);

/// <summary>
/// Finds the processes that use files or folders. The Restart Manager answers first and knows services and processes of
/// other users; the handle scan follows and adds the handles, folders and working directories. Both run in the details worker.
/// <paramref name="managerLimit"/> is the time the Restart Manager may take of the search; without one it is
/// <see cref="FileUsersBatches.PhaseLimit"/>.
/// </summary>
internal sealed class FileUsersCoordinator(ProcessDetailsClient client, TimeSpan? managerLimit = null)
{
    private static readonly TimeSpan PublishEvery = TimeSpan.FromMilliseconds(200);

    internal Task SearchAsync(BootIdentifier boot, IReadOnlyList<string> roots, Func<FileUsersUpdate, CancellationToken, Task> publish, CancellationToken cancellation)
    {
        if (roots.Count == 0) throw new ArgumentException(Loc.T("Seznam cest je prázdný nebo příliš dlouhý."), nameof(roots));
        return Task.Run(() => SearchCoreAsync(boot, roots, new(publish), cancellation), cancellation);
    }

    /// <summary>The state of one search; it lives on the task of that search only.</summary>
    private sealed class Search(Func<FileUsersUpdate, CancellationToken, Task> publish)
    {
        private readonly Dictionary<ProcessKey, FileUser> changed = [];
        internal FileUsersOutcome Outcome = new();
        internal FileUsersMerge Merge { get; } = new();
        internal bool Pending => changed.Count > 0;
        internal void Changed(FileUser user) => changed[user.Key] = user;

        internal async Task FlushAsync(CancellationToken deliver)
        {
            var update = new FileUsersUpdate([.. changed.Values], Outcome); changed.Clear();
            // Awaiting delivery keeps updates from queueing behind a busy window.
            await publish(update, deliver).ConfigureAwait(false);
        }
    }

    private async Task SearchCoreAsync(BootIdentifier boot, IReadOnlyList<string> roots, Search search, CancellationToken cancellation)
    {
        // The same upper bound as the object search: two minutes for everything, whatever the workers do.
        using var budget = new CancellationTokenSource(GlobalObjectSearchCoordinator.MaximumDuration);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, budget.Token);
        var token = linked.Token;
        try {
            var plan = FileUsersPlan.Build(roots, FileUsersPlan.Probe, FileUsersPlan.List, token);
            search.Outcome = search.Outcome with { Plan = plan };
            await search.FlushAsync(token).ConfigureAwait(false);
            if (!search.Outcome.NothingToSearch) {
                var paths = GlobalObjectSearchPaths.Capture(token);
                if (plan.Files.Length > 0) {
                    // The Restart Manager gets a part of the budget only; whatever it does, the handle scan below has the rest.
                    using var phase = new CancellationTokenSource(managerLimit ?? FileUsersBatches.PhaseLimit);
                    var (found, failed, _, limited) = await FileUsersBatches.RunPhaseAsync<RestartManagerProcess>(plan.Files, FileUsersBatches.Size, async (batch, limit) => {
                        try {
                            var answer = await client.ReadRestartManagerAsync(boot, batch, limit).ConfigureAwait(false);
                            return answer.State == ProcessDetailsState.Ok ? answer.RestartManager : null;
                        } catch (Exception error) when (error is TimeoutException or IOException or InvalidDataException or ArgumentException) { return null; }
                    }, phase.Token, token).ConfigureAwait(false);
                    foreach (var process in found) search.Changed(search.Merge.Add(process));
                    search.Outcome = search.Outcome with { ManagerFiles = plan.Files.Length - failed.Count, ManagerFailed = failed.Count,
                        ManagerProcesses = search.Merge.Users.Count, ManagerLimited = limited };
                    await search.FlushAsync(token).ConfigureAwait(false);
                }
                await ScanAsync(boot, plan, paths, search, token).ConfigureAwait(false);
            }
        } catch (OperationCanceledException) when (linked.IsCancellationRequested) {
            search.Outcome = search.Outcome with { Cancelled = cancellation.IsCancellationRequested, TimeLimit = !cancellation.IsCancellationRequested };
        } catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or ObjectDisposedException or Win32Exception or ArgumentException) {
            search.Outcome = search.Outcome with { Error = error.Message };
        }
        search.Outcome = search.Outcome with { Finished = true };
        await search.FlushAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the handle scan in one-shot workers. Each worker is watched by a <see cref="FileUsersWatch"/> of its own; the
    /// counters of a worker that was ended are kept, so the outcome adds up what all of them examined.
    /// </summary>
    private static async Task ScanAsync(BootIdentifier boot, FileUsersPlan plan, GlobalObjectSearchPaths paths, Search search, CancellationToken token)
    {
        var key = new ProcessKey(boot, 0, GenerationKind.SequenceNumber, 0);
        var resume = default(FileUsersPosition);
        // Totals of the workers that ended before the current one.
        int denied = 0, examined = 0, unread = 0, skipped = 0;
        // These live for one search. stallPid and stalls start again when a position stands still in another process;
        // lostAt holds the last position a worker was lost at until a position is given up or lost somewhere else.
        uint stallPid = 0; int stalls = 0, lostPreparing = 0;
        FileUsersPosition? lostAt = null;
        var published = Stopwatch.StartNew();
        using var session = new DetailsSession();
        for (ulong requestId = 1; ; ++requestId) {
            token.ThrowIfCancellationRequested();
            byte[] request = ProcessDetailsProtocol.FileUsersRequest(key, requestId, plan.Roots, 0, resume);
            var watch = default(FileUsersWatch);
            var verdict = FileUsersVerdict.Wait;
            FileUsersFrame? last = null;
            bool finished = false;
            Task<FileUsersFrame>? read = null;
            session.Begin(requestId);
            try {
                var output = await session.BeginFramesAsync(requestId, request, token).ConfigureAwait(false);
                read = DetailsSession.ReadFrameAsync(output, request);
                for (int silent = 0; verdict == FileUsersVerdict.Wait && !finished;) {
                    var tick = Task.Delay(FileUsersWatch.TickMs, token);
                    // A frame that is ready is taken before the tick is counted, so a reader that was held up reads first.
                    if (await Task.WhenAny(read, tick).ConfigureAwait(false) == read) {
                        var frame = await read.ConfigureAwait(false);
                        silent = 0; last = frame;
                        if (frame.State != ProcessDetailsState.Ok)
                            throw new IOException(Loc.F("pracovník ohlásil stav {0} (Windows {1})", frame.State, frame.Error));
                        watch = watch.Observe(frame.Position, frame.HelperMs);
                        foreach (var row in frame.Rows) search.Changed(search.Merge.Add(row with { Display = paths.DisplayName(FileUsersText.NetworkName(row.Path)) }));
                        search.Outcome = search.Outcome with {
                            ProcessesTotal = frame.ProcessesTotal, ProcessesDone = frame.ProcessesDone, ProcessesDenied = denied + frame.ProcessesDenied,
                            HandlesExamined = examined + frame.HandlesExamined, HandlesUnread = unread + frame.HandlesUnread,
                            TargetsMissing = frame.TargetsMissing, TargetsUnopened = frame.TargetsUnopened,
                            RowLimit = search.Outcome.RowLimit || (frame.Flags & FileUsersFrame.RowLimit) != 0,
                            CensusPartial = search.Outcome.CensusPartial || (frame.Flags & FileUsersFrame.CensusPartial) != 0
                        };
                        finished = frame.Last;
                        if (!finished) read = DetailsSession.ReadFrameAsync(output, request);
                    } else { await tick.ConfigureAwait(false); ++silent; }
                    if (finished) break;
                    verdict = FileUsersWatch.Decide(watch, silent, token.IsCancellationRequested);
                    if (verdict == FileUsersVerdict.Wait && (search.Pending || published.Elapsed >= PublishEvery)) {
                        await search.FlushAsync(token).ConfigureAwait(false); published.Restart();
                    }
                }
            } catch (Exception error) when (!token.IsCancellationRequested && last is not { State: not ProcessDetailsState.Ok }
                && error is IOException or InvalidDataException or Win32Exception or ObjectDisposedException) {
                // The worker ended or wrote something that is not a frame.
                verdict = FileUsersVerdict.Lost;
            } finally {
                session.Cancel(requestId); session.Complete(requestId);
                _ = read?.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            if (last is not null) { denied += last.ProcessesDenied; examined += last.HandlesExamined; unread += last.HandlesUnread; }
            if (finished) { search.Outcome = search.Outcome with { ScanFinished = true }; return; }
            if (verdict == FileUsersVerdict.Limit) token.ThrowIfCancellationRequested();
            var position = watch.Position;
            if (verdict == FileUsersVerdict.Lost) {
                if (!watch.Any || !position.Scanning) {
                    if (++lostPreparing >= 2) throw new IOException(Loc.T("pracovník neodpovídá"));
                    continue;
                }
                // The first loss at a position examines it once more; only a second one there gives it up.
                if (lostAt != position) { lostAt = position; resume = position.Again; continue; }
            }
            if (stallPid != position.Pid) { stallPid = position.Pid; stalls = 0; }
            var next = FileUsersWatch.Continue(position, ++stalls);
            // Giving up the rest of a process counts the handles the worker had not reached there.
            skipped += next != position.Behind && last is not null ? Math.Max(1, last.ProcessHandles - last.ProcessHandleIndex + 1) : 1;
            resume = next; lostAt = null;
            search.Outcome = search.Outcome with { HandlesSkipped = skipped };
        }
    }
}
