using DataDeveloper.Data.Ai.Antigravity;
using DataDeveloper.Data.Ai.Codex;

namespace DataDeveloper.Data.Ai;

public sealed record AiProviderInfo(AiProviderType ProviderType, string DisplayName, AiProviderCapabilities Capabilities);

public class AiProviderFactoryService
{
    private readonly ICliProcessRunner _runner;
    private readonly string? _sessionsRoot;
    private readonly string? _codexHome;
    private readonly string? _antigravityHome;

    /// <param name="sessionsRoot">Folder under which each connection gets its own working folder for CLI sessions; null disables sessions.</param>
    /// <param name="codexHome">The app's own config folder for Codex; without it Codex can't be used.</param>
    /// <param name="antigravityHome">The app's own folder for Antigravity; without it Antigravity can't be used.</param>
    public AiProviderFactoryService(ICliProcessRunner runner, string? sessionsRoot = null, string? codexHome = null,
        string? antigravityHome = null)
    {
        _runner = runner;
        _sessionsRoot = sessionsRoot;
        _codexHome = codexHome;
        _antigravityHome = antigravityHome;
    }

    /// <summary>The folder the CLI runs in for a connection's chats, like a project folder; null when sessions are not available.</summary>
    public string? GetSessionFolder(Guid connectionId) =>
        string.IsNullOrWhiteSpace(_sessionsRoot) ? null : Path.Combine(_sessionsRoot, connectionId.ToString("N"));

    /// <summary>The providers the app can use, in the order they are offered; the first is the default.</summary>
    public virtual IReadOnlyList<AiProviderInfo> SupportedProviders { get; } =
    [
        new(AiProviderType.ClaudeCode, ClaudeCodeAiProvider.Name, ClaudeCodeAiProvider.ProviderCapabilities),
        new(AiProviderType.Codex, CodexAiProvider.Name, CodexAiProvider.ProviderCapabilities),
        new(AiProviderType.Antigravity, AntigravityAiProvider.Name, AntigravityAiProvider.ProviderCapabilities)
    ];

    /// <summary>The provider's description, or null when the app no longer supports it.</summary>
    public AiProviderInfo? Find(AiProviderType providerType) =>
        SupportedProviders.FirstOrDefault(provider => provider.ProviderType == providerType);

    /// <summary>
    /// The provider's description; one the app no longer supports is described by name only, so its chats still show
    /// and can be deleted.
    /// </summary>
    public AiProviderInfo Describe(AiProviderType providerType) =>
        Find(providerType) ?? new AiProviderInfo(providerType, providerType.ToString(), new AiProviderCapabilities { CommandName = string.Empty });

    public virtual IAiProvider Create(AiProviderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return settings.ProviderType switch
        {
            AiProviderType.ClaudeCode => new ClaudeCodeAiProvider(_runner, settings),
            AiProviderType.Codex => new CodexAiProvider(_runner, settings, _codexHome),
            AiProviderType.Antigravity => new AntigravityAiProvider(_runner, settings, _antigravityHome),
            _ => throw new NotSupportedException($"AI provider {settings.ProviderType} is not supported.")
        };
    }
}
