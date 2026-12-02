using Avalonia;
using DataDeveloper.Diagram;
using Xunit;

namespace DataDeveloper.Tests.Diagram;

public sealed class DiagramViewportTests
{
    [Fact]
    public void WorldAndScreenConversionsAreInverse()
    {
        var viewport = new DiagramViewport(1.7, 120, -45);
        var world = new Point(33, 210);

        var roundTrip = viewport.ScreenToWorld(viewport.WorldToScreen(world));

        Assert.Equal(world.X, roundTrip.X, 9);
        Assert.Equal(world.Y, roundTrip.Y, 9);
    }

    [Theory]
    [InlineData(1.0, 2.0, 100, 80)]
    [InlineData(0.5, 0.5, 300, 20)]
    [InlineData(1.0, 1.25, 0, 0)]
    public void ZoomAt_KeepsThePointUnderTheCursorStill(double zoom, double factor, double cursorX, double cursorY)
    {
        var viewport = new DiagramViewport(zoom, 40, -10);
        var cursor = new Point(cursorX, cursorY);
        var worldUnderCursor = viewport.ScreenToWorld(cursor);

        var zoomed = viewport.ZoomAt(factor, cursor);

        var after = zoomed.WorldToScreen(worldUnderCursor);
        Assert.Equal(cursor.X, after.X, 9);
        Assert.Equal(cursor.Y, after.Y, 9);
        Assert.Equal(zoom * factor, zoomed.Zoom, 9);
    }

    [Fact]
    public void ZoomAt_StaysWithinTheLimits()
    {
        var viewport = DiagramViewport.Identity;

        Assert.Equal(DiagramViewport.MaxZoom, viewport.ZoomAt(1000, new Point(10, 10)).Zoom);
        Assert.Equal(DiagramViewport.MinZoom, viewport.ZoomAt(0.0001, new Point(10, 10)).Zoom);
    }

    [Fact]
    public void ZoomAt_AtTheLimit_DoesNotMoveTheDiagram()
    {
        var atMax = new DiagramViewport(DiagramViewport.MaxZoom, 10, 20);

        Assert.Equal(atMax, atMax.ZoomAt(2, new Point(50, 50)));
    }

    [Fact]
    public void PanBy_MovesTheOffsetOnly()
    {
        var panned = new DiagramViewport(2, 10, 20).PanBy(5, -8);

        Assert.Equal(new DiagramViewport(2, 15, 12), panned);
    }

    [Fact]
    public void VisibleWorldRect_AccountsForZoomAndOffset()
    {
        var visible = new DiagramViewport(2, 100, 50).VisibleWorldRect(new Size(400, 300));

        Assert.Equal(new Rect(-50, -25, 200, 150), visible);
    }

    [Fact]
    public void Fit_CentersContentAndShowsItAllWithPadding()
    {
        var content = new Rect(0, 0, 1000, 500);
        var view = new Size(500, 400);

        var viewport = DiagramViewport.Fit(content, view, padding: 20);

        // Width decides: (500 - 40) / 1000.
        Assert.Equal(0.46, viewport.Zoom, 9);
        var topLeft = viewport.WorldToScreen(new Point(0, 0));
        var bottomRight = viewport.WorldToScreen(new Point(1000, 500));
        Assert.Equal(20, topLeft.X, 9);
        Assert.Equal(view.Width - 20, bottomRight.X, 9);
        Assert.Equal(view.Height - bottomRight.Y, topLeft.Y, 9);
    }

    [Fact]
    public void Fit_DoesNotZoomInPastOneHundredPercent()
    {
        var viewport = DiagramViewport.Fit(new Rect(0, 0, 100, 50), new Size(2000, 1000));

        Assert.Equal(1, viewport.Zoom);
        var center = viewport.WorldToScreen(new Point(50, 25));
        Assert.Equal(1000, center.X, 9);
        Assert.Equal(500, center.Y, 9);
    }

    [Fact]
    public void Fit_OfContentWithAnOrigin_ShowsItInTheMiddle()
    {
        var viewport = DiagramViewport.Fit(new Rect(500, 300, 100, 100), new Size(400, 400), padding: 0);

        var center = viewport.WorldToScreen(new Point(550, 350));
        Assert.Equal(200, center.X, 9);
        Assert.Equal(200, center.Y, 9);
    }

    [Theory]
    [InlineData(0, 0, 100, 100)]
    [InlineData(100, 100, 0, 0)]
    [InlineData(100, 100, 0, 50)]
    public void Fit_WithAnEmptyContentOrView_ReturnsIdentity(double contentWidth, double contentHeight, double viewWidth, double viewHeight)
    {
        Assert.Equal(DiagramViewport.Identity, DiagramViewport.Fit(new Rect(0, 0, contentWidth, contentHeight), new Size(viewWidth, viewHeight)));
    }
}
