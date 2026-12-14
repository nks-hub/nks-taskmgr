namespace NksTaskMgr.WinUI;

/// <summary>The choices of the rule dialog for a rule that is edited.</summary>
internal static class RuleEditor
{
    /// <summary>Position of a priority in the list of the dialog, where 0 is "Neměnit".</summary>
    internal static int PriorityIndex(uint priority) => priority == 0 ? 0 : Array.FindIndex(ProcessRules.Priorities, known => known.Value == priority) + 1;

    /// <summary>Position of an efficiency choice in the list of the dialog, where 0 is "Neměnit".</summary>
    internal static int EfficiencyIndex(RuleEfficiency mode) => mode switch { RuleEfficiency.On => 1, RuleEfficiency.Off => 2, _ => 0 };

    /// <summary>The rule is applied to the running processes after saving when it comes from a process, the box is ticked and it was saved.</summary>
    internal static bool ApplyAfterSave(bool fromProcess, bool ticked, bool saved) => fromProcess && ticked && saved;
}

/// <summary>The jump from a process to the items of Po spuštění that start its program.</summary>
internal static class StartupJump
{
    /// <summary>The text for the search of Po spuštění: the file name of the image, which every command line of the item contains.</summary>
    internal static string Query(string imagePath) => Path.GetFileName(imagePath.TrimEnd('\\', '/'));
}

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
