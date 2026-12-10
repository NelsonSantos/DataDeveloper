namespace DataDeveloper.Data.Ai;

/// <param name="ContinueAfterLine">
/// Called with each line of standard output as it arrives; returning false stops the process at once (see
/// <see cref="CliProcessResult.Stopped"/>). Lines are passed without their line break.
/// </param>
/// <param name="Environment">Variables added to the process environment, such as the CLI's own config folder.</param>
public sealed record CliProcessRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string? StandardInput,
    string? WorkingDirectory,
    TimeSpan Timeout,
    Func<string, bool>? ContinueAfterLine = null,
    IReadOnlyDictionary<string, string>? Environment = null);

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

/// <summary>
/// A CLI that keeps running while the app talks to it line by line (a JSON-RPC server over stdio, for example).
/// Disposing it kills the whole process tree.
/// </summary>
public interface ICliInteractiveProcess : IAsyncDisposable
{
    Task WriteLineAsync(string line, CancellationToken cancellationToken = default);

    /// <summary>The next line of standard output, without its line break; null once the process closed it.</summary>
    Task<string?> ReadLineAsync(CancellationToken cancellationToken = default);

    /// <summary>What the process wrote to standard error so far.</summary>
    string StandardError { get; }
}

public interface ICliProcessRunner
{
    Task<CliProcessResult> RunAsync(CliProcessRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts a process to talk to; <see cref="CliProcessRequest.StandardInput"/>, <see cref="CliProcessRequest.Timeout"/>
    /// and <see cref="CliProcessRequest.ContinueAfterLine"/> are not used. Throws <see cref="CliProcessStartException"/>
    /// when it can't be started.
    /// </summary>
    ICliInteractiveProcess StartInteractive(CliProcessRequest request) =>
        throw new NotSupportedException("This runner can't start interactive processes.");
}

public sealed class CliProcessStartException(string message, Exception? innerException = null) : Exception(message, innerException);
