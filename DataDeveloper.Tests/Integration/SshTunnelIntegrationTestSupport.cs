using DataDeveloper.Data;
using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Services;
using DataDeveloper.Data.Services.Ssh;
using DataDeveloper.Interfaces;
using DataDeveloper.Services;
using Microsoft.Extensions.DependencyInjection;
using Renci.SshNet;
using Xunit;

namespace DataDeveloper.Tests.Integration;

/// <summary>
/// The tunnel tests replace the global database services with ones that have a tunnel service, so nothing else may run
/// at the same time.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SshTunnelIntegrationCollection : ICollectionFixture<SshTunnelIntegrationFixture>
{
    public const string Name = "SSH tunnel integration";
}

public enum SshTestCredential
{
    Password,
    RsaKey,
    Ed25519KeyWithPassphrase
}

/// <summary>
/// Access to the SSH server of the integration compose file. The key pairs are created inside it on each run, so no
/// private key is kept in the repository.
/// </summary>
public sealed class SshTunnelIntegrationFixture : IAsyncLifetime
{
    public const string Host = "127.0.0.1";
    public const int Port = 2222;
    public const string User = "tunnel";
    public const string Password = "tunnel-password";
    public const string Passphrase = "key-passphrase";

    private readonly string _keyDirectory =
        Path.Combine(Path.GetTempPath(), "DataDeveloperIntegration", $"ssh-{Guid.NewGuid():N}");

    public string RsaKeyPath => Path.Combine(_keyDirectory, "id_rsa");
    public string Ed25519KeyPath => Path.Combine(_keyDirectory, "id_ed25519");

    public async ValueTask InitializeAsync()
    {
        if (!DatabaseIntegrationTestSupport.ShouldRunIntegrationTests())
            return;

        Directory.CreateDirectory(_keyDirectory);

        using var client = new SshClient(Host, Port, User, Password);
        await client.ConnectAsync(CancellationToken.None);

        await File.WriteAllTextAsync(RsaKeyPath, CreateAuthorizedKey(client, "rsa", string.Empty));
        await File.WriteAllTextAsync(Ed25519KeyPath, CreateAuthorizedKey(client, "ed25519", Passphrase));
    }

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_keyDirectory))
            Directory.Delete(_keyDirectory, recursive: true);

        return ValueTask.CompletedTask;
    }

    /// <summary>Tunnel settings that authenticate in the given way.</summary>
    public void Configure(SshTunnelSettings tunnel, SshTestCredential credential)
    {
        tunnel.Enabled = true;
        tunnel.Host = Host;
        tunnel.Port = Port;
        tunnel.User = User;

        switch (credential)
        {
            case SshTestCredential.Password:
                tunnel.AuthenticationMethod = SshAuthenticationMethod.Password;
                tunnel.Password = Password;
                break;
            case SshTestCredential.RsaKey:
                tunnel.AuthenticationMethod = SshAuthenticationMethod.PrivateKey;
                tunnel.PrivateKeyPath = RsaKeyPath;
                break;
            case SshTestCredential.Ed25519KeyWithPassphrase:
                tunnel.AuthenticationMethod = SshAuthenticationMethod.PrivateKey;
                tunnel.PrivateKeyPath = Ed25519KeyPath;
                tunnel.Passphrase = Passphrase;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(credential), credential, null);
        }
    }

    /// <summary>
    /// The seeded database as the SSH server sees it: by its compose service name, which does not resolve on the
    /// machine running the tests, so nothing can reach it without the tunnel.
    /// </summary>
    public ServerConnectionSettings CreateConnectionSettings(DatabaseType databaseType, SshTestCredential credential)
    {
        var settings = (ServerConnectionSettings)DatabaseIntegrationTestSupport.CreateConnectionSettings(databaseType);

        switch (settings)
        {
            case Data.Providers.SqlServer.SqlServerConnectionSettings sqlServer:
                (sqlServer.Server, sqlServer.Port) = ("sqlserver", 1433);
                break;
            case Data.Providers.MySql.MySqlConnectionSettings mySql:
                (mySql.Server, mySql.Port) = ("mysql", 3306);
                break;
            case Data.Providers.PostgresSql.PostgresConnectionSettings postgres:
                (postgres.Server, postgres.Port) = ("postgres", 5432);
                break;
            case Data.Providers.Oracle.OracleConnectionSettings oracle:
                (oracle.Server, oracle.Port) = ("oracle", 1521);
                break;
            default:
                throw new NotSupportedException($"No tunneled connection configured for {databaseType}.");
        }

        Configure(settings.SshTunnel, credential);
        return settings;
    }

    /// <summary>
    /// Installs database services backed by a real tunnel service that trusts the host keys the given answer accepts.
    /// </summary>
    public static SshTunnelService UseTunnelServices(bool trustHostKey = true)
    {
        var verifier = new SshKnownHostsVerifier(new MemoryHostKeyStore(), new FixedHostKeyPrompt(trustHostKey));
        var tunnelService = new SshTunnelService(new SshNetTunnelClientFactory(verifier), verifier);

        var services = new ServiceCollection();
        services.AddSingleton(new DatabaseProviderFactoryService(tunnelService));
        services.AddSingleton<IEventAggregatorService, EventAggregatorService>();
        DatabaseExtensionsMethods.SetServiceProvider(services.BuildServiceProvider());

        return tunnelService;
    }

    private static string CreateAuthorizedKey(SshClient client, string type, string passphrase)
    {
        var path = $"/tmp/{type}-{Guid.NewGuid():N}";
        using var command = client.RunCommand(
            $"set -e; umask 077; mkdir -p ~/.ssh; ssh-keygen -q -t {type} -N '{passphrase}' -f {path}; " +
            $"cat {path}.pub >> ~/.ssh/authorized_keys; cat {path}; rm {path} {path}.pub");

        return command.ExitStatus == 0
            ? command.Result
            : throw new InvalidOperationException($"Could not create the {type} test key. {command.Error}");
    }

    private sealed class MemoryHostKeyStore : ISshHostKeyStore
    {
        private readonly Dictionary<(string, int), SshHostKey> _keys = new();

        public SshHostKey? Find(string host, int port) => _keys.GetValueOrDefault((host, port));
        public void Save(SshHostKey hostKey) => _keys[(hostKey.Host, hostKey.Port)] = hostKey;
        public void Remove(string host, int port) => _keys.Remove((host, port));
    }

    private sealed class FixedHostKeyPrompt(bool answer) : ISshHostKeyPrompt
    {
        public Task<bool> ConfirmNewHostKeyAsync(SshHostKey presented) => Task.FromResult(answer);

        public Task<bool> ConfirmForgetHostKeyAsync(SshHostKey saved, SshHostKey presented) => Task.FromResult(false);
    }
}
