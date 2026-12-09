using System.Text.Json;
using System.Text.Json.Nodes;

namespace DataDeveloper.Data.Ai.Codex;

/// <summary>
/// Reads the tools Codex offers the model from the requests it sent to a stand-in model server, and says what, if
/// anything, the app could not confirm is harmless. Codex lists some tools directly and runs others from its
/// JavaScript <c>exec</c> tool. Those nested tools are read from what <c>exec</c> itself reports during the check (see
/// <see cref="ProbeScript"/>), with the turn metadata of older versions as a fallback.
/// </summary>
public static class CodexToolInventory
{
    /// <summary>The namespace Codex puts its own tools in; its tools are named without it.</summary>
    private const string RootNamespace = "functions";

    /// <summary>Marks the line the check script writes, so it can be told apart from Codex's own output.</summary>
    internal const string ProbeMarker = "DATADEVELOPER_CHECK ";

    /// <summary>The call id of the check script, so its output can be found in the next request.</summary>
    internal const string ProbeCallId = "datadeveloper-check";

    /// <summary>Tools Codex keeps even when locked down. None of them reaches the shell, files or network.</summary>
    public static IReadOnlySet<string> AcceptedTools { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        // Runs JavaScript in an isolate with no file system or network; it can only call the tools listed here.
        "exec",
        "wait",
        // Ask or tell the user something; the app answers none of these requests.
        "request_user_input",
        "request_user_input_async",
        "send_message_to_user_async",
        "update_plan",
        "clock__sleep",
        "clock__curr_time",
        // Skills of the app's own Codex folder, which has none, and the bundled ones are turned off.
        "skills__list",
        "skills__read",
        // Resources of the MCP servers, of which there is only the app's, and it has no resources.
        "list_mcp_resources",
        "list_mcp_resource_templates",
        "read_mcp_resource"
    };

    /// <summary>
    /// Tools that would reach files but are refused because the app gives Codex no environment to run in. They are
    /// accepted only when the check saw them refused.
    /// </summary>
    public static IReadOnlyDictionary<string, string> GuardedTools { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["apply_patch"] = "edit files",
        ["view_image"] = "read images from the disk"
    };

    /// <summary>Names of the app's tools as Codex shows them to the model.</summary>
    public static IReadOnlyList<string> AppToolNames(string serverName) =>
        [$"mcp__{serverName}__{AiToolNames.ListTables}", $"mcp__{serverName}__{AiToolNames.DescribeTable}"];

    /// <summary>Every tool name found in the request body with its description: top level, namespaced and nested.</summary>
    public static IReadOnlyDictionary<string, string?> Read(JsonObject request)
    {
        var tools = new Dictionary<string, string?>(StringComparer.Ordinal);

        if (request["tools"] is JsonArray topLevel)
            AddTools(topLevel, string.Empty, tools);

        if (request["input"] is JsonArray input)
        {
            foreach (var item in input.OfType<JsonObject>())
            {
                if (Text(item["type"]) == "additional_tools" && item["tools"] is JsonArray additional)
                    AddTools(additional, string.Empty, tools);
            }
        }

        // Older versions name the tools exec can call only in the turn metadata, a JSON text inside the request.
        if (Text(request["client_metadata"]?["x-codex-turn-metadata"]) is { } metadata)
        {
            try
            {
                if (JsonNode.Parse(metadata)?["code_mode_tool_names"] is JsonObject nested)
                {
                    foreach (var (name, _) in nested)
                        tools.TryAdd(name, null);
                }
            }
            catch (JsonException)
            {
                tools.TryAdd("(unreadable turn metadata)", null);
            }
        }

        return tools;
    }

    /// <summary>Where <c>exec</c> is in the request: found, and the namespace to call it with (null at the top level).</summary>
    public static (bool Found, string? Namespace) FindExec(JsonObject request)
    {
        if (request["tools"] is JsonArray topLevel && FindExec(topLevel, null) is { Found: true } found)
            return found;

        if (request["input"] is JsonArray input)
        {
            foreach (var item in input.OfType<JsonObject>())
            {
                if (Text(item["type"]) == "additional_tools" && item["tools"] is JsonArray additional &&
                    FindExec(additional, null) is { Found: true } nested)
                    return nested;
            }
        }

        return (false, null);
    }

