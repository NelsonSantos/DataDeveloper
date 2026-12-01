using System.Text.Json;
using System.Text.Json.Serialization;
using DataDeveloper.Data.Enums;
using DataDeveloper.Data.JsonConverters;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Providers.MySql;
using DataDeveloper.Data.Providers.Oracle;
using DataDeveloper.Data.Providers.PostgresSql;
using DataDeveloper.Data.Providers.SqLite;
using DataDeveloper.Data.Providers.SqlServer;
using DataDeveloper.Interfaces;
using DataDeveloper.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DataDeveloper.Tests;

public class SshTunnelSettingsPersistenceTests : IDisposable
{
    private sealed class RecordingSecretStore : ISecretStore
    {
        public Dictionary<string, string> Secrets { get; } = new();
        public bool IsAvailable { get; set; } = true;
        public string? UnavailableReason => "Secure storage unavailable for tests.";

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

    public static TheoryData<DatabaseType> ServerProviders => new()
    {
        DatabaseType.SqlServer,
        DatabaseType.PostgresSql,
        DatabaseType.MySql,
        DatabaseType.Oracle
    };

    private readonly string _tempDirectory;
    private readonly RecordingSecretStore _secretStore = new();

    public SshTunnelSettingsPersistenceTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "DataDeveloperTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);
    }

    private string DatabasePath => Path.Combine(_tempDirectory, "DataDeveloper.db");

    private SqliteConnectionSettingsRepository CreateRepository() => new(DatabasePath, _secretStore);

    private static ServerConnectionSettings CreateConnection(DatabaseType databaseType)
    {
        ServerConnectionSettings connection = databaseType switch
        {
            DatabaseType.SqlServer => new SqlServerConnectionSettings { Server = "db.internal", Database = "app" },
            DatabaseType.PostgresSql => new PostgresConnectionSettings { Server = "db.internal", Database = "app" },
            DatabaseType.MySql => new MySqlConnectionSettings { Server = "db.internal", Database = "app" },
            DatabaseType.Oracle => new OracleConnectionSettings { Server = "db.internal", Database = "xe" },
            _ => throw new NotSupportedException()
        };

        connection.Id = Guid.NewGuid();
        connection.Name = databaseType.ToString();
        connection.DatabaseType = databaseType;
        connection.User = "dbuser";
        connection.SshTunnel = new SshTunnelSettings
        {
            Enabled = true,
            Host = "bastion.example",
            Port = 2222,
            User = "tunnel",
            AuthenticationMethod = SshAuthenticationMethod.PrivateKey,
            PrivateKeyPath = "/keys/id_ed25519",
            Password = "ssh-password",
            Passphrase = "key-passphrase"
        };
        return connection;
    }

    private ServerConnectionSettings LoadSingle(SqliteConnectionSettingsRepository repository) =>
        Assert.IsAssignableFrom<ServerConnectionSettings>(Assert.Single(repository.LoadAll()));

    private static void AssertSameTunnel(SshTunnelSettings expected, SshTunnelSettings actual)
    {
        Assert.Equal(expected.Enabled, actual.Enabled);
        Assert.Equal(expected.Host, actual.Host);
        Assert.Equal(expected.Port, actual.Port);
        Assert.Equal(expected.User, actual.User);
        Assert.Equal(expected.AuthenticationMethod, actual.AuthenticationMethod);
        Assert.Equal(expected.PrivateKeyPath, actual.PrivateKeyPath);
    }

    [Theory]
    [MemberData(nameof(ServerProviders))]
    public void Save_RoundTripsTunnel_AndReadsSecretsOnlyOnDemand(DatabaseType databaseType)
    {
        var repository = CreateRepository();
        var connection = CreateConnection(databaseType);

        repository.Save(connection);
        var loaded = LoadSingle(repository);

        AssertSameTunnel(connection.SshTunnel, loaded.SshTunnel);
        Assert.Equal(string.Empty, loaded.SshTunnel.Password);
        Assert.Equal(string.Empty, loaded.SshTunnel.Passphrase);

        repository.LoadPassword(loaded);

        Assert.Equal("ssh-password", loaded.SshTunnel.Password);
        Assert.Equal("key-passphrase", loaded.SshTunnel.Passphrase);
    }

