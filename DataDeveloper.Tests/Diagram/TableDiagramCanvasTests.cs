using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using DataDeveloper.Data.Models.Diagram;
using DataDeveloper.Data.Services.Diagram;
using DataDeveloper.Diagram;
using Xunit;

namespace DataDeveloper.Tests.Diagram;

public sealed class TableDiagramCanvasTests
{
    private static readonly RawInputModifiers PrimaryModifier = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

    private static (Window Window, TableDiagramCanvas Canvas) Show(DiagramLayoutResult? layout = null)
    {
        var canvas = new TableDiagramCanvas();
        var window = new Window { Width = 800, Height = 600, Content = canvas };
        window.Show();
        canvas.Layout = layout ?? BuildLayout();
        return (window, canvas);
    }

    /// <summary>
    /// "order" at (0, 0) and "customer" at (300, 200), both 200 x 100, with order.customer_id pointing to customer.id.
    /// The content is 500 x 300, so in an 800 x 600 view it shows at 100% with its origin at (150, 150).
    /// </summary>
    private static DiagramLayoutResult BuildLayout()
    {
        var order = new DiagramTable
        {
            Name = "order",
            Columns =
            [
                new DiagramColumn { Name = "id", DataType = "int", IsPrimaryKey = true },
                new DiagramColumn { Name = "customer_id", DataType = "int", IsForeignKey = true }
            ]
        };
        var customer = new DiagramTable { Name = "customer", Columns = [new DiagramColumn { Name = "id", DataType = "int", IsPrimaryKey = true }] };
        var relationship = new DiagramRelationship
        {
            ConstraintName = "fk_customer",
            Source = new DiagramTableName(null, "order"),
            Target = new DiagramTableName(null, "customer"),
            TargetIsLoaded = true,
            Columns = [new DiagramColumnPair("customer_id", "id")]
        };

        return new DiagramLayoutResult
        {
            Tables = [new DiagramTablePlacement(order, 0, 0, 200, 100), new DiagramTablePlacement(customer, 300, 200, 200, 100)],
            Routes = [new DiagramRelationshipRoute(relationship, [new DiagramPoint(100, 100), new DiagramPoint(100, 250), new DiagramPoint(300, 250)])],
            Width = 500,
            Height = 300
        };
    }

    private static Point ToScreen(TableDiagramCanvas canvas, double worldX, double worldY) => canvas.Viewport.WorldToScreen(new Point(worldX, worldY));

    [AvaloniaFact]
    public void SettingTheLayout_FitsTheDiagramIntoTheView()
    {
        var (_, canvas) = Show();

        Assert.Equal(1, canvas.Viewport.Zoom);
        Assert.Equal(150, canvas.Viewport.OffsetX, 6);
        Assert.Equal(150, canvas.Viewport.OffsetY, 6);
    }

    [AvaloniaFact]
    public void SettingALargeLayout_ZoomsOutToFit()
    {
        var layout = new DiagramLayoutResult { Tables = BuildLayout().Tables, Routes = [], Width = 4000, Height = 2000 };

        var (_, canvas) = Show(layout);

        Assert.True(canvas.Viewport.Zoom < 0.25);
    }

    [AvaloniaFact]
    public void MouseWheel_ZoomsAroundThePointer()
    {
        var (window, canvas) = Show();
        var pointer = new Point(400, 300);
        var worldUnderPointer = canvas.Viewport.ScreenToWorld(pointer);

        window.MouseWheel(pointer, new Vector(0, 3));

        Assert.True(canvas.Viewport.Zoom > 1.2);
        var after = canvas.Viewport.WorldToScreen(worldUnderPointer);
        Assert.Equal(pointer.X, after.X, 6);
        Assert.Equal(pointer.Y, after.Y, 6);
    }

    [AvaloniaFact]
    public void MouseWheel_TheOtherWay_ZoomsOut()
    {
        var (window, canvas) = Show();

        window.MouseWheel(new Point(400, 300), new Vector(0, -3));

        Assert.True(canvas.Viewport.Zoom < 0.85);
    }

