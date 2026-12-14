namespace NksTaskMgr.WinUI;

/// <summary>The jump from a process to the services it hosts.</summary>
internal static class ServiceJump
{
    /// <summary>The command is offered unless the list of services is known and the process hosts none of them.</summary>
    internal static bool Allowed(bool servicesLoaded, string hostedNames) => !servicesLoaded || hostedNames.Length > 0;

    /// <summary>The service to select after the jump: the first listed one that the process hosts.</summary>
    internal static string? Pick(IEnumerable<(string Name, uint Pid)> listed, uint pid)
    {
        foreach (var (name, reported) in listed) if (reported == pid && pid != 0) return name;
        return null;
    }
}
