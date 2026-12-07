using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace DataDeveloper.Data.Ai.Mcp;

/// <summary>
/// The address and token of one set of tools. Disposing it revokes them: the token stops working and calls still
/// running are cancelled.
/// </summary>
public sealed class AiToolEndpoint : IDisposable
{
    private readonly Action _revoke;

    internal AiToolEndpoint(AiToolAccess access, Action revoke)
    {
        Access = access;
        _revoke = revoke;
    }

    public AiToolAccess Access { get; }

    public void Dispose() => _revoke();
}

/// <summary>
/// The MCP server the app hosts for the AI command line tools. It listens only on the loopback interface, on a port the
/// system picks, starts with the first endpoint and stops with the app. Every endpoint has its own address and token,
/// both held in memory only.
///
/// It speaks HTTP over a plain socket: HttpListener needs a reserved URL on Windows and a port chosen in advance, and
/// the official SDK's HTTP server would bring ASP.NET Core into a desktop app.
/// </summary>
public sealed class AiToolServer : IDisposable
{
    public const string ServerName = "datadeveloper";

    private const int MaxConnections = 16;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, Registration> _registrations = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _connections = new(MaxConnections);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly TimeSpan? _toolTimeout;
    private TcpListener? _listener;
    private int _port;
    private bool _disposed;

    public AiToolServer()
    {
    }

    public AiToolServer(TimeSpan toolTimeout) => _toolTimeout = toolTimeout;

    public bool IsListening
    {
        get
        {
            lock (_gate)
                return _listener is not null;
        }
    }

    public AiToolEndpoint Open(IReadOnlyList<McpTool> tools)
    {
        var port = EnsureStarted();
        var path = "/mcp/" + RandomHex(16);
        var token = RandomHex(32);
        var registration = new Registration(
            Encoding.UTF8.GetBytes("Bearer " + token),
            new McpMessageHandler(ServerName, tools, _toolTimeout),
            CancellationTokenSource.CreateLinkedTokenSource(_stop.Token));
        _registrations[path] = registration;

        var access = new AiToolAccess(ServerName, new Uri($"http://127.0.0.1:{port}{path}"), token, tools.Select(t => t.Name).ToList());
        return new AiToolEndpoint(access, () =>
        {
            if (_registrations.TryRemove(path, out var removed))
                removed.Revoked.Cancel();
        });
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _registrations.Clear();
            _stop.Cancel();
            _listener?.Stop();
            _listener = null;
        }
    }

    private int EnsureStarted()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listener is not null)
                return _port;

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            _listener = listener;
            _port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _ = Task.Run(() => AcceptAsync(listener, _stop.Token));
            return _port;
        }
    }

    private async Task AcceptAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken);
                if (!_connections.Wait(0))
                {
                    client.Dispose();
                    continue;
                }

                _ = Task.Run(() => ServeAsync(client, cancellationToken), CancellationToken.None);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                // One connection failed while being accepted; the listener keeps going.
                if (cancellationToken.IsCancellationRequested)
                    return;
            }
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken cancellationToken)
    {
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                McpReply reply;
                try
                {
                    reply = await HandleAsync(stream, cancellationToken);
                }
                catch (McpHttpException exception)
                {
                    reply = new McpReply(exception.StatusCode, null);
                }

                await WriteAsync(stream, reply, cancellationToken);
                await CloseAsync(client, stream, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The client went away, was too slow, or its endpoint was revoked: there is nobody to answer.
        }
        finally
        {
            _connections.Release();
        }
    }

    private async Task<McpReply> HandleAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        reading.CancelAfter(ReadTimeout);

        var request = await McpHttpRequest.ReadHeadAsync(stream, reading.Token);

        // Command line clients send no Origin; a browser page trying to reach the loopback server always does.
        if (request.Header("Origin") is not null || !IsOwnHost(request.Header("Host")))
            return new McpReply(403, null);

        // An unknown address and a wrong token look the same.
        if (!_registrations.TryGetValue(request.Path, out var registration) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(request.Header("Authorization") ?? string.Empty), registration.Authorization))
            return new McpReply(401, null);

        // No server-to-client stream and no sessions, so only POST means anything.
        if (request.Method != "POST")
            return new McpReply(405, null);

        var body = await request.ReadBodyAsync(reading.Token);
        return await registration.Handler.HandleAsync(body, registration.Revoked.Token);
    }

    private bool IsOwnHost(string? host) =>
        string.Equals(host, $"127.0.0.1:{_port}", StringComparison.Ordinal) ||
        string.Equals(host, $"localhost:{_port}", StringComparison.OrdinalIgnoreCase);

    private static async Task WriteAsync(Stream stream, McpReply reply, CancellationToken cancellationToken)
    {
        var body = reply.Body is null ? [] : Encoding.UTF8.GetBytes(reply.Body);
        var head = new StringBuilder()
            .Append("HTTP/1.1 ").Append(reply.StatusCode).Append(' ').Append(ReasonPhrase(reply.StatusCode)).Append("\r\n")
            .Append("Content-Length: ").Append(body.Length).Append("\r\n")
            .Append("Connection: close\r\n");
        if (body.Length > 0)
            head.Append("Content-Type: application/json\r\n");
        if (reply.StatusCode == 405)
            head.Append("Allow: POST\r\n");
        head.Append("\r\n");

        using var writing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        writing.CancelAfter(ReadTimeout);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), writing.Token);
        await stream.WriteAsync(body, writing.Token);
        await stream.FlushAsync(writing.Token);
    }

    /// <summary>
    /// Closing a socket with unread input resets it, and the client could lose the answer to a rejected request, so what
    /// is left is read and thrown away, briefly and up to a limit.
    /// </summary>
    private static async Task CloseAsync(TcpClient client, Stream stream, CancellationToken cancellationToken)
    {
        client.Client.Shutdown(SocketShutdown.Send);

        using var draining = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        draining.CancelAfter(TimeSpan.FromSeconds(1));
        var buffer = new byte[4096];
        var total = 0;
        int read;
        while (total <= McpHttpRequest.MaxBodyBytes && (read = await stream.ReadAsync(buffer, draining.Token)) > 0)
            total += read;
    }

    private static string ReasonPhrase(int statusCode) => statusCode switch
    {
        200 => "OK",
        202 => "Accepted",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        405 => "Method Not Allowed",
        411 => "Length Required",
        413 => "Content Too Large",
        431 => "Request Header Fields Too Large",
        _ => "Error"
    };

    private static string RandomHex(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    private sealed record Registration(byte[] Authorization, McpMessageHandler Handler, CancellationTokenSource Revoked);
}
