using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace NksTaskMgr.WinUI;

/// <summary>
/// What is wrong: a text shortened with an ellipsis, an element cut off by the area that holds it, a picture of the
/// window in one colour, or a part of the run that could not be audited.
/// </summary>
internal enum FindingKind { Trimmed, Cut, Blank, Failed }

internal enum LayoutGrade { Error, Note, Accepted }

/// <summary>
/// One thing the audit saw. <paramref name="Element"/> is the nearest automation id at or above the element, or the end
/// of its path in the visual tree when there is none; <paramref name="DataRow"/> says it lies in a row of a list.
/// </summary>
internal sealed record LayoutFinding(string View, string Element, string Type, string Text, FindingKind Kind, string Problem, bool DataRow = false);

/// <summary>
/// Grades the findings of a run, counts them and turns them into the lines of the result file. A finding that repeats at
/// the same stop and window size is counted once.
/// </summary>
internal sealed class LayoutReport(IReadOnlyList<LayoutException> exceptions, string language, Action<string>? sink = null)
{
    private readonly HashSet<string> seen = new(StringComparer.Ordinal);
    private readonly bool[] used = new bool[exceptions.Count];
    private readonly List<string> errors = [];

    internal IReadOnlyList<string> ErrorLines => errors;
    internal int Errors => errors.Count;
    internal int Notes { get; private set; }
    internal int Accepted { get; private set; }
    internal int Stops { get; private set; }
    internal int Failures { get; private set; }

    /// <summary>Takes the findings of one stop and returns how many new errors, notes and accepted findings it brought.</summary>
    internal (int Errors, int Notes, int Accepted) Add(IEnumerable<LayoutFinding> findings, string size)
    {
        ++Stops;
        int errorsBefore = Errors, notesBefore = Notes, acceptedBefore = Accepted;
        foreach (var finding in findings) {
            var grade = LayoutAudit.Grade(finding, exceptions, language, out int exception);
            if (exception >= 0) used[exception] = true;
            Record(grade, finding, size, exception >= 0 ? exceptions[exception].Why : null);
        }
        return (Errors - errorsBefore, Notes - notesBefore, Accepted - acceptedBefore);
    }

    /// <summary>Records a stop that could not be reached or audited; it is an error of the run.</summary>
    internal void Fail(string view, string size, string problem)
    {
        ++Failures;
        Record(LayoutGrade.Error, new LayoutFinding(view, "walk", "walk", "", FindingKind.Failed, problem), size, null);
    }

    private void Record(LayoutGrade grade, LayoutFinding finding, string size, string? why)
    {
        string key = string.Join('\t', grade, finding.View, size, finding.Element, finding.Type, finding.Text, finding.Kind,
            finding.Kind == FindingKind.Failed ? finding.Problem : "");
        if (!seen.Add(key)) return;
        string line = LayoutAudit.Line(grade, finding, size, language, why);
        if (grade == LayoutGrade.Error) errors.Add(line); else if (grade == LayoutGrade.Note) ++Notes; else ++Accepted;
        sink?.Invoke(line);
    }

    /// <summary>
    /// Ends the run and returns its last line. After a full walk an exception of this language that matched nothing
    /// becomes an error, so the table of exceptions cannot keep entries nobody needs.
    /// </summary>
    internal string Finish(bool full)
    {
        var unused = new List<string>();
        for (int i = 0; full && i < exceptions.Count; ++i) {
            var exception = exceptions[i];
            if (used[i] || !exception.Applies(language)) continue;
            unused.Add(exception.View + " " + exception.Element + " " + LayoutAudit.KindText(exception.Kind));
            Record(LayoutGrade.Error, new LayoutFinding(exception.View, exception.Element, "exception", "", exception.Kind,
                "the exception matched nothing in a full walk: " + exception.Why), "-", null);
        }
        string summary = string.Join('\t', "SUMMARY", "errors=" + Errors.ToString(CultureInfo.InvariantCulture), "notes=" + Notes.ToString(CultureInfo.InvariantCulture),
            "accepted=" + Accepted.ToString(CultureInfo.InvariantCulture), "unused=" + unused.Count.ToString(CultureInfo.InvariantCulture),
            "stops=" + Stops.ToString(CultureInfo.InvariantCulture), "unused exceptions: " + (unused.Count == 0 ? "none" : string.Join("; ", unused)));
        sink?.Invoke(summary);
        return summary;
    }
}

