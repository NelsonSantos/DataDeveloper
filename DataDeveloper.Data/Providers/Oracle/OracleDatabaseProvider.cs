using System.Data.Common;
using DataDeveloper.Data.Services;
using DataDeveloper.Data.Services.Ssh;
using Oracle.ManagedDataAccess.Client;

namespace DataDeveloper.Data.Providers.Oracle;

public class OracleDatabaseProvider : DatabaseProviderBase<OracleConnectionSettings>
{
    public OracleDatabaseProvider(OracleConnectionSettings connectionSettings, ISshTunnelService? tunnelService = null)
        : base(connectionSettings, tunnelService)
    {
    }

    protected override string? DefaultDatabaseName => ConnectionSettings.Database;

    protected override (string Host, int Port) GetTunnelTarget() => (ConnectionSettings.Server, ConnectionSettings.Port);

    protected override DbConnection CreateConnection(string connectionString) => new OracleConnection(connectionString);

    public override string BuildConnectionString(string? databaseName, SshTunnelEndpoint? tunnel = null)
    {
        var host = tunnel?.LocalHost ?? ConnectionSettings.Server;
        var port = tunnel?.LocalPort ?? ConnectionSettings.Port;

        var connectionStringBuilder = new OracleConnectionStringBuilder
        {
            UserID = ConnectionSettings.User,
            Password = ConnectionSettings.Password,
            DataSource = $"{host}:{port}/{databaseName}"
        };

        return connectionStringBuilder.ConnectionString;
    }
}