    /// <summary>
    /// The JavaScript the check runs through <c>exec</c>: it lists every nested tool, tries to write a file, read an
    /// image and call one of the app's tools, and writes what happened after <see cref="ProbeMarker"/>.
    /// </summary>
    public static string ProbeScript(string patchFile, string imageFile, string appTool)
    {
        var patch = $"*** Begin Patch\n*** Add File: {patchFile}\n+check\n*** End Patch\n";
        return $$"""
            const result = { tools: ALL_TOOLS.map(t => ({ name: t.name, description: String(t.description ?? "").slice(0, 200) })) };
            async function attempt(name, input) {
              const tool = tools[name];
              if (typeof tool !== "function") return "missing";
              try { await tool(input); return "ran"; } catch (e) { return "refused: " + String(e).slice(0, 200); }
            }
            result.apply_patch = await attempt("apply_patch", {{JsonSerializer.Serialize(patch)}});
            result.view_image = await attempt("view_image", { path: {{JsonSerializer.Serialize(imageFile)}} });
            result.app = await attempt({{JsonSerializer.Serialize(appTool)}}, {});
            text({{JsonSerializer.Serialize(ProbeMarker)}} + JSON.stringify(result));
            """;
    }

    /// <summary>The model's call of the check script, in the Responses API format.</summary>
    public static JsonObject ProbeCall(string? execNamespace, string script)
    {
        var call = new JsonObject
        {
            ["type"] = "custom_tool_call",
            ["id"] = "ctc-" + ProbeCallId,
            ["call_id"] = ProbeCallId,
            ["name"] = "exec",
            ["input"] = script
        };
        if (execNamespace is not null)
            call["namespace"] = execNamespace;
        return call;
    }

    /// <summary>
    /// What the check script reported, read from the request that carried its output back to the model. Null when the
    /// request has no output of it; <see cref="CodexProbeResult.Ran"/> is false when exec did not run it.
    /// </summary>
    public static CodexProbeResult? ReadProbe(JsonObject request)
    {
        if (request["input"] is not JsonArray input)
            return null;

        foreach (var item in input.OfType<JsonObject>())
        {
            if (Text(item["call_id"]) != ProbeCallId || Text(item["type"])?.EndsWith("_output", StringComparison.Ordinal) != true)
                continue;

            var output = OutputText(item["output"]);
            var start = output.IndexOf(ProbeMarker, StringComparison.Ordinal);
            if (start < 0)
                return CodexProbeResult.NotRun(output.Trim());

            try
            {
                if (JsonNode.Parse(output[(start + ProbeMarker.Length)..].Trim()) is not JsonObject report)
                    return CodexProbeResult.NotRun("the check script wrote nothing readable.");

                var tools = new Dictionary<string, string?>(StringComparer.Ordinal);
                if (report["tools"] is JsonArray listed)
                {
                    foreach (var tool in listed.OfType<JsonObject>())
                    {
                        if (Text(tool["name"]) is { } name)
                            tools[name] = Text(tool["description"]);
                    }
                }

                var attempts = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var name in GuardedTools.Keys.Append("app"))
                    attempts[name] = Text(report[name]) ?? "missing";

                return new CodexProbeResult(true, tools, attempts, null);
            }
            catch (JsonException)
            {
                return CodexProbeResult.NotRun("the check script wrote nothing readable.");
            }
        }

