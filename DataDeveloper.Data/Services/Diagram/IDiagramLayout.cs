using DataDeveloper.Data.Models.Diagram;

namespace DataDeveloper.Data.Services.Diagram;

/// <summary>
/// Computes where each table box goes and how each foreign key line runs. The engine behind it
/// can be replaced without touching the code that draws the diagram.
/// </summary>
public interface IDiagramLayout
{
    /// <summary>
    /// Lays the diagram out away from the calling thread.
    /// </summary>
    /// <param name="measure">Returns the size, in device-independent pixels, of the box a table is drawn in.</param>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    Task<DiagramLayoutResult> LayoutAsync(
        TableDiagram diagram,
        Func<DiagramTable, DiagramSize> measure,
        CancellationToken cancellationToken = default);
}

public readonly record struct DiagramSize(double Width, double Height);

public readonly record struct DiagramPoint(double X, double Y);

/// <summary>
/// The result of a layout. Coordinates start at (0, 0) at the top left, grow right and down, and
/// are in the same units as the sizes <see cref="IDiagramLayout.LayoutAsync"/> measured.
/// </summary>
public sealed class DiagramLayoutResult
{
    public IReadOnlyList<DiagramTablePlacement> Tables { get; init; } = [];

    /// <summary>
    /// One route per relationship whose target table is in the diagram.
    /// </summary>
    public IReadOnlyList<DiagramRelationshipRoute> Routes { get; init; } = [];

    public double Width { get; init; }
    public double Height { get; init; }
}

public sealed record DiagramTablePlacement(DiagramTable Table, double X, double Y, double Width, double Height);

/// <summary>
/// A foreign key line as a polyline from the table that owns the key to the table it references.
/// The first and last points are on the borders of the two boxes.
/// </summary>
public sealed record DiagramRelationshipRoute(DiagramRelationship Relationship, IReadOnlyList<DiagramPoint> Points);
