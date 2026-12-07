using System.Text.Json.Nodes;
using DataDeveloper.Data.Ai;
using Xunit;

namespace DataDeveloper.Tests.Ai;

public class ClaudeCodeAiProviderToolTests : IDisposable
{
    private const string Init = ClaudeCodeAiProviderTests.Init;
    private const string Answer = """{"type":"result","is_error":false,"result":"ok"}""";
    private const string WithAppTools =
        """{"type":"system","subtype":"init","tools":["mcp__datadeveloper__list_tables","mcp__datadeveloper__describe_table"],"mcp_servers":[{"name":"datadeveloper","status":"connected"}]}""";

    private static readonly string[] ToolNames = ["mcp__datadeveloper__list_tables", "mcp__datadeveloper__describe_table"];

    private readonly string _folder = Directory.CreateTempSubdirectory("ai-claude-tools").FullName;
    private readonly string _executable;

    public ClaudeCodeAiProviderToolTests()
    {
        _executable = Path.Combine(_folder, "claude");
        File.WriteAllText(_executable, string.Empty);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private ClaudeCodeAiProvider CreateProvider(ICliProcessRunner runner) =>
        new(runner, new AiProviderSettings { ExecutablePath = _executable });

    private static AiToolAccess Tools() =>
        new("datadeveloper", new Uri("http://127.0.0.1:4100/mcp/abc"), "secret-token", ["list_tables", "describe_table"]);

    private static string ValueAfter(IReadOnlyList<string> arguments, string option) => arguments[arguments.ToList().IndexOf(option) + 1];

    [Fact]
    public async Task WithTools_TheCliGetsAPrivateConfigFileAndOnlyTheAppsTools()
    {
        var runner = new ConfigReadingRunner(WithAppTools + "\n" + Answer);

        var response = await CreateProvider(runner).SendMessageAsync(new AiChatRequest("hi", Tools: Tools()));

        Assert.True(response.Success, response.ErrorMessage);
        var arguments = runner.Request!.Arguments;
        Assert.Equal(string.Empty, ValueAfter(arguments, "--tools"));
        Assert.Contains("--strict-mcp-config", arguments);
        Assert.Contains("--disable-slash-commands", arguments);
        Assert.Equal(string.Join(",", ToolNames), ValueAfter(arguments, "--allowedTools"));
        // Both options take several values: the next argument must start another option.
        Assert.StartsWith("--", arguments[arguments.ToList().IndexOf("--allowedTools") + 2]);
        Assert.StartsWith("--", arguments[arguments.ToList().IndexOf("--mcp-config") + 2]);

        // The token is never on the command line, only in the file, which is gone once the call ends.
        Assert.DoesNotContain(arguments, argument => argument.Contains("secret-token"));
        var configFile = ValueAfter(arguments, "--mcp-config");
        Assert.False(File.Exists(configFile));

        var server = JsonNode.Parse(runner.ConfigContent!)!["mcpServers"]!["datadeveloper"]!;
        Assert.Equal("http", server["type"]!.GetValue<string>());
        Assert.Equal("http://127.0.0.1:4100/mcp/abc", server["url"]!.GetValue<string>());
        Assert.Equal("Bearer secret-token", server["headers"]!["Authorization"]!.GetValue<string>());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, runner.ConfigMode);
    }

    [Fact]
    public async Task WithoutTools_NoConfigFileAndNoAllowedTools()
    {
        var runner = new ConfigReadingRunner(Init + "\n" + Answer);

        await CreateProvider(runner).SendMessageAsync(new AiChatRequest("hi"));

        Assert.DoesNotContain("--mcp-config", runner.Request!.Arguments);
        Assert.DoesNotContain("--allowedTools", runner.Request.Arguments);
    }

    [Fact]
    public async Task ConfigFile_IsRemovedEvenWhenTheCallFails()
    {
        var runner = new ConfigReadingRunner(string.Empty, exitCode: 1);

        var response = await CreateProvider(runner).SendMessageAsync(new AiChatRequest("hi", Tools: Tools()));

        Assert.False(response.Success);
        Assert.False(File.Exists(ValueAfter(runner.Request!.Arguments, "--mcp-config")));
    }

