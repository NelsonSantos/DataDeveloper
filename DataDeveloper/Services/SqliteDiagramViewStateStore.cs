using System;
using System.IO;
using System.Text.Json;
using DataDeveloper.Core;
using DataDeveloper.Diagram;
using DataDeveloper.Interfaces;
using Microsoft.Data.Sqlite;

namespace DataDeveloper.Services;

public class SqliteDiagramViewStateStore : IDiagramViewStateStore
{
    private const string DatabaseFolder = "state";
    private const string DatabaseFileName = "DataDeveloper.db";

    private readonly string _databasePath;
    private bool _isInitialized;

    public SqliteDiagramViewStateStore(AppDataFileService fileService)
        : this(fileService.GetFullPath(DatabaseFileName, DatabaseFolder))
    {
    }

    public SqliteDiagramViewStateStore(string databasePath)
    {
        _databasePath = databasePath;
    }

    /// <returns>The saved state, or null when there is none or it cannot be read.</returns>
    public DiagramViewState? Load(Guid connectionId, string scopeKey)
    {
        using var connection = Open();
        using var command = CreateCommand(connection, "select state from diagram_view_state where connection_id = $connectionId and scope = $scope;", connectionId);
        command.Parameters.AddWithValue("$scope", scopeKey);

        if (command.ExecuteScalar() is not string json)
            return null;

        try
        {
            return JsonSerializer.Deserialize<DiagramViewState>(json);
        }
        catch (JsonException)
        {
            // A state that cannot be read only means the diagram opens with the automatic layout.
            return null;
        }
    }

    public void Save(Guid connectionId, string scopeKey, DiagramViewState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        using var connection = Open();
        using var command = CreateCommand(connection, """
                                                      insert into diagram_view_state (connection_id, scope, state)
                                                      values ($connectionId, $scope, $state)
                                                      on conflict(connection_id, scope) do update set state = excluded.state;
                                                      """, connectionId);
        command.Parameters.AddWithValue("$scope", scopeKey);
        command.Parameters.AddWithValue("$state", JsonSerializer.Serialize(state));
        command.ExecuteNonQuery();
    }

    public void Delete(Guid connectionId, string scopeKey)
    {
        using var connection = Open();
        using var command = CreateCommand(connection, "delete from diagram_view_state where connection_id = $connectionId and scope = $scope;", connectionId);
        command.Parameters.AddWithValue("$scope", scopeKey);
        command.ExecuteNonQuery();
    }

    public void DeleteConnection(Guid connectionId)
    {
        using var connection = Open();
        using var command = CreateCommand(connection, "delete from diagram_view_state where connection_id = $connectionId;", connectionId);
        command.ExecuteNonQuery();
    }

    private static SqliteCommand CreateCommand(SqliteConnection connection, string sql, Guid connectionId)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$connectionId", connectionId.ToString());
        return command;
    }

    private SqliteConnection Open()
    {
        if (!_isInitialized && Path.GetDirectoryName(_databasePath) is { Length: > 0 } directory)
            Directory.CreateDirectory(directory);

        var connection = new SqliteConnection($"Data Source={_databasePath}");
        connection.Open();

        if (_isInitialized)
            return connection;

        using var command = connection.CreateCommand();
        command.CommandText = """
                              create table if not exists diagram_view_state
                              (
                                  connection_id text not null,
                                  scope text not null,
                                  state text not null,
                                  primary key (connection_id, scope)
                              );
                              """;
        command.ExecuteNonQuery();
        _isInitialized = true;
        return connection;
    }
}
