using Avalonia;
using DataDeveloper.Data.Models.Diagram;
using DataDeveloper.Data.Services.Diagram;
using DataDeveloper.Diagram;
using Xunit;

namespace DataDeveloper.Tests.Diagram;

public sealed class DiagramHitTesterTests
{
    private static DiagramTable Table(string name, params (string Name, bool Pk, bool Fk)[] columns) => new()
    {
        Name = name,
        Columns = columns.Select(column => new DiagramColumn { Name = column.Name, DataType = "int", IsPrimaryKey = column.Pk, IsForeignKey = column.Fk }).ToList()
    };

    [Fact]
    public void FindTable_ReturnsTheTopmostBox()
    {
        var below = new DiagramTablePlacement(Table("below"), 0, 0, 100, 100);
        var above = new DiagramTablePlacement(Table("above"), 50, 50, 100, 100);

        Assert.Equal("above", DiagramHitTester.FindTable([below, above], new Point(75, 75))!.Table.Name);
        Assert.Equal("below", DiagramHitTester.FindTable([below, above], new Point(10, 10))!.Table.Name);
        Assert.Null(DiagramHitTester.FindTable([below, above], new Point(500, 500)));
    }

    [Theory]
    [InlineData(5, 0, 5)]    // before the start: distance to the start point
    [InlineData(50, 0, 0)]   // on the segment
    [InlineData(50, 10, 10)] // beside the segment
    [InlineData(120, 0, 20)] // past the end: distance to the end point
    public void DistanceToSegment_MeasuresToTheClosestPoint(double x, double y, double expected)
    {
        var distance = DiagramHitTester.DistanceToSegment(new Point(x, y), new DiagramPoint(10, 0), new DiagramPoint(100, 0));

        Assert.Equal(expected, distance, 9);
    }

    [Fact]
    public void DistanceToSegment_OfADegenerateSegment_IsTheDistanceToThePoint()
    {
        Assert.Equal(5, DiagramHitTester.DistanceToSegment(new Point(3, 4), new DiagramPoint(0, 0), new DiagramPoint(0, 0)), 9);
    }

    [Fact]
    public void FindRoute_ReturnsTheClosestLineWithinTolerance()
    {
        var near = Route([new DiagramPoint(0, 0), new DiagramPoint(100, 0)]);
        var far = Route([new DiagramPoint(0, 50), new DiagramPoint(100, 50)]);

        Assert.Same(near, DiagramHitTester.FindRoute([near, far], new Point(40, 3), 6));
        Assert.Same(far, DiagramHitTester.FindRoute([near, far], new Point(40, 47), 6));
        Assert.Null(DiagramHitTester.FindRoute([near, far], new Point(40, 25), 6));
    }

    [Fact]
    public void FindRoute_OfAPolyline_ChecksEverySegment()
    {
        var route = Route([new DiagramPoint(0, 0), new DiagramPoint(100, 0), new DiagramPoint(100, 100)]);

        Assert.Same(route, DiagramHitTester.FindRoute([route], new Point(101, 60), 4));
    }

    [Fact]
    public void FindColumn_ReturnsTheRowUnderThePoint()
    {
        var table = Table("t", ("id", true, false), ("owner_id", false, true), ("name", false, false));
        var placement = new DiagramTablePlacement(table, 100, 200, 200, 120);

        Assert.Null(DiagramHitTester.FindColumn(placement, new Point(150, 200 + 5)));
        Assert.Equal("id", DiagramHitTester.FindColumn(placement, new Point(150, 200 + TableBoxMetrics.HeaderHeight + 1))!.Name);
        Assert.Equal("owner_id", DiagramHitTester.FindColumn(placement, new Point(150, 200 + TableBoxMetrics.HeaderHeight + TableBoxMetrics.RowHeight + 1))!.Name);
        Assert.Null(DiagramHitTester.FindColumn(placement, new Point(150, 200 + TableBoxMetrics.HeaderHeight + 3 * TableBoxMetrics.RowHeight + 1)));
    }

    [Fact]
    public void ColumnTakesPart_MatchesTheKeyColumnsOnBothSides()
    {
        var order = Table("order", ("id", true, false), ("customer_id", false, true), ("total", false, false));
        var customer = Table("customer", ("id", true, false), ("name", false, false));
        var relationship = new DiagramRelationship
        {
            Source = new DiagramTableName(null, "order"),
            Target = new DiagramTableName(null, "customer"),
            TargetIsLoaded = true,
            Columns = [new DiagramColumnPair("customer_id", "id")]
        };

        Assert.True(DiagramHitTester.ColumnTakesPart(relationship, order, order.Columns[1]));
        Assert.False(DiagramHitTester.ColumnTakesPart(relationship, order, order.Columns[0]));
        Assert.True(DiagramHitTester.ColumnTakesPart(relationship, customer, customer.Columns[0]));
        Assert.False(DiagramHitTester.ColumnTakesPart(relationship, customer, customer.Columns[1]));
    }

    [Fact]
    public void ColumnTakesPart_IgnoresTheTargetOfARelationshipOutsideTheDiagram()
    {
        var customer = Table("customer", ("id", true, false));
        var relationship = new DiagramRelationship
        {
            Source = new DiagramTableName(null, "order"),
            Target = new DiagramTableName(null, "customer"),
            TargetIsLoaded = false,
            Columns = [new DiagramColumnPair("customer_id", "id")]
        };

        Assert.False(DiagramHitTester.ColumnTakesPart(relationship, customer, customer.Columns[0]));
    }

    [Fact]
    public void ColumnTakesPart_DistinguishesSameNamedTablesInOtherSchemas()
    {
        var sales = new DiagramTable { Schema = "sales", Name = "item", Columns = [new DiagramColumn { Name = "id" }] };
        var archive = new DiagramTable { Schema = "archive", Name = "item", Columns = [new DiagramColumn { Name = "id" }] };
        var relationship = new DiagramRelationship
        {
            Source = new DiagramTableName("sales", "item"),
            Target = new DiagramTableName("sales", "item"),
            TargetIsLoaded = true,
            Columns = [new DiagramColumnPair("id", "id")]
        };

        Assert.True(DiagramHitTester.ColumnTakesPart(relationship, sales, sales.Columns[0]));
        Assert.False(DiagramHitTester.ColumnTakesPart(relationship, archive, archive.Columns[0]));
    }

    private static DiagramRelationshipRoute Route(IReadOnlyList<DiagramPoint> points) => new(new DiagramRelationship(), points);
}
