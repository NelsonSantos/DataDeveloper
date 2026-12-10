using DataDeveloper.Data.Ai;
using Xunit;

namespace DataDeveloper.Tests.Ai;

public class AiProviderContractTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("ai-contract").FullName;
    private readonly string _executable;

    public AiProviderContractTests()
    {
        _executable = Path.Combine(_folder, "agent");
        File.WriteAllText(_executable, string.Empty);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private FakeProvider CreateProvider(AiSessionSupport sessions = AiSessionSupport.ProviderAssignedId, bool appTools = false) =>
        new(new VersionRunner(), new AiProviderSettings { ExecutablePath = _executable },
            new AiProviderCapabilities { CommandName = "agent", Sessions = sessions, SupportsAppTools = appTools });

    private AiSession Session(bool started, string? providerSessionId = null) =>
        new(Guid.NewGuid(), started, Path.Combine(_folder, "session"), providerSessionId);

    private static AiToolAccess Tools() => new("datadeveloper", new Uri("http://127.0.0.1:5000/mcp/"), "very-secret", ["list_tables"]);

    [Fact]
    public void Capabilities_OfClaudeAreKnownWithoutCreatingAProvider()
    {
        var factory = new AiProviderFactoryService(new VersionRunner());

        var info = factory.SupportedProviders[0];
        var capabilities = info.Capabilities;

        Assert.Equal(AiProviderType.ClaudeCode, info.ProviderType);
        Assert.Same(capabilities, factory.Create(new AiProviderSettings()).Capabilities);
        Assert.Equal("claude", capabilities.CommandName);
        Assert.Equal("sonnet", capabilities.DefaultModel);
        Assert.Equal(["opus", "sonnet", "haiku"], capabilities.Models.Select(model => model.Id));
        Assert.Equal(AiSessionSupport.AppAssignedId, capabilities.Sessions);
        Assert.True(capabilities.SupportsSignIn);
        Assert.True(capabilities.ReportsUsage);
        Assert.True(capabilities.ReportsRateLimits);
        Assert.Equal("https://claude.ai/settings/usage", capabilities.UsagePage!.AbsoluteUri);
        Assert.True(capabilities.SupportsAppTools);
    }

    [Fact]
    public void Capabilities_OfCodexAreKnownWithoutCreatingAProvider()
    {
        var factory = new AiProviderFactoryService(new VersionRunner(), codexHome: _folder);

        var capabilities = factory.Find(AiProviderType.Codex)!.Capabilities;

        Assert.Same(capabilities, factory.Create(new AiProviderSettings { ProviderType = AiProviderType.Codex }).Capabilities);
        Assert.Equal("codex", capabilities.CommandName);
        Assert.Null(capabilities.DefaultModel);
        Assert.Empty(capabilities.Models);
        Assert.Equal(AiSessionSupport.ProviderAssignedId, capabilities.Sessions);
        Assert.True(capabilities.SupportsSignIn);
        Assert.True(capabilities.ReportsUsage);
        Assert.True(capabilities.ReportsRateLimits);
        Assert.Equal("ChatGPT", capabilities.UsagePageName);
        Assert.True(capabilities.SupportsAppTools);
    }

    [Fact]
    public async Task Lockdown_UnconfirmedProviderIsUnavailableAndNothingIsSent()
    {
        var provider = CreateProvider();
        provider.Lockdown = () => AiLockdownStatus.Unconfirmed("a shell tool is offered");

        var availability = await provider.CheckAvailabilityAsync();
        var response = await provider.SendMessageAsync(new AiChatRequest("hi", Session: Session(started: false)));

        Assert.False(availability.IsAvailable);
        Assert.Equal("1.0.0", availability.Version);
        Assert.Contains("a shell tool is offered", availability.Detail);
        Assert.False(response.Success);
        Assert.Contains("a shell tool is offered", response.ErrorMessage);
        Assert.Empty(provider.Exchanges);
    }

    [Fact]
    public async Task Lockdown_FindingsTheUserMayAllowComeWithTheConsentAndStillSendNothing()
    {
        var provider = CreateProvider();
        var consent = new AiToolConsent("key", "Fake 2.0", ["new_tool: does something.", "view_image: reads images."]);
        provider.Lockdown = () => AiLockdownStatus.NeedsConsent(consent);

        var availability = await provider.CheckAvailabilityAsync();
        var response = await provider.SendMessageAsync(new AiChatRequest("hi"));

        Assert.False(availability.IsAvailable);
        Assert.Same(consent, availability.ToolConsent);
        Assert.False(response.Success);
        Assert.Same(consent, response.ToolConsent);
        Assert.Contains("- new_tool: does something.\n- view_image: reads images.", response.ErrorMessage);
        Assert.Contains("allow this version", response.ErrorMessage);
        Assert.DoesNotContain("Fake is not being used", response.ErrorMessage);
        Assert.Empty(provider.Exchanges);
    }

    [Fact]
    public async Task Lockdown_AnUnconfirmedProviderOffersNoConsent()
    {
        var provider = CreateProvider();
        provider.Lockdown = () => AiLockdownStatus.Unconfirmed("no folder");

        Assert.Null((await provider.CheckAvailabilityAsync()).ToolConsent);
        Assert.Null((await provider.SendMessageAsync(new AiChatRequest("hi"))).ToolConsent);
    }

    [Fact]
    public async Task Lockdown_AFailureWhileVerifyingAlsoBlocksTheProvider()
    {
        var provider = CreateProvider();
        provider.Lockdown = () => throw new InvalidOperationException("probe crashed");

        var availability = await provider.CheckAvailabilityAsync();
        var response = await provider.SendMessageAsync(new AiChatRequest("hi"));

        Assert.False(availability.IsAvailable);
        Assert.Contains("probe crashed", response.ErrorMessage);
        Assert.Empty(provider.Exchanges);
    }

    [Fact]
    public async Task AppTools_AreRefusedByAProviderThatCannotUseThem()
    {
        var provider = CreateProvider();

        var response = await provider.SendMessageAsync(new AiChatRequest("hi", Tools: Tools()));

        Assert.False(response.Success);
        Assert.Empty(provider.Exchanges);
    }

    [Fact]
    public async Task AppTools_ReachAProviderThatCanUseThem()
    {
        var provider = CreateProvider(appTools: true);
        var tools = Tools();

        await provider.SendMessageAsync(new AiChatRequest("hi", Tools: tools));

        Assert.Same(tools, Assert.Single(provider.Exchanges).Request.Tools);
    }

    [Fact]
    public void AppTools_TheTokenIsNeverPrinted()
    {
        var request = new AiChatRequest("hi", Tools: Tools());

        Assert.DoesNotContain("very-secret", request.ToString());
        Assert.DoesNotContain("very-secret", request.Tools!.ToString());
    }

    [Theory]
    [InlineData(false, null, AiSessionMode.Create)]
    [InlineData(true, "thread-1", AiSessionMode.Resume)]
    [InlineData(true, null, AiSessionMode.Create)]
    public async Task SessionIdentity_AProviderNamedSessionIsResumedOnlyWhenItsNameIsKnown(bool started, string? id, AiSessionMode expected)
    {
        var provider = CreateProvider();

        await provider.SendMessageAsync(new AiChatRequest("hi", Session: Session(started, id)));

        Assert.Equal(expected, Assert.Single(provider.Exchanges).Mode);
    }

    [Fact]
    public async Task SessionIdentity_AnAppNamedSessionNeedsNoProviderId()
    {
        var provider = CreateProvider(AiSessionSupport.AppAssignedId);

        await provider.SendMessageAsync(new AiChatRequest("hi", Session: Session(started: true)));

        Assert.Equal(AiSessionMode.Resume, Assert.Single(provider.Exchanges).Mode);
    }

    [Fact]
    public async Task SessionIdentity_ALostSessionComesBackWithItsNewName()
    {
        var provider = CreateProvider();
        provider.Answer = mode => mode == AiSessionMode.Resume
            ? AiChatResponse.Fail("missing")
            : new AiChatResponse(true, "ok", SessionId: "thread-2");

        var response = await provider.SendMessageAsync(new AiChatRequest("hi", Session: Session(started: true, "thread-1")));

        Assert.Equal("thread-2", response.SessionId);
        Assert.Equal([AiSessionMode.Resume, AiSessionMode.Create], provider.Exchanges.Select(exchange => exchange.Mode));
    }

    [Fact]
    public async Task Sessions_AreNotUsedByAProviderWithoutThem()
    {
        var provider = CreateProvider(AiSessionSupport.None);

        await provider.SendMessageAsync(new AiChatRequest("hi", Session: Session(started: true, "thread-1")));

        Assert.Equal(AiSessionMode.None, Assert.Single(provider.Exchanges).Mode);
    }

    private sealed class FakeProvider(ICliProcessRunner runner, AiProviderSettings settings, AiProviderCapabilities capabilities)
        : CliAiProviderBase(runner, settings)
    {
        public Func<AiLockdownStatus> Lockdown { get; set; } = () => AiLockdownStatus.Confirmed;
        public Func<AiSessionMode, AiChatResponse> Answer { get; set; } = _ => AiChatResponse.Ok("ok");
        public List<(AiChatRequest Request, AiSessionMode Mode)> Exchanges { get; } = [];

        public override AiProviderType ProviderType => AiProviderType.ClaudeCode;
        public override string DisplayName => "Fake";
        public override AiProviderCapabilities Capabilities => capabilities;

        protected override bool IsMissingSession(AiChatResponse response) => response.ErrorMessage == "missing";

        protected override Task<AiLockdownStatus> VerifyLockdownAsync(string executable, CancellationToken cancellationToken) =>
            Task.FromResult(Lockdown());

        protected override Task<AiChatResponse> ExchangeAsync(string executable, AiChatRequest request, AiSessionMode mode,
            TimeSpan timeout, CancellationToken cancellationToken)
        {
            Exchanges.Add((request, mode));
            return Task.FromResult(Answer(mode));
        }
    }

    private sealed class VersionRunner : ICliProcessRunner
    {
        public Task<CliProcessResult> RunAsync(CliProcessRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CliProcessResult(true, 0, "1.0.0\n", string.Empty, false));
    }
}
