using System.Diagnostics;
using DataDeveloper.Data.Models.Diagram;
using DataDeveloper.Data.Services.Diagram;
using Xunit;

namespace DataDeveloper.Tests.Diagram;

public sealed class MsaglDiagramLayoutTests(ITestOutputHelper output)
{
    private static readonly DiagramSize BoxSize = new(200, 100);
    private readonly MsaglDiagramLayout _layout = new();

    private static DiagramSize Measure(DiagramTable table) => BoxSize;

    private static TableDiagram BuildDiagram(IEnumerable<string> tables, params (string Owner, string Referenced)[] foreignKeys)
    {
        return new TableDiagram(
            tables.Select(name => new DiagramTable { Name = name }).ToList(),
            foreignKeys
                .Select((key, index) => new DiagramRelationship
                {
                    ConstraintName = $"fk_{index}",
                    Source = new DiagramTableName(null, key.Owner),
                    Target = new DiagramTableName(null, key.Referenced),
                    TargetIsLoaded = true,
                    Columns = [new DiagramColumnPair("ref_id", "id")]
                })
                .ToList());
    }

    private Task<DiagramLayoutResult> LayoutAsync(TableDiagram diagram, CancellationToken cancellationToken = default)
    {
        return _layout.LayoutAsync(diagram, Measure, cancellationToken);
    }

    private static DiagramTablePlacement Placement(DiagramLayoutResult result, string name)
    {
        return result.Tables.Single(placement => placement.Table.Name == name);
    }

    private static void AssertNoOverlap(DiagramLayoutResult result)
    {
        for (var first = 0; first < result.Tables.Count; first++)
        {
            for (var second = first + 1; second < result.Tables.Count; second++)
            {
                var a = result.Tables[first];
                var b = result.Tables[second];
                var overlaps = a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;
                Assert.False(overlaps, $"{a.Table.Name} overlaps {b.Table.Name}");
            }
        }
    }

    private static void AssertInsideBounds(DiagramLayoutResult result)
    {
        const double tolerance = 0.5;
        foreach (var placement in result.Tables)
        {
            Assert.True(placement.X >= -tolerance && placement.Y >= -tolerance, $"{placement.Table.Name} starts at a negative coordinate");
            Assert.True(placement.X + placement.Width <= result.Width + tolerance && placement.Y + placement.Height <= result.Height + tolerance);
        }

        foreach (var point in result.Routes.SelectMany(route => route.Points))
        {
            Assert.InRange(point.X, -tolerance, result.Width + tolerance);
            Assert.InRange(point.Y, -tolerance, result.Height + tolerance);
        }
    }

    [Fact]
    public async Task LayoutAsync_OfEmptyDiagram_ReturnsEmptyResult()
    {
        var result = await LayoutAsync(new TableDiagram([], []));

        Assert.Empty(result.Tables);
        Assert.Empty(result.Routes);
        Assert.Equal(0, result.Width);
        Assert.Equal(0, result.Height);
    }

    [Fact]
    public async Task LayoutAsync_KeepsMeasuredSizes()
    {
        var diagram = BuildDiagram(["a", "b"], ("a", "b"));

        var result = await _layout.LayoutAsync(diagram, table => table.Name == "a" ? new DiagramSize(300, 150) : new DiagramSize(120, 60));

        Assert.Equal(300, Placement(result, "a").Width, 0.5);
        Assert.Equal(150, Placement(result, "a").Height, 0.5);
        Assert.Equal(120, Placement(result, "b").Width, 0.5);
        Assert.Equal(60, Placement(result, "b").Height, 0.5);
    }

    [Fact]
    public async Task LayoutAsync_OfChain_PutsReferencedTablesAbove()
    {
        // order_items -> orders -> customers
        var diagram = BuildDiagram(["order_items", "orders", "customers"], ("order_items", "orders"), ("orders", "customers"));

        var result = await LayoutAsync(diagram);

        Assert.True(Placement(result, "customers").Y < Placement(result, "orders").Y);
        Assert.True(Placement(result, "orders").Y < Placement(result, "order_items").Y);
        AssertNoOverlap(result);
        AssertInsideBounds(result);
    }

    [Fact]
    public async Task LayoutAsync_OfCycle_DoesNotFailOrOverlap()
    {
        var diagram = BuildDiagram(["a", "b", "c"], ("a", "b"), ("b", "c"), ("c", "a"));

        var result = await LayoutAsync(diagram);

        Assert.Equal(3, result.Routes.Count);
        AssertNoOverlap(result);
        AssertInsideBounds(result);
    }

    [Fact]
    public async Task LayoutAsync_OfSelfReference_DrawsALoopOnTheRightSide()
    {
        var diagram = BuildDiagram(["person"], ("person", "person"));

        var result = await LayoutAsync(diagram);

        var route = Assert.Single(result.Routes);
        var box = Placement(result, "person");
        Assert.True(route.Points.Count >= 4);
        Assert.Equal(box.X + box.Width, route.Points[0].X, 0.5);
        Assert.Equal(box.X + box.Width, route.Points[^1].X, 0.5);
        Assert.All(route.Points, point => Assert.InRange(point.Y, box.Y, box.Y + box.Height));
        Assert.Contains(route.Points, point => point.X > box.X + box.Width + 10);
        Assert.True(result.Width >= route.Points.Max(point => point.X), "the loop must fit in the diagram width");
        AssertInsideBounds(result);
    }

