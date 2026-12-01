using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Models.TableDesigner;
using DataDeveloper.Data.Services;
using DataDeveloper.Data.Services.Metadata;
using DataDeveloper.Data.Services.TableDesigner;
using Xunit;

namespace DataDeveloper.Tests.Integration;

/// <summary>
/// MySQL reports a length of 4294967295 for LONGTEXT and LONGBLOB, above <see cref="int.MaxValue"/>.
/// </summary>
[Collection(DatabaseIntegrationCollection.Name)]
public class MySqlLongTypesIntegrationTests
{
    public MySqlLongTypesIntegrationTests()
    {
        DatabaseIntegrationTestSupport.EnsureDatabaseServices();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TableWithLongColumns_LoadsColumnsEditabilityAndDesigner()
    {
        if (!DatabaseIntegrationTestSupport.ShouldRunIntegrationTests())
            return;

        var settings = DatabaseIntegrationTestSupport.CreateConnectionSettings(DatabaseType.MySql);
        var tableName = $"long_types_{Guid.NewGuid():N}";

        try
        {
            await DatabaseIntegrationTestSupport.ExecuteNonQueryAsync(settings,
                $"create table {tableName} (id int not null auto_increment primary key, content longtext null, payload longblob null, summary mediumtext null)");

            var columns = await new SchemaMetadataService(settings)
                .GetColumnsAsync(new DbObjectRef(DbObjectKind.Table, null, tableName));

            Assert.Equal(new[] { 0, -1, -1, 16777215 }, columns.Select(column => column.Length));

            var editability = await EditableResultSetMetadataResolver.ResolveAsync(
                settings, $"select * from {tableName}", columns.Select(column => column.Name).ToList());

            Assert.True(editability.IsEditable, editability.Reason);

            var definition = await TableDefinitionLoader.LoadAsync(settings, string.Empty, tableName, columns);

            Assert.Null(definition.Columns.Single(column => column.Name == "content").Length);
            Assert.Null(definition.Columns.Single(column => column.Name == "payload").Length);

            var createScript = TableDdlScriptBuilder.BuildCreateTableScript(DatabaseType.MySql, definition);

            Assert.DoesNotContain("longtext(", createScript, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("longblob(", createScript, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await DatabaseIntegrationTestSupport.ExecuteNonQueryAsync(settings, $"drop table if exists {tableName}");
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RoutineWithLongParameters_LoadsParameters()
    {
        if (!DatabaseIntegrationTestSupport.ShouldRunIntegrationTests())
            return;

        var settings = DatabaseIntegrationTestSupport.CreateConnectionSettings(DatabaseType.MySql);
        var procedureName = $"long_params_{Guid.NewGuid():N}";

        try
        {
            await DatabaseIntegrationTestSupport.ExecuteNonQueryAsync(settings,
                $"create procedure {procedureName}(in content longtext, in payload longblob, in id int) select 1");

            var parameters = await new SchemaMetadataService(settings)
                .GetRoutineParametersAsync(new DatabaseObjectModel { Name = procedureName, SpecificName = procedureName });

            Assert.Equal(new[] { -1, -1, 0 }, parameters.Select(parameter => parameter.Length));
        }
        finally
        {
            await DatabaseIntegrationTestSupport.ExecuteNonQueryAsync(settings, $"drop procedure if exists {procedureName}");
        }
    }
}
