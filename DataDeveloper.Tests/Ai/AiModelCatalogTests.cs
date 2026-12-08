using DataDeveloper.Data.Ai;
using Xunit;

namespace DataDeveloper.Tests.Ai;

public class AiModelCatalogTests
{
    private const AiProviderType Listing = (AiProviderType)98;
    private const AiProviderType Fixed = (AiProviderType)97;

    private static readonly AiModelOption[] Fallback = [new("fallback", "Fallback")];
    private static readonly AiModelOption[] Listed = [new("model-a", "Model A", Description: "Fast"), new("model-b", "Model B")];

    private readonly ListingFactory _factory = new();
    private readonly Dictionary<AiProviderType, string?> _executables = [];
    private DateTimeOffset _now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    private AiModelCatalog CreateCatalog() => new(
        _factory,
        providerType => new AiProviderSettings
        {
            ProviderType = providerType,
            ExecutablePath = _executables.GetValueOrDefault(providerType)
        },
        () => _now);

    [Fact]
    public void Models_AreTheFallbackListUntilTheCliListIsRead()
    {
        Assert.Equal(Fallback, CreateCatalog().GetModels(Listing));
    }

    [Fact]
    public async Task Refresh_UsesTheCliListAndSaysItChanged()
    {
        _factory.Answers.Enqueue(Listed);
        var catalog = CreateCatalog();
        var changed = new List<AiProviderType>();
        catalog.ModelsChanged += changed.Add;

        await catalog.RefreshAsync(Listing);

        Assert.Equal(Listed, catalog.GetModels(Listing));
        Assert.Equal([Listing], changed);
    }

    [Fact]
    public async Task Refresh_KeepsARecentListAndReadsItAgainWhenOld()
    {
        _factory.Answers.Enqueue(Listed);
        _factory.Answers.Enqueue([new("model-c", "Model C")]);
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(Listing);
        _now += AiModelCatalog.MaxAge - TimeSpan.FromSeconds(1);
        await catalog.RefreshAsync(Listing);
        Assert.Equal(1, _factory.Reads);
        Assert.Equal(Listed, catalog.GetModels(Listing));

        _now += TimeSpan.FromSeconds(2);
        await catalog.RefreshAsync(Listing);
        Assert.Equal(2, _factory.Reads);
        Assert.Equal("model-c", catalog.GetModels(Listing).Single().Id);
    }

    [Fact]
    public async Task Refresh_WhenForcedReadsARecentListAgain()
    {
        _factory.Answers.Enqueue(Listed);
        _factory.Answers.Enqueue(Listed);
        var catalog = CreateCatalog();
        var changed = 0;
        catalog.ModelsChanged += _ => changed++;

        await catalog.RefreshAsync(Listing);
        await catalog.RefreshAsync(Listing, force: true);

        Assert.Equal(2, _factory.Reads);
        // The same list again is not a change.
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task Refresh_AFailedReadKeepsTheLastListAndIsTriedAgainSoon()
    {
        _factory.Answers.Enqueue(Listed);
        _factory.Answers.Enqueue(null);
        _factory.Answers.Enqueue([new("model-c", "Model C")]);
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(Listing);
        _now += AiModelCatalog.MaxAge;
        await catalog.RefreshAsync(Listing);
        Assert.Equal(Listed, catalog.GetModels(Listing));

        _now += AiModelCatalog.RetryAfterFailure - TimeSpan.FromSeconds(1);
        await catalog.RefreshAsync(Listing);
        Assert.Equal(2, _factory.Reads);

        _now += TimeSpan.FromSeconds(2);
        await catalog.RefreshAsync(Listing);
        Assert.Equal(3, _factory.Reads);
        Assert.Equal("model-c", catalog.GetModels(Listing).Single().Id);
    }

    [Fact]
    public async Task Refresh_AFailureWithoutAnEarlierListLeavesTheFallback()
    {
        _factory.Answers.Enqueue(null);
        _factory.Throws = true;
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(Listing);

        Assert.Equal(Fallback, catalog.GetModels(Listing));
    }

    [Fact]
    public async Task Models_BelongToTheExecutableTheyWereReadFrom()
    {
        _factory.Answers.Enqueue(Listed);
        _factory.Answers.Enqueue([new("model-c", "Model C")]);
        var catalog = CreateCatalog();
        await catalog.RefreshAsync(Listing);

        _executables[Listing] = "/other/cli";

        Assert.Equal(Fallback, catalog.GetModels(Listing));
        await catalog.RefreshAsync(Listing);
        Assert.Equal("model-c", catalog.GetModels(Listing).Single().Id);
    }

    [Fact]
    public async Task Refresh_CallsWhileReadingShareOneRead()
    {
        var gate = new TaskCompletionSource();
        _factory.Gate = gate.Task;
        _factory.Answers.Enqueue(Listed);
        var catalog = CreateCatalog();

        var first = catalog.RefreshAsync(Listing);
        var second = catalog.RefreshAsync(Listing, force: true);
        gate.SetResult();
        await Task.WhenAll(first, second);

        Assert.Equal(1, _factory.Reads);
    }

    [Fact]
    public async Task Refresh_SkipsProvidersThatCantListModels()
    {
        var catalog = CreateCatalog();

        await catalog.RefreshAsync(Fixed);

        Assert.Equal(0, _factory.Reads);
        Assert.Equal(Fallback, catalog.GetModels(Fixed));
    }

    private sealed class ListingFactory() : AiProviderFactoryService(new NeverRunner())
    {
        public Queue<IReadOnlyList<AiModelOption>?> Answers { get; } = new();
        public int Reads { get; private set; }
        public bool Throws { get; set; }
        public Task Gate { get; set; } = Task.CompletedTask;

        public override IReadOnlyList<AiProviderInfo> SupportedProviders { get; } =
        [
            new(Listing, "Listing", new AiProviderCapabilities { CommandName = "listing", Models = Fallback, ListsModels = true }),
            new(Fixed, "Fixed", new AiProviderCapabilities { CommandName = "fixed", Models = Fallback })
        ];

        public override IAiProvider Create(AiProviderSettings settings) => new Provider(this, settings.ProviderType);

        private async Task<IReadOnlyList<AiModelOption>?> ListAsync()
        {
            await Gate;
            Reads++;
            var answer = Answers.Dequeue();
            if (Throws)
                throw new InvalidOperationException("broken CLI");
            return answer;
        }

        private sealed class Provider(ListingFactory factory, AiProviderType providerType) : IAiProvider
        {
            public AiProviderType ProviderType => providerType;
            public string DisplayName => providerType.ToString();
            public AiProviderCapabilities Capabilities => factory.Describe(providerType).Capabilities;

            public Task<IReadOnlyList<AiModelOption>?> ListModelsAsync(CancellationToken cancellationToken = default) => factory.ListAsync();

            public Task<AiProviderAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();

            public Task<AiChatResponse> SendMessageAsync(AiChatRequest request, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();

            public Task<AiChatResponse> SignInAsync(CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
        }
    }

    private sealed class NeverRunner : ICliProcessRunner
    {
        public Task<CliProcessResult> RunAsync(CliProcessRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
