using NksTaskMgr.Native;

namespace NksTaskMgr.WinUI;

/// <summary>What the Name cell of the process table reads: the file name alone, or the file description followed by the file name.</summary>
internal enum ProcessNameMode { File, Description }

/// <summary>
/// The name mode of the process table and the texts derived from it. The description comes from the facts
/// <see cref="ProcessQueries"/> reads off the UI thread, so every text here also works while it is still missing.
/// </summary>
internal static class ProcessNames
{
    private static ProcessNameMode mode = ProcessNameMode.Description;

    /// <summary>The mode in use; setting another one raises <see cref="Changed"/> on the calling thread, which must be the UI thread.</summary>
    internal static ProcessNameMode Mode {
        get => mode;
        set { if (mode == value) return; mode = value; Changed?.Invoke(); }
    }
    internal static event Action? Changed;

    /// <summary>Session value "name": "file" or "description".</summary>
    internal static string Text(ProcessNameMode value) => value == ProcessNameMode.File ? "file" : "description";

    /// <summary>Reads the session value; a missing or unknown one gives the default, description and file.</summary>
    internal static ProcessNameMode Parse(string? text) => text == "file" ? ProcessNameMode.File : ProcessNameMode.Description;

    /// <summary>Description to show before the file name: empty in file mode, while it is not read yet and when it only repeats the file name.</summary>
    internal static string Description(ProcessNameMode mode, string file, string? description) =>
        mode != ProcessNameMode.Description || string.IsNullOrEmpty(description) || string.Equals(description, file, StringComparison.OrdinalIgnoreCase) ? "" : description;

    /// <summary>Space between the description and the file name in the cell.</summary>
    internal const string Gap = "  ";

    /// <summary>Whole text of the Name cell; <paramref name="file"/> already carries the state suffix.</summary>
    internal static string Label(string description, string file) => description.Length > 0 ? description + Gap + file : file;

    /// <summary>Name read by a screen reader: description, file name with its state, PID.</summary>
    internal static string Accessible(string description, string file, string pid) => (description.Length > 0 ? description + ", " : "") + file + ", PID " + pid;

    /// <summary>Tooltip of the Name cell: the untrimmed name above the note when a description is shown, the note alone otherwise.</summary>
    internal static string Tip(string description, string file, string note) => description.Length > 0 ? description + " · " + file + "\n" + note : note;

    /// <summary>Search over the description, the file name and the PID; the texts ignore case.</summary>
    internal static bool Matches(string description, string file, string pid, string query) => file.Contains(query, StringComparison.OrdinalIgnoreCase)
        || description.Contains(query, StringComparison.OrdinalIgnoreCase) || pid.Contains(query, StringComparison.Ordinal);

    /// <summary>The text the Name cell starts with: the description where one is shown, else the file name. Sorting and typing to jump follow it.</summary>
    internal static string Leading(string description, string file) => description.Length > 0 ? description : file;

    /// <summary>Order of the Name column: by the description where one is shown, else by the file name; equal texts fall back to the file name.</summary>
    internal static int Compare(string descriptionA, string fileA, string descriptionB, string fileB)
    {
        int order = StringComparer.OrdinalIgnoreCase.Compare(Leading(descriptionA, fileA), Leading(descriptionB, fileB));
        return order != 0 ? order : StringComparer.OrdinalIgnoreCase.Compare(fileA, fileB);
    }

    internal static unsafe void Check()
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
        const ProcessNameMode file = ProcessNameMode.File, described = ProcessNameMode.Description;
        Require(Parse("file") == file && Parse("description") == described && Parse(null) == described && Parse("") == described
            && Parse("FILE") == described && Parse("1") == described && Parse(Text(file)) == file && Parse(Text(described)) == described,
            "The name mode did not survive the session or an unknown value did not give the default.");
        Require(Parse(SessionState.Parse(["view=processes", "name=file"]).GetValueOrDefault("name")) == file
            && Parse(SessionState.Parse(["name=both"]).GetValueOrDefault("name")) == described
            && Parse(SessionState.Parse(["view=processes"]).GetValueOrDefault("name")) == described, "The session key of the name mode was not read.");
        Require(Description(file, "editor.exe", "Text Editor") == "" && Description(described, "editor.exe", "Text Editor") == "Text Editor"
            && Description(described, "editor.exe", null) == "" && Description(described, "editor.exe", "") == ""
            && Description(described, "editor.exe", "EDITOR.EXE") == "", "A description was shown in file mode, before it was read or as a copy of the file name.");
        Require(Label("Text Editor", "editor.exe") == "Text Editor  editor.exe" && Label("", "editor.exe · stav") == "editor.exe · stav"
            && Accessible("Text Editor", "editor.exe", "42") == "Text Editor, editor.exe, PID 42" && Accessible("", "editor.exe", "42") == "editor.exe, PID 42"
            && Tip("Text Editor", "editor.exe", "PID 42") == "Text Editor · editor.exe\nPID 42" && Tip("", "editor.exe", "PID 42") == "PID 42",
            "The name cell, its accessible name or its tooltip were not composed from the description and the file name.");
        Require(Matches("Text Editor", "editor.exe", "4242", "text ed") && Matches("Text Editor", "editor.exe", "4242", "EDITOR.E")
            && Matches("Text Editor", "editor.exe", "4242", "424") && !Matches("Text Editor", "editor.exe", "4242", "word")
            && !Matches("", "editor.exe", "4242", "text") && Matches("", "editor.exe", "4242", ""), "Search did not match the description, the file name or the PID.");
        Require(Compare("Alpha", "zeta.exe", "", "beta.exe") < 0 && Compare("", "beta.exe", "Alpha", "zeta.exe") > 0 && Compare("Same", "a.exe", "same", "b.exe") < 0
            && Compare("", "a.exe", "", "A.EXE") == 0 && Compare("", "tool.exe", "Tool.exe helper", "x.exe") < 0, "Names were not ordered by description with the file name as fallback.");
        Require(Leading("Text Editor", "editor.exe") == "Text Editor" && Leading("", "editor.exe") == "editor.exe", "The name cell did not start with the description it shows.");

