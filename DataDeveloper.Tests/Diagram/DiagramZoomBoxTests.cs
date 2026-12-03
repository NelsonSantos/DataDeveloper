using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DataDeveloper.Data.Models.Diagram;
using DataDeveloper.Data.Services.Diagram;
using DataDeveloper.Diagram;
using Xunit;

namespace DataDeveloper.Tests.Diagram;

public sealed class DiagramZoomBoxTests
{
    private sealed record Setup(Window Window, TableDiagramCanvas Canvas, DiagramZoomBox Box, List<DiagramViewState> Changes);

    private static Setup Show()
    {
        var canvas = new TableDiagramCanvas { Width = 800, Height = 600 };
        var box = new DiagramZoomBox { Width = 100, Canvas = canvas };
        var window = new Window { Width = 800, Height = 700, Content = new StackPanel { Children = { box, canvas } } };
        window.Show();

        var table = new DiagramTable { Name = "order", Columns = [new DiagramColumn { Name = "id", DataType = "int" }] };
        canvas.Layout = new DiagramLayoutResult
        {
            Tables = [new DiagramTablePlacement(table, 0, 0, 200, 100)],
            Routes = [],
            Width = 200,
            Height = 100
        };

        var changes = new List<DiagramViewState>();
        canvas.ViewStateChanged += (_, state) => changes.Add(state);
        Dispatcher.UIThread.RunJobs();
        return new Setup(window, canvas, box, changes);
    }

