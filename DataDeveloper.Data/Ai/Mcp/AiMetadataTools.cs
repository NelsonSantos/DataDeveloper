using System.Text;
using System.Text.Json.Nodes;
using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Interfaces;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Services.Metadata;

namespace DataDeveloper.Data.Ai.Mcp;

/// <summary>
/// The database tools offered to the AI, for one connection. They rely on the provider-agnostic catalog, so they are the
/// same for every database. Nothing the model sends reaches SQL: a name is only used after it is found in the list the
/// catalog returned, and the catalog's own entry is what gets described.
/// </summary>
public sealed class AiMetadataTools
{
    public const string ListTablesName = AiToolNames.ListTables;
    public const string DescribeTableName = AiToolNames.DescribeTable;
    public const int PageSize = 200;
    public const int MaxColumns = 500;

    private readonly IAiSchemaSource _source;
    private IReadOnlyList<DbObjectRef>? _objects;

    public AiMetadataTools(IAiSchemaSource source)
    {
        _source = source;
        Tools =
        [
            new McpTool(
                ListTablesName,
                $"Lists the tables and views of the connected database, up to {PageSize} per call.",
                [
                    new McpToolArgument("filter", McpArgumentType.Text, "Only names containing this text, ignoring case.", MaxLength: 200),
                    new McpToolArgument("offset", McpArgumentType.Integer, "How many matching names to skip.")
                ],
                ListTablesAsync),
            new McpTool(
                DescribeTableName,
                "Columns, types and keys of one table or view. Metadata only, never row data.",
                [new McpToolArgument("name", McpArgumentType.Text, $"The name exactly as {ListTablesName} returns it.", Required: true)],
                DescribeTableAsync)
        ];
    }

    public static AiMetadataTools For(IConnectionSettings connection) =>
        new(new SchemaMetadataAiSchemaSource(new SchemaMetadataService(connection)));

    public IReadOnlyList<McpTool> Tools { get; }

    /// <summary>Forget the cached object list (call after a schema refresh).</summary>
    public void Invalidate() => _objects = null;

    private async Task<McpToolResult> ListTablesAsync(JsonObject arguments, CancellationToken cancellationToken)
    {
        var filter = arguments["filter"]?.GetValue<string>().Trim() ?? string.Empty;
        var offset = arguments["offset"]?.GetValue<int>() ?? 0;
        if (offset < 0)
            return McpToolResult.Error("The offset cannot be negative.");

        var matching = (await LoadAsync(cancellationToken))
            .Where(o => filter.Length == 0 || o.QualifiedName.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matching.Count == 0)
            return new McpToolResult(filter.Length == 0 ? "The database has no tables or views." : "No table or view matches the filter.");

        var page = matching.Skip(offset).Take(PageSize).ToList();
        if (page.Count == 0)
            return new McpToolResult($"There is nothing past the offset: {matching.Count} names match.");

        var text = new StringBuilder();
        text.AppendLine($"Tables and views {offset + 1}-{offset + page.Count} of {matching.Count}:");
        foreach (var item in page)
            text.AppendLine($"{(item.Kind == DbObjectKind.View ? "view" : "table")}: {SingleLine(item.QualifiedName)}");
        if (offset + page.Count < matching.Count)
            text.AppendLine($"(more available: call again with offset {offset + page.Count}, or use a filter)");

        return new McpToolResult(text.ToString().TrimEnd());
    }

    private async Task<McpToolResult> DescribeTableAsync(JsonObject arguments, CancellationToken cancellationToken)
    {
        var name = arguments["name"]!.GetValue<string>().Trim();

        var cached = _objects is not null;
        var matches = Find(await LoadAsync(cancellationToken, useCache: true), name);
        // The object may have been created after the list was read.
        if (matches.Count == 0 && cached)
            matches = Find(await LoadAsync(cancellationToken), name);

        if (matches.Count == 0)
            return McpToolResult.Error($"No table or view has that name. Use a name exactly as {ListTablesName} returns it.");
        if (matches.Count > 1)
            return McpToolResult.Error("Several objects differ only by letter case: " +
                                       string.Join(", ", matches.Select(o => SingleLine(o.QualifiedName))) + ". Use the exact name.");

        var table = matches[0];
        var columns = await _source.GetColumnsAsync(table, cancellationToken);
        if (columns.Count == 0)
            return McpToolResult.Error("No columns could be read: the object may have been dropped, or this user may not see it.");

        var keys = table.Kind == DbObjectKind.Table ? await _source.GetKeysAsync(table, cancellationToken) : null;
        var text = AiSqlContextBuilder.FormatStructure(table, columns.Take(MaxColumns), keys);
        if (columns.Count > MaxColumns)
            text += $"  (and {columns.Count - MaxColumns} more columns)";

        return new McpToolResult(text.TrimEnd());
    }

    /// <summary>The object with exactly this name or, failing that, the ones that match ignoring case.</summary>
    private static IReadOnlyList<DbObjectRef> Find(IReadOnlyList<DbObjectRef> objects, string name)
    {
        var exact = objects.Where(o => string.Equals(o.QualifiedName, name, StringComparison.Ordinal)).Take(1).ToList();
        return exact.Count > 0
            ? exact
            : objects.Where(o => string.Equals(o.QualifiedName, name, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private async Task<IReadOnlyList<DbObjectRef>> LoadAsync(CancellationToken cancellationToken, bool useCache = false)
    {
        if (useCache && _objects is { } known)
            return known;

        return _objects = (await _source.ListTablesAndViewsAsync(cancellationToken))
            .OrderBy(o => o.QualifiedName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // A quoted identifier may contain line breaks, which would let a name pose as more lines of the answer.
    private static string SingleLine(string name) => string.Concat(name.Select(c => char.IsControl(c) ? ' ' : c));
}
