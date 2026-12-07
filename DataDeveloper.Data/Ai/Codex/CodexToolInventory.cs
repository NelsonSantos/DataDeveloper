using System.Text.Json;
using System.Text.Json.Nodes;

namespace DataDeveloper.Data.Ai.Codex;

/// <summary>
/// Reads the tools Codex offers the model from a request it sent to the model server, and decides whether they are
/// only the ones the app accepts. Codex lists some tools at the top level and runs the others from its JavaScript
/// <c>exec</c> tool, which it names in the turn metadata; both are read.
/// </summary>
public static class CodexToolInventory
{
    /// <summary>Tools Codex keeps even when locked down. None of them reaches the shell, files or network.</summary>
    public static IReadOnlySet<string> AcceptedTools { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        // Runs JavaScript in an isolate with no file system or network; it can only call the tools below.
        "exec",
        "wait",
        // Asks the user, which the app refuses.
        "request_user_input",
        "update_plan",
        // Skills of the app's own Codex folder, which has none, and the bundled ones are turned off.
        "skills__list",
        "skills__read",
        // Resources of the MCP servers, of which there is only the app's, and it has no resources.
        "list_mcp_resources",
        "list_mcp_resource_templates",
        "read_mcp_resource"
    };

    /// <summary>Names of the app's tools as Codex shows them to the model.</summary>
    public static IReadOnlyList<string> AppToolNames(string serverName) =>
        [$"mcp__{serverName}__{AiToolNames.ListTables}", $"mcp__{serverName}__{AiToolNames.DescribeTable}"];

    /// <summary>Every tool name found in the request body, top level and nested.</summary>
    public static IReadOnlySet<string> Read(JsonObject request)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);

        if (request["tools"] is JsonArray tools)
            AddTools(tools, string.Empty, names);

        if (request["input"] is JsonArray input)
        {
            foreach (var item in input.OfType<JsonObject>())
            {
                if (item["type"]?.GetValue<string>() == "additional_tools" && item["tools"] is JsonArray additional)
                    AddTools(additional, string.Empty, names);
            }
        }

        // The tools exec can call are only named in the turn metadata, a JSON text inside the request.
        if (request["client_metadata"]?["x-codex-turn-metadata"] is JsonValue metadataText &&
            metadataText.TryGetValue<string>(out var text))
        {
            try
            {
                if (JsonNode.Parse(text)?["code_mode_tool_names"] is JsonObject nested)
                {
                    foreach (var (name, _) in nested)
                        names.Add(name);
                }
            }
            catch (JsonException)
            {
                names.Add("(unreadable turn metadata)");
            }
        }

        return names;
    }

    /// <summary>Null when the tools are acceptable; otherwise why not.</summary>
    public static string? Check(IReadOnlySet<string> offered, string serverName)
    {
        var appTools = AppToolNames(serverName);
        var unexpected = offered.Where(name => !AcceptedTools.Contains(name) && !appTools.Contains(name)).Order(StringComparer.Ordinal).ToList();
        if (unexpected.Count > 0)
            return "Codex offered tools the app does not allow: " + string.Join(", ", unexpected) + ".";

        // Seeing the app's own tools proves the list was read where Codex keeps it; a new layout fails here.
        var missing = appTools.Where(name => !offered.Contains(name)).ToList();
        return missing.Count > 0
            ? "the tools Codex offers could not be read (" + string.Join(", ", missing) + " not found)."
            : null;
    }

    private static void AddTools(JsonArray tools, string prefix, HashSet<string> names)
    {
        foreach (var tool in tools.OfType<JsonObject>())
        {
            var type = tool["type"]?.GetValue<string>();
            var name = tool["name"]?.GetValue<string>() ?? type ?? "(unnamed)";
            if (type == "namespace" && tool["tools"] is JsonArray children)
                AddTools(children, prefix + name + "__", names);
            else
                names.Add(prefix + name);
        }
    }
}
