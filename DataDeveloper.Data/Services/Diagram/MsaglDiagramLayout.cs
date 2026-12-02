using DataDeveloper.Data.Models.Diagram;
using Microsoft.Msagl.Core;
using Microsoft.Msagl.Core.Geometry;
using Microsoft.Msagl.Core.Geometry.Curves;
using Microsoft.Msagl.Core.Layout;
using Microsoft.Msagl.Core.Routing;
using Microsoft.Msagl.Layout.Layered;
using Microsoft.Msagl.Miscellaneous;
using MsaglEdge = Microsoft.Msagl.Core.Layout.Edge;
using MsaglNode = Microsoft.Msagl.Core.Layout.Node;

namespace DataDeveloper.Data.Services.Diagram;

/// <summary>
/// Layered layout of the diagram on Microsoft.Msagl. Referenced tables go above the tables that
/// point to them; tables with no relationship are packed in rows below the connected ones.
/// </summary>
public sealed class MsaglDiagramLayout : IDiagramLayout
{
    /// <summary>
    /// Points taken along each curved piece of a route.
    /// </summary>
    private const int SamplesPerCurve = 12;

    /// <summary>
    /// Width over height the packing of unconnected tables aims for.
    /// </summary>
    private const double PackingAspectRatio = 1.6;

    private readonly double _nodeSeparation;
    private readonly double _layerSeparation;

    public MsaglDiagramLayout(double nodeSeparation = 40, double layerSeparation = 70)
    {
        _nodeSeparation = nodeSeparation;
        _layerSeparation = layerSeparation;
    }

    public Task<DiagramLayoutResult> LayoutAsync(
        TableDiagram diagram,
        Func<DiagramTable, DiagramSize> measure,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Measure on the calling thread: it may need the UI thread's text metrics.
        var sizes = diagram.Tables.ToDictionary(table => table, measure);

        return Task.Run(() => Layout(diagram, sizes, cancellationToken), cancellationToken);
    }

    private DiagramLayoutResult Layout(
        TableDiagram diagram,
        IReadOnlyDictionary<DiagramTable, DiagramSize> sizes,
        CancellationToken cancellationToken)
    {
        if (diagram.Tables.Count == 0)
            return new DiagramLayoutResult();

        // Tables with no foreign key to or from another loaded table are not part of the graph: a
        // layered layout would put all of them on one line. They are packed in rows below instead.
        var connectedNames = diagram.Relationships
            .Where(item => item.TargetIsLoaded)
            .SelectMany(item => new[] { item.Source, item.Target })
            .Select(name => TableDiagram.KeyOf(name.Schema, name.Name))
            .ToHashSet();
        var connected = diagram.Tables.Where(table => connectedNames.Contains(TableDiagram.KeyOf(table.Schema, table.Name))).ToList();
        var isolated = diagram.Tables.Except(connected).ToList();

        var layered = connected.Count == 0
            ? new DiagramLayoutResult()
            : LayoutConnected(diagram, connected, sizes, cancellationToken);

        return isolated.Count == 0 ? layered : PackIsolated(layered, isolated, sizes);
    }

