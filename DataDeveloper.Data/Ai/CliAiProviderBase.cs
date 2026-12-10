namespace DataDeveloper.Data.Ai;

/// <summary>
/// What every provider built on a vendor's official command line tool shares: locating it, availability, sign-in,
/// the rule that nothing is sent while its restrictions are unconfirmed, and the life of a session. How a message is
/// exchanged is left to subclasses (see <see cref="OneShotCliAiProviderBase"/> for one process per message).
/// </summary>
public abstract class CliAiProviderBase : IAiProvider
{
    private static readonly TimeSpan AvailabilityTimeout = TimeSpan.FromSeconds(15);
    protected static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);

    private readonly ICliProcessRunner _runner;

    protected CliAiProviderBase(ICliProcessRunner runner, AiProviderSettings settings)
    {
        _runner = runner;
        Settings = settings;
    }

    protected AiProviderSettings Settings { get; }

    public abstract AiProviderType ProviderType { get; }
    public abstract string DisplayName { get; }
    public abstract AiProviderCapabilities Capabilities { get; }

    /// <summary>
    /// Confirms that the installed CLI will run with the agent's own tools blocked. Every provider has to answer this;
    /// an unconfirmed answer, or a failure while finding out, makes the provider unavailable.
    /// </summary>
    protected abstract Task<AiLockdownStatus> VerifyLockdownAsync(string executable, CancellationToken cancellationToken);

    /// <summary>Sends one message in the given session mode and reads the answer.</summary>
    protected abstract Task<AiChatResponse> ExchangeAsync(
        string executable,
        AiChatRequest request,
        AiSessionMode mode,
        TimeSpan timeout,
        CancellationToken cancellationToken);

    /// <summary>True when the failure means the CLI has no session with the id that was asked to resume.</summary>
    protected virtual bool IsMissingSession(AiChatResponse response) => false;

    /// <summary>True when the failure means a session with the id to create already exists.</summary>
    protected virtual bool IsSessionInUse(AiChatResponse response) => false;

    public virtual Task<IReadOnlyList<AiModelOption>?> ListModelsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AiModelOption>?>(null);

    public virtual Task<IReadOnlyList<AiRateLimit>?> ReadRateLimitsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AiRateLimit>?>(null);

    public virtual Task<AiAccountInfo?> ReadAccountAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<AiAccountInfo?>(null);

    public virtual void ForgetSession(AiSession session)
    {
    }

    public virtual void AllowTools(AiToolConsent consent)
    {
    }

    /// <summary>What still protects the user when they allow what the check could not confirm.</summary>
    protected virtual string ConsentAssurance =>
        "The app still runs it read-only, without the shell or web search, and declines every request to run commands or change files.";

    protected virtual IReadOnlyList<string> VersionArguments => ["--version"];

    /// <summary>Arguments of the CLI's own sign-in command, or null when it has none.</summary>
    protected virtual IReadOnlyList<string>? LoginArguments => null;

    /// <summary>Variables every process of this CLI gets, such as its own config folder.</summary>
    protected virtual IReadOnlyDictionary<string, string>? ProcessEnvironment => null;

    public async Task<AiProviderAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default)
    {
        var executable = Locate();
        if (executable is null)
            return new AiProviderAvailability(false, null, null, NotFoundMessage());

        var result = await RunAsync(executable, VersionArguments, null, AvailabilityTimeout, cancellationToken);
        if (!result.Started)
            return new AiProviderAvailability(false, executable, null, result.StartError);

        if (result.TimedOut || result.ExitCode != 0)
            return new AiProviderAvailability(false, executable, null, DescribeFailure(result, AvailabilityTimeout));

        var version = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();

        var lockdown = await CheckLockdownAsync(executable, cancellationToken);
        return lockdown.IsConfirmed
            ? new AiProviderAvailability(true, executable, version, null)
            : new AiProviderAvailability(false, executable, version, UnconfirmedMessage(lockdown), lockdown.Consent);
    }

    public virtual Task<AiChatResponse> SignInWithCodeAsync(Func<Uri?, CancellationToken, Task<string?>> askForCode,
        CancellationToken cancellationToken = default) => SignInAsync(cancellationToken);

    public virtual async Task<AiChatResponse> SignInAsync(CancellationToken cancellationToken = default)
    {
        var loginArguments = LoginArguments;
        if (loginArguments is null)
            return AiChatResponse.Fail($"{DisplayName} must be signed in from its own command line tool.");

        var executable = Locate();
        if (executable is null)
            return AiChatResponse.Fail(NotFoundMessage());

        var result = await RunAsync(executable, loginArguments, null, SignInTimeout, cancellationToken);

        if (!result.Started)
            return AiChatResponse.Fail(result.StartError ?? $"{DisplayName} could not be started.");

        if (result.TimedOut)
            return AiChatResponse.Fail("Sign in was not completed within 5 minutes.");

        if (result.ExitCode != 0)
            return AiChatResponse.Fail(DescribeFailure(result, SignInTimeout));

        var message = result.StandardOutput.Trim();
        return AiChatResponse.Ok(message.Length > 0 ? message : "Signed in.");
    }

    public async Task<AiChatResponse> SendMessageAsync(AiChatRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var executable = Locate();
        if (executable is null)
            return AiChatResponse.Fail(NotFoundMessage());

        var timeout = TimeSpan.FromSeconds(AiProviderSettings.NormalizeTimeout(Settings.TimeoutSeconds));

        if (request.Tools is not null && !Capabilities.SupportsAppTools)
            return AiChatResponse.Fail($"{DisplayName} cannot use the app's tools.");

        var lockdown = await CheckLockdownAsync(executable, cancellationToken);
        if (!lockdown.IsConfirmed)
            return AiChatResponse.Fail(UnconfirmedMessage(lockdown)) with { ToolConsent = lockdown.Consent };

        if (request.Session is not { } session || Capabilities.Sessions == AiSessionSupport.None)
            return await ExchangeAsync(executable, request, AiSessionMode.None, timeout, cancellationToken);

        // A session the provider names can only be resumed once that name is known.
        var canResume = session.Started &&
                        (Capabilities.Sessions != AiSessionSupport.ProviderAssignedId || !string.IsNullOrWhiteSpace(session.ProviderSessionId));
        if (canResume)
        {
            var resumed = await ExchangeAsync(executable, request, AiSessionMode.Resume, timeout, cancellationToken);
            if (resumed.Success || !IsMissingSession(resumed))
                return resumed;

            // The CLI lost the session (cleaned up, moved): start a new one that is told the whole conversation again.
        }

        var created = await ExchangeAsync(executable, request, AiSessionMode.Create, timeout, cancellationToken);
        if (!created.Success && IsSessionInUse(created))
        {
            // Our records said there was no session but the CLI has one (an earlier call died half way): replace it.
            ForgetSession(session);
            created = await ExchangeAsync(executable, request, AiSessionMode.Create, timeout, cancellationToken);
        }

        return created;
    }

    protected string? Locate() => CliExecutableLocator.Locate(Capabilities.CommandName, Settings.ExecutablePath);

    private async Task<AiLockdownStatus> CheckLockdownAsync(string executable, CancellationToken cancellationToken)
    {
        try
        {
            return await VerifyLockdownAsync(executable, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return AiLockdownStatus.Unconfirmed(exception.Message);
        }
    }

    private string UnconfirmedMessage(AiLockdownStatus lockdown) => lockdown.Consent is { } consent
        ? $"{consent.Description}\nYou can allow this version and use {DisplayName} anyway. {ConsentAssurance}"
        : $"{DisplayName} is not being used because its restrictions could not be confirmed: {lockdown.Reason}";

    protected Task<CliProcessResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string? standardInput,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string? workingDirectory = null,
        Func<string, bool>? continueAfterLine = null)
    {
        var (fileName, processArguments) = Launcher(executable, arguments);
        return _runner.RunAsync(
            new CliProcessRequest(fileName, processArguments, standardInput, Folder(workingDirectory), timeout, continueAfterLine,
                ProcessEnvironment),
            cancellationToken);
    }

    /// <summary>Starts the CLI to talk to it while it runs; throws <see cref="CliProcessStartException"/> when it can't start.</summary>
    protected ICliInteractiveProcess StartInteractive(
        string executable,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var variables = new Dictionary<string, string>(ProcessEnvironment ?? new Dictionary<string, string>());
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
            variables[name] = value;

        var (fileName, processArguments) = Launcher(executable, arguments);
        return _runner.StartInteractive(
            new CliProcessRequest(fileName, processArguments, null, Folder(workingDirectory), Timeout.InfiniteTimeSpan, null, variables));
    }

    // Windows can't start npm's .cmd/.bat shims directly.
    private static (string FileName, IReadOnlyList<string> Arguments) Launcher(string executable, IReadOnlyList<string> arguments) =>
        OperatingSystem.IsWindows() &&
        (executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
         executable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            ? ("cmd.exe", ["/c", executable, .. arguments])
            : (executable, arguments);

    // A neutral folder keeps the CLI from picking up project files (e.g. CLAUDE.md) from the app's folder. A session's
    // own folder is neutral too, and it is what keeps the CLI's stored sessions apart from the user's projects.
    private static string Folder(string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
            return Path.GetTempPath();

        Directory.CreateDirectory(workingDirectory);
        return workingDirectory;
    }

    protected string NotFoundMessage() =>
        $"{DisplayName} was not found. Install it, or set its executable path in Preferences.";

    protected string DescribeFailure(CliProcessResult result, TimeSpan timeout)
    {
        if (result.TimedOut)
            return $"{DisplayName} did not answer within {timeout.TotalSeconds:0} seconds.";

        var details = string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;
        details = details.Trim();
        if (details.Length > 500)
            details = details[..500] + "...";

        return string.IsNullOrEmpty(details)
            ? $"{DisplayName} exited with code {result.ExitCode}."
            : $"{DisplayName} exited with code {result.ExitCode}: {details}";
    }
}
