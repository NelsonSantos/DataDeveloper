using System;
using System.Collections.Generic;
using System.Globalization;

namespace DataDeveloper.Diagram;

/// <summary>
/// How a zoom level is written in the diagram toolbar and read back from what the user types.
/// </summary>
public static class DiagramZoomText
{
    /// <summary>The entry that fits the diagram into the view.</summary>
    public const string Fit = "Fit";

    /// <summary>The entries the zoom list offers.</summary>
    public static IReadOnlyList<string> Presets { get; } = ["25%", "50%", "75%", "100%", "150%", "200%", Fit];

    public static string Format(double zoom) => string.Create(CultureInfo.CurrentCulture, $"{Math.Round(zoom * 100):0}%");

    public static bool IsFit(string? text) => string.Equals(text?.Trim(), Fit, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads a percentage, with or without the % sign, as a zoom within the canvas limits.
    /// Both the current culture's decimal separator and the dot are accepted.
    /// </summary>
    public static bool TryParse(string? text, out double zoom)
    {
        zoom = 0;
        var number = text?.Trim() ?? string.Empty;
        if (number.EndsWith('%'))
            number = number[..^1].TrimEnd();

        const NumberStyles styles = NumberStyles.AllowDecimalPoint;
        if (!double.TryParse(number, styles, CultureInfo.CurrentCulture, out var percent)
            && !double.TryParse(number, styles, CultureInfo.InvariantCulture, out percent))
            return false;

        if (percent <= 0)
            return false;

        zoom = Math.Clamp(percent / 100, DiagramViewport.MinZoom, DiagramViewport.MaxZoom);
        return true;
    }
}
