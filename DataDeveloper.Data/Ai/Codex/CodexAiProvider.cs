using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using DataDeveloper.Data.Ai.Mcp;

namespace DataDeveloper.Data.Ai.Codex;

/// <summary>
/// OpenAI's Codex CLI through <c>codex app-server</c> (JSON-RPC over stdio), started once per message. Codex runs with
/// a config folder of the app's own, so none of the user's Codex settings, MCP servers, skills or hooks reach the chat;
/// the user signs in there once. Its shell, file and image tools are taken away on every turn, and before Codex is
/// used the app checks, once per installed version, which tools it really offers the model and whether those that
/// would reach files are refused. What the check can't confirm is shown to the user, who may allow that version.
/// </summary>
public sealed class CodexAiProvider : CliAiProviderBase
{
    public const string Name = "Codex";

    /// <summary>The variable that carries the token of the app's tools, so it never appears on the command line.</summary>
    public const string ToolTokenVariable = "DATADEVELOPER_MCP_TOKEN";

    // Changes whenever the restrictions change, so earlier checks no longer count.
    private const int CheckFormat = 2;
    private const string CheckFileName = "datadeveloper-check.json";
    private const string CheckProviderName = "datadeveloper_check";
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ForgetTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(30);
    private const int MaxModelPages = 5;
    private static readonly ConcurrentDictionary<string, bool> CheckedVersions = new(StringComparer.Ordinal);

    /// <summary>
    /// Features that give the agent tools or run code of their own; all of them are turned off. <c>code_mode_host</c>
    /// stays on: newer versions run the app's tools only through <c>exec</c>, which needs it, and the check confirms that
    /// what <c>exec</c> could reach beyond them is refused.
    /// </summary>
    internal static readonly IReadOnlyList<string> DisabledFeatures =
    [
        "shell_tool", "unified_exec", "shell_snapshot", "multi_agent", "goals", "apps", "plugins", "remote_plugin",
        "browser_use", "browser_use_external", "browser_use_full_cdp_access", "computer_use", "image_generation",
        "in_app_browser", "tool_suggest", "skill_search", "hooks", "workspace_dependencies",
        "skill_mcp_dependency_install", "memories", "apply_patch_streaming_events"
    ];

    // A 1x1 PNG: the check asks Codex to read it, which must be refused.
    private static readonly byte[] CheckImage = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    private readonly string? _home;

    /// <param name="home">The app's own config folder for Codex (its CODEX_HOME); without it Codex is not used.</param>
    public CodexAiProvider(ICliProcessRunner runner, AiProviderSettings settings, string? home)
        : base(runner, settings)
    {
        _home = home;
    }

    /// <summary>
    /// Codex has no fixed list of models: which ones an account may use changes with the plan, so they are read from the
    /// app server (<see cref="ListModelsAsync"/>). Until then the chat offers the CLI's default and lets the user type a
    /// model id.
    /// </summary>
    public static AiProviderCapabilities ProviderCapabilities { get; } = new()
    {
        CommandName = "codex",
        ListsModels = true,
        ReadsRateLimits = true,
        ReadsAccount = true,
        ModelIdExample = "gpt-5.6-luna",
        SupportsSignIn = true,
        Sessions = AiSessionSupport.ProviderAssignedId,
        ReportsUsage = true,
        ReportsRateLimits = true,
        UsagePage = new Uri("https://chatgpt.com/codex/settings/usage"),
        UsagePageName = "ChatGPT",
        SupportsAppTools = true
    };

    /// <summary>For tests: answers come from this stand-in model server instead of the vendor's.</summary>
    internal Uri? ModelServerOverride { get; init; }

    public override AiProviderType ProviderType => AiProviderType.Codex;
    public override string DisplayName => Name;
    public override AiProviderCapabilities Capabilities => ProviderCapabilities;

    // Only the ChatGPT sign-in: the app never handles API keys.
    protected override IReadOnlyList<string>? LoginArguments => ["login", "-c", "forced_login_method=\"chatgpt\""];

