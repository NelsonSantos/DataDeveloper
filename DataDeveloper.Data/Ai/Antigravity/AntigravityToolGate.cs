using System.Text.Json.Nodes;

namespace DataDeveloper.Data.Ai.Antigravity;

/// <summary>
/// The app's side of the lock. The workspace hook makes the agent ask for permission before every tool; this approves
/// the app's own database tools and rejects everything else. It also notices a tool that ran without asking, which
/// means the lock is not working.
/// </summary>
/// <param name="schemaFolder">
/// Where the CLI keeps the descriptions of the app server's tools. It reads them with its file tool before the first
/// call, so reading the files directly in that folder is approved too.
/// </param>
public sealed class AntigravityToolGate(string? serverName, IReadOnlyList<string> allowedTools, string? schemaFolder = null)
{
    private const string McpTool = "call_mcp_tool";

    private readonly HashSet<string> _approved = new(StringComparer.Ordinal);

    /// <summary>The names of the tools that were refused.</summary>
    public List<string> Rejected { get; } = [];

    /// <summary>The name of a tool that completed without the app approving it; null while the lock holds.</summary>
    public string? Escaped { get; private set; }

    /// <summary>The answer to <c>session/request_permission</c>.</summary>
    public JsonObject Decide(JsonObject request)
    {
        var call = request["toolCall"] as JsonObject ?? [];
        var allowed = IsAppTool(call) || IsToolDescription(call);
        if (allowed)
            _approved.Add(Text(call["toolCallId"]) ?? string.Empty);
        else
            Rejected.Add(NameOf(call));

        var wanted = allowed ? "allow_once" : "reject_once";
        var option = (request["options"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(o => Text(o["kind"]) == wanted);
        var outcome = option is null
            ? new JsonObject { ["outcome"] = "cancelled" }
            : new JsonObject { ["outcome"] = "selected", ["optionId"] = option["optionId"]?.DeepClone() };
        return new JsonObject { ["outcome"] = outcome };
    }

    /// <summary>Watches the tool calls the agent reports.</summary>
    public void Observe(JsonObject update)
    {
        if (Text(update["sessionUpdate"]) is not ("tool_call" or "tool_call_update") || Text(update["status"]) != "completed")
            return;

        if (!_approved.Contains(Text(update["toolCallId"]) ?? string.Empty))
            Escaped ??= NameOf(update);
    }

    private bool IsAppTool(JsonObject call)
    {
        if (serverName is null || NameOf(call) != McpTool || call["rawInput"] is not JsonObject input)
            return false;

        return Text(input["ServerName"]) == serverName && Text(input["ToolName"]) is { } tool && allowedTools.Contains(tool);
    }

    private bool IsToolDescription(JsonObject call)
    {
        if (serverName is null || schemaFolder is null || NameOf(call) != "read_file" || call["rawInput"] is not JsonObject input ||
            Text(input["Path"]) is not { } path || !Path.IsPathFullyQualified(path))
            return false;

        // GetFullPath resolves "..", so a path can't leave the folder by naming it first.
        return string.Equals(Normalize(Path.GetDirectoryName(Path.GetFullPath(path))!), Normalize(schemaFolder),
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    // On macOS /var and /tmp are links into /private, and the CLI may name either.
    private static string Normalize(string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return OperatingSystem.IsMacOS() && full.StartsWith("/private/", StringComparison.Ordinal) ? full["/private".Length..] : full;
    }

    private static string NameOf(JsonObject call) => Text(call["name"]) ?? Text(call["title"]) ?? "a tool";

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
