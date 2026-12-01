using System.Data.Common;
using DataDeveloper.Data.Services;
using DataDeveloper.Data.Services.Ssh;
using MySqlConnector;

namespace DataDeveloper.Data.Providers.MySql;

public class MySqlDatabaseProvider : DatabaseProviderBase<MySqlConnectionSettings>
{
    public MySqlDatabaseProvider(MySqlConnectionSettings connectionSettings, ISshTunnelService? tunnelService = null)
        : base(connectionSettings, tunnelService)
    {
    }

    protected override string? DefaultDatabaseName => ConnectionSettings.Database;

    protected override (string Host, int Port) GetTunnelTarget() =>
        (ConnectionSettings.Server, (int)ConnectionSettings.Port);

    protected override DbConnection CreateConnection(string connectionString) => new MySqlConnection(connectionString);

    public override Task<IReadOnlyList<string>> GetAvailableDatabaseNamesAsync(CancellationToken cancellationToken = default) =>
        QueryDatabaseNamesAsync(string.Empty, "show databases;", cancellationToken);

    public override string BuildConnectionString(string? databaseName, SshTunnelEndpoint? tunnel = null)
    {
        // VerifyCA does not compare the host name, so it still applies to the certificate seen through a tunnel.
        var sslMode = ConnectionSettings.Encrypt
            ? ConnectionSettings.TrustServerCertificate
                ? MySqlSslMode.Required
                : MySqlSslMode.VerifyCA
            : MySqlSslMode.None;

        var connectionStringBuilder = new MySqlConnectionStringBuilder
        {
            Server = tunnel?.LocalHost ?? ConnectionSettings.Server,
            Database = databaseName,
            UserID = ConnectionSettings.User,
            Password = ConnectionSettings.Password,
            Port = tunnel is null ? ConnectionSettings.Port : (uint)tunnel.LocalPort,
            SslMode = sslMode,
            AllowPublicKeyRetrieval = true
        };

        return connectionStringBuilder.ConnectionString;
    }
}
