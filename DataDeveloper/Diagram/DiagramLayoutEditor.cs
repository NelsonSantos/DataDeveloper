using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using DataDeveloper.Data.Models.Diagram;
using DataDeveloper.Data.Services.Diagram;

namespace DataDeveloper.Diagram;

/// <summary>
/// A layout the user can change by moving tables. The lines of the moved table are redrawn as straight
/// lines between the borders of the boxes; the other lines keep the route the layout gave them.
/// </summary>
public sealed class DiagramLayoutEditor
{
    /// <summary>
    /// Distance between parallel lines of relationships that join the same two tables.
    /// </summary>
    private const double ParallelSpacing = 12;

    private readonly DiagramLayoutResult _original;
    private List<DiagramTablePlacement> _placements;
    private List<DiagramRelationshipRoute> _routes;
    private readonly HashSet<DiagramTable> _moved = new(ReferenceEqualityComparer.Instance);

    public DiagramLayoutEditor(DiagramLayoutResult original)
    {
        _original = original;
        _placements = [.. original.Tables];
        _routes = [.. original.Routes];
    }

    /// <summary>
    /// The boxes in drawing order: the last one is on top.
    /// </summary>
    public IReadOnlyList<DiagramTablePlacement> Tables => _placements;

    public IReadOnlyList<DiagramRelationshipRoute> Routes => _routes;

    /// <summary>
    /// Whether any table was moved since the layout was set or last reset.
    /// </summary>
    public bool IsModified { get; private set; }

    /// <summary>
    /// The tables that were moved, where they are now, in drawing order.
    /// </summary>
    public IEnumerable<DiagramTablePlacement> MovedTables => _placements.Where(placement => _moved.Contains(placement.Table));

    /// <summary>
    /// The area the boxes and lines take. Starts as the size the layout reported, from the origin, and
    /// follows the tables once they are moved.
    /// </summary>
    public Rect ContentBounds
    {
        get
        {
            if (!IsModified)
                return new Rect(0, 0, _original.Width, _original.Height);

            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;

            foreach (var placement in _placements)
            {
                minX = Math.Min(minX, placement.X);
                minY = Math.Min(minY, placement.Y);
                maxX = Math.Max(maxX, placement.X + placement.Width);
                maxY = Math.Max(maxY, placement.Y + placement.Height);
            }

            foreach (var point in _routes.SelectMany(route => route.Points))
            {
                minX = Math.Min(minX, point.X);
                minY = Math.Min(minY, point.Y);
                maxX = Math.Max(maxX, point.X);
                maxY = Math.Max(maxY, point.Y);
            }

            return minX > maxX ? default : new Rect(minX, minY, maxX - minX, maxY - minY);
        }
    }

    public DiagramTablePlacement? Find(DiagramTable table) => _placements.FirstOrDefault(placement => ReferenceEquals(placement.Table, table));

    /// <summary>
    /// Moves a table by the given distance, brings it to the front and redraws its lines.
    /// </summary>
    /// <returns>The box in its new place and the lines that were replaced, or null when the table is not in the layout.</returns>
    public DiagramMoveResult? Move(DiagramTable table, double deltaX, double deltaY)
    {
        var index = _placements.FindIndex(placement => ReferenceEquals(placement.Table, table));
        if (index < 0)
            return null;

        var moved = _placements[index] with { X = _placements[index].X + deltaX, Y = _placements[index].Y + deltaY };
        _placements.RemoveAt(index);
        _placements.Add(moved);
        IsModified = true;
        _moved.Add(table);

        var replaced = new List<(DiagramRelationshipRoute Old, DiagramRelationshipRoute New)>();
        var movedKey = TableDiagram.KeyOf(table.Schema, table.Name);

        for (var routeIndex = 0; routeIndex < _routes.Count; routeIndex++)
        {
            var route = _routes[routeIndex];
            var relationship = route.Relationship;
            var sourceKey = TableDiagram.KeyOf(relationship.Source.Schema, relationship.Source.Name);
            var targetKey = TableDiagram.KeyOf(relationship.Target.Schema, relationship.Target.Name);

            if (sourceKey != movedKey && targetKey != movedKey)
                continue;

            var updated = relationship.IsSelfReference
                ? route with { Points = route.Points.Select(point => new DiagramPoint(point.X + deltaX, point.Y + deltaY)).ToList() }
                : Reroute(route);

            _routes[routeIndex] = updated;
            replaced.Add((route, updated));
        }

        return new DiagramMoveResult(moved, replaced);
    }

    /// <summary>
    /// Moves a table to the given position, as <see cref="Move"/> does.
    /// </summary>
    public DiagramMoveResult? MoveTo(DiagramTable table, double x, double y)
    {
        var placement = Find(table);
        return placement is null ? null : Move(table, x - placement.X, y - placement.Y);
    }

    /// <summary>
    /// Puts every table and line back where the layout placed them.
    /// </summary>
    public void Reset()
    {
        _placements = [.. _original.Tables];
        _routes = [.. _original.Routes];
        _moved.Clear();
        IsModified = false;
    }

    public DiagramLayoutResult ToResult()
    {
        var bounds = ContentBounds;
        return new DiagramLayoutResult
        {
            Tables = [.. _placements],
            Routes = [.. _routes],
            Width = bounds.X + bounds.Width,
            Height = bounds.Y + bounds.Height
        };
    }

