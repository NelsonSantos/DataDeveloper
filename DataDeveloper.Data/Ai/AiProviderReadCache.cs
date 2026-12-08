namespace DataDeveloper.Data.Ai;

/// <summary>
/// Something read from a provider's CLI in the background (its models, its usage windows), kept for a while per
/// provider and tied to the executable it was read from. A failed read keeps the last value and is tried again soon.
/// </summary>
internal sealed class AiProviderReadCache<T> where T : class
{
    private readonly AiProviderFactoryService _factory;
    private readonly Func<AiProviderType, AiProviderSettings> _loadSettings;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _maxAge;
    private readonly TimeSpan _retryAfterFailure;
    private readonly Func<AiProviderInfo, bool> _canRead;
    private readonly Func<IAiProvider, Task<T?>> _read;
    private readonly Func<T?, T?, bool> _same;
    private readonly object _gate = new();
    private readonly Dictionary<AiProviderType, Entry> _entries = [];
    private readonly Dictionary<AiProviderType, Task> _reading = [];

    public AiProviderReadCache(
        AiProviderFactoryService factory,
        Func<AiProviderType, AiProviderSettings> loadSettings,
        Func<DateTimeOffset>? clock,
        TimeSpan maxAge,
        TimeSpan retryAfterFailure,
        Func<AiProviderInfo, bool> canRead,
        Func<IAiProvider, Task<T?>> read,
        Func<T?, T?, bool> same)
    {
        _factory = factory;
        _loadSettings = loadSettings;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _maxAge = maxAge;
        _retryAfterFailure = retryAfterFailure;
        _canRead = canRead;
        _read = read;
        _same = same;
    }

    /// <summary>Raised after a provider's value changed. It may be raised on any thread.</summary>
    public event Action<AiProviderType>? Changed;

    /// <summary>The value last read for the provider's current executable; null when there is none.</summary>
    public T? Get(AiProviderType providerType)
    {
        var key = KeyOf(_loadSettings(providerType));
        lock (_gate)
            return _entries.TryGetValue(providerType, out var entry) && entry.Key == key ? entry.Value : null;
    }

    /// <summary>
    /// Reads the value again when the one kept is too old, belongs to another executable or was never read;
    /// <paramref name="force"/> reads it even when it is recent. Calls made while a read runs share it. Never throws.
    /// </summary>
    public Task RefreshAsync(AiProviderType providerType, bool force)
    {
        if (_factory.Find(providerType) is not { } provider || !_canRead(provider))
            return Task.CompletedTask;

        var settings = _loadSettings(providerType);
        var key = KeyOf(settings);
        lock (_gate)
        {
            if (_reading.TryGetValue(providerType, out var running))
                return running;

            if (!force && _entries.TryGetValue(providerType, out var entry) && entry.Key == key && _clock() < entry.ReadAgainAt)
                return Task.CompletedTask;

            // Started outside the caller's thread: reading starts the CLI, and the gate is still held here.
            var reading = Task.Run(() => ReadAsync(providerType, settings, key));
            _reading[providerType] = reading;
            return reading;
        }
    }

    private async Task ReadAsync(AiProviderType providerType, AiProviderSettings settings, string key)
    {
        T? value = null;
        try
        {
            value = await _read(_factory.Create(settings));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
        }

        bool changed;
        lock (_gate)
        {
            _reading.Remove(providerType);
            _entries.TryGetValue(providerType, out var previous);

            // A failed read keeps the last value of the same executable, so a hiccup doesn't throw it away.
            var kept = value ?? (previous?.Key == key ? previous.Value : null);
            var now = _clock();
            _entries[providerType] = new Entry(key, kept, value is null ? now + _retryAfterFailure : now + _maxAge);
            changed = previous?.Key != key || !_same(previous.Value, kept);
        }

        if (changed)
            Changed?.Invoke(providerType);
    }

    private static string KeyOf(AiProviderSettings settings) => settings.ExecutablePath?.Trim() ?? string.Empty;

    private sealed record Entry(string Key, T? Value, DateTimeOffset ReadAgainAt);
}
