using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

[Flags]
internal enum FileUserSource { None = 0, RestartManager = 1, Handle = 2 }

/// <summary>A process the Restart Manager reports for the searched files; a key of the Missing kind could not be tied to a running process.</summary>
internal sealed record RestartManagerProcess(ProcessKey Key, ulong Started100ns, uint ApplicationType, uint Status, uint Session,
    bool Restartable, string Name, string Application, string Service);

/// <summary>An open handle that refers to a searched file or folder. Path is the device path, Display its drive-letter form.</summary>
internal sealed record FileUserHandle(ProcessKey Key, string Name, ulong Handle, uint GrantedAccess, uint TypeIndex, uint Match,
    int Target, string Path, ProcessHandleFingerprint Fingerprint)
{
    internal const uint MatchPath = 1, MatchFileId = 2, MatchUnder = 4, MatchWorkingDirectory = 8;
    internal string Display { get; init; } = Path;

    /// <summary>
    /// Tells whether the object a process holds under this handle value now is the one the search found there. Between
    /// the search and a command on its result the process can have closed the handle and opened something else that got
    /// the same value. <paramref name="row"/> is the handle in a fresh table of the process and <paramref name="seen"/>
    /// what the worker observes under it. The file ID names a file whatever name it was opened by, so it decides when
    /// both sides have one; otherwise the names have to be equal, and they come from the same query on both sides.
    /// A finding whose path was replaced by its long form and that has no file ID matches nothing: that is refused.
    /// </summary>
    internal bool SameObject(ProcessHandleInfo row, ProcessHandleObservation seen)
    {
        if (row.Value != Handle || seen.Value != Handle || row.GrantedAccess != GrantedAccess || row.TypeIndex != TypeIndex) return false;
        if (seen.TypeState != SampleState.Valid || seen.Type != "File") return false;
        if (Fingerprint.Present && seen.Fingerprint.Present) return Fingerprint == seen.Fingerprint;
        return seen.NameState == SampleState.Valid && seen.Name.Length > 0 && string.Equals(seen.Name, Path, StringComparison.Ordinal);
    }
}

/// <summary>One process of the merged result with what each source found for it.</summary>
internal sealed record FileUser(ProcessKey Key, string Name, FileUserSource Sources, RestartManagerProcess? Manager, FileUserHandle[] Handles)
{
    internal bool WorkingDirectory => Handles.Any(handle => (handle.Match & FileUserHandle.MatchWorkingDirectory) != 0);
}

/// <summary>
/// Merges the findings of the Restart Manager and of the handle scan by the lifetime key of the process, so a process is
/// listed once and keeps which source found it. Users stay in the order of their first finding.
/// </summary>
internal sealed class FileUsersMerge
{
    private readonly Dictionary<ProcessKey, int> index = [];
    internal List<FileUser> Users { get; } = [];

    internal FileUser Add(RestartManagerProcess found)
    {
        // A process without a verified identity is told apart by its start time, which no other lifetime of the PID shares.
        var key = found.Key.Kind == GenerationKind.Missing ? found.Key with { Generation = found.Started100ns } : found.Key;
        string name = found.Name.Length > 0 ? found.Name : found.Application;
        if (!index.TryGetValue(key, out int at)) return Append(new(key, name, FileUserSource.RestartManager, found, []));
        var user = Users[at];
        return Users[at] = user with { Sources = user.Sources | FileUserSource.RestartManager, Manager = user.Manager ?? found,
            Name = user.Name.Length > 0 ? user.Name : name };
    }

    internal FileUser Add(FileUserHandle found)
    {
        if (!index.TryGetValue(found.Key, out int at)) return Append(new(found.Key, found.Name, FileUserSource.Handle, null, [found]));
        var user = Users[at];
        // A worker that continues behind a handle never reports it again, but a repeated one must not be listed twice.
        if (user.Handles.Any(handle => handle.Handle == found.Handle)) return user;
        return Users[at] = user with { Sources = user.Sources | FileUserSource.Handle, Handles = [.. user.Handles, found],
            Name = user.Name.Length > 0 ? user.Name : found.Name };
    }

    private FileUser Append(FileUser user)
    {
        index.Add(user.Key, Users.Count); Users.Add(user);
        return user;
    }
}

internal readonly record struct FileUsersEntry(string Path, bool Directory, bool Link);

