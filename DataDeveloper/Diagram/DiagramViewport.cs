using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;

namespace DataDeveloper.Diagram;

/// <summary>
/// Maps diagram coordinates ("world") to the control's pixels: <c>screen = world * Zoom + Offset</c>.
/// Immutable; every operation returns the new viewport.
/// </summary>
public readonly record struct DiagramViewport(double Zoom, double OffsetX, double OffsetY)
{
    public const double MinZoom = 0.05;
    public const double MaxZoom = 4;

    public static DiagramViewport Identity => new(1, 0, 0);

    public Point WorldToScreen(Point world) => new(world.X * Zoom + OffsetX, world.Y * Zoom + OffsetY);

    public Point ScreenToWorld(Point screen) => new((screen.X - OffsetX) / Zoom, (screen.Y - OffsetY) / Zoom);

    /// <summary>
    /// The part of the diagram that shows in a control of the given size.
    /// </summary>
    public Rect VisibleWorldRect(Size viewSize)
    {
        var topLeft = ScreenToWorld(new Point(0, 0));
        return new Rect(topLeft.X, topLeft.Y, viewSize.Width / Zoom, viewSize.Height / Zoom);
    }

    /// <summary>
    /// Multiplies the zoom by <paramref name="factor"/> (within the limits), keeping the diagram point
    /// under <paramref name="screenPoint"/> where it is.
    /// </summary>
    public DiagramViewport ZoomAt(double factor, Point screenPoint)
    {
        return ZoomTo(Zoom * factor, screenPoint);
    }

    /// <summary>
    /// Sets the zoom (within the limits), keeping the diagram point under <paramref name="screenPoint"/> where it is.
    /// </summary>
    public DiagramViewport ZoomTo(double zoom, Point screenPoint)
    {
        var clamped = Math.Clamp(zoom, MinZoom, MaxZoom);
        var ratio = clamped / Zoom;
        return new DiagramViewport(
            clamped,
            screenPoint.X - (screenPoint.X - OffsetX) * ratio,
            screenPoint.Y - (screenPoint.Y - OffsetY) * ratio);
    }

    public DiagramViewport PanBy(double deltaX, double deltaY)
    {
        return this with { OffsetX = OffsetX + deltaX, OffsetY = OffsetY + deltaY };
    }

    /// <summary>
    /// The viewport that shows all of <paramref name="content"/>, centered, with <paramref name="padding"/>
    /// around it. It does not zoom in past 100%, so a small diagram is not blown up.
    /// </summary>
    public static DiagramViewport Fit(Rect content, Size viewSize, double padding = 32)
    {
        if (content.Width <= 0 || content.Height <= 0 || viewSize.Width <= 0 || viewSize.Height <= 0)
            return Identity;

        var availableWidth = Math.Max(1, viewSize.Width - 2 * padding);
        var availableHeight = Math.Max(1, viewSize.Height - 2 * padding);
        var zoom = Math.Clamp(Math.Min(availableWidth / content.Width, availableHeight / content.Height), MinZoom, 1);

        return new DiagramViewport(
            zoom,
            (viewSize.Width - content.Width * zoom) / 2 - content.X * zoom,
            (viewSize.Height - content.Height * zoom) / 2 - content.Y * zoom);
    }
}
