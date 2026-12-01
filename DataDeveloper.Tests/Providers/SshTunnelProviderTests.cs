using System.Data.Common;
using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Interfaces;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Providers.MySql;
using DataDeveloper.Data.Providers.Oracle;
using DataDeveloper.Data.Providers.PostgresSql;
using DataDeveloper.Data.Providers.SqLite;
using DataDeveloper.Data.Providers.SqlServer;
using DataDeveloper.Data.Services;
using DataDeveloper.Data.Services.Ssh;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
using Oracle.ManagedDataAccess.Client;
using Xunit;

namespace DataDeveloper.Tests.Providers;

public class SshTunnelProviderTests
{
    private sealed class FakeTunnelService : ISshTunnelService
    {
        public List<SshTunnelRequest> Requests { get; } = new();
        public int OpenLeases { get; private set; }
        public SshTunnelException? Failure { get; set; }
        public int LocalPort { get; set; } = 50123;

        public Task<ISshTunnelLease> AcquireAsync(SshTunnelRequest request, CancellationToken cancellationToken = default)
        {
            if (Failure is not null)
                throw Failure;

            Requests.Add(request);
            OpenLeases++;
            return Task.FromResult<ISshTunnelLease>(new Lease(this));
        }

        public void Dispose()
        {
        }

        private sealed class Lease(FakeTunnelService service) : ISshTunnelLease
        {
            private bool _isDisposed;
            public string LocalHost => "127.0.0.1";
            public int LocalPort => service.LocalPort;
            public Task EnsureOpenAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public void Dispose()
            {
                if (_isDisposed)
                    return;

                _isDisposed = true;
                service.OpenLeases--;
            }
        }
    }

    public static TheoryData<DatabaseType> ServerProviders => new()
    {
        DatabaseType.SqlServer,
        DatabaseType.PostgresSql,
        DatabaseType.MySql,
        DatabaseType.Oracle
    };

    private readonly FakeTunnelService _tunnels = new();

    private static ServerConnectionSettings CreateSettings(DatabaseType databaseType, bool useTunnel = true)
    {
        ServerConnectionSettings settings = databaseType switch
        {
            DatabaseType.SqlServer => new SqlServerConnectionSettings { Server = "db.internal", Database = "app", Port = 1433 },
            DatabaseType.PostgresSql => new PostgresConnectionSettings { Server = "db.internal", Database = "app", Port = 5432 },
            DatabaseType.MySql => new MySqlConnectionSettings { Server = "db.internal", Database = "app", Port = 3306 },
            DatabaseType.Oracle => new OracleConnectionSettings { Server = "db.internal", Database = "app", Port = 1521 },
            _ => throw new NotSupportedException()
        };

        settings.DatabaseType = databaseType;
        settings.User = "dbuser";
        settings.Password = "dbpassword";
        settings.SshTunnel = new SshTunnelSettings
        {
            Enabled = useTunnel,
            Host = "bastion.example",
            User = "tunnel",
            Password = "ssh-password"
        };
        return settings;
    }

    /// <summary>Connections handed to the opener, which by default "opens" them without any server.</summary>
    private readonly List<DbConnection> _opened = new();
    /// <summary>Read while opening: some drivers clear the connection string when disposed.</summary>
    private readonly List<(string Host, int Port)> _openedEndpoints = new();
    private Exception? _openFailure;

    private IDatabaseProvider CreateProvider(IConnectionSettings settings)
    {
        Task Open(DbConnection connection, CancellationToken cancellationToken)
        {
            _opened.Add(connection);
            if (connection is not SqliteConnection)
                _openedEndpoints.Add(Endpoint(connection));
            return _openFailure is null ? Task.CompletedTask : Task.FromException(_openFailure);
        }

        return settings switch
        {
            SqlServerConnectionSettings s => new SqlServerDatabaseProvider(s, _tunnels) { ConnectionOpener = Open },
            PostgresConnectionSettings s => new PostgresDatabaseProvider(s, _tunnels) { ConnectionOpener = Open },
            MySqlConnectionSettings s => new MySqlDatabaseProvider(s, _tunnels) { ConnectionOpener = Open },
            OracleConnectionSettings s => new OracleDatabaseProvider(s, _tunnels) { ConnectionOpener = Open },
            SqLiteConnectionSettings s => new SqLiteDatabaseProvider(s) { ConnectionOpener = Open },
            _ => throw new NotSupportedException()
        };
    }

