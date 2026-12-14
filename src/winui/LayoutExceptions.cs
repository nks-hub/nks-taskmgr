namespace NksTaskMgr.WinUI;

/// <summary>
/// A finding of the layout audit that is accepted as it is. <paramref name="View"/> is the stop of the walk, or the part of
/// its name before a slash, or "*" for every stop; <paramref name="Element"/> is the automation id or the path the finding
/// carries; <paramref name="Why"/> is the one sentence that says why it is accepted. <paramref name="Languages"/> limits the
/// exception to the languages where the text is that long; null means every language.
/// </summary>
internal sealed record LayoutException(string View, string Element, FindingKind Kind, string Why, string[]? Languages = null)
{
    internal bool Applies(string language) => Languages is null || Array.IndexOf(Languages, language) >= 0;

    internal bool Covers(LayoutFinding finding, string language) => Kind == finding.Kind && Element == finding.Element && Applies(language)
        && (View == "*" || View == finding.View || finding.View.StartsWith(View + "/", StringComparison.Ordinal));
}

/// <summary>
/// The only place where findings of the layout audit are accepted. A full walk reports an entry that matched nothing as an
/// error, so an entry leaves this table together with the finding it was written for.
/// </summary>
internal static class LayoutExceptions
{
    internal static readonly LayoutException[] Table = [];
}
