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
    private readonly Func<AiProviderType, AiProviderSettings> _loadSettings;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _gate = new();
    private readonly Dictionary<AiProviderType, Entry> _entries = [];
    private readonly Dictionary<AiProviderType, Task> _reading = [];

    /// <param name="loadSettings">The saved settings of a provider; a list belongs to the executable they point to.</param>
    public AiModelCatalog(
        AiProviderFactoryService factory,
        Func<AiProviderType, AiProviderSettings> loadSettings,
        Func<DateTimeOffset>? clock = null)
    {
        _factory = factory;
        _loadSettings = loadSettings;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Raised after a provider's list changed. It may be raised on any thread.</summary>
    public event Action<AiProviderType>? ModelsChanged;

    /// <summary>The models to offer for the provider now: the list read from its CLI, or its fallback list.</summary>
    public IReadOnlyList<AiModelOption> GetModels(AiProviderType providerType)
    {
        var key = KeyOf(providerType);
        lock (_gate)
        {
            if (_entries.TryGetValue(providerType, out var entry) && entry.Key == key && entry.Models is { } models)
                return models;
        }

        return _factory.Describe(providerType).Capabilities.Models;
    }

    /// <summary>
    /// Reads the provider's list again when the one kept is too old, belongs to another executable or was never read.
    /// <paramref name="force"/> reads it even when it is recent (after signing in, for example). Never throws.
    /// </summary>
    public Task RefreshAsync(AiProviderType providerType, bool force = false)
    {
        if (_factory.Find(providerType) is not { Capabilities.ListsModels: true })
            return Task.CompletedTask;

        var settings = _loadSettings(providerType);
        var key = KeyOf(settings);
        lock (_gate)
        {
            if (_reading.TryGetValue(providerType, out var running))
                return running;

            if (!force && _entries.TryGetValue(providerType, out var entry) && entry.Key == key && entry.IsFresh(_clock()))
                return Task.CompletedTask;

            // Started outside the caller's thread: reading starts the CLI, and the gate is still held here.
            var reading = Task.Run(() => ReadAsync(providerType, settings, key));
            _reading[providerType] = reading;
            return reading;
        }
    }

    private async Task ReadAsync(AiProviderType providerType, AiProviderSettings settings, string key)
    {
        IReadOnlyList<AiModelOption>? models = null;
        try
        {
            models = await _factory.Create(settings).ListModelsAsync();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
        }

        bool changed;
        lock (_gate)
        {
            _reading.Remove(providerType);
            _entries.TryGetValue(providerType, out var previous);

            // A failed read keeps the last list of the same executable, so the menu doesn't fall back for a hiccup.
            var kept = models ?? (previous?.Key == key ? previous.Models : null);
            var now = _clock();
            _entries[providerType] = new Entry(key, kept, models is null ? now + RetryAfterFailure : now + MaxAge);
            changed = previous?.Key != key || !SameModels(previous.Models, kept);
        }

        if (changed)
            ModelsChanged?.Invoke(providerType);
    }

    private string KeyOf(AiProviderType providerType) => KeyOf(_loadSettings(providerType));

    private static string KeyOf(AiProviderSettings settings) => settings.ExecutablePath?.Trim() ?? string.Empty;

    private static bool SameModels(IReadOnlyList<AiModelOption>? left, IReadOnlyList<AiModelOption>? right) =>
        left is null || right is null ? left is null && right is null : left.SequenceEqual(right);

    private sealed record Entry(string Key, IReadOnlyList<AiModelOption>? Models, DateTimeOffset ReadAgainAt)
    {
        public bool IsFresh(DateTimeOffset now) => now < ReadAgainAt;
    }
}