/// <summary>
/// Finds texts and controls that cannot be read whole in what a window shows right now: a text shortened with an ellipsis,
/// a text or control cut off by the area that holds it, and a window that draws one colour only.
/// </summary>
internal static class LayoutAudit
{
    internal const string TextType = "TextBlock";
    /// <summary>An element may leave its area by one pixel before it counts as cut off.</summary>
    private const double Tolerance = 1;
    private const string Controls = "Microsoft.UI.Xaml.Controls.";
    private const string TextBlockClass = Controls + "TextBlock", ScrollBarClass = Controls + "Primitives.ScrollBar", ToolTipClass = Controls + "ToolTip",
        ListViewItemClass = Controls + "ListViewItem", GridViewItemClass = Controls + "GridViewItem", DialogClass = Controls + "ContentDialog";
    private static readonly HashSet<string> InteractiveClasses = new(StringComparer.Ordinal) {
        Controls + "Button", Controls + "HyperlinkButton", Controls + "DropDownButton", Controls + "SplitButton", Controls + "ToggleSplitButton",
        Controls + "AppBarButton", Controls + "AppBarToggleButton", Controls + "Primitives.ToggleButton", Controls + "CheckBox", Controls + "RadioButton",
        Controls + "ToggleSwitch", Controls + "ComboBox", Controls + "TextBox", Controls + "PasswordBox", Controls + "AutoSuggestBox", Controls + "NumberBox",
        Controls + "Slider", Controls + "MenuFlyoutItem", Controls + "ToggleMenuFlyoutItem", Controls + "RadioMenuFlyoutItem", Controls + "MenuFlyoutSubItem",
        Controls + "NavigationViewItem"
    };

    private const string DataMark = "layout-data";

    private static LayoutReport? smoke;
    private static bool smokePicture = true;

    /// <summary>
    /// Marks an element outside a list that shows data the way a row of a list does: a name too long for it is shortened
    /// on purpose, and the element tells the whole of it in its tooltip.
    /// </summary>
    internal static void ShowsData(FrameworkElement element) => element.Tag = DataMark;

    /// <summary>One side of the visible area on one axis.</summary>
    private readonly record struct Span(double Low, double High)
    {
        internal static Span All => new(double.NegativeInfinity, double.PositiveInfinity);
        internal Span Meet(Span other) => new(Math.Max(Low, other.Low), Math.Min(High, other.High));
        /// <summary>True when more than a pixel of the stretch lies inside.</summary>
        internal bool Shows(double low, double high) => Math.Min(high, High) - Math.Max(low, Low) > Tolerance;
    }

    /// <summary>
    /// Where an element may be drawn, in the coordinates of the window. The hard spans are edges that nothing brings the
    /// element back from; the soft spans are the viewports of the scrolling areas above it, which scrolling moves.
    /// </summary>
    private readonly record struct Area(Span HardX, Span HardY, Span SoftX, Span SoftY, bool DataRow, bool Reported);

    internal static string KindText(FindingKind kind) => kind.ToString().ToLowerInvariant();

    /// <summary>
    /// An accepted finding stays accepted; a text that does not fit in a row of a list, or in an element marked with
    /// <see cref="ShowsData"/>, is a note; everything else is an error. <paramref name="exception"/> is the index of the exception that accepted it, or -1.
    /// </summary>
    internal static LayoutGrade Grade(LayoutFinding finding, IReadOnlyList<LayoutException> exceptions, string language, out int exception)
    {
        for (exception = 0; exception < exceptions.Count; ++exception)
            if (exceptions[exception].Covers(finding, language)) return LayoutGrade.Accepted;
        exception = -1;
        return finding.DataRow && finding.Type == TextType && finding.Kind is FindingKind.Trimmed or FindingKind.Cut ? LayoutGrade.Note : LayoutGrade.Error;
    }

    /// <summary>A line of the result file: grade, view, window size, language, element, text and reason, separated by tabs.</summary>
    internal static string Line(LayoutGrade grade, LayoutFinding finding, string size, string language, string? why) => string.Join('\t',
        grade.ToString().ToUpperInvariant(), Flat(finding.View), size, language, Flat(finding.Element), Flat(finding.Text),
        Flat(finding.Type + ": " + finding.Problem + (why is null ? "" : " · accepted: " + why)));

    /// <summary>Keeps a text on one line and in one field, and bounds its length.</summary>
    internal static string Flat(string text)
    {
        string flat = text.ReplaceLineEndings(" ").Replace('\t', ' ').Trim();
        return flat.Length <= 160 ? flat : flat[..(char.IsHighSurrogate(flat[159]) ? 159 : 160)] + "…";
    }

    /// <summary>The size of the window content in DIPs, as the result file names it.</summary>
    internal static string SizeText(FrameworkElement content)
    {
        var size = WindowSize(content);
        return string.Create(CultureInfo.InvariantCulture, $"{size.Width:F0}x{size.Height:F0}");
    }

    private static Size WindowSize(FrameworkElement content) => content.XamlRoot?.Size ?? new Size(content.ActualWidth, content.ActualHeight);

    /// <summary>
    /// True when at least 99.5 % of the BGRA pixels have one colour; <paramref name="share"/> is the part of the most
    /// frequent colour, when it has the majority.
    /// </summary>
    internal static bool BlankPicture(ReadOnlySpan<byte> bgra, out double share)
    {
        var colours = MemoryMarshal.Cast<byte, uint>(bgra);
        share = 0;
        if (colours.Length == 0) return false;
        // A colour that fills most of the picture is the one a majority vote ends with.
        uint candidate = 0; int votes = 0;
        foreach (uint colour in colours) {
            if (votes == 0) { candidate = colour; votes = 1; }
            else if (colour == candidate) ++votes; else --votes;
        }
        long same = 0;
        foreach (uint colour in colours) if (colour == candidate) ++same;
        share = (double)same / colours.Length;
        return same * 1000 >= (long)colours.Length * 995;
    }

