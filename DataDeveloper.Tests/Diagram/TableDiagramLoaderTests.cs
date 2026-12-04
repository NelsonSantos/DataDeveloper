using DataDeveloper.Data;
using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Providers.SqLite;
using DataDeveloper.Data.Services;
using DataDeveloper.Data.Services.Diagram;
using DataDeveloper.Data.Services.Metadata;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DataDeveloper.Tests.Diagram;

public sealed class TableDiagramLoaderTests : IDisposable
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"datadeveloper-diagram-{Guid.NewGuid():N}.db");
    private readonly TableDiagramLoader _loader;

    public TableDiagramLoaderTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton<DatabaseProviderFactoryService>();
        DatabaseExtensionsMethods.SetServiceProvider(services.BuildServiceProvider());

        using (var connection = new SqliteConnection($"Data Source={_databasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                                  create table country (id integer primary key, name text not null);
                                  create table city (
                                      id integer primary key,
                                      country_id integer not null references country (id),
                                      name text);
                                  create table person (
                                      id integer primary key,
                                      city_id integer references city (id),
                                      manager_id integer references person (id));
                                  create table membership (a integer not null, b integer not null, primary key (a, b));
                                  create table membership_note (
                                      a integer, b integer, note text,
                                      foreign key (a, b) references membership (a, b));
                                  create table tag (id integer primary key);
                                  create table tag_link (tag_id integer references tag);
                                  create table lonely (id integer primary key);
                                  """;
            command.ExecuteNonQuery();
        }

        _loader = new TableDiagramLoader(new SchemaMetadataService(new SqLiteConnectionSettings
        {
            Id = Guid.NewGuid(),
            Name = "diagram",
            DatabaseType = DatabaseType.SqLite,
            Database = _databasePath
        }));
    }

    [Fact]
    public async Task LoadSchemaAsync_LoadsEveryTable()
    {
        var result = await _loader.LoadSchemaAsync();

        Assert.False(result.LimitExceeded);
        Assert.NotNull(result.Diagram);
        Assert.Equal(8, result.TotalTables);
        Assert.Equal(
            ["city", "country", "lonely", "membership", "membership_note", "person", "tag", "tag_link"],
            result.Diagram.Tables.Select(table => table.Name));
    }

    [Fact]
    public async Task LoadSchemaAsync_FlagsPrimaryAndForeignKeyColumns()
    {
        var diagram = (await _loader.LoadSchemaAsync()).Diagram!;

        var city = diagram.FindTable("main", "city")!;
        Assert.True(city.Columns.Single(column => column.Name == "id").IsPrimaryKey);
        Assert.False(city.Columns.Single(column => column.Name == "id").IsForeignKey);

        var countryId = city.Columns.Single(column => column.Name == "country_id");
        Assert.True(countryId.IsForeignKey);
        Assert.False(countryId.IsNullable);
        Assert.True(city.Columns.Single(column => column.Name == "name").IsNullable);
    }

    [Fact]
    public async Task LoadSchemaAsync_KeepsCompositeForeignKeyAsOneRelationship()
    {
        var diagram = (await _loader.LoadSchemaAsync()).Diagram!;

        var relationship = Assert.Single(diagram.Relationships, item => item.Source.Name == "membership_note");

        Assert.Equal("membership", relationship.Target.Name);
        Assert.True(relationship.TargetIsLoaded);
        Assert.Equal(
            [new DataDeveloper.Data.Models.Diagram.DiagramColumnPair("a", "a"), new DataDeveloper.Data.Models.Diagram.DiagramColumnPair("b", "b")],
            relationship.Columns);
    }

    [Fact]
    public async Task LoadSchemaAsync_MarksSelfReference()
    {
        var diagram = (await _loader.LoadSchemaAsync()).Diagram!;

        var selfReference = Assert.Single(diagram.Relationships, item => item.IsSelfReference);

        Assert.Equal("person", selfReference.Source.Name);
        Assert.Equal("manager_id", Assert.Single(selfReference.Columns).SourceColumn);
    }

    [Fact]
    public async Task LoadSchemaAsync_ResolvesReferenceWithoutColumnListToPrimaryKey()
    {
        var diagram = (await _loader.LoadSchemaAsync()).Diagram!;

        var relationship = Assert.Single(diagram.Relationships, item => item.Source.Name == "tag_link");

        Assert.Equal(new DataDeveloper.Data.Models.Diagram.DiagramColumnPair("tag_id", "id"), Assert.Single(relationship.Columns));
    }

    [Fact]
    public async Task LoadAsync_KeepsForeignKeyToTableOutsideTheDiagram()
    {
        var diagram = await _loader.LoadAsync([new DbObjectRef(DbObjectKind.Table, "main", "city")]);

        var relationship = Assert.Single(diagram.Relationships);

        Assert.Equal("country", relationship.Target.Name);
        Assert.False(relationship.TargetIsLoaded);
        Assert.False(relationship.IsSelfReference);
        Assert.Single(diagram.Tables);
    }

    [Fact]
    public async Task LoadRelatedAsync_LoadsReferencedAndReferencingTablesOnly()
    {
        var diagram = await _loader.LoadRelatedAsync(new DbObjectRef(DbObjectKind.Table, null, "city"));

        Assert.Equal(["city", "country", "person"], diagram.Tables.Select(table => table.Name).Order());
        Assert.DoesNotContain(diagram.Tables, table => table.Name == "lonely");
        Assert.All(diagram.Relationships, relationship => Assert.True(relationship.TargetIsLoaded || relationship.Target.Name == "city"));
        Assert.Contains(diagram.Relationships, relationship => relationship.Source.Name == "person" && relationship.Target.Name == "city");
        Assert.Contains(diagram.Relationships, relationship => relationship.Source.Name == "city" && relationship.Target.Name == "country");
    }

    [Fact]
    public async Task LoadRelatedAsync_ForTableWithoutRelationships_LoadsOnlyThatTable()
    {
        var diagram = await _loader.LoadRelatedAsync(new DbObjectRef(DbObjectKind.Table, "main", "lonely"));

        Assert.Equal("lonely", Assert.Single(diagram.Tables).Name);
        Assert.Empty(diagram.Relationships);
    }

    [Fact]
    public async Task LoadRelatedAsync_ForUnknownTable_Throws()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _loader.LoadRelatedAsync(new DbObjectRef(DbObjectKind.Table, null, "missing")));
    }

    [Fact]
    public async Task LoadSchemaAsync_ReportsLimitExceededWithoutLoadingTables()
    {
        var result = await _loader.LoadSchemaAsync(new TableDiagramLoadOptions { MaxTables = 3 });

        Assert.True(result.LimitExceeded);
        Assert.Null(result.Diagram);
        Assert.Equal(8, result.TotalTables);
    }

    [Fact]
    public async Task LoadSchemaAsync_WithoutLimit_LoadsEverything()
    {
        var result = await _loader.LoadSchemaAsync(new TableDiagramLoadOptions { MaxTables = null });

        Assert.False(result.LimitExceeded);
        Assert.Equal(8, result.Diagram!.Tables.Count);
    }

    [Fact]
    public async Task LoadAsync_AfterLimitExceeded_LoadsOnlyTheFirstTables()
    {
        var result = await _loader.LoadSchemaAsync(new TableDiagramLoadOptions { MaxTables = 3 });

        var diagram = await _loader.LoadAsync(result.Tables.Take(3).ToList());

        Assert.Equal(3, diagram.Tables.Count);
    }

    [Fact]
    public async Task LoadSchemaAsync_FiltersBySchema()
    {
        Assert.Equal(8, (await _loader.LoadSchemaAsync(new TableDiagramLoadOptions { Schema = "MAIN" })).TotalTables);
        Assert.Equal(0, (await _loader.LoadSchemaAsync(new TableDiagramLoadOptions { Schema = "other" })).TotalTables);
    }

    [Fact]
    public async Task LoadSchemaAsync_OnEmptySchema_ReturnsEmptyDiagram()
    {
        var result = await _loader.LoadSchemaAsync(new TableDiagramLoadOptions { Schema = "other" });

        Assert.Empty(result.Diagram!.Tables);
        Assert.Empty(result.Diagram.Relationships);
    }

    [Fact]
    public async Task LoadSchemaAsync_ReportsProgressUpToTheTotal()
    {
        var reports = new List<TableDiagramProgress>();

        await _loader.LoadSchemaAsync(progress: new SynchronousProgress(reports.Add));

        Assert.Equal(TableDiagramPhase.ListingTables, reports[0].Phase);
        var reading = reports.Where(report => report.Phase == TableDiagramPhase.ReadingTables).ToList();
        Assert.All(reading, report => Assert.Equal(8, report.Total));
        Assert.Equal(reading.Select(report => report.Completed).Order(), reading.Select(report => report.Completed));
        Assert.Equal(8, reading[^1].Completed);
    }

    [Fact]
    public async Task LoadRelatedAsync_ReportsRelationshipPhaseOverEveryTable()
    {
        var reports = new List<TableDiagramProgress>();

        await _loader.LoadRelatedAsync(new DbObjectRef(DbObjectKind.Table, null, "city"), new SynchronousProgress(reports.Add));

        var relationships = reports.Where(report => report.Phase == TableDiagramPhase.ReadingRelationships).ToList();
        Assert.Equal(8, relationships.Count);
        Assert.All(relationships, report => Assert.Equal(8, report.Total));
    }

    [Fact]
    public async Task LoadSchemaAsync_StopsWhenCancelledMidway()
    {
        using var cancellation = new CancellationTokenSource();
        var reading = 0;
        var progress = new SynchronousProgress(report =>
        {
            if (report.Phase == TableDiagramPhase.ReadingTables && ++reading == 3)
                cancellation.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _loader.LoadSchemaAsync(progress: progress, cancellationToken: cancellation.Token));

        Assert.Equal(3, reading);
    }

    [Fact]
    public async Task LoadSchemaAsync_WithCancelledToken_Throws()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _loader.LoadSchemaAsync(cancellationToken: cancellation.Token));
    }

    [Fact]
    public async Task FindTable_IgnoresCase()
    {
        var diagram = (await _loader.LoadSchemaAsync()).Diagram!;

        Assert.NotNull(diagram.FindTable("MAIN", "CITY"));
        Assert.Null(diagram.FindTable(null, "city"));
        Assert.Null(diagram.FindTable("main", "missing"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_databasePath))
            File.Delete(_databasePath);
    }

    private sealed class SynchronousProgress(Action<TableDiagramProgress> report) : IProgress<TableDiagramProgress>
    {
        public void Report(TableDiagramProgress value) => report(value);
    }
}
