using DataDeveloper.Data.Models.Diagram;
using DataDeveloper.Data.Services.Diagram;
using DataDeveloper.Diagram;
using Xunit;

namespace DataDeveloper.Tests.Diagram;

public sealed class DiagramLayoutEditorTests
{
    private static DiagramTable Table(string name) => new() { Name = name };

    private static DiagramRelationship Relationship(string owner, string referenced) => new()
    {
        ConstraintName = $"fk_{owner}_{referenced}",
        Source = new DiagramTableName(null, owner),
        Target = new DiagramTableName(null, referenced),
        TargetIsLoaded = true,
        Columns = [new DiagramColumnPair("ref_id", "id")]
    };

    /// <summary>
    /// "child" at (0, 0), "parent" at (400, 0), "other" at (0, 300), all 200 x 100;
    /// child -> parent, child -> child (loop) and other -> other.
    /// </summary>
    private static (DiagramLayoutEditor Editor, DiagramTable Child, DiagramTable Parent, DiagramTable Other, DiagramLayoutResult Layout) Build(
        params DiagramRelationship[] extraRelationships)
    {
        var child = Table("child");
        var parent = Table("parent");
        var other = Table("other");

        var toParent = Relationship("child", "parent");
        var loop = Relationship("child", "child");
        var otherLoop = Relationship("other", "other");

        var routes = new List<DiagramRelationshipRoute>
        {
            new(toParent, [new DiagramPoint(200, 50), new DiagramPoint(400, 50)]),
            new(loop, [new DiagramPoint(200, 30), new DiagramPoint(226, 30), new DiagramPoint(226, 70), new DiagramPoint(200, 70)]),
            new(otherLoop, [new DiagramPoint(200, 330), new DiagramPoint(226, 330), new DiagramPoint(226, 370), new DiagramPoint(200, 370)])
        };
        routes.AddRange(extraRelationships.Select(relationship => new DiagramRelationshipRoute(relationship, [new DiagramPoint(200, 50), new DiagramPoint(400, 50)])));

        var layout = new DiagramLayoutResult
        {
            Tables =
            [
                new DiagramTablePlacement(child, 0, 0, 200, 100),
                new DiagramTablePlacement(parent, 400, 0, 200, 100),
                new DiagramTablePlacement(other, 0, 300, 200, 100)
            ],
            Routes = routes,
            Width = 626,
            Height = 400
        };

        return (new DiagramLayoutEditor(layout), child, parent, other, layout);
    }

    private static DiagramRelationshipRoute RouteOf(DiagramLayoutEditor editor, string owner, string referenced)
    {
        return editor.Routes.Single(route => route.Relationship.Source.Name == owner && route.Relationship.Target.Name == referenced);
    }

    private static bool IsOnBorder(DiagramPoint point, DiagramTablePlacement box)
    {
        const double tolerance = 0.01;
        var withinX = point.X >= box.X - tolerance && point.X <= box.X + box.Width + tolerance;
        var withinY = point.Y >= box.Y - tolerance && point.Y <= box.Y + box.Height + tolerance;
        var onVerticalSide = Math.Abs(point.X - box.X) <= tolerance || Math.Abs(point.X - (box.X + box.Width)) <= tolerance;
        var onHorizontalSide = Math.Abs(point.Y - box.Y) <= tolerance || Math.Abs(point.Y - (box.Y + box.Height)) <= tolerance;
        return withinX && withinY && (onVerticalSide || onHorizontalSide);
    }

    [Fact]
    public void Move_ChangesThePlacementAndBringsTheTableToTheFront()
    {
        var (editor, child, _, _, _) = Build();

        var result = editor.Move(child, 30, 40);

        Assert.NotNull(result);
        Assert.Equal(30, result.Placement.X);
        Assert.Equal(40, result.Placement.Y);
        Assert.Equal(200, result.Placement.Width);
        Assert.Same(child, editor.Tables[^1].Table);
        Assert.Equal(30, editor.Find(child)!.X);
        Assert.True(editor.IsModified);
    }

    [Fact]
    public void Move_AccumulatesAcrossCalls()
    {
        var (editor, child, _, _, _) = Build();

        editor.Move(child, 10, 0);
        editor.Move(child, 10, 5);

        Assert.Equal(20, editor.Find(child)!.X);
        Assert.Equal(5, editor.Find(child)!.Y);
    }

    [Fact]
    public void Move_OfAnUnknownTable_ReturnsNullAndChangesNothing()
    {
        var (editor, _, _, _, _) = Build();

        Assert.Null(editor.Move(Table("stranger"), 10, 10));
        Assert.False(editor.IsModified);
    }

    [Fact]
    public void Move_ReplacesOnlyTheLinesOfTheMovedTable()
    {
        var (editor, child, _, _, layout) = Build();
        var otherLoop = layout.Routes[2];

        var result = editor.Move(child, 0, 100)!;

        Assert.Equal(2, result.ReplacedRoutes.Count);
        Assert.All(result.ReplacedRoutes, pair => Assert.NotSame(pair.Old, pair.New));
        Assert.Same(otherLoop, RouteOf(editor, "other", "other"));
    }

    [Fact]
    public void Move_RedrawsTheLinesBetweenTheBordersOfTheBoxes()
    {
        var (editor, child, parent, _, _) = Build();

        editor.Move(child, 0, 250);

        var route = RouteOf(editor, "child", "parent");
        Assert.Equal(2, route.Points.Count);
        Assert.True(IsOnBorder(route.Points[0], editor.Find(child)!), "starts on the border of the table that owns the key");
        Assert.True(IsOnBorder(route.Points[^1], editor.Find(parent)!), "ends on the border of the referenced table");
    }

