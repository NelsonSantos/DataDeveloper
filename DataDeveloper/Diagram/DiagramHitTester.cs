using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using DataDeveloper.Data.Models.Diagram;
using DataDeveloper.Data.Services.Diagram;

namespace DataDeveloper.Diagram;

/// <summary>
/// Finds what is under a point of the diagram, in diagram coordinates.
/// </summary>
public static class DiagramHitTester
{
    /// <summary>
    /// The table box under the point. Later tables are drawn on top, so they win.
    /// </summary>
    public static DiagramTablePlacement? FindTable(IReadOnlyList<DiagramTablePlacement> placements, Point world)
    {
        for (var index = placements.Count - 1; index >= 0; index--)
        {
            var placement = placements[index];
            if (world.X >= placement.X && world.X <= placement.X + placement.Width &&
                world.Y >= placement.Y && world.Y <= placement.Y + placement.Height)
                return placement;
        }

        return null;
    }

    /// <summary>
    /// The relationship whose line passes closest to the point, within <paramref name="tolerance"/>.
    /// </summary>
    public static DiagramRelationshipRoute? FindRoute(IReadOnlyList<DiagramRelationshipRoute> routes, Point world, double tolerance)
    {
        DiagramRelationshipRoute? best = null;
        var bestDistance = tolerance;

        foreach (var route in routes)
        {
            for (var index = 1; index < route.Points.Count; index++)
            {
                var distance = DistanceToSegment(world, route.Points[index - 1], route.Points[index]);
                if (distance <= bestDistance)
                {
                    bestDistance = distance;
                    best = route;
                }
            }
        }

        return best;
    }

    public static double DistanceToSegment(Point point, DiagramPoint start, DiagramPoint end)
    {
        var dx = end.X - start.X;
        var dy = end.Y - start.Y;
        var lengthSquared = dx * dx + dy * dy;

        var t = lengthSquared == 0
            ? 0
            : Math.Clamp(((point.X - start.X) * dx + (point.Y - start.Y) * dy) / lengthSquared, 0, 1);

        var closestX = start.X + t * dx;
        var closestY = start.Y + t * dy;
        return Math.Sqrt((point.X - closestX) * (point.X - closestX) + (point.Y - closestY) * (point.Y - closestY));
    }

    /// <summary>
    /// The column under the point, or null over the header, the padding or the "more columns" row.
    /// </summary>
    public static DiagramColumn? FindColumn(DiagramTablePlacement placement, Point world)
    {
        var row = TableBoxMetrics.RowAt(placement.Table, world.Y - placement.Y);
        return row >= 0 && row < Math.Min(placement.Table.Columns.Count, TableBoxMetrics.MaxVisibleColumns)
            ? placement.Table.Columns[row]
            : null;
    }

    /// <summary>
    /// The relationship that the column belongs to, as the owner of the key or as the referenced column.
    /// </summary>
    public static DiagramRelationshipRoute? FindRouteOfColumn(
        IReadOnlyList<DiagramRelationshipRoute> routes, DiagramTable table, DiagramColumn column)
    {
        return routes.FirstOrDefault(route => ColumnTakesPart(route.Relationship, table, column));
    }

    /// <summary>
    /// Whether the column is one of the foreign key's columns, in the table that owns it or the one it references.
    /// </summary>
    public static bool ColumnTakesPart(DiagramRelationship relationship, DiagramTable table, DiagramColumn column)
    {
        if (SameTable(relationship.Source, table) &&
            relationship.Columns.Any(pair => string.Equals(pair.SourceColumn, column.Name, StringComparison.OrdinalIgnoreCase)))
            return true;

        return relationship.TargetIsLoaded &&
               SameTable(relationship.Target, table) &&
               relationship.Columns.Any(pair => string.Equals(pair.TargetColumn, column.Name, StringComparison.OrdinalIgnoreCase));
    }

    private static bool SameTable(DiagramTableName name, DiagramTable table)
    {
        return string.Equals(name.Name, table.Name, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(name.Schema ?? string.Empty, table.Schema ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }
}
