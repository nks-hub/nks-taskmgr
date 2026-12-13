using Microsoft.UI.Xaml.Media;

namespace NksTaskMgr.WinUI;

internal static class UiTypography
{
    public static FontFamily Font { get; } = new(File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "SegUIVar.ttf"))
        ? "Segoe UI Variable" : "Segoe UI");

    /// <summary>Monospaced face for paths, command lines and addresses; values in numeric columns keep <see cref="Font"/>.</summary>
    public static FontFamily Mono { get; } = new(File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "CascadiaMono.ttf"))
        ? "Cascadia Mono" : "Consolas");
}
