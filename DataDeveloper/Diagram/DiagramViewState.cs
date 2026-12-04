using System.Collections.Generic;

namespace DataDeveloper.Diagram;

/// <summary>
/// How the user left a diagram: where they put the tables they moved, and the zoom and pan.
/// </summary>
public sealed record DiagramViewState
{
    /// <summary>Null when only the automatic fit has been seen.</summary>
    public DiagramViewport? Viewport { get; init; }

    /// <summary>The tables the user moved, in drawing order: the last one is on top.</summary>
    public IReadOnlyList<DiagramSavedPosition> Tables { get; init; } = [];
}

public sealed record DiagramSavedPosition(string? Schema, string Name, double X, double Y);
