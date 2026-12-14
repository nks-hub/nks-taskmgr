using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace NksTaskMgr.Mcp;

/// <summary>
/// The permission the user gives to AI clients and the record of the last request. The application writes
/// <c>mcp-access.txt</c> (one line <c>enabled=1</c>) in the folder of its settings; the server reads it again on every
/// tool call, so turning the switch off takes effect at once and a file that is missing, damaged or too large means "off".
/// The server writes <c>mcp-last.txt</c> for the settings page: the time, the name the client gave itself and whether the
/// request was answered. A write that fails never changes an answer.
/// </summary>
internal sealed class McpAccess(string folder)
{
    internal const string PermissionFile = "mcp-access.txt", LastFile = "mcp-last.txt";
    private const int MaximumFileBytes = 4096, MaximumClientText = 80;
    private const long WriteSpacingMs = 5000;
    private long lastWriteAt = long.MinValue;
    private bool lastWriteAllowed;

    internal string Folder { get; } = folder;

    /// <summary>The settings folder of the current user, or the folder a self-test passed in.</summary>
    internal static McpAccess ForUser(string? folder = null) => new(folder ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NksTaskMgr"));

    /// <summary>True only for a small file whose line <c>enabled</c> says 1.</summary>
    internal bool Enabled()
    {
        try {
            var info = new FileInfo(Path.Combine(Folder, PermissionFile));
            if (!info.Exists || info.Length > MaximumFileBytes) return false;
            using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, true, 512);
            for (string? line = reader.ReadLine(); line is not null; line = reader.ReadLine())
                if (line.StartsWith("enabled=", StringComparison.Ordinal)) return line.AsSpan(8).Trim() is "1";
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return false;
    }

    /// <summary>Records that a client asked; at most once in five seconds unless the answer changed from the last record.</summary>
    internal void NoteRequest(string client, bool allowed)
    {
        long now = Environment.TickCount64;
        if (lastWriteAt != long.MinValue && now - lastWriteAt < WriteSpacingMs && allowed == lastWriteAllowed) return;
        lastWriteAt = now; lastWriteAllowed = allowed;
        try {
            // The folder belongs to the application; a copy that never ran has nothing to show the record in.
            if (!Directory.Exists(Folder)) return;
            string path = Path.Combine(Folder, LastFile), temporary = path + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp";
            string text = string.Create(CultureInfo.InvariantCulture, $"time={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}\nallowed={(allowed ? 1 : 0)}\nclient={CleanClient(client)}\n");
            try {
                File.WriteAllText(temporary, text, new UTF8Encoding(false));
                File.Move(temporary, path, true);
            } finally {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The client name as the settings page may show it: one line, no control characters, bounded.</summary>
    internal static string CleanClient(string value)
    {
        var builder = new StringBuilder(Math.Min(value.Length, MaximumClientText));
        foreach (char letter in value) {
            if (builder.Length >= MaximumClientText) break;
            builder.Append(char.IsControl(letter) ? ' ' : letter);
        }
        return builder.ToString().Trim();
    }

    /// <summary>Name of the event that asks the servers started from one executable to stop.</summary>
    internal static string QuitEventName(string imagePath)
    {
        ulong hash = 14695981039346656037;
        foreach (char letter in Path.GetFullPath(imagePath).ToUpperInvariant()) { hash ^= letter; hash *= 1099511628211; }
        return @"Local\NksTaskMgrMcpQuit-" + hash.ToString("x16", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Asks every server that runs from <paramref name="imagePath"/> to stop, so Setup can replace the files, and ends the ones
    /// that do not stop in time. Returns the number that were running.
    /// </summary>
    internal static int StopRunning(string imagePath, int waitMilliseconds)
    {
        string own = Path.GetFullPath(imagePath);
        var running = new List<Process>();
        try {
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(own))) {
                bool same = false;
                try { same = process.Id != Environment.ProcessId && string.Equals(process.MainModule?.FileName, own, StringComparison.OrdinalIgnoreCase); }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
                if (same) running.Add(process); else process.Dispose();
            }
            if (running.Count == 0) return 0;
            using (var quit = new EventWaitHandle(false, EventResetMode.ManualReset, QuitEventName(own))) quit.Set();
            var deadline = Stopwatch.StartNew();
            foreach (var process in running) {
                int left = (int)Math.Max(0, waitMilliseconds - deadline.ElapsedMilliseconds);
                if (!process.WaitForExit(left)) {
                    try { process.Kill(); process.WaitForExit(2000); } catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                }
            }
            return running.Count;
        } finally { foreach (var process in running) process.Dispose(); }
    }
}
