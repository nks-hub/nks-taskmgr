using System.Globalization;
using System.Runtime.InteropServices;

namespace NksTaskMgr.WinUI;

/// <summary>What the system dialog ended with: a path, nothing when the user cancelled it, or why it could not be used.</summary>
internal readonly record struct FilePathChoice(string? Path, string Error)
{
    internal bool Failed => Error.Length > 0;
}

/// <summary>
/// The system open dialog for one file, asked not to validate the choice. The pickers of the Windows App SDK open the
/// chosen file to validate it, so they never return a file that another process holds without sharing, and that is the
/// file a search for its users is about. The dialog is used through raw calls of IFileOpenDialog, which need nothing
/// of the runtime's COM interop that Native AOT leaves out; every interface taken here is released on every path.
///
/// One dialog runs on one thread of its own, in a single-threaded apartment, and the thread ends with the dialog. The
/// thread of the window neither waits for it nor runs a message loop inside a call: it awaits the task. While the
/// dialog is open it disables its owner like any modal dialog, and it closes with the owner.
/// </summary>
internal static unsafe partial class FilePathDialog
{
    internal const uint NoChangeDirectory = 0x8, PickFolders = 0x20, ForceFileSystem = 0x40, NoValidate = 0x100, AllowMultiSelect = 0x200,
        PathMustExist = 0x800, FileMustExist = 0x1000, DontAddToRecent = 0x2000000;
    internal const int Cancelled = unchecked((int)0x800704c7), Pointer = unchecked((int)0x80004003), Unexpected = unchecked((int)0x8000ffff);
    private const uint ApartmentThreaded = 0x2, DisableOle1Dde = 0x4, InProcessServer = 0x1, FileSystemPath = 0x80058000;
    private static readonly Guid DialogClass = new(0xdc1c5a9c, 0xe88a, 0x4dde, 0xa5, 0xa1, 0x60, 0xf8, 0x2a, 0x20, 0xae, 0xf7);
    private static readonly Guid DialogInterface = new(0xd57c7288, 0xd4ad, 0x4768, 0xbe, 0x02, 0x9d, 0x96, 0x95, 0x32, 0xd9, 0x60);

    /// <summary>
    /// The options of the dialog, made from the ones it starts with. Without validation a file that cannot be opened is
    /// returned like any other, and a typed name that does not exist is returned too; its folder still has to exist.
    /// </summary>
    internal static uint Options(uint initial)
        => (initial | NoValidate | ForceFileSystem | PathMustExist | DontAddToRecent | NoChangeDirectory) & ~(FileMustExist | AllowMultiSelect | PickFolders);

    /// <summary>
    /// Turns the results of the three calls that end a dialog into its choice: <paramref name="shown"/> of showing it,
    /// <paramref name="taken"/> of taking its item and <paramref name="named"/> of reading the item's path. Closing the
    /// dialog without a choice is no failure.
    /// </summary>
    internal static FilePathChoice Choice(int shown, int taken, int named, string? path)
    {
        if (shown == Cancelled) return new(null, "");
        foreach (int result in (ReadOnlySpan<int>)[shown, taken, named]) if (result < 0) return Failure(result);
        // A dialog limited to the file system always names a path; one without it has nothing to search.
        return path is { Length: > 0 } ? new(path, "") : Failure(Unexpected);
    }

    internal static FilePathChoice Failure(int result)
        => new(null, Loc.F("systémový dialog vrátil chybu 0x{0}", unchecked((uint)result).ToString("X8", CultureInfo.InvariantCulture)));

