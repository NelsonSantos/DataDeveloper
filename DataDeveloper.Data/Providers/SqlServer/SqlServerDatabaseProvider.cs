using System.Data;
using System.Data.Common;
using DataDeveloper.Data.Interfaces;
using DataDeveloper.Data.Services;
using DataDeveloper.Data.Services.Ssh;
using Microsoft.Data.SqlClient;

namespace DataDeveloper.Data.Providers.SqlServer;

public class SqlServerDatabaseProvider : DatabaseProviderBase<SqlServerConnectionSettings>
{
    public SqlServerDatabaseProvider(SqlServerConnectionSettings connectionSettings, ISshTunnelService? tunnelService = null)
        : base(connectionSettings, tunnelService)
    {
    }

    protected override string? DefaultDatabaseName => ConnectionSettings.Database;

    protected override DbConnection CreateConnection(string connectionString) => new SqlConnection(connectionString);

    public override Task<IReadOnlyList<string>> GetAvailableDatabaseNamesAsync(CancellationToken cancellationToken = default) =>
        QueryDatabaseNamesAsync(
            "master",
            """
            select name
            from sys.databases
            where state = 0
              and has_dbaccess(name) = 1
            order by name;
            """,
            cancellationToken);

    public override string BuildConnectionString(string? databaseName, SshTunnelEndpoint? tunnel = null)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = tunnel is null ? BuildDataSource() : $"tcp:{tunnel.LocalHost},{tunnel.LocalPort}",
            InitialCatalog = string.IsNullOrWhiteSpace(databaseName) ? "master" : databaseName,
            Encrypt = ConnectionSettings.Encrypt,
            TrustServerCertificate = ConnectionSettings.TrustServerCertificate
        };

        // The certificate names the real server, not the local end of the tunnel.
        if (tunnel is not null && !ConnectionSettings.TrustServerCertificate)
            builder.HostNameInCertificate = tunnel.RemoteHost;

        if (ConnectionSettings.AuthenticationMode == SqlServerAuthenticationMode.WindowsIntegrated)
        {
            builder.IntegratedSecurity = true;

            // Kerberos identifies the service by the real server too.
            if (tunnel is not null)
                builder.ServerSPN = $"MSSQLSvc/{tunnel.RemoteHost}:{tunnel.RemotePort}";
        }
        else
        {
            builder.UserID = ConnectionSettings.User;
            builder.Password = ConnectionSettings.Password;
        }

        return builder.ConnectionString;
    }

    /// <summary>
    /// A tunnel forwards one TCP host and port, so the server has to translate into that: named instances need the
    /// port in the server field ("server\instance,port"), and other protocols cannot be used.
    /// </summary>
    protected override (string Host, int Port) GetTunnelTarget()
    {
        var server = ConnectionSettings.Server.Trim();
        var port = ConnectionSettings.Port;

        if (server.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
            server = server["tcp:".Length..];
        else if (new[] { "np:", "lpc:", "admin:", "(localdb)" }.Any(prefix =>
                     server.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            throw InvalidTarget("only TCP servers can be reached through a tunnel.");

        var comma = server.IndexOf(',');
        if (comma >= 0)
        {
            if (!int.TryParse(server[(comma + 1)..].Trim(), out port))
                throw InvalidTarget("the port after the comma in the server field is not a number.");

            server = server[..comma].Trim();
        }

        var backslash = server.IndexOf('\\');
        if (backslash >= 0)
        {
            if (comma < 0)
            {
                throw InvalidTarget(
                    "a named instance needs an explicit port. Enter the server as server\\instance,port.");
            }

            server = server[..backslash];
        }

        if (server is "." || server.Equals("(local)", StringComparison.OrdinalIgnoreCase))
            server = "localhost";

        if (port <= 0)
            throw InvalidTarget("the database port is required.");

        return (server, port);
    }

    private static SshTunnelException InvalidTarget(string detail) => new(SshTunnelError.InvalidSettings, detail);

    private string BuildDataSource()
    {
        if (string.IsNullOrWhiteSpace(ConnectionSettings.Server))
            return ConnectionSettings.Server;

        if (ConnectionSettings.Server.Contains(",", StringComparison.Ordinal) ||
            ConnectionSettings.Server.Contains(":", StringComparison.Ordinal) ||
            ConnectionSettings.Server.Contains("\\", StringComparison.Ordinal))
        {
            return ConnectionSettings.Server;
        }

        return ConnectionSettings.Port > 0
            ? $"{ConnectionSettings.Server},{ConnectionSettings.Port}"
            : ConnectionSettings.Server;
    }
}
