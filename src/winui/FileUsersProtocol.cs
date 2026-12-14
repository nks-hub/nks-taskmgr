using System.Buffers.Binary;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>One frame of a file users scan: where the worker is and what it found since its last frame.</summary>
internal sealed record FileUsersFrame(ProcessDetailsState State, uint Error, int NtStatus, bool Last, uint Phase, uint Flags,
    FileUsersPosition Position, long HelperMs, int ProcessesTotal, int ProcessesDone, int ProcessesDenied, int HandlesExamined,
    int HandlesUnread, int ProcessHandles, int ProcessHandleIndex, int TargetsMissing, int TargetsUnopened, FileUserHandle[] Rows)
{
    internal const uint CensusPartial = 1, RowLimit = 2, TypeUnknown = 4;
}

internal static partial class ProcessDetailsProtocol
{
    internal const int MaximumPathListBytes = 1024 * 1024, MaximumRestartManagerFiles = 500, MaximumFileUserTargets = 256;
    private const uint MoreFrames = 4, FileUsersProgressBytes = 64;
    private const int FileUsersRequestBytes = 24;

    /// <summary>The files of one Restart Manager session, at most 500 of them and 1 MiB of text.</summary>
    internal static byte[] RestartManagerRequest(ProcessKey key, ulong requestId, IReadOnlyList<string> files)
    {
        if (files.Count is 0 or > MaximumRestartManagerFiles) throw new ArgumentException(Loc.T("Seznam cest je prázdný nebo příliš dlouhý."), nameof(files));
        var bytes = PathList(ProcessDetailsCommand.RestartManager, key, requestId, 4, files);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(56), (uint)files.Count);
        return bytes;
    }

    /// <summary>
    /// A handle scan for the targets in all processes, or in <paramref name="scopePid"/> alone. The scan continues strictly
    /// behind <paramref name="resume"/>; the default position starts it from the first process.
    /// </summary>
    internal static byte[] FileUsersRequest(ProcessKey key, ulong requestId, IReadOnlyList<string> targets, uint scopePid, FileUsersPosition resume)
    {
        if (targets.Count is 0 or > MaximumFileUserTargets) throw new ArgumentException(Loc.T("Seznam cest je prázdný nebo příliš dlouhý."), nameof(targets));
        var bytes = PathList(ProcessDetailsCommand.FileUsers, key, requestId, FileUsersRequestBytes, targets);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(56), (uint)targets.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(60), scopePid);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(64), resume.Pid);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(72), resume.Handle);
        return bytes;
    }

    private static byte[] PathList(ProcessDetailsCommand command, ProcessKey key, ulong requestId, int prefix, IReadOnlyList<string> paths)
    {
        if (key.Boot.IsEmpty || key.Kind is not (GenerationKind.CreationTime or GenerationKind.SequenceNumber) || key.Pid != 0 || key.Generation != 0)
            throw new ArgumentException(Loc.T("Proces nemá ověřitelnou identitu."), nameof(key));
        long payload = prefix;
        foreach (string path in paths) {
            if (path.Length is 0 or > 32767 || path.Contains('\0')) throw new ArgumentException(Loc.T("Cesta souboru obsahuje neplatný Unicode text."), nameof(paths));
            payload += 4 + path.Length * 2;
        }
        if (payload > MaximumPathListBytes) throw new ArgumentException(Loc.T("Seznam cest je prázdný nebo příliš dlouhý."), nameof(paths));
        var bytes = new byte[56 + (int)payload];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6), (ushort)command);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), (uint)payload);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(16), requestId);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(24), key.Boot.Low);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(32), key.Boot.High);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(44), (uint)key.Kind);
        int offset = 56 + prefix;
        foreach (string path in paths) {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), (uint)path.Length); offset += 4;
            try { offset += Utf16.GetBytes(path, bytes.AsSpan(offset)); }
            catch (System.Text.EncoderFallbackException error) { throw new ArgumentException(Loc.T("Cesta souboru obsahuje neplatný Unicode text."), nameof(paths), error); }
        }
        return bytes;
    }

    private static ProcessDetailsSnapshot ReadRestartManager(ReadOnlySpan<byte> header, ReadOnlySpan<byte> payload)
    {
        var state = (ProcessDetailsState)UInt(header, 12);
        var result = new ProcessDetailsSnapshot(ProcessDetailsCommand.RestartManager, state, UInt(header, 56), Int(header, 60),
            (ProcessArchitecture)UInt(header, 64), (UInt(header, 72) & 1) != 0, [], [], null, DateTimeOffset.UtcNow);
        if (state != ProcessDetailsState.Ok) return result;
        var boot = new BootIdentifier(ULong(header, 24), ULong(header, 32));
        var rows = new RestartManagerProcess[checked((int)UInt(header, 68))];
        int offset = 0;
        for (int i = 0; i < rows.Length; ++i) {
            var row = Take(payload, ref offset, 56);
            uint pid = UInt(row, 0), kind = UInt(row, 4), restartable = UInt(row, 36); ulong generation = ULong(row, 8);
            if (pid == 0 || kind > 2 || kind == 0 != (generation == 0) || restartable > 1 || UInt(row, 52) != 0)
                throw Invalid(Loc.T("Neplatný záznam Restart Manageru."));
            string name = Text(payload, ref offset, UInt(row, 40)), application = Text(payload, ref offset, UInt(row, 44));
            rows[i] = new(new(boot, pid, (GenerationKind)kind, generation), ULong(row, 16), UInt(row, 24), UInt(row, 28), UInt(row, 32),
                restartable == 1, name, application, Text(payload, ref offset, UInt(row, 48)));
        }
        if (offset != payload.Length) throw Invalid(Loc.T("Výsledek obsahuje data mimo rámec."));
        return result with { RestartManager = rows };
    }

    /// <summary>
    /// Reads one frame of a file users scan. The phase says finished in the last frame of a scan and in no other, so
    /// a frame that disagrees with itself is refused. A frame that reports a failure is the last one and carries no data.
    /// </summary>
    internal static FileUsersFrame ReadFileUsersFrame(ReadOnlySpan<byte> header, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> request)
    {
        if (PayloadLength(header, request) != payload.Length) throw Invalid(Loc.T("Neúplný výsledek pracovníka."));
        if ((ProcessDetailsCommand)BinaryPrimitives.ReadUInt16LittleEndian(header[6..]) != ProcessDetailsCommand.FileUsers || request.Length < 56 + FileUsersRequestBytes)
            throw Invalid(Loc.T("Pracovník vrátil neplatnou hlavičku nebo jiný proces."));
        var state = (ProcessDetailsState)UInt(header, 12);
        if (state != ProcessDetailsState.Ok)
            return new(state, UInt(header, 56), Int(header, 60), true, 0, 0, default, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, []);
        bool last = (UInt(header, 72) & MoreFrames) == 0;
        int offset = 0;
        var progress = Take(payload, ref offset, (int)FileUsersProgressBytes);
        uint phase = UInt(progress, 0), flags = UInt(progress, 4); ulong helperMs = ULong(progress, 24);
        if (phase is < 1 or > 3 || (flags & ~7u) != 0 || last != (phase == 3) || helperMs > long.MaxValue)
            throw Invalid(Loc.T("Neplatný průběh hledání."));
        static int Count(ReadOnlySpan<byte> value, int at) => UInt(value, at) <= int.MaxValue ? (int)UInt(value, at) : throw Invalid(Loc.T("Neplatný průběh hledání."));
        var boot = new BootIdentifier(ULong(header, 24), ULong(header, 32));
        uint targets = UInt(request, 56);
        var rows = new FileUserHandle[checked((int)UInt(header, 68))];
        for (int i = 0; i < rows.Length; ++i) {
            var row = Take(payload, ref offset, 80);
            uint pid = UInt(row, 0), kind = UInt(row, 4), match = UInt(row, 32), target = UInt(row, 36); ulong generation = ULong(row, 8), handle = ULong(row, 16);
            var print = new ProcessHandleFingerprint(UInt(row, 48), UInt(row, 52), ULong(row, 56), ULong(row, 64), ULong(row, 72));
            if (pid == 0 || kind is not (1 or 2) || generation == 0 || handle == 0 || match == 0 || (match & ~15u) != 0 || target >= targets
                || print.Kind is not (0 or 3) || !FingerprintValid(print, "File"))
                throw Invalid(Loc.T("Neplatný nález hledání."));
            string name = Text(payload, ref offset, UInt(row, 40));
            rows[i] = new(new(boot, pid, (GenerationKind)kind, generation), name, handle, UInt(row, 24), UInt(row, 28), match, (int)target,
                Text(payload, ref offset, UInt(row, 44)), print);
        }
        if (offset != payload.Length) throw Invalid(Loc.T("Výsledek obsahuje data mimo rámec."));
        return new(state, 0, 0, last, phase, flags, new(UInt(progress, 8), ULong(progress, 16)), (long)helperMs, Count(progress, 12), Count(progress, 32),
            Count(progress, 36), Count(progress, 40), Count(progress, 44), Count(progress, 48), Count(progress, 52), Count(progress, 56), Count(progress, 60), rows);
    }
}

