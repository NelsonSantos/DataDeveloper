using System.Data.Common;
using DataDeveloper.Data.Models;

namespace DataDeveloper.Data.Interfaces;

public interface IDatabaseProvider
{
    /// <summary>
    /// A new, open connection. When the connection uses an SSH tunnel, the tunnel is opened first (which may ask the
    /// user about the server's host key) and stays open at least until the connection is closed.
    /// Never wait for this synchronously on the UI thread.
    /// </summary>
    Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Keeps the SSH tunnel open between connections until the result is disposed. Null when there is no tunnel.
    /// </summary>
    Task<IDisposable?> KeepTunnelOpenAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IDisposable?>(null);

    /// <summary>What is missing or unusable in the SSH tunnel settings. Null when they can be used, or are off.</summary>
    string? GetTunnelSettingsError() => null;

    Task<TestConnectionResult> TestConnectionAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> GetAvailableDatabaseNamesAsync(CancellationToken cancellationToken = default);
}

public interface IDatabaseProvider<TConnectionSettings> : IDatabaseProvider 
    where TConnectionSettings : IConnectionSettings
{
    TConnectionSettings ConnectionSettings { get; }
}