    [Fact]
    public async Task LayoutAsync_OfSeveralSelfReferences_NestsTheLoops()
    {
        var diagram = BuildDiagram(["person"], ("person", "person"), ("person", "person"));

        var result = await LayoutAsync(diagram);

        Assert.Equal(2, result.Routes.Count);
        Assert.True(result.Routes[1].Points.Max(point => point.X) > result.Routes[0].Points.Max(point => point.X));
        AssertInsideBounds(result);
    }

    [Fact]
    public async Task LayoutAsync_OfParallelRelationships_ReturnsOneRouteEach()
    {
        var diagram = BuildDiagram(["flight", "airport"], ("flight", "airport"), ("flight", "airport"));

        var result = await LayoutAsync(diagram);

        Assert.Equal(2, result.Routes.Count);
        AssertNoOverlap(result);
    }

    [Fact]
    public async Task LayoutAsync_OfDisconnectedTables_PacksThemWithoutOverlap()
    {
        var diagram = BuildDiagram(Enumerable.Range(0, 20).Select(index => $"t{index}"));

        var result = await LayoutAsync(diagram);

        Assert.Equal(20, result.Tables.Count);
        Assert.Empty(result.Routes);
        AssertNoOverlap(result);
        AssertInsideBounds(result);
        // Laid out in a single row they would be 4,000 wide and 100 high.
        Assert.True(result.Height > BoxSize.Height * 1.5, $"expected several rows, got height {result.Height}");
    }

    [Fact]
    public async Task LayoutAsync_OfConnectedAndDisconnectedTables_KeepsEveryTable()
    {
        var diagram = BuildDiagram(["child", "parent", "lonely"], ("child", "parent"));

        var result = await LayoutAsync(diagram);

        Assert.Equal(3, result.Tables.Count);
        Assert.Single(result.Routes);
        Assert.True(Placement(result, "lonely").Y >= Placement(result, "child").Y + BoxSize.Height, "unconnected tables go below the connected ones");
        AssertNoOverlap(result);
        AssertInsideBounds(result);
    }

    [Fact]
    public async Task LayoutAsync_RoutesRunFromTheKeyOwnerToTheReferencedTable()
    {
        var diagram = BuildDiagram(["child", "parent"], ("child", "parent"));

        var result = await LayoutAsync(diagram);

        var route = Assert.Single(result.Routes);
        var child = Placement(result, "child");
        var parent = Placement(result, "parent");
        Assert.True(IsOnBorder(route.Points[0], child), "route should start on the border of the table that owns the key");
        Assert.True(IsOnBorder(route.Points[^1], parent), "route should end on the border of the referenced table");
    }

    [Fact]
    public async Task LayoutAsync_SkipsRelationshipsToTablesOutsideTheDiagram()
    {
        var diagram = new TableDiagram(
            [new DiagramTable { Name = "city" }],
            [
                new DiagramRelationship
                {
                    ConstraintName = "fk_country",
                    Source = new DiagramTableName(null, "city"),
                    Target = new DiagramTableName(null, "country"),
                    TargetIsLoaded = false
                }
            ]);

        var result = await LayoutAsync(diagram);

        Assert.Single(result.Tables);
        Assert.Empty(result.Routes);
    }

    [Fact]
    public async Task LayoutAsync_WithCancelledToken_Throws()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => LayoutAsync(BuildDiagram(["a", "b"], ("a", "b")), cancellation.Token));
    }

    [Fact]
    public async Task LayoutAsync_CancelledWhileRunning_Throws()
    {
        var diagram = BuildLargeDiagram(400, 700);
        using var cancellation = new CancellationTokenSource();

        var task = LayoutAsync(diagram, cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Theory]
    [InlineData(50, 80)]
    [InlineData(150, 250)]
    [InlineData(300, 500)]
    public async Task LayoutAsync_OfManyTables_FinishesInReasonableTime(int tables, int foreignKeys)
    {
        var diagram = BuildLargeDiagram(tables, foreignKeys);

        var stopwatch = Stopwatch.StartNew();
        var result = await LayoutAsync(diagram);
        stopwatch.Stop();

        output.WriteLine($"{tables} tables, {foreignKeys} foreign keys: {stopwatch.ElapsedMilliseconds} ms");

        Assert.Equal(tables, result.Tables.Count);
        Assert.Equal(foreignKeys, result.Routes.Count);
        AssertNoOverlap(result);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(60), $"took {stopwatch.Elapsed}");
    }

    private static TableDiagram BuildLargeDiagram(int tables, int foreignKeys)
    {
        var random = new Random(42);
        var names = Enumerable.Range(0, tables).Select(index => $"table_{index}").ToList();
        var keys = new List<(string, string)>();

        // A table points only to a lower-numbered one, so the graph is a realistic acyclic schema.
        for (var index = 0; index < foreignKeys; index++)
        {
            var owner = random.Next(1, tables);
            keys.Add((names[owner], names[random.Next(0, owner)]));
        }

        return BuildDiagram(names, keys.ToArray());
    }

    private static bool IsOnBorder(DiagramPoint point, DiagramTablePlacement box)
    {
        const double tolerance = 1.5;
        var withinX = point.X >= box.X - tolerance && point.X <= box.X + box.Width + tolerance;
        var withinY = point.Y >= box.Y - tolerance && point.Y <= box.Y + box.Height + tolerance;
        var onVerticalSide = Math.Abs(point.X - box.X) <= tolerance || Math.Abs(point.X - (box.X + box.Width)) <= tolerance;
        var onHorizontalSide = Math.Abs(point.Y - box.Y) <= tolerance || Math.Abs(point.Y - (box.Y + box.Height)) <= tolerance;
        return withinX && withinY && (onVerticalSide || onHorizontalSide);
    }
}
