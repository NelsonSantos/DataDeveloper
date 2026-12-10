namespace DataDeveloper.Data.Ai;

/// <summary>One thing the assistant can't do, and why.</summary>
public sealed record AiLimitItem(string Title, string Reason);

/// <summary>What the assistant can and can't do, as shown to the user.</summary>
/// <param name="Note">What differs for the provider, when something does.</param>
public sealed record AiAssistantLimitsText(
    string Intro,
    IReadOnlyList<string> Can,
    IReadOnlyList<AiLimitItem> Off,
    string? Note)
{
    public bool HasNote => !string.IsNullOrEmpty(Note);
}

/// <summary>
/// The explanation of what the assistant can do and why the rest is turned off. The text is the same for every
/// provider; <see cref="For"/> adds a note only where a provider's restrictions differ.
/// </summary>
public static class AiAssistantLimits
{
    public const string Intro =
        "The assistant sees database metadata: table and column names, comments and the SQL from the editor. "
        + "Everything that could send that data out, or bring instructions in from outside, is turned off.";

    public static IReadOnlyList<string> Can { get; } =
    [
        "Read table and column metadata through the app's own tools.",
        "Answer from the SQL and the objects you attach to the chat."
    ];

    public static IReadOnlyList<AiLimitItem> Off { get; } =
    [
        new("Web search",
            "A search sends a query written by the model to the internet. Text planted in the database, such as a column "
            + "comment, could make the model put schema details into it, and the pages that come back are untrusted text "
            + "that can try to steer the model."),
        new("Shell and commands",
            "A shell could read files, use stored credentials or reach other systems."),
        new("Browser and computer use",
            "A browser could read pages and sessions that belong to you."),
        new("Editing files",
            "The assistant answers in the chat; it does not change anything on disk."),
        new("Sub-agents, plugins, hooks, skills and your own MCP servers",
            "They bring in tools and instructions from outside the app.")
    ];

    public static AiAssistantLimitsText For(AiProviderType providerType) => new(Intro, Can, Off, NoteFor(providerType));

    private static string? NoteFor(AiProviderType providerType) => providerType switch
    {
        AiProviderType.ClaudeCode =>
            "Claude Code is started without its built-in tools, with slash commands off and only the app's tools allowed.",
        AiProviderType.Codex =>
            "Codex runs read-only and answers no request to run commands or change files. The app checks the installed "
            + "version and asks before using one that has a tool it could not confirm is blocked.",
        AiProviderType.Antigravity =>
            "Antigravity still shows its tools to the model, so they are blocked when used: each one asks the app for "
            + "permission and only the database tools are approved. The app checks this with one short message once per "
            + "installed version.",
        _ => null
    };
}