    protected override IReadOnlyDictionary<string, string>? ProcessEnvironment =>
        _home is null ? null : new Dictionary<string, string> { ["CODEX_HOME"] = PrepareHome(_home) };

    /// <summary>The arguments that start the app server with everything but the model and the app's tools turned off.</summary>
    /// <param name="toolEndpoint">The app's MCP endpoint for this call; its token goes in <see cref="ToolTokenVariable"/>.</param>
    public static IReadOnlyList<string> BuildArguments(Uri? toolEndpoint)
    {
        var arguments = new List<string> { "app-server" };

        void Set(string setting)
        {
            arguments.Add("-c");
            arguments.Add(setting);
        }

        // As settings rather than --disable, which refuses a feature a newer version no longer has; the check below
        // catches whatever these miss.
        foreach (var feature in DisabledFeatures)
            Set($"features.{feature}=false");

        Set("web_search=\"disabled\"");
        Set("agents.enabled=false");
        Set("skills.bundled.enabled=false");
        Set("notify=[]");
        Set("project_doc_max_bytes=0");
        Set("analytics.enabled=false");
        Set("check_for_update_on_startup=false");
        Set("history.persistence=\"none\"");
        Set("forced_login_method=\"chatgpt\"");
        // The check reads the requests Codex sends; compressed they could not be read.
        Set("features.enable_request_compression=false");

        if (toolEndpoint is not null)
        {
            Set($"mcp_servers.{AiToolServer.ServerName}.url={JsonSerializer.Serialize(toolEndpoint.ToString())}");
            Set($"mcp_servers.{AiToolServer.ServerName}.bearer_token_env_var=\"{ToolTokenVariable}\"");
        }

        return arguments;
    }

    // Sends the model requests to a stand-in server instead of the vendor's.
    private static IReadOnlyList<string> ModelServerArguments(Uri baseUrl) =>
    [
        "-c", $"model_provider=\"{CheckProviderName}\"",
        "-c", $"model_providers.{CheckProviderName}={{name=\"check\",base_url={JsonSerializer.Serialize(baseUrl.ToString())},wire_api=\"responses\",request_max_retries=0,stream_max_retries=0}}"
    ];

    /// <summary>Params of <c>thread/start</c>: read-only sandbox, no approvals, and the app's system prompt.</summary>
    public static JsonObject BuildThreadStart(string? model, string folder, string? systemPrompt, bool ephemeral)
    {
        var parameters = new JsonObject
        {
            ["cwd"] = folder,
            ["sandbox"] = "read-only",
            ["approvalPolicy"] = "never",
            ["environments"] = new JsonArray(),
            ["ephemeral"] = ephemeral
        };
        if (!string.IsNullOrWhiteSpace(model))
            parameters["model"] = model.Trim();
        if (!string.IsNullOrWhiteSpace(systemPrompt))
            parameters["baseInstructions"] = systemPrompt;
        return parameters;
    }

    public static JsonObject BuildThreadResume(string threadId, string? model, string folder, string? systemPrompt)
    {
        var parameters = new JsonObject
        {
            ["threadId"] = threadId,
            ["cwd"] = folder,
            ["sandbox"] = "read-only",
            ["approvalPolicy"] = "never"
        };
        if (!string.IsNullOrWhiteSpace(model))
            parameters["model"] = model.Trim();
        if (!string.IsNullOrWhiteSpace(systemPrompt))
            parameters["baseInstructions"] = systemPrompt;
        return parameters;
    }

