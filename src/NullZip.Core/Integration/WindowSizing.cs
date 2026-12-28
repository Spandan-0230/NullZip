namespace NullZip.Core.Integration;

/// <summary>
/// Computes a startup window size that always fits inside the available work area.
/// Kept pure so small screens and high-DPI laptops are covered by unit tests.
/// </summary>
public readonly record struct WindowSize(double Width, double Height, double MinWidth, double MinHeight);

public static class WindowSizing
{
    public const double DefaultWidth = 1260;
    public const double DefaultHeight = 820;
    public const double PreferredMinWidth = 900;
    public const double PreferredMinHeight = 540;

    public static WindowSize Fit(
        double desiredWidth,
        double desiredHeight,
        double preferredMinWidth,
        double preferredMinHeight,
        double workAreaWidth,
        double workAreaHeight,
        double margin = 16)
    {
        var safeWorkWidth = double.IsFinite(workAreaWidth) && workAreaWidth > 0 ? workAreaWidth : desiredWidth;
        var safeWorkHeight = double.IsFinite(workAreaHeight) && workAreaHeight > 0 ? workAreaHeight : desiredHeight;
        var availableWidth = Math.Max(320, safeWorkWidth - Math.Max(0, margin));
        var availableHeight = Math.Max(240, safeWorkHeight - Math.Max(0, margin));

        var minWidth = Math.Min(preferredMinWidth, availableWidth);
        var minHeight = Math.Min(preferredMinHeight, availableHeight);
        var width = Math.Min(desiredWidth, availableWidth);
        var height = Math.Min(desiredHeight, availableHeight);

        return new WindowSize(
            Math.Max(width, minWidth),
            Math.Max(height, minHeight),
            minWidth,
            minHeight);
    }
}
