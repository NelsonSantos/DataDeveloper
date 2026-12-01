using System.Data.Common;
using DataDeveloper.Data.Services;
using DataDeveloper.Data.Services.Ssh;
using Microsoft.Data.Sqlite;

namespace DataDeveloper.Data.Providers.SqLite;

public class SqLiteDatabaseProvider : DatabaseProviderBase<SqLiteConnectionSettings>
{
    public SqLiteDatabaseProvider(SqLiteConnectionSettings connectionSettings)
        : base(connectionSettings)
    {
    }

    protected override string? DefaultDatabaseName => ConnectionSettings.Database;

    protected override DbConnection CreateConnection(string connectionString) => new SqliteConnection(connectionString);

    public override string BuildConnectionString(string? databaseName, SshTunnelEndpoint? tunnel = null)
    {
        var connectionStringBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = databaseName
        };

        return connectionStringBuilder.ConnectionString;
    }
}
