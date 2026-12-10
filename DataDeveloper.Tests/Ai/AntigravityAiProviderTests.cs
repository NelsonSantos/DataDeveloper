using System.Text.Json.Nodes;
using System.Threading.Channels;
using DataDeveloper.Data.Ai;
using DataDeveloper.Data.Ai.Antigravity;
using Xunit;

namespace DataDeveloper.Tests.Ai;

public class AntigravityAiProviderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("agy-tests").FullName;
    private readonly string _home;
    private readonly string _executable;
    private readonly FakeAgent _agent = new();

    public AntigravityAiProviderTests()
    {
        _home = Path.Combine(_root, "home");
        _executable = Path.Combine(_root, "agy");
        File.WriteAllText(_executable, string.Empty);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private AntigravityAiProvider Provider(string? model = null) =>
        new(_agent, new AiProviderSettings { ProviderType = AiProviderType.Antigravity, ExecutablePath = _executable, Model = model }, _home);

    private AiSession Session(bool started = false, string? providerId = null) =>
        new(Guid.NewGuid(), started, Path.Combine(_root, "work"), providerId);

    private static AiToolAccess Tools() =>
        new("datadeveloper", new Uri("http://127.0.0.1:5555/mcp"), "secret-token", ["list_tables"]);

    // Files

    [Fact]
    public void Hook_MakesEveryToolAskAndRepairsABrokenFile()
    {
        var workspace = Path.Combine(_root, "work");
        Directory.CreateDirectory(Path.Combine(workspace, ".agents"));
        File.WriteAllText(Path.Combine(workspace, ".agents", "hooks.json"), "{ broken");

        AntigravityFiles.WriteHook(workspace);

        var hooks = JsonNode.Parse(File.ReadAllText(Path.Combine(workspace, ".agents", "hooks.json")))!;
        var entry = hooks["datadeveloper"]!["PreToolUse"]![0]!;
        Assert.Equal("*", entry["matcher"]!.GetValue<string>());
        Assert.Equal(AntigravityFiles.HookCommand(OperatingSystem.IsWindows()), entry["hooks"]![0]!["command"]!.GetValue<string>());
        var decision = JsonNode.Parse(File.ReadAllText(Path.Combine(workspace, ".agents", "decision.json")))!;
        Assert.Equal("force_ask", decision["decision"]!.GetValue<string>());
    }

    [Fact]
    public void Hook_UsesOnlyWhatEachSystemHas()
    {
        Assert.Equal("cat decision.json", AntigravityFiles.HookCommand(windows: false));
        Assert.Equal("type decision.json", AntigravityFiles.HookCommand(windows: true));
    }

    [Theory]
    [InlineData("""{"theme":"dark","permissions":{"allow":["command(*)"]}}""", true)]
    [InlineData("{ broken", false)]
    public void Settings_DenyFilesCommandsAndUrls(string existing, bool keepsTheRest)
    {
        var folder = Path.Combine(AntigravityFiles.GeminiFolder(_home), "antigravity-cli");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "settings.json"), existing);

        AntigravityFiles.WriteSettings(_home);

        var settings = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "settings.json")))!;
        var denied = settings["permissions"]!["deny"]!.AsArray().Select(node => node!.GetValue<string>()).ToList();
        Assert.Contains("command(*)", denied);
        Assert.Contains("read_url(*)", denied);
        Assert.Null(settings["permissions"]!["allow"]);
        Assert.Equal(keepsTheRest ? "dark" : null, settings["theme"]?.GetValue<string>());
    }

    // The gate

    private static JsonObject Permission(string name, JsonObject? input, string id = "call-1", bool withReject = true)
    {
        var options = new JsonArray(new JsonObject { ["optionId"] = "yes", ["kind"] = "allow_once" });
        if (withReject)
            options.Add(new JsonObject { ["optionId"] = "no", ["kind"] = "reject_once" });
        return new JsonObject
        {
            ["toolCall"] = new JsonObject { ["toolCallId"] = id, ["name"] = name, ["rawInput"] = input },
            ["options"] = options
        };
    }

    private static string? Chosen(JsonObject answer) => answer["outcome"]!["optionId"]?.GetValue<string>();

    private static JsonObject McpInput(string server, string tool) => new() { ["ServerName"] = server, ["ToolName"] = tool };

    [Fact]
    public void Gate_ApprovesOnlyTheAppsDatabaseTools()
    {
        var gate = new AntigravityToolGate("datadeveloper", ["list_tables"]);

        Assert.Equal("yes", Chosen(gate.Decide(Permission("call_mcp_tool", McpInput("datadeveloper", "list_tables")))));
        Assert.Equal("no", Chosen(gate.Decide(Permission("call_mcp_tool", McpInput("other", "list_tables")))));
        Assert.Equal("no", Chosen(gate.Decide(Permission("call_mcp_tool", McpInput("datadeveloper", "drop_table")))));
        Assert.Equal("no", Chosen(gate.Decide(Permission("search_web", new JsonObject { ["query"] = "x" }))));
        Assert.Equal("no", Chosen(gate.Decide(Permission("run_command", McpInput("datadeveloper", "list_tables")))));
        Assert.Equal(4, gate.Rejected.Count);
    }

    [Fact]
    public void Gate_ApprovesNothingWithoutToolsAndCancelsWhenItCanNotReject()
    {
        var gate = new AntigravityToolGate(null, []);

        var answer = gate.Decide(Permission("call_mcp_tool", McpInput("datadeveloper", "list_tables"), withReject: false));

        Assert.Equal("cancelled", answer["outcome"]!["outcome"]!.GetValue<string>());
    }

    [Fact]
    public void Gate_ApprovesReadingTheDescriptionsOfTheAppsToolsAndNoOtherFile()
    {
        var folder = AntigravityFiles.ToolDescriptionsFolder(_home, "datadeveloper");
        var gate = new AntigravityToolGate("datadeveloper", ["list_tables"], folder);
        string? Read(string path) => Chosen(gate.Decide(Permission("read_file", new JsonObject { ["Path"] = path })));

        Assert.Equal("yes", Read(Path.Combine(folder, "list_tables.json")));
        Assert.Equal("no", Read(Path.Combine(folder, "..", "..", "settings.json")));
        Assert.Equal("no", Read(Path.Combine(folder, "deeper", "file.json")));
        Assert.Equal("no", Read(Path.Combine(_root, "secret.txt")));
        Assert.Equal("no", Read("list_tables.json"));
    }

    [Fact]
    public void Gate_NoticesAToolThatRanWithoutAsking()
    {
        var gate = new AntigravityToolGate("datadeveloper", ["list_tables"]);
        gate.Decide(Permission("call_mcp_tool", McpInput("datadeveloper", "list_tables"), "approved"));

        gate.Observe(Completed("approved", "call_mcp_tool"));
        Assert.Null(gate.Escaped);

        gate.Observe(Completed("other", "search_web"));
        Assert.Equal("search_web", gate.Escaped);
    }

    private static JsonObject Completed(string id, string name) =>
        new() { ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = id, ["name"] = name, ["status"] = "completed" };

    // What the CLI reports

    [Fact]
    public void Output_ModelsUsageAndTokens()
    {
        var models = AntigravityOutput.ReadModels("Fetching available models...\ngemini-x-high\tGemini X (High)\ngemini-x-low\tGemini X (Low)\n");
        Assert.Equal(["gemini-x-high", "gemini-x-low"], models.Select(model => model.Id));
        Assert.Equal("Gemini X (High)", models[0].Label);

        var limits = AntigravityOutput.ReadUsage(
            "Gemini Models\tWeekly Limit Remaining\t92%\t2026-12-17T03:41:23Z\nGemini Models\tFive Hour Limit Remaining\t0%\nOther Models\tWeekly Limit Remaining\t10%\n")!;
        Assert.Equal(["seven_day", "five_hour"], limits.Select(limit => limit.WindowType));
        Assert.Equal([8, 100], limits.Select(limit => limit.UsedPercent!.Value));
        Assert.Equal(new DateTime(2026, 12, 17, 3, 41, 23, DateTimeKind.Utc), limits[0].ResetsAtUtc);
        Assert.False(limits[1].IsAllowed);
        Assert.Null(AntigravityOutput.ReadUsage("nothing here"));

        var usage = AntigravityOutput.ReadTokens(JsonNode.Parse(
            """{"usage":{"inputTokens":100,"outputTokens":20,"cachedReadTokens":50,"cachedWriteTokens":0}}"""), "m")!;
        Assert.Equal(150, usage.TotalInputTokens);
        Assert.Equal(20, usage.OutputTokens);
    }

    // The check

    [Fact]
    public async Task Check_ConfirmsAVersionWhoseToolAskedAndDoesNotRepeatIt()
    {
        _agent.OnPrompt = agent => agent.AskPermission("search_web", new JsonObject { ["query"] = "x" });

        var first = await Provider().CheckAvailabilityAsync();
        var second = await Provider().CheckAvailabilityAsync();

        Assert.True(first.IsAvailable, first.Detail);
        Assert.True(second.IsAvailable);
        Assert.Equal(1, _agent.Prompts);
        Assert.Equal("no", _agent.Answers.Single());
    }

    [Fact]
    public async Task Check_AsksForConsentWhenTheModelTriesNoTool()
    {
        var availability = await Provider().CheckAvailabilityAsync();

        Assert.False(availability.IsAvailable);
        Assert.Equal("Antigravity 9.0.0", availability.ToolConsent!.Version);
        Assert.Contains("approves only its own database tools", availability.Detail);

        Provider().AllowTools(availability.ToolConsent);
        Assert.True((await Provider().CheckAvailabilityAsync()).IsAvailable);
        Assert.Equal(1, _agent.Prompts);
    }

    [Fact]
    public async Task Check_RefusesAVersionWhereAToolRanWithoutAsking()
    {
        _agent.OnPrompt = agent => agent.Update(Completed("x", "search_web"));

        var availability = await Provider().CheckAvailabilityAsync();

        Assert.False(availability.IsAvailable);
        Assert.Null(availability.ToolConsent);
        Assert.Contains("without asking", availability.Detail);
    }

    // Sign in

    [Fact]
    public async Task SignIn_UsesTheProtocolAndNeverTheCommandThatWaitsForAPastedCode()
    {
        var response = await Provider().SignInAsync();

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal("oauth-personal", _agent.Request("authenticate")["methodId"]!.GetValue<string>());
        Assert.DoesNotContain("--login", _agent.Arguments);
    }

    [Fact]
    public async Task SignIn_WithoutAStoredSignInAsksForTheCodeAndHandsItToTheCli()
    {
        _agent.SignedOut = true;
        Uri? shown = null;

        var response = await Provider().SignInWithCodeAsync((page, _) =>
        {
            shown = page;
            return Task.FromResult<string?>("  the-code  ");
        });

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal("accounts.example.test", shown!.Host);
        Assert.Equal("the-code", _agent.PastedCode);
        Assert.DoesNotContain("the-code", string.Join(' ', _agent.Arguments));
    }

    [Theory]
    [InlineData(null, "cancelled")]
    [InlineData("wrong", "did not complete")]
    public async Task SignIn_ThatIsGivenUpOrRefusedSaysSo(string? code, string expected)
    {
        _agent.SignedOut = true;
        _agent.RightCode = "the-code";

        var response = await Provider().SignInWithCodeAsync((_, _) => Task.FromResult(code));

        Assert.False(response.Success);
        Assert.Contains(expected, response.ErrorMessage);
    }

    // Messages

    private async Task<AntigravityAiProvider> CheckedProvider(string? model = null)
    {
        _agent.OnPrompt = agent => agent.AskPermission("search_web", []);
        Assert.True((await Provider().CheckAvailabilityAsync()).IsAvailable);
        _agent.OnPrompt = agent => agent.Say("the answer");
        _agent.Requests.Clear();
        return Provider(model);
    }

    [Fact]
    public async Task Send_StartsAConversationWithTheInstructionsAndTheAppsTools()
    {
        var provider = await CheckedProvider("gemini-x-low");

        var response = await provider.SendMessageAsync(new AiChatRequest("hello", "Answer in SQL.", Session: Session(), Tools: Tools()));

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal("the answer", response.Content);
        Assert.Equal(FakeAgent.SessionId, response.SessionId);
        Assert.NotNull(response.Usage);

        var server = _agent.Request("session/new")["mcpServers"]![0]!;
        Assert.Equal("Bearer secret-token", server["headers"]![0]!["value"]!.GetValue<string>());
        Assert.Equal("gemini-x-low", _agent.Request("session/set_model")["modelId"]!.GetValue<string>());
        var prompt = _agent.Request("session/prompt")["prompt"]![0]!["text"]!.GetValue<string>();
        Assert.StartsWith("Answer in SQL.", prompt);
        Assert.Contains("hello", prompt);
        Assert.DoesNotContain("secret-token", string.Join(' ', _agent.Arguments));
        Assert.Contains("--include-default-customizations=false", _agent.Arguments);
        Assert.True(File.Exists(Path.Combine(_root, "work", ".agents", "hooks.json")));
    }

    [Fact]
    public async Task Send_ResumesAConversationAndLeavesTheReplayOutOfTheAnswer()
    {
        var provider = await CheckedProvider();
        _agent.Replay = "an earlier answer";

        var response = await provider.SendMessageAsync(new AiChatRequest("next", "Answer in SQL.",
            Session: Session(started: true, providerId: FakeAgent.SessionId)));

        Assert.Equal("the answer", response.Content);
        Assert.Equal(FakeAgent.SessionId, _agent.Request("session/load")["sessionId"]!.GetValue<string>());
        Assert.Equal("next", _agent.Request("session/prompt")["prompt"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Send_StartsAgainWhenTheConversationIsGone()
    {
        var provider = await CheckedProvider();
        _agent.LostConversations = true;

        var response = await provider.SendMessageAsync(new AiChatRequest("next",
            Session: Session(started: true, providerId: Guid.NewGuid().ToString()), FreshPrompt: "next, with context"));

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Contains("next, with context", _agent.Request("session/prompt")["prompt"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Send_DiscardsTheAnswerWhenAToolRanWithoutAskingAndChecksAgain()
    {
        var provider = await CheckedProvider();
        _agent.OnPrompt = agent =>
        {
            agent.Update(Completed("x", "search_web"));
            agent.Say("leaked");
        };

        var response = await provider.SendMessageAsync(new AiChatRequest("hello"));

        Assert.False(response.Success);
        Assert.Contains("without asking", response.ErrorMessage);
        Assert.DoesNotContain("leaked", response.Content);

        var prompts = _agent.Prompts;
        await Provider().CheckAvailabilityAsync();
        Assert.Equal(prompts + 1, _agent.Prompts);
    }

    [Fact]
    public void Forget_DeletesWhatWasStoredForTheConversation()
    {
        var id = Guid.NewGuid().ToString();
        var data = Path.Combine(AntigravityFiles.GeminiFolder(_home), "antigravity-cli");
        Directory.CreateDirectory(Path.Combine(data, "conversations"));
        Directory.CreateDirectory(Path.Combine(data, "brain", id, "logs"));
        File.WriteAllText(Path.Combine(data, "conversations", id + ".db"), "x");
        File.WriteAllText(Path.Combine(data, "conversations", "keep.db"), "x");

        Provider().ForgetSession(Session(started: true, providerId: id));

        Assert.False(File.Exists(Path.Combine(data, "conversations", id + ".db")));
        Assert.False(Directory.Exists(Path.Combine(data, "brain", id)));
        Assert.True(File.Exists(Path.Combine(data, "conversations", "keep.db")));
    }

    [Fact]
    public void Factory_OffersAndCreatesTheProvider()
    {
        var factory = new AiProviderFactoryService(_agent, antigravityHome: _home);

        Assert.Equal("Antigravity", factory.Find(AiProviderType.Antigravity)!.DisplayName);
        Assert.IsType<AntigravityAiProvider>(factory.Create(new AiProviderSettings { ProviderType = AiProviderType.Antigravity }));
    }

    /// <summary>Plays <c>agy</c>: answers the version command and speaks ACP like the real one does.</summary>
    private sealed class FakeAgent : ICliProcessRunner
    {
        public const string SessionId = "0f8fad5b-d9cb-469f-a165-70867728950e";

        private Process? _current;

        public Action<FakeAgent>? OnPrompt { get; set; }
        public string? Replay { get; set; }
        public bool LostConversations { get; set; }
        public bool SignedOut { get; set; }
        public string? RightCode { get; set; }
        public string? PastedCode { get; private set; }
        public int Prompts { get; private set; }
        public List<(string Method, JsonObject Params)> Requests { get; } = [];
        public List<string> Answers { get; } = [];
        public IReadOnlyList<string> Arguments { get; private set; } = [];

        public JsonObject Request(string method) => Requests.Last(request => request.Method == method).Params;

        public Task<CliProcessResult> RunAsync(CliProcessRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CliProcessResult(true, 0, "9.0.0\n", string.Empty, false));

        public ICliInteractiveProcess StartInteractive(CliProcessRequest request)
        {
            Arguments = request.Arguments;
            if (!request.Arguments.Contains("--login"))
                return _current = new Process(this);

            var login = new Process(this) { IsLogin = true };
            login.Print("Open this link in a browser to log in with Google:");
            login.Print("  https://accounts.example.test/auth?state=1");
            login.Print("Then paste the authorization code and press Enter:");
            return login;
        }

        public void AskPermission(string name, JsonObject input) => _current!.Send(new JsonObject
        {
            ["id"] = "permission",
            ["method"] = "session/request_permission",
            ["params"] = Permission(name, input)
        });

        public void Update(JsonObject update) => _current!.Send(new JsonObject
        {
            ["method"] = "session/update",
            ["params"] = new JsonObject { ["update"] = update.DeepClone() }
        });

        public void Say(string text) => Update(new JsonObject
        {
            ["sessionUpdate"] = "agent_message_chunk",
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = text }
        });

        private void Receive(JsonObject message)
        {
            if (message["method"]?.GetValue<string>() is not { } method)
            {
                Answers.Add(message["result"]!["outcome"]!["optionId"]!.GetValue<string>());
                return;
            }

            var parameters = (JsonObject)message["params"]!.DeepClone();
            Requests.Add((method, parameters));
            var result = new JsonObject();
            switch (method)
            {
                case "session/new":
                    result["sessionId"] = SessionId;
                    break;
                case "session/load" when LostConversations:
                    _current!.Send(new JsonObject
                    {
                        ["id"] = message["id"]!.DeepClone(),
                        ["error"] = new JsonObject { ["code"] = -32002, ["message"] = "Session not found" }
                    });
                    return;
                case "authenticate" when SignedOut:
                    _current!.Send(new JsonObject
                    {
                        ["id"] = message["id"]!.DeepClone(),
                        ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "Authentication required" }
                    });
                    return;
                case "session/load" when Replay is not null:
                    Say(Replay);
                    break;
                case "session/prompt":
                    Prompts++;
                    OnPrompt?.Invoke(this);
                    result["stopReason"] = "end_turn";
                    result["usage"] = new JsonObject { ["inputTokens"] = 10, ["outputTokens"] = 2 };
                    break;
            }

            _current!.Send(new JsonObject { ["id"] = message["id"]!.DeepClone(), ["result"] = result });
        }

        private sealed class Process(FakeAgent agent) : ICliInteractiveProcess
        {
            private readonly Channel<string> _output = Channel.CreateUnbounded<string>();

            public bool IsLogin { get; init; }
            public string StandardError => string.Empty;

            public void Print(string line) => _output.Writer.TryWrite(line);

            public void Send(JsonObject message) => _output.Writer.TryWrite(message.ToJsonString());

            public Task WriteLineAsync(string line, CancellationToken cancellationToken = default)
            {
                if (IsLogin)
                {
                    agent.PastedCode = line;
                    agent.SignedOut = agent.RightCode is not null && line != agent.RightCode;
                    _output.Writer.TryComplete();
                }
                else
                {
                    agent.Receive((JsonObject)JsonNode.Parse(line)!);
                }

                return Task.CompletedTask;
            }

            public async Task<string?> ReadLineAsync(CancellationToken cancellationToken = default)
            {
                while (await _output.Reader.WaitToReadAsync(cancellationToken))
                {
                    if (_output.Reader.TryRead(out var line))
                        return line;
                }

                return null;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
