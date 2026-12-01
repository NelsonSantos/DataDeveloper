using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Interfaces;
using DataDeveloper.Data.Providers.Oracle;
using DataDeveloper.Data.Providers.MySql;
using DataDeveloper.Data.Providers.PostgresSql;
using DataDeveloper.Data.Providers.SqLite;
using DataDeveloper.Data.Providers.SqlServer;
using DataDeveloper.Data.Services.Ssh;

namespace DataDeveloper.Data.Services;

public class DatabaseProviderFactoryService
{
    private readonly ISshTunnelService? _tunnelService;

    public DatabaseProviderFactoryService(ISshTunnelService? tunnelService = null)
    {
        _tunnelService = tunnelService;
    }

    public virtual IDatabaseProvider GetDatabaseProvider(IConnectionSettings connectionSettings)
    {
        return connectionSettings.DatabaseType switch
        {
            DatabaseType.SqlServer => new SqlServerDatabaseProvider((SqlServerConnectionSettings)connectionSettings, _tunnelService),
            DatabaseType.Oracle => new OracleDatabaseProvider((OracleConnectionSettings)connectionSettings, _tunnelService),
            DatabaseType.PostgresSql => new PostgresDatabaseProvider((PostgresConnectionSettings)connectionSettings, _tunnelService),
            DatabaseType.MySql => new MySqlDatabaseProvider((MySqlConnectionSettings)connectionSettings, _tunnelService),
            DatabaseType.SqLite => new SqLiteDatabaseProvider((SqLiteConnectionSettings)connectionSettings),
            _ => throw new NotImplementedException($"Database type {connectionSettings.DatabaseType} is not implemented")
        };
    }

    public ISchemaExplorer GetSchemaExplorer(IConnectionSettings connectionSettings)
    {
        var provider = GetDatabaseProvider(connectionSettings);
        return new SchemaExplorer(provider, connectionSettings);
    }

    public IStatementExecutor GetStatementExecutor(IConnectionSettings connectionSettings)
    {
        return new StatementExecutor(connectionSettings);
    }

    public IProviderSqlAnalyzer GetSqlAnalyzer(IConnectionSettings connectionSettings)
    {
        return ProviderSqlAnalyzer.Create(connectionSettings.DatabaseType);
    }
}