internal sealed partial class DetailsSession
{
    /// <summary>Starts a one-shot worker for a request that is answered with several frames and returns the stream they arrive on.</summary>
    internal async Task<Stream> BeginFramesAsync(ulong requestId, byte[] request, CancellationToken cancellation)
    {
        var process = await GetProcessAsync(requestId, false, cancellation).ConfigureAwait(false);
        var input = process.StandardInput.BaseStream;
        await input.WriteAsync(request, cancellation).ConfigureAwait(false);
        await input.FlushAsync(cancellation).ConfigureAwait(false);
        // The worker takes the end of its input for the end of the request.
        process.StandardInput.Close();
        return process.StandardOutput.BaseStream;
    }

    /// <summary>
    /// Reads the next frame. A read from the worker's pipe cannot be cancelled; it ends when the worker writes or ends,
    /// so the caller ends the worker to give up a frame that does not come.
    /// </summary>
    internal static async Task<FileUsersFrame> ReadFrameAsync(Stream output, byte[] request)
    {
        var header = new byte[ProcessDetailsProtocol.ResponseHeaderBytes];
        await output.ReadExactlyAsync(header).ConfigureAwait(false);
        var payload = new byte[ProcessDetailsProtocol.PayloadLength(header, request)];
        await output.ReadExactlyAsync(payload).ConfigureAwait(false);
        return ProcessDetailsProtocol.ReadFileUsersFrame(header, payload, request);
    }
}