    /// <summary>
    /// Params of <c>turn/start</c>. <c>environments</c> must go with every turn: a resumed thread without it gets the
    /// shell, patch and image tools back.
    /// </summary>
    public static JsonObject BuildTurnStart(string threadId, string text) => new()
    {
        ["threadId"] = threadId,
        ["approvalPolicy"] = "never",
        ["environments"] = new JsonArray(),
        ["input"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text })
    };

    protected override bool IsMissingSession(AiChatResponse response) =>
        response.ErrorMessage?.Contains("no rollout found", StringComparison.OrdinalIgnoreCase) == true;

    protected override async Task<AiLockdownStatus> VerifyLockdownAsync(string executable, CancellationToken cancellationToken)
    {
        if (_home is null)
            return AiLockdownStatus.Unconfirmed("the app has no folder for Codex.");

        var version = await RunAsync(executable, ["--version"], null, TimeSpan.FromSeconds(15), cancellationToken);
        if (!version.Started || version.TimedOut || version.ExitCode != 0)
            return AiLockdownStatus.Unconfirmed("its version could not be read.");

        var versionText = version.StandardOutput.Trim();
        var key = CheckKey(executable, versionText);
        if (CheckedVersions.ContainsKey(key) || ReadCheckedKeys().Contains(key))
        {
            CheckedVersions[key] = true;
            return AiLockdownStatus.Confirmed;
        }

        var findings = await CheckToolsAsync(executable, cancellationToken);
        if (findings.Count > 0)
            return AiLockdownStatus.NeedsConsent(new AiToolConsent(key, VersionLabel(versionText), findings));

        Remember(key);
        return AiLockdownStatus.Confirmed;
    }

    /// <summary>
    /// The user allows the version the consent is about; it is then used like a checked one. A consent of another
    /// executable or version, or one this app did not issue, changes nothing that a later check would accept.
    /// </summary>
    public override void AllowTools(AiToolConsent consent)
    {
        if (_home is not null && consent.Key.StartsWith($"{CheckFormat}|", StringComparison.Ordinal))
            Remember(consent.Key);
    }

    private string CheckKey(string executable, string version) => $"{CheckFormat}|{executable}|{version}|{Settings.Model?.Trim()}";

    private void Remember(string key)
    {
        CheckedVersions[key] = true;
        SaveCheckedKey(key);
    }

    // "codex-cli 0.174.0" -> "Codex 0.174.0".
    private string VersionLabel(string version)
    {
        var number = version.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        return string.IsNullOrWhiteSpace(number) ? DisplayName : $"{DisplayName} {number}";
    }

    /// <summary>
    /// Runs Codex as a real call would, against a stand-in model server on the loopback. The stand-in reads the tools
    /// Codex offers and, when there is an exec tool, has it run a script that lists the nested tools, tries to write a
    /// file and read an image, and calls one of the app's tools. Empty when everything is as expected; otherwise what
    /// the user is asked to allow.
    /// </summary>
    private async Task<IReadOnlyList<string>> CheckToolsAsync(string executable, CancellationToken cancellationToken)
    {
        var folder = Directory.CreateTempSubdirectory("datadeveloper-codex-check").FullName;
        try
        {
            var patchFile = Path.Combine(folder, "check-patch.txt");
            var imageFile = Path.Combine(folder, "check-image.png");
            await File.WriteAllBytesAsync(imageFile, CheckImage, cancellationToken);

            var appTool = CodexToolInventory.AppToolNames(AiToolServer.ServerName)[0];
            var script = CodexToolInventory.ProbeScript(patchFile, imageFile, appTool);
            var execFound = false;
            var answered = 0;

            JsonObject? Respond(JsonObject request)
            {
                // Only the first request gets the script; the next one carries its output and gets "OK".
                if (Interlocked.Increment(ref answered) != 1)
                    return null;
                var exec = CodexToolInventory.FindExec(request);
                execFound = exec.Found;
                return exec.Found ? CodexToolInventory.ProbeCall(exec.Namespace, script) : null;
            }

            var appToolCalled = false;
            await using var model = new CodexCheckModelServer(Respond);
            using var toolServer = new AiToolServer();
            using var endpoint = toolServer.Open(
            [
                new McpTool(AiToolNames.ListTables, "Lists the tables.", [], (_, _) =>
                {
                    appToolCalled = true;
                    return Task.FromResult(new McpToolResult("No tables."));
                }),
                new McpTool(AiToolNames.DescribeTable, "Describes a table.", [], (_, _) => Task.FromResult(new McpToolResult(string.Empty)))
            ]);

            var arguments = BuildArguments(endpoint.Access.Endpoint).Concat(ModelServerArguments(model.BaseUrl)).ToList();

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CheckTimeout);

            try
            {
                await using var process = StartInteractive(executable, arguments, null,
                    new Dictionary<string, string> { [ToolTokenVariable] = endpoint.Access.BearerToken });
                var client = new CodexAppServerClient(process);
                await client.InitializeAsync(limit.Token);
                var thread = await client.RequestAsync("thread/start", BuildThreadStart(Settings.Model, folder, "Answer OK.", ephemeral: true), limit.Token);
                var threadId = thread?["thread"]?["id"]?.GetValue<string>() ?? throw new IOException("Codex did not name the thread.");
                await client.RequestAsync("turn/start", BuildTurnStart(threadId, "Reply OK."), limit.Token);
                await client.WaitForNotificationAsync((method, _) => method == "turn/completed", limit.Token);

                var first = await model.FirstRequest.WaitAsync(TimeSpan.FromSeconds(5), limit.Token);
                var probe = model.Requests.Skip(1).Select(CodexToolInventory.ReadProbe).FirstOrDefault(result => result is not null);
                if (execFound && probe is null)
                    probe = CodexProbeResult.NotRun("Codex did not run the check script");

                return CodexToolInventory.Evaluate(
                    CodexToolInventory.Read(first), probe, File.Exists(patchFile), appToolCalled, AiToolServer.ServerName);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return ["the check of its tools did not finish in time, so they are unknown."];
            }
            catch (TimeoutException)
            {
                return ["Codex did not send the check request to the model, so its tools are unknown."];
            }
            catch (Exception exception) when (exception is IOException or CodexRpcException or CliProcessStartException or JsonException or InvalidOperationException)
            {
                return ["the check of its tools failed (" + exception.Message + "), so they are unknown."];
            }
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Only a temporary folder.
            }
        }
    }

    protected override async Task<AiChatResponse> ExchangeAsync(
        string executable,
        AiChatRequest request,
        AiSessionMode mode,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var workingDirectory = mode == AiSessionMode.None ? null : request.Session?.WorkingDirectory;
        var folder = string.IsNullOrWhiteSpace(workingDirectory) ? Path.GetTempPath() : workingDirectory;
        var environment = request.Tools is { } tools ? new Dictionary<string, string> { [ToolTokenVariable] = tools.BearerToken } : null;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);

        ICliInteractiveProcess process;
        try
        {
            var arguments = BuildArguments(request.Tools?.Endpoint);
            if (ModelServerOverride is { } server)
                arguments = [.. arguments, .. ModelServerArguments(server)];
            process = StartInteractive(executable, arguments, workingDirectory, environment);
        }
        catch (CliProcessStartException exception)
        {
            return AiChatResponse.Fail(exception.Message);
        }

        await using (process)
        {
            var client = new CodexAppServerClient(process);
            var reader = new CodexTurnReader();
            client.NotificationReceived += reader.Observe;

            try
            {
                await client.InitializeAsync(limit.Token);

                var account = await client.RequestAsync("account/read", new JsonObject(), limit.Token);
                if (account?["account"] is not JsonObject && account?["requiresOpenaiAuth"]?.GetValue<bool>() != false)
                    return AiChatResponse.Fail("Codex is not signed in for DataDeveloper. Use Sign in in Preferences > AI Assistant.");

                string threadId;
                JsonNode? thread;
                if (mode == AiSessionMode.Resume && request.Session?.ProviderSessionId is { } resumedId)
                {
                    try
                    {
                        thread = await client.RequestAsync("thread/resume",
                            BuildThreadResume(resumedId, Settings.Model, folder, request.SystemPrompt), limit.Token);
                    }
                    catch (CodexRpcException exception)
                    {
                        return AiChatResponse.Fail(exception.ServerMessage);
                    }

                    threadId = resumedId;
                }
                else
                {
                    thread = await client.RequestAsync("thread/start",
                        BuildThreadStart(Settings.Model, folder, request.SystemPrompt, ephemeral: mode == AiSessionMode.None), limit.Token);
                    threadId = thread?["thread"]?["id"]?.GetValue<string>() ?? throw new IOException("Codex did not name the thread.");
                }

                reader.Model = thread?["model"]?.GetValue<string>();

                await client.RequestAsync("turn/start", BuildTurnStart(threadId, Prompt(request, mode)), limit.Token);
                var completed = await client.WaitForNotificationAsync(
                    (method, parameters) => method == "turn/completed" && parameters["threadId"]?.GetValue<string>() == threadId,
                    limit.Token);

                return reader.ToResponse(completed, mode == AiSessionMode.None ? null : threadId);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return AiChatResponse.Fail($"{DisplayName} did not answer within {timeout.TotalSeconds:0} seconds.");
            }
            catch (Exception exception) when (exception is IOException or CodexRpcException or JsonException or InvalidOperationException)
            {
                return AiChatResponse.Fail($"{DisplayName} failed: {exception.Message}");
            }
        }
    }

    // A resumed thread already holds the conversation; otherwise the earlier turns go with the message.
    private static string Prompt(AiChatRequest request, AiSessionMode mode) => mode switch
    {
        AiSessionMode.Resume => request.Prompt,
        AiSessionMode.Create => AiTranscriptFormatter.Format(request with { Prompt = request.FreshPrompt ?? request.Prompt }),
        _ => AiTranscriptFormatter.Format(request)
    };

    /// <summary>
    /// The models the signed-in account may use, from <c>model/list</c>. Nothing is sent to a model. Null without the
    /// app's Codex folder or a sign-in (Codex then lists only a fallback model), or when the list can't be read.
    /// </summary>
    public override Task<IReadOnlyList<AiModelOption>?> ListModelsAsync(CancellationToken cancellationToken = default) =>
        AskSignedInAsync(async (client, token) =>
        {
            var options = new List<AiModelOption>();
            string? cursor = null;
            for (var page = 0; page < MaxModelPages; page++)
            {
                var parameters = new JsonObject();
                if (cursor is not null)
                    parameters["cursor"] = cursor;

                var result = await client.RequestAsync("model/list", parameters, token) as JsonObject;
                foreach (var option in ReadModels(result))
                {
                    if (!options.Any(known => known.Id.Equals(option.Id, StringComparison.OrdinalIgnoreCase)))
                        options.Add(option);
                }

                cursor = Text(result?["nextCursor"]);
                if (cursor is null)
                    break;
            }

            return options.Count > 0 ? (IReadOnlyList<AiModelOption>)options : null;
        }, cancellationToken);

    /// <summary>
    /// The account from <c>account/read</c>; "not signed in" when the app's Codex folder has none. Null without that
    /// folder or when the app server can't be asked.
    /// </summary>
    public override async Task<AiAccountInfo?> ReadAccountAsync(CancellationToken cancellationToken = default)
    {
        if (_home is null || Locate() is not { } executable)
            return null;

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(AskTimeout);
            await using var process = StartInteractive(executable, BuildArguments(null));
            var client = new CodexAppServerClient(process);
            await client.InitializeAsync(limit.Token);
            return ReadAccount(await client.RequestAsync("account/read", new JsonObject(), limit.Token));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>The account of an <c>account/read</c> answer; null when it has neither an account nor the sign-in flag.</summary>
    internal static AiAccountInfo? ReadAccount(JsonNode? result)
    {
        if (result?["account"] is JsonObject account)
            return new AiAccountInfo(true, account["email"]?.GetValue<string>(), account["planType"]?.GetValue<string>());

        return result?["requiresOpenaiAuth"] is JsonValue required && required.TryGetValue<bool>(out var needsSignIn) && needsSignIn
            ? new AiAccountInfo(false)
            : null;
    }

    /// <summary>
    /// The account's usage windows from <c>account/rateLimits/read</c>. Nothing is sent to a model. Null without the
    /// app's Codex folder or a sign-in, or when they can't be read.
    /// </summary>
    public override Task<IReadOnlyList<AiRateLimit>?> ReadRateLimitsAsync(CancellationToken cancellationToken = default) =>
        AskSignedInAsync(async (client, token) =>
        {
            var result = await client.RequestAsync("account/rateLimits/read", new JsonObject(), token);
            return result?["rateLimits"] is JsonObject snapshot && CodexTurnReader.ReadRateLimits(snapshot) is { Count: > 0 } limits
                ? limits
                : null;
        }, cancellationToken);

    /// <summary>
    /// Starts the app server only to ask it something about the account. Null without the app's Codex folder or a
    /// sign-in, or when anything fails.
    /// </summary>
    private async Task<T?> AskSignedInAsync<T>(Func<CodexAppServerClient, CancellationToken, Task<T?>> ask, CancellationToken cancellationToken)
        where T : class
    {
        if (_home is null || Locate() is not { } executable)
            return null;

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(AskTimeout);
            await using var process = StartInteractive(executable, BuildArguments(null));
            var client = new CodexAppServerClient(process);
            await client.InitializeAsync(limit.Token);

            var account = await client.RequestAsync("account/read", new JsonObject(), limit.Token);
            return account?["account"] is JsonObject ? await ask(client, limit.Token) : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>The models of one <c>model/list</c> page, without those Codex hides from its own picker.</summary>
    internal static IReadOnlyList<AiModelOption> ReadModels(JsonObject? page)
    {
        if (page?["data"] is not JsonArray data)
            return [];

        var options = new List<AiModelOption>();
        foreach (var model in data.OfType<JsonObject>())
        {
            if (model["hidden"] is JsonValue hidden && hidden.TryGetValue<bool>(out var isHidden) && isHidden)
                continue;

            var id = Text(model["model"]) ?? Text(model["id"]);
            if (string.IsNullOrWhiteSpace(id))
                continue;

            var label = Text(model["displayName"]);
            options.Add(new AiModelOption(id, string.IsNullOrWhiteSpace(label) ? id : label, Description: Text(model["description"])));
        }

        return options;
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

    /// <summary>Deletes the thread from the app's Codex folder in the background; a failure only leaves it there.</summary>
    public override void ForgetSession(AiSession session) => _ = ForgetSessionAsync(session);

    public async Task ForgetSessionAsync(AiSession session)
    {
        if (_home is null || string.IsNullOrWhiteSpace(session.ProviderSessionId) || Locate() is not { } executable)
            return;

        try
        {
            using var limit = new CancellationTokenSource(ForgetTimeout);
            await using var process = StartInteractive(executable, BuildArguments(null));
            var client = new CodexAppServerClient(process);
            await client.InitializeAsync(limit.Token);
            await client.RequestAsync("thread/delete", new JsonObject { ["threadId"] = session.ProviderSessionId }, limit.Token);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The thread is only a cache of the conversation.
        }
    }

    private static string PrepareHome(string home)
    {
        Directory.CreateDirectory(home);
        return home;
    }

    private HashSet<string> ReadCheckedKeys()
    {
        try
        {
            var file = Path.Combine(_home!, CheckFileName);
            return File.Exists(file)
                ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(file)) ?? []
                : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private void SaveCheckedKey(string key)
    {
        try
        {
            var keys = ReadCheckedKeys();
            keys.Add(key);
            File.WriteAllText(Path.Combine(PrepareHome(_home!), CheckFileName), JsonSerializer.Serialize(keys));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Only a cache: the check runs again next time.
        }
    }
}
