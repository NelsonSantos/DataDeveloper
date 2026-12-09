using System.Text.Json;
using System.Text.Json.Nodes;

namespace DataDeveloper.Data.Ai;

/// <summary>
/// Claude Code CLI in print mode (`claude -p`). Its own tools are disabled so the assistant can never read files or run
/// commands on the user's machine; the only tools it may get are the app's, through the app's MCP server.
/// </summary>
public sealed class ClaudeCodeAiProvider : OneShotCliAiProviderBase
{
    public ClaudeCodeAiProvider(ICliProcessRunner runner, AiProviderSettings settings)
        : base(runner, settings)
    {
    }

    public const string Name = "Claude Code";

    /// <summary>
    /// The CLI's own default model depends on the plan (some default to the most expensive family), so the app picks a
    /// balanced one instead.
    /// </summary>
    public const string DefaultModelId = "sonnet";

    /// <summary>
    /// The CLI lists the models of the signed-in account when it starts (<see cref="ListModelsAsync"/>). These aliases
    /// are offered when that list can't be read: they always resolve to the newest model of a family.
    /// </summary>
    public static AiProviderCapabilities ProviderCapabilities { get; } = new()
    {
        CommandName = "claude",
        Models =
        [
            new("opus", "Opus (latest)", IsAlias: true),
            new("sonnet", "Sonnet (latest)", IsAlias: true),
            new("haiku", "Haiku (latest)", IsAlias: true)
        ],
        ListsModels = true,
        ReadsRateLimits = true,
        ReadsAccount = true,
        DefaultModel = DefaultModelId,
        ModelIdExample = "claude-sonnet-5-5",
        SupportsSignIn = true,
        Sessions = AiSessionSupport.AppAssignedId,
        ReportsUsage = true,
        ReportsRateLimits = true,
        UsagePage = new Uri("https://claude.ai/settings/usage"),
        UsagePageName = "Claude",
        SupportsAppTools = true
    };

    private static readonly TimeSpan ControlTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Starts the CLI only to ask it something (its models, its usage): the same restrictions as a chat, no session, and
    /// no message, so no model runs.
    /// </summary>
    internal static IReadOnlyList<string> ControlArguments { get; } =
    [
        "-p",
        "--input-format", "stream-json",
        "--output-format", "stream-json",
        "--verbose",
        "--tools", "",
        "--strict-mcp-config",
        "--disable-slash-commands",
        "--no-session-persistence"
    ];

    public override AiProviderType ProviderType => AiProviderType.ClaudeCode;
    public override string DisplayName => Name;
    public override AiProviderCapabilities Capabilities => ProviderCapabilities;

    protected override IReadOnlyList<string>? LoginArguments => ["auth", "login", "--claudeai"];

    public override async Task<IReadOnlyList<AiModelOption>?> ListModelsAsync(CancellationToken cancellationToken = default) =>
        await AskCliAsync(["initialize"], cancellationToken) is { } result ? ReadModels(result) : null;

