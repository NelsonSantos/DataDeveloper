using System;
using System.Collections.Generic;
using System.Linq;
using DataDeveloper.Data.Models.Diagram;
using DataDeveloper.Data.Services.Diagram;

namespace DataDeveloper.Diagram;

/// <summary>
/// Size and row positions of a table box. The box has a header with the table name and one row per column.
/// </summary>
public static class TableBoxMetrics
{
    public const double HeaderHeight = 28;
    public const double RowHeight = 20;
    public const double Padding = 8;
    public const double IconWidth = 18;
    public const double ColumnGap = 16;
    public const double NullableMarkerWidth = 12;
    public const double MinWidth = 140;
    public const double MaxWidth = 380;
    public const double BottomPadding = 4;

    /// <summary>
    /// Columns drawn before the rest collapse into a "+ N more columns" row.
    /// </summary>
    public const int MaxVisibleColumns = 40;

    /// <summary>
    /// The number of rows drawn under the header.
    /// </summary>
    public static int RowCount(DiagramTable table)
    {
        var columns = table.Columns.Count;
        return columns > MaxVisibleColumns ? MaxVisibleColumns + 1 : Math.Max(columns, 1);
    }

    public static string MoreColumnsText(DiagramTable table) => $"+ {table.Columns.Count - MaxVisibleColumns} more columns";

    /// <summary>
    /// Top of a row, relative to the top of the box.
    /// </summary>
    public static double RowTop(int rowIndex) => HeaderHeight + rowIndex * RowHeight;

    /// <summary>
    /// The row under a y coordinate relative to the top of the box, or -1 for the header, the padding or outside.
    /// </summary>
    public static int RowAt(DiagramTable table, double yInBox)
    {
        if (yInBox < HeaderHeight)
            return -1;

        var row = (int)((yInBox - HeaderHeight) / RowHeight);
        return row < RowCount(table) ? row : -1;
    }

    /// <summary>
    /// Measures the box a table is drawn in.
    /// </summary>
    /// <param name="headerText">The text of the header.</param>
    /// <param name="textWidth">Width of a text; the second argument says whether it is drawn in bold.</param>
    public static DiagramSize Measure(DiagramTable table, string headerText, Func<string, bool, double> textWidth)
    {
        var width = textWidth(headerText, true) + 2 * Padding;

        foreach (var column in table.Columns.Take(MaxVisibleColumns))
        {
            var rowWidth = 2 * Padding + IconWidth + textWidth(column.Name, false) + ColumnGap + textWidth(column.DataType, false) + NullableMarkerWidth;
            width = Math.Max(width, rowWidth);
        }

        if (table.Columns.Count > MaxVisibleColumns)
            width = Math.Max(width, 2 * Padding + textWidth(MoreColumnsText(table), false));

        return new DiagramSize(Math.Clamp(Math.Ceiling(width), MinWidth, MaxWidth), HeaderHeight + RowCount(table) * RowHeight + BottomPadding);
    }
}
