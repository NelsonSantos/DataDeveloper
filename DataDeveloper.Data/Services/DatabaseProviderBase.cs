using System.Data;
using System.Data.Common;
using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Interfaces;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Services.Ssh;

namespace DataDeveloper.Data.Services;

public abstract class DatabaseProviderBase<TConnectionSettings> : IDatabaseProvider<TConnectionSettings> 
    where TConnectionSettings : IConnectionSettings
{
    private readonly ISshTunnelService? _tunnelService;

    protected DatabaseProviderBase(TConnectionSettings connectionSettings, ISshTunnelService? tunnelService = null)
    {
        ConnectionSettings = connectionSettings;
        _tunnelService = tunnelService;
    }

    public TConnectionSettings ConnectionSettings { get; }

    private SshTunnelSettings? ActiveTunnel =>
        ConnectionSettings is ServerConnectionSettings { SshTunnel.Enabled: true } server ? server.SshTunnel : null;

    /// <summary>Builds the connection string, pointing at the tunnel when there is one.</summary>
    public abstract string BuildConnectionString(string? databaseName, SshTunnelEndpoint? tunnel = null);

    protected abstract DbConnection CreateConnection(string connectionString);

    /// <summary>The database used by <see cref="GetConnectionAsync"/>.</summary>
    protected abstract string? DefaultDatabaseName { get; }

    /// <summary>The database server and port the SSH server has to reach.</summary>
    protected virtual (string Host, int Port) GetTunnelTarget() =>
        throw new SshTunnelException(SshTunnelError.InvalidSettings, "this database type cannot use a tunnel.");

    /// <summary>How a connection is opened. Replaceable so tests need no database server.</summary>
    public Func<DbConnection, CancellationToken, Task> ConnectionOpener { get; init; } =
        (connection, cancellationToken) => connection.OpenAsync(cancellationToken);

    /// <summary>
    /// An unopened connection straight to the server. Refused for tunneled connections, which only exist open, through
    /// <see cref="OpenConnectionAsync(CancellationToken)"/>, so that their tunnel is always released.
    /// </summary>
    public DbConnection GetConnection() =>
        ActiveTunnel is null
            ? CreateConnection(BuildConnectionString(DefaultDatabaseName))
            : throw new InvalidOperationException("A tunneled connection has to be opened with OpenConnectionAsync.");

    public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default) =>
        OpenConnectionAsync(DefaultDatabaseName, cancellationToken);

    protected async Task<DbConnection> OpenConnectionAsync(string? databaseName, CancellationToken cancellationToken)
    {
        var (connection, lease) = await CreateLeasedConnectionAsync(databaseName, cancellationToken);
        await OpenLeasedConnectionAsync(connection, lease, cancellationToken);
        return connection;
    }

    private async Task<(DbConnection Connection, ISshTunnelLease? Lease)> CreateLeasedConnectionAsync(
        string? databaseName, CancellationToken cancellationToken)
    {
        if (ActiveTunnel is null)
            return (CreateConnection(BuildConnectionString(databaseName)), null);

        var (lease, endpoint) = await AcquireTunnelAsync(cancellationToken);
        try
        {
            var connection = CreateConnection(BuildConnectionString(databaseName, endpoint));

            // The lease ends when the connection closes, which disposing it also does. Some drivers never raise
            // Disposed, and none reports closing a connection that did not open: that case is handled by the opener.
            connection.StateChange += (_, e) =>
            {
                if (e.CurrentState == ConnectionState.Closed)
                    lease.Dispose();
            };

            return (connection, lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private async Task OpenLeasedConnectionAsync(
        DbConnection connection, ISshTunnelLease? lease, CancellationToken cancellationToken)
    {
        try
        {
            await ConnectionOpener(connection, cancellationToken);
        }
        catch
        {
            lease?.Dispose();
            await connection.DisposeAsync();
            throw;
        }
    }

    public async Task<IDisposable?> KeepTunnelOpenAsync(CancellationToken cancellationToken = default)
    {
        if (ActiveTunnel is null)
            return null;

        var (lease, _) = await AcquireTunnelAsync(cancellationToken).ConfigureAwait(false);
        return lease;
    }

    public string? GetTunnelSettingsError()
    {
        if (ActiveTunnel is not { } tunnel)
            return null;

        try
        {
            CreateTunnelRequest().Request.Validate();
        }
        catch (SshTunnelException e)
        {
            return e.Message;
        }

        // Only asked of the settings being edited: the service itself accepts whatever the server does.
        return tunnel.AuthenticationMethod == SshAuthenticationMethod.Password && string.IsNullOrEmpty(tunnel.Password)
            ? SshTunnelException.MessagePrefix + "the SSH password is required."
            : null;
    }

    private (SshTunnelRequest Request, string Host, int Port) CreateTunnelRequest()
    {
        var (host, port) = GetTunnelTarget();
        return (SshTunnelRequest.Create(ActiveTunnel!, host, port), host, port);
    }

    public virtual Task<IReadOnlyList<string>> GetAvailableDatabaseNamesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

    /// <summary>Reads one name per row from a statement run in the given database.</summary>
    protected async Task<IReadOnlyList<string>> QueryDatabaseNamesAsync(
        string? databaseName, string statement, CancellationToken cancellationToken)
    {
        // Off the caller's thread: some drivers only look asynchronous.
        return await Task.Run<IReadOnlyList<string>>(
            async () =>
            {
                await using var connection = await OpenConnectionAsync(databaseName, cancellationToken);
                using var command = connection.CreateCommand();
                command.CommandText = statement;
                using var reader = command.ExecuteReader();
                var names = new List<string>();
                while (reader.Read())
                    names.Add(reader.GetString(0));
                return names;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<TestConnectionResult> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var (connection, lease) = await CreateLeasedConnectionAsync(DefaultDatabaseName, cancellationToken);
            try
            {
                // Off the caller's thread: some drivers only look asynchronous.
                await Task.Run(() => OpenLeasedConnectionAsync(connection, lease, cancellationToken), cancellationToken);
                await connection.DisposeAsync();
                lease?.Dispose();
            }
            catch (Exception e) when (ActiveTunnel is not null)
            {
                // Tell this apart from a failure of the tunnel itself.
                return new TestConnectionResult(
                    false, $"The SSH tunnel is open, but the database connection through it failed. {e.Message}");
            }

            return new TestConnectionResult(true, "Connection successfully established");
        }
        catch (Exception e)
        {
            return new TestConnectionResult(false, e.Message);
        }
    }

    private async Task<(ISshTunnelLease Lease, SshTunnelEndpoint Endpoint)> AcquireTunnelAsync(
        CancellationToken cancellationToken)
    {
        // Connecting directly instead would bypass what the user configured.
        if (_tunnelService is null)
        {
            throw new SshTunnelException(
                SshTunnelError.InvalidSettings, "no tunnel service is available for this connection.");
        }

        var (request, host, port) = CreateTunnelRequest();
        var lease = await _tunnelService.AcquireAsync(request, cancellationToken).ConfigureAwait(false);

        return (lease, new SshTunnelEndpoint(lease.LocalHost, lease.LocalPort, host, port));
    }
}