    [AvaloniaFact]
    public void Dragging_PansTheDiagramWithoutSelecting()
    {
        var (window, canvas) = Show();
        var start = canvas.Viewport;
        var selectionChanges = 0;
        canvas.SelectionChanged += (_, _) => selectionChanges++;

        window.MouseDown(new Point(700, 100), MouseButton.Left);
        window.MouseMove(new Point(740, 120));
        window.MouseMove(new Point(760, 130));
        window.MouseUp(new Point(760, 130), MouseButton.Left);

        Assert.Equal(start.OffsetX + 60, canvas.Viewport.OffsetX, 6);
        Assert.Equal(start.OffsetY + 30, canvas.Viewport.OffsetY, 6);
        Assert.Equal(start.Zoom, canvas.Viewport.Zoom);
        Assert.Equal(0, selectionChanges);
    }

    [AvaloniaFact]
    public void Dragging_WithTheMiddleButton_AlsoPans()
    {
        var (window, canvas) = Show();
        var start = canvas.Viewport;

        window.MouseDown(new Point(400, 100), MouseButton.Middle);
        window.MouseMove(new Point(380, 110));
        window.MouseUp(new Point(380, 110), MouseButton.Middle);

        Assert.Equal(start.OffsetX - 20, canvas.Viewport.OffsetX, 6);
        Assert.Equal(start.OffsetY + 10, canvas.Viewport.OffsetY, 6);
    }

    [AvaloniaFact]
    public void Clicking_ATable_SelectsIt()
    {
        var (window, canvas) = Show();
        var selectionChanges = 0;
        canvas.SelectionChanged += (_, _) => selectionChanges++;

        var header = ToScreen(canvas, 100, 10);
        window.MouseDown(header, MouseButton.Left);
        window.MouseUp(header, MouseButton.Left);

        Assert.Equal("order", canvas.SelectedTable!.Table.Name);
        Assert.Null(canvas.SelectedRelationship);
        Assert.Equal(1, selectionChanges);
    }

    [AvaloniaFact]
    public void Clicking_AForeignKeyColumn_SelectsItsRelationship()
    {
        var (window, canvas) = Show();

        var row = ToScreen(canvas, 100, TableBoxMetrics.RowTop(1) + 5);
        window.MouseDown(row, MouseButton.Left);
        window.MouseUp(row, MouseButton.Left);

        Assert.Equal("fk_customer", canvas.SelectedRelationship!.Relationship.ConstraintName);
    }

    [AvaloniaFact]
    public void Clicking_TheReferencedColumn_SelectsTheSameRelationship()
    {
        var (window, canvas) = Show();

        var row = ToScreen(canvas, 400, TableBoxMetrics.RowTop(0) + 205);
        window.MouseDown(row, MouseButton.Left);
        window.MouseUp(row, MouseButton.Left);

        Assert.Equal("customer", canvas.SelectedTable!.Table.Name);
        Assert.Equal("fk_customer", canvas.SelectedRelationship!.Relationship.ConstraintName);
    }

    [AvaloniaFact]
    public void Clicking_ALine_SelectsItsRelationship()
    {
        var (window, canvas) = Show();

        var onLine = ToScreen(canvas, 200, 252);
        window.MouseDown(onLine, MouseButton.Left);
        window.MouseUp(onLine, MouseButton.Left);

        Assert.Equal("fk_customer", canvas.SelectedRelationship!.Relationship.ConstraintName);
        Assert.Null(canvas.SelectedTable);
    }

    [AvaloniaFact]
    public void Clicking_TheEmptyArea_ClearsTheSelection()
    {
        var (window, canvas) = Show();
        var header = ToScreen(canvas, 100, 10);
        window.MouseDown(header, MouseButton.Left);
        window.MouseUp(header, MouseButton.Left);

        window.MouseDown(new Point(750, 80), MouseButton.Left);
        window.MouseUp(new Point(750, 80), MouseButton.Left);

        Assert.Null(canvas.SelectedTable);
        Assert.Null(canvas.SelectedRelationship);
    }

    private static void Drag(Window window, Point from, params Point[] through)
    {
        window.MouseDown(from, MouseButton.Left);
        foreach (var point in through)
            window.MouseMove(point);
        window.MouseUp(through[^1], MouseButton.Left);
    }

    private static DiagramTablePlacement CurrentPlacement(TableDiagramCanvas canvas, string name)
    {
        return canvas.CurrentLayout!.Tables.Single(placement => placement.Table.Name == name);
    }

