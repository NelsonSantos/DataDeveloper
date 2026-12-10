using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using DataDeveloper.Data.Ai;
using DataDeveloper.Data.Ai.Codex;
using Xunit;

namespace DataDeveloper.Tests.Ai;

public class CodexAiProviderTests : IDisposable
{
    private const string Version = "codex-cli 0.146.1";

    private readonly string _folder = Directory.CreateTempSubdirectory("ai-codex").FullName;
    private readonly string _executable;
    private readonly string _home;
    private readonly AppServerRunner _runner = new();

    public CodexAiProviderTests()
    {
        _executable = Path.Combine(_folder, "codex");
        File.WriteAllText(_executable, string.Empty);
        _home = Path.Combine(_folder, "home");
        Directory.CreateDirectory(_home);
        // The tools of this version were already checked, so no stand-in model server is needed.
        // Serialized, not typed by hand: the backslashes of a Windows path have to be escaped.
        File.WriteAllText(Path.Combine(_home, "datadeveloper-check.json"), JsonSerializer.Serialize(new[] { $"2|{_executable}|{Version}|" }));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private CodexAiProvider CreateProvider(string? home = "") =>
        new(_runner, new AiProviderSettings { ProviderType = AiProviderType.Codex, ExecutablePath = _executable }, home == "" ? _home : home);

    private AiSession Session(bool started = false, string? threadId = null) =>
        new(Guid.NewGuid(), started, Path.Combine(_folder, "session"), threadId);

    // Protocol pieces

    [Fact]
    public void Arguments_TurnOffEverythingButTheModelAndKeepTheTokenOffTheCommandLine()
    {
        var arguments = CodexAiProvider.BuildArguments(new Uri("http://127.0.0.1:5000/mcp/abc/"));
        var settings = arguments.Where((_, index) => index > 0 && arguments[index - 1] == "-c").ToList();

        Assert.Equal("app-server", arguments[0]);
        Assert.Contains("features.shell_tool=false", settings);
        Assert.Contains("features.unified_exec=false", settings);
        Assert.Contains("features.multi_agent=false", settings);
        Assert.Contains("features.hooks=false", settings);
        Assert.Contains("features.plugins=false", settings);
        Assert.Contains("web_search=\"disabled\"", settings);
        Assert.Contains("agents.enabled=false", settings);
        Assert.Contains("skills.bundled.enabled=false", settings);
        Assert.Contains("notify=[]", settings);
        Assert.Contains("forced_login_method=\"chatgpt\"", settings);
        Assert.Contains("mcp_servers.datadeveloper.url=\"http://127.0.0.1:5000/mcp/abc/\"", settings);
        Assert.Contains($"mcp_servers.datadeveloper.bearer_token_env_var=\"{CodexAiProvider.ToolTokenVariable}\"", settings);
        Assert.DoesNotContain(arguments, argument => argument.StartsWith("--disable", StringComparison.Ordinal));
    }

    [Fact]
    public void Arguments_WithoutToolsHaveNoMcpServer() =>
        Assert.DoesNotContain(CodexAiProvider.BuildArguments(null), argument => argument.Contains("mcp_servers", StringComparison.Ordinal));

    [Fact]
    public void ThreadAndTurn_AreReadOnlyWithoutApprovalsAndWithoutEnvironments()
    {
        var start = CodexAiProvider.BuildThreadStart("gpt-x", "/work", "prompt", ephemeral: true);
        var resume = CodexAiProvider.BuildThreadResume("t1", null, "/work", "prompt");
        var turn = CodexAiProvider.BuildTurnStart("t1", "hello");

        Assert.Equal("read-only", start["sandbox"]!.GetValue<string>());
        Assert.Equal("never", start["approvalPolicy"]!.GetValue<string>());
        Assert.Empty(start["environments"]!.AsArray());
        Assert.Equal("prompt", start["baseInstructions"]!.GetValue<string>());
        Assert.True(start["ephemeral"]!.GetValue<bool>());
        Assert.Equal("read-only", resume["sandbox"]!.GetValue<string>());
        Assert.Equal("never", resume["approvalPolicy"]!.GetValue<string>());
        Assert.Null(resume["model"]);
        Assert.Empty(turn["environments"]!.AsArray());
        Assert.Equal("hello", turn["input"]![0]!["text"]!.GetValue<string>());
    }

    // Tool check

    private static readonly string[] AppTools = ["mcp__datadeveloper__list_tables", "mcp__datadeveloper__describe_table"];

    // The request of Codex 0.174: its own tools in the "functions" namespace, the others nested in exec.
    private static JsonObject NamespacedRequest(params string[] extra) => new()
    {
        ["input"] = new JsonArray(new JsonObject
        {
            ["type"] = "additional_tools",
            ["tools"] = new JsonArray(
                new JsonObject
                {
                    ["type"] = "namespace",
                    ["name"] = "functions",
                    ["tools"] = new JsonArray(
                    [
                        new JsonObject { ["type"] = "custom", ["name"] = "exec", ["description"] = "Run JavaScript code\nmore" },
                        new JsonObject { ["type"] = "function", ["name"] = "wait" },
                        new JsonObject { ["type"] = "function", ["name"] = "send_message_to_user_async" },
                        .. extra.Select(name => (JsonNode)new JsonObject { ["type"] = "function", ["name"] = name, ["description"] = $"Does {name}.\nDetails." })
                    ])
                },
                new JsonObject
                {
                    ["type"] = "namespace",
                    ["name"] = "clock",
                    ["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["name"] = "sleep" })
                })
        })
    };

    // The request of older versions: tools at the top level, exec's nested tools in the turn metadata.
    private static JsonObject MetadataRequest(string[] topLevel, string[] nested) => new()
    {
        ["tools"] = new JsonArray(topLevel.Select(name => (JsonNode)new JsonObject { ["type"] = "function", ["name"] = name }).ToArray()),
        ["client_metadata"] = new JsonObject
        {
            ["x-codex-turn-metadata"] = new JsonObject
            {
                ["code_mode_tool_names"] = new JsonObject(nested.Select(name => KeyValuePair.Create(name, (JsonNode?)new JsonObject())))
            }.ToJsonString()
        }
    };

    private static CodexProbeResult Probe(string patch = "refused: no environment", string image = "refused: no environment", string app = "ran", params string[] extraTools)
    {
        var report = new JsonObject
        {
            ["tools"] = new JsonArray(
            [
                .. ((string[])["apply_patch", "view_image", "list_mcp_resources", .. AppTools, .. extraTools])
                    .Select(name => (JsonNode)new JsonObject { ["name"] = name, ["description"] = $"Nested {name}." })
            ]),
            ["apply_patch"] = patch,
            ["view_image"] = image,
            ["app"] = app
        };
        return CodexToolInventory.ReadProbe(ProbeOutput(new JsonArray(
            new JsonObject { ["type"] = "input_text", ["text"] = "Script completed\nOutput:\n" },
            new JsonObject { ["type"] = "input_text", ["text"] = CodexToolInventory.ProbeMarker + report.ToJsonString() })))!;
    }

    private static JsonObject ProbeOutput(JsonNode output) => new()
    {
        ["input"] = new JsonArray(
            new JsonObject { ["type"] = "message", ["role"] = "user" },
            new JsonObject { ["type"] = "custom_tool_call_output", ["call_id"] = CodexToolInventory.ProbeCallId, ["output"] = output })
    };

    private static IReadOnlyList<string> Evaluate(JsonObject request, CodexProbeResult? probe, bool patchFileExists = false, bool appToolCalled = true) =>
        CodexToolInventory.Evaluate(CodexToolInventory.Read(request), probe, patchFileExists, appToolCalled, "datadeveloper");

    [Fact]
    public void Read_NamesCodexsOwnToolsWithoutTheirNamespaceAndKeepsDescriptions()
    {
        var offered = CodexToolInventory.Read(NamespacedRequest("new_tool"));

        Assert.Equal(["clock__sleep", "exec", "new_tool", "send_message_to_user_async", "wait"], offered.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("Does new_tool.\nDetails.", offered["new_tool"]);
    }

    [Fact]
    public void FindExec_SaysWhichNamespaceToCallItWith()
    {
        Assert.Equal((true, "functions"), CodexToolInventory.FindExec(NamespacedRequest()));
        Assert.Equal((true, (string?)null), CodexToolInventory.FindExec(MetadataRequest(["exec"], [])));
        Assert.Equal((false, (string?)null), CodexToolInventory.FindExec(MetadataRequest(["wait"], [])));
    }

    [Fact]
    public void ProbeCall_RunsTheScriptThroughExecWithJsonEncodedPaths()
    {
        var script = CodexToolInventory.ProbeScript("/tmp/a \"b\"/patch.txt", "/tmp/image.png", AppTools[0]);
        var call = CodexToolInventory.ProbeCall("functions", script);

        // A quote in a path can't end the JavaScript string early.
        Assert.DoesNotContain("a \"b\"", script);
        Assert.Contains("\"/tmp/image.png\"", script);
        Assert.Contains("\"mcp__datadeveloper__list_tables\"", script);
        Assert.Contains("ALL_TOOLS", script);
        Assert.Equal("custom_tool_call", call["type"]!.GetValue<string>());
        Assert.Equal("exec", call["name"]!.GetValue<string>());
        Assert.Equal("functions", call["namespace"]!.GetValue<string>());
        Assert.Null(CodexToolInventory.ProbeCall(null, script)["namespace"]);
    }

    [Fact]
    public void ReadProbe_ReadsTheReportOrWhatCodexAnsweredInstead()
    {
        var probe = Probe();
        Assert.True(probe.Ran);
        Assert.Equal("Nested view_image.", probe.Tools["view_image"]);
        Assert.Equal("ran", probe.Attempts["app"]);

        var notRun = CodexToolInventory.ReadProbe(ProbeOutput(JsonValue.Create("code-mode host is disabled")))!;
        Assert.False(notRun.Ran);
        Assert.Equal("code-mode host is disabled", notRun.Output);

        Assert.Null(CodexToolInventory.ReadProbe(new JsonObject { ["input"] = new JsonArray() }));
    }

    [Fact]
    public void Evaluate_AcceptsTheLockedDownSetWhenFileToolsAreRefusedAndTheAppsToolsWork() =>
        Assert.Empty(Evaluate(NamespacedRequest(), Probe()));

    [Fact]
    public void Evaluate_NamesUnknownToolsWithTheirDescription()
    {
        var findings = Evaluate(NamespacedRequest("new_tool"), Probe(extraTools: "browser"));

        Assert.Equal(["browser: Nested browser.", "new_tool: Does new_tool."], findings);
    }

    [Theory]
    [InlineData("ran", "refused: no", false, "apply_patch")]
    [InlineData("refused: no", "ran", false, "view_image")]
    [InlineData("refused: no", "refused: no", true, "apply_patch")]
    public void Evaluate_FileToolsThatWerentRefusedNeedConsent(string patch, string image, bool patchFileExists, string tool)
    {
        var finding = Assert.Single(Evaluate(NamespacedRequest(), Probe(patch, image), patchFileExists));

        Assert.StartsWith(tool + ":", finding);
    }

    [Fact]
    public void Evaluate_SaysWhenExecDidNotRunTheScript()
    {
        var finding = Assert.Single(Evaluate(NamespacedRequest(), CodexProbeResult.NotRun("code-mode host is disabled")));

        Assert.Contains("code-mode host is disabled", finding);
    }

    [Theory]
    [InlineData("refused: unknown tool", true)]
    [InlineData("ran", false)]
    public void Evaluate_SaysWhenTheAppsToolsCantBeReached(string app, bool called)
    {
        var finding = Assert.Single(Evaluate(NamespacedRequest(), Probe(app: app), appToolCalled: called));

        Assert.Contains("database tools", finding);
    }

    [Fact]
    public void Evaluate_OlderVersionsAreReadFromTheTurnMetadata()
    {
        Assert.Empty(Evaluate(MetadataRequest(["wait", "request_user_input"], ["update_plan", "skills__list", .. AppTools]), null));
        Assert.Contains("exec_command", Assert.Single(Evaluate(MetadataRequest(["wait", "exec_command"], AppTools), null)));
        Assert.Contains("apply_patch", Assert.Single(Evaluate(MetadataRequest(["wait"], [.. AppTools, "apply_patch"]), null)));
        Assert.Contains("not found", Assert.Single(Evaluate(MetadataRequest(["wait"], []), null)));
    }

    [Fact]
    public void AllowTools_RemembersTheVersionSoItIsUsedWithoutAnotherCheck()
    {
        File.Delete(Path.Combine(_home, "datadeveloper-check.json"));
        var provider = CreateProvider();

        provider.AllowTools(new AiToolConsent("1|old-format", "Codex 0.1", ["x"]));
        provider.AllowTools(new AiToolConsent($"2|{_executable}|{Version}|", "Codex 0.146.1", ["x"]));

        var saved = JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(_home, "datadeveloper-check.json")))!;
        Assert.Contains($"2|{_executable}|{Version}|", saved);
        Assert.DoesNotContain("1|old-format", saved);
    }

    [Fact]
    public void Arguments_KeepTheCodeModeHostThatRunsTheAppsTools() =>
        Assert.DoesNotContain(CodexAiProvider.BuildArguments(null), argument => argument.Contains("code_mode_host", StringComparison.Ordinal));

    // Turn reader

    [Fact]
    public void TurnReader_KeepsTheFinalAnswerUsageAndLimits()
    {
        var reader = new CodexTurnReader { Model = "gpt-x" };
        reader.Observe("item/completed", Item("Looking at the tables.", "commentary"));
        reader.Observe("item/completed", Item("Use a join.", "final_answer"));
        reader.Observe("thread/tokenUsage/updated", JsonNode.Parse("""
            {"tokenUsage":{"last":{"inputTokens":1000,"cachedInputTokens":800,"cacheWriteInputTokens":0,"outputTokens":50},"modelContextWindow":400000}}
            """)!.AsObject());
        reader.Observe("account/rateLimits/updated", JsonNode.Parse("""
            {"rateLimits":{"primary":{"usedPercent":42,"windowDurationMins":300,"resetsAt":1796668073},"secondary":{"usedPercent":100,"windowDurationMins":10080}}}
            """)!.AsObject());

        var response = reader.ToResponse(Completed("completed"), "t1");

        Assert.True(response.Success);
        Assert.Equal("Use a join.", response.Content);
        Assert.Equal("t1", response.SessionId);
        Assert.Equal(new AiUsage(200, 800, 0, 50, Model: "gpt-x", ContextWindow: 400000), response.Usage);
        var limits = response.RateLimits!.ToDictionary(limit => limit.WindowType!);
        Assert.Equal(42, limits["five_hour"].UsedPercent);
        Assert.True(limits["five_hour"].IsAllowed);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796668073).UtcDateTime, limits["five_hour"].ResetsAtUtc);
        Assert.False(limits["seven_day"].IsAllowed);
    }

    [Fact]
    public void TurnReader_ReportsAFailedTurn()
    {
        var reader = new CodexTurnReader();
        reader.Observe("error", JsonNode.Parse("""{"error":{"message":"retrying"},"willRetry":true}""")!.AsObject());

        var response = reader.ToResponse(Completed("failed", "usage limit reached"), "t1");

        Assert.False(response.Success);
        Assert.Equal("Codex: usage limit reached", response.ErrorMessage);
    }

    [Fact]
    public void UsageText_ShowsTheShareOfTheWindowInUse() =>
        Assert.StartsWith("42% used", AiUsageFormatter.DescribeRateLimitState(new AiRateLimit("allowed", null, "five_hour", UsedPercent: 42), DateTime.Now));

    private static JsonObject Item(string text, string? phase) =>
        new() { ["item"] = new JsonObject { ["type"] = "agentMessage", ["text"] = text, ["phase"] = phase } };

    private static JsonObject Completed(string status, string? error = null) => new()
    {
        ["threadId"] = "t1",
        ["turn"] = new JsonObject
        {
            ["status"] = status,
            ["error"] = error is null ? null : new JsonObject { ["message"] = error }
        }
    };

    // Client

    [Fact]
    public async Task Client_RefusesEveryRequestOfTheServerAndPassesNotificationsOn()
    {
        var process = new ScriptedProcess(request => request["method"]!.GetValue<string>() == "ping"
            ?
            [
                """{"id":"s1","method":"item/commandExecution/requestApproval","params":{}}""",
                """{"method":"warning","params":{"message":"careful"}}""",
                $$$"""{"id":{{{request["id"]}}},"result":{"pong":true}}"""
            ]
            : []);
        var client = new CodexAppServerClient(process);
        var notifications = new List<string>();
        client.NotificationReceived += (method, _) => notifications.Add(method);

        var result = await client.RequestAsync("ping", null, CancellationToken.None);

        Assert.True(result!["pong"]!.GetValue<bool>());
        Assert.Equal(["warning"], notifications);
        Assert.Equal(["item/commandExecution/requestApproval"], client.RefusedRequests);
        var refusal = process.Written.Select(line => JsonNode.Parse(line)!).Single(message => message["id"]?.ToString() == "s1");
        Assert.NotNull(refusal["error"]);
    }

    [Fact]
    public async Task Client_TurnsAnErrorAnswerIntoAnException()
    {
        var process = new ScriptedProcess(request =>
            [$$$"""{"id":{{{request["id"]}}},"error":{"code":-32600,"message":"no rollout found for thread id x"}}"""]);

        var exception = await Assert.ThrowsAsync<CodexRpcException>(() => new CodexAppServerClient(process).RequestAsync("thread/resume", [], CancellationToken.None));

        Assert.Equal("no rollout found for thread id x", exception.ServerMessage);
    }

    [Fact]
    public async Task Client_FailsWhenTheServerStops()
    {
        var process = new ScriptedProcess(_ => [], closeAfterAnswer: true);

        await Assert.ThrowsAsync<IOException>(() => new CodexAppServerClient(process).RequestAsync("initialize", [], CancellationToken.None));
    }

    // Provider

    [Fact]
    public async Task Send_StartsAThreadWithTheRestrictionsAndReadsTheAnswer()
    {
        var provider = CreateProvider();
        var tools = new AiToolAccess("datadeveloper", new Uri("http://127.0.0.1:5000/mcp/x/"), "very-secret", ["list_tables"]);

        var response = await provider.SendMessageAsync(new AiChatRequest("hello", "system prompt", Session: Session(), Tools: tools));

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal("answer", response.Content);
        Assert.Equal("thread-1", response.SessionId);
        Assert.Equal("gpt-x", response.Usage!.Model);

        var process = Assert.Single(_runner.Started);
        Assert.Equal(_home, process.Request.Environment!["CODEX_HOME"]);
        Assert.Equal("very-secret", process.Request.Environment![CodexAiProvider.ToolTokenVariable]);
        Assert.DoesNotContain(process.Request.Arguments, argument => argument.Contains("very-secret", StringComparison.Ordinal));

        var start = process.Sent("thread/start");
        Assert.Equal("system prompt", start["baseInstructions"]!.GetValue<string>());
        Assert.False(start["ephemeral"]!.GetValue<bool>());
        Assert.Empty(process.Sent("turn/start")["environments"]!.AsArray());
    }

    [Fact]
    public async Task Send_ResumesTheThreadAndStillSendsTheRestrictionsOnTheTurn()
    {
        var provider = CreateProvider();

        var response = await provider.SendMessageAsync(new AiChatRequest("again", Session: Session(true, "thread-9")));

        Assert.True(response.Success, response.ErrorMessage);
        var process = Assert.Single(_runner.Started);
        Assert.Equal("thread-9", process.Sent("thread/resume")["threadId"]!.GetValue<string>());
        var turn = process.Sent("turn/start");
        Assert.Equal("thread-9", turn["threadId"]!.GetValue<string>());
        Assert.Empty(turn["environments"]!.AsArray());
        Assert.Equal("again", turn["input"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Send_StartsANewThreadWhenTheOldOneIsGone()
    {
        _runner.MissingThreads.Add("thread-9");
        var provider = CreateProvider();

        var response = await provider.SendMessageAsync(new AiChatRequest("again", Session: Session(true, "thread-9")));

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal("thread-1", response.SessionId);
        Assert.Equal(2, _runner.Started.Count);
    }

    [Fact]
    public async Task Send_WithoutASessionUsesAnEphemeralThread()
    {
        var response = await CreateProvider().SendMessageAsync(new AiChatRequest("hello"));

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Null(response.SessionId);
        Assert.True(_runner.Started.Single().Sent("thread/start")["ephemeral"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Send_AsksToSignInWhenTheAppsCodexFolderHasNoAccount()
    {
        _runner.SignedIn = false;

        var response = await CreateProvider().SendMessageAsync(new AiChatRequest("hello"));

        Assert.False(response.Success);
        Assert.Contains("Sign in", response.ErrorMessage);
        Assert.Throws<KeyNotFoundException>(() => _runner.Started.Single().Sent("thread/start"));
    }

    [Fact]
    public async Task Send_WithoutTheAppsOwnFolderIsRefused()
    {
        var response = await CreateProvider(home: null).SendMessageAsync(new AiChatRequest("hello"));

        Assert.False(response.Success);
        Assert.Contains("no folder for Codex", response.ErrorMessage);
        Assert.Empty(_runner.Started);
    }

    [Fact]
    public async Task ForgetSession_DeletesTheThread()
    {
        await CreateProvider().ForgetSessionAsync(Session(true, "thread-9"));

        Assert.Equal("thread-9", _runner.Started.Single().Sent("thread/delete")["threadId"]!.GetValue<string>());
    }

    [Fact]
    public async Task SignIn_UsesTheAppsOwnFolderAndOnlyTheChatGptAccount()
    {
        await CreateProvider().SignInAsync();

        var login = _runner.Runs.Single(run => run.Arguments[0] == "login");
        Assert.Contains("forced_login_method=\"chatgpt\"", login.Arguments);
        Assert.Equal(_home, login.Environment!["CODEX_HOME"]);
    }

    // Models

    [Fact]
    public async Task ListModels_ReadsEveryPageWithoutHiddenModels()
    {
        var models = await CreateProvider().ListModelsAsync();

        Assert.NotNull(models);
        Assert.Equal(["gpt-a", "gpt-b"], models.Select(model => model.Id));
        Assert.Equal("GPT A", models[0].Label);
        Assert.Equal("Quick", models[0].Description);
        var process = _runner.Started.Single();
        Assert.Equal(_home, process.Request.Environment!["CODEX_HOME"]);
        Assert.DoesNotContain(process.Written, line => line.Contains("turn/start") || line.Contains("thread/start"));
    }

    [Fact]
    public async Task ListModels_WithoutASignInLeavesTheFallback()
    {
        _runner.SignedIn = false;

        Assert.Null(await CreateProvider().ListModelsAsync());
        Assert.DoesNotContain(_runner.Started.Single().Written, line => line.Contains("model/list"));
    }

    [Fact]
    public async Task ListModels_WithoutTheAppsOwnFolderReadsNothing()
    {
        Assert.Null(await CreateProvider(home: null).ListModelsAsync());
        Assert.Empty(_runner.Started);
    }

    [Fact]
    public void ReadModels_UsesTheModelIdAndSkipsBrokenEntries()
    {
        var page = JsonNode.Parse("""
            {"data":[{"id":"x","displayName":"Only id"},{"displayName":"No id"},{"model":"gpt-z"},"text"]}
            """)!.AsObject();

        var models = CodexAiProvider.ReadModels(page);

        Assert.Equal([new AiModelOption("x", "Only id"), new AiModelOption("gpt-z", "gpt-z")], models);
        Assert.Empty(CodexAiProvider.ReadModels(null));
    }

    [Fact]
    public async Task ReadRateLimits_ReadsTheAccountsWindowsWithoutATurn()
    {
        var limits = await CreateProvider().ReadRateLimitsAsync();

        Assert.Equal(
            [
                new AiRateLimit("allowed", DateTimeOffset.FromUnixTimeSeconds(1796690701).UtcDateTime, "five_hour", UsedPercent: 12),
                new AiRateLimit("limit_reached", DateTimeOffset.FromUnixTimeSeconds(1797049967).UtcDateTime, "seven_day", UsedPercent: 100)
            ],
            limits);
        Assert.DoesNotContain(_runner.Started.Single().Written, line => line.Contains("turn/start") || line.Contains("thread/start"));
    }

    [Fact]
    public async Task ReadRateLimits_WithoutASignInReadsNothing()
    {
        _runner.SignedIn = false;

        Assert.Null(await CreateProvider().ReadRateLimitsAsync());
        Assert.DoesNotContain(_runner.Started.Single().Written, line => line.Contains("rateLimits"));
    }

    [Fact]
    public void Capabilities_SayTheModelsAndUsageAreRead()
    {
        Assert.True(CodexAiProvider.ProviderCapabilities.ListsModels);
        Assert.True(CodexAiProvider.ProviderCapabilities.ReadsRateLimits);
    }

    /// <summary>Answers --version and plays a small <c>codex app-server</c>.</summary>
    private sealed class AppServerRunner : ICliProcessRunner
    {
        public List<CliProcessRequest> Runs { get; } = [];
        public List<ScriptedProcess> Started { get; } = [];
        public HashSet<string> MissingThreads { get; } = [];
        public bool SignedIn { get; set; } = true;

        public Task<CliProcessResult> RunAsync(CliProcessRequest request, CancellationToken cancellationToken = default)
        {
            Runs.Add(request);
            return Task.FromResult(new CliProcessResult(true, 0, request.Arguments[0] == "--version" ? Version + "\n" : "Signed in.", string.Empty, false));
        }

        public ICliInteractiveProcess StartInteractive(CliProcessRequest request)
        {
            var process = new ScriptedProcess(Answer) { Request = request };
            Started.Add(process);
            return process;
        }

        private IReadOnlyList<string> Answer(JsonObject request)
        {
            var id = request["id"]?.ToString();
            var parameters = request["params"] as JsonObject;
            string Result(string json) => $$"""{"id":{{id}},"result":{{json}}}""";

            return request["method"]!.GetValue<string>() switch
            {
                "initialize" => [Result("{}")],
                "initialized" => [],
                "account/read" => [Result(SignedIn ? """{"account":{"type":"chatgpt"},"requiresOpenaiAuth":true}""" : """{"account":null,"requiresOpenaiAuth":true}""")],
                "thread/start" => [Result("""{"thread":{"id":"thread-1"},"model":"gpt-x"}""")],
                "thread/resume" when MissingThreads.Contains(parameters!["threadId"]!.GetValue<string>()) =>
                    [$$$"""{"id":{{{id}}},"error":{"code":-32600,"message":"no rollout found for thread id {{{parameters["threadId"]}}}"}}"""],
                "thread/resume" => [Result("""{"thread":{"id":"resumed"},"model":"gpt-x"}""")],
                "thread/delete" => [Result("{}")],
                "account/rateLimits/read" => [Result("""
                    {"rateLimits":{"limitId":"codex","primary":{"usedPercent":12,"windowDurationMins":300,"resetsAt":1796690701},
                      "secondary":{"usedPercent":100,"windowDurationMins":10080,"resetsAt":1797049967}},
                     "rateLimitsByLimitId":{}}
                    """)],
                "model/list" when parameters?["cursor"] is null => [Result("""
                    {"data":[
                      {"id":"a","model":"gpt-a","displayName":"GPT A","description":"Quick","hidden":false},
                      {"id":"h","model":"gpt-hidden","displayName":"Hidden","hidden":true}
                    ],"nextCursor":"page-2"}
                    """)],
                "model/list" => [Result("""
                    {"data":[
                      {"id":"b","model":"gpt-b","displayName":"GPT B"},
                      {"id":"a","model":"gpt-a","displayName":"GPT A again"}
                    ],"nextCursor":null}
                    """)],
                "turn/start" =>
                [
                    Result("""{"turn":{"id":"turn-1"}}"""),
                    """{"method":"item/completed","params":{"item":{"type":"agentMessage","text":"answer","phase":"final_answer"}}}""",
                    """{"method":"thread/tokenUsage/updated","params":{"tokenUsage":{"last":{"inputTokens":10,"cachedInputTokens":0,"outputTokens":2}}}}""",
                    """{"method":"turn/completed","params":{"threadId":""" + "\"" + parameters!["threadId"] + "\"" + ""","turn":{"status":"completed"}}}"""
                ],
                var other => [$$$"""{"id":{{{id}}},"error":{"code":-32601,"message":"unexpected {{{other}}}"}}"""]
            };
        }
    }

    /// <summary>A process that answers each line written to it with the lines the script gives.</summary>
    private sealed class ScriptedProcess(Func<JsonObject, IReadOnlyList<string>> script, bool closeAfterAnswer = false) : ICliInteractiveProcess
    {
        private readonly Channel<string?> _output = Channel.CreateUnbounded<string?>();

        public CliProcessRequest Request { get; init; } = new("codex", [], null, null, TimeSpan.Zero);
        public List<string> Written { get; } = [];
        public string StandardError => string.Empty;

        public JsonObject Sent(string method) =>
            Written.Select(line => JsonNode.Parse(line)!.AsObject()).FirstOrDefault(message => message["method"]?.GetValue<string>() == method)?["params"]?.AsObject()
            ?? throw new KeyNotFoundException(method);

        public Task WriteLineAsync(string line, CancellationToken cancellationToken = default)
        {
            Written.Add(line);
            var message = JsonNode.Parse(line)!.AsObject();
            if (message["method"] is not null)
            {
                foreach (var answer in script(message))
                    _output.Writer.TryWrite(answer);
                if (closeAfterAnswer)
                    _output.Writer.TryWrite(null);
            }

            return Task.CompletedTask;
        }

        public async Task<string?> ReadLineAsync(CancellationToken cancellationToken = default) =>
            await _output.Reader.ReadAsync(cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void Account_ReadFromTheAccountAnswer()
    {
        var signedIn = CodexAiProvider.ReadAccount(JsonNode.Parse("""{"account":{"type":"chatgpt","email":"someone@example.com","planType":"plus"},"requiresOpenaiAuth":true}"""));
        var signedOut = CodexAiProvider.ReadAccount(JsonNode.Parse("""{"account":null,"requiresOpenaiAuth":true}"""));
        var unknown = CodexAiProvider.ReadAccount(JsonNode.Parse("""{"account":null,"requiresOpenaiAuth":false}"""));

        Assert.Equal(new AiAccountInfo(true, "someone@example.com", "plus"), signedIn);
        Assert.Equal(new AiAccountInfo(false), signedOut);
        Assert.Null(unknown);
        Assert.Null(CodexAiProvider.ReadAccount(null));
    }
}
