namespace DataDeveloper.Data.Ai;

/// <summary>
/// The account's usage windows of each provider, read from its CLI without sending a message and kept for a short
/// while, so the chat can show them before the first answer. The windows belong to the account, so every chat shares
/// them.
/// </summary>
public class AiRateLimitMonitor
{
    /// <summary>How long the windows read from the CLI are shown before they are read again.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(1);

    /// <summary>How long after a failed read the next one is tried.</summary>
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(1);

    private readonly AiProviderReadCache<IReadOnlyList<AiRateLimit>> _cache;

    /// <param name="loadSettings">The saved settings of a provider; the windows belong to the executable they point to.</param>
    public AiRateLimitMonitor(
        AiProviderFactoryService factory,
        Func<AiProviderType, AiProviderSettings> loadSettings,
        Func<DateTimeOffset>? clock = null)
    {
        _cache = new AiProviderReadCache<IReadOnlyList<AiRateLimit>>(
            factory, loadSettings, clock, MaxAge, RetryAfterFailure,
            provider => provider.Capabilities.ReadsRateLimits,
            provider => provider.ReadRateLimitsAsync(),
            (left, right) => left is null || right is null ? left is null && right is null : left.SequenceEqual(right));
        _cache.Changed += providerType => RateLimitsChanged?.Invoke(providerType);
    }

    /// <summary>Raised after a provider's windows changed. It may be raised on any thread.</summary>
    public event Action<AiProviderType>? RateLimitsChanged;

    /// <summary>The windows last read for the provider; empty when none were read.</summary>
    public IReadOnlyList<AiRateLimit> GetRateLimits(AiProviderType providerType) => _cache.Get(providerType) ?? [];

    /// <summary>
    /// Reads the provider's windows again when the ones kept are too old; <paramref name="force"/> reads them even when
    /// they are recent (after an answer, which used some of them). Never throws.
    /// </summary>
    public Task RefreshAsync(AiProviderType providerType, bool force = false) => _cache.RefreshAsync(providerType, force);
}
