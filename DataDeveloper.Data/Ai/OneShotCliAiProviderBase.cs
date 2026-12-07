namespace DataDeveloper.Data.Ai;

/// <summary>
/// A CLI run once per message in its non-interactive mode. Subclasses only decide the arguments and how to read the
/// output; process handling, timeout and error mapping live here so a CLI that changes its flags or output fails
/// visibly instead of hanging or crashing the app.
/// </summary>
public abstract class OneShotCliAiProviderBase : CliAiProviderBase
{
    protected OneShotCliAiProviderBase(ICliProcessRunner runner, AiProviderSettings settings)
        : base(runner, settings)
    {
    }

    /// <param name="toolConfigFile">
    /// The file written from <see cref="BuildToolConfiguration"/> for this call, or null when the call has no app tools.
    /// </param>
    protected abstract IReadOnlyList<string> BuildArguments(AiChatRequest request, AiSessionMode mode, string? toolConfigFile);

    protected abstract AiChatResponse ParseOutput(AiChatRequest request, string standardOutput);

    /// <summary>
    /// The contents of the file that tells the CLI where the app's tools are, or null when it needs none. The file holds
    /// the endpoint's token, so it is readable only by the user and removed as soon as the call ends.
    /// </summary>
    protected virtual string? BuildToolConfiguration(AiToolAccess tools) => null;

    /// <summary>
    /// Watches the output while the CLI runs; returning false for a line stops it at once, before the model goes on.
    /// The output read so far is then passed to <see cref="ParseOutput"/>, which must report why.
    /// </summary>
    protected virtual Func<string, bool>? CreateOutputWatcher(AiChatRequest request) => null;

    /// <summary>
    /// The prompt goes through stdin so its size and content never reach the command line. A resumed session already
    /// holds the conversation, so only the new message is sent; otherwise the earlier turns go with it.
    /// </summary>
    protected virtual string? BuildStandardInput(AiChatRequest request, AiSessionMode mode) => mode switch
    {
        AiSessionMode.Resume => request.Prompt,
        AiSessionMode.Create => AiTranscriptFormatter.Format(request with { Prompt = request.FreshPrompt ?? request.Prompt }),
        _ => AiTranscriptFormatter.Format(request)
    };

    protected override async Task<AiChatResponse> ExchangeAsync(
        string executable,
        AiChatRequest request,
        AiSessionMode mode,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var workingDirectory = mode == AiSessionMode.None ? null : request.Session?.WorkingDirectory;

        using var toolConfig = request.Tools is { } tools && BuildToolConfiguration(tools) is { } configuration
            ? PrivateTemporaryFile.Create(configuration)
            : null;

        var result = await RunAsync(
            executable,
            BuildArguments(request, mode, toolConfig?.Path),
            BuildStandardInput(request, mode),
            timeout,
            cancellationToken,
            workingDirectory,
            CreateOutputWatcher(request));

        if (!result.Started)
            return AiChatResponse.Fail(result.StartError ?? $"{DisplayName} could not be started.");

        if (result.TimedOut)
            return AiChatResponse.Fail($"{DisplayName} did not answer within {timeout.TotalSeconds:0} seconds.");

        if (result.Stopped)
        {
            var reason = ParseOutput(request, result.StandardOutput);
            return reason is { Success: false } ? reason : AiChatResponse.Fail($"{DisplayName} was stopped before it answered.");
        }

        if (result.ExitCode != 0)
        {
            // Prefer the CLI's own structured error (e.g. "Failed to authenticate"); otherwise show stderr/exit code.
            var parsedError = string.IsNullOrWhiteSpace(result.StandardOutput) ? null : ParseOutput(request, result.StandardOutput);
            return parsedError is { Success: false } ? parsedError : AiChatResponse.Fail(DescribeFailure(result, timeout));
        }

        return ParseOutput(request, result.StandardOutput);
    }
}
