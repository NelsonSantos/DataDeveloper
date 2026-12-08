using System.Text.Json.Nodes;
using System.Threading.Channels;
using DataDeveloper.Data.Ai;
using Xunit;

namespace DataDeveloper.Tests.Ai;

public class ClaudeCodeModelListTests : IDisposable
{
    private const string Models = """
        {"models":[
          {"value":"default","displayName":"Default (recommended)","description":"Sonnet · Efficient"},
          {"value":"sonnet","displayName":"Sonnet","description":"Sonnet · Efficient"},
          {"value":"claude-fable-5-2[1m]","displayName":"Fable","description":"Most capable"},
          {"value":"opus","displayName":"Opus"},
          {"value":"OPUS","displayName":"Opus again"},
          {"value":"haiku"},
          {"displayName":"No value"}
        ],"account":{"subscriptionType":"Pro"}}
        """;

    private readonly string _folder = Directory.CreateTempSubdirectory("ai-claude-models").FullName;
    private readonly string _executable;

    public ClaudeCodeModelListTests()
    {
        _executable = Path.Combine(_folder, "claude");
        File.WriteAllText(_executable, string.Empty);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private ClaudeCodeAiProvider CreateProvider(ICliProcessRunner runner) =>
        new(runner, new AiProviderSettings { ExecutablePath = _executable });

    [Fact]
    public void ReadModels_LeavesOutTheCliDefaultAndRepeatedOrNamelessEntries()
    {
        var models = ClaudeCodeAiProvider.ReadModels(JsonNode.Parse(Models)!.AsObject());

        Assert.Equal(
            [
                new AiModelOption("sonnet", "Sonnet", true, "Sonnet · Efficient"),
                new AiModelOption("claude-fable-5-2[1m]", "Fable", false, "Most capable"),
                new AiModelOption("opus", "Opus", true),
                new AiModelOption("haiku", "haiku", true)
            ],
            models);
    }

    [Fact]
    public void ReadModels_WithoutModelsIsNull()
    {
        Assert.Null(ClaudeCodeAiProvider.ReadModels(new JsonObject()));
        Assert.Null(ClaudeCodeAiProvider.ReadModels(JsonNode.Parse("""{"models":[{"value":"default"}]}""")!.AsObject()));
    }

    [Fact]
    public async Task ListModels_AsksTheCliToInitializeWithTheChatRestrictionsAndNoMessage()
    {
        var runner = new InitializeRunner(request => ControlResponse(request, "success", Models));

        var models = await CreateProvider(runner).ListModelsAsync();

        Assert.NotNull(models);
        Assert.Equal(["sonnet", "claude-fable-5-2[1m]", "opus", "haiku"], models.Select(model => model.Id));
        var started = runner.Process!;
        Assert.Equal(ClaudeCodeAiProvider.ListModelsArguments, started.Request.Arguments);
        Assert.Contains("--strict-mcp-config", started.Request.Arguments);
        Assert.Contains("--no-session-persistence", started.Request.Arguments);
        var written = Assert.Single(started.Written);
        Assert.Equal("initialize", JsonNode.Parse(written)!["request"]!["subtype"]!.GetValue<string>());
    }

    [Fact]
    public async Task ListModels_SkipsOtherOutputUntilItsAnswer()
    {
        var runner = new InitializeRunner(request =>
        [
            "not json",
            """{"type":"system","subtype":"init"}""",
            """{"type":"control_response","response":{"request_id":"other","subtype":"success","response":{"models":[{"value":"wrong"}]}}}""",
            .. ControlResponse(request, "success", Models)
        ]);

        var models = await CreateProvider(runner).ListModelsAsync();

        Assert.Equal("sonnet", models![0].Id);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("closed")]
    public async Task ListModels_AFailedAnswerLeavesTheFallback(string failure)
    {
        var runner = new InitializeRunner(request => failure == "error"
            ? ControlResponse(request, "error", "{}")
            : []);

        Assert.Null(await CreateProvider(runner).ListModelsAsync());
    }

    [Fact]
    public async Task ListModels_ACliThatCantStartLeavesTheFallback()
    {
        var runner = new InitializeRunner(_ => throw new CliProcessStartException("no such file"));

        Assert.Null(await CreateProvider(runner).ListModelsAsync());
    }

    [Fact]
    public void Capabilities_SayTheModelsAreListedAndKeepTheAliasesAsFallback()
    {
        Assert.True(ClaudeCodeAiProvider.ProviderCapabilities.ListsModels);
        Assert.Equal(["opus", "sonnet", "haiku"], ClaudeCodeAiProvider.ProviderCapabilities.Models.Select(model => model.Id));
    }

    private static IReadOnlyList<string> ControlResponse(JsonObject request, string subtype, string response) =>
    [
        $$$"""{"type":"control_response","response":{"request_id":"{{{request["request_id"]}}}","subtype":"{{{subtype}}}","response":{{{response}}}}}"""
    ];

    private sealed class InitializeRunner(Func<JsonObject, IReadOnlyList<string>> answer) : ICliProcessRunner
    {
        public ScriptedProcess? Process { get; private set; }

        public Task<CliProcessResult> RunAsync(CliProcessRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public ICliInteractiveProcess StartInteractive(CliProcessRequest request) =>
            Process = new ScriptedProcess(request, answer);
    }

    /// <summary>Answers each line with the script's lines, then closes its output.</summary>
    private sealed class ScriptedProcess(CliProcessRequest request, Func<JsonObject, IReadOnlyList<string>> answer) : ICliInteractiveProcess
    {
        private readonly Channel<string?> _output = Channel.CreateUnbounded<string?>();

        public CliProcessRequest Request { get; } = request;
        public List<string> Written { get; } = [];
        public string StandardError => string.Empty;

        public Task WriteLineAsync(string line, CancellationToken cancellationToken = default)
        {
            Written.Add(line);
            foreach (var output in answer(JsonNode.Parse(line)!.AsObject()))
                _output.Writer.TryWrite(output);
            _output.Writer.TryWrite(null);
            return Task.CompletedTask;
        }

        public async Task<string?> ReadLineAsync(CancellationToken cancellationToken = default) =>
            await _output.Reader.ReadAsync(cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