    private static async Task<(RenderTargetBitmap Bitmap, byte[] Pixels)> RenderAsync(FrameworkElement content)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(content);
        var buffer = await bitmap.GetPixelsAsync();
        byte[] pixels = new byte[buffer.Length];
        if (pixels.Length > 0) {
            using var reader = DataReader.FromBuffer(buffer);
            reader.ReadBytes(pixels);
        }
        return (bitmap, pixels);
    }

    /// <summary>Writes what a window shows to a PNG file, for a person to look at; menus and dialogs above it are not part of it.</summary>
    internal static async Task SavePictureAsync(string path, FrameworkElement content)
    {
        var (bitmap, pixels) = await RenderAsync(content);
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        using var reader = new DataReader(stream);
        await reader.LoadAsync((uint)stream.Size);
        byte[] file = new byte[stream.Size]; reader.ReadBytes(file);
        await File.WriteAllBytesAsync(path, file);
    }

    /// <summary>Renders the content of a window and reports when the picture has one colour; null when it shows something.</summary>
    internal static async Task<LayoutFinding?> PictureAsync(string view, FrameworkElement content)
    {
        var (bitmap, pixels) = await RenderAsync(content);
        if (pixels.Length < 4) return new(view, "window", "picture", "", FindingKind.Failed, "the content of the window rendered to a picture without pixels");
        return BlankPicture(pixels, out double share)
            ? new(view, "window", "picture", "", FindingKind.Blank, string.Create(CultureInfo.InvariantCulture, $"{share:P1} of the {bitmap.PixelWidth}×{bitmap.PixelHeight} pixels have one colour"))
            : null;
    }

    /// <summary>Adds the blank-picture finding of a window; a picture that cannot be read becomes a failed finding. False when it could not be read.</summary>
    internal static async Task<bool> AddPictureAsync(List<LayoutFinding> findings, string view, FrameworkElement content)
    {
        try {
            if (await PictureAsync(view, content) is { } blank) findings.Add(blank);
            return true;
        } catch (Exception error) {
            findings.Add(new(view, "window", "picture", "", FindingKind.Failed, "the picture of the window could not be read: " + error.GetType().Name + ": " + error.Message));
            return false;
        }
    }

    /// <summary>Audits the content of a window and every popup, flyout and dialog open above it.</summary>
    internal static List<LayoutFinding> Run(string view, FrameworkElement content) => Collect(view, content, true, []);

    /// <summary>
    /// Audits only what is open above the content of a window. <paramref name="known"/> are elements of it the caller holds,
    /// such as the dialog or the items of a menu; they are audited even when the open popups cannot be listed.
    /// </summary>
    internal static List<LayoutFinding> Above(string view, FrameworkElement content, IEnumerable<UIElement?> known) => Collect(view, content, false, known);

    /// <summary>Audits one element and what it holds, inside the window it is shown in.</summary>
    internal static List<LayoutFinding> Inspect(string view, FrameworkElement element)
    {
        var findings = new List<LayoutFinding>();
        var walker = new Walker(view, findings);
        walker.Root(element, Inside(WindowSize(element)));
        walker.Close();
        return findings;
    }

    private static Area Inside(Size window) => new(new(0, window.Width), new(0, window.Height), Span.All, Span.All, false, false);

    private static List<LayoutFinding> Collect(string view, FrameworkElement content, bool whole, IEnumerable<UIElement?> known)
    {
        var findings = new List<LayoutFinding>();
        var walker = new Walker(view, findings);
        // A dialog stays inside the window; a menu or another flyout may reach over its edge.
        Area window = Inside(WindowSize(content)), free = new(Span.All, Span.All, Span.All, Span.All, false, false);
        if (whole) walker.Root(content, window);
        try {
            if (content.XamlRoot is { } xaml)
                foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(xaml))
                    if (popup.Child is { } child) walker.Root(child, IsDialog(child) ? window : free);
        } catch (Exception error) { walker.Trouble(error); }
        foreach (var element in known) if (element is not null) walker.Root(element, IsDialog(element) ? window : free);
        walker.Close();
        return findings;
    }

    private static bool IsDialog(DependencyObject element) => element is ContentDialog || NativeClass(element) == DialogClass;

    /// <summary>
    /// The class the framework created the element as. The Native AOT build can hand out an element a template created
    /// as its base class, so the type of the managed object does not say what it is.
    /// </summary>
    private static string NativeClass(DependencyObject element)
    {
        try { return new WinRT.IInspectable(((WinRT.IWinRTObject)element).NativeObject).GetRuntimeClassName(false) ?? ""; }
        catch (Exception error) when (error is COMException or InvalidCastException or NullReferenceException or ObjectDisposedException) { return ""; }
    }

    private static string ShortName(string native, DependencyObject element)
    {
        string name = native.Length > 0 ? native : element.GetType().Name;
        return name[(name.LastIndexOf('.') + 1)..];
    }

    private static bool Interactive(DependencyObject element, string native) => InteractiveClasses.Contains(native)
        || !native.StartsWith(Controls, StringComparison.Ordinal) && element is ButtonBase and not RepeatButton or ToggleSwitch or ComboBox or TextBox or PasswordBox;

    private static string TextOf(DependencyObject element) => element is TextBlock block ? block.Text : element.GetValue(TextBlock.TextProperty) as string ?? "";

    private static bool Trimmed(DependencyObject element) => element is TextBlock block ? block.IsTextTrimmed : element.GetValue(TextBlock.IsTextTrimmedProperty) is true;

    private static Rect Bounds(UIElement element, Rect local) => element.TransformToVisual(null).TransformBounds(local);

    private static string? FirstText(DependencyObject element, int depth)
    {
        if ((element is TextBlock || NativeClass(element) == TextBlockClass) && TextOf(element) is { Length: > 0 } text) return text;
        if (depth >= 12) return null;
        int count = VisualTreeHelper.GetChildrenCount(element);
        for (int i = 0; i < count; ++i) if (FirstText(VisualTreeHelper.GetChild(element, i), depth + 1) is { } found) return found;
        return null;
    }

    private static string Caption(DependencyObject element) => AutomationProperties.GetName(element) is { Length: > 0 } name ? name : FirstText(element, 0) ?? "";

    /// <summary>
    /// Walks a visual tree and keeps, for every element, the area it can be seen in. An element larger than the slot its
    /// panel gave it is clipped to that slot, which nothing undoes; an element arranged larger than the panel that holds it
    /// without such a clip is scrolled by that panel, and what the viewport hides there can be reached by scrolling.
    /// </summary>
    private sealed class Walker(string view, List<LayoutFinding> findings)
    {
        private readonly HashSet<DependencyObject> visited = new(ReferenceEqualityComparer.Instance);
        private readonly List<string> path = [];
        private int troubles;
        private string trouble = "";

        internal void Root(DependencyObject element, Area area) => Walk(element, null, area, 0);

        /// <summary>Counts an element that could not be read; the run reports it instead of passing in silence.</summary>
        internal void Trouble(Exception error)
        {
            if (troubles++ == 0) trouble = error.GetType().Name + ": " + error.Message;
        }

        internal void Close()
        {
            if (troubles > 0) findings.Add(new(view, "audit", "audit", "", FindingKind.Failed,
                string.Create(CultureInfo.InvariantCulture, $"{troubles} element(s) could not be read; the first: {trouble}")));
        }

        private void Walk(DependencyObject node, FrameworkElement? holder, Area area, int index)
        {
            if (!visited.Add(node)) return;
            int depth = path.Count;
            try {
                FrameworkElement? frame = null;
                if (node is UIElement element) {
                    if (element.Visibility != Visibility.Visible || element.Opacity <= 0) return;
                    string native = NativeClass(node);
                    // A scroll bar is a decoration of its area and a tooltip is not part of the view.
                    if (native is ScrollBarClass or ToolTipClass) return;
                    frame = node as FrameworkElement;
                    string type = ShortName(native, node);
                    path.Add(frame is { Name.Length: > 0 } ? frame.Name : type + "[" + index.ToString(CultureInfo.InvariantCulture) + "]");
                    if (frame is not null) {
                        double width = Math.Max(frame.ActualWidth, frame.RenderSize.Width), height = Math.Max(frame.ActualHeight, frame.RenderSize.Height);
                        if (holder is not null) area = Held(frame, holder, width, height, area);
                        if (frame.Clip is { } clip) {
                            var shown = Bounds(frame, clip.Rect);
                            area = area with { HardX = area.HardX.Meet(new(shown.Left, shown.Right)), HardY = area.HardY.Meet(new(shown.Top, shown.Bottom)) };
                        }
                        if (node is ListViewItem or GridViewItem || native is ListViewItemClass or GridViewItemClass || frame.Tag as string == DataMark)
                            area = area with { DataRow = true };
                        bool text = node is TextBlock || native == TextBlockClass;
                        if (width > 0 && height > 0 && (text || Interactive(node, native))) area = Judge(frame, type, text, width, height, area);
                    }
                }
                int count = VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < count; ++i) Walk(VisualTreeHelper.GetChild(node, i), frame ?? holder, area, i);
            } catch (Exception error) {
                // One element the framework refuses to describe must not hide the rest of the window.
                Trouble(error);
            } finally {
                if (path.Count > depth) path.RemoveRange(depth, path.Count - depth);
            }
        }

        private static Area Held(FrameworkElement frame, FrameworkElement holder, double width, double height, Area area)
        {
            Rect slot = LayoutInformation.GetLayoutSlot(frame);
            Thickness margin = frame.Margin;
            double roomX = slot.Width - margin.Left - margin.Right, roomY = slot.Height - margin.Top - margin.Bottom;
            bool clipX = width > roomX + Tolerance, clipY = height > roomY + Tolerance;
            bool scrollX = !clipX && width > holder.ActualWidth + Tolerance, scrollY = !clipY && height > holder.ActualHeight + Tolerance;
            if (clipX || clipY) {
                var room = Bounds(holder, new Rect(slot.X + margin.Left, slot.Y + margin.Top, Math.Max(0, roomX), Math.Max(0, roomY)));
                if (clipX) area = area with { HardX = area.HardX.Meet(new(room.Left, room.Right)) };
                if (clipY) area = area with { HardY = area.HardY.Meet(new(room.Top, room.Bottom)) };
            }
            if (scrollX || scrollY) {
                var port = Bounds(holder, new Rect(0, 0, holder.ActualWidth, holder.ActualHeight));
                // The edges above a scrolling area hide what scrolling shows again, so they stop being final on that axis.
                if (scrollX) area = area with { SoftX = area.SoftX.Meet(area.HardX).Meet(new(port.Left, port.Right)), HardX = Span.All };
                if (scrollY) area = area with { SoftY = area.SoftY.Meet(area.HardY).Meet(new(port.Top, port.Bottom)), HardY = Span.All };
            }
            return area;
        }

        private Area Judge(FrameworkElement frame, string type, bool text, double width, double height, Area area)
        {
            var box = Bounds(frame, new Rect(0, 0, width, height));
            string value = text ? TextOf(frame) : "";
            // A text block without text draws nothing.
            if (text && value.Length == 0) return area;
            bool inViewport = area.SoftX.Shows(box.Left, box.Right) && area.SoftY.Shows(box.Top, box.Bottom);
            bool shown = inViewport && area.HardX.Meet(area.SoftX).Shows(box.Left, box.Right) && area.HardY.Meet(area.SoftY).Shows(box.Top, box.Bottom);
            if (text && shown && Trimmed(frame)) Add(frame, type, value, FindingKind.Trimmed, "shortened with an ellipsis", area.DataRow);
            // What a viewport hides comes back by scrolling, and the parts of a control that is already reported repeat it.
            if (area.Reported || !inViewport) return area;
            double left = area.HardX.Low - box.Left, right = box.Right - area.HardX.High, top = area.HardY.Low - box.Top, bottom = box.Bottom - area.HardY.High;
            if (left <= Tolerance && right <= Tolerance && top <= Tolerance && bottom <= Tolerance) return area;
            var sides = new List<string>(4);
            void Side(double by, string where) { if (by > Tolerance) sides.Add(string.Create(CultureInfo.InvariantCulture, $"{by:0.#} px {where}")); }
            Side(left, "on the left"); Side(right, "on the right"); Side(top, "at the top"); Side(bottom, "at the bottom");
            Add(frame, type, text ? value : Caption(frame), FindingKind.Cut,
                (shown ? "cut off by " : "nothing of it is visible; it leaves its area by ") + string.Join(", ", sides)
                    + string.Create(CultureInfo.InvariantCulture, $" ({box.Width:0}x{box.Height:0} at {box.Left:0},{box.Top:0})"), area.DataRow);
            return area with { Reported = true };
        }

        private void Add(DependencyObject element, string type, string text, FindingKind kind, string problem, bool dataRow)
        {
            string? id = null;
            for (DependencyObject? at = element; at is not null && id is null; at = VisualTreeHelper.GetParent(at))
                if (AutomationProperties.GetAutomationId(at) is { Length: > 0 } found) id = found;
            findings.Add(new(view, id ?? string.Join('/', path.Skip(Math.Max(0, path.Count - 4))), type, text, kind, problem, dataRow));
        }
    }

    /// <summary>Audits a view or window the smoke run has on screen; its errors fail the run at the end, its notes go to the trace as one count.</summary>
    internal static void Smoke(string view, FrameworkElement content)
    {
        if (App.SmokePath is not null) SmokeAdd(view, content, Run(view, content));
    }

    /// <summary>Audits a menu, flyout or dialog the smoke run has open above a window.</summary>
    internal static void SmokeAbove(string view, FrameworkElement content, IEnumerable<UIElement?> known)
    {
        if (App.SmokePath is not null) SmokeAdd(view, content, Above(view, content, known));
    }

    /// <summary>As <see cref="Smoke"/>, and also looks at the picture the window draws.</summary>
    internal static async Task SmokeAsync(string view, FrameworkElement content)
    {
        if (App.SmokePath is null) return;
        var findings = Run(view, content);
        // A window that was just resized or filled can need more than one pass; a real error is still there a second later.
        for (int round = 0; round < 10 && findings.Any(finding => Grade(finding, LayoutExceptions.Table, Loc.Language, out _) == LayoutGrade.Error); ++round) {
            await Task.Delay(100);
            content.UpdateLayout(); findings = Run(view, content);
        }
        // Reported once: a renderer that cannot be read fails the same way at every stop.
        if (smokePicture) smokePicture = await AddPictureAsync(findings, view, content);
        SmokeAdd(view, content, findings);
    }

    private static void SmokeAdd(string view, FrameworkElement content, List<LayoutFinding> findings)
    {
        smoke ??= new LayoutReport(LayoutExceptions.Table, Loc.Language, line => { if (line.StartsWith("ERROR", StringComparison.Ordinal)) App.Trace("Layout " + line); });
        string size = SizeText(content);
        var (errors, notes, accepted) = smoke.Add(findings, size);
        App.Trace(string.Create(CultureInfo.InvariantCulture, $"Layout audit {view} {size}: errors={errors};notes={notes};accepted={accepted}"));
    }

    /// <summary>Fails the smoke run with the list of the errors the audits of its views and windows collected.</summary>
    internal static void RequireSmoke()
    {
        if (smoke is not { Stops: > 0 } report) throw new InvalidOperationException("The smoke run audited the layout of no view.");
        if (report.Errors > 0)
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"The layout audit found {report.Errors} error(s) in {report.Stops} stops:")
                + Environment.NewLine + string.Join(Environment.NewLine, report.ErrorLines));
        App.Trace(string.Create(CultureInfo.InvariantCulture, $"Layout audit passed: stops={report.Stops};notes={report.Notes};accepted={report.Accepted};language={Loc.Language}"));
    }

    /// <summary>
    /// Checks the rules of the audit on invented findings and pixels, and the walk of the tree on real elements that are
    /// laid out in <paramref name="host"/> for the check and removed after it.
    /// </summary>
    internal static void Check(Grid host)
    {
        static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

        var trimmed = new LayoutFinding("settings/appearance", "settings-theme", TextType, "Motiv\taplikace\r\nvzhled", FindingKind.Trimmed, "shortened with an ellipsis");
        var row = new LayoutFinding("processes", "processes-list", TextType, "demo.exe", FindingKind.Trimmed, "shortened with an ellipsis", true);
        var rowCut = row with { Kind = FindingKind.Cut, Problem = "cut off by 12 px on the right" };
        var rowControl = new LayoutFinding("processes", "processes-list", "Button", "Ukončit", FindingKind.Cut, "cut off by 12 px on the right", true);
        var pushed = new LayoutFinding("processes", "process-dump", "Button", "Dump", FindingKind.Cut, "cut off by 30 px on the right");
        var blank = new LayoutFinding("hardware", "window", "picture", "", FindingKind.Blank, "100.0 % of the pixels have one colour");
        LayoutException[] table = [
            new("settings", "settings-theme", FindingKind.Trimmed, "The longest name of a theme is shortened on purpose."),
            new("processes", "process-count", FindingKind.Cut, "Never met."),
            new("*", "window", FindingKind.Cut, "German only.", ["de"])
        ];
        Require(Grade(trimmed, table, "cs", out int by) == LayoutGrade.Accepted && by == 0 && Grade(trimmed, [], "cs", out by) == LayoutGrade.Error && by == -1
            && Grade(trimmed with { View = "settings" }, table, "pl", out _) == LayoutGrade.Accepted && Grade(trimmed with { View = "settings-x/a" }, table, "cs", out _) == LayoutGrade.Error
            && Grade(trimmed with { Kind = FindingKind.Cut }, table, "cs", out _) == LayoutGrade.Error && Grade(trimmed with { Element = "settings-language" }, table, "cs", out _) == LayoutGrade.Error
            && Grade(trimmed with { View = "processes" }, table, "cs", out _) == LayoutGrade.Error, "An exception does not match by view, element and kind of finding.");
        Require(Grade(blank with { Kind = FindingKind.Cut }, table, "de", out by) == LayoutGrade.Accepted && by == 2 && Grade(blank with { Kind = FindingKind.Cut }, table, "cs", out _) == LayoutGrade.Error,
            "An exception for one language accepts a finding in another, or the view * does not match every stop.");
        Require(Grade(row, [], "cs", out _) == LayoutGrade.Note && Grade(rowCut, [], "cs", out _) == LayoutGrade.Note && Grade(rowControl, [], "cs", out _) == LayoutGrade.Error
            && Grade(pushed, [], "cs", out _) == LayoutGrade.Error && Grade(blank, [], "cs", out _) == LayoutGrade.Error
            && Grade(row with { DataRow = false }, [], "cs", out _) == LayoutGrade.Error, "Only a text in a row of data is a note; everything else is an error.");

        Require(Line(LayoutGrade.Error, trimmed, "min:760x448", "de", null) == "ERROR\tsettings/appearance\tmin:760x448\tde\tsettings-theme\tMotiv aplikace vzhled\tTextBlock: shortened with an ellipsis"
            && Line(LayoutGrade.Accepted, trimmed, "default:1200x728", "cs", table[0].Why)
                == "ACCEPTED\tsettings/appearance\tdefault:1200x728\tcs\tsettings-theme\tMotiv aplikace vzhled\tTextBlock: shortened with an ellipsis · accepted: The longest name of a theme is shortened on purpose."
            && Line(LayoutGrade.Note, row, "min:760x448", "cs", null).Split('\t') is ["NOTE", "processes", "min:760x448", "cs", "processes-list", "demo.exe", _]
            && Flat(new string('a', 159) + "\U0001F642 tail") == new string('a', 159) + "…" && Flat(" a\tb\nc ") == "a b c", "A line of the result file lost a field, kept a tab or a line break, or split a character.");

        var lines = new List<string>();
        var report = new LayoutReport(table, "cs", lines.Add);
        var counts = report.Add([trimmed, row, pushed, trimmed, blank, pushed with { Problem = "cut off by 31 px on the right" }], "min:760x448");
        Require(counts == (2, 1, 1) && report.Errors == 2 && report.Notes == 1 && report.Accepted == 1 && report.Stops == 1 && lines.Count == 4
            && report.Add([pushed], "default:1200x728") == (1, 0, 0) && report.Add([pushed], "default:1200x728") == (0, 0, 0) && report.Stops == 3,
            "A repeated finding was counted twice, or the same finding at another window size was not counted.");
        report.Fail("window/process-details", "min", "TimeoutException: Details memory");
        report.Fail("window/process-details", "min", "TimeoutException: Details memory");
        report.Fail("window/process-details", "min", "TimeoutException: Details handles");
        Require(report.Errors == 5 && report.Failures == 3, "A stop that failed is not an error of the run, or two different failures of one stop became one.");
        string summary = report.Finish(true);
        Require(summary == "SUMMARY\terrors=6\tnotes=1\taccepted=1\tunused=1\tstops=3\tunused exceptions: processes process-count cut" && lines[^1] == summary
            && lines[^2] == "ERROR\tprocesses\t-\tcs\tprocess-count\t\texception: the exception matched nothing in a full walk: Never met."
            && report.ErrorLines.Count == 6 && lines.Count == 9, "An exception that matched nothing in a full walk is not an error, or the last line lost a count.");
        var partial = new LayoutReport(table, "cs");
        partial.Add([trimmed], "min:760x448");
        Require(partial.Finish(false) == "SUMMARY\terrors=0\tnotes=0\taccepted=1\tunused=0\tstops=1\tunused exceptions: none" && partial.Errors == 0,
            "A run that is not a full walk reported unused exceptions.");
        var german = new LayoutReport(table, "de");
        german.Add([trimmed], "min:760x448");
        Require(german.Finish(true).Contains("\tunused=2\t", StringComparison.Ordinal) && german.Errors == 2, "An exception of the run's own language was not counted as unused.");
        Require(LayoutExceptions.Table.All(exception => exception.View.Length > 0 && exception.Element.Length > 0 && exception.Why.Trim().Length > 0
                && exception.Kind is FindingKind.Trimmed or FindingKind.Cut or FindingKind.Blank && (exception.Languages is null || exception.Languages.All(Loc.Languages.Contains)))
            && LayoutExceptions.Table.Select(exception => (exception.View, exception.Element, exception.Kind)).Distinct().Count() == LayoutExceptions.Table.Length,
            "The table of exceptions has an entry without a view, an element or a reason, with an unknown language, or twice.");

        static byte[] Picture(int pixels, int different)
        {
            byte[] picture = new byte[pixels * 4];
            for (int i = 0; i < pixels; ++i) {
                bool other = i < different;
                picture[i * 4] = other ? (byte)(i * 7) : (byte)0x21; picture[i * 4 + 1] = other ? (byte)0xf0 : (byte)0x1d;
                picture[i * 4 + 2] = other ? (byte)(i * 3) : (byte)0x17; picture[i * 4 + 3] = 0xff;
            }
            return picture;
        }
        byte[] ordinary = new byte[4000];
        for (int i = 0; i < ordinary.Length; ++i) ordinary[i] = (byte)(i / 4 % 97 * (i % 4 + 1));
        Require(BlankPicture(Picture(1000, 0), out double share) && share == 1 && BlankPicture(Picture(1000, 5), out share) && share == 0.995
            && !BlankPicture(Picture(1000, 6), out share) && share == 0.994 && !BlankPicture(ordinary, out _) && !BlankPicture([], out share) && share == 0
            && !BlankPicture(Picture(1000, 500), out _) && BlankPicture(Picture(1, 0), out _),
            "The blank picture rule does not start at 99.5 % of the pixels in one colour.");

        Require(Loc.LaunchLanguage(["gui", "--language=de", "--smoke=a"]) == "de" && Loc.LaunchLanguage(["gui", "--check-layout=a", "--language=pl"]) == "pl"
            && Loc.LaunchLanguage(["gui", "--language=sk", "--check-details=a"]) == "sk" && Loc.LaunchLanguage(["gui", "--language=de"]) is null
            && Loc.LaunchLanguage(["gui", "--language=de", "--view=services"]) is null && Loc.LaunchLanguage(["gui", "--language=xx", "--smoke=a"]) is null
            && Loc.LaunchLanguage(["gui", "--language=", "--smoke=a"]) is null && Loc.LaunchLanguage(["gui", "--language=system", "--smoke=a"]) is null
            && Loc.LaunchLanguage(["gui", "--smoke=a"]) is null && Loc.LaunchLanguage(LaunchArguments.Filter(["gui", "--language=de", "--smoke=a"], true)) is null,
            "The language of one launch is honoured without a QA switch, in an elevated process, or for an unknown language.");
        Require(LaunchArguments.Parse(["gui", "--check-layout=a"]).Independent && !LaunchArguments.Parse(["gui", "--language=de"]).Independent
            && LaunchArguments.Filter(["gui", "--check-layout=a", "--language=de"], true) is ["gui", "--language=de"],
            "The layout walk joins the single instance or stores its session, or the language switch alone makes a launch a QA run.");

        CheckElements(host);
    }

    /// <summary>Lays out real elements in the window, audits them and removes them again before the window draws its next frame.</summary>
    private static void CheckElements(Grid host)
    {
        const string caption = "A caption that is far too long for the box that holds it";
        static TextBlock Text(string value, bool trim) => new() { Text = value, FontSize = 12, TextWrapping = TextWrapping.NoWrap,
            TextTrimming = trim ? TextTrimming.CharacterEllipsis : TextTrimming.None };
        static T Named<T>(T element, string id) where T : FrameworkElement
        {
            AutomationProperties.SetAutomationId(element, id);
            element.HorizontalAlignment = HorizontalAlignment.Left; element.VerticalAlignment = VerticalAlignment.Top;
            return element;
        }
        static Border Data(Border element) { ShowsData(element); return element; }
        static StackPanel Pushed()
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(new Border { Width = 80, Height = 24 });
            line.Children.Add(new Button { Content = "Out", Width = 60, Height = 24, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), FontSize = 12 });
            return line;
        }
        var pushed = Named(new Grid { Width = 100, Height = 28 }, "probe-pushed");
        pushed.Children.Add(Pushed());
        FrameworkElement[] cases = [
            Named(new Border { Width = 360, Height = 24, Child = Text("Fits", true) }, "probe-fits"),
            Named(new Border { Width = 40, Height = 24, Child = Text(caption, true) }, "probe-trimmed"),
            Named(new Border { Width = 40, Height = 24, Child = Text(caption, false) }, "probe-clipped"),
            Named(new ListViewItem { Content = new Border { Width = 40, Height = 24, Child = Text(caption, true) }, Height = 28, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0) }, "probe-row"),
            Named(Data(new Border { Width = 40, Height = 24, Child = Text(caption, true) }), "probe-data"),
            pushed,
            Named(new ScrollViewer { Width = 100, Height = 28, Content = Pushed(), HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollMode = ScrollMode.Enabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled }, "probe-scrolled"),
            Named(new Border { Width = 40, Height = 24, Child = Text(caption, true), Visibility = Visibility.Collapsed }, "probe-collapsed"),
            Named(new Border { Width = 40, Height = 24, Child = Text(caption, true), Opacity = 0 }, "probe-transparent")
        ];
        var probe = new Grid { Width = 400, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
        for (int i = 0; i < cases.Length; ++i) {
            probe.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30) });
            Grid.SetRow(cases[i], i); probe.Children.Add(cases[i]);
        }
        Grid.SetRowSpan(probe, Math.Max(1, host.RowDefinitions.Count)); Grid.SetColumnSpan(probe, Math.Max(1, host.ColumnDefinitions.Count));
        List<LayoutFinding> findings;
        host.Children.Add(probe);
        try {
            host.UpdateLayout();
            findings = Inspect("check", probe);
        } finally {
            host.Children.Remove(probe);
            host.UpdateLayout();
        }
        string seen = string.Join(" | ", findings.Select(finding => $"{finding.Element} {finding.Type} {finding.Kind}{(finding.DataRow ? " row" : "")}: {finding.Text}: {finding.Problem}"));
        bool Found(string id, string type, FindingKind kind, LayoutGrade grade) => findings.Count(finding => finding.Element == id) == 1
            && findings.Single(finding => finding.Element == id) is var finding && finding.Type == type && finding.Kind == kind && finding.View == "check"
            && Grade(finding, [], "cs", out _) == grade;
        if (!(findings.Count == 5 && Found("probe-trimmed", TextType, FindingKind.Trimmed, LayoutGrade.Error) && Found("probe-clipped", TextType, FindingKind.Cut, LayoutGrade.Error)
            && Found("probe-row", TextType, FindingKind.Trimmed, LayoutGrade.Note) && Found("probe-data", TextType, FindingKind.Trimmed, LayoutGrade.Note)
            && Found("probe-pushed", "Button", FindingKind.Cut, LayoutGrade.Error)
            && findings.Single(finding => finding.Element == "probe-pushed").Text == "Out" && findings.Single(finding => finding.Element == "probe-trimmed").Text == caption))
            throw new InvalidOperationException("The layout audit of real elements expected a shortened caption, a cut caption, a shortened caption in a row and in an element that shows data, and a button pushed out of its panel, "
                + "and nothing for a caption that fits, a button in a scrolling area and a collapsed or transparent caption. It found: " + (seen.Length == 0 ? "nothing" : seen));
        App.Trace("Layout audit rules passed: exceptions, grades, counts, result lines, blank picture at 99.5 %, launch language, and 9 cases on real elements");
    }
}
