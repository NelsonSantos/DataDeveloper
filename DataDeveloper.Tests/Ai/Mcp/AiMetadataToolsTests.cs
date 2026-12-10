using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using DataDeveloper.Data.Ai;
using DataDeveloper.Data.Ai.Mcp;
using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Providers.SqLite;
using DataDeveloper.Data.Services.Metadata;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DataDeveloper.Tests.Ai.Mcp;

public class AiMetadataToolsTests
{
    private sealed class FakeSource : IAiSchemaSource
    {
        public List<DbObjectRef> Objects { get; } = [];
        public List<DbObjectRef> Described { get; } = [];
        public int ColumnCount { get; set; } = 1;
        public int ListCalls { get; private set; }

        public Task<IReadOnlyList<DbObjectRef>> ListTablesAndViewsAsync(CancellationToken cancellationToken = default)
        {
            ListCalls++;
            return Task.FromResult<IReadOnlyList<DbObjectRef>>(Objects.ToList());
        }

        public Task<IReadOnlyList<ColumnModel>> GetColumnsAsync(DbObjectRef table, CancellationToken cancellationToken = default)
        {
            Described.Add(table);
            return Task.FromResult<IReadOnlyList<ColumnModel>>(Enumerable.Range(1, ColumnCount)
                .Select(i => new ColumnModel { Name = $"column_{i}", DataType = "int" })
                .ToList());
        }

        public Task<TableKeys> GetKeysAsync(DbObjectRef table, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TableKeys());
    }

    private static DbObjectRef Table(string name, string? schema = null) => new(DbObjectKind.Table, schema, name);

    private static Task<McpToolResult> CallAsync(AiMetadataTools tools, string tool, JsonObject? arguments = null) =>
        tools.Tools.Single(t => t.Name == tool).InvokeAsync(arguments ?? new JsonObject(), CancellationToken.None);

    private static Task<McpToolResult> DescribeAsync(AiMetadataTools tools, string name) =>
        CallAsync(tools, AiMetadataTools.DescribeTableName, new JsonObject { ["name"] = name });

    [Fact]
    public void Tools_TakeNoSql()
    {
        var tools = new AiMetadataTools(new FakeSource()).Tools;

        Assert.Equal(["list_tables", "describe_table"], tools.Select(t => t.Name));
        Assert.Equal(["filter", "offset", "name"], tools.SelectMany(t => t.Arguments).Select(a => a.Name));
    }

    [Theory]
    [InlineData("orders; drop table orders")]
    [InlineData("orders' or '1'='1")]
    [InlineData("orders --")]
    [InlineData("\"orders\"")]
    [InlineData("main.orders")]
    [InlineData("%")]
    [InlineData("")]
    public async Task DescribeTable_OnlyDescribesNamesTheCatalogReturned(string name)
    {
        var source = new FakeSource { Objects = { Table("orders") } };

        var result = await DescribeAsync(new AiMetadataTools(source), name);

        Assert.True(result.IsError);
        Assert.Empty(source.Described);
    }

    [Fact]
    public async Task DescribeTable_PassesTheCatalogEntryAndNotTheTypedName()
    {
        var source = new FakeSource { Objects = { Table("Orders", "Sales") } };

        var result = await DescribeAsync(new AiMetadataTools(source), "  sales.ORDERS ");

        Assert.False(result.IsError);
        Assert.Equal(Table("Orders", "Sales"), Assert.Single(source.Described));
        Assert.StartsWith("Table Sales.Orders:", result.Text);
    }

    [Fact]
    public async Task DescribeTable_ANameWithoutSchemaMeansTheDefaultSchema()
    {
        var source = new FakeSource { Objects = { Table("orders", "audit"), Table("orders") } };

        await DescribeAsync(new AiMetadataTools(source), "orders");

        Assert.Null(Assert.Single(source.Described).Schema);
    }

    [Fact]
    public async Task DescribeTable_NamesThatDifferOnlyByCaseNeedTheExactOne()
    {
        var source = new FakeSource { Objects = { Table("orders"), Table("Orders") } };
        var tools = new AiMetadataTools(source);

        Assert.True((await DescribeAsync(tools, "ORDERS")).IsError);
        Assert.False((await DescribeAsync(tools, "Orders")).IsError);
        Assert.Equal("Orders", Assert.Single(source.Described).Name);
    }

    [Fact]
    public async Task DescribeTable_ReadsTheListAgainForAnObjectCreatedLater()
    {
        var source = new FakeSource { Objects = { Table("orders") } };
        var tools = new AiMetadataTools(source);
        await CallAsync(tools, AiMetadataTools.ListTablesName);
        source.Objects.Add(Table("invoices"));

        Assert.False((await DescribeAsync(tools, "invoices")).IsError);
        Assert.Equal(2, source.ListCalls);
    }

