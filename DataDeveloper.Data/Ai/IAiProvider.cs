namespace DataDeveloper.Data.Ai;

/// <summary>
/// An AI assistant the chat can talk to. How it is reached (a process per message, a long running server, a protocol
/// such as ACP) is the implementation's business. Every implementation must fail closed: while it cannot confirm that
/// the agent's own tools are blocked, it reports itself unavailable and sends nothing to the model, unless the user has
/// allowed what it found (<see cref="AllowTools"/>).
/// </summary>
public interface IAiProvider
{
    AiProviderType ProviderType { get; }
    string DisplayName { get; }
    AiProviderCapabilities Capabilities { get; }

    /// <summary>Whether the provider is installed and its restrictions are confirmed; the detail says why not.</summary>
    Task<AiProviderAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default);

    Task<AiChatResponse> SendMessageAsync(AiChatRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// The models the CLI offers to the signed-in account, without sending anything to a model; null when the provider
    /// can't list them or the list could not be read, in which case <see cref="AiProviderCapabilities.Models"/> is used.
    /// </summary>
    Task<IReadOnlyList<AiModelOption>?> ListModelsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AiModelOption>?>(null);

    /// <summary>
    /// The state of the account's usage windows, read without sending anything to a model; null when the provider
    /// can't read them or the read failed, in which case they are known only from the answers.
    /// </summary>
    Task<IReadOnlyList<AiRateLimit>?> ReadRateLimitsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AiRateLimit>?>(null);

    /// <summary>
    /// The account the CLI is signed in as, read without sending anything to a model; null when the provider can't read
    /// it or the read failed, which says nothing about whether the user is signed in.
    /// </summary>
    Task<AiAccountInfo?> ReadAccountAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<AiAccountInfo?>(null);

    /// <summary>
    /// Records that the user allows what <paramref name="consent"/> describes, so the provider is used with that
    /// installed version from now on. No-op for providers that never ask.
    /// </summary>
    void AllowTools(AiToolConsent consent)
    {
    }

    /// <summary>Removes what the provider stored for a conversation; no-op when there is none.</summary>
    void ForgetSession(AiSession session)
    {
    }

    /// <summary>
    /// The sign-in of a vendor whose flow ends with a code the user brings back from the browser. The provider calls
    /// <paramref name="askForCode"/> with the page to sign in on (when it knows it) and gets the code, or null when the
    /// user gives up. Providers that need no code just sign in.
    /// </summary>
    Task<AiChatResponse> SignInWithCodeAsync(Func<Uri?, CancellationToken, Task<string?>> askForCode,
        CancellationToken cancellationToken = default) => SignInAsync(cancellationToken);

    /// <summary>Starts the vendor's own sign-in flow (usually opens the browser) and waits for it to finish.</summary>
    Task<AiChatResponse> SignInAsync(CancellationToken cancellationToken = default);
}
