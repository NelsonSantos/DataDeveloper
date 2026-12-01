using System.Data.Common;
using System.Reactive.Threading.Tasks;
using Avalonia.Headless.XUnit;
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
using DataDeveloper.Interfaces;
using DataDeveloper.Services;
using DataDeveloper.ViewModels;
using Xunit;

namespace DataDeveloper.Tests;

public partial class ConnectionSelectorViewModelTests
{
    private const int SshTunnelTab = 1;

    private sealed class FailingDatabaseProvider(Exception? namesFailure = null, string? testFailure = null) : IDatabaseProvider
    {
        public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<TestConnectionResult> TestConnectionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TestConnectionResult(false, testFailure ?? string.Empty));
        public Task<IReadOnlyList<string>> GetAvailableDatabaseNamesAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<IReadOnlyList<string>>(namesFailure ?? new NotSupportedException());
    }

    private sealed class TunnelSecretStore : ISecretStore
    {
        public Dictionary<string, string> Secrets { get; } = new();
        public bool IsAvailable => true;
        public string? UnavailableReason => null;

        public Task SaveAsync(string key, string secret)
        {
            Secrets[key] = secret;
            return Task.CompletedTask;
        }

        public Task<string?> GetAsync(string key) =>
            Task.FromResult(Secrets.TryGetValue(key, out var secret) ? secret : null);

        public Task DeleteAsync(string key)
        {
            Secrets.Remove(key);
            return Task.CompletedTask;
        }
    }

    public static TheoryData<DatabaseType> TunnelProviders => new()
    {
        DatabaseType.SqlServer,
        DatabaseType.PostgresSql,
        DatabaseType.MySql,
        DatabaseType.Oracle
    };

    private static ServerConnectionSettings CreateTunneledConnection(DatabaseType databaseType = DatabaseType.PostgresSql)
    {
        ServerConnectionSettings connection = databaseType switch
        {
            DatabaseType.SqlServer => new SqlServerConnectionSettings { Server = "db.internal", Port = 1433 },
            DatabaseType.PostgresSql => new PostgresConnectionSettings { Server = "db.internal", Port = 5432 },
            DatabaseType.MySql => new MySqlConnectionSettings { Server = "db.internal", Port = 3306 },
            DatabaseType.Oracle => new OracleConnectionSettings { Server = "db.internal", Port = 1521 },
            _ => throw new NotSupportedException()
        };

        connection.Id = Guid.NewGuid();
        connection.Name = databaseType.ToString();
        connection.DatabaseType = databaseType;
        connection.SshTunnel.Enabled = true;
        connection.SshTunnel.Host = "bastion.example";
        connection.SshTunnel.User = "tunnel";
        connection.SshTunnel.Password = "ssh-password";
        return connection;
    }

    private static ConnectionSelectorViewModel CreateTunnelViewModel(
        IConnectionSettingsRepository repository,
        FakeDialogService dialogService,
        DatabaseProviderFactoryService? factory = null) =>
        new(
            repository,
            new FakeConnectionGroupRepository(),
            new FakeConnectionGroupDialogService(),
            new FakeConnectionExportService(),
            new FakeConnectionImportService(),
            new FakeExportConnectionsOptionsDialogService(),
            factory ?? new DatabaseProviderFactoryService(),
            new InMemorySecretStore(),
            dialogService);

    [Theory]
    [MemberData(nameof(TunnelProviders))]
    public void SshTunnel_IsOfferedForServerConnections(DatabaseType databaseType)
    {
        var connection = CreateTunneledConnection(databaseType);
        var viewModel = CreateTunnelViewModel(new FakeConnectionSettingsRepository(), new FakeDialogService());

        viewModel.SelectedConnection = connection;

        Assert.True(viewModel.ShowsSshTunnel);
        Assert.Same(connection.SshTunnel, viewModel.SelectedSshTunnel);
        Assert.Equal(databaseType == DatabaseType.SqlServer, viewModel.ShowsNamedInstanceTunnelHint);
    }

    [Fact]
    public void SshTunnel_IsHiddenForSqLite_AndItsTabIsLeft()
    {
        var viewModel = CreateTunnelViewModel(new FakeConnectionSettingsRepository(), new FakeDialogService());
        viewModel.SelectedConnection = CreateTunneledConnection();
        viewModel.SelectedEditorTabIndex = SshTunnelTab;

        viewModel.SelectedConnection = new SqLiteConnectionSettings { DatabaseType = DatabaseType.SqLite };

        Assert.False(viewModel.ShowsSshTunnel);
        Assert.Null(viewModel.SelectedSshTunnel);
        Assert.Equal(0, viewModel.SelectedEditorTabIndex);
    }

    [Fact]
    public void SshAuthenticationMethod_ChangesTheVisibleFields()
    {
        var connection = CreateTunneledConnection();
        var viewModel = CreateTunnelViewModel(new FakeConnectionSettingsRepository(), new FakeDialogService());
        viewModel.SelectedConnection = connection;
        var changed = new List<string?>();
        viewModel.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.True(viewModel.UsesSshPassword);
        Assert.False(viewModel.UsesSshPrivateKey);

        viewModel.SelectedSshAuthenticationOption = viewModel.SshAuthenticationModes
            .Single(option => option.Value == SshAuthenticationMethod.PrivateKey);

        Assert.Equal(SshAuthenticationMethod.PrivateKey, connection.SshTunnel.AuthenticationMethod);
        Assert.False(viewModel.UsesSshPassword);
        Assert.True(viewModel.UsesSshPrivateKey);
        Assert.Contains(nameof(viewModel.UsesSshPassword), changed);
        Assert.Contains(nameof(viewModel.UsesSshPrivateKey), changed);
    }

    [Fact]
    public void SshSecretWatermarks_TellThatASecretIsSaved()
    {
        var connection = CreateTunneledConnection();
        connection.SshTunnel.PasswordCredentialId = Guid.NewGuid();
        connection.SshTunnel.PassphraseCredentialId = Guid.NewGuid();
        var viewModel = CreateTunnelViewModel(new FakeConnectionSettingsRepository(), new FakeDialogService());
        viewModel.SelectedConnection = connection;

        Assert.StartsWith("(saved", viewModel.SshPasswordWatermark);
        Assert.StartsWith("(saved", viewModel.SshPassphraseWatermark);

        connection.SshTunnel.AreSecretsLoaded = true;

        Assert.Empty(viewModel.SshPasswordWatermark);
        Assert.DoesNotContain("saved", viewModel.SshPassphraseWatermark);
    }

    [AvaloniaFact]
    public async Task SelectPrivateKeyFileCommand_FillsThePath()
    {
        var dialogService = new FakeDialogService { OpenPrivateKeyFileResult = "/home/me/.ssh/id_ed25519" };
        var connection = CreateTunneledConnection();
        var viewModel = CreateTunnelViewModel(new FakeConnectionSettingsRepository(), dialogService);
        viewModel.SelectedConnection = connection;
        viewModel.IsEditing = true;

        await viewModel.SelectPrivateKeyFileCommand.Execute().ToTask();

        Assert.Equal("/home/me/.ssh/id_ed25519", connection.SshTunnel.PrivateKeyPath);
    }

    public static TheoryData<string, Action<ServerConnectionSettings>> InvalidTunnels => new()
    {
        { "SSH host", c => c.SshTunnel.Host = " " },
        { "SSH port", c => c.SshTunnel.Port = 0 },
        { "SSH user", c => c.SshTunnel.User = string.Empty },
        { "SSH password", c => c.SshTunnel.Password = string.Empty },
        { "private key file", c => c.SshTunnel.AuthenticationMethod = SshAuthenticationMethod.PrivateKey },
        { "database server", c => ((PostgresConnectionSettings)c).Server = string.Empty },
        { "database port", c => ((PostgresConnectionSettings)c).Port = 0 }
    };

    [AvaloniaTheory]
    [MemberData(nameof(InvalidTunnels))]
    public async Task ApplyCommand_RefusesAnIncompleteTunnel(string expected, Action<ServerConnectionSettings> spoil)
    {
        var repository = new FakeConnectionSettingsRepository();
        var dialogService = new FakeDialogService();
        var connection = CreateTunneledConnection();
        spoil(connection);
        var viewModel = CreateTunnelViewModel(repository, dialogService);
        viewModel.SelectedConnection = connection;
        viewModel.IsEditing = true;

        await viewModel.ApplyCommand.Execute(null!).ToTask();

        Assert.Null(repository.LastSavedConnection);
        Assert.True(viewModel.IsEditing);
        Assert.Equal(SshTunnelTab, viewModel.SelectedEditorTabIndex);
        var message = Assert.Single(dialogService.DialogMessages);
        Assert.StartsWith(SshTunnelException.MessagePrefix, message);
        Assert.Contains(expected, message);
    }

    [AvaloniaTheory]
    [InlineData(@"server\instance", false)]
    [InlineData(@"server\instance,1450", true)]
    public async Task ApplyCommand_RequiresTheExplicitPort_OfASqlServerNamedInstance(string server, bool isSaved)
    {
        var repository = new FakeConnectionSettingsRepository();
        var dialogService = new FakeDialogService();
        var connection = (SqlServerConnectionSettings)CreateTunneledConnection(DatabaseType.SqlServer);
        connection.Server = server;
        var viewModel = CreateTunnelViewModel(repository, dialogService);
        viewModel.SelectedConnection = connection;
        viewModel.IsEditing = true;

        await viewModel.ApplyCommand.Execute(null!).ToTask();

        Assert.Equal(isSaved, repository.LastSavedConnection is not null);
        if (!isSaved)
            Assert.Contains("explicit port", Assert.Single(dialogService.DialogMessages));
    }

    [AvaloniaFact]
    public async Task ApplyCommand_IgnoresTheFields_OfADisabledTunnel()
    {
        var repository = new FakeConnectionSettingsRepository();
        var dialogService = new FakeDialogService();
        var connection = CreateTunneledConnection();
        connection.SshTunnel.Enabled = false;
        connection.SshTunnel.Host = string.Empty;
        connection.SshTunnel.Passphrase = "kept";
        var viewModel = CreateTunnelViewModel(repository, dialogService);
        viewModel.SelectedConnection = connection;
        viewModel.IsEditing = true;

        await viewModel.ApplyCommand.Execute(null!).ToTask();

        Assert.Same(connection, repository.LastSavedConnection);
        Assert.Equal("ssh-password", connection.SshTunnel.Password);
        Assert.Equal("kept", connection.SshTunnel.Passphrase);
        Assert.Empty(dialogService.DialogMessages);
    }

    [AvaloniaTheory]
    [MemberData(nameof(TunnelProviders))]
    public async Task ApplyCommand_SavesTheTunnel_AndOnlyTheSecretOfTheChosenMethod(DatabaseType databaseType)
    {
        var directory = Path.Combine(Path.GetTempPath(), "DataDeveloperTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var secretStore = new TunnelSecretStore();
            var repository = new SqliteConnectionSettingsRepository(Path.Combine(directory, "app.db"), secretStore);
            var connection = CreateTunneledConnection(databaseType);
            var viewModel = CreateTunnelViewModel(repository, new FakeDialogService());
            viewModel.SelectedConnection = connection;
            viewModel.IsEditing = true;
            await viewModel.ApplyCommand.Execute(null!).ToTask();
            Assert.Equal(["ssh-password"], secretStore.Secrets.Values);

            viewModel.IsEditing = true;
            connection.SshTunnel.AuthenticationMethod = SshAuthenticationMethod.PrivateKey;
            connection.SshTunnel.PrivateKeyPath = "/keys/id_ed25519";
            connection.SshTunnel.Passphrase = "key-passphrase";
            await viewModel.ApplyCommand.Execute(null!).ToTask();

            Assert.Equal(["key-passphrase"], secretStore.Secrets.Values);
            var loaded = Assert.IsAssignableFrom<ServerConnectionSettings>(Assert.Single(repository.LoadAll()));
            Assert.True(loaded.SshTunnel.Enabled);
            Assert.Equal("bastion.example", loaded.SshTunnel.Host);
            Assert.Equal("tunnel", loaded.SshTunnel.User);
            Assert.Equal(SshAuthenticationMethod.PrivateKey, loaded.SshTunnel.AuthenticationMethod);
            Assert.Equal("/keys/id_ed25519", loaded.SshTunnel.PrivateKeyPath);
            Assert.Null(loaded.SshTunnel.PasswordCredentialId);
            repository.LoadPassword(loaded);
            Assert.Equal("key-passphrase", loaded.SshTunnel.Passphrase);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task TestCommand_ChecksTheTunnelSettings_BeforeConnecting()
    {
        var dialogService = new FakeDialogService();
        var connection = CreateTunneledConnection();
        connection.SshTunnel.Host = string.Empty;
        var viewModel = CreateTunnelViewModel(new FakeConnectionSettingsRepository(), dialogService);
        viewModel.SelectedConnection = connection;

        await viewModel.TestCommand.Execute(null!).ToTask();

        Assert.Equal("SSH tunnel: the SSH host is required.", Assert.Single(dialogService.DialogMessages));
    }

    [AvaloniaFact]
    public async Task RefreshDatabaseNamesCommand_ChecksTheTunnelSettings_BeforeConnecting()
    {
        var dialogService = new FakeDialogService();
        var connection = CreateTunneledConnection();
        connection.SshTunnel.User = string.Empty;
        var viewModel = CreateTunnelViewModel(new FakeConnectionSettingsRepository(), dialogService);
        viewModel.SelectedConnection = connection;
        viewModel.IsEditing = true;

        await viewModel.RefreshDatabaseNamesCommand.Execute().ToTask();

        Assert.Equal("SSH tunnel: the SSH user is required.", Assert.Single(dialogService.DialogMessages));
    }

    [AvaloniaTheory]
    [InlineData("SSH tunnel: authentication failed.", "Could not open the SSH tunnel")]
    [InlineData("password authentication failed for user", "Could not connect to database")]
    public async Task TestCommand_TellsSshFailuresFromDatabaseOnes(string failure, string heading)
    {
        var dialogService = new FakeDialogService();
        var viewModel = CreateTunnelViewModel(
            new FakeConnectionSettingsRepository(),
            dialogService,
            new FakeDatabaseProviderFactoryService(new FailingDatabaseProvider(testFailure: failure)));
        viewModel.SelectedConnection = CreateTunneledConnection();

        await viewModel.TestCommand.Execute(null!).ToTask();

        var message = Assert.Single(dialogService.DialogMessages);
        Assert.StartsWith(heading, message);
        Assert.EndsWith(failure, message);
    }

    [AvaloniaTheory]
    [InlineData(true, "Could not open the SSH tunnel")]
    [InlineData(false, "Could not load databases")]
    public async Task RefreshDatabaseNamesCommand_TellsSshFailuresFromDatabaseOnes(bool isSshFailure, string heading)
    {
        Exception failure = isSshFailure
            ? new SshTunnelException(SshTunnelError.AuthenticationFailed, "authentication failed.")
            : new InvalidOperationException("login failed");
        var dialogService = new FakeDialogService();
        var viewModel = CreateTunnelViewModel(
            new FakeConnectionSettingsRepository(),
            dialogService,
            new FakeDatabaseProviderFactoryService(new FailingDatabaseProvider(namesFailure: failure)));
        viewModel.SelectedConnection = CreateTunneledConnection();
        viewModel.IsEditing = true;

        await viewModel.RefreshDatabaseNamesCommand.Execute().ToTask();

        var message = Assert.Single(dialogService.DialogMessages);
        Assert.StartsWith(heading, message);
        Assert.EndsWith(failure.Message, message);
    }
}
