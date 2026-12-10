using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DataDeveloper.Data.Ai.Codex;

/// <summary>
/// Stands in for the model server while the app checks Codex: Codex sends it the request it would send the vendor,
/// tools included, and gets a short answer back, or the tool call the check asks for. It listens on the loopback only,
/// for one check.
/// </summary>
internal sealed class CodexCheckModelServer : IAsyncDisposable
{
    private const int MaxHeadBytes = 16 * 1024;
    private const int MaxBodyBytes = 16 * 1024 * 1024;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource<JsonObject> _firstRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _acceptLoop;
    private readonly Func<JsonObject, JsonObject?>? _respond;
    private readonly List<JsonObject> _requests = [];
    private int _answers;

    /// <param name="respond">
    /// Picks the output item of the answer to a request (a tool call, say); null, or no function, answers "OK".
    /// </param>
    public CodexCheckModelServer(Func<JsonObject, JsonObject?>? respond = null)
    {
        _respond = respond;
        _listener.Start();
        _acceptLoop = AcceptAsync();
    }

    public Uri BaseUrl => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/v1");

    /// <summary>The first request for a model answer.</summary>
    public Task<JsonObject> FirstRequest => _firstRequest.Task;

    /// <summary>Every request for a model answer so far, in order.</summary>
    public IReadOnlyList<JsonObject> Requests
    {
        get
        {
            lock (_requests)
                return _requests.ToList();
        }
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var stream = client.GetStream();
                var (method, path, contentLength, remainder) = await ReadHeadAsync(stream, timeout.Token);

                if (method != "POST" || !path.EndsWith("/responses", StringComparison.Ordinal) || contentLength is not (>= 0 and <= MaxBodyBytes))
                {
                    await WriteAsync(stream, "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", timeout.Token);
                    return;
                }

                var body = new byte[contentLength.Value];
                var read = Math.Min(remainder.Length, body.Length);
                Array.Copy(remainder, body, read);
                while (read < body.Length)
                {
                    var count = await stream.ReadAsync(body.AsMemory(read), timeout.Token);
                    if (count == 0)
                        return;
                    read += count;
                }

                JsonObject? item = null;
                if (JsonNode.Parse(body) is JsonObject request)
                {
                    lock (_requests)
                        _requests.Add(request);
                    _firstRequest.TrySetResult(request);
                    item = _respond?.Invoke(request);
                }

                var number = Interlocked.Increment(ref _answers);
                await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n" + Answer(number, item), timeout.Token);
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or JsonException or FormatException)
            {
            }
        }
    }

    // A finished answer in the Responses API streaming format.
    private static string Answer(int number, JsonObject? item)
    {
        var events = new JsonObject[]
        {
            new() { ["type"] = "response.created", ["response"] = new JsonObject { ["id"] = $"check-{number}" } },
            new()
            {
                ["type"] = "response.output_item.done",
                ["item"] = item?.DeepClone() ?? new JsonObject
                {
                    ["type"] = "message", ["role"] = "assistant", ["id"] = $"message-{number}",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = "OK" })
                }
            },
            new()
            {
                ["type"] = "response.completed",
                ["response"] = new JsonObject
                {
                    ["id"] = $"check-{number}",
                    ["usage"] = new JsonObject { ["input_tokens"] = 1, ["output_tokens"] = 1, ["total_tokens"] = 2 }
                }
            }
        };
        return string.Concat(events.Select(e => $"event: {e["type"]}\ndata: {e.ToJsonString()}\n\n"));
    }

    private static async Task<(string Method, string Path, int? ContentLength, byte[] Remainder)> ReadHeadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxHeadBytes];
        var length = 0;
        while (true)
        {
            var end = IndexOfHeadEnd(buffer, length);
            if (end >= 0)
            {
                var head = Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n");
                var start = head[0].Split(' ');
                int? contentLength = null;
                foreach (var line in head.Skip(1))
                {
                    var colon = line.IndexOf(':');
                    if (colon > 0 && line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        contentLength = int.Parse(line[(colon + 1)..].Trim());
                }

                return (start[0], start.Length > 1 ? start[1] : string.Empty, contentLength, buffer[(end + 4)..length]);
            }

            if (length == buffer.Length)
                throw new IOException("Request head too large.");

            var read = await stream.ReadAsync(buffer.AsMemory(length), cancellationToken);
            if (read == 0)
                throw new IOException("Connection closed.");
            length += read;
        }
    }

    private static int IndexOfHeadEnd(byte[] buffer, int length)
    {
        for (var index = 0; index + 3 < length; index++)
        {
            if (buffer[index] == '\r' && buffer[index + 1] == '\n' && buffer[index + 2] == '\r' && buffer[index + 3] == '\n')
                return index;
        }

        return -1;
    }

    private static Task WriteAsync(Stream stream, string text, CancellationToken cancellationToken) =>
        stream.WriteAsync(Encoding.UTF8.GetBytes(text), cancellationToken).AsTask();

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _acceptLoop;
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }

        _stop.Dispose();
    }
}