    private static (string Host, int Port) Endpoint(DbConnection connection)
    {
        switch (connection)
        {
            case SqlConnection:
                var sqlServer = new SqlConnectionStringBuilder(connection.ConnectionString).DataSource;
                var parts = sqlServer.Replace("tcp:", string.Empty).Split(',');
                return (parts[0], int.Parse(parts[1]));
            case NpgsqlConnection:
                var postgres = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
                return (postgres.Host!, postgres.Port);
            case MySqlConnection:
                var mySql = new MySqlConnectionStringBuilder(connection.ConnectionString);
                return (mySql.Server, (int)mySql.Port);
            case OracleConnection:
                var dataSource = new OracleConnectionStringBuilder(connection.ConnectionString).DataSource;
                var hostAndPort = dataSource.Split('/')[0].Split(':');
                Assert.EndsWith("/app", dataSource);
                return (hostAndPort[0], int.Parse(hostAndPort[1]));
            default:
                throw new NotSupportedException();
        }
    }

    [Theory]
    [MemberData(nameof(ServerProviders))]
    public async Task OpenConnection_PointsAtTheTunnel_AndKeepsTheStoredServer(DatabaseType databaseType)
    {
        var settings = CreateSettings(databaseType);
        var expected = databaseType switch
        {
            DatabaseType.SqlServer => 1433,
            DatabaseType.PostgresSql => 5432,
            DatabaseType.MySql => 3306,
            _ => 1521
        };

        await using var connection = await CreateProvider(settings).OpenConnectionAsync();

        Assert.Equal(("127.0.0.1", 50123), Endpoint(connection));
        var request = Assert.Single(_tunnels.Requests);
        Assert.Equal(("db.internal", expected), (request.RemoteHost, request.RemotePort));
        Assert.Equal("bastion.example", request.SshHost);
        Assert.Contains("db.internal", settings.GetType().GetProperty("Server")!.GetValue(settings)!.ToString());
    }

    [Theory]
    [MemberData(nameof(ServerProviders))]
    public async Task OpenConnection_ConnectsDirectly_WhenTheTunnelIsOff(DatabaseType databaseType)
    {
        var provider = CreateProvider(CreateSettings(databaseType, useTunnel: false));

        await using var connection = await provider.OpenConnectionAsync();

        Assert.Equal("db.internal", Endpoint(connection).Host);
        Assert.Null(await provider.KeepTunnelOpenAsync());
        Assert.Empty(_tunnels.Requests);
    }

    [Theory]
    [MemberData(nameof(ServerProviders))]
    public async Task TheTunnelIsReleased_WhenOpeningTheDatabaseFails(DatabaseType databaseType)
    {
        _openFailure = new InvalidOperationException("database refused");
        var provider = CreateProvider(CreateSettings(databaseType));

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.OpenConnectionAsync());
        var result = await provider.TestConnectionAsync();

