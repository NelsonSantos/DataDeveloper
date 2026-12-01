using System.Data.Common;
using DataDeveloper.Data.Services;
using DataDeveloper.Data.Services.Ssh;
using Npgsql;

namespace DataDeveloper.Data.Providers.PostgresSql;

public class PostgresDatabaseProvider : DatabaseProviderBase<PostgresConnectionSettings>
{
    public PostgresDatabaseProvider(PostgresConnectionSettings connectionSettings, ISshTunnelService? tunnelService = null)
        : base(connectionSettings, tunnelService)
    {
    }

    protected override string? DefaultDatabaseName => ConnectionSettings.Database;

    protected override (string Host, int Port) GetTunnelTarget() => (ConnectionSettings.Server, ConnectionSettings.Port);

    protected override DbConnection CreateConnection(string connectionString) => new NpgsqlConnection(connectionString);

    public override Task<IReadOnlyList<string>> GetAvailableDatabaseNamesAsync(CancellationToken cancellationToken = default) =>
        QueryDatabaseNamesAsync(
            "postgres",
            """
            select datname
            from pg_database
            where datallowconn
              and not datistemplate
            order by datname;
            """,
            cancellationToken);

    public override string BuildConnectionString(string? databaseName, SshTunnelEndpoint? tunnel = null)
    {
        var connectionStringBuilder = new NpgsqlConnectionStringBuilder
        {
            Host = tunnel?.LocalHost ?? ConnectionSettings.Server,
            Database = databaseName,
            Username = ConnectionSettings.User,
            Password = ConnectionSettings.Password,
            Port = tunnel?.LocalPort ?? ConnectionSettings.Port,
            SslMode = GetSslMode()
        };

        return connectionStringBuilder.ConnectionString;
    }

    /// <summary>
    /// Encryption without certificate validation when the server certificate is trusted (Npgsql's own
    /// TrustServerCertificate option is obsolete: Require already skips validation).
    /// </summary>
    private SslMode GetSslMode() =>
        ConnectionSettings.Encrypt
            ? ConnectionSettings.TrustServerCertificate ? SslMode.Require : SslMode.VerifyCA
            : SslMode.Disable;
}
