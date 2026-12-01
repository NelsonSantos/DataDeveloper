using System;
using System.IO;
using DataDeveloper.Core;
using DataDeveloper.Data.Services.Ssh;
using Microsoft.Data.Sqlite;

namespace DataDeveloper.Services;

public class SqliteSshHostKeyStore : ISshHostKeyStore
{
    private const string DatabaseFolder = "state";
    private const string DatabaseFileName = "DataDeveloper.db";

    private readonly string _databasePath;
    private volatile bool _isInitialized;

    public SqliteSshHostKeyStore(AppDataFileService fileService)
        : this(fileService.GetFullPath(DatabaseFileName, DatabaseFolder))
    {
    }

    public SqliteSshHostKeyStore(string databasePath)
    {
        _databasePath = databasePath;
    }

    public SshHostKey? Find(string host, int port)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
                              select algorithm, fingerprint_sha256, host_key
                              from ssh_host_key
                              where host = $host and port = $port;
                              """;
        AddEndpoint(command, host, port);

        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new SshHostKey(host, port, reader.GetString(0), reader.GetString(1), (byte[])reader.GetValue(2))
            : null;
    }

    public void Save(SshHostKey hostKey)
    {
        ArgumentNullException.ThrowIfNull(hostKey);

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
                              insert into ssh_host_key (host, port, algorithm, fingerprint_sha256, host_key, accepted_at)
                              values ($host, $port, $algorithm, $fingerprint, $key, $acceptedAt)
                              on conflict(host, port) do update set
                                  algorithm = excluded.algorithm,
                                  fingerprint_sha256 = excluded.fingerprint_sha256,
                                  host_key = excluded.host_key,
                                  accepted_at = excluded.accepted_at;
                              """;
        AddEndpoint(command, hostKey.Host, hostKey.Port);
        command.Parameters.AddWithValue("$algorithm", hostKey.Algorithm);
        command.Parameters.AddWithValue("$fingerprint", hostKey.FingerprintSha256);
        command.Parameters.AddWithValue("$key", hostKey.Key);
        command.Parameters.AddWithValue("$acceptedAt", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public void Remove(string host, int port)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "delete from ssh_host_key where host = $host and port = $port;";
        AddEndpoint(command, host, port);
        command.ExecuteNonQuery();
    }

    // Host names are not case sensitive.
    private static void AddEndpoint(SqliteCommand command, string host, int port)
    {
        command.Parameters.AddWithValue("$host", host.Trim().ToLowerInvariant());
        command.Parameters.AddWithValue("$port", port);
    }

    private SqliteConnection OpenConnection()
    {
        if (!_isInitialized)
        {
            var directory = Path.GetDirectoryName(_databasePath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);
        }

        var connection = new SqliteConnection($"Data Source={_databasePath}");
        connection.Open();

        if (!_isInitialized)
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                                  create table if not exists ssh_host_key
                                  (
                                      host text not null,
                                      port integer not null,
                                      algorithm text not null,
                                      fingerprint_sha256 text not null,
                                      host_key blob not null,
                                      accepted_at text not null,
                                      primary key (host, port)
                                  );
                                  """;
            command.ExecuteNonQuery();
            _isInitialized = true;
        }

        return connection;
    }
}