        Assert.False(result.Success);
        Assert.Equal(
            "The SSH tunnel is open, but the database connection through it failed. database refused",
            result.ResultMessage);
        Assert.Equal(0, _tunnels.OpenLeases);
    }

    [Theory]
    [MemberData(nameof(ServerProviders))]
    public async Task TestConnection_ReleasesTheTunnel_AfterSucceeding(DatabaseType databaseType)
    {
        var result = await CreateProvider(CreateSettings(databaseType)).TestConnectionAsync();

        Assert.True(result.Success);
        Assert.Equal(("127.0.0.1", 50123), Assert.Single(_openedEndpoints));
        Assert.Equal(0, _tunnels.OpenLeases);
    }

    private sealed class FileBackedServerProvider(ServerConnectionSettings settings, ISshTunnelService tunnels)
        : DatabaseProviderBase<ServerConnectionSettings>(settings, tunnels)
    {
        protected override string? DefaultDatabaseName => ":memory:";
        protected override (string Host, int Port) GetTunnelTarget() => ("db.internal", 5432);
        protected override DbConnection CreateConnection(string connectionString) => new SqliteConnection(connectionString);
        public override string BuildConnectionString(string? databaseName, SshTunnelEndpoint? tunnel = null) =>
            $"Data Source={databaseName}";
    }

    /// <summary>A connection that really opens, to follow the lease through the driver's state changes.</summary>
    [Fact]
    public async Task AnOpenConnection_HoldsTheTunnel_UntilItIsClosedOrDisposed()
    {
        var provider = new FileBackedServerProvider(CreateSettings(DatabaseType.PostgresSql), _tunnels);

        var closed = await provider.OpenConnectionAsync();
        var disposed = await provider.OpenConnectionAsync();
        Assert.Equal(2, _tunnels.OpenLeases);

        await closed.CloseAsync();
        Assert.Equal(1, _tunnels.OpenLeases);

        await disposed.DisposeAsync();
        await closed.DisposeAsync();
        Assert.Equal(0, _tunnels.OpenLeases);
    }

    [Theory]
    [MemberData(nameof(ServerProviders))]
    public void GetConnection_IsRefusedForTunneledConnections(DatabaseType databaseType)
    {
        var provider = new DatabaseProviderFactoryService(_tunnels).GetDatabaseProvider(CreateSettings(databaseType));

        var getConnection = provider.GetType().GetMethod("GetConnection")!;
        var exception = Assert.Throws<System.Reflection.TargetInvocationException>(
            () => getConnection.Invoke(provider, null));

        Assert.IsType<InvalidOperationException>(exception.InnerException);
    }

    [Theory]
    [MemberData(nameof(ServerProviders))]
    public async Task KeepTunnelOpen_HoldsALease_UntilDisposed(DatabaseType databaseType)
    {
        var held = await CreateProvider(CreateSettings(databaseType)).KeepTunnelOpenAsync();
        Assert.Equal(1, _tunnels.OpenLeases);

        held!.Dispose();

        Assert.Equal(0, _tunnels.OpenLeases);
    }

    [Theory]
    [MemberData(nameof(ServerProviders))]
    public async Task TunnelFailures_AreReportedAsSuch_AndNeverBypassed(DatabaseType databaseType)
    {
        _tunnels.Failure = new SshTunnelException(SshTunnelError.AuthenticationFailed, "authentication failed.");
        var provider = CreateProvider(CreateSettings(databaseType));

        await Assert.ThrowsAsync<SshTunnelException>(() => provider.OpenConnectionAsync());
        var result = await provider.TestConnectionAsync();

        Assert.Equal("SSH tunnel: authentication failed.", result.ResultMessage);
        Assert.Empty(_opened);
    }

    [Theory]
    [MemberData(nameof(ServerProviders))]
    public async Task AProviderWithoutTunnelService_RefusesToConnectDirectly(DatabaseType databaseType)
    {
        var provider = new DatabaseProviderFactoryService().GetDatabaseProvider(CreateSettings(databaseType));

        var exception = await Assert.ThrowsAsync<SshTunnelException>(() => provider.OpenConnectionAsync());

        Assert.Equal(SshTunnelError.InvalidSettings, exception.Error);
    }

    [Theory]
    [MemberData(nameof(ServerProviders))]
    public async Task TheFactory_GivesProvidersTheTunnelService(DatabaseType databaseType)
    {
        var provider = new DatabaseProviderFactoryService(_tunnels).GetDatabaseProvider(CreateSettings(databaseType));

        using var held = await provider.KeepTunnelOpenAsync();

        Assert.Single(_tunnels.Requests);
    }

    [Fact]
    public async Task SqLite_NeverUsesATunnel()
    {
        var provider = CreateProvider(new SqLiteConnectionSettings
        {
            DatabaseType = DatabaseType.SqLite,
            Database = "/tmp/app.db"
        });

        await using var connection = await provider.OpenConnectionAsync();

        Assert.Null(await provider.KeepTunnelOpenAsync());
        Assert.Empty(_tunnels.Requests);
    }

    private async Task<SqlConnectionStringBuilder> SqlServerThroughTunnel(Action<SqlServerConnectionSettings> configure)
    {
        var settings = (SqlServerConnectionSettings)CreateSettings(DatabaseType.SqlServer);
        configure(settings);
        await using var connection = await CreateProvider(settings).OpenConnectionAsync();
        return new SqlConnectionStringBuilder(connection.ConnectionString);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SqlServer_ValidatesTheCertificateAgainstTheRealServer(bool encrypt)
    {
        var validated = await SqlServerThroughTunnel(settings => settings.Encrypt = encrypt);
        var trusted = await SqlServerThroughTunnel(settings => settings.TrustServerCertificate = true);

        Assert.Equal("db.internal", validated.HostNameInCertificate);
        Assert.Equal(string.Empty, trusted.HostNameInCertificate);
    }

    [Fact]
    public async Task SqlServer_NamesTheRealServiceForIntegratedAuthentication()
    {
        var builder = await SqlServerThroughTunnel(
            settings => settings.AuthenticationMode = SqlServerAuthenticationMode.WindowsIntegrated);

        Assert.True(builder.IntegratedSecurity);
        Assert.Equal("MSSQLSvc/db.internal:1433", builder.ServerSPN);
    }

    [Theory]
    [InlineData("db.internal", "db.internal", 1433)]
    [InlineData("tcp:db.internal", "db.internal", 1433)]
    [InlineData("db.internal,14330", "db.internal", 14330)]
    [InlineData(@"db.internal\SQLEXPRESS,14330", "db.internal", 14330)]
    [InlineData(".", "localhost", 1433)]
    [InlineData("(local)", "localhost", 1433)]
    [InlineData("::1", "::1", 1433)]
    public async Task SqlServer_ForwardsToTheHostAndPortInTheSettings(string server, string host, int port)
    {
        await SqlServerThroughTunnel(settings => settings.Server = server);

        var request = Assert.Single(_tunnels.Requests);
        Assert.Equal((host, port), (request.RemoteHost, request.RemotePort));
    }

    [Theory]
    [InlineData(@"db.internal\SQLEXPRESS", 1433)]
    [InlineData(@"(localdb)\MSSQLLocalDB", 1433)]
    [InlineData(@"np:\\db\pipe\sql\query", 1433)]
    [InlineData("db.internal,abc", 1433)]
    [InlineData("db.internal", 0)]
    public async Task SqlServer_RejectsServersThatCannotBeForwarded(string server, int port)
    {
        var settings = (SqlServerConnectionSettings)CreateSettings(DatabaseType.SqlServer);
        settings.Server = server;
        settings.Port = port;

        var exception = await Assert.ThrowsAsync<SshTunnelException>(
            () => CreateProvider(settings).OpenConnectionAsync());

        Assert.Equal(SshTunnelError.InvalidSettings, exception.Error);
        Assert.Empty(_tunnels.Requests);
    }

    [Theory]
    [InlineData(false, MySqlSslMode.None, SslMode.Disable)]
    [InlineData(true, MySqlSslMode.VerifyCA, SslMode.VerifyCA)]
    public async Task MySqlAndPostgres_KeepTheirTlsModes(bool encrypt, MySqlSslMode mySqlMode, SslMode postgresMode)
    {
        var mySql = CreateSettings(DatabaseType.MySql);
        var postgres = CreateSettings(DatabaseType.PostgresSql);
        mySql.Encrypt = postgres.Encrypt = encrypt;

        await using var mySqlConnection = await CreateProvider(mySql).OpenConnectionAsync();
        await using var postgresConnection = await CreateProvider(postgres).OpenConnectionAsync();

        Assert.Equal(mySqlMode, new MySqlConnectionStringBuilder(mySqlConnection.ConnectionString).SslMode);
        Assert.Equal(postgresMode, new NpgsqlConnectionStringBuilder(postgresConnection.ConnectionString).SslMode);
    }
}