        // Rows read the mode themselves, so both modes are tried without telling the window.
        var saved = mode;
        try {
            var row = new ProcessRow(new ProcessKey(new(1, 2), 42, GenerationKind.CreationTime, 7));
            fixed (char* name = "example.exe")
                row.Update(new ProcessInfo { Pid = 42, Generation = 7, GenerationKind = GenerationKind.CreationTime, Name = new String16 { Data = name, Length = 11 } }, false);
            int notified = 0;
            row.PropertyChanged += (_, args) => { if (args.PropertyName is nameof(ProcessRow.DisplayName) or nameof(ProcessRow.AccessibleName)) ++notified; };
            mode = described;
            Require(row.Description == "" && row.LabelText == "example.exe" && row.AccessibleName == "example.exe, PID 42" && row.NameTip == row.Note,
                "A process whose description is not read yet did not show its file name alone.");
            Require(row.SetQueried(new ProcessFacts.Facts(null, "Example Tool", "", "", "", ""), null, true) && notified == 2
                && row.Description == "Example Tool" && row.LabelText == "Example Tool  example.exe" && row.AccessibleName == "Example Tool, example.exe, PID 42"
                && row.NameTip == "Example Tool · example.exe\n" + row.Note, "A read description did not reach the name cell texts or did not announce the change.");
            mode = file;
            Require(row.Description == "" && row.LabelText == "example.exe" && row.AccessibleName == "example.exe, PID 42" && row.NameTip == row.Note,
                "File mode still showed the description.");
            Require(row.SetQueried(new ProcessFacts.Facts(null, "", "", "", "", ""), null, true) && notified == 2, "File mode announced a name change for a description it does not show.");

            // The fixture frame is applied before the model follows the name mode, so it never asks ProcessQueries about invented processes.
            mode = described;
            using var model = new MonitorModel();
            fixed (char* zeta = "zeta.exe", alpha = "alpha.exe", midway = "midway.exe") {
                var first = WinUiChecks.Process(910010, 1000, 1); first.Name = new String16 { Data = zeta, Length = 8 };
                var second = WinUiChecks.Process(910011, 1001, 1); second.Name = new String16 { Data = alpha, Length = 9 };
                var third = WinUiChecks.Process(910012, 1002, 1); third.Name = new String16 { Data = midway, Length = 10 };
                WinUiChecks.ApplyProcesses(model, first, second, third);
            }
            ProcessRow Row(uint pid) => model.Processes.Single(item => item.Key.Pid == pid);
            uint[] Visible() => model.VisibleProcesses.Select(item => item.Key.Pid).ToArray();
            Row(910010).SetQueried(new ProcessFacts.Facts(null, "Apple Tool", "", "", "", ""), null, false);
            Row(910011).SetQueried(new ProcessFacts.Facts(null, "Zebra Tool", "", "", "", ""), null, false);
            Require(Visible() is [910011, 910012, 910010], "A model that does not follow the name mode did not sort by file name.");
            model.SetQuery("tool");
            Require(Visible().Length == 0, "A model that does not follow the name mode searched the descriptions.");
            model.SetQuery(""); model.SetNameDescriptions(true);
            Require(Visible() is [910010, 910012, 910011], "The name sort did not use the description with the file name as fallback for a row not read yet.");
            model.SetQuery("TOOL");
            Require(Visible() is [910010, 910011], "Search did not match the description.");
            model.SetQuery("ZETA");
            Require(Visible() is [910010], "Search stopped matching the file name of a described process.");
            model.SetQuery("910012");
            Require(Visible() is [910012], "Search stopped matching the PID.");
            model.SetQuery(""); model.SetNameDescriptions(false);
            Require(Visible() is [910011, 910012, 910010], "Leaving the description mode did not restore the file name order.");
        } finally { mode = saved; }
    }
}
