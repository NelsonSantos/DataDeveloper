namespace DataDeveloper.Data.Ai;

/// <param name="ContinueAfterLine">
/// Called with each line of standard output as it arrives; returning false stops the process at once (see
/// <see cref="CliProcessResult.Stopped"/>). Lines are passed without their line break.
/// </param>
public sealed record CliProcessRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string? StandardInput,
    string? WorkingDirectory,
    TimeSpan Timeout,
    Func<string, bool>? ContinueAfterLine = null);

/// <param name="Started">False when the process could not be started at all (see <paramref name="StartError"/>).</param>
/// <param name="Stopped">True when the process was stopped because <see cref="CliProcessRequest.ContinueAfterLine"/> returned false.</param>
public sealed record CliProcessResult(
    bool Started,
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut,
    string? StartError = null,
    bool Stopped = false);

public interface ICliProcessRunner
{
    Task<CliProcessResult> RunAsync(CliProcessRequest request, CancellationToken cancellationToken = default);
}
