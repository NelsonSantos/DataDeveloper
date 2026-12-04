using DataDeveloper.Data.Models.Diagram;
using DataDeveloper.Diagram;
using Xunit;

namespace DataDeveloper.Tests.Diagram;

public sealed class TableBoxMetricsTests
{
    // Each character is 6 wide, 7 in bold.
    private static double TextWidth(string text, bool bold) => text.Length * (bold ? 7 : 6);

    private static DiagramTable Table(int columns, string columnName = "col", string dataType = "int") => new()
    {
        Name = "t",
        Columns = Enumerable.Range(0, columns).Select(index => new DiagramColumn { Name = $"{columnName}{index}", DataType = dataType }).ToList()
    };

    [Fact]
    public void Measure_HeightIsHeaderPlusOneRowPerColumn()
    {
        var size = TableBoxMetrics.Measure(Table(3), "t", TextWidth);

        Assert.Equal(TableBoxMetrics.HeaderHeight + 3 * TableBoxMetrics.RowHeight + TableBoxMetrics.BottomPadding, size.Height);
    }

    [Fact]
    public void Measure_OfATableWithoutColumns_KeepsARowForTheEmptyNote()
    {
        var size = TableBoxMetrics.Measure(Table(0), "t", TextWidth);

        Assert.Equal(TableBoxMetrics.HeaderHeight + TableBoxMetrics.RowHeight + TableBoxMetrics.BottomPadding, size.Height);
    }

    [Fact]
    public void Measure_WidthFollowsTheWidestRow()
    {
        var narrow = TableBoxMetrics.Measure(Table(1, "id"), "t", TextWidth);
        var wide = TableBoxMetrics.Measure(Table(1, "a_rather_long_column_name_here"), "t", TextWidth);

        Assert.Equal(TableBoxMetrics.MinWidth, narrow.Width);
        Assert.True(wide.Width > narrow.Width);
    }

    [Fact]
    public void Measure_WidthFollowsALongHeader()
    {
        var size = TableBoxMetrics.Measure(Table(1), new string('h', 30), TextWidth);

        Assert.Equal(30 * 7 + 2 * TableBoxMetrics.Padding, size.Width);
    }

    [Fact]
    public void Measure_WidthIsCapped()
    {
        var size = TableBoxMetrics.Measure(Table(1), new string('h', 200), TextWidth);

        Assert.Equal(TableBoxMetrics.MaxWidth, size.Width);
    }

    [Fact]
    public void Measure_OfAManyColumnTable_CollapsesTheRest()
    {
        var table = Table(TableBoxMetrics.MaxVisibleColumns + 25);

        var size = TableBoxMetrics.Measure(table, "t", TextWidth);

        Assert.Equal(TableBoxMetrics.MaxVisibleColumns + 1, TableBoxMetrics.RowCount(table));
        Assert.Equal(TableBoxMetrics.HeaderHeight + (TableBoxMetrics.MaxVisibleColumns + 1) * TableBoxMetrics.RowHeight + TableBoxMetrics.BottomPadding, size.Height);
        Assert.Equal("+ 25 more columns", TableBoxMetrics.MoreColumnsText(table));
    }

    [Fact]
    public void RowAt_MapsYToRows()
    {
        var table = Table(3);

        Assert.Equal(-1, TableBoxMetrics.RowAt(table, 5));
        Assert.Equal(0, TableBoxMetrics.RowAt(table, TableBoxMetrics.HeaderHeight));
        Assert.Equal(2, TableBoxMetrics.RowAt(table, TableBoxMetrics.RowTop(2) + 1));
        Assert.Equal(-1, TableBoxMetrics.RowAt(table, TableBoxMetrics.RowTop(3) + 1));
    }
}