    [AvaloniaFact]
    public void DraggingABox_MovesItAndNotTheView()
    {
        var (window, canvas) = Show();
        var viewport = canvas.Viewport;

        Drag(window, ToScreen(canvas, 100, 10), new Point(280, 190), new Point(310, 200));

        var order = CurrentPlacement(canvas, "order");
        Assert.Equal(60, order.X, 6);
        Assert.Equal(40, order.Y, 6);
        Assert.Equal(viewport, canvas.Viewport);
        Assert.True(canvas.HasMovedTables);
    }

    [AvaloniaFact]
    public void DraggingABox_SelectsIt()
    {
        var (window, canvas) = Show();
        var selectionChanges = 0;
        canvas.SelectionChanged += (_, _) => selectionChanges++;

        Drag(window, ToScreen(canvas, 100, 10), new Point(200, 200), new Point(220, 210));

        Assert.Equal("order", canvas.SelectedTable!.Table.Name);
        Assert.Equal(1, selectionChanges);
        Assert.Equal(CurrentPlacement(canvas, "order"), canvas.SelectedTable);
    }

    [AvaloniaFact]
    public void DraggingABox_ByAColumnRow_AlsoMovesIt()
    {
        var (window, canvas) = Show();

        Drag(window, ToScreen(canvas, 100, TableBoxMetrics.RowTop(1) + 5), new Point(260, 230), new Point(270, 250));

        Assert.True(CurrentPlacement(canvas, "order").X > 0);
        Assert.True(canvas.HasMovedTables);
    }

    [AvaloniaFact]
    public void DraggingABox_WhenZoomedOut_MovesItByTheDistanceInTheDiagram()
    {
        var (window, canvas) = Show();
        canvas.Viewport = new DiagramViewport(0.5, 100, 100);
        var header = ToScreen(canvas, 100, 10);

        Drag(window, header, new Point(header.X + 20, header.Y), new Point(header.X + 50, header.Y + 25));

        var order = CurrentPlacement(canvas, "order");
        Assert.Equal(100, order.X, 6);
        Assert.Equal(50, order.Y, 6);
    }

    [AvaloniaFact]
    public void DraggingABox_RedrawsItsLines()
    {
        var (window, canvas) = Show();
        var original = canvas.Layout!.Routes[0];

        Drag(window, ToScreen(canvas, 100, 10), new Point(250, 300), new Point(250, 400));

        var route = canvas.CurrentLayout!.Routes[0];
        Assert.NotSame(original, route);
        Assert.NotEqual(original.Points, route.Points);
        Assert.Equal("fk_customer", route.Relationship.ConstraintName);
    }

    [AvaloniaFact]
    public void DraggingABox_KeepsTheSelectedRelationshipSelected()
    {
        var (window, canvas) = Show();
        var row = ToScreen(canvas, 100, TableBoxMetrics.RowTop(1) + 5);
        window.MouseDown(row, MouseButton.Left);
        window.MouseUp(row, MouseButton.Left);

        Drag(window, ToScreen(canvas, 100, 10), new Point(250, 300), new Point(250, 400));

        Assert.Equal("fk_customer", canvas.SelectedRelationship!.Relationship.ConstraintName);
    }

    [AvaloniaFact]
    public void ClickingABox_DoesNotMoveIt()
    {
        var (window, canvas) = Show();

        var header = ToScreen(canvas, 100, 10);
        window.MouseDown(header, MouseButton.Left);
        window.MouseMove(new Point(header.X + 1, header.Y + 1));
        window.MouseUp(new Point(header.X + 1, header.Y + 1), MouseButton.Left);

        Assert.False(canvas.HasMovedTables);
        Assert.Equal("order", canvas.SelectedTable!.Table.Name);
    }

    [AvaloniaFact]
    public void DraggingALine_StillPansTheView()
    {
        var (window, canvas) = Show();
        var start = canvas.Viewport;

        Drag(window, ToScreen(canvas, 200, 252), new Point(260, 300), new Point(300, 320));

        Assert.False(canvas.HasMovedTables);
        // Pressed at (350, 402), released at (300, 320).
        Assert.Equal(start.OffsetX - 50, canvas.Viewport.OffsetX, 6);
        Assert.Equal(start.OffsetY - 82, canvas.Viewport.OffsetY, 6);
    }

    [AvaloniaFact]
    public void FitToView_AfterMovingABoxFarAway_ShowsTheWholeDiagramAgain()
    {
        var (window, canvas) = Show();

        var header = ToScreen(canvas, 100, 10);
        Drag(window, header, new Point(header.X + 10, header.Y), new Point(header.X - 3000, header.Y));
        canvas.FitToView();

        Assert.True(canvas.Viewport.Zoom < 0.3);
        var order = CurrentPlacement(canvas, "order");
        var topLeft = canvas.Viewport.WorldToScreen(new Point(order.X, order.Y));
        Assert.InRange(topLeft.X, 0, 800);
    }