    private static void Type(Setup setup, string text)
    {
        var input = setup.Box.GetVisualDescendants().OfType<TextBox>().Single();
        input.Focus();
        input.SelectAll();
        setup.Window.KeyTextInput(text);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Press(Setup setup, PhysicalKey key)
    {
        setup.Window.KeyPressQwerty(key, RawInputModifiers.None);
        setup.Window.KeyReleaseQwerty(key, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static Point ViewCenter(Setup setup) => new(setup.Canvas.Bounds.Width / 2, setup.Canvas.Bounds.Height / 2);

    [AvaloniaFact]
    public void ShowsTheZoomOfTheCanvas_WithoutReportingAChange()
    {
        var setup = Show();

        Assert.Equal("100%", setup.Box.Text);
        Assert.Empty(setup.Changes);
    }

    [AvaloniaFact]
    public void FollowsTheZoomButtons()
    {
        var setup = Show();

        setup.Canvas.ZoomIn();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("125%", setup.Box.Text);
        Assert.Single(setup.Changes);
    }

    [AvaloniaFact]
    public void FollowsTheMouseWheel()
    {
        var setup = Show();
        var point = setup.Canvas.TranslatePoint(new Point(100, 100), setup.Window)!.Value;

        setup.Window.MouseWheel(point, new Vector(0, 1));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("110%", setup.Box.Text);
    }

    [AvaloniaTheory]
    [InlineData(0.2, 1.2, "120%")]
    [InlineData(-0.2, 0.8, "80%")]
    public void FollowsTheTrackpadPinch_AroundThePointer(double magnification, double zoom, string shown)
    {
        var setup = Show();
        var local = new Point(100, 100);
        var before = setup.Canvas.Viewport.ScreenToWorld(local);

        setup.Canvas.RaiseEvent(new PointerDeltaEventArgs(
            InputElement.PointerTouchPadGestureMagnifyEvent,
            setup.Canvas,
            new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true),
            setup.Window,
            setup.Canvas.TranslatePoint(local, setup.Window)!.Value,
            0,
            new PointerPointProperties(),
            KeyModifiers.None,
            new Vector(magnification, magnification)));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(zoom, setup.Canvas.Viewport.Zoom, 6);
        Assert.Equal(shown, setup.Box.Text);
        var after = setup.Canvas.Viewport.ScreenToWorld(local);
        Assert.Equal(before.X, after.X, 6);
        Assert.Equal(before.Y, after.Y, 6);
        Assert.Single(setup.Changes);
    }

    [AvaloniaFact]
    public void TheText_IsCenteredInTheBox()
    {
        var setup = Show();

        var text = setup.Box.GetVisualDescendants().OfType<TextPresenter>().Single();
        var top = text.TranslatePoint(default, setup.Box)!.Value.Y;
        var bottom = setup.Box.Bounds.Height - top - text.Bounds.Height;

        Assert.Equal(top, bottom, 1.0);
        Assert.Equal(TextAlignment.Center, text.TextAlignment);
    }

    [AvaloniaFact]
    public void ChoosingAPreset_ZoomsAroundTheCenterOfTheView()
    {
        var setup = Show();
        var center = setup.Canvas.Viewport.ScreenToWorld(ViewCenter(setup));

        setup.Box.SelectedItem = "50%";
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(0.5, setup.Canvas.Viewport.Zoom, 6);
        Assert.Equal("50%", setup.Box.Text);
        var after = setup.Canvas.Viewport.ScreenToWorld(ViewCenter(setup));
        Assert.Equal(center.X, after.X, 6);
        Assert.Equal(center.Y, after.Y, 6);
        Assert.Equal(0.5, Assert.Single(setup.Changes).Viewport!.Value.Zoom, 6);
    }

    [AvaloniaFact]
    public void ChoosingFit_FitsTheDiagramAndShowsTheResult()
    {
        var setup = Show();
        setup.Canvas.SetZoom(3);
        Dispatcher.UIThread.RunJobs();

        setup.Box.SelectedItem = DiagramZoomText.Fit;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(1, setup.Canvas.Viewport.Zoom, 6);
        Assert.Equal("100%", setup.Box.Text);
    }

    [AvaloniaTheory]
    [InlineData("80", 0.8, "80%")]
    [InlineData("135 %", 1.35, "135%")]
    [InlineData("9000", DiagramViewport.MaxZoom, "400%")]
    [InlineData("1", DiagramViewport.MinZoom, "5%")]
    public void TypingAValueAndPressingEnter_AppliesItWithinTheLimits(string typed, double zoom, string shown)
    {
        var setup = Show();

        Type(setup, typed);
        Press(setup, PhysicalKey.Enter);

        Assert.Equal(zoom, setup.Canvas.Viewport.Zoom, 6);
        Assert.Equal(shown, setup.Box.Text);
    }

    [AvaloniaFact]
    public void LeavingTheBox_AppliesTheTypedValue()
    {
        var setup = Show();
        Type(setup, "60");

        setup.Canvas.Focus();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(0.6, setup.Canvas.Viewport.Zoom, 6);
        Assert.Equal("60%", setup.Box.Text);
    }

    [AvaloniaTheory]
    [InlineData("abc")]
    [InlineData("-50")]
    [InlineData("0")]
    public void InvalidText_BringsTheCurrentValueBack(string typed)
    {
        var setup = Show();

        Type(setup, typed);
        Press(setup, PhysicalKey.Enter);

        Assert.Equal(1, setup.Canvas.Viewport.Zoom);
        Assert.Equal("100%", setup.Box.Text);
        Assert.Empty(setup.Changes);
    }

    [AvaloniaFact]
    public void Escape_DiscardsTheTypedValue()
    {
        var setup = Show();
        Type(setup, "60");

        Press(setup, PhysicalKey.Escape);

        Assert.Equal(1, setup.Canvas.Viewport.Zoom);
        Assert.Equal("100%", setup.Box.Text);
    }

    [AvaloniaFact]
    public void LeavingTheBoxUntouched_DoesNotNudgeARoundedZoom()
    {
        var setup = Show();
        setup.Canvas.SetZoom(1.0 / 3);
        Dispatcher.UIThread.RunJobs();
        setup.Changes.Clear();

        setup.Box.GetVisualDescendants().OfType<TextBox>().Single().Focus();
        setup.Canvas.Focus();
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(1.0 / 3, setup.Canvas.Viewport.Zoom, 9);
        Assert.Empty(setup.Changes);
    }
}
