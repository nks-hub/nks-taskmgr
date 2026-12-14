using System.Buffers.Binary;
using System.Text;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>Self-checks of the file users search that need no window, no worker and nothing of this machine.</summary>
internal static class FileUsersChecks
{
    private static readonly BootIdentifier Boot = new(0x1111, 0x2222);

    internal static void Check()
    {
        Merge(); Batches(); ManagerPhase(); Plan(); Watchdog(); Requests(); Answers(); Outcome(); CloseIdentity(); Dialog();
    }

    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return true; }
        return false;
    }

    private static ProcessKey Key(uint pid, ulong generation) => new(Boot, pid, GenerationKind.SequenceNumber, generation);

    private static FileUserHandle Handle(ProcessKey key, string name, ulong value, uint match, string path = @"\Device\Volume1\data\file.txt")
        => new(key, name, value, 0x120089, 37, match, 0, path, ProcessHandleFingerprint.None);

    private static void Merge()
    {
        var merge = new FileUsersMerge();
        ProcessKey first = Key(100, 7), second = Key(200, 8), reused = Key(100, 9), unknown = new(Boot, 300, GenerationKind.Missing, 0);
        merge.Add(new RestartManagerProcess(first, 111, 1, 1, 1, true, "alpha.exe", "Alpha", ""));
        merge.Add(Handle(second, "beta.exe", 0x40, FileUserHandle.MatchPath));
        merge.Add(Handle(first, "alpha.exe", 0x44, FileUserHandle.MatchPath | FileUserHandle.MatchWorkingDirectory));
        merge.Add(Handle(first, "alpha.exe", 0x48, FileUserHandle.MatchUnder));
        merge.Add(Handle(first, "alpha.exe", 0x44, FileUserHandle.MatchPath));
        merge.Add(new RestartManagerProcess(second, 222, 3, 1, 0, false, "beta.exe", "Beta Service", "beta"));
        merge.Add(Handle(reused, "alpha.exe", 0x40, FileUserHandle.MatchFileId));
        merge.Add(new RestartManagerProcess(unknown, 555, 3, 1, 0, false, "", "Gamma Service", "gamma"));
        merge.Add(new RestartManagerProcess(unknown, 556, 3, 1, 0, false, "", "Gamma Service", "gamma"));
        var users = merge.Users;
        Require(users.Count == 5 && users[0].Key == first && users[1].Key == second && users[2].Key == reused,
            "The two sources were not merged by the lifetime key of the process, or the order of the first findings was lost.");
        Require(users[0].Sources == (FileUserSource.RestartManager | FileUserSource.Handle) && users[0].Handles.Length == 2 && users[0].WorkingDirectory
            && users[0].Manager is { Application: "Alpha" }, "A process found by both sources lost one of them or listed a handle twice.");
        Require(users[1].Sources == (FileUserSource.RestartManager | FileUserSource.Handle) && users[1].Manager is { Service: "beta" } && users[1].Handles.Length == 1
            && !users[1].WorkingDirectory, "A Restart Manager finding that came after the handle was not added to the same process.");
        Require(users[2].Sources == FileUserSource.Handle && users[2].Manager is null, "Another lifetime of a PID was merged into the earlier process.");
        Require(users[3].Sources == FileUserSource.RestartManager && users[3].Name == "Gamma Service" && users[3].Key.Generation == 555
            && users[4].Key.Generation == 556 && users[3].Handles.Length == 0, "Processes without a verified identity were not kept apart by their start time.");
    }

    private static void Batches()
    {
        var files = Enumerable.Range(0, 1300).Select(index => @"X:\data\file" + index + ".bin").ToArray();
        var refused = new HashSet<string> { files[3], files[700], files[701], files[1299] };
        var sizes = new List<int>();
        Task<IReadOnlyList<string>?> Run(string[] batch)
        {
            sizes.Add(batch.Length);
            return Task.FromResult<IReadOnlyList<string>?>(batch.Any(refused.Contains) ? null : batch);
        }
        var (found, failed, calls, cut) = FileUsersBatches.RunAsync<string>(files, FileUsersBatches.Size, Run, CancellationToken.None).GetAwaiter().GetResult();
        Require(failed.SequenceEqual([files[3], files[700], files[701], files[1299]]), "Halving a failed batch did not single out exactly the refused files.");
        Require(found.SequenceEqual(files.Where(file => !refused.Contains(file))), "A refused file cost other files of its batch, or their order.");
        Require(calls == sizes.Count && calls < 80 && sizes[0] == 500 && sizes.Max() == 500 && sizes.Count(size => size == 1) >= 4 && !cut,
            "A failed batch was not halved down to single files in a bounded number of calls.");
        sizes.Clear();
        var (none, all, limited, _) = FileUsersBatches.RunAsync<string>(files, FileUsersBatches.Size, batch => { sizes.Add(batch.Length); return Task.FromResult<IReadOnlyList<string>?>(null); },
            CancellationToken.None, 20).GetAwaiter().GetResult();
        Require(none.Count == 0 && all.Count == files.Length && limited == 20 && sizes.Count == 20 && all.Distinct().Count() == files.Length,
            "A function that fails for everything was called without a bound, or files were lost from the failed list.");
        var (empty, nothing, zero, _) = FileUsersBatches.RunAsync<string>([], FileUsersBatches.Size, Run, CancellationToken.None).GetAwaiter().GetResult();
        Require(empty.Count == 0 && nothing.Count == 0 && zero == 0, "An empty list of files called the batch function.");
    }

    /// <summary>The time limit of the Restart Manager phase, with batch functions that are slow in the ways the limit has to survive.</summary>
    private static void ManagerPhase()
    {
        var files = Enumerable.Range(0, 2000).Select(index => @"X:\data\file" + index + ".bin").ToArray();
        static (List<string> Found, List<string> Failed, int Calls, bool Limited) Run(string[] files, Func<string[], CancellationToken, Task<IReadOnlyList<string>?>> ask,
            CancellationToken limit, CancellationToken search = default)
            => FileUsersBatches.RunPhaseAsync(files, FileUsersBatches.Size, ask, limit, search).GetAwaiter().GetResult();

        // Every batch runs into its own deadline and is halved. Each call stands for 5 s, so the limit of 20 s ends in the fourth.
        using (var limit = new CancellationTokenSource()) {
            var sizes = new List<int>();
            var slow = Run(files, (batch, _) => { sizes.Add(batch.Length); if (sizes.Count == 4) limit.Cancel(); return Task.FromResult<IReadOnlyList<string>?>(null); }, limit.Token);
            Require(slow.Limited && slow.Calls == 4 && sizes.SequenceEqual([500, 250, 125, 62]) && slow.Found.Count == 0 && slow.Failed.SequenceEqual(files),
                "A Restart Manager that is slow for every batch was asked past the limit of its phase, or files were lost from the failed list.");
            var outcome = new FileUsersOutcome { Plan = new([@"X:\data"], files, false, true, 0, 0, 0), ManagerFiles = files.Length - slow.Failed.Count, ManagerFailed = slow.Failed.Count,
                ManagerLimited = slow.Limited, ScanFinished = true, ProcessesTotal = 90, ProcessesDone = 90, Finished = true };
            Require(!outcome.Complete && outcome.PartialNotes(true).SequenceEqual([Loc.F("Restart Manager nestihl odpovědět ve svém časovém limitu. Soubory bez jeho odpovědi: {0}.", 2000)])
                && !(outcome with { ManagerLimited = false }).PartialNotes(true).Any(), "A Restart Manager phase that ended at its limit is not reported as partial with what it left out.");
        }

        // The question in flight ends with the limit: it sees the token and gives up, and its files are not asked again in halves.
        using (var limit = new CancellationTokenSource()) {
            int calls = 0;
            var waiting = Run(files, async (batch, token) => {
                if (++calls == 2) { limit.Cancel(); await Task.Delay(Timeout.Infinite, token); }
                return batch;
            }, limit.Token);
            Require(waiting.Limited && waiting.Calls == 2 && waiting.Found.SequenceEqual(files.Take(500)) && waiting.Failed.SequenceEqual(files.Skip(500)),
                "A question that was waiting when the limit ended kept the phase waiting, or lost the answers before it.");
        }

        // The computer slept, or the limit was over before the phase got to run: the limit is due at once and nothing is asked.
        using (var limit = new CancellationTokenSource()) {
            limit.Cancel();
            var late = Run(files, (_, _) => throw new InvalidOperationException("asked after the limit"), limit.Token);
            Require(late.Limited && late.Calls == 0 && late.Found.Count == 0 && late.Failed.SequenceEqual(files), "A phase whose limit had ended asked the Restart Manager.");
        }

        // This process was suspended while a question was out: its answer arrives after the limit and is kept, but none follows.
        using (var limit = new CancellationTokenSource()) {
            var resumed = Run(files, (batch, _) => { limit.Cancel(); return Task.FromResult<IReadOnlyList<string>?>(batch); }, limit.Token);
            Require(resumed.Limited && resumed.Calls == 1 && resumed.Found.SequenceEqual(files.Take(500)) && resumed.Failed.SequenceEqual(files.Skip(500)),
                "An answer that came after the limit was dropped, or another batch was asked after it.");
        }

        // An answer that cannot be read is a failed batch, with or without a limit; a limit that never ends changes nothing.
        using (var limit = new CancellationTokenSource()) {
            var refused = Run(files, (batch, _) => Task.FromResult<IReadOnlyList<string>?>(batch.Contains(files[700]) ? null : batch), limit.Token);
            Require(!refused.Limited && refused.Failed.SequenceEqual([files[700]]) && refused.Found.Count == files.Length - 1,
                "A batch whose answer could not be read was not halved inside the phase.");
        }

        // The limit of the whole search ends first: that is a cancellation for the caller, never a result of the phase.
        using (var limit = new CancellationTokenSource())
        using (var search = new CancellationTokenSource()) {
            Require(Throws<OperationCanceledException>(() => Run(files, async (batch, token) => { search.Cancel(); await Task.Delay(Timeout.Infinite, token); return batch; }, limit.Token, search.Token))
                && Throws<OperationCanceledException>(() => Run(files, (batch, _) => Task.FromResult<IReadOnlyList<string>?>(batch), limit.Token, search.Token)),
                "The end of the whole search was taken for the end of the Restart Manager phase.");
            limit.Cancel();
            Require(Throws<OperationCanceledException>(() => Run(files, (batch, _) => Task.FromResult<IReadOnlyList<string>?>(batch), limit.Token, search.Token)),
                "A search that had ended went on because the phase limit had ended too.");
        }
    }

    private static void Plan()
    {
        var folders = new Dictionary<string, FileUsersEntry[]?>(StringComparer.OrdinalIgnoreCase) {
            [@"X:\data"] = [new(@"X:\data\a.txt", false, false), new(@"X:\data\b.txt", false, false), new(@"X:\data\sub", true, false), new(@"X:\data\loop", true, true)],
            [@"X:\data\sub"] = [.. Enumerable.Range(0, 28).Select(index => new FileUsersEntry(@"X:\data\sub\" + index + ".log", false, false)), new(@"X:\data\sub\locked", true, false)],
            [@"X:\data\sub\locked"] = null,
            [@"X:\data\loop"] = [new(@"X:\data\loop\again", true, false)]
        };
        var listed = new List<string>();
        FileUsersEntry? Probe(string path) => path == @"X:\missing" ? null : new(path, folders.ContainsKey(path), false);
        IEnumerable<FileUsersEntry>? List(string folder) { listed.Add(folder); return folders.TryGetValue(folder, out var children) ? children : []; }
        string[] roots = [@"X:\data", @"X:\single.txt", @"X:\missing", @"x:\DATA"];
        var whole = FileUsersPlan.Build(roots, Probe, List, CancellationToken.None);
        Require(whole.Roots.SequenceEqual([@"X:\data", @"X:\single.txt", @"X:\missing"]) && whole.Files.Length == 31 && !whole.Capped && whole.HasFolders
            && whole.UnreadFolders == 1 && whole.MissingRoots == 1 && whole.SkippedRoots == 0 && whole.Files[0] == @"X:\single.txt",
            "A folder was not expanded to the files below it, or a missing or repeated root was counted wrongly.");
        Require(!listed.Contains(@"X:\data\loop"), "A link to a folder was followed.");
        var capped = FileUsersPlan.Build(roots, Probe, List, CancellationToken.None, 10);
        Require(capped.Capped && capped.Files.Length == 10 && capped.Files.Distinct().Count() == 10, "The cap on the files for the Restart Manager was not kept.");
        var outcome = new FileUsersOutcome { Plan = capped, ManagerFiles = 10, ScanFinished = true, ProcessesDenied = 3, Finished = true };
        Require(!outcome.Complete && outcome.PartialNotes(false).Contains(Loc.F("Restart Manager dostal jen prvních {0} souborů; ve složce jich je víc.", 10)),
            "A capped folder is not reported as partial with what was covered.");
        Require(FileUsersPlan.Build(roots, Probe, List, CancellationToken.None, FileUsersPlan.MaximumFiles, 1).Capped, "The number of folders that are walked has no bound.");
        var many = FileUsersPlan.Build([.. Enumerable.Range(0, 300).Select(index => @"X:\root" + index + ".txt")], Probe, List, CancellationToken.None);
        Require(many.Roots.Length == FileUsersPlan.MaximumRoots && many.SkippedRoots == 44 && !many.HasFolders
            && !new FileUsersOutcome { Plan = many, ManagerFiles = many.Files.Length, ScanFinished = true, Finished = true }.Complete,
            "Roots over the limit were not counted as left out.");
    }

    private static void Watchdog()
    {
        var position = new FileUsersPosition(500, 0x40);
        static FileUsersVerdict Decide(FileUsersWatch watch, int silentTicks = 0, bool limit = false) => FileUsersWatch.Decide(watch, silentTicks, limit);
        var watch = default(FileUsersWatch);
        Require(Decide(watch) == FileUsersVerdict.Wait, "A worker that has sent nothing yet was judged.");
        for (int beat = 0; beat <= 4; ++beat) watch = watch.Observe(position, beat * 100);
        Require(watch.StalledMs == 400 && Decide(watch) == FileUsersVerdict.Wait, "A position was given up before it stood still for 500 ms.");
        Require(Decide(watch.Observe(position, 500)) == FileUsersVerdict.Restart, "A position that stood still for 500 ms was not given up.");
        Require(Decide(watch.Observe(position with { Handle = 0x44 }, 500)) == FileUsersVerdict.Wait && watch.Observe(position with { Handle = 0x44 }, 500).StalledMs == 0,
            "A position that moved kept the time of the one before.");
        var preparing = default(FileUsersWatch);
        for (int beat = 0; beat <= 100; ++beat) preparing = preparing.Observe(default, beat * 100);
        Require(preparing.StalledMs == 0 && Decide(preparing) == FileUsersVerdict.Wait, "A worker that is still preparing was taken for one blocked on a handle.");

        // The computer sleeps in the middle: the frame after waking is hours later on the worker's clock.
        var slept = default(FileUsersWatch).Observe(position, 0).Observe(position, 100).Observe(position, 100 + 8 * 3_600_000L);
        Require(slept.StalledMs == 350 && Decide(slept) == FileUsersVerdict.Wait, "Sleep alone gave a position up.");
        Require(Decide(slept.Observe(position, slept.HelperMs + 100)) == FileUsersVerdict.Wait
            && Decide(slept.Observe(position, slept.HelperMs + 100).Observe(position, slept.HelperMs + 200)) == FileUsersVerdict.Restart,
            "A position that still stands after waking was not given up by the frames that followed.");
        Require(default(FileUsersWatch).Observe(position, 1000).Observe(position, 400).StalledMs == 0, "A clock that went backwards counted as standing time.");

        // The worker is suspended, or cannot write its record: no frame arrives. Silence is counted in ticks of the reader.
        Require(Decide(watch, FileUsersWatch.SilentTicks - 1) == FileUsersVerdict.Wait && Decide(watch, FileUsersWatch.SilentTicks) == FileUsersVerdict.Lost
            && Decide(default, FileUsersWatch.SilentTicks) == FileUsersVerdict.Lost, "A silent worker was not counted as lost after 50 ticks, or earlier.");
        Require(position.Again == new FileUsersPosition(500, 0x3f) && new FileUsersPosition(500, 0).Again == new FileUsersPosition(500, 0),
            "A lost worker is not followed by one that examines the same position again.");

        // The caller's own limit ends first: nothing is started again, whatever else is true.
        Require(Decide(watch.Observe(position, 500), FileUsersWatch.SilentTicks, true) == FileUsersVerdict.Limit && Decide(default, 0, true) == FileUsersVerdict.Limit,
            "The limit of the whole search did not win over a restart.");

        Require(position.Behind == position && new FileUsersPosition(500, 0).Behind == new FileUsersPosition(500, FileUsersPosition.WholeProcess)
            && FileUsersWatch.Continue(position, 1) == position && FileUsersWatch.Continue(position, 2) == position
            && FileUsersWatch.Continue(position, 3) == new FileUsersPosition(500, FileUsersPosition.WholeProcess),
            "The scan does not continue behind the handle, or does not leave a process after three handles that stood still.");
    }

    /// <summary>A handle from a search result is offered for closing only while the object under its value is the one that was found.</summary>
    private static void CloseIdentity()
    {
        const string path = @"\Device\Volume1\data\file.txt", other = @"\Device\Volume1\data\other.txt";
        var print = new ProcessHandleFingerprint(3, 0, 0xaabb, 1, 0);
        var found = Handle(Key(100, 7), "alpha.exe", 0x40, FileUserHandle.MatchPath) with { Fingerprint = print };
        var row = new ProcessHandleInfo(0x40, 0x120089, 37, 0);
        ProcessHandleObservation Seen(string name, ProcessHandleFingerprint id, string type = "File", SampleState typeState = SampleState.Valid, SampleState nameState = SampleState.Valid,
            ulong value = 0x40) => new(value, type, name, typeState, nameState, 0, 0, id);
        Require(found.SameObject(row, Seen(path, print)) && found.SameObject(row, Seen(other, print)),
            "The file a search found is not recognized under its handle, or a file that was renamed counts as another one.");
        // The process closed the handle and opened another file, which got the same value.
        Require(!found.SameObject(row, Seen(other, print with { Value1 = 2 })) && !found.SameObject(row, Seen(path, print with { Value0 = 0xaabc })),
            "Another file under the handle value of a finding was taken for the file that was found.");
        var unnamed = found with { Fingerprint = ProcessHandleFingerprint.None };
        Require(unnamed.SameObject(row, Seen(path, ProcessHandleFingerprint.None)) && unnamed.SameObject(row, Seen(path, print))
            && found.SameObject(row, Seen(path, ProcessHandleFingerprint.None)), "A finding or an observation without a file ID is not compared by its name.");
        Require(!unnamed.SameObject(row, Seen(other, ProcessHandleFingerprint.None)) && !found.SameObject(row, Seen(other, ProcessHandleFingerprint.None))
            && !unnamed.SameObject(row, Seen(path.ToUpperInvariant(), ProcessHandleFingerprint.None)) && !unnamed.SameObject(row, Seen("", ProcessHandleFingerprint.None))
            && !unnamed.SameObject(row, Seen(path, ProcessHandleFingerprint.None, nameState: SampleState.Unavailable)),
            "Without a file ID another name, or a name that cannot be read, was taken for the file that was found.");
        Require(!found.SameObject(row with { GrantedAccess = 0x100080 }, Seen(path, print)) && !found.SameObject(row with { TypeIndex = 16 }, Seen(path, print))
            && !found.SameObject(row with { Value = 0x44 }, Seen(path, print)) && !found.SameObject(row, Seen(path, print, value: 0x44))
            && !found.SameObject(row, Seen(path, print, "Section")) && !found.SameObject(row, Seen(path, print, typeState: SampleState.AccessDenied)),
            "A handle with another access, type or value, or an object whose type cannot be read, was taken for the one that was found.");
    }

    /// <summary>The options the file dialog is given and what its results turn into; the dialog itself cannot be shown in a check.</summary>
    private static void Dialog()
    {
        const uint starts = FilePathDialog.PathMustExist | FilePathDialog.FileMustExist | FilePathDialog.NoChangeDirectory, hidden = 0x10000000;
        uint wanted = FilePathDialog.NoValidate | FilePathDialog.ForceFileSystem | FilePathDialog.PathMustExist | FilePathDialog.DontAddToRecent | FilePathDialog.NoChangeDirectory;
        Require(FilePathDialog.Options(starts) == wanted && FilePathDialog.Options(0) == wanted && FilePathDialog.Options(wanted) == wanted,
            "The file dialog is not asked to return a file without validating it, or still insists that the file exists.");
        Require(FilePathDialog.Options(uint.MaxValue) == (uint.MaxValue & ~(FilePathDialog.FileMustExist | FilePathDialog.AllowMultiSelect | FilePathDialog.PickFolders))
            && FilePathDialog.Options(starts | hidden) == (wanted | hidden), "The file dialog lost an option it started with, or can return folders or several files.");

        const string held = @"X:\data\held.txt";
        const int denied = unchecked((int)0x80070005), invalid = unchecked((int)0x80070057);
        Require(FilePathDialog.Choice(0, 0, 0, held) is { Path: held, Failed: false } && FilePathDialog.Choice(1, 1, 1, held) is { Path: held, Failed: false },
            "A file chosen in the dialog was not returned.");
        Require(FilePathDialog.Choice(FilePathDialog.Cancelled, 0, 0, null) is { Path: null, Failed: false }
            && FilePathDialog.Choice(FilePathDialog.Cancelled, denied, denied, held) is { Path: null, Failed: false }, "Cancelling the file dialog is reported as a failure, or returns a path.");
        Require(FilePathDialog.Choice(denied, 0, 0, held) is { Path: null, Failed: true } shown && shown.Error.Contains("80070005", StringComparison.Ordinal)
            && FilePathDialog.Choice(0, FilePathDialog.Unexpected, 0, held) is { Path: null, Failed: true } taken && taken.Error.Contains("8000FFFF", StringComparison.Ordinal)
            && FilePathDialog.Choice(0, 0, invalid, held) is { Path: null, Failed: true } named && named.Error.Contains("80070057", StringComparison.Ordinal),
            "A failed call of the file dialog was not reported with its code, or a path was returned with it.");
        Require(FilePathDialog.Choice(0, 0, 0, null) is { Path: null, Failed: true } && FilePathDialog.Choice(0, 0, 0, "") is { Path: null, Failed: true },
            "A dialog that named no path was taken for a choice.");
        Require(FilePathDialog.Failure(denied).Error == Loc.F("systémový dialog vrátil chybu 0x{0}", "80070005"), "The failure of the file dialog does not name its code.");
    }

    private static uint UInt(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]);
    private static ulong ULong(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt64LittleEndian(bytes[at..]);
    private static string Utf16(ReadOnlySpan<byte> bytes, int at, int chars) => Encoding.Unicode.GetString(bytes.Slice(at, chars * 2));

    private static void Requests()
    {
        var key = new ProcessKey(Boot, 0, GenerationKind.SequenceNumber, 0);
        string[] files = [@"X:\data\první.txt", @"\\server\share\b.bin"];
        var manager = ProcessDetailsProtocol.RestartManagerRequest(key, 9, files);
        Require(manager.Length == 56 + 4 + 4 + files[0].Length * 2 + 4 + files[1].Length * 2 && UInt(manager, 0) == 0x31444b4e
            && BinaryPrimitives.ReadUInt16LittleEndian(manager.AsSpan(4)) == 1 && BinaryPrimitives.ReadUInt16LittleEndian(manager.AsSpan(6)) == 10
            && UInt(manager, 8) == manager.Length - 56 && UInt(manager, 12) == 0 && ULong(manager, 16) == 9 && ULong(manager, 24) == Boot.Low && ULong(manager, 32) == Boot.High
            && UInt(manager, 40) == 0 && UInt(manager, 44) == 2 && ULong(manager, 48) == 0, "The Restart Manager request has another header.");
        Require(UInt(manager, 56) == 2 && UInt(manager, 60) == files[0].Length && Utf16(manager, 64, files[0].Length) == files[0]
            && UInt(manager, 64 + files[0].Length * 2) == files[1].Length && Utf16(manager, 68 + files[0].Length * 2, files[1].Length) == files[1],
            "The Restart Manager request does not list its files as counted UTF-16 texts.");
        var scan = ProcessDetailsProtocol.FileUsersRequest(key, 10, files, 4321, new(500, 0x40));
        Require(BinaryPrimitives.ReadUInt16LittleEndian(scan.AsSpan(6)) == 11 && UInt(scan, 8) == scan.Length - 56 && ULong(scan, 16) == 10 && UInt(scan, 56) == 2 && UInt(scan, 60) == 4321
            && UInt(scan, 64) == 500 && UInt(scan, 68) == 0 && ULong(scan, 72) == 0x40 && UInt(scan, 80) == files[0].Length && Utf16(scan, 84, files[0].Length) == files[0],
            "The scan request does not carry its scope, the position to continue behind and its targets.");
        var start = ProcessDetailsProtocol.FileUsersRequest(key, 11, [files[0]], 0, default);
        Require(UInt(start, 60) == 0 && UInt(start, 64) == 0 && ULong(start, 72) == 0, "A scan from the start names a position.");
        Require(Throws<ArgumentException>(() => ProcessDetailsProtocol.RestartManagerRequest(key, 1, []))
            && Throws<ArgumentException>(() => ProcessDetailsProtocol.RestartManagerRequest(key, 1, new string[501].Select((_, index) => @"X:\f" + index).ToArray()))
            && Throws<ArgumentException>(() => ProcessDetailsProtocol.FileUsersRequest(key, 1, new string[257].Select((_, index) => @"X:\f" + index).ToArray(), 0, default))
            && Throws<ArgumentException>(() => ProcessDetailsProtocol.RestartManagerRequest(key, 1, ["X:\\a\0b"]))
            && Throws<ArgumentException>(() => ProcessDetailsProtocol.RestartManagerRequest(key, 1, ["X:\\a\ud800"]))
            && Throws<ArgumentException>(() => ProcessDetailsProtocol.RestartManagerRequest(key, 1, [""]))
            && Throws<ArgumentException>(() => ProcessDetailsProtocol.RestartManagerRequest(key with { Pid = 4 }, 1, files))
            && Throws<ArgumentException>(() => ProcessDetailsProtocol.FileUsersRequest(key with { Kind = GenerationKind.Missing }, 1, files, 0, default))
            && Throws<ArgumentException>(() => ProcessDetailsProtocol.RestartManagerRequest(key, 1, [.. Enumerable.Repeat(new string('a', 30000), 20)])),
            "A request with no path, too many paths, an invalid path or a process in its key was built.");
    }

    private static byte[] Header(byte[] request, uint state, uint rows, uint flags, int payload, uint error = 0)
    {
        var header = new byte[ProcessDetailsProtocol.ResponseHeaderBytes];
        request.AsSpan(0, 8).CopyTo(header); request.AsSpan(16, 40).CopyTo(header.AsSpan(16));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)payload); BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), state);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(56), error); BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(68), rows);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(72), flags);
        return header;
    }

    private sealed class Writer
    {
        private readonly List<byte> bytes = [];
        internal Writer UInt(uint value) { var part = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(part, value); bytes.AddRange(part); return this; }
        internal Writer ULong(ulong value) { var part = new byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(part, value); bytes.AddRange(part); return this; }
        internal Writer Text(string value) { bytes.AddRange(Encoding.Unicode.GetBytes(value)); return this; }
        internal byte[] ToArray() => [.. bytes];
    }

    private static void Answers()
    {
        var key = new ProcessKey(Boot, 0, GenerationKind.SequenceNumber, 0);
        var request = ProcessDetailsProtocol.RestartManagerRequest(key, 9, [@"X:\data\a.txt"]);
        byte[] Rows(uint kind, ulong generation, uint reserved = 0) => new Writer()
            .UInt(100).UInt(kind).ULong(generation).ULong(111).UInt(1).UInt(1).UInt(2).UInt(1).UInt(9).UInt(5).UInt(0).UInt(reserved).Text("alpha.exe").Text("Alpha")
            .UInt(300).UInt(0).ULong(0).ULong(555).UInt(3).UInt(1).UInt(0).UInt(0).UInt(0).UInt(13).UInt(5).UInt(0).Text("Gamma Service").Text("gamma").ToArray();
        var payload = Rows(2, 7);
        var answer = ProcessDetailsProtocol.Response(Header(request, 0, 2, 1, payload.Length), payload, request, null);
        Require(answer.Command == ProcessDetailsCommand.RestartManager && answer.State == ProcessDetailsState.Ok && answer.PartialMetrics && answer.RestartManager.Length == 2
            && answer.RestartManager[0] == new RestartManagerProcess(Key(100, 7), 111, 1, 1, 2, true, "alpha.exe", "Alpha", "")
            && answer.RestartManager[1] == new RestartManagerProcess(new(Boot, 300, GenerationKind.Missing, 0), 555, 3, 1, 0, false, "", "Gamma Service", "gamma"),
            "The Restart Manager answer was read into other processes than it lists.");
        Require(ProcessDetailsProtocol.Response(Header(request, 1, 0, 0, 0, 5), [], request, null) is { State: ProcessDetailsState.AccessDenied, Error: 5, RestartManager.Length: 0 },
            "A refused Restart Manager batch was not read as a failure without rows.");
        Require(Throws<InvalidDataException>(() => ProcessDetailsProtocol.Response(Header(request, 0, 2, 1, payload.Length), Rows(3, 7), request, null))
            && Throws<InvalidDataException>(() => ProcessDetailsProtocol.Response(Header(request, 0, 2, 1, payload.Length), Rows(2, 0), request, null))
            && Throws<InvalidDataException>(() => ProcessDetailsProtocol.Response(Header(request, 0, 2, 1, payload.Length), Rows(2, 7, 1), request, null))
            && Throws<InvalidDataException>(() => ProcessDetailsProtocol.Response(Header(request, 0, 1, 1, payload.Length), payload, request, null))
            && Throws<InvalidDataException>(() => ProcessDetailsProtocol.Response(Header(request, 0, 2, 4, payload.Length), payload, request, null))
            && Throws<InvalidDataException>(() => ProcessDetailsProtocol.Response(Header(request, 1, 2, 0, payload.Length), payload, request, null)),
            "A malformed Restart Manager answer was accepted.");

        var scan = ProcessDetailsProtocol.FileUsersRequest(key, 10, [@"X:\data\a.txt", @"X:\data"], 0, default);
        const string name = "alpha.exe", path = @"\Device\Volume1\data\a.txt";
        Writer Progress(uint phase, uint flags = 0) => new Writer().UInt(phase).UInt(flags).UInt(500).UInt(90).ULong(0x40).ULong(1234)
            .UInt(41).UInt(7).UInt(900).UInt(3).UInt(12).UInt(5).UInt(1).UInt(2);
        byte[] Frame(uint phase, uint match = 9, uint target = 0, uint print = 3, uint flags = 3, ulong handle = 0x40) => Progress(phase, flags)
            .UInt(100).UInt(2).ULong(7).ULong(handle).UInt(0x120089).UInt(37).UInt(match).UInt(target).UInt((uint)name.Length).UInt((uint)path.Length)
            .UInt(print).UInt(0).ULong(0xaabb).ULong(1).ULong(0).Text(name).Text(path).ToArray();
        var frame = Frame(2);
        var read = ProcessDetailsProtocol.ReadFileUsersFrame(Header(scan, 0, 1, 4, frame.Length), frame, scan);
        Require(read is { State: ProcessDetailsState.Ok, Last: false, Phase: 2, Flags: 3, HelperMs: 1234, ProcessesTotal: 90, ProcessesDone: 41, ProcessesDenied: 7,
            HandlesExamined: 900, HandlesUnread: 3, ProcessHandles: 12, ProcessHandleIndex: 5, TargetsMissing: 1, TargetsUnopened: 2 }
            && read.Position == new FileUsersPosition(500, 0x40), "A frame of the scan was read with another position or other counters.");
        Require(read.Rows.Length == 1 && read.Rows[0] == new FileUserHandle(Key(100, 7), name, 0x40, 0x120089, 37, 9, 0, path, new(3, 0, 0xaabb, 1, 0)),
            "A finding of the scan was read as another handle.");
        var last = Progress(3).ToArray();
        Require(ProcessDetailsProtocol.ReadFileUsersFrame(Header(scan, 0, 0, 0, last.Length), last, scan) is { Last: true, Phase: 3, Rows.Length: 0 },
            "The last frame of a scan was not recognized.");
        Require(ProcessDetailsProtocol.ReadFileUsersFrame(Header(scan, 6, 0, 0, 0, 122), [], scan) is { State: ProcessDetailsState.LimitExceeded, Last: true, Error: 122 },
            "A scan that failed was not read as its last frame.");

        // The end of a scan whose findings waited for a slow reader: they fill several frames, and only the final one says finished.
        var ending = new MemoryStream();
        foreach (var (phase, more, handle) in new[] { (2u, 4u, 0x40ul), (2u, 4u, 0x44ul), (3u, 0u, 0x48ul) }) {
            var part = Frame(phase, handle: handle);
            ending.Write(Header(scan, 0, 1, more, part.Length)); ending.Write(part);
        }
        ending.Position = 0;
        var handles = new List<ulong>(); int frames = 0; bool finished = false;
        while (!finished) {
            var next = DetailsSession.ReadFrameAsync(ending, scan).GetAwaiter().GetResult();
            ++frames; finished = next.Last;
            Require(next.Last == (next.Phase == 3), "A frame that is not the last one says finished, or the last one does not.");
            foreach (var row in next.Rows) handles.Add(row.Handle);
        }
        Require(frames == 3 && ending.Position == ending.Length && handles.SequenceEqual([0x40ul, 0x44ul, 0x48ul]),
            "Findings that waited for the end of a scan were lost, or the scan ended before its final frame.");
        Require(Throws<InvalidDataException>(() => ProcessDetailsProtocol.ReadFileUsersFrame(Header(scan, 0, 1, 4, frame.Length), Frame(3), scan))
            && Throws<InvalidDataException>(() => ProcessDetailsProtocol.ReadFileUsersFrame(Header(scan, 0, 1, 0, frame.Length), Frame(1), scan)),
            "A frame that says finished before the last one, or a last one that does not, was accepted.");
        Require(Throws<InvalidDataException>(() => ProcessDetailsProtocol.ReadFileUsersFrame(Header(scan, 0, 1, 0, frame.Length), frame, scan))
            && Throws<InvalidDataException>(() => ProcessDetailsProtocol.ReadFileUsersFrame(Header(scan, 0, 0, 4, last.Length), last, scan))
            && Throws<InvalidDataException>(() => ProcessDetailsProtocol.ReadFileUsersFrame(Header(scan, 0, 1, 4, frame.Length), Frame(2, 0), scan))
            && Throws<InvalidDataException>(() => ProcessDetailsProtocol.ReadFileUsersFrame(Header(scan, 0, 1, 4, frame.Length), Frame(2, 16), scan))
            && Throws<InvalidDataException>(() => ProcessDetailsProtocol.ReadFileUsersFrame(Header(scan, 0, 1, 4, frame.Length), Frame(2, 9, 2), scan))
            && Throws<InvalidDataException>(() => ProcessDetailsProtocol.ReadFileUsersFrame(Header(scan, 0, 1, 4, frame.Length), Frame(2, 9, 0, 1), scan))
            && Throws<InvalidDataException>(() => ProcessDetailsProtocol.ReadFileUsersFrame(Header(scan, 0, 1, 4, frame.Length), Frame(2, 9, 0, 3, 8), scan))
            && Throws<InvalidDataException>(() => ProcessDetailsProtocol.ReadFileUsersFrame(Header(scan, 0, 2, 4, frame.Length), frame, scan))
            && Throws<InvalidDataException>(() => ProcessDetailsProtocol.ReadFileUsersFrame(Header(scan, 0, 0, 4, 8), new byte[8], scan))
            && Throws<InvalidDataException>(() => ProcessDetailsProtocol.ReadFileUsersFrame(Header(scan, 6, 0, 4, 0), [], scan))
            && Throws<InvalidDataException>(() => ProcessDetailsProtocol.ReadFileUsersFrame(Header(request, 0, 0, 0, last.Length), last, request))
            && Throws<InvalidDataException>(() => ProcessDetailsProtocol.Response(Header(scan, 0, 0, 0, last.Length), last, scan, null)),
            "A malformed frame of the scan was accepted.");
    }

    private static void Outcome()
    {
        var file = new FileUsersPlan([@"X:\data\a.txt"], [@"X:\data\a.txt"], false, false, 0, 0, 0);
        var folder = new FileUsersPlan([@"X:\data"], [@"X:\data\a.txt"], false, true, 0, 0, 0);
        var done = new FileUsersOutcome { Plan = file, ManagerFiles = 1, ScanFinished = true, ProcessesTotal = 90, ProcessesDone = 90, Finished = true };
        Require(done.Complete && done.PartialNotes(false).Length == 0 && FileUsersText.Status(done, 0, file.Roots) == Loc.T("Nic to nepoužívá."),
            "A complete search with no finding does not say that nothing uses the file.");
        // The Restart Manager knows the users of a file across all accounts, so processes the scan could not open do not make the answer partial.
        Require((done with { ProcessesDenied = 5 }).Complete, "A file the Restart Manager answered for was reported as partial.");
        var refused = done with { Plan = folder, ProcessesDenied = 5 };
        Require(!refused.Complete && FileUsersText.Status(refused, 0, folder.Roots) == Loc.T("Nic se nenašlo, ale hledání nebylo úplné.")
            && refused.PartialNotes(false).SequenceEqual([Loc.F("Bez práv správce nešly přečíst procesy jiných uživatelů a systému ({0}).", 5)])
            && refused.PartialNotes(true).SequenceEqual([Loc.F("Chráněné procesy systému nešly přečíst ({0}).", 5)]),
            "A folder whose scan could not read every process claims that nothing uses it, or does not say what could not be read.");
        Require(!(done with { ManagerFailed = 1, ManagerFiles = 0, HandlesSkipped = 2 }).Complete
            && (done with { ManagerFailed = 1, ManagerFiles = 0, HandlesSkipped = 2 }).PartialNotes(false).Contains(Loc.F("Přeskočené zaseknuté handly: {0}.", 2))
            && (done with { ManagerFailed = 1, ManagerFiles = 0 }).Complete, "Skipped handles or a refused Restart Manager file changed the completeness the wrong way.");
        Require(!(done with { Cancelled = true }).Complete && !(done with { TimeLimit = true }).Complete && !(done with { Error = "x" }).Complete
            && (done with { TimeLimit = true }).PartialNotes(false).Contains(Loc.T("Hledání dosáhlo časového limitu 2 minut.")),
            "A search that was cancelled, timed out or failed counts as complete.");
        var missing = new FileUsersOutcome { Plan = new([@"X:\missing"], [], false, false, 0, 1, 0), Finished = true };
        Require(missing.NothingToSearch && missing.Complete && FileUsersText.Status(missing, 0, missing.Plan.Roots) == Loc.F("Cesta neexistuje: {0}", @"X:\missing"),
            "A path that does not exist is not answered as such.");
        var user = new FileUser(Key(100, 7), "alpha.exe", FileUserSource.RestartManager | FileUserSource.Handle,
            new(Key(100, 7), 111, 3, 1, 0, false, "alpha.exe", "Alpha", "alpha"), [Handle(Key(100, 7), "alpha.exe", 0x40, FileUserHandle.MatchPath | FileUserHandle.MatchWorkingDirectory) with { Display = @"X:\data" }]);
        var row = new GlobalObjectSearchResult(user, DateTimeOffset.UnixEpoch);
        Require(row.HandleText == "0x40" && row.ObjectText == Loc.T("Restart Manager i handle") + " · " + Loc.T("pracovní složka") + @" · X:\data" && row.Owner == user.Key
            && FileUsersText.Detail(user, row.OwnerText).Contains(@"X:\data", StringComparison.Ordinal),
            "A row of the result does not show its sources, its handle and what the process holds.");
        const string shared = @"\Device\Mup\server\share\dir\a.txt";
        Require(FileUsersText.NetworkName(@"\Device\Mup\;LanmanRedirector\;Z:0000000000012345\server\share\dir\a.txt") == shared
            && FileUsersText.NetworkName(@"\device\mup\;OtherRedirector\server\share\dir\a.txt") == shared && FileUsersText.NetworkName(shared) == shared
            && FileUsersText.NetworkName(@"\Device\Mup\;LanmanRedirector") == @"\Device\Mup"
            && FileUsersText.NetworkName(@"\Device\Volume1\;data\a.txt") == @"\Device\Volume1\;data\a.txt" && FileUsersText.NetworkName("") == "",
            "A file opened through a mapped network drive is shown with the redirector and the connection in its name, or another name was changed.");
    }
}
