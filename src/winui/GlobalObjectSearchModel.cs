using System.Globalization;
using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

internal sealed record GlobalObjectSearchQuery(string Name, string Type)
{
    internal bool IsValid => Name.Trim().Length >= 2 || Type.Trim().Length >= 2;
}

public sealed class GlobalObjectSearchResult
{
    public override string ToString() => OwnerName + ", PID " + Owner.Pid + ", " + DisplayName;
    internal ProcessKey Owner { get; }
    internal string OwnerName { get; }
    internal ProcessHandleInfo Handle { get; }
    internal ProcessHandleObservation Observation { get; }
    internal string DisplayName { get; }
    internal DateTimeOffset ReceivedAt { get; }
    /// <summary>Set for a row of the file users search, which stands for a process and not for one object.</summary>
    internal FileUser? User { get; }
    internal GlobalObjectSearchResult(ProcessKey owner, string ownerName, ProcessHandleInfo handle,
        ProcessHandleObservation observation, string displayName, DateTimeOffset receivedAt)
    {
        Owner = owner; OwnerName = ownerName; Handle = handle; Observation = observation; DisplayName = displayName; ReceivedAt = receivedAt;
    }
    internal GlobalObjectSearchResult(FileUser user, DateTimeOffset receivedAt)
        : this(user.Key, user.Name, new(user.Handles.Length > 0 ? user.Handles[0].Handle : 0, 0, 0, 0),
            new(0, "File", "", SampleState.Valid, SampleState.Valid, 0, 0, ProcessHandleFingerprint.None), FileUsersText.Summary(user), receivedAt) => User = user;
    public string OwnerText => GlobalObjectSearchText.Flat(OwnerName.Length == 0 ? Loc.T("Proces") : OwnerName, 100) + " · PID " + Owner.Pid;
    public string HandleText => User is not null ? FileUsersText.Handles(User) : "0x" + Handle.Value.ToString("X", CultureInfo.InvariantCulture);
    public string TypeText => Observation.TypeState == SampleState.Valid ? Observation.Type.Length == 0 ? Loc.T("(prázdný typ)") : Observation.Type
        : Loc.F("Typ: {0}", GlobalObjectSearchText.State(Observation.TypeState));
    public string NameText => Observation.NameState != SampleState.Valid ? Loc.F("Název: {0}", GlobalObjectSearchText.State(Observation.NameState))
        : DisplayName.Length == 0 ? Loc.T("Bez názvu") : GlobalObjectSearchText.Flat(DisplayName, 200);
    /// <summary>The result as one tab-separated line for the clipboard: the process, the handles, the type when it is an object, and the whole name.</summary>
    internal string CopyText => User is not null ? string.Join('\t', OwnerText, HandleText, DisplayName) : string.Join('\t', OwnerText, HandleText, TypeText, DisplayName);
    public string ObjectText => User is not null ? DisplayName : GlobalObjectSearchText.Flat(TypeText, 80) + " · " + NameText;
}

internal sealed record GlobalObjectSearchProgress(int TotalOwners, int ExaminedOwners, int SearchedOwners, int UnavailableOwners,
    int EndedOwners, int LimitedOwners, int ObjectsExamined, int ObjectsSkipped, int Matches, bool Partial,
    bool Finished, bool Cancelled, string CurrentOwner, string Note);

internal sealed record GlobalObjectSearchBatch(GlobalObjectSearchResult[] Results, GlobalObjectSearchProgress Progress);

internal static class GlobalObjectSearchText
{
    internal static string Flat(string value, int maximum)
    {
        string flat = value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        int length = Math.Min(maximum, flat.Length);
        if (length < flat.Length && length > 0 && char.IsHighSurrogate(flat[length - 1])) --length;
        return length < flat.Length ? flat[..length] + "…" : flat;
    }
    internal static string State(SampleState state) => state switch {
        SampleState.Valid => Loc.T("Dostupné"), SampleState.First => Loc.T("První vzorek"), SampleState.AccessDenied => Loc.T("Chybí oprávnění"),
        SampleState.Unsupported => Loc.T("Nepodporováno"), SampleState.Stale => Loc.T("Zastaralé"), SampleState.Error => Loc.T("Chyba"),
        SampleState.Gap => Loc.T("Mezera"), _ => Loc.T("Nedostupné")
    };
}