/// <summary>
/// What a search covers: the roots the handle scan compares and the files the Restart Manager is asked about. The Restart
/// Manager takes files only, so a folder stands for the files below it, up to a cap.
/// </summary>
internal sealed record FileUsersPlan(string[] Roots, string[] Files, bool Capped, bool HasFolders, int UnreadFolders, int MissingRoots, int SkippedRoots)
{
    internal const int MaximumRoots = 256, MaximumFiles = 2000, MaximumFolders = 5000;

    /// <summary>
    /// <paramref name="probe"/> tells what a root is (null when it does not exist) and <paramref name="list"/> lists one
    /// folder (null when it cannot be read). Links to folders are not followed, so a loop of junctions ends.
    /// </summary>
    internal static FileUsersPlan Build(IReadOnlyList<string> roots, Func<string, FileUsersEntry?> probe, Func<string, IEnumerable<FileUsersEntry>?> list,
        CancellationToken cancellation, int maximumFiles = MaximumFiles, int maximumFolders = MaximumFolders)
    {
        var unique = new List<string>(); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in roots) if (root.Length > 0 && seen.Add(root)) unique.Add(root);
        int skipped = Math.Max(0, unique.Count - MaximumRoots);
        if (skipped > 0) unique.RemoveRange(MaximumRoots, skipped);
        var files = new List<string>(); var folders = new Queue<string>();
        bool capped = false, hasFolders = false; int unread = 0, missing = 0, visited = 0;
        foreach (string root in unique) {
            cancellation.ThrowIfCancellationRequested();
            if (probe(root) is not { } entry) { ++missing; continue; }
            if (entry.Directory) { hasFolders = true; folders.Enqueue(root); }
            else if (files.Count < maximumFiles) files.Add(root);
            else capped = true;
        }
        while (!capped && folders.TryDequeue(out string? folder)) {
            cancellation.ThrowIfCancellationRequested();
            if (++visited > maximumFolders) { capped = true; break; }
            if (list(folder) is not { } children) { ++unread; continue; }
            foreach (var child in children) {
                if (child.Directory) { if (!child.Link) folders.Enqueue(child.Path); }
                else if (files.Count < maximumFiles) files.Add(child.Path);
                else { capped = true; break; }
            }
        }
        return new([.. unique], [.. files], capped, hasFolders, unread, missing, skipped);
    }

    internal static FileUsersEntry? Probe(string path)
    {
        try {
            var attributes = File.GetAttributes(path);
            return new(path, (attributes & FileAttributes.Directory) != 0, (attributes & FileAttributes.ReparsePoint) != 0);
        } catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or ArgumentException or NotSupportedException) { return null; }
        // A path that exists but cannot be read here is still searched; the worker reports what it could open.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return new(path, false, false); }
    }

    internal static IEnumerable<FileUsersEntry>? List(string folder)
    {
        try {
            var found = new List<FileUsersEntry>();
            foreach (var item in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                found.Add(new(item.FullName, (item.Attributes & FileAttributes.Directory) != 0, (item.Attributes & FileAttributes.ReparsePoint) != 0));
            return found;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { return null; }
    }
}

/// <summary>
/// Sends files to a batch function in groups. A group that fails is halved and tried again, down to single files, so one
/// path the function refuses costs that path only.
/// </summary>
internal static class FileUsersBatches
{
    internal const int Size = 500, MaximumCalls = 200;
    /// <summary>How long the Restart Manager may take of the two minutes a search has; the handle scan keeps the rest.</summary>
    internal static readonly TimeSpan PhaseLimit = TimeSpan.FromSeconds(20);

    /// <summary>
    /// <paramref name="run"/> returns null for a failed group. Past <paramref name="maximumCalls"/> the remaining files count as
    /// failed, which bounds the work when the function fails for everything. Once <paramref name="limit"/> has ended nothing
    /// more is asked either: the files without an answer count as failed and Limited says why.
    /// </summary>
    internal static async Task<(List<T> Found, List<string> Failed, int Calls, bool Limited)> RunAsync<T>(IReadOnlyList<string> files, int size,
        Func<string[], Task<IReadOnlyList<T>?>> run, CancellationToken cancellation, int maximumCalls = MaximumCalls, CancellationToken limit = default)
    {
        var found = new List<T>(); var failed = new List<string>(); int calls = 0; bool limited = false;
        var pending = new Stack<(int Start, int Count)>();
        for (int start = (files.Count - 1) / size * size; start >= 0 && files.Count > 0; start -= size) pending.Push((start, Math.Min(size, files.Count - start)));
        while (pending.TryPop(out var group)) {
            cancellation.ThrowIfCancellationRequested();
            limited |= limit.IsCancellationRequested;
            if (limited || calls >= maximumCalls) { for (int i = 0; i < group.Count; ++i) failed.Add(files[group.Start + i]); continue; }
            var batch = new string[group.Count];
            for (int i = 0; i < batch.Length; ++i) batch[i] = files[group.Start + i];
            ++calls;
            if (await run(batch).ConfigureAwait(false) is { } rows) { found.AddRange(rows); continue; }
            // A group that the limit cut off was not refused, so halving it would ask for nothing.
            if (limit.IsCancellationRequested) { limited = true; failed.AddRange(batch); continue; }
            if (group.Count == 1) { failed.Add(batch[0]); continue; }
            int half = group.Count / 2;
            // The first half is tried first, so results keep the order of the files.
            pending.Push((group.Start + half, group.Count - half)); pending.Push((group.Start, half));
        }
        return (found, failed, calls, limited);
    }

    /// <summary>
    /// Runs the batches as one phase of a search, with a time limit of its own inside the limit of the search. A function
    /// that is slow for every batch would otherwise spend the whole search: each failed batch is halved and asked again.
    /// When <paramref name="limit"/> ends, the question in flight is cancelled through the token <paramref name="ask"/>
    /// gets, nothing more is asked, and the phase returns with what was answered; the search goes on.
    ///
    /// The limit is a timer of the runtime that the caller starts with the phase, like the limit of the whole search:
    /// - The computer sleeps in the middle: both timers run on the same clock, so whatever that clock does with the
    ///   sleep, the phase ends no later than its limit says on it, and never after the search.
    /// - This process is suspended: nothing is asked meanwhile. An answer that arrives after the limit has ended is
    ///   kept, and the limit is looked at before every further batch, so none follows.
    /// - An answer cannot be read (the worker ended, wrote something else, met its own deadline): <paramref name="ask"/>
    ///   returns null for the batch and it is halved, as without a limit. The phase records nothing anywhere else.
    /// - The limit of the search, or a cancel, ends first: that is thrown to the caller as a cancellation and is never
    ///   turned into a result of the phase.
    /// </summary>
    internal static Task<(List<T> Found, List<string> Failed, int Calls, bool Limited)> RunPhaseAsync<T>(IReadOnlyList<string> files, int size,
        Func<string[], CancellationToken, Task<IReadOnlyList<T>?>> ask, CancellationToken limit, CancellationToken search)
    {
        return RunAsync<T>(files, size, async batch => {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(search, limit);
            try { return await ask(batch, either.Token).ConfigureAwait(false); }
            // Only the limit of the phase makes a batch without an answer; the limit of the search is the caller's to handle.
            catch (OperationCanceledException) when (limit.IsCancellationRequested && !search.IsCancellationRequested) { return null; }
        }, search, MaximumCalls, limit);
    }
}

/// <summary>
/// The handle a scan is examining: Pid 0 while the worker prepares, Handle 0 while it opens the process. A frame that
/// leaves findings for a later one names the first of them instead, so every finding in front of a position has
/// arrived and a scan that continues there loses none.
/// </summary>
internal readonly record struct FileUsersPosition(uint Pid, ulong Handle)
{
    internal const ulong WholeProcess = ulong.MaxValue;
    internal bool Scanning => Pid != 0;
    /// <summary>Where the next worker continues when this position is given up: behind the handle, or behind the process it could not open.</summary>
    internal FileUsersPosition Behind => new(Pid, Handle == 0 ? WholeProcess : Handle);
    /// <summary>Where the next worker continues to examine this position once more.</summary>
    internal FileUsersPosition Again => new(Pid, Handle == 0 ? 0 : Handle - 1);
    /// <summary>Gives up the rest of the process.</summary>
    internal FileUsersPosition BehindProcess => new(Pid, WholeProcess);
}

internal enum FileUsersVerdict { Wait, Restart, Lost, Limit }

/// <summary>
/// Watches the position a scanning worker reports. A question about a file object that is busy with synchronous I/O never
/// returns, so the worker publishes the handle before it asks and sends that position every 100 ms with its own clock.
/// A position that stands still for 500 ms of that clock ends the worker and the next one continues behind the handle;
/// the findings sent before stay.
///
/// The worker's clock counts only between two frames that follow each other, and each such step counts for at most
/// 250 ms. That decides the four cases a time limit usually gets wrong:
/// - The computer sleeps in the middle: the first frame after waking is hours later on the clock but adds 250 ms at
///   most, so sleep alone never skips a handle.
/// - The worker is suspended: it sends nothing. Silence is not a position that stands still; it is counted in ticks of
///   this process (which do not pass while this process itself is suspended) and after 50 of them the worker counts as
///   lost. A lost worker is started once more at the same position and only a second loss there gives the position up.
/// - The worker cannot write its record: it ends itself, the pipe closes and the reader treats that as a lost worker too.
///   A full pipe only delays the frames; they arrive in order with the worker's own times.
/// - The caller's limit ends first (two minutes for the whole search, or a cancel): that verdict wins over every other
///   one, the worker is ended and nothing is started again. The result is reported as partial with what was covered.
///
/// A watch belongs to one worker. The next worker starts with a new one, so no standing time is carried over.
/// </summary>
internal readonly record struct FileUsersWatch(FileUsersPosition Position, long HelperMs, long StalledMs, bool Any)
{
    internal const long StallMs = 500, LargestBeatMs = 250;
    internal const int TickMs = 100, SilentTicks = 50, StallsPerProcess = 3;

    internal FileUsersWatch Observe(FileUsersPosition position, long helperMs)
    {
        if (!Any || position != Position || !position.Scanning) return new(position, helperMs, 0, true);
        return this with { HelperMs = helperMs, StalledMs = StalledMs + Math.Clamp(helperMs - HelperMs, 0, LargestBeatMs) };
    }

    /// <summary><paramref name="silentTicks"/> counts the ticks of the reader since the last frame of this worker.</summary>
    internal static FileUsersVerdict Decide(FileUsersWatch watch, int silentTicks, bool limitReached)
    {
        if (limitReached) return FileUsersVerdict.Limit;
        if (watch.Any && watch.Position.Scanning && watch.StalledMs >= StallMs) return FileUsersVerdict.Restart;
        return silentTicks >= SilentTicks ? FileUsersVerdict.Lost : FileUsersVerdict.Wait;
    }

    /// <summary>
    /// Where the scan continues after a position stood still. The third one in the same process gives up the rest of that
    /// process, like the object search leaves an owner after three failures in a row.
    /// </summary>
    internal static FileUsersPosition Continue(FileUsersPosition stuck, int stallsInProcess)
        => stallsInProcess >= StallsPerProcess ? stuck.BehindProcess : stuck.Behind;
}

/// <summary>Everything a finished or interrupted search knows about how much it covered.</summary>
internal sealed record FileUsersOutcome
{
    internal FileUsersPlan Plan { get; init; } = new([], [], false, false, 0, 0, 0);
    internal int ManagerFiles { get; init; }
    internal int ManagerFailed { get; init; }
    internal int ManagerProcesses { get; init; }
    /// <summary>True when the Restart Manager phase ended at its time limit with files it had not answered for.</summary>
    internal bool ManagerLimited { get; init; }
    internal int ProcessesTotal { get; init; }
    internal int ProcessesDone { get; init; }
    internal int ProcessesDenied { get; init; }
    internal int HandlesExamined { get; init; }
    internal int HandlesUnread { get; init; }
    internal int HandlesSkipped { get; init; }
    internal int TargetsMissing { get; init; }
    internal int TargetsUnopened { get; init; }
    internal bool ScanFinished { get; init; }
    internal bool RowLimit { get; init; }
    internal bool CensusPartial { get; init; }
    internal bool Cancelled { get; init; }
    internal bool TimeLimit { get; init; }
    internal bool Finished { get; init; }
    internal string Error { get; init; } = "";

    /// <summary>True when no searched path exists, so nothing can hold it.</summary>
    internal bool NothingToSearch => Plan.Roots.Length > 0 && Plan.MissingRoots == Plan.Roots.Length && Plan.SkippedRoots == 0;

    /// <summary>
    /// True when a missing process means that nothing holds the target. The handle scan is complete when it read every
    /// process and handle. The Restart Manager alone is enough for files, which it knows across all users, but not for a
    /// folder, whose directory handles and working directories only the handle scan sees.
    /// </summary>
    internal bool Complete
    {
        get {
            if (Cancelled || TimeLimit || ManagerLimited || Error.Length > 0 || Plan.SkippedRoots > 0) return false;
            if (NothingToSearch) return true;
            bool handles = ScanFinished && ProcessesDenied == 0 && HandlesSkipped == 0 && HandlesUnread == 0 && !RowLimit && !CensusPartial && TargetsUnopened == 0;
            bool manager = !Plan.HasFolders && !Plan.Capped && ManagerFailed == 0 && ManagerFiles == Plan.Files.Length;
            return handles || manager;
        }
    }

    /// <summary>Says what an incomplete search could not read; empty for a complete one.</summary>
    internal string[] PartialNotes(bool elevated)
    {
        if (Complete) return [];
        var notes = new List<string>();
        if (Cancelled) notes.Add(Loc.T("Hledání bylo zrušené."));
        if (TimeLimit) notes.Add(Loc.T("Hledání dosáhlo časového limitu 2 minut."));
        if (Error.Length > 0) notes.Add(Loc.F("Hledání podle handlů selhalo: {0}", Error));
        if (Plan.SkippedRoots > 0) notes.Add(Loc.F("Hledá se jen prvních {0} položek z {1}.", Plan.Roots.Length, Plan.Roots.Length + Plan.SkippedRoots));
        if (ProcessesDenied > 0) notes.Add(elevated ? Loc.F("Chráněné procesy systému nešly přečíst ({0}).", ProcessesDenied)
            : Loc.F("Bez práv správce nešly přečíst procesy jiných uživatelů a systému ({0}).", ProcessesDenied));
        if (HandlesSkipped > 0) notes.Add(Loc.F("Přeskočené zaseknuté handly: {0}.", HandlesSkipped));
        if (HandlesUnread > 0) notes.Add(Loc.F("Handly bez čitelného názvu: {0}.", HandlesUnread));
        if (RowLimit) notes.Add(Loc.T("Dosažen limit 5 000 výsledků."));
        if (CensusPartial) notes.Add(Loc.T("Některé vlastníky nebylo možné spolehlivě určit."));
        if (TargetsUnopened > 0) notes.Add(Loc.T("Cíl nešel otevřít, porovnává se jen jeho cesta."));
        if (Plan.Capped) notes.Add(Loc.F("Restart Manager dostal jen prvních {0} souborů; ve složce jich je víc.", Plan.Files.Length));
        if (ManagerLimited) notes.Add(Loc.F("Restart Manager nestihl odpovědět ve svém časovém limitu. Soubory bez jeho odpovědi: {0}.", ManagerFailed));
        else if (ManagerFailed > 0) notes.Add(Loc.F("Restart Manager neodpověděl pro {0} souborů.", ManagerFailed));
        if (Plan.UnreadFolders > 0) notes.Add(Loc.F("Podsložky, které nešly projít: {0}.", Plan.UnreadFolders));
        return [.. notes];
    }
}

internal static class FileUsersText
{
    /// <summary>
    /// The name of a file on a network share without the redirector and the connection it was opened through, the form
    /// the worker compares names in: "\Device\Mup\;LanmanRedirector\;Z:0000000000012345\server\share\x" becomes
    /// "\Device\Mup\server\share\x". Only what is shown uses it; a finding keeps the name Windows reports for the handle.
    /// </summary>
    internal static string NetworkName(string path)
    {
        const string provider = @"\Device\Mup";
        if (!path.StartsWith(provider + @"\;", StringComparison.OrdinalIgnoreCase)) return path;
        int at = provider.Length;
        while (at + 1 < path.Length && path[at] == '\\' && path[at + 1] == ';') {
            int next = path.IndexOf('\\', at + 1);
            at = next < 0 ? path.Length : next;
        }
        return provider + path[at..];
    }

    internal static string Sources(FileUserSource sources) => sources switch {
        FileUserSource.RestartManager => Loc.T("Restart Manager"), FileUserSource.Handle => Loc.T("handle"),
        _ => Loc.T("Restart Manager i handle")
    };

    internal static string Handles(FileUser user) => user.Handles.Length switch {
        0 => "", 1 => "0x" + user.Handles[0].Handle.ToString("X", System.Globalization.CultureInfo.InvariantCulture),
        _ => Loc.F("handly: {0}", user.Handles.Length)
    };

    internal static string Match(uint match)
    {
        string kind = (match & FileUserHandle.MatchFileId) != 0 ? Loc.T("stejný soubor pod jiným názvem")
            : (match & FileUserHandle.MatchUnder) != 0 ? Loc.T("položka ve složce") : Loc.T("otevřený cíl");
        return (match & FileUserHandle.MatchWorkingDirectory) != 0 ? Loc.T("pracovní složka") + " · " + kind : kind;
    }

    internal static string ApplicationType(uint type) => type switch {
        1 or 2 => Loc.T("aplikace s oknem"), 3 => Loc.T("služba"), 4 => Loc.T("Průzkumník Windows"), 5 => Loc.T("konzolová aplikace"),
        1000 => Loc.T("kritický proces systému"), _ => Loc.T("aplikace bez okna")
    };

    /// <summary>The second line of a result row: who found the process and what it holds.</summary>
    internal static string Summary(FileUser user)
    {
        string what = user.Handles.Length > 0
            ? (user.WorkingDirectory ? Loc.T("pracovní složka") + " · " : "") + GlobalObjectSearchText.Flat(user.Handles[0].Display, 200)
            : user.Manager is { Service.Length: > 0 } service ? Loc.F("služba {0}", GlobalObjectSearchText.Flat(service.Service, 80))
            : user.Manager is { } manager ? ApplicationType(manager.ApplicationType) : "";
        return Sources(user.Sources) + (what.Length == 0 ? "" : " · " + what);
    }

    internal static string Detail(FileUser user, string ownerText)
    {
        var text = new System.Text.StringBuilder().AppendLine(ownerText).AppendLine(Loc.F("Zdroj: {0}", Sources(user.Sources)));
        if (user.Manager is { } manager) {
            text.AppendLine(Loc.F("Restart Manager: {0} · {1}", manager.Application.Length == 0 ? Loc.T("bez názvu") : GlobalObjectSearchText.Flat(manager.Application, 200),
                ApplicationType(manager.ApplicationType)));
            if (manager.Service.Length > 0) text.AppendLine(Loc.F("služba {0}", manager.Service));
        }
        foreach (var handle in user.Handles)
            text.AppendLine().AppendLine(Loc.F("Handle 0x{0} · přístup 0x{1} · {2}", handle.Handle.ToString("X"), handle.GrantedAccess.ToString("X8"), Match(handle.Match)))
                .AppendLine(handle.Display.Length == 0 ? Loc.T("Bez názvu") : handle.Display);
        if (user.Handles.Length == 0) text.AppendLine().Append(Loc.T("Handle není známý: proces nešel přečíst nebo soubor drží jako načtený modul."));
        return text.ToString();
    }

    /// <summary>Names what is searched: the path, or the first path and how many more.</summary>
    internal static string Target(IReadOnlyList<string> roots) => roots.Count == 1 ? roots[0] : Loc.F("{0} a další ({1})", roots[0], roots.Count - 1);

    internal static string Status(FileUsersOutcome outcome, int users, IReadOnlyList<string> roots)
    {
        if (!outcome.Finished) return outcome.ProcessesTotal == 0 ? Loc.F("Hledám, co používá {0}…", Target(roots))
            : Loc.F("Procházím handly procesů: {0}/{1}", outcome.ProcessesDone, outcome.ProcessesTotal);
        if (outcome.NothingToSearch) return Loc.F("Cesta neexistuje: {0}", Target(roots));
        if (outcome.Complete) return users == 0 ? Loc.T("Nic to nepoužívá.") : Loc.F("Hotovo · procesy: {0}", users);
        return users == 0 ? Loc.T("Nic se nenašlo, ale hledání nebylo úplné.") : Loc.F("Hledání nebylo úplné · procesy: {0}", users);
    }

    internal static string Progress(FileUsersOutcome outcome)
        => Loc.F("Restart Manager: soubory {0}, procesy {1}", outcome.ManagerFiles, outcome.ManagerProcesses) + " · "
            + Loc.F("handly: procesy {0}/{1}, prověřeno {2}, přeskočeno {3}", outcome.ProcessesDone, outcome.ProcessesTotal, outcome.HandlesExamined, outcome.HandlesSkipped);
}
