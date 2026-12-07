using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using DataDeveloper.Data.Ai;
using DataDeveloper.Data.Ai.Mcp;
using Xunit;

namespace DataDeveloper.Tests.Ai.Mcp;

public class AiToolServerTests : IDisposable
{
    private const string Ping = """{"jsonrpc":"2.0","id":1,"method":"ping"}""";

    private readonly AiToolServer _server = new();
    private readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(10) };

    public void Dispose()
    {
        _client.Dispose();
        _server.Dispose();
    }

    private static McpTool Tool(string name, string answer) =>
        new(name, "A tool.", [], (_, _) => Task.FromResult(new McpToolResult(answer)));

    private async Task<HttpResponseMessage> PostAsync(AiToolAccess access, string body, string? token = null, Action<HttpRequestMessage>? change = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, access.Endpoint)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? access.BearerToken);
        change?.Invoke(request);
        return await _client.SendAsync(request);
    }

    private static async Task<string> SendRawAsync(AiToolAccess access, string request)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, access.Endpoint.Port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static string Head(AiToolAccess access, string extra) =>
        $"POST {access.Endpoint.AbsolutePath} HTTP/1.1\r\nHost: 127.0.0.1:{access.Endpoint.Port}\r\nAuthorization: Bearer {access.BearerToken}\r\n{extra}\r\n";

    [Fact]
    public void Server_ListensOnlyAfterTheFirstEndpoint()
    {
        Assert.False(_server.IsListening);

        using var endpoint = _server.Open([Tool("one", "1")]);

        Assert.True(_server.IsListening);
        Assert.Equal("127.0.0.1", endpoint.Access.Endpoint.Host);
        Assert.NotEqual(0, endpoint.Access.Endpoint.Port);
        Assert.Equal(AiToolServer.ServerName, endpoint.Access.ServerName);
        Assert.Equal(["one"], endpoint.Access.AllowedTools);
    }

    [Fact]
    public async Task Request_WithTheTokenIsAnswered()
    {
        using var endpoint = _server.Open([Tool("one", "1")]);

        var response = await PostAsync(endpoint.Access, Ping);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("\"result\"", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("wrong")]
    public async Task Request_WithoutTheTokenIsRefused(string token)
    {
        using var endpoint = _server.Open([Tool("one", "1")]);

        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(endpoint.Access, Ping, token)).StatusCode);
    }

    [Fact]
    public async Task EachEndpoint_HasItsOwnTokenAddressAndTools()
    {
        using var first = _server.Open([Tool("first_tool", "1")]);
        using var second = _server.Open([Tool("second_tool", "2")]);
        const string list = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";

        Assert.NotEqual(first.Access.BearerToken, second.Access.BearerToken);
        Assert.NotEqual(first.Access.Endpoint, second.Access.Endpoint);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(second.Access, list, first.Access.BearerToken)).StatusCode);

        var answer = await (await PostAsync(first.Access, list)).Content.ReadAsStringAsync();
        Assert.Contains("first_tool", answer);
        Assert.DoesNotContain("second_tool", answer);
    }

    [Fact]
    public async Task DisposedEndpoint_StopsWorking()
    {
        using var kept = _server.Open([Tool("one", "1")]);
        var revoked = _server.Open([Tool("two", "2")]);

        revoked.Dispose();

        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(revoked.Access, Ping)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(kept.Access, Ping)).StatusCode);
    }

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("null")]
    public async Task Request_FromABrowserPageIsRefused(string origin)
    {
        using var endpoint = _server.Open([Tool("one", "1")]);

        var response = await PostAsync(endpoint.Access, Ping, change: r => r.Headers.Add("Origin", origin));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Request_ForAnotherHostNameIsRefused()
    {
        using var endpoint = _server.Open([Tool("one", "1")]);

        var response = await PostAsync(endpoint.Access, Ping, change: r => r.Headers.Host = $"attacker.example:{endpoint.Access.Endpoint.Port}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("DELETE")]
    public async Task OtherMethods_AreNotAllowed(string method)
    {
        using var endpoint = _server.Open([Tool("one", "1")]);

        var response = await PostAsync(endpoint.Access, Ping, change: r => { r.Method = new HttpMethod(method); r.Content = null; });

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Fact]
    public async Task OversizedBody_IsRefused()
    {
        using var endpoint = _server.Open([Tool("one", "1")]);

        var answer = await SendRawAsync(endpoint.Access, Head(endpoint.Access, "Content-Length: 5000000\r\n"));

        Assert.StartsWith("HTTP/1.1 413", answer);
    }

    [Fact]
    public async Task ChunkedBody_IsAccepted()
    {
        using var endpoint = _server.Open([Tool("one", "1")]);
        var chunks = $"{10:x}\r\n{Ping[..10]}\r\n{Ping.Length - 10:x}\r\n{Ping[10..]}\r\n0\r\n\r\n";

        var answer = await SendRawAsync(endpoint.Access, Head(endpoint.Access, "Transfer-Encoding: chunked\r\n") + chunks);

        Assert.StartsWith("HTTP/1.1 200", answer);
        Assert.Contains("\"result\"", answer);
    }

    [Theory]
    [InlineData("Content-Length: -1\r\n", "400")]
    [InlineData("Content-Length: 2\r\nContent-Length: 3\r\n", "400")]
    [InlineData("Content-Length: 2\r\nTransfer-Encoding: chunked\r\n", "400")]
    [InlineData("Transfer-Encoding: chunked\r\n\r\nffffffff", "400")]
    [InlineData("", "411")]
    public async Task AmbiguousFraming_IsRefused(string headers, string status)
    {
        using var endpoint = _server.Open([Tool("one", "1")]);
        var request = Head(endpoint.Access, headers);
        if (headers.Contains("ffffffff"))
            request += "\r\n";

        Assert.StartsWith("HTTP/1.1 " + status, await SendRawAsync(endpoint.Access, request));
    }

    [Fact]
    public async Task OversizedHead_IsRefused()
    {
        using var endpoint = _server.Open([Tool("one", "1")]);

        var answer = await SendRawAsync(endpoint.Access, Head(endpoint.Access, $"X-Fill: {new string('a', 20_000)}\r\n"));

        Assert.StartsWith("HTTP/1.1 431", answer);
    }

    [Fact]
    public async Task Dispose_StopsTheServer()
    {
        var endpoint = _server.Open([Tool("one", "1")]);

        _server.Dispose();

        Assert.False(_server.IsListening);
        await Assert.ThrowsAsync<HttpRequestException>(() => PostAsync(endpoint.Access, Ping));
        Assert.Throws<ObjectDisposedException>(() => _server.Open([Tool("two", "2")]));
        endpoint.Dispose();
    }
}
