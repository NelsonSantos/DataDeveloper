using DataDeveloper.Data.Models;

namespace DataDeveloper.Models;

/// <summary>
/// What a table diagram tab shows: the tables of the connection, or one table with the tables related to it.
/// </summary>
public sealed record TableDiagramScope
{
    private TableDiagramScope()
    {
    }

    /// <summary>
    /// The table the diagram is centered on, or null for the tables of the connection.
    /// </summary>
    public DbObjectRef? Table { get; private init; }

    /// <summary>
    /// For the tables of the connection, only the ones of this schema; null for every schema.
    /// </summary>
    public string? Schema { get; private init; }

    public static TableDiagramScope AllTables(string? schema = null) => new() { Schema = schema };

    public static TableDiagramScope RelatedTo(DbObjectRef table) => new() { Table = table };

    /// <summary>
    /// Identifies the diagram within its connection, to keep how the user left it.
    /// </summary>
    public string StorageKey => Table is { } table
        ? $"table:{table.Schema}\u001f{table.Name}"
        : Schema is null ? "all" : $"schema:{Schema}";

    public string Title => Table is not null
        ? $"Diagram: {Table.QualifiedName}"
        : string.IsNullOrEmpty(Schema) ? "Diagram" : $"Diagram: {Schema}";
}