    [Fact]
    public void Move_OfTheReferencedTable_AlsoRedrawsTheLine()
    {
        var (editor, child, parent, _, _) = Build();

        editor.Move(parent, 0, -300);

        var route = RouteOf(editor, "child", "parent");
        Assert.True(IsOnBorder(route.Points[0], editor.Find(child)!));
        Assert.True(IsOnBorder(route.Points[^1], editor.Find(parent)!));
        Assert.True(route.Points[^1].Y < route.Points[0].Y, "the line now rises toward the referenced table");
    }

    [Fact]
    public void Move_CarriesTheSelfReferenceLoopAlong()
    {
        var (editor, child, _, _, layout) = Build();
        var before = layout.Routes[1].Points;

        editor.Move(child, 15, -20);

        var after = RouteOf(editor, "child", "child").Points;
        Assert.Equal(before.Count, after.Count);
        for (var index = 0; index < before.Count; index++)
        {
            Assert.Equal(before[index].X + 15, after[index].X, 9);
            Assert.Equal(before[index].Y - 20, after[index].Y, 9);
        }
    }

    [Fact]
    public void Move_SpreadsParallelRelationshipsSideBySide()
    {
        var (editor, child, _, _, _) = Build(Relationship("child", "parent"));

        editor.Move(child, 0, 150);

        var lines = editor.Routes.Where(route => route.Relationship.Source.Name == "child" && route.Relationship.Target.Name == "parent").ToList();
        Assert.Equal(2, lines.Count);
        Assert.NotEqual(lines[0].Points[0], lines[1].Points[0]);
        // The two lines are parallel, 12 apart.
        var dx = lines[0].Points[^1].X - lines[0].Points[0].X;
        var dy = lines[0].Points[^1].Y - lines[0].Points[0].Y;
        var length = Math.Sqrt(dx * dx + dy * dy);
        var distance = Math.Abs((lines[1].Points[0].X - lines[0].Points[0].X) * dy - (lines[1].Points[0].Y - lines[0].Points[0].Y) * dx) / length;
        Assert.Equal(12, distance, 0.01);
    }

    [Fact]
    public void Move_SpreadsRelationshipsInOppositeDirectionsToo()
    {
        var (editor, child, _, _, _) = Build(Relationship("parent", "child"));

        editor.Move(child, 0, 150);

        var forward = RouteOf(editor, "child", "parent");
        var backward = RouteOf(editor, "parent", "child");
        // Same pair of tables: the lines must not run on top of each other.
        var gap = DiagramHitTester.DistanceToSegment(
            new Avalonia.Point(forward.Points[0].X, forward.Points[0].Y), backward.Points[0], backward.Points[^1]);
        Assert.True(gap > 5, $"lines are only {gap} apart");
    }

    [Fact]
    public void Move_OfOverlappingBoxes_RunsTheLineBetweenTheCenters()
    {
        var (editor, child, parent, _, _) = Build();

        editor.Move(child, 450, 20);

        var route = RouteOf(editor, "child", "parent");
        Assert.All(route.Points, point =>
        {
            Assert.False(double.IsNaN(point.X) || double.IsNaN(point.Y));
            Assert.False(double.IsInfinity(point.X) || double.IsInfinity(point.Y));
        });
        var childBox = editor.Find(child)!;
        Assert.Equal(childBox.X + childBox.Width / 2, route.Points[0].X, 9);
        _ = parent;
    }

    [Fact]
    public void Move_OfTablesWithTheSameCenter_DoesNotFail()
    {
        var (editor, child, _, _, _) = Build();

        var result = editor.Move(child, 400, 0);

        Assert.NotNull(result);
        Assert.All(RouteOf(editor, "child", "parent").Points, point => Assert.False(double.IsNaN(point.X)));
    }

    [Fact]
    public void ContentBounds_BeforeAnyMove_AreTheLayoutSize()
    {
        var (editor, _, _, _, _) = Build();

        Assert.Equal(new Avalonia.Rect(0, 0, 626, 400), editor.ContentBounds);
    }

    [Fact]
    public void ContentBounds_FollowTheTablesOnceMoved()
    {
        var (editor, child, _, _, _) = Build();

        editor.Move(child, -500, -200);

        var bounds = editor.ContentBounds;
        Assert.Equal(-500, bounds.X, 9);
        Assert.Equal(-200, bounds.Y, 9);
        Assert.True(bounds.Right >= 600);
        Assert.True(bounds.Bottom >= 400);

        var result = editor.ToResult();
        Assert.Equal(bounds.Right, result.Width, 9);
        Assert.Equal(bounds.Bottom, result.Height, 9);
    }

    [Fact]
    public void Reset_PutsEverythingBack()
    {
        var (editor, child, _, _, layout) = Build();
        editor.Move(child, 100, 100);

        editor.Reset();

        Assert.False(editor.IsModified);
        Assert.Equal(layout.Tables, editor.Tables);
        Assert.Equal(layout.Routes, editor.Routes);
        Assert.Equal(new Avalonia.Rect(0, 0, 626, 400), editor.ContentBounds);
    }

    [Fact]
    public void Moving_DoesNotChangeTheOriginalLayout()
    {
        var (editor, child, _, _, layout) = Build();

        editor.Move(child, 100, 100);

        Assert.Equal(0, layout.Tables[0].X);
        Assert.Equal(new DiagramPoint(200, 50), layout.Routes[0].Points[0]);
    }
}
