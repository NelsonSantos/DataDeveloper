using DataDeveloper.Diagram;
using DataDeveloper.Models;
using DataDeveloper.Services;
using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Models;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DataDeveloper.Tests.Diagram;

public sealed class DiagramViewStateStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"diagram-state-{Guid.NewGuid():N}.db");
    private readonly Guid _connection = Guid.NewGuid();

    private SqliteDiagramViewStateStore Store() => new(_path);

    private static DiagramViewState State(double x) => new()
    {
        Viewport = new DiagramViewport(0.75, x, -x),
        Tables = [new DiagramSavedPosition("dbo", "city", x, 2), new DiagramSavedPosition(null, "country", 3, 4)]
    };

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }

    [Fact]
    public void ASavedState_ComesBackFromANewStore()
    {
        Store().Save(_connection, "all", State(10));

        var loaded = Store().Load(_connection, "all")!;

        Assert.Equal(new DiagramViewport(0.75, 10, -10), loaded.Viewport);
        Assert.Equal(State(10).Tables, loaded.Tables);
    }

    [Fact]
    public void SavingAgain_Replaces()
    {
        var store = Store();
        store.Save(_connection, "all", State(10));

        store.Save(_connection, "all", State(20));

        Assert.Equal(20, store.Load(_connection, "all")!.Viewport!.Value.OffsetX);
    }

    [Fact]
    public void NothingSaved_LoadsNull() => Assert.Null(Store().Load(_connection, "all"));

    [Fact]
    public void ScopesAndConnectionsAreKeptApart()
    {
        var store = Store();
        var other = Guid.NewGuid();
        store.Save(_connection, "all", State(1));
        store.Save(_connection, "schema:dbo", State(2));
        store.Save(other, "all", State(3));

        Assert.Equal(1, store.Load(_connection, "all")!.Viewport!.Value.OffsetX);
        Assert.Equal(2, store.Load(_connection, "schema:dbo")!.Viewport!.Value.OffsetX);
        Assert.Equal(3, store.Load(other, "all")!.Viewport!.Value.OffsetX);
    }

    [Fact]
    public void Delete_RemovesOnlyThatScope()
    {
        var store = Store();
        store.Save(_connection, "all", State(1));
        store.Save(_connection, "schema:dbo", State(2));

        store.Delete(_connection, "all");

        Assert.Null(store.Load(_connection, "all"));
        Assert.NotNull(store.Load(_connection, "schema:dbo"));
    }

    [Fact]
    public void DeleteConnection_RemovesEveryScopeOfIt()
    {
        var store = Store();
        var other = Guid.NewGuid();
        store.Save(_connection, "all", State(1));
        store.Save(_connection, "schema:dbo", State(2));
        store.Save(other, "all", State(3));

        store.DeleteConnection(_connection);

        Assert.Null(store.Load(_connection, "all"));
        Assert.Null(store.Load(_connection, "schema:dbo"));
        Assert.NotNull(store.Load(other, "all"));
    }

    [Fact]
    public void AStateThatCannotBeRead_LoadsNull()
    {
        var store = Store();
        store.Save(_connection, "all", State(1));
        using (var connection = new SqliteConnection($"Data Source={_path}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "update diagram_view_state set state = 'not json';";
            command.ExecuteNonQuery();
        }

        Assert.Null(store.Load(_connection, "all"));
    }

    [Fact]
    public void EveryScope_HasItsOwnStorageKey()
    {
        string[] keys =
        [
            TableDiagramScope.AllTables().StorageKey,
            TableDiagramScope.AllTables("dbo").StorageKey,
            TableDiagramScope.AllTables("main.city").StorageKey,
            TableDiagramScope.RelatedTo(new DbObjectRef(DbObjectKind.Table, "main", "city")).StorageKey,
            TableDiagramScope.RelatedTo(new DbObjectRef(DbObjectKind.Table, null, "main.city")).StorageKey
        ];

        Assert.Equal(keys.Length, keys.Distinct().Count());
    }
}