    public static TheoryData<string, bool, bool> OfferedTools => new()
    {
        // Without app tools nothing may be offered.
        { Init, false, true },
        { """{"type":"system","subtype":"init","tools":["Bash"],"mcp_servers":[]}""", false, false },
        { """{"type":"system","subtype":"init","tools":[],"mcp_servers":[{"name":"github","status":"connected"}]}""", false, false },
        { """{"type":"system","subtype":"init","tools":["mcp__github__create_issue"],"mcp_servers":[]}""", false, false },
        { WithAppTools, false, false },
        // With app tools, only those.
        { WithAppTools, true, true },
        { """{"type":"system","subtype":"init","tools":["mcp__datadeveloper__describe_table"],"mcp_servers":[{"name":"datadeveloper","status":"connected"}]}""", true, true },
        { """{"type":"system","subtype":"init","tools":[],"mcp_servers":[{"name":"datadeveloper","status":"failed"}]}""", true, true },
        { """{"type":"system","subtype":"init","tools":["mcp__datadeveloper__list_tables","Read"],"mcp_servers":[]}""", true, false },
        { """{"type":"system","subtype":"init","tools":["mcp__datadeveloper__run_sql"],"mcp_servers":[]}""", true, false },
        { """{"type":"system","subtype":"init","tools":[],"mcp_servers":[{"name":"datadeveloper"},{"name":"filesystem"}]}""", true, false }
    };

    [Theory]
    [MemberData(nameof(OfferedTools))]
    public async Task OfferedTools_AnythingTheAppDidNotAllowRefusesTheAnswer(string init, bool withTools, bool expected)
    {
        var response = await CreateProvider(new ConfigReadingRunner(init + "\n" + Answer))
            .SendMessageAsync(new AiChatRequest("hi", Tools: withTools ? Tools() : null));

        Assert.Equal(expected, response.Success);
        if (!expected)
            Assert.Contains("refused", response.ErrorMessage);
    }

    [Theory]
    [InlineData(Answer)]
    [InlineData("""{"type":"system","subtype":"init","mcp_servers":[]}""" + "\n" + Answer)]
    public async Task OfferedTools_AnAnswerWhoseToolsCannotBeCheckedIsRefused(string output)
    {
        var response = await CreateProvider(new ConfigReadingRunner(output)).SendMessageAsync(new AiChatRequest("hi"));

        Assert.False(response.Success);
        Assert.Contains("refused", response.ErrorMessage);
    }

    [Fact]
    public async Task OfferedTools_TheCliIsStoppedBeforeTheModelAnswers()
    {
        var runner = new WatchingRunner(
            """{"type":"system","subtype":"init","tools":["Bash"],"mcp_servers":[]}""",
            """{"type":"assistant","message":{"content":[{"type":"text","text":"ran it"}]}}""",
            Answer);

        var response = await CreateProvider(runner).SendMessageAsync(new AiChatRequest("hi"));

        Assert.False(response.Success);
        Assert.Contains("Bash", response.ErrorMessage);
        Assert.Equal(1, runner.LinesShown);
    }

    [Fact]
    public async Task OfferedTools_TheWatcherLetsAnAcceptableRunGoOn()
    {
        var runner = new WatchingRunner(WithAppTools, Answer);

        var response = await CreateProvider(runner).SendMessageAsync(new AiChatRequest("hi", Tools: Tools()));

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Equal(2, runner.LinesShown);
    }

    [Fact]
    public async Task ErrorsAreStillReportedWithTheCliMessage()
    {
        var output = Init + "\n" + """{"type":"result","is_error":true,"result":"You've hit your limit"}""";

        var response = await CreateProvider(new ConfigReadingRunner(output)).SendMessageAsync(new AiChatRequest("hi"));

        Assert.Equal("You've hit your limit", response.ErrorMessage);
    }

    /// <summary>Reads the configuration file while the "CLI" runs, as the real one would.</summary>
    private sealed class ConfigReadingRunner(string output, int exitCode = 0) : ICliProcessRunner
    {
        public CliProcessRequest? Request { get; private set; }
        public string? ConfigContent { get; private set; }
        public UnixFileMode? ConfigMode { get; private set; }

        public Task<CliProcessResult> RunAsync(CliProcessRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            var index = request.Arguments.ToList().IndexOf("--mcp-config");
            if (index >= 0)
            {
                var file = request.Arguments[index + 1];
                ConfigContent = File.ReadAllText(file);
                if (!OperatingSystem.IsWindows())
                    ConfigMode = File.GetUnixFileMode(file);
            }

            return Task.FromResult(new CliProcessResult(true, exitCode, output, string.Empty, false));
        }
    }

    /// <summary>Shows each output line to the watcher and stops like the real runner when it says so.</summary>
    private sealed class WatchingRunner(params string[] lines) : ICliProcessRunner
    {
        public int LinesShown { get; private set; }

        public Task<CliProcessResult> RunAsync(CliProcessRequest request, CancellationToken cancellationToken = default)
        {
            var written = new List<string>();
            foreach (var line in lines)
            {
                written.Add(line);
                LinesShown++;
                if (request.ContinueAfterLine?.Invoke(line) == false)
                    return Task.FromResult(new CliProcessResult(true, -1, string.Join("\n", written), string.Empty, false, Stopped: true));
            }

            return Task.FromResult(new CliProcessResult(true, 0, string.Join("\n", written), string.Empty, false));
        }
    }
}