    /// <summary>The account from <c>claude auth status</c>; null when the command fails or answers with something else.</summary>
    public override async Task<AiAccountInfo?> ReadAccountAsync(CancellationToken cancellationToken = default)
    {
        if (Locate() is not { } executable)
            return null;

        try
        {
            var result = await RunAsync(executable, ["auth", "status"], null, ControlTimeout, cancellationToken);

            // A CLI that is not signed in answers with a failing exit code, but still with the JSON.
            return result.Started && !result.TimedOut ? ReadAccount(result.StandardOutput) : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>The account of a <c>claude auth status</c> answer; null when it is not the expected JSON.</summary>
    internal static AiAccountInfo? ReadAccount(string output)
    {
        if (TryParseObject(output.Trim()) is not { } status || status["loggedIn"] is not JsonValue loggedIn ||
            !loggedIn.TryGetValue<bool>(out var signedIn))
            return null;

        return signedIn ? new AiAccountInfo(true, Text(status["email"]), Text(status["subscriptionType"])) : new AiAccountInfo(false);
    }

    /// <summary>
    /// The 5 hour and weekly windows from the CLI's <c>get_usage</c> request. That request is not documented, so only
    /// those two windows are read, and anything unexpected leaves the windows to the answers (null).
    /// </summary>
    public override async Task<IReadOnlyList<AiRateLimit>?> ReadRateLimitsAsync(CancellationToken cancellationToken = default) =>
        await AskCliAsync(["initialize", "get_usage"], cancellationToken) is { } result ? ReadUsageLimits(result) : null;

    /// <summary>
    /// Starts the CLI only to send it control requests, one after the other (no message, so no model runs), and returns
    /// the answer to the last one; null when any of them fails.
    /// </summary>
    private async Task<JsonObject?> AskCliAsync(IReadOnlyList<string> subtypes, CancellationToken cancellationToken)
    {
        if (Locate() is not { } executable)
            return null;

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(ControlTimeout);
            await using var process = StartInteractive(executable, ControlArguments);

            JsonObject? result = null;
            foreach (var subtype in subtypes)
            {
                await process.WriteLineAsync(new JsonObject
                {
                    ["type"] = "control_request",
                    ["request_id"] = subtype,
                    ["request"] = new JsonObject { ["subtype"] = subtype }
                }.ToJsonString(), limit.Token);

                result = await ReadControlResponseAsync(process, subtype, limit.Token);
                if (result is null)
                    return null;
            }

            return result;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static async Task<JsonObject?> ReadControlResponseAsync(ICliInteractiveProcess process, string requestId, CancellationToken cancellationToken)
    {
        while (await process.ReadLineAsync(cancellationToken) is { } line)
        {
            if (TryParseObject(line) is not { } message ||
                Text(message["type"]) != "control_response" ||
                message["response"] is not JsonObject response ||
                Text(response["request_id"]) != requestId)
                continue;

            return Text(response["subtype"]) == "success" && response["response"] is JsonObject result ? result : null;
        }

        return null;
    }

    /// <summary>The <c>five_hour</c> and <c>seven_day</c> windows of a <c>get_usage</c> answer; null when it has neither.</summary>
    internal static IReadOnlyList<AiRateLimit>? ReadUsageLimits(JsonObject usage)
    {
        if (usage["rate_limits"] is not JsonObject windows ||
            usage["rate_limits_available"] is JsonValue available && available.TryGetValue<bool>(out var isAvailable) && !isAvailable)
            return null;

        var limits = new List<AiRateLimit>();
        foreach (var type in new[] { "five_hour", "seven_day" })
        {
            if (windows[type] is not JsonObject window ||
                window["utilization"] is not JsonValue value || !value.TryGetValue<double>(out var utilization) ||
                utilization is < 0 or > 1000)
                continue;

            var used = (int)Math.Round(utilization, MidpointRounding.AwayFromZero);
            DateTime? resetsAt = Text(window["resets_at"]) is { } reset &&
                                 DateTimeOffset.TryParse(reset, System.Globalization.CultureInfo.InvariantCulture,
                                     System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
                ? at.UtcDateTime
                : null;
            var locked = window["locked_reason"] is JsonValue reason && reason.TryGetValue<string>(out var text) && text.Length > 0;
            limits.Add(new AiRateLimit(used >= 100 || locked ? "limit_reached" : "allowed", resetsAt, type, UsedPercent: used));
        }

        return limits.Count > 0 ? limits : null;
    }

    /// <summary>
    /// The models in the CLI's answer to <c>initialize</c>. Its "default" entry is left out: the menu already offers the
    /// CLI's default. Null when there are none.
    /// </summary>
    internal static IReadOnlyList<AiModelOption>? ReadModels(JsonObject initializeResponse)
    {
        if (initializeResponse["models"] is not JsonArray models)
            return null;

        var options = new List<AiModelOption>();
        foreach (var model in models.OfType<JsonObject>())
        {
            var id = Text(model["value"]);
            if (string.IsNullOrWhiteSpace(id) || id.Equals("default", StringComparison.OrdinalIgnoreCase) ||
                options.Any(option => option.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                continue;

            var label = Text(model["displayName"]);
            // A family name ("sonnet") always resolves to that family's newest model.
            var isAlias = !id.StartsWith("claude-", StringComparison.OrdinalIgnoreCase);
            options.Add(new AiModelOption(id, string.IsNullOrWhiteSpace(label) ? id : label, isAlias, Text(model["description"])));
        }

        return options.Count > 0 ? options : null;
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : null;

    private static JsonObject? TryParseObject(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The restrictions are command line flags of every call, and the CLI refuses to run with a flag it does not know.
    // Every call also checks the tools the CLI reports before the model runs (see CreateOutputWatcher).
    protected override Task<AiLockdownStatus> VerifyLockdownAsync(string executable, CancellationToken cancellationToken) =>
        Task.FromResult(AiLockdownStatus.Confirmed);

    protected override bool IsMissingSession(AiChatResponse response) =>
        response.ErrorMessage?.Contains("No conversation found", StringComparison.OrdinalIgnoreCase) == true;

    protected override bool IsSessionInUse(AiChatResponse response) =>
        response.ErrorMessage?.Contains("already in use", StringComparison.OrdinalIgnoreCase) == true;

    protected override IReadOnlyList<string> BuildArguments(AiChatRequest request, AiSessionMode mode, string? toolConfigFile)
    {
        var arguments = new List<string>
        {
            "-p",
            "--output-format", "stream-json",
            "--verbose",
            "--tools", "",
            // --tools covers only the built-in tools: without this the user's own MCP servers are loaded into the chat.
            "--strict-mcp-config"
        };

        if (request.Tools is { } tools && toolConfigFile is not null)
        {
            // Both options take several values, so each is followed by another option to end its list.
            arguments.Add("--mcp-config");
            arguments.Add(toolConfigFile);
            // Without this the CLI, which cannot ask for permission in print mode, refuses every call to the tools.
            arguments.Add("--allowedTools");
            arguments.Add(string.Join(",", ToolNames(tools)));
        }

        arguments.Add("--disable-slash-commands");

        switch (mode)
        {
            case AiSessionMode.Create when request.Session is { } created:
                arguments.Add("--session-id");
                arguments.Add(created.Id.ToString());
                break;
            case AiSessionMode.Resume when request.Session is { } resumed:
                arguments.Add("--resume");
                arguments.Add(resumed.Id.ToString());
                break;
            default:
                arguments.Add("--no-session-persistence");
                break;
        }

        if (!string.IsNullOrWhiteSpace(Settings.Model))
        {
            arguments.Add("--model");
            arguments.Add(Settings.Model.Trim());
        }

        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            arguments.Add("--system-prompt");
            arguments.Add(request.SystemPrompt);
        }

        return arguments;
    }

    /// <summary>Deletes the stored session, which the CLI keeps as <c>projects/&lt;folder&gt;/&lt;id&gt;.jsonl</c> in its config folder.</summary>
    public override void ForgetSession(AiSession session)
    {
        var sessionId = session.Id;
        try
        {
            var configFolder = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            if (string.IsNullOrWhiteSpace(configFolder))
                configFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

            var projects = Path.Combine(configFolder, "projects");
            if (!Directory.Exists(projects))
                return;

            foreach (var project in Directory.EnumerateDirectories(projects))
            {
                var file = Path.Combine(project, sessionId + ".jsonl");
                if (File.Exists(file))
                    File.Delete(file);

                var folder = Path.Combine(project, sessionId.ToString());
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Cleaning up is best effort: a leftover session file is harmless and has an id nothing will resume.
        }
    }

    protected override string? BuildToolConfiguration(AiToolAccess tools) =>
        new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                [tools.ServerName] = new JsonObject
                {
                    ["type"] = "http",
                    ["url"] = tools.Endpoint.ToString(),
                    ["headers"] = new JsonObject { ["Authorization"] = "Bearer " + tools.BearerToken }
                }
            }
        }.ToJsonString();

    /// <summary>The names the CLI gives the app's tools: <c>mcp__&lt;server&gt;__&lt;tool&gt;</c>.</summary>
    private static IEnumerable<string> ToolNames(AiToolAccess tools) =>
        tools.AllowedTools.Select(tool => $"mcp__{tools.ServerName}__{tool}");

    // The first event lists the tools the model will be offered; anything unexpected stops the CLI before the model runs.
    protected override Func<string, bool>? CreateOutputWatcher(AiChatRequest request) =>
        line => ReadInitEvent(line) is not { } init || CheckOfferedTools(init, request.Tools) is null;

    private static JsonElement? ReadInitEvent(string line)
    {
        if (!line.StartsWith('{') || !line.Contains("\"init\"", StringComparison.Ordinal))
            return null;

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && ReadString(root, "type") == "system" && ReadString(root, "subtype") == "init"
                ? root.Clone()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Why the tools and MCP servers the CLI reports are not acceptable, or null when they are: only the app's tools, and
    /// only from the app's server, may be offered. Fewer is fine (the server may not have answered).
    /// </summary>
    private static string? CheckOfferedTools(JsonElement init, AiToolAccess? access)
    {
        if (!init.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
            return "the tools offered to the model could not be read";

        var allowedTools = access is null ? [] : ToolNames(access).ToHashSet(StringComparer.Ordinal);
        var unexpectedTools = tools.EnumerateArray()
            .Select(tool => tool.ValueKind == JsonValueKind.String ? tool.GetString() ?? string.Empty : tool.ToString())
            .Where(tool => !allowedTools.Contains(tool))
            .ToList();

        var unexpectedServers = new List<string>();
        if (init.TryGetProperty("mcp_servers", out var servers) && servers.ValueKind == JsonValueKind.Array)
        {
            unexpectedServers = servers.EnumerateArray()
                .Select(server => server.ValueKind == JsonValueKind.Object ? ReadString(server, "name") ?? string.Empty : server.ToString())
                .Where(server => access is null || !string.Equals(server, access.ServerName, StringComparison.Ordinal))
                .ToList();
        }

        if (unexpectedTools.Count == 0 && unexpectedServers.Count == 0)
            return null;

        var offered = unexpectedTools.Concat(unexpectedServers.Select(server => $"server {server}")).Take(10);
        return $"it offered the model tools the app did not allow ({string.Join(", ", offered)})";
    }

    protected override AiChatResponse ParseOutput(AiChatRequest request, string standardOutput)
    {
        // stream-json prints one JSON event per line; a single JSON object (the older `json` format) is the same with one line.
        JsonElement? resultEvent = null;
        JsonElement? initEvent = null;
        var rateLimits = new Dictionary<string, AiRateLimit>(StringComparer.OrdinalIgnoreCase);
        var parsedAnyJson = false;

        foreach (var line in standardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line[0] != '{')
                continue;

            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement.Clone();
                if (root.ValueKind != JsonValueKind.Object)
                    continue;

                parsedAnyJson = true;
                var type = ReadString(root, "type");
                if (type == "rate_limit_event")
                {
                    if (ReadRateLimit(root) is { } limit)
                        rateLimits[limit.WindowType ?? string.Empty] = limit;
                }
                else if (type == "system" && ReadString(root, "subtype") == "init")
                {
                    initEvent ??= root;
                }
                else if (type == "result" || (type is null && root.TryGetProperty("result", out _)))
                {
                    resultEvent = root;
                }
            }
            catch (JsonException)
            {
                // A line that is not JSON is ignored; the raw text fallback below covers output with no JSON at all.
            }
        }

        var limits = rateLimits.Count > 0 ? rateLimits.Values.ToList() : null;

        if (initEvent is { } init && CheckOfferedTools(init, request.Tools) is { } problem)
            return AiChatResponse.Fail($"The answer was refused because {problem}.", limits);

        if (resultEvent is { } root1)
        {
            var result = ReadString(root1, "result");
            if (string.IsNullOrWhiteSpace(result) && root1.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
                result = string.Join("; ", errors.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()));

            var isError = root1.TryGetProperty("is_error", out var errorElement) && errorElement.ValueKind == JsonValueKind.True;

            if (isError)
                return AiChatResponse.Fail(string.IsNullOrWhiteSpace(result) ? "Claude Code reported an error." : result.Trim(), limits);

            // Without the first event there is no telling which tools the model had.
            if (result is not null && initEvent is null)
                return AiChatResponse.Fail("The answer was refused because the tools offered to the model could not be checked.", limits);

            if (result is not null)
                return AiChatResponse.Ok(result.Trim(), ReadUsage(root1), limits);
        }

        // Plain text is not what the app asked for, and it would not say which tools the model had.
        return standardOutput.Trim().Length == 0 && !parsedAnyJson
            ? AiChatResponse.Fail("Claude Code returned an empty answer.", limits)
            : AiChatResponse.Fail("Claude Code returned an answer in a format this app does not understand.", limits);
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long ReadLong(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : 0;

    private static AiUsage? ReadUsage(JsonElement result)
    {
        if (!result.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
            return null;

        decimal? cost = result.TryGetProperty("total_cost_usd", out var costElement) && costElement.ValueKind == JsonValueKind.Number &&
                        costElement.TryGetDecimal(out var amount)
            ? amount
            : null;

        // The CLI may also run a small model for housekeeping (a summary of the turn), so modelUsage can list several
        // models; the one that did the most work is the one that answered.
        string? model = null;
        long? contextWindow = null;
        if (result.TryGetProperty("modelUsage", out var models) && models.ValueKind == JsonValueKind.Object)
        {
            var main = models.EnumerateObject()
                .Where(property => property.Value.ValueKind == JsonValueKind.Object)
                .OrderByDescending(property => ReadLong(property.Value, "inputTokens") + ReadLong(property.Value, "cacheReadInputTokens") +
                                               ReadLong(property.Value, "cacheCreationInputTokens") + ReadLong(property.Value, "outputTokens"))
                .Cast<JsonProperty?>()
                .FirstOrDefault();
            if (main is { } found)
            {
                model = found.Name;
                contextWindow = ReadLong(found.Value, "contextWindow") is > 0 and var window ? window : null;
            }
        }

        return new AiUsage(
            ReadLong(usage, "input_tokens"),
            ReadLong(usage, "cache_read_input_tokens"),
            ReadLong(usage, "cache_creation_input_tokens"),
            ReadLong(usage, "output_tokens"),
            cost,
            model,
            contextWindow);
    }

    private static AiRateLimit? ReadRateLimit(JsonElement eventElement)
    {
        if (!eventElement.TryGetProperty("rate_limit_info", out var info) || info.ValueKind != JsonValueKind.Object)
            return null;

        var status = ReadString(info, "status");
        if (status is null)
            return null;

        DateTime? resetsAt = info.TryGetProperty("resetsAt", out var resets) && resets.ValueKind == JsonValueKind.Number &&
                             resets.TryGetInt64(out var epochSeconds) && epochSeconds is > 0 and < 253_402_300_799
            ? DateTimeOffset.FromUnixTimeSeconds(epochSeconds).UtcDateTime
            : null;
        var usingOverage = info.TryGetProperty("isUsingOverage", out var overage) && overage.ValueKind == JsonValueKind.True;

        return new AiRateLimit(status, resetsAt, ReadString(info, "rateLimitType"), usingOverage);
    }
}
