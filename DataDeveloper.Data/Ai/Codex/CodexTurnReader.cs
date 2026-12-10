using System.Text.Json.Nodes;

namespace DataDeveloper.Data.Ai.Codex;

/// <summary>Collects what the app server reports while a turn runs and turns it into the chat's answer.</summary>
public sealed class CodexTurnReader
{
    private readonly List<(string Text, string? Phase)> _messages = [];
    private readonly Dictionary<string, AiRateLimit> _rateLimits = new(StringComparer.Ordinal);
    private AiUsage? _usage;
    private string? _error;

    /// <summary>The model the thread runs on, as the server reported it when the thread started or resumed.</summary>
    public string? Model { get; set; }

    public void Observe(string method, JsonObject parameters)
    {
        switch (method)
        {
            case "item/completed" when parameters["item"] is JsonObject { } item && Text(item["type"]) == "agentMessage":
                _messages.Add((Text(item["text"]) ?? string.Empty, Text(item["phase"])));
                break;
            case "thread/tokenUsage/updated" when parameters["tokenUsage"] is JsonObject usage:
                _usage = ReadUsage(usage);
                break;
            case "account/rateLimits/updated" when parameters["rateLimits"] is JsonObject snapshot:
                foreach (var limit in ReadRateLimits(snapshot))
                    _rateLimits[limit.WindowType!] = limit;
                break;
            case "error" when parameters["willRetry"]?.GetValue<bool>() != true:
                _error = Text(parameters["error"]?["message"]) ?? _error;
                break;
        }
    }

    /// <param name="completed">Params of <c>turn/completed</c>.</param>
    /// <param name="sessionId">The thread id to report, or null for a call without a session.</param>
    public AiChatResponse ToResponse(JsonObject completed, string? sessionId)
    {
        var turn = completed["turn"] as JsonObject ?? [];
        var status = Text(turn["status"]);
        var rateLimits = _rateLimits.Count > 0 ? _rateLimits.Values.ToList() : null;

        if (status != "completed")
        {
            var reason = Text(turn["error"]?["message"]) ?? _error ?? (status == "interrupted" ? "the answer was interrupted" : $"the turn ended as {status ?? "unknown"}");
            return AiChatResponse.Fail("Codex: " + reason, rateLimits) with { Usage = _usage, SessionId = sessionId };
        }

        // Codex may comment while it works; only the final answer goes to the chat when it is marked.
        var finals = _messages.Where(message => message.Phase == "final_answer").ToList();
        var text = string.Join("\n\n", (finals.Count > 0 ? finals : _messages).Select(message => message.Text.Trim()).Where(t => t.Length > 0));
        if (text.Length == 0)
            return AiChatResponse.Fail("Codex: the answer was empty.", rateLimits) with { Usage = _usage, SessionId = sessionId };

        return new AiChatResponse(true, text, null, _usage, rateLimits, sessionId);
    }

    // The input count includes what was read from the cache.
    private AiUsage ReadUsage(JsonObject usage)
    {
        var last = usage["last"] as JsonObject ?? [];
        var input = Number(last["inputTokens"]);
        var cached = Number(last["cachedInputTokens"]);
        var written = Number(last["cacheWriteInputTokens"]);
        return new AiUsage(
            Math.Max(0, input - cached - written),
            cached,
            written,
            Number(last["outputTokens"]),
            Model: Model,
            ContextWindow: usage["modelContextWindow"] is JsonValue window && window.TryGetValue<long>(out var size) ? size : null);
    }

    public static IReadOnlyList<AiRateLimit> ReadRateLimits(JsonObject snapshot)
    {
        var limits = new List<AiRateLimit>();
        foreach (var (key, fallback) in new[] { ("primary", "primary"), ("secondary", "secondary") })
        {
            if (snapshot[key] is not JsonObject window)
                continue;

            var minutes = window["windowDurationMins"] is JsonValue value && value.TryGetValue<long>(out var length) ? length : (long?)null;
            var type = minutes switch
            {
                300 => "five_hour",
                10080 => "seven_day",
                { } other => $"{other}_minutes",
                null => fallback
            };
            var used = window["usedPercent"] is JsonValue percent && percent.TryGetValue<int>(out var share) ? share : (int?)null;
            DateTime? resetsAt = window["resetsAt"] is JsonValue reset && reset.TryGetValue<long>(out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
                : null;
            limits.Add(new AiRateLimit(used >= 100 ? "limit_reached" : "allowed", resetsAt, type, UsedPercent: used));
        }

        return limits;
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static long Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var number) ? number : 0;
}