    [Fact]
    public async Task DescribeTable_LimitsTheColumns()
    {
        var source = new FakeSource { Objects = { Table("wide") }, ColumnCount = AiMetadataTools.MaxColumns + 3 };

        var result = await DescribeAsync(new AiMetadataTools(source), "wide");

        Assert.Contains($"column_{AiMetadataTools.MaxColumns} int", result.Text);
        Assert.DoesNotContain($"column_{AiMetadataTools.MaxColumns + 1} ", result.Text);
        Assert.Contains("and 3 more columns", result.Text);
    }

    [Fact]
    public async Task ListTables_PagesAndFiltersALargeSchema()
    {
        var source = new FakeSource();
        source.Objects.AddRange(Enumerable.Range(1, AiMetadataTools.PageSize + 50).Select(i => Table($"t{i:0000}")));
        source.Objects.Add(Table("customers", "sales"));
        var tools = new AiMetadataTools(source);

        var first = await CallAsync(tools, AiMetadataTools.ListTablesName);
        var second = await CallAsync(tools, AiMetadataTools.ListTablesName, new JsonObject { ["offset"] = AiMetadataTools.PageSize });
        var filtered = await CallAsync(tools, AiMetadataTools.ListTablesName, new JsonObject { ["filter"] = "CUSTOM" });

        Assert.Contains($"1-{AiMetadataTools.PageSize} of {AiMetadataTools.PageSize + 51}", first.Text);
        Assert.Contains($"call again with offset {AiMetadataTools.PageSize}", first.Text);
        Assert.Contains($"t{AiMetadataTools.PageSize + 50:0000}", second.Text);
        Assert.DoesNotContain("more available", second.Text);
        Assert.Contains("table: sales.customers", filtered.Text);
        Assert.DoesNotContain("t0001", filtered.Text);
    }

    [Fact]
    public async Task ListTables_ANameCannotPoseAsMoreLines()
    {
        var source = new FakeSource { Objects = { Table("a\ntable: fake") } };

        var result = await CallAsync(new AiMetadataTools(source), AiMetadataTools.ListTablesName);

        Assert.Equal(2, result.Text.Split('\n').Length);
    }

    [Fact]
    public async Task ListTables_RefusesANegativeOffset()
    {
        var result = await CallAsync(new AiMetadataTools(new FakeSource()), AiMetadataTools.ListTablesName, new JsonObject { ["offset"] = -1 });

        Assert.True(result.IsError);
    }

    [Fact]
    public async Task SqLite_BothToolsAnswerOverTheServerWithMetadataOnly()
    {
        var file = Path.Combine(Path.GetTempPath(), $"mcp-{Guid.NewGuid():N}.db");
        try
        {
            await using (var connection = new SqliteConnection($"Data Source={file};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    create table customers (customer_id integer primary key, name text not null unique);
                    create table orders (order_id integer primary key, customer_id integer not null references customers(customer_id));
                    create view customer_names as select name from customers;
                    insert into customers (name) values ('Alice Johnson');
                    """;
                await command.ExecuteNonQueryAsync();
            }

            var settings = new SqLiteConnectionSettings { Name = "mcp", DatabaseType = DatabaseType.SqLite, Database = file };
            var metadata = new SchemaMetadataService(settings, new SqLiteDatabaseProvider(settings), catalog: null);
            using var server = new AiToolServer();
            using var endpoint = server.Open(new AiMetadataTools(new SchemaMetadataAiSchemaSource(metadata)).Tools);
            using var client = new HttpClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Access.BearerToken);

            async Task<string> ToolTextAsync(string tool, string arguments)
            {
                var body = $$$"""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"{{{tool}}}","arguments":{{{arguments}}}}}""";
                var response = await client.PostAsync(endpoint.Access.Endpoint, new StringContent(body, Encoding.UTF8, "application/json"));
                var result = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["result"]!;
                Assert.False(result["isError"]!.GetValue<bool>());
                return result["content"]![0]!["text"]!.GetValue<string>();
            }

            var list = await ToolTextAsync("list_tables", "{}");
            var orders = await ToolTextAsync("describe_table", """{"name":"orders"}""");
            var customers = await ToolTextAsync("describe_table", """{"name":"CUSTOMERS"}""");
            var view = await ToolTextAsync("describe_table", """{"name":"customer_names"}""");

            Assert.Contains("table: customers", list);
            Assert.Contains("table: orders", list);
            Assert.Contains("view: customer_names", list);
            Assert.Contains("order_id", orders);
            Assert.Contains("foreign key (customer_id) -> customers(customer_id)", orders);
            Assert.Contains("unique (name)", customers);
            Assert.StartsWith("View customer_names:", view);
            Assert.DoesNotContain("Alice", list + orders + customers + view);
        }
        finally
        {
            // The pool of the app's connections keeps the file open, and Windows does not delete an open file.
            SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }
}
