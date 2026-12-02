using DataDeveloper.Data;
using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Interfaces;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Services.Diagram;
using DataDeveloper.Data.Services.Metadata;
using Xunit;

namespace DataDeveloper.Tests.Integration;

[Collection(DatabaseIntegrationCollection.Name)]
public class TableDiagramIntegrationTests
{
    private static readonly TimeSpan IntegrationTimeout = TimeSpan.FromSeconds(30);

    public TableDiagramIntegrationTests()
    {
        DatabaseIntegrationTestSupport.EnsureDatabaseServices();
    }

    public static IEnumerable<object[]> ProviderDatabaseTypes()
    {
        yield return [DatabaseType.SqlServer];
        yield return [DatabaseType.MySql];
        yield return [DatabaseType.PostgresSql];
        yield return [DatabaseType.Oracle];
    }

    [Theory]
    [Trait("Category", "Integration")]
    [MemberData(nameof(ProviderDatabaseTypes))]
    public async Task Provider_LoadsTablesAndForeignKeysForTheDiagram(DatabaseType databaseType)
    {
        if (!DatabaseIntegrationTestSupport.ShouldRunIntegrationTests())
            return;

        await RunDiagramFlowAsync(DatabaseIntegrationTestSupport.CreateConnectionSettings(databaseType));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task SqLite_LoadsTablesAndForeignKeysForTheDiagram()
    {
        if (!DatabaseIntegrationTestSupport.ShouldRunIntegrationTests())
            return;

        await RunDiagramFlowAsync(await DatabaseIntegrationTestSupport.CreateSqLiteConnectionAsync());
    }

    private static async Task RunDiagramFlowAsync(IConnectionSettings connectionSettings)
    {
        var token = Guid.NewGuid().ToString("N")[..8];
        var parent = $"dg_parent_{token}";
        var child = $"dg_child_{token}";

        await Execute(connectionSettings, $"create table {parent} (id int not null primary key, name varchar(50))");
        try
        {
            await Execute(connectionSettings,
                $"create table {child} (id int not null primary key, parent_id int not null, constraint fk_{child} foreign key (parent_id) references {parent} (id))");
            try
            {
                var loader = new TableDiagramLoader(new SchemaMetadataService(connectionSettings));

                var related = await DatabaseIntegrationTestSupport.WithTimeout(
                    loader.LoadRelatedAsync(new DbObjectRef(DbObjectKind.Table, null, child)),
                    IntegrationTimeout,
                    "load related tables");

                Assert.Contains(related.Tables, table => string.Equals(table.Name, parent, StringComparison.OrdinalIgnoreCase));
                var childTable = Assert.Single(related.Tables, table => string.Equals(table.Name, child, StringComparison.OrdinalIgnoreCase));
                Assert.True(Assert.Single(childTable.Columns, column => string.Equals(column.Name, "parent_id", StringComparison.OrdinalIgnoreCase)).IsForeignKey);
                Assert.True(Assert.Single(childTable.Columns, column => string.Equals(column.Name, "id", StringComparison.OrdinalIgnoreCase)).IsPrimaryKey);

                var relationship = Assert.Single(related.Relationships, item => string.Equals(item.Source.Name, child, StringComparison.OrdinalIgnoreCase));
                Assert.True(relationship.TargetIsLoaded);
                Assert.Equal(parent, relationship.Target.Name, ignoreCase: true);
                var pair = Assert.Single(relationship.Columns);
                Assert.Equal("parent_id", pair.SourceColumn, ignoreCase: true);
                Assert.Equal("id", pair.TargetColumn, ignoreCase: true);

                var schema = await DatabaseIntegrationTestSupport.WithTimeout(
                    loader.LoadSchemaAsync(new TableDiagramLoadOptions { MaxTables = null }),
                    IntegrationTimeout,
                    "load schema diagram");
                Assert.Contains(schema.Diagram!.Relationships, item => string.Equals(item.Source.Name, child, StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                await Execute(connectionSettings, $"drop table {child}");
            }
        }
        finally
        {
            await Execute(connectionSettings, $"drop table {parent}");
        }
    }

    private static Task Execute(IConnectionSettings connectionSettings, string sql)
    {
        return DatabaseIntegrationTestSupport.WithTimeout(
            DatabaseIntegrationTestSupport.ExecuteNonQueryAsync(connectionSettings, sql),
            IntegrationTimeout,
            sql);
    }
}
