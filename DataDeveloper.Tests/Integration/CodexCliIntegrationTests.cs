using DataDeveloper.Data.Ai;
using DataDeveloper.Data.Ai.Codex;
using Xunit;

namespace DataDeveloper.Tests.Integration;

/// <summary>
/// Runs the installed Codex CLI. Opt-in with <c>RUN_CODEX_CLI_TESTS=1</c>: it needs <c>codex</c> on the PATH, but no
/// sign-in, since the check talks to a stand-in model server on the loopback.
/// </summary>
public class CodexCliIntegrationTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("codex-home").FullName;

    public void Dispose() => Directory.Delete(_home, recursive: true);

    private static bool ShouldRun() => Environment.GetEnvironmentVariable("RUN_CODEX_CLI_TESTS") == "1";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Check_ConfirmsTheRestrictionsOfTheInstalledVersion()
    {
        if (!ShouldRun())
            return;

        var provider = new CodexAiProvider(new CliProcessRunner(), new AiProviderSettings { ProviderType = AiProviderType.Codex }, _home);

        var availability = await provider.CheckAvailabilityAsync().WaitAsync(TimeSpan.FromMinutes(2));

        Assert.True(availability.IsAvailable, availability.Detail);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Send_WithoutSigningIn_AsksToSignIn()
    {
        if (!ShouldRun())
            return;

        var provider = new CodexAiProvider(new CliProcessRunner(), new AiProviderSettings { ProviderType = AiProviderType.Codex }, _home);

        var response = await provider.SendMessageAsync(new AiChatRequest("hello")).WaitAsync(TimeSpan.FromMinutes(2));

        Assert.False(response.Success);
        Assert.Contains("not signed in", response.ErrorMessage);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Conversation_IsCreatedResumedAndDeleted()
    {
        if (!ShouldRun())
            return;

        await using var model = new CodexCheckModelServer();
        var provider = new CodexAiProvider(new CliProcessRunner(), new AiProviderSettings { ProviderType = AiProviderType.Codex }, _home)
        {
            ModelServerOverride = model.BaseUrl
        };
        var folder = Path.Combine(_home, "work");
        var session = new AiSession(Guid.NewGuid(), false, folder);

        var created = await provider.SendMessageAsync(new AiChatRequest("first", "You answer briefly.", Session: session))
            .WaitAsync(TimeSpan.FromMinutes(2));
        Assert.True(created.Success, created.ErrorMessage);
        Assert.Equal("OK", created.Content);
        Assert.NotNull(created.SessionId);
        Assert.NotNull(created.Usage);

        var resumed = await provider.SendMessageAsync(new AiChatRequest("second", "You answer briefly.", Session: session with { Started = true, ProviderSessionId = created.SessionId }))
            .WaitAsync(TimeSpan.FromMinutes(2));
        Assert.True(resumed.Success, resumed.ErrorMessage);
        Assert.Equal(created.SessionId, resumed.SessionId);

        await provider.ForgetSessionAsync(session with { Started = true, ProviderSessionId = created.SessionId });

        // The deleted thread can't be resumed, so a new one is started.
        var again = await provider.SendMessageAsync(new AiChatRequest("third", "You answer briefly.", Session: session with { Started = true, ProviderSessionId = created.SessionId }))
            .WaitAsync(TimeSpan.FromMinutes(2));
        Assert.True(again.Success, again.ErrorMessage);
        Assert.NotEqual(created.SessionId, again.SessionId);
    }
}
