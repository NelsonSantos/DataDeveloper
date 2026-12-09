namespace DataDeveloper.Data.Ai;

/// <summary>
/// The models each provider's CLI offers to the signed-in account, read in the background and kept for a while, so
/// menus can be built at once. Until a list is read, or when it can't be, the provider's own fallback list is used.
/// </summary>
public class AiModelCatalog
{
    /// <summary>How long a list read from the CLI is used before it is read again.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    /// <summary>How long after a failed read the next one is tried.</summary>
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(1);

    private readonly AiProviderFactoryService _factory;
    private readonly AiProviderReadCache<IReadOnlyList<AiModelOption>> _cache;

    /// <param name="loadSettings">The saved settings of a provider; a list belongs to the executable they point to.</param>
    public AiModelCatalog(
        AiProviderFactoryService factory,
        Func<AiProviderType, AiProviderSettings> loadSettings,
        Func<DateTimeOffset>? clock = null)
    {
        _factory = factory;
        _cache = new AiProviderReadCache<IReadOnlyList<AiModelOption>>(
            factory, loadSettings, clock, MaxAge, RetryAfterFailure,
            provider => provider.Capabilities.ListsModels,
            provider => provider.ListModelsAsync(),
            (left, right) => left is null || right is null ? left is null && right is null : left.SequenceEqual(right));
        _cache.Changed += providerType => ModelsChanged?.Invoke(providerType);
    }

    /// <summary>Raised after a provider's list changed. It may be raised on any thread.</summary>
    public event Action<AiProviderType>? ModelsChanged;

    /// <summary>The models to offer for the provider now: the list read from its CLI, or its fallback list.</summary>
    public IReadOnlyList<AiModelOption> GetModels(AiProviderType providerType) =>
        _cache.Get(providerType) ?? _factory.Describe(providerType).Capabilities.Models;

    /// <summary>
    /// Reads the provider's list again when the one kept is too old, belongs to another executable or was never read.
    /// <paramref name="force"/> reads it even when it is recent (after signing in, for example). Never throws.
    /// </summary>
    public Task RefreshAsync(AiProviderType providerType, bool force = false) => _cache.RefreshAsync(providerType, force);
}
