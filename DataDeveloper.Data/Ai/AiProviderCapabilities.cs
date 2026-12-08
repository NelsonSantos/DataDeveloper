namespace DataDeveloper.Data.Ai;

/// <summary>A model the picker offers: the id sent to the provider and the name shown to the user.</summary>
/// <param name="Description">What the vendor says about the model, when it says something.</param>
public sealed record AiModelOption(string Id, string Label, bool IsAlias = false, string? Description = null);

/// <summary>Whether a provider keeps conversations between calls, and who names them.</summary>
public enum AiSessionSupport
{
    /// <summary>Every call is independent and carries the history.</summary>
    None,

    /// <summary>The app chooses the session id (the chat id).</summary>
    AppAssignedId,

    /// <summary>The provider chooses the id and reports it in <see cref="AiChatResponse.SessionId"/>.</summary>
    ProviderAssignedId
}

/// <summary>What a provider can do, known without starting it, so the app never has to assume a particular vendor.</summary>
public sealed record AiProviderCapabilities
{
    /// <summary>Name of the command line tool, as looked up when no path is configured.</summary>
    public required string CommandName { get; init; }

    /// <summary>The models offered when the CLI's own list can't be read (see <see cref="ListsModels"/>).</summary>
    public IReadOnlyList<AiModelOption> Models { get; init; } = [];

    /// <summary>The CLI can list the models of the signed-in account (<see cref="IAiProvider.ListModelsAsync"/>).</summary>
    public bool ListsModels { get; init; }

    /// <summary>The model a chat starts with when nothing else chose one; null leaves it to the provider.</summary>
    public string? DefaultModel { get; init; }

    /// <summary>A full model id, shown as an example where the user can type one.</summary>
    public string? ModelIdExample { get; init; }

    public bool SupportsSignIn { get; init; }
    public AiSessionSupport Sessions { get; init; }

    /// <summary>Answers carry what they consumed (<see cref="AiChatResponse.Usage"/>).</summary>
    public bool ReportsUsage { get; init; }

    /// <summary>Answers carry the state of the account's usage windows (<see cref="AiChatResponse.RateLimits"/>).</summary>
    public bool ReportsRateLimits { get; init; }

    /// <summary>The account's usage windows can be read without sending a message (<see cref="IAiProvider.ReadRateLimitsAsync"/>).</summary>
    public bool ReadsRateLimits { get; init; }

    /// <summary>The vendor's page that shows the account's usage, when there is one.</summary>
    public Uri? UsagePage { get; init; }

    /// <summary>Where <see cref="UsagePage"/> is, as the user knows it (for example "Claude").</summary>
    public string? UsagePageName { get; init; }

    /// <summary>The provider can use the tools the app offers through <see cref="AiChatRequest.Tools"/>.</summary>
    public bool SupportsAppTools { get; init; }
}

/// <summary>Where the app's own MCP server is and what the model may call there.</summary>
/// <param name="ServerName">Name the server gets in the provider's configuration.</param>
/// <param name="BearerToken">Secret of the endpoint; never part of <see cref="ToString"/>.</param>
/// <param name="AllowedTools">Tool names as the server publishes them; each provider adds its own prefixes.</param>
public sealed record AiToolAccess(string ServerName, Uri Endpoint, string BearerToken, IReadOnlyList<string> AllowedTools)
{
    public override string ToString() => $"AiToolAccess {{ ServerName = {ServerName}, Endpoint = {Endpoint}, BearerToken = *** }}";
}

/// <summary>
/// Whether a provider could confirm that the agent's own tools (shell, files, network, the user's MCP servers) are
/// blocked. A provider that cannot confirm it must not be used.
/// </summary>
public sealed record AiLockdownStatus
{
    private AiLockdownStatus(bool isConfirmed, string? reason)
    {
        IsConfirmed = isConfirmed;
        Reason = reason;
    }

    public bool IsConfirmed { get; }

    /// <summary>Why the restrictions could not be confirmed; null when they were.</summary>
    public string? Reason { get; }

    public static AiLockdownStatus Confirmed { get; } = new(true, null);

    public static AiLockdownStatus Unconfirmed(string reason) => new(false, reason);
}
