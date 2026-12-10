using System.Text.Json;
using System.Text.Json.Nodes;

namespace DataDeveloper.Data.Ai.Mcp;

/// <summary>The HTTP status and JSON body that answer one message; the body is null for notifications.</summary>
public sealed record McpReply(int StatusCode, string? Body);

/// <summary>
/// The part of the Model Context Protocol a tool-only server needs (initialize, ping, tools/list and tools/call), as
/// single JSON-RPC messages with a JSON answer. It knows nothing about the transport.
/// </summary>
public sealed class McpMessageHandler
{
    public const string LatestProtocolVersion = "2025-11-25";

    private static readonly string[] SupportedProtocolVersions = ["2024-11-05", "2025-03-26", "2025-06-18", LatestProtocolVersion];

    private const int ParseError = -32700;
    private const int InvalidRequest = -32600;
    private const int MethodNotFound = -32601;
    private const int InvalidParams = -32602;

    private readonly string _serverName;
    private readonly IReadOnlyList<McpTool> _tools;
    private readonly TimeSpan _toolTimeout;

    public McpMessageHandler(string serverName, IReadOnlyList<McpTool> tools, TimeSpan? toolTimeout = null)
    {
        _serverName = serverName;
        _tools = tools;
        _toolTimeout = toolTimeout ?? TimeSpan.FromSeconds(30);
    }

    public async Task<McpReply> HandleAsync(string body, CancellationToken cancellationToken = default)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(body, documentOptions: new JsonDocumentOptions { MaxDepth = 32 });
            // Duplicate property names are only detected when the object is first read.
            if (parsed is JsonObject candidate)
                _ = candidate.Count;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return Error(null, ParseError, "The message is not valid JSON.", 400);
        }

        // Batches were dropped from the protocol and no supported client sends them.
        if (parsed is not JsonObject message)
            return Error(null, InvalidRequest, "A single JSON-RPC object is expected.", 400);

        try
        {
            return await DispatchAsync(message, cancellationToken);
        }
        catch (ArgumentException)
        {
            return Error(null, InvalidRequest, "The message has duplicate properties.", 400);
        }
    }

    private async Task<McpReply> DispatchAsync(JsonObject message, CancellationToken cancellationToken)
    {
        var id = message["id"]?.DeepClone();
        var method = ReadString(message["method"]);

        // Notifications and answers to requests (this server sends none) are only acknowledged.
        if (id is null || (method is null && (message.ContainsKey("result") || message.ContainsKey("error"))))
            return new McpReply(202, null);

        if (method is null)
            return Error(id, InvalidRequest, "The method is missing.", 400);

        var parameters = message["params"] as JsonObject;
        return method switch
        {
            "initialize" => Result(id, Initialize(parameters)),
            "ping" => Result(id, new JsonObject()),
            "tools/list" => Result(id, new JsonObject { ["tools"] = new JsonArray(_tools.Select(Describe).ToArray<JsonNode?>()) }),
            "tools/call" => await CallAsync(id, parameters, cancellationToken),
            _ => Error(id, MethodNotFound, "Method not found.")
        };
    }

    private JsonObject Initialize(JsonObject? parameters)
    {
        var requested = ReadString(parameters?["protocolVersion"]);
        return new JsonObject
        {
            ["protocolVersion"] = requested is not null && SupportedProtocolVersions.Contains(requested) ? requested : LatestProtocolVersion,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
            ["serverInfo"] = new JsonObject { ["name"] = _serverName, ["version"] = "1.0.0" }
        };
    }

    private static JsonObject Describe(McpTool tool)
    {
        var properties = new JsonObject();
        foreach (var argument in tool.Arguments)
        {
            properties[argument.Name] = new JsonObject
            {
                ["type"] = argument.Type == McpArgumentType.Integer ? "integer" : "string",
                ["description"] = argument.Description
            };
        }

        return new JsonObject
        {
            ["name"] = tool.Name,
            ["description"] = tool.Description,
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = new JsonArray(tool.Arguments.Where(a => a.Required).Select(a => (JsonNode?)JsonValue.Create(a.Name)).ToArray()),
                ["additionalProperties"] = false
            },
            ["annotations"] = new JsonObject
            {
                ["readOnlyHint"] = true,
                ["destructiveHint"] = false,
                ["idempotentHint"] = true,
                ["openWorldHint"] = false
            }
        };
    }

    private async Task<McpReply> CallAsync(JsonNode id, JsonObject? parameters, CancellationToken cancellationToken)
    {
        var name = ReadString(parameters?["name"]);
        var tool = _tools.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal));
        if (tool is null)
            return Error(id, InvalidParams, "Unknown tool.");

        if (parameters!["arguments"] is { } given && given is not JsonObject)
            return Error(id, InvalidParams, "The arguments must be an object.");

        var arguments = parameters["arguments"] as JsonObject ?? new JsonObject();
        var result = Validate(tool, arguments) is { } problem
            ? McpToolResult.Error(problem)
            : await InvokeAsync(tool, arguments, cancellationToken);

        return Result(id, new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = result.Text }),
            ["isError"] = result.IsError
        });
    }

    private async Task<McpToolResult> InvokeAsync(McpTool tool, JsonObject arguments, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_toolTimeout);

        try
        {
            // WaitAsync as well, because not every database driver stops when asked to.
            return await tool.InvokeAsync(arguments, timeout.Token).WaitAsync(timeout.Token);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception) when (timeout.IsCancellationRequested)
        {
            return McpToolResult.Error("The database took too long to answer.");
        }
        catch (Exception)
        {
            // Driver messages can name servers, users or files, which the model does not need.
            return McpToolResult.Error("The database could not be read.");
        }
    }

    private static string? Validate(McpTool tool, JsonObject arguments)
    {
        foreach (var (name, value) in arguments)
        {
            var argument = tool.Arguments.FirstOrDefault(a => a.Name == name);
            if (argument is null)
                return "Unknown argument. This tool accepts: " +
                       (tool.Arguments.Count == 0 ? "none" : string.Join(", ", tool.Arguments.Select(a => a.Name))) + ".";

            if (value is null)
                continue;

            if (argument.Type == McpArgumentType.Integer)
            {
                if (value.GetValueKind() != JsonValueKind.Number || !value.AsValue().TryGetValue<int>(out _))
                    return $"The argument {name} must be an integer.";
            }
            else if (ReadString(value) is not { } text)
            {
                return $"The argument {name} must be a string.";
            }
            else if (text.Length > argument.MaxLength)
            {
                return $"The argument {name} is too long.";
            }
        }

        var missing = tool.Arguments.FirstOrDefault(a => a.Required && arguments[a.Name] is null);
        return missing is null ? null : $"The argument {missing.Name} is required.";
    }

    private static string? ReadString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static McpReply Result(JsonNode id, JsonObject result) =>
        new(200, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }.ToJsonString());

    private static McpReply Error(JsonNode? id, int code, string message, int statusCode = 200) =>
        new(statusCode, new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
        }.ToJsonString());
}
