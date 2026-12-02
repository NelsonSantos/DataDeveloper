using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Styling;
using DataDeveloper.Data.Models.Diagram;

namespace DataDeveloper.Diagram;

/// <summary>
/// Fonts and colors of the diagram, plus text measuring shared by the layout and the drawing.
/// </summary>
public static class DiagramStyle
{
    public const double FontSize = 12;
    public const double IconSize = 14;

    // Material Design Icons code points, the same ones the Schema Explorer uses for keys.
    public const string PrimaryKeyGlyph = "\U000F030B";
    public const string ForeignKeyGlyph = "\U000F0339";

    public static readonly Typeface Regular = new(FontFamily.Default);
    public static readonly Typeface Bold = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);
    public static readonly Typeface Icons = new("avares://DataDeveloper/Assets/Fonts/materialdesignicons-webfont.ttf#Material Design Icons");

    public static double MeasureText(string text, bool bold)
    {
        return text.Length == 0
            ? 0
            : new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, bold ? Bold : Regular, FontSize, null).Width;
    }

    /// <summary>
    /// Whether table names carry their schema: only when the diagram has tables of more than one.
    /// </summary>
    public static bool ShowSchema(TableDiagram diagram)
    {
        return diagram.Tables.Select(table => table.Schema ?? string.Empty).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
    }

    public static string HeaderText(DiagramTable table, bool showSchema) => showSchema ? table.QualifiedName : table.Name;

    public static DiagramPalette PaletteFor(ThemeVariant? variant) => variant == ThemeVariant.Light ? DiagramPalette.Light : DiagramPalette.Dark;
}

public sealed class DiagramPalette
{
    public required IBrush Box { get; init; }
    public required IBrush Header { get; init; }
    public required IBrush Border { get; init; }
    public required IBrush Text { get; init; }
    public required IBrush DimText { get; init; }
    public required IBrush Line { get; init; }
    public required IBrush Accent { get; init; }
    public required IBrush AccentTint { get; init; }
    public required IBrush PrimaryKey { get; init; }
    public required IBrush ForeignKey { get; init; }

    public static DiagramPalette Dark { get; } = new()
    {
        Box = new SolidColorBrush(Color.Parse("#2B2D30")),
        Header = new SolidColorBrush(Color.Parse("#3C3F41")),
        Border = new SolidColorBrush(Color.Parse("#4A505C")),
        Text = new SolidColorBrush(Color.Parse("#DFE1E5")),
        DimText = new SolidColorBrush(Color.Parse("#8A8F98")),
        Line = new SolidColorBrush(Color.Parse("#7A8190")),
        Accent = new SolidColorBrush(Color.Parse("#5F7FE3")),
        AccentTint = new SolidColorBrush(Color.Parse("#405F7FE3")),
        PrimaryKey = new SolidColorBrush(Colors.Goldenrod),
        ForeignKey = new SolidColorBrush(Color.Parse("#6C9EF8"))
    };

    public static DiagramPalette Light { get; } = new()
    {
        Box = new SolidColorBrush(Color.Parse("#FFFFFF")),
        Header = new SolidColorBrush(Color.Parse("#E6E9F0")),
        Border = new SolidColorBrush(Color.Parse("#B8BCC6")),
        Text = new SolidColorBrush(Color.Parse("#212121")),
        DimText = new SolidColorBrush(Color.Parse("#6B7280")),
        Line = new SolidColorBrush(Color.Parse("#8C93A1")),
        Accent = new SolidColorBrush(Color.Parse("#3B5BDB")),
        AccentTint = new SolidColorBrush(Color.Parse("#303B5BDB")),
        PrimaryKey = new SolidColorBrush(Color.Parse("#B8860B")),
        ForeignKey = new SolidColorBrush(Color.Parse("#2F6FED"))
    };
}
