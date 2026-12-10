using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace DataDeveloper.Data.Ai.Antigravity;

/// <summary>Reads what the Antigravity CLI reports.</summary>
public static class AntigravityOutput
{
    /// <summary>The lines of <c>agy models</c>: an id, a tab and the name.</summary>
    public static IReadOnlyList<AiModelOption> ReadModels(string output)
    {
        var options = new List<AiModelOption>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('\t', 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && parts[0].Length > 0 && !parts[0].Contains(' '))
                options.Add(new AiModelOption(parts[0], parts[1].Length > 0 ? parts[1] : parts[0]));
        }

        return options;
    }

    /// <summary>
    /// The Gemini lines of <c>agy usage</c>, such as "Gemini Models, Weekly Limit Remaining, 92%, reset time" separated
    /// by tabs; null when there is none. The CLI reports what is left, the app shows what is used.
    /// </summary>
    public static IReadOnlyList<AiRateLimit>? ReadUsage(string output)
    {
        var limits = new List<AiRateLimit>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('\t', StringSplitOptions.TrimEntries);
            if (parts.Length < 3 || !parts[0].Contains("Gemini", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(parts[2].TrimEnd('%'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var remaining))
                continue;

            var window = parts[1].Contains("Weekly", StringComparison.OrdinalIgnoreCase) ? "seven_day"
                : parts[1].Contains("5", StringComparison.Ordinal) || parts[1].Contains("Five", StringComparison.OrdinalIgnoreCase) ? "five_hour"
                : parts[1].Replace("Limit Remaining", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
            DateTime? resetsAt = parts.Length > 3 && DateTimeOffset.TryParse(parts[3], CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var reset) ? reset.UtcDateTime : null;
            var used = Math.Clamp(100 - remaining, 0, 100);
            limits.Add(new AiRateLimit(used >= 100 ? "limit_reached" : "allowed", resetsAt, window, UsedPercent: used));
        }

        return limits.Count > 0 ? limits : null;
    }

    /// <summary>The usage of a <c>session/prompt</c> answer. Its input count does not include what came from the cache.</summary>
    public static AiUsage? ReadTokens(JsonNode? result, string? model)
    {
        if (result?["usage"] is not JsonObject usage)
            return null;

        return new AiUsage(Number(usage["inputTokens"]), Number(usage["cachedReadTokens"]), Number(usage["cachedWriteTokens"]),
            Number(usage["outputTokens"]), Model: model);
    }

    /// <summary>Collects the text of the answer from the session updates.</summary>
    public static void Append(StringBuilder text, JsonObject update)
    {
        if (update["sessionUpdate"]?.ToString() == "agent_message_chunk" && update["content"]?["text"] is JsonValue value &&
            value.TryGetValue<string>(out var chunk))
            text.Append(chunk);
    }

    private static long Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var number) ? number : 0;
}
