using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Models.Diagram;
using DataDeveloper.Data.Services.Metadata;

namespace DataDeveloper.Data.Services.Diagram;

public enum TableDiagramPhase
{
    ListingTables,

    /// <summary>
    /// Reading the foreign keys of every table, to find the ones that point to the chosen table.
    /// </summary>
    ReadingRelationships,

    ReadingTables
}

public sealed record TableDiagramProgress(TableDiagramPhase Phase, int Completed, int Total);

public sealed record TableDiagramLoadOptions
{
    /// <summary>
    /// The number of tables above which <see cref="TableDiagramLoader.LoadSchemaAsync"/> does not load
    /// until the caller decides what to do. Null means no limit.
    /// </summary>
    public int? MaxTables { get; init; } = TableDiagramLoader.DefaultMaxTables;

    /// <summary>
    /// Only the tables of this schema. Null loads the tables of every schema the catalog lists.
    /// </summary>
    public string? Schema { get; init; }
}

public sealed class TableDiagramLoadResult
{
    /// <summary>
    /// The diagram, or null when <see cref="LimitExceeded"/> is true.
    /// </summary>
    public TableDiagram? Diagram { get; init; }

    public bool LimitExceeded { get; init; }

    /// <summary>
    /// The tables the catalog listed. When the limit was exceeded, the caller can pass all of them
    /// (or the first ones) to <see cref="TableDiagramLoader.LoadAsync"/>.
    /// </summary>
    public IReadOnlyList<DbObjectRef> Tables { get; init; } = [];

    public int TotalTables => Tables.Count;
}

/// <summary>
/// Reads the tables, columns and foreign keys of a database for a diagram, using the provider's
/// catalog SQL through <see cref="SchemaMetadataService"/>.
/// </summary>
public class TableDiagramLoader
{
    public const int DefaultMaxTables = 100;

    private readonly SchemaMetadataService _metadata;

    public TableDiagramLoader(SchemaMetadataService metadata)
    {
        _metadata = metadata;
    }

    /// <summary>
    /// Lists the tables of the connection. The same set the Schema Explorer shows under Tables.
    /// </summary>
    public async Task<IReadOnlyList<DbObjectRef>> ListTablesAsync(string? schema = null, CancellationToken cancellationToken = default)
    {
        var objects = await _metadata.ListObjectsAsync(DbObjectKind.Table, cancellationToken);

        return objects
            .Where(item => string.IsNullOrEmpty(schema) || string.Equals(item.SchemaName, schema, StringComparison.OrdinalIgnoreCase))
            .Select(item => new DbObjectRef(DbObjectKind.Table, string.IsNullOrEmpty(item.SchemaName) ? null : item.SchemaName, item.Name))
            .OrderBy(table => table.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(table => table.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Loads the tables of the connection. When there are more than <see cref="TableDiagramLoadOptions.MaxTables"/>,
    /// nothing is read besides the list and the result says so; call <see cref="LoadAsync"/> with the
    /// tables to load them anyway.
    /// </summary>
    public virtual async Task<TableDiagramLoadResult> LoadSchemaAsync(
        TableDiagramLoadOptions? options = null,
        IProgress<TableDiagramProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new TableDiagramLoadOptions();

        progress?.Report(new TableDiagramProgress(TableDiagramPhase.ListingTables, 0, 0));
        var tables = await ListTablesAsync(options.Schema, cancellationToken);

        if (options.MaxTables is { } maxTables && tables.Count > maxTables)
            return new TableDiagramLoadResult { LimitExceeded = true, Tables = tables };

        return new TableDiagramLoadResult
        {
            Tables = tables,
            Diagram = await LoadAsync(tables, progress, cancellationToken)
        };
    }

    /// <summary>
    /// Loads the given tables with their columns and foreign keys.
    /// </summary>
    public virtual async Task<TableDiagram> LoadAsync(
        IReadOnlyList<DbObjectRef> tables,
        IProgress<TableDiagramProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var foreignKeys = new Dictionary<DbObjectRef, IReadOnlyList<ForeignKeyColumnModel>>();
        var loaded = new List<(DbObjectRef Table, IReadOnlyList<ColumnModel> Columns)>();

        for (var index = 0; index < tables.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new TableDiagramProgress(TableDiagramPhase.ReadingTables, index, tables.Count));

            var table = tables[index];
            loaded.Add((table, await _metadata.GetColumnsAsync(table, cancellationToken)));
            foreignKeys[table] = await _metadata.GetForeignKeysAsync(table, cancellationToken);
        }

        progress?.Report(new TableDiagramProgress(TableDiagramPhase.ReadingTables, tables.Count, tables.Count));
        return Build(loaded, foreignKeys);
    }

    /// <summary>
    /// Loads a table with the tables it references and the tables that reference it. Finding the
    /// second group takes reading the foreign keys of every table of the connection.
    /// </summary>
    public virtual async Task<TableDiagram> LoadRelatedAsync(
        DbObjectRef table,
        IProgress<TableDiagramProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        progress?.Report(new TableDiagramProgress(TableDiagramPhase.ListingTables, 0, 0));
        var allTables = await ListTablesAsync(cancellationToken: cancellationToken);

        var chosen = FindTable(allTables, table.Schema, table.Name)
                     ?? throw new ArgumentException($"Table '{table.QualifiedName}' was not found.", nameof(table));

        var foreignKeys = new Dictionary<DbObjectRef, IReadOnlyList<ForeignKeyColumnModel>>();
        for (var index = 0; index < allTables.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new TableDiagramProgress(TableDiagramPhase.ReadingRelationships, index, allTables.Count));
            foreignKeys[allTables[index]] = await _metadata.GetForeignKeysAsync(allTables[index], cancellationToken);
        }

        var related = new List<DbObjectRef> { chosen };
        foreach (var candidate in allTables)
        {
            if (ReferenceEquals(candidate, chosen) || related.Contains(candidate))
                continue;

            var referencesChosen = foreignKeys[candidate].Any(row => Targets(row, chosen, allTables));
            var referencedByChosen = foreignKeys[chosen].Any(row => Targets(row, candidate, allTables));

            if (referencesChosen || referencedByChosen)
                related.Add(candidate);
        }

        var loaded = new List<(DbObjectRef Table, IReadOnlyList<ColumnModel> Columns)>();
        for (var index = 0; index < related.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new TableDiagramProgress(TableDiagramPhase.ReadingTables, index, related.Count));
            loaded.Add((related[index], await _metadata.GetColumnsAsync(related[index], cancellationToken)));
        }

        progress?.Report(new TableDiagramProgress(TableDiagramPhase.ReadingTables, related.Count, related.Count));
        return Build(loaded, foreignKeys);
    }

