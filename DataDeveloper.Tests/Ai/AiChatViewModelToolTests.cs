using System.Net;
using System.Net.Http.Headers;
using System.Text;
using DataDeveloper.Data.Ai;
using DataDeveloper.Data.Ai.Mcp;
using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Providers.SqLite;
using DataDeveloper.Interfaces;
using DataDeveloper.Services;
using DataDeveloper.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DataDeveloper.Tests.Ai;

public class AiChatViewModelToolTests : IDisposable
{
    private const string DescribeOrders = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"describe_table","arguments":{"name":"Orders"}}}""";

    private readonly string _folder = Directory.CreateTempSubdirectory("ai-tools").FullName;
    private readonly SqliteAiChatHistoryRepository _history;
    private readonly SqLiteConnectionSettings _connection = new() { Id = Guid.NewGuid(), Name = "test", Database = "test.db" };
    private readonly AiToolServer _server = new();
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(10) };

    public AiChatViewModelToolTests() => _history = new SqliteAiChatHistoryRepository(Path.Combine(_folder, "chat.db"));

    public void Dispose()
    {
        _server.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    private AiChatViewModel CreateViewModel(IAiProvider provider, bool withServer = true)
    {
        var source = new OrdersSource();
        return new AiChatViewModel(
            _connection,
            new SingleProviderFactory(provider, Path.Combine(_folder, "sessions")),
            new FixedSettings(),
            _history,
            new AiSqlContextBuilder(source, DatabaseType.SqLite),
            withServer ? _server : null,
            new AiMetadataTools(source));
    }

    private static async Task<HttpResponseMessage> CallAsync(AiToolAccess access, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, access.Endpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.BearerToken);
        return await Client.SendAsync(request);
    }

    [Fact]
    public async Task Tools_WorkWhileTheMessageIsAnsweredAndAreRevokedAfterIt()
    {
        string? toolAnswer = null;
        var provider = new RecordingProvider(appTools: true, async request => toolAnswer = await (await CallAsync(request.Tools!, DescribeOrders)).Content.ReadAsStringAsync());
        var viewModel = CreateViewModel(provider);

        await viewModel.AskAsync("how many rows does Orders have?");
        await viewModel.AskAsync("and today?");

        var first = provider.Requests[0].Tools!;
        Assert.Equal(["list_tables", "describe_table"], first.AllowedTools);
        Assert.Contains("Table Orders:", toolAnswer);
        Assert.NotEqual(first.BearerToken, provider.Requests[1].Tools!.BearerToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(first, DescribeOrders)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(provider.Requests[1].Tools!, DescribeOrders)).StatusCode);
    }

    [Fact]
    public async Task Tools_TheModelReadsTheStructuresItselfExceptWhatWasAttached()
    {
        var provider = new RecordingProvider(appTools: true);
        var viewModel = CreateViewModel(provider);

        await viewModel.AskAsync("how many rows does Orders have?");
        viewModel.AttachObjects([new DbObjectRef(DbObjectKind.Table, null, "Orders")]);
        await viewModel.AskAsync("sum the amount");

        var mentioned = provider.Requests[0];
        Assert.Contains("describe_table", mentioned.SystemPrompt);
        Assert.Contains("Orders", mentioned.SystemPrompt);
        Assert.DoesNotContain("Table Orders:", mentioned.Prompt);
        Assert.DoesNotContain("Table Orders:", mentioned.FreshPrompt);
        Assert.Contains("Table Orders:", provider.Requests[1].Prompt);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task WithoutTools_TheStructuresGoInTheMessageAsBefore(bool appTools, bool withServer)
    {
        var provider = new RecordingProvider(appTools);
        var viewModel = CreateViewModel(provider, withServer);

        await viewModel.AskAsync("how many rows does Orders have?");

        var request = Assert.Single(provider.Requests);
        Assert.Null(request.Tools);
        Assert.DoesNotContain("describe_table", request.SystemPrompt);
        Assert.Contains("Table Orders:", request.FreshPrompt);
    }

    [Fact]
    public async Task Tools_AStoppedServerFallsBackToTheStructuresInTheMessage()
    {
        var provider = new RecordingProvider(appTools: true);
        var viewModel = CreateViewModel(provider);
        _server.Dispose();

        await viewModel.AskAsync("how many rows does Orders have?");

        var request = Assert.Single(provider.Requests);
        Assert.Null(request.Tools);
        Assert.Contains("Table Orders:", request.FreshPrompt);
    }

    private sealed class RecordingProvider(bool appTools, Func<AiChatRequest, Task>? whileAnswering = null) : IAiProvider
    {
        public List<AiChatRequest> Requests { get; } = [];

        public AiProviderType ProviderType => AiProviderType.ClaudeCode;
        public string DisplayName => "Recording";

        public AiProviderCapabilities Capabilities { get; } = new()
        {
            CommandName = "recording",
            Sessions = AiSessionSupport.AppAssignedId,
            SupportsAppTools = appTools
        };

        public Task<AiProviderAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AiChatResponse> SignInAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async Task<AiChatResponse> SendMessageAsync(AiChatRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (whileAnswering is not null)
                await whileAnswering(request);
            return AiChatResponse.Ok("ok");
        }
    }

    private sealed class SingleProviderFactory(IAiProvider provider, string sessionsRoot)
        : AiProviderFactoryService(new CliProcessRunner(), sessionsRoot)
    {
        public override IAiProvider Create(AiProviderSettings settings) => provider;
    }

    private sealed class FixedSettings : IAiSettingsRepository
    {
        public AiProviderSettings Load(AiProviderType providerType) => new();
        public void Save(AiProviderSettings value) { }
        public bool LoadSendWithModifier() => false;
        public void SaveSendWithModifier(bool value) { }
    }

    private sealed class OrdersSource : IAiSchemaSource
    {
        private static readonly DbObjectRef Orders = new(DbObjectKind.Table, null, "Orders");

        public Task<IReadOnlyList<DbObjectRef>> ListTablesAndViewsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DbObjectRef>>([Orders]);

        public Task<IReadOnlyList<ColumnModel>> GetColumnsAsync(DbObjectRef table, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ColumnModel>>([new ColumnModel { Name = "id", DataType = "int", IsPrimaryKey = true }]);

        public Task<TableKeys> GetKeysAsync(DbObjectRef table, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TableKeys());
    }
}