    [AvaloniaFact]
    public void ResetPositions_PutsTheBoxesBack()
    {
        var (window, canvas) = Show();
        Drag(window, ToScreen(canvas, 100, 10), new Point(250, 300), new Point(300, 400));

        canvas.ResetPositions();

        Assert.False(canvas.HasMovedTables);
        Assert.Equal(0, CurrentPlacement(canvas, "order").X, 6);
        Assert.Equal(1, canvas.Viewport.Zoom, 6);
        Assert.Null(canvas.SelectedTable);
    }

    [AvaloniaFact]
    public void SettingANewLayout_DiscardsTheMovedPositions()
    {
        var (window, canvas) = Show();
        Drag(window, ToScreen(canvas, 100, 10), new Point(250, 300), new Point(300, 400));

        canvas.Layout = BuildLayout();

        Assert.False(canvas.HasMovedTables);
        Assert.Equal(0, CurrentPlacement(canvas, "order").X, 6);
    }

    [AvaloniaFact]
    public void PrimaryModifierWithZero_FitsTheDiagramAgain()
    {
        var (window, canvas) = Show();
        window.MouseWheel(new Point(400, 300), new Vector(0, 5));
        window.MouseDown(new Point(700, 100), MouseButton.Left);
        window.MouseMove(new Point(600, 50));
        window.MouseUp(new Point(600, 50), MouseButton.Left);
        canvas.Focus();

        window.KeyPress(Key.D0, PrimaryModifier, PhysicalKey.Digit0, "0");

        Assert.Equal(1, canvas.Viewport.Zoom, 6);
        Assert.Equal(150, canvas.Viewport.OffsetX, 6);
        Assert.Equal(150, canvas.Viewport.OffsetY, 6);
    }

    [AvaloniaFact]
    public void PrimaryModifierWithPlusAndMinus_ZoomsInAndOut()
    {
        var (window, canvas) = Show();
        canvas.Focus();

        window.KeyPress(Key.OemPlus, PrimaryModifier, PhysicalKey.Equal, "=");
        var zoomedIn = canvas.Viewport.Zoom;
        window.KeyPress(Key.OemMinus, PrimaryModifier, PhysicalKey.Minus, "-");

        Assert.True(zoomedIn > 1);
        Assert.Equal(1, canvas.Viewport.Zoom, 6);
    }

    [AvaloniaFact]
    public void KeysWithoutThePrimaryModifier_AreIgnored()
    {
        var (window, canvas) = Show();
        canvas.Focus();

        window.KeyPress(Key.OemPlus, RawInputModifiers.None, PhysicalKey.Equal, "=");

        Assert.Equal(1, canvas.Viewport.Zoom);
    }

    [AvaloniaFact]
    public void CreateMeasure_SizesEachTableBox()
    {
        var layout = BuildLayout();
        var diagram = new TableDiagram(layout.Tables.Select(placement => placement.Table).ToList(), []);

        var measure = TableDiagramCanvas.CreateMeasure(diagram);
        var size = measure(layout.Tables[0].Table);

        Assert.Equal(TableBoxMetrics.HeaderHeight + 2 * TableBoxMetrics.RowHeight + TableBoxMetrics.BottomPadding, size.Height);
        Assert.InRange(size.Width, TableBoxMetrics.MinWidth, TableBoxMetrics.MaxWidth);
    }

    private static DiagramTablePlacement PlacementOf(TableDiagramCanvas canvas, string name) =>
        canvas.CurrentLayout!.Tables.Single(placement => placement.Table.Name == name);

    private static List<DiagramViewState> Record(TableDiagramCanvas canvas)
    {
        var states = new List<DiagramViewState>();
        canvas.ViewStateChanged += (_, state) => states.Add(state);
        return states;
    }

    private static readonly DiagramViewState Saved = new()
    {
        Viewport = new DiagramViewport(0.5, 10, 20),
        Tables = [new DiagramSavedPosition(null, "ORDER", 700, 40), new DiagramSavedPosition(null, "gone", 1, 2)]
    };

