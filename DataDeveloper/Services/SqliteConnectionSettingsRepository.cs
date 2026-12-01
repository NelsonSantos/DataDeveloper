using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using DataDeveloper.Core;
using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Providers.Oracle;
using DataDeveloper.Data.Providers.MySql;
using DataDeveloper.Data.Providers.PostgresSql;
using DataDeveloper.Data.Providers.SqLite;
using DataDeveloper.Data.Providers.SqlServer;
using DataDeveloper.Interfaces;
using Microsoft.Data.Sqlite;

namespace DataDeveloper.Services;

public class SqliteConnectionSettingsRepository : IConnectionSettingsRepository
{
    private const string DatabaseFolder = "state";
    private const string DatabaseFileName = "DataDeveloper.db";

    private readonly string _databasePath;
    private readonly ISecretStore _secretStore;
    private bool _isInitialized;

    public SqliteConnectionSettingsRepository(AppDataFileService fileService, ISecretStore secretStore)
        : this(fileService.GetFullPath(DatabaseFileName, DatabaseFolder), secretStore)
    {
    }

    public SqliteConnectionSettingsRepository(string databasePath, ISecretStore secretStore)
    {
        _databasePath = databasePath;
        _secretStore = secretStore;
    }

    public IReadOnlyList<ConnectionSettings> LoadAll()
    {
        EnsureInitialized();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
                              select
                                  id,
                                  credential_id,
                                  group_id,
                                  name,
                                  database_type,
                                  sql_server_authentication_mode,
                                  user_name,
                                  encrypt,
                                  trust_server_certificate,
                                  allow_blank_password,
                                  statement_timeout_seconds,
                                  dml_transaction_mode,
                                  server,
                                  database_name,
                                  port,
                                  ssh_enabled,
                                  ssh_host,
                                  ssh_port,
                                  ssh_user,
                                  ssh_authentication_method,
                                  ssh_private_key_path,
                                  ssh_password_credential_id,
                                  ssh_passphrase_credential_id
                              from app_connection
                              order by name;
                              """;

        using var reader = command.ExecuteReader();
        var connections = new List<ConnectionSettings>();
        while (reader.Read())
        {
            var databaseType = (DatabaseType)reader.GetInt32(reader.GetOrdinal("database_type"));
            var connectionSettings = CreateConnectionSettings(databaseType);

            connectionSettings.Id = Guid.Parse(reader.GetString(reader.GetOrdinal("id")));
            connectionSettings.CredentialId = TryGetGuid(reader, "credential_id");
            connectionSettings.GroupId = TryGetGuid(reader, "group_id");
            connectionSettings.Name = reader.GetString(reader.GetOrdinal("name"));
            connectionSettings.User = reader.GetString(reader.GetOrdinal("user_name"));
            connectionSettings.Password = string.Empty;
            connectionSettings.IsPasswordLoaded = false;
            connectionSettings.LoadedPasswordSnapshot = null;
            connectionSettings.Encrypt = reader.GetBoolean(reader.GetOrdinal("encrypt"));
            connectionSettings.TrustServerCertificate = reader.GetBoolean(reader.GetOrdinal("trust_server_certificate"));
            connectionSettings.AllowBlankPassword = reader.GetBoolean(reader.GetOrdinal("allow_blank_password"));
            connectionSettings.StatementTimeoutSeconds = reader.IsDBNull(reader.GetOrdinal("statement_timeout_seconds"))
                ? ConnectionSettings.DefaultStatementTimeoutSeconds
                : NormalizeStatementTimeout(reader.GetInt32(reader.GetOrdinal("statement_timeout_seconds")));
            connectionSettings.DmlTransactionMode = reader.IsDBNull(reader.GetOrdinal("dml_transaction_mode"))
                ? ConnectionSettings.GetDefaultDmlTransactionMode(databaseType)
                : (DmlTransactionMode)reader.GetInt32(reader.GetOrdinal("dml_transaction_mode"));

            switch (connectionSettings)
            {
                case SqlServerConnectionSettings sqlServer:
                    sqlServer.AuthenticationMode = reader.IsDBNull(reader.GetOrdinal("sql_server_authentication_mode"))
                        ? SqlServerAuthenticationMode.SqlLogin
                        : (SqlServerAuthenticationMode)reader.GetInt32(reader.GetOrdinal("sql_server_authentication_mode"));
                    sqlServer.Server = reader.GetString(reader.GetOrdinal("server"));
                    sqlServer.Database = reader.GetString(reader.GetOrdinal("database_name"));
                    sqlServer.Port = reader.IsDBNull(reader.GetOrdinal("port")) ? 1433 : Convert.ToInt32(reader.GetInt64(reader.GetOrdinal("port")));
                    break;
                case MySqlConnectionSettings mySql:
                    mySql.Server = reader.GetString(reader.GetOrdinal("server"));
                    mySql.Database = reader.GetString(reader.GetOrdinal("database_name"));
                    mySql.Port = reader.IsDBNull(reader.GetOrdinal("port")) ? 3306u : Convert.ToUInt32(reader.GetInt64(reader.GetOrdinal("port")));
                    break;
                case OracleConnectionSettings oracle:
                    oracle.Server = reader.GetString(reader.GetOrdinal("server"));
                    oracle.Database = reader.GetString(reader.GetOrdinal("database_name"));
                    oracle.Port = reader.IsDBNull(reader.GetOrdinal("port")) ? 1521 : Convert.ToInt32(reader.GetInt64(reader.GetOrdinal("port")));
                    break;
                case PostgresConnectionSettings postgres:
                    postgres.Server = reader.GetString(reader.GetOrdinal("server"));
                    postgres.Database = reader.GetString(reader.GetOrdinal("database_name"));
                    postgres.Port = reader.IsDBNull(reader.GetOrdinal("port")) ? 5432 : Convert.ToInt32(reader.GetInt64(reader.GetOrdinal("port")));
                    break;
                case SqLiteConnectionSettings sqLite:
                    sqLite.Database = reader.GetString(reader.GetOrdinal("database_name"));
                    break;
            }

            if (connectionSettings is ServerConnectionSettings server)
                ReadSshTunnel(reader, server.SshTunnel);

            connections.Add(connectionSettings);
        }

        return connections;
    }

    /// <summary>Reads the connection's secrets: the database password and, if any, the SSH ones.</summary>
    public void LoadPassword(ConnectionSettings connectionSettings)
    {
        ArgumentNullException.ThrowIfNull(connectionSettings);

        LoadDatabasePassword(connectionSettings);

        if (connectionSettings is ServerConnectionSettings server)
            LoadSshSecrets(server.SshTunnel);
    }

    private void LoadDatabasePassword(ConnectionSettings connectionSettings)
    {
        if (connectionSettings.IsPasswordLoaded)
            return;

        if (connectionSettings.CredentialId is null)
        {
            connectionSettings.IsPasswordLoaded = true;
            connectionSettings.LoadedPasswordSnapshot = connectionSettings.Password;
            return;
        }

        connectionSettings.Password = ResolvePassword(connectionSettings.CredentialId);
        connectionSettings.IsPasswordLoaded = true;
        connectionSettings.LoadedPasswordSnapshot = connectionSettings.Password;
    }

    private void LoadSshSecrets(SshTunnelSettings tunnel)
    {
        if (tunnel.AreSecretsLoaded)
            return;

        if (tunnel.PasswordCredentialId is not null)
            tunnel.Password = ResolvePassword(tunnel.PasswordCredentialId);

        if (tunnel.PassphraseCredentialId is not null)
            tunnel.Passphrase = ResolvePassword(tunnel.PassphraseCredentialId);

        tunnel.AreSecretsLoaded = true;
        tunnel.LoadedPasswordSnapshot = tunnel.Password;
        tunnel.LoadedPassphraseSnapshot = tunnel.Passphrase;
    }

    private static void SaveSshSecrets(ConnectionSettings connectionSettings, ISecretStore secretStore)
    {
        if (connectionSettings is not ServerConnectionSettings server)
            return;

        var tunnel = server.SshTunnel;
        tunnel.PasswordCredentialId = SaveSshSecret(
            secretStore, tunnel.Password, tunnel.PasswordCredentialId, tunnel.LoadedPasswordSnapshot, tunnel.AreSecretsLoaded);
        tunnel.PassphraseCredentialId = SaveSshSecret(
            secretStore, tunnel.Passphrase, tunnel.PassphraseCredentialId, tunnel.LoadedPassphraseSnapshot, tunnel.AreSecretsLoaded);

        // A secret that was never read is still only in the store, so it stays marked as not loaded.
        if (!tunnel.AreSecretsLoaded &&
            ((tunnel.PasswordCredentialId is not null && string.IsNullOrEmpty(tunnel.Password)) ||
             (tunnel.PassphraseCredentialId is not null && string.IsNullOrEmpty(tunnel.Passphrase))))
            return;

        tunnel.AreSecretsLoaded = true;
        tunnel.LoadedPasswordSnapshot = tunnel.Password;
        tunnel.LoadedPassphraseSnapshot = tunnel.Passphrase;
    }

    /// <summary>
    /// Writes a changed secret, or removes it when the user cleared it. Returns the credential id to persist.
    /// An empty value that was never loaded keeps the stored secret untouched.
    /// </summary>
    private static Guid? SaveSshSecret(ISecretStore secretStore, string? secret, Guid? credentialId, string? snapshot, bool isLoaded)
    {
        // Not IsNullOrWhiteSpace: a passphrase made of spaces is valid.
        if (!string.IsNullOrEmpty(secret))
        {
            if (credentialId is not null && string.Equals(secret, snapshot, StringComparison.Ordinal))
                return credentialId;

            if (!secretStore.IsAvailable)
                throw new InvalidOperationException(secretStore.UnavailableReason ?? "Secure credential storage is not available.");

            var id = credentialId ?? Guid.NewGuid();
            secretStore.SaveAsync(id.ToString(), secret).GetAwaiter().GetResult();
            return id;
        }

        if (credentialId is null || !isLoaded)
            return credentialId;

        secretStore.DeleteAsync(credentialId.Value.ToString()).GetAwaiter().GetResult();
        return null;
    }

    public void SaveAll(IEnumerable<ConnectionSettings> connections)
    {
        EnsureInitialized();

        using var connection = OpenConnection();
        SaveAll(connection, connections, _secretStore);
    }

    private static void SaveAll(SqliteConnection connection, IEnumerable<ConnectionSettings> connections, ISecretStore secretStore)
    {
        using var transaction = connection.BeginTransaction();

        using (var deleteCommand = connection.CreateCommand())
        {
            deleteCommand.Transaction = transaction;
            deleteCommand.CommandText = "delete from app_connection;";
            deleteCommand.ExecuteNonQuery();
        }

        foreach (var item in connections)
        {
            if (!string.IsNullOrWhiteSpace(item.Password))
            {
                if (!secretStore.IsAvailable)
                    throw new InvalidOperationException(secretStore.UnavailableReason ?? "Secure credential storage is not available.");

                item.CredentialId ??= Guid.NewGuid();
                secretStore.SaveAsync(item.CredentialId.Value.ToString(), item.Password).GetAwaiter().GetResult();
            }
            else if (item.CredentialId is not null)
            {
                secretStore.DeleteAsync(item.CredentialId.Value.ToString()).GetAwaiter().GetResult();
                item.CredentialId = null;
            }

            SaveSshSecrets(item, secretStore);

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                                  insert into app_connection
                                  (
                                      id,
                                      credential_id,
                                      group_id,
                                      name,
                                      database_type,
                                      sql_server_authentication_mode,
                                      user_name,
                                      encrypt,
                                      trust_server_certificate,
                                      allow_blank_password,
                                      statement_timeout_seconds,
                                      dml_transaction_mode,
                                      server,
                                      database_name,
                                      port,
                                      ssh_enabled,
                                      ssh_host,
                                      ssh_port,
                                      ssh_user,
                                      ssh_authentication_method,
                                      ssh_private_key_path,
                                      ssh_password_credential_id,
                                      ssh_passphrase_credential_id,
                                      created_at,
                                      updated_at
                                  )
                                  values
                                  (
                                      $id,
                                      $credentialId,
                                      $groupId,
                                      $name,
                                      $databaseType,
                                      $sqlServerAuthenticationMode,
                                      $userName,
                                      $encrypt,
                                      $trustServerCertificate,
                                      $allowBlankPassword,
                                      $statementTimeoutSeconds,
                                      $dmlTransactionMode,
                                      $server,
                                      $databaseName,
                                      $port,
                                      $sshEnabled,
                                      $sshHost,
                                      $sshPort,
                                      $sshUser,
                                      $sshAuthenticationMethod,
                                      $sshPrivateKeyPath,
                                      $sshPasswordCredentialId,
                                      $sshPassphraseCredentialId,
                                      $createdAt,
                                      $updatedAt
                                  );
                                  """;

            var now = DateTime.UtcNow.ToString("O");
            command.Parameters.AddWithValue("$id", item.Id == Guid.Empty ? Guid.NewGuid().ToString() : item.Id.ToString());
            command.Parameters.AddWithValue("$credentialId", item.CredentialId?.ToString() ?? (object)DBNull.Value);
            command.Parameters.AddWithValue("$groupId", item.GroupId?.ToString() ?? (object)DBNull.Value);
            command.Parameters.AddWithValue("$name", item.Name);
            command.Parameters.AddWithValue("$databaseType", (int)item.DatabaseType);
            command.Parameters.AddWithValue("$sqlServerAuthenticationMode", GetSqlServerAuthenticationMode(item));
            command.Parameters.AddWithValue("$userName", item.User);
            command.Parameters.AddWithValue("$encrypt", item.Encrypt ? 1 : 0);
            command.Parameters.AddWithValue("$trustServerCertificate", item.TrustServerCertificate ? 1 : 0);
            command.Parameters.AddWithValue("$allowBlankPassword", item.AllowBlankPassword ? 1 : 0);
            command.Parameters.AddWithValue("$statementTimeoutSeconds", NormalizeStatementTimeout(item.StatementTimeoutSeconds));
            command.Parameters.AddWithValue("$dmlTransactionMode", (int)item.DmlTransactionMode);
            command.Parameters.AddWithValue("$server", GetServer(item));
            command.Parameters.AddWithValue("$databaseName", GetDatabase(item));
            command.Parameters.AddWithValue("$port", GetPort(item));
            AddSshTunnelParameters(command, item);
            command.Parameters.AddWithValue("$createdAt", now);
            command.Parameters.AddWithValue("$updatedAt", now);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public void Save(ConnectionSettings connectionSettings)
    {
        ArgumentNullException.ThrowIfNull(connectionSettings);

        EnsureInitialized();

        if (!string.IsNullOrWhiteSpace(connectionSettings.Password))
        {
            if (connectionSettings.CredentialId is null ||
                !string.Equals(connectionSettings.Password, connectionSettings.LoadedPasswordSnapshot, StringComparison.Ordinal))
            {
                if (!_secretStore.IsAvailable)
                    throw new InvalidOperationException(_secretStore.UnavailableReason ?? "Secure credential storage is not available.");

                connectionSettings.CredentialId ??= Guid.NewGuid();
                _secretStore.SaveAsync(connectionSettings.CredentialId.Value.ToString(), connectionSettings.Password).GetAwaiter().GetResult();
            }

            connectionSettings.IsPasswordLoaded = true;
            connectionSettings.LoadedPasswordSnapshot = connectionSettings.Password;
        }
        else if (connectionSettings.CredentialId is not null && connectionSettings.IsPasswordLoaded)
        {
            _secretStore.DeleteAsync(connectionSettings.CredentialId.Value.ToString()).GetAwaiter().GetResult();
            connectionSettings.CredentialId = null;
            connectionSettings.LoadedPasswordSnapshot = string.Empty;
        }

        SaveSshSecrets(connectionSettings, _secretStore);

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
                              insert into app_connection
                              (
                                  id,
                                  credential_id,
                                  group_id,
                                  name,
                                  database_type,
                                  sql_server_authentication_mode,
                                  user_name,
                                  encrypt,
                                  trust_server_certificate,
                                  allow_blank_password,
                                  statement_timeout_seconds,
                                  dml_transaction_mode,
                                  server,
                                  database_name,
                                  port,
                                  ssh_enabled,
                                  ssh_host,
                                  ssh_port,
                                  ssh_user,
                                  ssh_authentication_method,
                                  ssh_private_key_path,
                                  ssh_password_credential_id,
                                  ssh_passphrase_credential_id,
                                  created_at,
                                  updated_at
                              )
                              values
                              (
                                  $id,
                                  $credentialId,
                                  $groupId,
                                  $name,
                                  $databaseType,
                                  $sqlServerAuthenticationMode,
                                  $userName,
                                  $encrypt,
                                  $trustServerCertificate,
                                  $allowBlankPassword,
                                  $statementTimeoutSeconds,
                                  $dmlTransactionMode,
                                  $server,
                                  $databaseName,
                                  $port,
                                  $sshEnabled,
                                  $sshHost,
                                  $sshPort,
                                  $sshUser,
                                  $sshAuthenticationMethod,
                                  $sshPrivateKeyPath,
                                  $sshPasswordCredentialId,
                                  $sshPassphraseCredentialId,
                                  $createdAt,
                                  $updatedAt
                              )
                              on conflict(id) do update set
                                  credential_id = excluded.credential_id,
                                  group_id = excluded.group_id,
                                  name = excluded.name,
                                  database_type = excluded.database_type,
                                  sql_server_authentication_mode = excluded.sql_server_authentication_mode,
                                  user_name = excluded.user_name,
                                  encrypt = excluded.encrypt,
                                  trust_server_certificate = excluded.trust_server_certificate,
                                  allow_blank_password = excluded.allow_blank_password,
                                  statement_timeout_seconds = excluded.statement_timeout_seconds,
                                  dml_transaction_mode = excluded.dml_transaction_mode,
                                  server = excluded.server,
                                  database_name = excluded.database_name,
                                  port = excluded.port,
                                  ssh_enabled = excluded.ssh_enabled,
                                  ssh_host = excluded.ssh_host,
                                  ssh_port = excluded.ssh_port,
                                  ssh_user = excluded.ssh_user,
                                  ssh_authentication_method = excluded.ssh_authentication_method,
                                  ssh_private_key_path = excluded.ssh_private_key_path,
                                  ssh_password_credential_id = excluded.ssh_password_credential_id,
                                  ssh_passphrase_credential_id = excluded.ssh_passphrase_credential_id,
                                  updated_at = excluded.updated_at;
                              """;

        var id = connectionSettings.Id == Guid.Empty ? Guid.NewGuid() : connectionSettings.Id;
        connectionSettings.Id = id;
        var now = DateTime.UtcNow.ToString("O");
        command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$credentialId", connectionSettings.CredentialId?.ToString() ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$groupId", connectionSettings.GroupId?.ToString() ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$name", connectionSettings.Name);
        command.Parameters.AddWithValue("$databaseType", (int)connectionSettings.DatabaseType);
        command.Parameters.AddWithValue("$sqlServerAuthenticationMode", GetSqlServerAuthenticationMode(connectionSettings));
        command.Parameters.AddWithValue("$userName", connectionSettings.User);
        command.Parameters.AddWithValue("$encrypt", connectionSettings.Encrypt ? 1 : 0);
        command.Parameters.AddWithValue("$trustServerCertificate", connectionSettings.TrustServerCertificate ? 1 : 0);
        command.Parameters.AddWithValue("$allowBlankPassword", connectionSettings.AllowBlankPassword ? 1 : 0);
        command.Parameters.AddWithValue("$statementTimeoutSeconds", NormalizeStatementTimeout(connectionSettings.StatementTimeoutSeconds));
        command.Parameters.AddWithValue("$dmlTransactionMode", (int)connectionSettings.DmlTransactionMode);
        command.Parameters.AddWithValue("$server", GetServer(connectionSettings));
        command.Parameters.AddWithValue("$databaseName", GetDatabase(connectionSettings));
        command.Parameters.AddWithValue("$port", GetPort(connectionSettings));
        AddSshTunnelParameters(command, connectionSettings);
        command.Parameters.AddWithValue("$createdAt", now);
        command.Parameters.AddWithValue("$updatedAt", now);
        command.ExecuteNonQuery();
    }

    public void Delete(ConnectionSettings connectionSettings)
    {
        ArgumentNullException.ThrowIfNull(connectionSettings);

        EnsureInitialized();

        if (connectionSettings.CredentialId is not null)
            _secretStore.DeleteAsync(connectionSettings.CredentialId.Value.ToString()).GetAwaiter().GetResult();

        if (connectionSettings is ServerConnectionSettings { SshTunnel: var tunnel })
        {
            if (tunnel.PasswordCredentialId is not null)
                _secretStore.DeleteAsync(tunnel.PasswordCredentialId.Value.ToString()).GetAwaiter().GetResult();

            if (tunnel.PassphraseCredentialId is not null)
                _secretStore.DeleteAsync(tunnel.PassphraseCredentialId.Value.ToString()).GetAwaiter().GetResult();
        }

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "delete from app_connection where id = $id;";
        command.Parameters.AddWithValue("$id", connectionSettings.Id.ToString());
        command.ExecuteNonQuery();
    }

    private void EnsureInitialized()
    {
        if (_isInitialized)
            return;

        var directory = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
                              create table if not exists app_connection
                              (
                                  id text not null primary key,
                                  credential_id text null,
                                  group_id text null,
                                  name text not null,
                                  database_type integer not null,
                                  sql_server_authentication_mode integer not null default 0,
                                  user_name text not null,
                                  encrypt integer not null,
                                  trust_server_certificate integer not null,
                                  allow_blank_password integer not null,
                                  statement_timeout_seconds integer not null default 60,
                                  dml_transaction_mode integer null,
                                  server text not null,
                                  database_name text not null,
                                  port integer null,
                                  ssh_enabled integer not null default 0,
                                  ssh_host text null,
                                  ssh_port integer null,
                                  ssh_user text null,
                                  ssh_authentication_method integer not null default 0,
                                  ssh_private_key_path text null,
                                  ssh_password_credential_id text null,
                                  ssh_passphrase_credential_id text null,
                                  created_at text not null,
                                  updated_at text not null
                              );
                              """;
        command.ExecuteNonQuery();
        EnsureColumnExists(connection, "sql_server_authentication_mode", "integer not null default 0");
        EnsureColumnExists(connection, "statement_timeout_seconds", "integer not null default 60");
        EnsureColumnExists(connection, "dml_transaction_mode", "integer null");
        EnsureColumnExists(connection, "group_id", "text null");
        EnsureColumnExists(connection, "ssh_enabled", "integer not null default 0");
        EnsureColumnExists(connection, "ssh_host", "text null");
        EnsureColumnExists(connection, "ssh_port", "integer null");
        EnsureColumnExists(connection, "ssh_user", "text null");
        EnsureColumnExists(connection, "ssh_authentication_method", "integer not null default 0");
        EnsureColumnExists(connection, "ssh_private_key_path", "text null");
        EnsureColumnExists(connection, "ssh_password_credential_id", "text null");
        EnsureColumnExists(connection, "ssh_passphrase_credential_id", "text null");

        _isInitialized = true;
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection($"Data Source={_databasePath}");
        connection.Open();
        return connection;
    }

    private static ConnectionSettings CreateConnectionSettings(DatabaseType databaseType)
    {
        return databaseType switch
        {
            DatabaseType.SqlServer => new SqlServerConnectionSettings
            {
                DatabaseType = DatabaseType.SqlServer,
                DmlTransactionMode = ConnectionSettings.GetDefaultDmlTransactionMode(DatabaseType.SqlServer)
            },
            DatabaseType.Oracle => new OracleConnectionSettings
            {
                DatabaseType = DatabaseType.Oracle,
                DmlTransactionMode = ConnectionSettings.GetDefaultDmlTransactionMode(DatabaseType.Oracle)
            },
            DatabaseType.PostgresSql => new PostgresConnectionSettings
            {
                DatabaseType = DatabaseType.PostgresSql,
                DmlTransactionMode = ConnectionSettings.GetDefaultDmlTransactionMode(DatabaseType.PostgresSql)
            },
            DatabaseType.MySql => new MySqlConnectionSettings
            {
                DatabaseType = DatabaseType.MySql,
                DmlTransactionMode = ConnectionSettings.GetDefaultDmlTransactionMode(DatabaseType.MySql)
            },
            DatabaseType.SqLite => new SqLiteConnectionSettings
            {
                DatabaseType = DatabaseType.SqLite,
                DmlTransactionMode = ConnectionSettings.GetDefaultDmlTransactionMode(DatabaseType.SqLite)
            },
            _ => throw new NotSupportedException($"Database type {databaseType} is not supported.")
        };
    }

    private static Guid? TryGetGuid(IDataRecord record, string columnName)
    {
        var ordinal = record.GetOrdinal(columnName);
        return record.IsDBNull(ordinal) ? null : Guid.Parse(record.GetString(ordinal));
    }

    private string ResolvePassword(Guid? credentialId)
    {
        if (credentialId is not null)
        {
            var secret = _secretStore.GetAsync(credentialId.Value.ToString()).GetAwaiter().GetResult();
            if (secret is not null)
                return secret;
        }

        return string.Empty;
    }

    private static string GetServer(ConnectionSettings connectionSettings) =>
        connectionSettings switch
        {
            SqlServerConnectionSettings sqlServer => sqlServer.Server,
            OracleConnectionSettings oracle => oracle.Server,
            PostgresConnectionSettings postgres => postgres.Server,
            MySqlConnectionSettings mySql => mySql.Server,
            _ => string.Empty
        };

    private static string GetDatabase(ConnectionSettings connectionSettings) =>
        connectionSettings switch
        {
            SqlServerConnectionSettings sqlServer => sqlServer.Database,
            OracleConnectionSettings oracle => oracle.Database,
            PostgresConnectionSettings postgres => postgres.Database,
            MySqlConnectionSettings mySql => mySql.Database,
            SqLiteConnectionSettings sqLite => sqLite.Database,
            _ => string.Empty
        };

    private static object GetPort(ConnectionSettings connectionSettings) =>
        connectionSettings switch
        {
            SqlServerConnectionSettings sqlServer => sqlServer.Port,
            OracleConnectionSettings oracle => oracle.Port,
            PostgresConnectionSettings postgres => postgres.Port,
            MySqlConnectionSettings mySql => (long)mySql.Port,
            _ => DBNull.Value
        };

    private static void ReadSshTunnel(IDataRecord record, SshTunnelSettings tunnel)
    {
        string ReadText(string columnName)
        {
            var ordinal = record.GetOrdinal(columnName);
            return record.IsDBNull(ordinal) ? string.Empty : record.GetString(ordinal);
        }

        var portOrdinal = record.GetOrdinal("ssh_port");

        tunnel.Enabled = record.GetBoolean(record.GetOrdinal("ssh_enabled"));
        tunnel.Host = ReadText("ssh_host");
        tunnel.Port = record.IsDBNull(portOrdinal) ? SshTunnelSettings.DefaultPort : record.GetInt32(portOrdinal);
        tunnel.User = ReadText("ssh_user");
        tunnel.AuthenticationMethod = (SshAuthenticationMethod)record.GetInt32(record.GetOrdinal("ssh_authentication_method"));
        tunnel.PrivateKeyPath = ReadText("ssh_private_key_path");
        tunnel.PasswordCredentialId = TryGetGuid(record, "ssh_password_credential_id");
        tunnel.PassphraseCredentialId = TryGetGuid(record, "ssh_passphrase_credential_id");
    }

    private static void AddSshTunnelParameters(SqliteCommand command, ConnectionSettings connectionSettings)
    {
        var tunnel = (connectionSettings as ServerConnectionSettings)?.SshTunnel;

        command.Parameters.AddWithValue("$sshEnabled", tunnel?.Enabled == true ? 1 : 0);
        command.Parameters.AddWithValue("$sshHost", tunnel?.Host ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$sshPort", tunnel?.Port ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$sshUser", tunnel?.User ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$sshAuthenticationMethod", (int)(tunnel?.AuthenticationMethod ?? SshAuthenticationMethod.Password));
        command.Parameters.AddWithValue("$sshPrivateKeyPath", tunnel?.PrivateKeyPath ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$sshPasswordCredentialId", tunnel?.PasswordCredentialId?.ToString() ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$sshPassphraseCredentialId", tunnel?.PassphraseCredentialId?.ToString() ?? (object)DBNull.Value);
    }

    private static int GetSqlServerAuthenticationMode(ConnectionSettings connectionSettings) =>
        connectionSettings is SqlServerConnectionSettings sqlServer
            ? (int)sqlServer.AuthenticationMode
            : (int)SqlServerAuthenticationMode.SqlLogin;

    private static int NormalizeStatementTimeout(int timeoutSeconds) =>
        timeoutSeconds > 0 ? timeoutSeconds : ConnectionSettings.DefaultStatementTimeoutSeconds;

    private static void EnsureColumnExists(SqliteConnection connection, string columnName, string columnDefinition)
    {
        using var pragmaCommand = connection.CreateCommand();
        pragmaCommand.CommandText = "pragma table_info(app_connection);";
        using var reader = pragmaCommand.ExecuteReader();

        while (reader.Read())
        {
            if (string.Equals(reader.GetString(reader.GetOrdinal("name")), columnName, StringComparison.OrdinalIgnoreCase))
                return;
        }

        using var alterCommand = connection.CreateCommand();
        alterCommand.CommandText = $"alter table app_connection add column {columnName} {columnDefinition};";
        alterCommand.ExecuteNonQuery();
    }
}
