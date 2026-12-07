using System.Text.Json.Nodes;

namespace DataDeveloper.Data.Ai.Mcp;

/// <summary>One string or integer argument of a tool.</summary>
public sealed record McpToolArgument(string Name, McpArgumentType Type, string Description, bool Required = false, int MaxLength = 400);

public enum McpArgumentType
{
    Text,
    Integer
}

public sealed record McpToolResult(string Text, bool IsError = false)
{
    public static McpToolResult Error(string text) => new(text, true);
}

/// <summary>
/// A tool offered to the AI. Every tool must be read-only and must never take SQL, or any fragment of it, as an
/// argument: arguments are matched against what the app already knows (such as names in the catalog), and results carry
/// metadata only, never row data.
/// </summary>
public sealed record McpTool(
    string Name,
    string Description,
    IReadOnlyList<McpToolArgument> Arguments,
    Func<JsonObject, CancellationToken, Task<McpToolResult>> InvokeAsync);
