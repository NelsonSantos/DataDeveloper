using System.Text.Json.Nodes;
using DataDeveloper.Data.Ai.Mcp;
using DataDeveloper.Data.Enums;
using Xunit;

namespace DataDeveloper.Tests.Integration;

[Collection(DatabaseIntegrationCollection.Name)]
public class AiMetadataToolsIntegrationTests
{
    private static readonly TimeSpan IntegrationTimeout = TimeSpan.FromSeconds(30);

    public AiMetadataToolsIntegrationTests()
    {
        DatabaseIntegrationTestSupport.EnsureDatabaseServices();
    }

    [Theory]
    [Trait("Category", "Integration")]
    [InlineData(DatabaseType.SqlServer)]
    [InlineData(DatabaseType.MySql)]
    [InlineData(DatabaseType.PostgresSql)]
    [InlineData(DatabaseType.Oracle)]
    [InlineData(DatabaseType.SqLite)]
    public async Task Tools_ListAndDescribeTheSeededTables(DatabaseType databaseType)
    {
        if (!DatabaseIntegrationTestSupport.ShouldRunIntegrationTests())
            return;

        var settings = databaseType == DatabaseType.SqLite
            ? await DatabaseIntegrationTestSupport.CreateSqLiteConnectionAsync()
            : (DataDeveloper.Data.Interfaces.IConnectionSettings)DatabaseIntegrationTestSupport.CreateConnectionSettings(databaseType);
        var tools = AiMetadataTools.For(settings).Tools;

        async Task<McpToolResult> CallAsync(string tool, JsonObject arguments) =>
            await DatabaseIntegrationTestSupport.WithTimeout(
                tools.Single(t => t.Name == tool).InvokeAsync(arguments, CancellationToken.None),
                IntegrationTimeout,
                $"{databaseType} {tool}");

        var list = await CallAsync(AiMetadataTools.ListTablesName, new JsonObject { ["filter"] = "orders" });
        Assert.False(list.IsError, list.Text);

        // Each database writes the name in its own letter case, and may qualify it.
        var name = list.Text.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("table: ", StringComparison.Ordinal))
            .Select(line => line["table: ".Length..])
            .First(candidate => candidate.Split('.')[^1].Equals("orders", StringComparison.OrdinalIgnoreCase));

        var description = await CallAsync(AiMetadataTools.DescribeTableName, new JsonObject { ["name"] = name });

        Assert.False(description.IsError, description.Text);
        Assert.Contains("order_id", description.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("primary key", description.Text);
        Assert.Contains("foreign key", description.Text);
        Assert.DoesNotContain("SHIPPED", description.Text);
    }
}
