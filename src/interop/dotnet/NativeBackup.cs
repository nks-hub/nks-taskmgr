using System.Runtime.InteropServices;

namespace NksTaskMgr.Native;

public enum BackupKind : uint { StartupRegistry = 1, StartupFile = 2, Service = 3 }
/// <summary>
/// Why a service is not deleted: a driver, one of the essential Windows services, a program in the Windows folder, a per-user service, a
/// configuration that could not be read whole (the call then also returns the Windows error), or a service key larger than a backup keeps.
/// </summary>
public enum ServiceRefusal : uint { None, Driver, Essential, WindowsBinary, UserService, Unreadable, TooLarge }

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct BackupItemInfo
{
    public String16 File, Name, Detail, Created, Account;
    public uint Kind, Flags;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public unsafe struct BackupView
{
    public uint AbiVersion, ItemCount;
    public BackupItemInfo* Items;
}

/// <summary>
/// One backup of a deleted startup item or service; Created is the UTC time in ISO form, File the bare name of the backup file. Detail is what
/// a restore would start or put in place: the command line of a service, the data of a registry value, the folder of a file. MachineWide
/// marks what runs for all users.
/// </summary>
public sealed record BackupEntry(string File, string Name, string Detail, string Created, string Account, BackupKind Kind, bool MachineWide);

/// <summary>The result of a service deletion or of its dry run; Error is zero or the Windows error.</summary>
public readonly record struct ServiceDeletion(uint Error, ServiceRefusal Refusal, bool Running);

/// <summary>
/// Deleting startup items and services with a backup in %LOCALAPPDATA%\NksTaskMgr\backup, and putting a backup back. Every call reads or
/// writes files and the registry, so call it off the UI thread.
/// </summary>
public static partial class NativeBackup
{
    private const string Library = "nks-monitor.dll";
    private const uint FlagRunning = 1, FlagNeedsPassword = 1;

    /// <summary>The backups, newest first.</summary>
    public static unsafe BackupEntry[] List()
    {
        NativeMonitor.Check(ListCore(1, out var list));
        try {
            NativeMonitor.Check(GetView(list, (uint)sizeof(BackupView), out var view));
            if (view.AbiVersion != 1 || view.ItemCount > 4096 || view.ItemCount != 0 && view.Items is null) throw new NativeMonitorException(NativeResult.AbiMismatch);
            var result = new BackupEntry[view.ItemCount];
            for (int i = 0; i < result.Length; ++i) {
                var item = view.Items[i];
                if (item.Kind is < 1 or > 3) throw new NativeMonitorException(NativeResult.AbiMismatch);
                result[i] = new(item.File.Copy(), item.Name.Copy(), item.Detail.Copy(), item.Created.Copy(), item.Account.Copy(), (BackupKind)item.Kind, (item.Flags & 1) != 0);
            }
            return result;
        } finally { Release(list); }
    }

    /// <summary>Puts one backup back and removes it; returns the Windows error, zero on success. needsPassword is set for a service whose account needs its password again.</summary>
    public static uint Restore(string file, out bool needsPassword)
    {
        ArgumentException.ThrowIfNullOrEmpty(file);
        var result = RestoreCore(file, checked((uint)file.Length), out uint flags, out uint error);
        needsPassword = (flags & FlagNeedsPassword) != 0;
        if (result == NativeResult.Failed && error != 0) return error;
        NativeMonitor.Check(result);
        return 0;
    }

    /// <summary>Writes a backup of a Run, RunOnce or Startup folder item, then deletes it; returns the Windows error, zero on success.</summary>
    public static uint DeleteStartup(StartupSource source, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var result = DeleteStartupCore((uint)source, name, checked((uint)name.Length), out uint error);
        if (result == NativeResult.Failed && error != 0) return error;
        NativeMonitor.Check(result);
        return 0;
    }

    /// <summary>
    /// Writes a backup of a service, then deletes it. With <paramref name="dryRun"/> nothing changes: only the refusal and the access to
    /// the service are checked. A refused service has Error zero and a Refusal; Error 5 means the caller is not elevated.
    /// </summary>
    public static ServiceDeletion DeleteService(string name, bool dryRun)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var result = DeleteServiceCore(name, checked((uint)name.Length), dryRun ? 1 : 0, out uint refusal, out uint flags, out uint error);
        if (result == NativeResult.Failed && error != 0) return new(error, refusal <= (uint)ServiceRefusal.TooLarge ? (ServiceRefusal)refusal : ServiceRefusal.None, (flags & FlagRunning) != 0);
        NativeMonitor.Check(result);
        return new(0, refusal <= (uint)ServiceRefusal.TooLarge ? (ServiceRefusal)refusal : ServiceRefusal.None, (flags & FlagRunning) != 0);
    }

    [LibraryImport(Library, EntryPoint = "nks_backup_list")]
    private static partial NativeResult ListCore(uint version, out nint list);
    [LibraryImport(Library, EntryPoint = "nks_backup_get_view")]
    private static partial NativeResult GetView(nint list, uint size, out BackupView view);
    [LibraryImport(Library, EntryPoint = "nks_backup_release")]
    private static partial void Release(nint list);
    [LibraryImport(Library, EntryPoint = "nks_backup_restore", StringMarshalling = StringMarshalling.Utf16)]
    private static partial NativeResult RestoreCore(string file, uint length, out uint flags, out uint error);
    [LibraryImport(Library, EntryPoint = "nks_startup_delete", StringMarshalling = StringMarshalling.Utf16)]
    private static partial NativeResult DeleteStartupCore(uint source, string name, uint length, out uint error);
    [LibraryImport(Library, EntryPoint = "nks_service_delete", StringMarshalling = StringMarshalling.Utf16)]
    private static partial NativeResult DeleteServiceCore(string name, uint length, int dryRun, out uint refusal, out uint flags, out uint error);
}