    private static TableDiagram Build(
        IReadOnlyList<(DbObjectRef Table, IReadOnlyList<ColumnModel> Columns)> loaded,
        IReadOnlyDictionary<DbObjectRef, IReadOnlyList<ForeignKeyColumnModel>> foreignKeys)
    {
        var loadedTables = loaded.Select(item => item.Table).ToList();
        var relationships = new List<DiagramRelationship>();
        var tables = new List<DiagramTable>();

        foreach (var (table, columns) in loaded)
        {
            var tableRelationships = BuildRelationships(table, foreignKeys[table], loadedTables, loaded);
            relationships.AddRange(tableRelationships);

            var foreignKeyColumns = tableRelationships
                .SelectMany(relationship => relationship.Columns.Select(pair => pair.SourceColumn))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            tables.Add(new DiagramTable
            {
                Schema = table.Schema,
                Name = table.Name,
                Columns = columns
                    .Select(column => new DiagramColumn
                    {
                        Name = column.Name,
                        DataType = ColumnTypeFormatter.Format(column),
                        IsNullable = column.IsNullable,
                        IsPrimaryKey = column.IsPrimaryKey,
                        IsForeignKey = foreignKeyColumns.Contains(column.Name)
                    })
                    .ToList()
            });
        }

        return new TableDiagram(tables, relationships);
    }

    private static IEnumerable<DiagramRelationship> BuildRelationships(
        DbObjectRef source,
        IReadOnlyList<ForeignKeyColumnModel> rows,
        IReadOnlyList<DbObjectRef> loadedTables,
        IReadOnlyList<(DbObjectRef Table, IReadOnlyList<ColumnModel> Columns)> loaded)
    {
        foreach (var constraint in rows.GroupBy(row => row.ConstraintName, StringComparer.OrdinalIgnoreCase))
        {
            var ordered = constraint.OrderBy(row => row.OrdinalPosition).ToList();
            var first = ordered[0];
            var target = FindTable(loadedTables, first.ReferencedSchemaName, first.ReferencedTableName ?? string.Empty);

            // A reference with no column list (SQLite `references parent`) points to the target's primary key.
            var targetPrimaryKey = target is null
                ? []
                : loaded.First(item => ReferenceEquals(item.Table, target)).Columns.Where(column => column.IsPrimaryKey).ToList();

            yield return new DiagramRelationship
            {
                ConstraintName = constraint.Key,
                Source = new DiagramTableName(source.Schema, source.Name),
                Target = target is null
                    ? new DiagramTableName(
                        string.IsNullOrEmpty(first.ReferencedSchemaName) ? null : first.ReferencedSchemaName,
                        first.ReferencedTableName ?? string.Empty)
                    : new DiagramTableName(target.Schema, target.Name),
                TargetIsLoaded = target is not null,
                OnDeleteAction = first.OnDeleteAction,
                OnUpdateAction = first.OnUpdateAction,
                Columns = ordered
                    .Select((row, index) => new DiagramColumnPair(
                        row.ColumnName,
                        string.IsNullOrEmpty(row.ReferencedColumnName)
                            ? targetPrimaryKey.ElementAtOrDefault(index)?.Name ?? string.Empty
                            : row.ReferencedColumnName))
                    .ToList()
            };
        }
    }

    private static bool Targets(ForeignKeyColumnModel row, DbObjectRef table, IReadOnlyList<DbObjectRef> candidates)
    {
        return ReferenceEquals(FindTable(candidates, row.ReferencedSchemaName, row.ReferencedTableName ?? string.Empty), table);
    }

    /// <summary>
    /// Finds a table by name. With a schema it must match; without one (SQLite) the name must be
    /// unique among the candidates.
    /// </summary>
    private static DbObjectRef? FindTable(IReadOnlyList<DbObjectRef> tables, string? schema, string name)
    {
        var sameName = tables.Where(table => string.Equals(table.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();

        if (string.IsNullOrEmpty(schema))
            return sameName.Count == 1 ? sameName[0] : null;

        return sameName.FirstOrDefault(table => string.Equals(table.Schema, schema, StringComparison.OrdinalIgnoreCase));
    }
}