    private DiagramRelationshipRoute Reroute(DiagramRelationshipRoute route)
    {
        var relationship = route.Relationship;
        var source = FindByName(relationship.Source);
        var target = FindByName(relationship.Target);
        if (source is null || target is null)
            return route;

        // Relationships that join the same two tables (in either direction) are spread side by side.
        var pairKey = PairKey(relationship);
        var siblings = _routes.Where(other => PairKey(other.Relationship) == pairKey && !other.Relationship.IsSelfReference).ToList();
        var position = siblings.FindIndex(other => ReferenceEquals(other.Relationship, relationship));
        var offset = (position - (siblings.Count - 1) / 2.0) * ParallelSpacing;

        return route with { Points = StraightRoute(source, target, offset, flip: SourceIsSecondOfPair(relationship)) };
    }

    private static string KeyText(DiagramTableName name)
    {
        var (schema, table) = TableDiagram.KeyOf(name.Schema, name.Name);
        return $"{schema}\0{table}";
    }

    private static bool SourceIsSecondOfPair(DiagramRelationship relationship)
    {
        return string.CompareOrdinal(KeyText(relationship.Source), KeyText(relationship.Target)) > 0;
    }

    private static string PairKey(DiagramRelationship relationship)
    {
        var a = KeyText(relationship.Source);
        var b = KeyText(relationship.Target);
        return string.CompareOrdinal(a, b) <= 0 ? $"{a}|{b}" : $"{b}|{a}";
    }

    private DiagramTablePlacement? FindByName(DiagramTableName name)
    {
        var key = TableDiagram.KeyOf(name.Schema, name.Name);
        return _placements.FirstOrDefault(placement => TableDiagram.KeyOf(placement.Table.Schema, placement.Table.Name) == key);
    }

    /// <summary>
    /// A line from the border of <paramref name="source"/> to the border of <paramref name="target"/>, shifted sideways by
    /// <paramref name="offset"/>. When the boxes touch or overlap there is no visible line, so it runs between their centers.
    /// </summary>
    internal static List<DiagramPoint> StraightRoute(DiagramTablePlacement source, DiagramTablePlacement target, double offset, bool flip)
    {
        var sourceCenter = new Point(source.X + source.Width / 2, source.Y + source.Height / 2);
        var targetCenter = new Point(target.X + target.Width / 2, target.Y + target.Height / 2);

        var dx = targetCenter.X - sourceCenter.X;
        var dy = targetCenter.Y - sourceCenter.Y;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 1e-6)
            return [new DiagramPoint(sourceCenter.X, sourceCenter.Y), new DiagramPoint(targetCenter.X, targetCenter.Y)];

        // Keep the shifted line inside both boxes so it still leaves them through their borders.
        var limit = Math.Min(Math.Min(source.Width, source.Height), Math.Min(target.Width, target.Height)) / 2 - 2;
        offset = Math.Clamp(offset, -limit, limit);

        // The side of the line a relationship sits on must not depend on which table owns the key.
        var side = flip ? -offset : offset;
        var shiftX = -dy / length * side;
        var shiftY = dx / length * side;

        var start = new Point(sourceCenter.X + shiftX, sourceCenter.Y + shiftY);
        var end = new Point(targetCenter.X + shiftX, targetCenter.Y + shiftY);

        var leaveSource = ExitPoint(source, start, end);
        var enterTarget = ExitPoint(target, end, start);

        // Crossed or touching clip points mean the boxes overlap.
        var clippedLength = Math.Sqrt((enterTarget.X - leaveSource.X) * (enterTarget.X - leaveSource.X) + (enterTarget.Y - leaveSource.Y) * (enterTarget.Y - leaveSource.Y));
        var forward = (enterTarget.X - leaveSource.X) * dx + (enterTarget.Y - leaveSource.Y) * dy > 0;
        if (!forward || clippedLength < 1)
            return [new DiagramPoint(sourceCenter.X, sourceCenter.Y), new DiagramPoint(targetCenter.X, targetCenter.Y)];

        return [new DiagramPoint(leaveSource.X, leaveSource.Y), new DiagramPoint(enterTarget.X, enterTarget.Y)];
    }

    /// <summary>
    /// Where the line from <paramref name="from"/> toward <paramref name="toward"/> leaves the box. A point outside
    /// the box is returned as it is.
    /// </summary>
    private static Point ExitPoint(DiagramTablePlacement box, Point from, Point toward)
    {
        var inside = from.X >= box.X && from.X <= box.X + box.Width && from.Y >= box.Y && from.Y <= box.Y + box.Height;
        if (!inside)
            return from;

        var dx = toward.X - from.X;
        var dy = toward.Y - from.Y;

        var tx = dx > 0 ? (box.X + box.Width - from.X) / dx : dx < 0 ? (box.X - from.X) / dx : double.PositiveInfinity;
        var ty = dy > 0 ? (box.Y + box.Height - from.Y) / dy : dy < 0 ? (box.Y - from.Y) / dy : double.PositiveInfinity;
        var t = Math.Min(tx, ty);

        return new Point(from.X + dx * t, from.Y + dy * t);
    }
}

/// <summary>
/// What changed when a table was moved.
/// </summary>
/// <param name="Placement">The box in its new place.</param>
/// <param name="ReplacedRoutes">The lines that were redrawn, each with the line it replaced.</param>
public sealed record DiagramMoveResult(
    DiagramTablePlacement Placement,
    IReadOnlyList<(DiagramRelationshipRoute Old, DiagramRelationshipRoute New)> ReplacedRoutes);