    [AvaloniaFact]
    public void ASavedState_SetBeforeTheLayout_PlacesTheTablesAndRestoresZoomAndPan()
    {
        var canvas = new TableDiagramCanvas { SavedState = Saved };
        var window = new Window { Width = 800, Height = 600, Content = canvas };
        window.Show();

        canvas.Layout = BuildLayout();

        Assert.Equal((700d, 40d), (PlacementOf(canvas, "order").X, PlacementOf(canvas, "order").Y));
        Assert.Equal((300d, 200d), (PlacementOf(canvas, "customer").X, PlacementOf(canvas, "customer").Y));
        Assert.Equal(new DiagramViewport(0.5, 10, 20), canvas.Viewport);
    }

    [AvaloniaFact]
    public void ASavedState_SetAfterTheLayout_IsAppliedToo()
    {
        var (_, canvas) = Show();
        var states = Record(canvas);

        canvas.SavedState = Saved;

        Assert.Equal(700, PlacementOf(canvas, "order").X);
        Assert.Equal(0.5, canvas.Viewport.Zoom);
        Assert.Empty(states);
    }

    [AvaloniaFact]
    public void ANewLayout_GetsTheSavedState()
    {
        var (_, canvas) = Show();
        canvas.SavedState = Saved;

        canvas.Layout = BuildLayout();

        Assert.Equal(700, PlacementOf(canvas, "order").X);
        Assert.Equal(new DiagramViewport(0.5, 10, 20), canvas.Viewport);
    }

    [AvaloniaFact]
    public void ASavedStateWithoutViewport_FitsTheMovedDiagram()
    {
        var (_, canvas) = Show();

        canvas.SavedState = new DiagramViewState { Tables = [new DiagramSavedPosition(null, "order", 2000, 0)] };

        Assert.True(canvas.Viewport.Zoom < 0.5);
    }

    [AvaloniaFact]
    public void ASavedZoomOutOfRange_IsClamped()
    {
        var (_, canvas) = Show();

        canvas.SavedState = new DiagramViewState { Viewport = new DiagramViewport(100, 0, 0) };

        Assert.Equal(DiagramViewport.MaxZoom, canvas.Viewport.Zoom);
    }

    [AvaloniaFact]
    public void ZoomingWithTheWheel_ReportsTheViewport()
    {
        var (window, canvas) = Show();
        var states = Record(canvas);

        window.MouseWheel(new Point(400, 300), new Vector(0, 2));

        Assert.Equal(canvas.Viewport, Assert.Single(states).Viewport);
        Assert.Empty(states[0].Tables);
    }

    [AvaloniaFact]
    public void DraggingATable_ReportsItsPosition()
    {
        var (window, canvas) = Show();
        var states = Record(canvas);
        var start = ToScreen(canvas, 50, 10);

        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(start + new Vector(40, 30), RawInputModifiers.LeftMouseButton);
        window.MouseUp(start + new Vector(40, 30), MouseButton.Left);

        var position = Assert.Single(states[^1].Tables);
        Assert.Equal("order", position.Name);
        Assert.Equal(40, position.X, 6);
        Assert.Equal(30, position.Y, 6);
    }

    [AvaloniaFact]
    public void ClickingWithoutMoving_ReportsNothing()
    {
        var (window, canvas) = Show();
        var states = Record(canvas);
        var point = ToScreen(canvas, 50, 10);

        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);

        Assert.Empty(states);
    }

    [AvaloniaFact]
    public void SavingAgain_KeepsThePositionsOfTablesThatAreNotShown()
    {
        var (_, canvas) = Show();
        canvas.SavedState = Saved;

        canvas.ZoomIn();

        var tables = canvas.CaptureViewState().Tables;
        Assert.Contains(tables, position => position.Name == "gone");
        Assert.Contains(tables, position => position.Name == "order" && position.X == 700);
        Assert.Equal(2, tables.Count);
    }

    [AvaloniaFact]
    public void ResetPositions_ForgetsEverythingSaved()
    {
        var (_, canvas) = Show();
        canvas.SavedState = Saved;
        var states = Record(canvas);
        var resets = 0;
        canvas.LayoutReset += (_, _) => resets++;

        canvas.ResetPositions();

        Assert.Equal(1, resets);
        Assert.Empty(states);
        Assert.Equal(0, PlacementOf(canvas, "order").X);
        Assert.Empty(canvas.CaptureViewState().Tables);
        Assert.Equal(1, canvas.Viewport.Zoom);
    }
}