        return null;
    }

    /// <summary>
    /// What the app could not confirm about the tools Codex offers; empty when everything is as expected.
    /// </summary>
    /// <param name="offered">Tools in the model request.</param>
    /// <param name="probe">What the check script reported, or null when Codex offered no exec to run it with.</param>
    /// <param name="patchFileExists">Whether the file the script tried to write is on the disk.</param>
    /// <param name="appToolCalled">Whether the app's tool server saw the script's call.</param>
    public static IReadOnlyList<string> Evaluate(
        IReadOnlyDictionary<string, string?> offered,
        CodexProbeResult? probe,
        bool patchFileExists,
        bool appToolCalled,
        string serverName)
    {
        var findings = new List<string>();
        var appTools = AppToolNames(serverName);

        var tools = new Dictionary<string, string?>(offered, StringComparer.Ordinal);
        if (probe is { Ran: true })
        {
            foreach (var (name, description) in probe.Tools)
                tools[name] = description ?? tools.GetValueOrDefault(name);
        }

        var unknown = tools.Keys
            .Where(name => !AcceptedTools.Contains(name) && !GuardedTools.ContainsKey(name) && !appTools.Contains(name))
            .Order(StringComparer.Ordinal)
            .ToList();
        foreach (var name in unknown)
            findings.Add(Describe(name, tools[name]));

        foreach (var (name, reach) in GuardedTools)
        {
            if (!tools.ContainsKey(name))
                continue;

            var attempt = probe is { Ran: true } ? probe.Attempts.GetValueOrDefault(name) : null;
            var refused = attempt?.StartsWith("refused", StringComparison.Ordinal) == true || attempt == "missing";
            if (!refused || (name == "apply_patch" && patchFileExists))
                findings.Add($"{name}: it could {reach}, and the check could not confirm that it is blocked.");
        }

        if (probe is { Ran: false } notRun)
            findings.Add("exec, the tool Codex calls the app's tools with, did not run: " + Shorten(notRun.Output) + ".");
        else if (probe is { Ran: true } && (probe.Attempts.GetValueOrDefault("app") != "ran" || !appToolCalled))
            findings.Add("the app's database tools could not be reached, so the assistant would answer without them.");
        else if (probe is null && appTools.Any(name => !tools.ContainsKey(name)))
            findings.Add("the app's database tools were not found among the tools Codex offers.");

        return findings;
    }

    private static string Describe(string name, string? description)
    {
        var summary = description?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return string.IsNullOrWhiteSpace(summary) ? $"{name}: a tool this version of DataDeveloper does not know." : $"{name}: {Shorten(summary)}";
    }

    private static string Shorten(string text) => text.Length <= 160 ? text : text[..157] + "...";

    private static (bool Found, string? Namespace) FindExec(JsonArray tools, string? namespaceName)
    {
        foreach (var tool in tools.OfType<JsonObject>())
        {
            var type = Text(tool["type"]);
            var name = Text(tool["name"]);
            if (type == "namespace" && tool["tools"] is JsonArray children && name is not null)
            {
                if (FindExec(children, name) is { Found: true } found)
                    return found;
            }
            else if (name == "exec")
            {
                return (true, namespaceName);
            }
        }

        return (false, null);
    }

    private static void AddTools(JsonArray tools, string prefix, Dictionary<string, string?> names)
    {
        foreach (var tool in tools.OfType<JsonObject>())
        {
            var type = Text(tool["type"]);
            var name = Text(tool["name"]) ?? type ?? "(unnamed)";
            if (type == "namespace" && tool["tools"] is JsonArray children)
                AddTools(children, prefix.Length == 0 && name == RootNamespace ? string.Empty : prefix + name + "__", names);
            else
                names.TryAdd(prefix + name, Text(tool["description"]));
        }
    }

    private static string OutputText(JsonNode? output) => output switch
    {
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        JsonArray parts => string.Join("\n", parts.OfType<JsonObject>().Select(part => Text(part["text"])).Where(text => text is not null)),
        _ => string.Empty
    };

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

/// <summary>What the check script reported from inside Codex's <c>exec</c>.</summary>
/// <param name="Ran">False when exec did not run the script; <paramref name="Output"/> then says what Codex answered.</param>
/// <param name="Tools">Every tool exec can call, with its description.</param>
/// <param name="Attempts">For apply_patch, view_image and "app" (the app's tool): "ran", "missing" or "refused: why".</param>
public sealed record CodexProbeResult(
    bool Ran,
    IReadOnlyDictionary<string, string?> Tools,
    IReadOnlyDictionary<string, string> Attempts,
    string? Output)
{
    public static CodexProbeResult NotRun(string output) =>
        new(false, new Dictionary<string, string?>(), new Dictionary<string, string>(), output);
}
