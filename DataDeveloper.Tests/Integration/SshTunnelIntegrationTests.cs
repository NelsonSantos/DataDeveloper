using DataDeveloper.Data;
using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Models;
using Xunit;

namespace DataDeveloper.Tests.Integration;

[Collection(SshTunnelIntegrationCollection.Name)]
public class SshTunnelIntegrationTests
{
    private static readonly TimeSpan IntegrationTimeout = TimeSpan.FromSeconds(60);

    private readonly SshTunnelIntegrationFixture _fixture;

    public SshTunnelIntegrationTests(SshTunnelIntegrationFixture fixture)
    {
        _fixture = fixture;
    }

    private static readonly DatabaseType[] ServerDatabaseTypes =
        [DatabaseType.SqlServer, DatabaseType.MySql, DatabaseType.PostgresSql, DatabaseType.Oracle];

    public static IEnumerable<object[]> ProvidersAndCredentials() =>
        from databaseType in ServerDatabaseTypes
        from credential in Enum.GetValues<SshTestCredential>()
        select new object[] { databaseType, credential };

    public static IEnumerable<object[]> Providers() => ServerDatabaseTypes.Select(type => new object[] { type });

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(ProvidersAndCredentials))]
    public async Task Provider_WorksThroughTheTunnel(DatabaseType databaseType, SshTestCredential credential)
    {
        if (!DatabaseIntegrationTestSupport.ShouldRunIntegrationTests())
            return;

        using var tunnelService = SshTunnelIntegrationFixture.UseTunnelServices();
        var settings = _fixture.CreateConnectionSettings(databaseType, credential);

        var test = await DatabaseIntegrationTestSupport.WithTimeout(
            settings.GetDatabaseProvider().TestConnectionAsync(), IntegrationTimeout, $"{databaseType} test connection");
        Assert.True(test.Success, test.ResultMessage);

        var scalar = await DatabaseIntegrationTestSupport.WithTimeout(
            DatabaseIntegrationTestSupport.ExecuteScalarIntAsync(
                settings, DatabaseIntegrationTestSupport.GetSmokeTestQuery(databaseType)),
            IntegrationTimeout,
            $"{databaseType} query");
        Assert.Equal(1, scalar);

        var explorer = settings.GetSchemaExplorer();
        await DatabaseIntegrationTestSupport.WithTimeout(
            explorer.InitializeSchemaNode(), IntegrationTimeout, $"{databaseType} schema");
        var tables = Assert.Single(explorer.RootConnections).Children.Single(node => node.NodeType == NodeType.Tables);
        await DatabaseIntegrationTestSupport.WithTimeout(
            explorer.LoadNodeAsync(tables), IntegrationTimeout, $"{databaseType} tables");
        Assert.Contains(tables.Children, node => string.Equals(node.Name, "customers", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A tunnel closes when its last connection does; the next one has to work all the same.</summary>
    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(Providers))]
    public async Task Provider_ReconnectsAfterTheTunnelClosed(DatabaseType databaseType)
    {
        if (!DatabaseIntegrationTestSupport.ShouldRunIntegrationTests())
            return;

        using var tunnelService = SshTunnelIntegrationFixture.UseTunnelServices();
        var settings = _fixture.CreateConnectionSettings(databaseType, SshTestCredential.Password);
        var query = DatabaseIntegrationTestSupport.GetSmokeTestQuery(databaseType);

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var scalar = await DatabaseIntegrationTestSupport.WithTimeout(
                DatabaseIntegrationTestSupport.ExecuteScalarIntAsync(settings, query),
                IntegrationTimeout,
                $"{databaseType} query {attempt + 1}");

            Assert.Equal(1, scalar);
        }
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(DatabaseType.SqlServer)]
    [InlineData(DatabaseType.MySql)]
    [InlineData(DatabaseType.PostgresSql)]
    public async Task Provider_ListsDatabasesThroughTheTunnel(DatabaseType databaseType)
    {
        if (!DatabaseIntegrationTestSupport.ShouldRunIntegrationTests())
            return;

        using var tunnelService = SshTunnelIntegrationFixture.UseTunnelServices();
        var settings = _fixture.CreateConnectionSettings(databaseType, SshTestCredential.RsaKey);

        var names = await DatabaseIntegrationTestSupport.WithTimeout(
            settings.GetDatabaseProvider().GetAvailableDatabaseNamesAsync(),
            IntegrationTimeout,
            $"{databaseType} database list");

        Assert.Contains(
            databaseType == DatabaseType.SqlServer ? "DataDeveloperIntegration" : "datadeveloper", names);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(Providers))]
    public async Task Provider_TellsADatabaseFailureFromATunnelFailure(DatabaseType databaseType)
    {
        if (!DatabaseIntegrationTestSupport.ShouldRunIntegrationTests())
            return;

        using var tunnelService = SshTunnelIntegrationFixture.UseTunnelServices();
        var settings = _fixture.CreateConnectionSettings(databaseType, SshTestCredential.Password);
        settings.Password = "not-the-password";

        var test = await DatabaseIntegrationTestSupport.WithTimeout(
            settings.GetDatabaseProvider().TestConnectionAsync(), IntegrationTimeout, $"{databaseType} test connection");

        Assert.False(test.Success);
        Assert.StartsWith("The SSH tunnel is open, but the database connection through it failed.", test.ResultMessage);
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(SshTestCredential.Password, "authentication failed for user tunnel")]
    [InlineData(SshTestCredential.Ed25519KeyWithPassphrase, "could not read the private key")]
    public async Task Tunnel_RejectsAWrongSecret(SshTestCredential credential, string expected)
    {
        if (!DatabaseIntegrationTestSupport.ShouldRunIntegrationTests())
            return;

        using var tunnelService = SshTunnelIntegrationFixture.UseTunnelServices();
        var settings = _fixture.CreateConnectionSettings(DatabaseType.MySql, credential);
        settings.SshTunnel.Password = "not-the-password";
        settings.SshTunnel.Passphrase = "not-the-passphrase";

        var test = await DatabaseIntegrationTestSupport.WithTimeout(
            settings.GetDatabaseProvider().TestConnectionAsync(), IntegrationTimeout, "test connection");

        Assert.False(test.Success);
        Assert.StartsWith("SSH tunnel: ", test.ResultMessage);
        Assert.Contains(expected, test.ResultMessage);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Tunnel_IsNotOpenedForAnUnacceptedHostKey()
    {
        if (!DatabaseIntegrationTestSupport.ShouldRunIntegrationTests())
            return;

        using var tunnelService = SshTunnelIntegrationFixture.UseTunnelServices(trustHostKey: false);
        var settings = _fixture.CreateConnectionSettings(DatabaseType.MySql, SshTestCredential.Password);

        var test = await DatabaseIntegrationTestSupport.WithTimeout(
            settings.GetDatabaseProvider().TestConnectionAsync(), IntegrationTimeout, "test connection");

        Assert.False(test.Success);
        Assert.Contains("was not accepted", test.ResultMessage);
    }
}