    private DiagramLayoutResult LayoutConnected(
        TableDiagram diagram,
        IReadOnlyList<DiagramTable> connected,
        IReadOnlyDictionary<DiagramTable, DiagramSize> sizes,
        CancellationToken cancellationToken)
    {
        var graph = new GeometryGraph();
        var nodes = new Dictionary<DiagramTable, MsaglNode>();

        foreach (var table in connected)
        {
            var size = sizes[table];
            var node = new MsaglNode(CurveFactory.CreateRectangle(size.Width, size.Height, new Point()));
            nodes[table] = node;
            graph.Nodes.Add(node);
        }

        var edges = new List<(DiagramRelationship Relationship, MsaglEdge Edge)>();
        foreach (var relationship in diagram.Relationships.Where(item => item.TargetIsLoaded))
        {
            var source = diagram.FindTable(relationship.Source.Schema, relationship.Source.Name);
            var target = diagram.FindTable(relationship.Target.Schema, relationship.Target.Name);
            if (source is null || target is null)
                continue;

            // The edge runs from the referenced table to the one that owns the key, so referenced
            // tables land on the upper layers.
            var edge = new MsaglEdge(nodes[target], nodes[source]);
            graph.Edges.Add(edge);
            edges.Add((relationship, edge));
        }

        var settings = new SugiyamaLayoutSettings
        {
            NodeSeparation = _nodeSeparation,
            LayerSeparation = _layerSeparation,
            PackingAspectRatio = PackingAspectRatio,
            EdgeRoutingSettings = { EdgeRoutingMode = EdgeRoutingMode.Spline }
        };

        var cancelToken = new CancelToken();
        using (cancellationToken.Register(() => cancelToken.Canceled = true))
        {
            try
            {
                LayoutHelpers.CalculateLayout(graph, settings, cancelToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        return BuildResult(connected, graph, nodes, edges);
    }

    private static DiagramLayoutResult BuildResult(
        IReadOnlyList<DiagramTable> connected,
        GeometryGraph graph,
        IReadOnlyDictionary<DiagramTable, MsaglNode> nodes,
        IReadOnlyList<(DiagramRelationship Relationship, MsaglEdge Edge)> edges)
    {
        // MSAGL's y axis points up; the diagram's points down. The bounding box of the nodes and the
        // routes decides the origin, so no line starts at a negative coordinate.
        var bounds = graph.BoundingBox;
        foreach (var (_, edge) in edges)
        {
            if (edge.Curve is not null)
                bounds.Add(edge.Curve.BoundingBox);
        }

        double X(double x) => x - bounds.Left;
        double Y(double y) => bounds.Top - y;

        var placements = connected
            .Select(table =>
            {
                var node = nodes[table];
                var box = node.BoundingBox;
                return new DiagramTablePlacement(table, X(box.Left), Y(box.Top), box.Width, box.Height);
            })
            .ToList();

        var routes = edges
            .Select(item =>
            {
                // The curve runs from the referenced table to the key owner; the route is the other way round.
                var points = SamplePoints(item.Edge.Curve).Select(point => new DiagramPoint(X(point.X), Y(point.Y))).Reverse().ToList();
                return new DiagramRelationshipRoute(item.Relationship, points);
            })
            .ToList();

        return new DiagramLayoutResult
        {
            Tables = placements,
            Routes = routes,
            Width = bounds.Width,
            Height = bounds.Height
        };
    }

    /// <summary>
    /// Places the unconnected tables in rows under the layered part, wrapping to roughly
    /// <see cref="PackingAspectRatio"/> (or the width of the layered part, if wider).
    /// </summary>
    private DiagramLayoutResult PackIsolated(
        DiagramLayoutResult layered,
        IReadOnlyList<DiagramTable> isolated,
        IReadOnlyDictionary<DiagramTable, DiagramSize> sizes)
    {
        var totalArea = isolated.Sum(table => (sizes[table].Width + _nodeSeparation) * (sizes[table].Height + _nodeSeparation));
        var rowWidth = Math.Max(layered.Width, Math.Sqrt(totalArea * PackingAspectRatio));

        var top = layered.Tables.Count == 0 ? 0 : layered.Height + _layerSeparation;
        var placements = new List<DiagramTablePlacement>(layered.Tables);

        double x = 0, y = top, rowHeight = 0, usedWidth = 0;
        foreach (var table in isolated)
        {
            var size = sizes[table];
            if (x > 0 && x + size.Width > rowWidth)
            {
                x = 0;
                y += rowHeight + _nodeSeparation;
                rowHeight = 0;
            }

            placements.Add(new DiagramTablePlacement(table, x, y, size.Width, size.Height));
            x += size.Width + _nodeSeparation;
            usedWidth = Math.Max(usedWidth, x - _nodeSeparation);
            rowHeight = Math.Max(rowHeight, size.Height);
        }

        return new DiagramLayoutResult
        {
            Tables = placements,
            Routes = layered.Routes,
            Width = Math.Max(layered.Width, usedWidth),
            Height = y + rowHeight
        };
    }

    private static IEnumerable<Point> SamplePoints(ICurve? curve)
    {
        if (curve is null)
            yield break;

        var pieces = curve is Curve composite ? composite.Segments.Cast<ICurve>().ToList() : [curve];

        var first = true;
        foreach (var piece in pieces)
        {
            if (first)
                yield return piece.Start;
            first = false;

            if (piece is LineSegment)
            {
                yield return piece.End;
                continue;
            }

            for (var step = 1; step <= SamplesPerCurve; step++)
            {
                var parameter = piece.ParStart + (piece.ParEnd - piece.ParStart) * step / SamplesPerCurve;
                yield return piece[parameter];
            }
        }
    }
}
