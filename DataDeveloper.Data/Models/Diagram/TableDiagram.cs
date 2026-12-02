namespace DataDeveloper.Data.Models.Diagram;

/// <summary>
/// The tables of a diagram and the foreign keys between them.
/// </summary>
/// <remarks>
/// Only the foreign keys owned by a loaded table are listed. One whose target table is not part of
/// the diagram is kept, with <see cref="DiagramRelationship.TargetIsLoaded"/> false, so the diagram
/// can show that the table points outside of it.
/// </remarks>
public sealed class TableDiagram
{
    private readonly Dictionary<(string Schema, string Name), DiagramTable> _tablesByKey;

    public TableDiagram(IReadOnlyList<DiagramTable> tables, IReadOnlyList<DiagramRelationship> relationships)
    {
        Tables = tables;
        Relationships = relationships;
        _tablesByKey = tables.ToDictionary(table => KeyOf(table.Schema, table.Name));
    }

    public IReadOnlyList<DiagramTable> Tables { get; }
    public IReadOnlyList<DiagramRelationship> Relationships { get; }

    /// <summary>
    /// Finds a loaded table by schema and name, ignoring case. A null or empty schema matches a
    /// table with no schema only.
    /// </summary>
    public DiagramTable? FindTable(string? schema, string name)
    {
        return _tablesByKey.GetValueOrDefault(KeyOf(schema, name));
    }

    /// <summary>
    /// A case-insensitive key for a table, with a missing schema the same as an empty one.
    /// </summary>
    public static (string Schema, string Name) KeyOf(string? schema, string name)
    {
        return (schema?.ToUpperInvariant() ?? string.Empty, name.ToUpperInvariant());
    }
}

public sealed class DiagramTable
{
    public string? Schema { get; init; }
    public string Name { get; init; } = string.Empty;
    public string QualifiedName => string.IsNullOrEmpty(Schema) ? Name : $"{Schema}.{Name}";
    public IReadOnlyList<DiagramColumn> Columns { get; init; } = [];
}

public sealed class DiagramColumn
{
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// The data type as the Schema Explorer shows it, with length or precision.
    /// </summary>
    public string DataType { get; init; } = string.Empty;

    public bool IsNullable { get; init; }
    public bool IsPrimaryKey { get; init; }

    /// <summary>
    /// Whether the column takes part in a foreign key of its table.
    /// </summary>
    public bool IsForeignKey { get; init; }
}

public sealed class DiagramRelationship
{
    /// <summary>
    /// On SQLite, which has no named foreign key constraint, a name generated from the key's position.
    /// </summary>
    public string ConstraintName { get; init; } = string.Empty;

    /// <summary>
    /// The table that owns the foreign key.
    /// </summary>
    public DiagramTableName Source { get; init; } = new(null, string.Empty);

    /// <summary>
    /// The table the foreign key points to.
    /// </summary>
    public DiagramTableName Target { get; init; } = new(null, string.Empty);

    public IReadOnlyList<DiagramColumnPair> Columns { get; init; } = [];
    public string? OnDeleteAction { get; init; }
    public string? OnUpdateAction { get; init; }

    /// <summary>
    /// Whether the target table is part of the diagram.
    /// </summary>
    public bool TargetIsLoaded { get; init; }

    public bool IsSelfReference =>
        TargetIsLoaded && TableDiagram.KeyOf(Source.Schema, Source.Name) == TableDiagram.KeyOf(Target.Schema, Target.Name);
}

public sealed record DiagramTableName(string? Schema, string Name)
{
    public string QualifiedName => string.IsNullOrEmpty(Schema) ? Name : $"{Schema}.{Name}";
}

/// <summary>
/// One column of a foreign key and the column it references.
/// </summary>
public sealed record DiagramColumnPair(string SourceColumn, string TargetColumn);
