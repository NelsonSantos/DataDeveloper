using System.Text.Json.Nodes;
using DataDeveloper.Data.Ai.Mcp;
using Xunit;

namespace DataDeveloper.Tests.Ai.Mcp;

public class McpMessageHandlerTests
{
    private int _calls;

    private McpMessageHandler Handler(Func<JsonObject, CancellationToken, Task<McpToolResult>>? invoke = null, TimeSpan? timeout = null) =>
        new("datadeveloper",
            [
                new McpTool(
                    "echo",
                    "Echoes.",
                    [
                        new McpToolArgument("text", McpArgumentType.Text, "Text.", Required: true, MaxLength: 10),
                        new McpToolArgument("times", McpArgumentType.Integer, "Times.")
                    ],
                    (arguments, token) =>
                    {
                        _calls++;
                        return invoke?.Invoke(arguments, token) ?? Task.FromResult(new McpToolResult(arguments["text"]!.GetValue<string>()));
                    })
            ],
            timeout);

    private static string Request(string method, string? parameters = null) =>
        $$"""{"jsonrpc":"2.0","id":7,"method":"{{method}}"{{(parameters is null ? "" : ",\"params\":" + parameters)}}}""";

    private static JsonObject Parse(McpReply reply) => JsonNode.Parse(reply.Body!)!.AsObject();

    private static (string Text, bool IsError) ToolAnswer(McpReply reply)
    {
        var result = Parse(reply)["result"]!;
        return (result["content"]![0]!["text"]!.GetValue<string>(), result["isError"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("2025-06-18", "2025-06-18")]
    [InlineData("2024-11-05", "2024-11-05")]
    [InlineData("1999-01-01", McpMessageHandler.LatestProtocolVersion)]
    public async Task Initialize_AgreesOnAProtocolVersionAndOffersOnlyTools(string requested, string answered)
    {
        var reply = await Handler().HandleAsync(Request("initialize", $$"""{"protocolVersion":"{{requested}}"}"""));

        var response = Parse(reply);
        Assert.Equal(7, response["id"]!.GetValue<int>());
        Assert.Equal(answered, response["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.Equal(["tools"], response["result"]!["capabilities"]!.AsObject().Select(p => p.Key));
        Assert.Equal("datadeveloper", response["result"]!["serverInfo"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task ToolsList_MarksEveryToolReadOnlyAndClosesItsArguments()
    {
        var tool = Parse(await Handler().HandleAsync(Request("tools/list")))["result"]!["tools"]![0]!;

        Assert.Equal("echo", tool["name"]!.GetValue<string>());
        Assert.True(tool["annotations"]!["readOnlyHint"]!.GetValue<bool>());
        Assert.False(tool["annotations"]!["destructiveHint"]!.GetValue<bool>());
        Assert.False(tool["inputSchema"]!["additionalProperties"]!.GetValue<bool>());
        Assert.Equal("integer", tool["inputSchema"]!["properties"]!["times"]!["type"]!.GetValue<string>());
        Assert.Equal("text", tool["inputSchema"]!["required"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task ToolsCall_ReturnsTheToolText()
    {
        var reply = await Handler().HandleAsync(Request("tools/call", """{"name":"echo","arguments":{"text":"hi"}}"""));

        Assert.Equal(("hi", false), ToolAnswer(reply));
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"text":5}""")]
    [InlineData("""{"text":null}""")]
    [InlineData("""{"text":"far too long for it"}""")]
    [InlineData("""{"text":"a","times":"2"}""")]
    [InlineData("""{"text":"a","times":1.5}""")]
    [InlineData("""{"text":"a","sql":"drop"}""")]
    public async Task ToolsCall_BadArgumentsNeverReachTheTool(string arguments)
    {
        var reply = await Handler().HandleAsync(Request("tools/call", $$"""{"name":"echo","arguments":{{arguments}}}"""));

        Assert.True(ToolAnswer(reply).IsError);
        Assert.Equal(0, _calls);
    }

    [Theory]
    [InlineData("tools/call", """{"name":"run_sql","arguments":{}}""", -32602)]
    [InlineData("tools/call", """{"name":"ECHO"}""", -32602)]
    [InlineData("tools/call", """{"name":"echo","arguments":"text"}""", -32602)]
    [InlineData("resources/list", null, -32601)]
    [InlineData("server/discover", null, -32601)]
    public async Task UnknownRequests_AreProtocolErrors(string method, string? parameters, int code)
    {
        var reply = await Handler().HandleAsync(Request(method, parameters));

        Assert.Equal(code, Parse(reply)["error"]!["code"]!.GetValue<int>());
        Assert.Equal(0, _calls);
    }

    [Theory]
    [InlineData("not json", -32700)]
    [InlineData("[{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}]", -32600)]
    [InlineData("\"ping\"", -32600)]
    [InlineData("{\"id\":1}", -32600)]
    [InlineData("{\"id\":1,\"id\":2,\"method\":\"ping\"}", -32700)]
    public async Task MalformedMessages_AreRefused(string body, int code)
    {
        var reply = await Handler().HandleAsync(body);

        Assert.Equal(400, reply.StatusCode);
        Assert.Equal(code, Parse(reply)["error"]!["code"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","method":"notifications/initialized"}""")]
    [InlineData("""{"jsonrpc":"2.0","id":3,"result":{}}""")]
    public async Task NotificationsAndResponses_AreOnlyAcknowledged(string body)
    {
        var reply = await Handler().HandleAsync(body);

        Assert.Equal(202, reply.StatusCode);
        Assert.Null(reply.Body);
    }

    [Fact]
    public async Task ToolFailure_DoesNotRepeatTheDriverMessage()
    {
        var handler = Handler((_, _) => throw new InvalidOperationException("Login failed for user 'secret' on prod-server"));

        var answer = ToolAnswer(await handler.HandleAsync(Request("tools/call", """{"name":"echo","arguments":{"text":"a"}}""")));

        Assert.True(answer.IsError);
        Assert.DoesNotContain("secret", answer.Text);
        Assert.DoesNotContain("prod-server", answer.Text);
    }

    [Fact]
    public async Task SlowTool_IsGivenUpEvenWhenItIgnoresCancellation()
    {
        var never = new TaskCompletionSource<McpToolResult>();
        var handler = Handler((_, _) => never.Task, TimeSpan.FromMilliseconds(50));

        var answer = ToolAnswer(await handler.HandleAsync(Request("tools/call", """{"name":"echo","arguments":{"text":"a"}}""")));

        Assert.True(answer.IsError);
        Assert.Contains("too long", answer.Text);
    }
}
