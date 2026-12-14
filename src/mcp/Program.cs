namespace NksTaskMgr.Mcp;

/// <summary>
/// <c>nks-taskmgr-mcp.exe</c>: a read-only Model Context Protocol server that an AI client starts and talks to over standard
/// input and output. <c>--quit</c> asks the servers of this installation to stop (Setup uses it before it replaces files),
/// <c>--self-test</c> runs the built-in checks, <c>--version</c> prints the version.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 0) return Serve(null);
        switch (args[0]) {
            case "--quit" when args.Length == 1:
                McpAccess.StopRunning(Environment.ProcessPath ?? "", 8000);
                return 0;
            case "--version" when args.Length == 1:
                Console.Out.WriteLine(McpServer.Version);
                return 0;
            case "--self-test" when args.Length == 1:
                return McpSelfTest.Run();
            case "--self-test-child" when args.Length is 1 or 3:
                // The checks start the server with a folder of their own; a client never gets to choose where the permission is read.
                return Serve(args.Length == 3 && args[1] == "--data-dir" ? args[2] : null);
            default:
                Console.Error.WriteLine("Usage: nks-taskmgr-mcp [--quit | --version | --self-test]. Without an argument the server talks MCP over standard input and output.");
                return 2;
        }
    }

    private static int Serve(string? folder)
    {
        var access = McpAccess.ForUser(folder);
        using var data = new McpLiveData(access.Folder);
        var server = new McpServer(data, access, Console.OpenStandardInput(), Console.OpenStandardOutput());
        using var quit = new EventWaitHandle(false, EventResetMode.ManualReset, McpAccess.QuitEventName(Environment.ProcessPath ?? "nks-taskmgr-mcp"));
        var watcher = new Thread(() => {
            quit.WaitOne();
            lock (server.Processing) { data.Release(); Environment.Exit(0); }
        }) { IsBackground = true, Name = "stop request" };
        watcher.Start();
        using var idle = new Timer(_ => { lock (server.Processing) data.ReleaseIfIdle(McpLiveData.IdleMilliseconds); }, null, 10_000, 10_000);
        return server.Run();
    }
}
