using System.Text.Json;
using System.Text.Json.Nodes;

namespace DataDeveloper.Data.Ai.Codex;

/// <summary>An error answer of the app server.</summary>
public sealed class CodexRpcException(string method, int code, string message) : Exception($"{method}: {message}")
{
    public string Method { get; } = method;
    public int Code { get; } = code;
    public string ServerMessage { get; } = message;
}

/// <summary>
/// JSON-RPC over the standard input and output of <c>codex app-server</c>, one message per line. Everything is read on
/// the caller's flow: a request reads until its answer, passing the notifications it meets to
/// <see cref="NotificationReceived"/>. Every request of the server (approvals, questions to the user, tool calls of
/// the client) is refused, since the app never grants the agent anything.
/// </summary>
public sealed class CodexAppServerClient(ICliInteractiveProcess process)
{
    private const int MaxLineLength = 4 * 1024 * 1024;

    private int _nextId;

    /// <summary>Called for every notification (method and params) read while waiting for something else.</summary>
    public event Action<string, JsonObject>? NotificationReceived;

    /// <summary>Methods of the server's own requests, all of which were refused.</summary>
    public List<string> RefusedRequests { get; } = [];

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await RequestAsync("initialize", new JsonObject
        {
            ["clientInfo"] = new JsonObject { ["name"] = "datadeveloper", ["title"] = "DataDeveloper", ["version"] = "1" },
            // environments, which takes the shell, patch and image tools away, is part of the experimental API.
            ["capabilities"] = new JsonObject { ["experimentalApi"] = true }
        }, cancellationToken);
        await NotifyAsync("initialized", cancellationToken);
    }

    public async Task<JsonNode?> RequestAsync(string method, JsonObject? parameters, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        var request = new JsonObject { ["id"] = id, ["method"] = method };
        if (parameters is not null)
            request["params"] = parameters;
        await process.WriteLineAsync(request.ToJsonString(), cancellationToken);

        while (true)
        {
            var message = await ReadMessageAsync(cancellationToken);
            if (message["method"] is not null || message["id"] is not JsonValue answerId || !answerId.TryGetValue<int>(out var number) || number != id)
                continue;

            if (message["error"] is JsonObject error)
            {
                throw new CodexRpcException(method,
                    error["code"] is JsonValue code && code.TryGetValue<int>(out var value) ? value : 0,
                    error["message"]?.GetValue<string>() ?? "unknown error");
            }

            return message["result"];
        }
    }

    public Task NotifyAsync(string method, CancellationToken cancellationToken) =>
        process.WriteLineAsync(new JsonObject { ["method"] = method }.ToJsonString(), cancellationToken);

    /// <summary>Reads until the notification for which <paramref name="match"/> is true arrives, and returns its params.</summary>
    public async Task<JsonObject> WaitForNotificationAsync(Func<string, JsonObject, bool> match, CancellationToken cancellationToken)
    {
        while (true)
        {
            var message = await ReadMessageAsync(cancellationToken);
            if (message["method"]?.GetValue<string>() is { } method && message["id"] is null &&
                match(method, message["params"] as JsonObject ?? []))
                return message["params"] as JsonObject ?? [];
        }
    }

    // The next message; notifications are passed on and requests of the server answered on the way.
    private async Task<JsonObject> ReadMessageAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await process.ReadLineAsync(cancellationToken)
                       ?? throw new IOException("Codex closed its output." + Describe(process.StandardError));
            if (string.IsNullOrWhiteSpace(line))
                continue;
            if (line.Length > MaxLineLength)
                throw new IOException("Codex sent a message that is too large.");

            JsonObject message;
            try
            {
                message = JsonNode.Parse(line) as JsonObject ?? throw new IOException("Codex sent a message that is not an object.");
            }
            catch (JsonException exception)
            {
                throw new IOException("Codex sent a message that is not JSON.", exception);
            }

            if (message["method"]?.GetValue<string>() is { } method)
            {
                if (message["id"] is { } requestId)
                {
                    RefusedRequests.Add(method);
                    await process.WriteLineAsync(new JsonObject
                    {
                        ["id"] = requestId.DeepClone(),
                        ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "Refused by DataDeveloper." }
                    }.ToJsonString(), cancellationToken);
                    continue;
                }

                NotificationReceived?.Invoke(method, message["params"] as JsonObject ?? []);
            }

            return message;
        }
    }

    private static string Describe(string standardError)
    {
        var text = standardError.Trim();
        if (text.Length == 0)
            return string.Empty;
        return " " + (text.Length > 500 ? text[..500] + "..." : text);
    }
}
