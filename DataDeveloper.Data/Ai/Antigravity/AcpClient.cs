using System.Text.Json;
using System.Text.Json.Nodes;

namespace DataDeveloper.Data.Ai.Antigravity;

/// <summary>An error answer of the agent.</summary>
public sealed class AcpException(string method, int code, string message) : Exception($"{method}: {message}")
{
    public int Code { get; } = code;
    public string ServerMessage { get; } = message;
}

/// <summary>
/// The Agent Client Protocol (JSON-RPC 2.0 over standard input and output, one message per line), as far as the app
/// needs it. Everything is read on the caller's flow: a request reads until its answer, passing on the session updates
/// it meets and answering the agent's permission requests. Any other request of the agent is refused.
/// </summary>
public sealed class AcpClient(ICliInteractiveProcess process, Func<JsonObject, JsonObject> decidePermission)
{
    private const int MaxLineLength = 4 * 1024 * 1024;

    private int _nextId;

    /// <summary>Called with the <c>update</c> of every <c>session/update</c> notification.</summary>
    public event Action<JsonObject>? Updated;

    public Task<JsonNode?> InitializeAsync(CancellationToken cancellationToken) =>
        RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = 1,
            // Neither files nor terminals: the agent gets nothing from the app but the database tools.
            ["clientCapabilities"] = new JsonObject
            {
                ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false },
                ["terminal"] = false
            }
        }, cancellationToken);

    public async Task<JsonNode?> RequestAsync(string method, JsonObject parameters, CancellationToken cancellationToken)
    {
        var id = ++_nextId;
        await WriteAsync(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }, cancellationToken);

        while (true)
        {
            var message = await ReadAsync(cancellationToken);
            if (message["method"] is JsonValue name && name.TryGetValue<string>(out var incoming))
            {
                await HandleAsync(incoming, message, cancellationToken);
                continue;
            }

            if (message["id"] is not JsonValue answer || !answer.TryGetValue<int>(out var number) || number != id)
                continue;

            if (message["error"] is JsonObject error)
            {
                throw new AcpException(method,
                    error["code"] is JsonValue code && code.TryGetValue<int>(out var value) ? value : 0,
                    error["message"]?.ToString() ?? "unknown error");
            }

            return message["result"];
        }
    }

    private async Task HandleAsync(string method, JsonObject message, CancellationToken cancellationToken)
    {
        var parameters = message["params"] as JsonObject ?? [];
        if (message["id"] is not { } requestId)
        {
            if (method == "session/update" && parameters["update"] is JsonObject update)
                Updated?.Invoke(update);
            return;
        }

        var reply = new JsonObject { ["id"] = requestId.DeepClone() };
        if (method == "session/request_permission")
            reply["result"] = decidePermission(parameters);
        else
            reply["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Refused by DataDeveloper." };

        await WriteAsync(reply, cancellationToken);
    }

    private Task WriteAsync(JsonObject message, CancellationToken cancellationToken)
    {
        message["jsonrpc"] = "2.0";
        return process.WriteLineAsync(message.ToJsonString(), cancellationToken);
    }

    private async Task<JsonObject> ReadAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await process.ReadLineAsync(cancellationToken)
                       ?? throw new IOException("Antigravity closed its output." + Describe(process.StandardError));
            if (string.IsNullOrWhiteSpace(line))
                continue;
            if (line.Length > MaxLineLength)
                throw new IOException("Antigravity sent a message that is too large.");

            // Anything that is not a message (a log line on the wrong stream) is skipped.
            if (line.TrimStart().StartsWith('{'))
            {
                try
                {
                    if (JsonNode.Parse(line) is JsonObject message)
                        return message;
                }
                catch (JsonException exception)
                {
                    throw new IOException("Antigravity sent a message that is not JSON.", exception);
                }
            }
        }
    }

    private static string Describe(string standardError)
    {
        var text = standardError.Trim();
        if (text.Length == 0)
            return string.Empty;
        return " " + (text.Length > 500 ? text[^500..] : text);
    }
}
