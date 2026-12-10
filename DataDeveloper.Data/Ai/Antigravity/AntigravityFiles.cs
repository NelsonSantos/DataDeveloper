using System.Text.Json;
using System.Text.Json.Nodes;

namespace DataDeveloper.Data.Ai.Antigravity;

/// <summary>
/// The files the app keeps for Antigravity: its own Gemini folder, so none of the user's rules, skills or MCP servers
/// reach the chat, and in every working folder the hook that makes each tool ask for permission. They are written again
/// before every launch, so a damaged or edited file is repaired.
/// </summary>
public static class AntigravityFiles
{
    // "force_ask" sends the decision to the app (AntigravityToolGate) whatever the CLI's own settings say.
    private const string Decision = """{"decision":"force_ask","reason":"DataDeveloper decides"}""";

    private static readonly string[] DeniedPermissions =
        ["read_file(*)", "write_file(*)", "command(*)", "read_url(*)", "execute_url(*)"];

    public static string GeminiFolder(string home) => Path.Combine(home, "gemini");

    /// <summary>Where the CLI keeps the descriptions of an MCP server's tools.</summary>
    public static string ToolDescriptionsFolder(string home, string serverName) =>
        Path.Combine(GeminiFolder(home), "antigravity-cli", "mcp", serverName);

    /// <summary>The command of the hook: only what every system has, run in the folder of <c>hooks.json</c>.</summary>
    public static string HookCommand(bool windows) => windows ? "type decision.json" : "cat decision.json";

    /// <summary>The deny rules in the app's own settings, a second barrier for files, commands and URLs.</summary>
    public static void WriteSettings(string home)
    {
        var folder = Path.Combine(GeminiFolder(home), "antigravity-cli");
        Directory.CreateDirectory(folder);

        var file = Path.Combine(folder, "settings.json");
        var settings = ReadObject(file) ?? [];
        settings["permissions"] = new JsonObject
        {
            ["deny"] = new JsonArray(DeniedPermissions.Select(rule => (JsonNode)JsonValue.Create(rule)).ToArray())
        };
        File.WriteAllText(file, settings.ToJsonString());
    }

    public static void WriteHook(string workspace)
    {
        var folder = Path.Combine(workspace, ".agents");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "decision.json"), Decision);

        var hooks = new JsonObject
        {
            ["datadeveloper"] = new JsonObject
            {
                ["PreToolUse"] = new JsonArray(new JsonObject
                {
                    ["matcher"] = "*",
                    ["hooks"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "command",
                        ["command"] = HookCommand(OperatingSystem.IsWindows())
                    })
                })
            }
        };
        File.WriteAllText(Path.Combine(folder, "hooks.json"), hooks.ToJsonString());
    }

    /// <summary>Removes what the CLI stored for a conversation in the app's folder.</summary>
    public static void DeleteConversation(string home, string conversationId)
    {
        // The id names files, so anything but a plain id is left alone.
        if (!Guid.TryParse(conversationId, out var id))
            return;

        var data = Path.Combine(GeminiFolder(home), "antigravity-cli");
        var name = id.ToString("D");
        foreach (var file in new[]
                 {
                     Path.Combine(data, "conversations", name + ".db"),
                     Path.Combine(data, "conversations", name + ".db-wal"),
                     Path.Combine(data, "conversations", name + ".db-shm"),
                     Path.Combine(data, "conversations", name + ".pb"),
                     Path.Combine(data, "annotations", name + ".pbtxt")
                 })
        {
            if (File.Exists(file))
                File.Delete(file);
        }

        var brain = Path.Combine(data, "brain", name);
        if (Directory.Exists(brain))
            Directory.Delete(brain, recursive: true);
    }

    private static JsonObject? ReadObject(string file)
    {
        try
        {
            return File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) as JsonObject : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
