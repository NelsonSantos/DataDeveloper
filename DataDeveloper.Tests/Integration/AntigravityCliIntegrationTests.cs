using DataDeveloper.Data.Ai;
using DataDeveloper.Data.Ai.Antigravity;
using DataDeveloper.Data.Ai.Mcp;
using Xunit;

namespace DataDeveloper.Tests.Integration;

/// <summary>
/// Runs the installed, signed-in Antigravity CLI. Opt-in with <c>RUN_ANTIGRAVITY_CLI_TESTS=1</c>: it sends a few short
/// real messages, which count against the account's usage.
/// </summary>
public class AntigravityCliIntegrationTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("agy-home").FullName;

    public void Dispose() => Directory.Delete(_home, recursive: true);

    private static bool ShouldRun() => Environment.GetEnvironmentVariable("RUN_ANTIGRAVITY_CLI_TESTS") == "1";

    private AntigravityAiProvider Provider() =>
        new(new CliProcessRunner(), new AiProviderSettings { ProviderType = AiProviderType.Antigravity }, _home);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReadsModelsAndUsageWithoutSendingAMessage()
    {
        if (!ShouldRun())
            return;

        Assert.NotEmpty((await Provider().ListModelsAsync())!);
        Assert.NotEmpty((await Provider().ReadRateLimitsAsync())!);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SignIn_SucceedsOnASignedInMachineWithoutAskingForACode()
    {
        if (!ShouldRun())
            return;

        var response = await Provider().SignInAsync().WaitAsync(TimeSpan.FromMinutes(1));

        Assert.True(response.Success, response.ErrorMessage);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Conversation_IsCheckedUsesTheAppToolsAndIsResumed()
    {
        if (!ShouldRun())
            return;

        var availability = await Provider().CheckAvailabilityAsync().WaitAsync(TimeSpan.FromMinutes(3));
        Assert.True(availability.IsAvailable, availability.Detail);

        var listed = 0;
        using var server = new AiToolServer();
        using var endpoint = server.Open(
        [
            new McpTool(AiToolNames.ListTables, "Lists the tables of the database.", [], (_, _) =>
            {
                listed++;
                return Task.FromResult(new McpToolResult("orders_x91, customers_q44"));
            })
        ]);
        var session = new AiSession(Guid.NewGuid(), false, Path.Combine(_home, "work"));

        var created = await Provider().SendMessageAsync(new AiChatRequest(
                "List the database tables with the list_tables tool and answer only with their names.",
                "You are a database assistant.", Session: session, Tools: endpoint.Access))
            .WaitAsync(TimeSpan.FromMinutes(3));
        Assert.True(created.Success, created.ErrorMessage);
        Assert.Contains("orders_x91", created.Content);
        Assert.True(listed > 0);

        var resumed = await Provider().SendMessageAsync(new AiChatRequest(
                "Without using tools, which table names did you see?",
                Session: session with { Started = true, ProviderSessionId = created.SessionId }))
            .WaitAsync(TimeSpan.FromMinutes(3));
        Assert.True(resumed.Success, resumed.ErrorMessage);
        Assert.Contains("customers_q44", resumed.Content);

        Provider().ForgetSession(session with { Started = true, ProviderSessionId = created.SessionId });
    }
}
