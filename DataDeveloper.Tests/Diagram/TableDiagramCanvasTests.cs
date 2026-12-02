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
}
