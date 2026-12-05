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

    protected abstract IReadOnlyList<string> BuildArguments(AiChatRequest request, AiSessionMode mode);
    protected abstract AiChatResponse ParseOutput(string standardOutput);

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
        var result = await RunAsync(executable, BuildArguments(request, mode), BuildStandardInput(request, mode), timeout, cancellationToken, workingDirectory);

        if (!result.Started)
            return AiChatResponse.Fail(result.StartError ?? $"{DisplayName} could not be started.");

        if (result.TimedOut)
            return AiChatResponse.Fail($"{DisplayName} did not answer within {timeout.TotalSeconds:0} seconds.");

        if (result.ExitCode != 0)
        {
            // Prefer the CLI's own structured error (e.g. "Failed to authenticate"); otherwise show stderr/exit code.
            var parsedError = string.IsNullOrWhiteSpace(result.StandardOutput) ? null : ParseOutput(result.StandardOutput);
            return parsedError is { Success: false } ? parsedError : AiChatResponse.Fail(DescribeFailure(result, timeout));
        }

        return ParseOutput(result.StandardOutput);
    }
}