    /// <summary>
    /// Shows the dialog over <paramref name="owner"/>. The task ends with the chosen path, with null when the user
    /// cancelled the dialog, or with an <see cref="IOException"/> that says why the dialog could not be used.
    /// </summary>
    internal static Task<string?> PickFileAsync(nint owner, string title)
    {
        if (open is { IsAlive: true }) return Task.FromResult<string?>(null);
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => {
            try {
                var choice = Show(owner, title);
                if (choice.Failed) done.TrySetException(new IOException(choice.Error)); else done.TrySetResult(choice.Path);
            } catch (Exception error) { done.TrySetException(error); }
        }) { IsBackground = true, Name = "File dialog" };
        // The dialog needs a single-threaded apartment, which a thread can only get before it starts.
        if (!thread.TrySetApartmentState(ApartmentState.STA)) return Task.FromException<string?>(new IOException(Failure(Unexpected).Error));
        open = thread; thread.Start();
        return done.Task;
    }

    private static Thread? open;

    /// <summary>
    /// Cancels the dialog that is open over <paramref name="owner"/> and waits a moment for it to go. Run before the owner
    /// closes: a dialog of another thread that loses its owner under its hands takes the application down with it.
    /// </summary>
    internal static void Cancel(nint owner)
    {
        if (open is not { IsAlive: true } thread) return;
        const uint EnabledPopup = 6, Command = 0x111, CancelButton = 2;
        nint dialog = GetWindow(owner, EnabledPopup);
        if (dialog != 0 && dialog != owner) PostMessage(dialog, Command, (nint)CancelButton, 0);
        thread.Join(2000);
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetWindow(nint window, uint command);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint window, uint message, nint wide, nint data);

    private static FilePathChoice Show(nint owner, string title)
    {
        // The runtime has entered the apartment already; this call checks that it is the kind the dialog needs.
        int apartment = CoInitializeEx(0, ApartmentThreaded | DisableOle1Dde);
        if (apartment < 0) return Failure(apartment);
        nint dialog = 0, item = 0;
        try {
            int created = Create(out dialog);
            if (created < 0) return Failure(created);
            int configured = Configure(dialog, title, out _);
            if (configured < 0) return Failure(configured);
            int shown = ((delegate* unmanaged[Stdcall]<nint, nint, int>)Table(dialog)[3])(dialog, owner), taken = 0, named = 0;
            string? path = null;
            if (shown >= 0) {
                taken = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Table(dialog)[20])(dialog, &item);
                if (taken >= 0) named = PathOf(item, out path);
            }
            return Choice(shown, taken, named, path);
        } finally {
            Release(item); Release(dialog);
            CoUninitialize();
        }
    }

    /// <summary>Creates the dialog object; the caller releases it.</summary>
    internal static int Create(out nint dialog)
    {
        dialog = 0;
        Guid type = DialogClass, face = DialogInterface;
        nint created = 0;
        int result = CoCreateInstance(&type, 0, InProcessServer, &face, &created);
        if (result >= 0 && created == 0) result = Pointer;
        if (result >= 0) dialog = created;
        return result;
    }

    /// <summary>
    /// Sets the options and the title. <paramref name="applied"/> is what the dialog reports afterwards; a dialog that
    /// did not take the option against validation would keep refusing the file this dialog is for, so that is a failure.
    /// </summary>
    internal static int Configure(nint dialog, string title, out uint applied)
    {
        applied = 0;
        if (dialog == 0) return Pointer;
        uint initial = 0, set = 0;
        int result = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Table(dialog)[10])(dialog, &initial);
        if (result < 0) return result;
        result = ((delegate* unmanaged[Stdcall]<nint, uint, int>)Table(dialog)[9])(dialog, Options(initial));
        if (result < 0) return result;
        result = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Table(dialog)[10])(dialog, &set);
        if (result < 0) return result;
        applied = set;
        if ((set & (NoValidate | ForceFileSystem)) != (NoValidate | ForceFileSystem) || (set & (FileMustExist | AllowMultiSelect | PickFolders)) != 0) return Unexpected;
        fixed (char* text = title) return ((delegate* unmanaged[Stdcall]<nint, char*, int>)Table(dialog)[17])(dialog, text);
    }

    /// <summary>Reads the file system path of a shell item; the text the item allocates for it is freed here.</summary>
    internal static int PathOf(nint item, out string? path)
    {
        path = null;
        if (item == 0) return Pointer;
        nint text = 0;
        int result = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Table(item)[5])(item, FileSystemPath, &text);
        try {
            if (result >= 0 && text != 0) path = new string((char*)text);
        } finally { if (text != 0) CoTaskMemFree(text); }
        return result;
    }

    internal static void Release(nint instance)
    {
        if (instance != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Table(instance)[2])(instance);
    }

    // The methods are called by their place in the interface: IUnknown 0–2, IModalWindow::Show 3, IFileDialog
    // SetOptions 9, GetOptions 10, SetTitle 17 and GetResult 20; IShellItem::GetDisplayName 5.
    private static nint* Table(nint instance) => *(nint**)instance;

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint model);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(Guid* type, nint outer, uint context, Guid* face, nint* instance);

    [LibraryImport("ole32.dll")]
    private static partial void CoTaskMemFree(nint memory);
}