    [Theory]
    [MemberData(nameof(ServerProviders))]
    public void SaveAll_RoundTripsTunnelAndSecrets(DatabaseType databaseType)
    {
        var repository = CreateRepository();
        var connection = CreateConnection(databaseType);

        repository.SaveAll([connection]);
        var loaded = LoadSingle(repository);
        repository.LoadPassword(loaded);

        AssertSameTunnel(connection.SshTunnel, loaded.SshTunnel);
        Assert.Equal("ssh-password", loaded.SshTunnel.Password);
        Assert.Equal("key-passphrase", loaded.SshTunnel.Passphrase);
    }

    [Fact]
    public void Save_NeverWritesSshSecretsToTheDatabaseFile()
    {
        CreateRepository().Save(CreateConnection(DatabaseType.PostgresSql));
        SqliteConnection.ClearAllPools();

        var content = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(DatabasePath));

        Assert.Contains("bastion.example", content);
        Assert.DoesNotContain("ssh-password", content);
        Assert.DoesNotContain("key-passphrase", content);
    }

    [Fact]
    public void Save_KeepsStoredSecrets_WhenTheyWereNotLoaded()
    {
        var repository = CreateRepository();
        repository.Save(CreateConnection(DatabaseType.PostgresSql));

        var loaded = LoadSingle(repository);
        loaded.Name = "Renamed";
        repository.Save(loaded);

        var reloaded = LoadSingle(repository);
        repository.LoadPassword(reloaded);
        Assert.Equal("ssh-password", reloaded.SshTunnel.Password);
        Assert.Equal("key-passphrase", reloaded.SshTunnel.Passphrase);

        // The instance saved without loading must still be able to read them.
        repository.LoadPassword(loaded);
        Assert.Equal("ssh-password", loaded.SshTunnel.Password);
    }

    [Fact]
    public void Save_UpdatesChangedSecrets_AndRemovesClearedOnes()
    {
        var repository = CreateRepository();
        var connection = CreateConnection(DatabaseType.MySql);
        repository.Save(connection);
        var passwordId = connection.SshTunnel.PasswordCredentialId!.Value.ToString();
        var passphraseId = connection.SshTunnel.PassphraseCredentialId!.Value.ToString();

        connection.SshTunnel.Password = "new-password";
        connection.SshTunnel.Passphrase = string.Empty;
        repository.Save(connection);

        Assert.Equal("new-password", _secretStore.Secrets[passwordId]);
        Assert.False(_secretStore.Secrets.ContainsKey(passphraseId));
        Assert.Null(LoadSingle(repository).SshTunnel.PassphraseCredentialId);
    }

    [Fact]
    public void Delete_RemovesSshSecrets_EvenWithoutLoadingThem()
    {
        var repository = CreateRepository();
        repository.Save(CreateConnection(DatabaseType.SqlServer));

        repository.Delete(LoadSingle(repository));

        Assert.Empty(_secretStore.Secrets);
        Assert.Empty(repository.LoadAll());
    }

    [Fact]
    public void Save_Throws_WhenSecretStoreIsUnavailable_AndSshPasswordIsProvided()
    {
        _secretStore.IsAvailable = false;
        var connection = CreateConnection(DatabaseType.PostgresSql);

        var exception = Assert.Throws<InvalidOperationException>(() => CreateRepository().Save(connection));

        Assert.Equal(_secretStore.UnavailableReason, exception.Message);
    }

    [Fact]
    public void Save_ConnectionWithoutTunnel_StoresNoSshSecrets()
    {
        var repository = CreateRepository();
        repository.Save(new PostgresConnectionSettings
        {
            Id = Guid.NewGuid(),
            Name = "Direct",
            DatabaseType = DatabaseType.PostgresSql
        });
        repository.Save(new SqLiteConnectionSettings
        {
            Id = Guid.NewGuid(),
            Name = "File",
            DatabaseType = DatabaseType.SqLite,
            Database = "/tmp/app.db"
        });

        var loaded = repository.LoadAll();

        var server = Assert.Single(loaded.OfType<ServerConnectionSettings>());
        Assert.False(server.SshTunnel.Enabled);
        Assert.Equal(SshTunnelSettings.DefaultPort, server.SshTunnel.Port);
        Assert.Empty(_secretStore.Secrets);
    }

    [Fact]
    public void LoadAll_AddsTunnelColumns_ToAnExistingDatabase()
    {
        using (var connection = new SqliteConnection($"Data Source={DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                                  create table app_connection
                                  (
                                      id text not null primary key,
                                      credential_id text null,
                                      name text not null,
                                      database_type integer not null,
                                      user_name text not null,
                                      encrypt integer not null,
                                      trust_server_certificate integer not null,
                                      allow_blank_password integer not null,
                                      server text not null,
                                      database_name text not null,
                                      port integer null,
                                      created_at text not null,
                                      updated_at text not null
                                  );
                                  insert into app_connection values
                                  ('11111111-1111-1111-1111-111111111111', null, 'Legacy', $type, 'u', 0, 0, 0,
                                   'db.local', 'app', 5432, '2026-04-08', '2026-04-08');
                                  """;
            command.Parameters.AddWithValue("$type", (int)DatabaseType.PostgresSql);
            command.ExecuteNonQuery();
        }

        var repository = CreateRepository();
        var loaded = LoadSingle(repository);

        Assert.False(loaded.SshTunnel.Enabled);
        Assert.Equal(string.Empty, loaded.SshTunnel.Host);
        Assert.Equal(SshTunnelSettings.DefaultPort, loaded.SshTunnel.Port);

        loaded.SshTunnel.Enabled = true;
        loaded.SshTunnel.Host = "bastion.example";
        repository.Save(loaded);

        Assert.Equal("bastion.example", LoadSingle(repository).SshTunnel.Host);
    }

    [Theory]
    [MemberData(nameof(ServerProviders))]
    public void JsonConverter_RoundTripsTunnel(DatabaseType databaseType)
    {
        var options = new JsonSerializerOptions
        {
            Converters = { new JsonStringEnumConverter(), new ConnectionSettingsConverter() }
        };
        var connection = CreateConnection(databaseType);

        var json = JsonSerializer.Serialize<ConnectionSettings>(connection, options);
        var deserialized = Assert.IsAssignableFrom<ServerConnectionSettings>(
            JsonSerializer.Deserialize<ConnectionSettings>(json, options));

        AssertSameTunnel(connection.SshTunnel, deserialized.SshTunnel);
    }

    [Theory]
    [MemberData(nameof(ServerProviders))]
    public async Task ExportAndImport_CarryTunnelAndSecrets_WhenPasswordsAreIncluded(DatabaseType databaseType)
    {
        var repository = CreateRepository();
        var connection = CreateConnection(databaseType);
        repository.Save(connection);
        var filePath = Path.Combine(_tempDirectory, "export.json");

        await new ConnectionExportService(repository).ExportAsync([LoadSingle(repository)], filePath, includePasswords: true);
        repository.Delete(LoadSingle(repository));
        await new ConnectionImportService(repository).ImportAsync(filePath);

        var imported = LoadSingle(repository);
        repository.LoadPassword(imported);
        AssertSameTunnel(connection.SshTunnel, imported.SshTunnel);
        Assert.Equal("ssh-password", imported.SshTunnel.Password);
        Assert.Equal("key-passphrase", imported.SshTunnel.Passphrase);
    }

    [Fact]
    public async Task Export_WithoutPasswords_OmitsSshSecrets_AndUsesTunnelFormatVersion()
    {
        var filePath = Path.Combine(_tempDirectory, "export.json");

        await new ConnectionExportService(CreateRepository())
            .ExportAsync([CreateConnection(DatabaseType.PostgresSql)], filePath, includePasswords: false);

        var json = await File.ReadAllTextAsync(filePath);
        Assert.DoesNotContain("ssh-password", json);
        Assert.DoesNotContain("key-passphrase", json);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(ConnectionExportFile.SshTunnelFormatVersion, document.RootElement.GetProperty("FormatVersion").GetInt32());
        Assert.Equal("bastion.example", document.RootElement.GetProperty("Connections")[0].GetProperty("SshTunnel").GetProperty("Host").GetString());
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDirectory))
            Directory.Delete(_tempDirectory, recursive: true);
    }
}
