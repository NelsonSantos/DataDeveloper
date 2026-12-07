using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace DataDeveloper.Data.Ai;

public sealed class CliProcessRunner : ICliProcessRunner
{
    public async Task<CliProcessResult> RunAsync(CliProcessRequest request, CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = request.FileName,
            WorkingDirectory = request.WorkingDirectory ?? string.Empty,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        // ArgumentList (never a joined string) so prompt text can't be interpreted by a shell.
        foreach (var argument in request.Arguments)
            startInfo.ArgumentList.Add(argument);

        CliExecutableLocator.ExtendPath(startInfo.Environment);

        using var process = new Process { StartInfo = startInfo };

        try
        {
            process.Start();
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return new CliProcessResult(false, -1, string.Empty, string.Empty, false, exception.Message);
        }

        using var timeoutSource = new CancellationTokenSource(request.Timeout);
        using var stopSource = new CancellationTokenSource();
        using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token, stopSource.Token);

        var outputTask = ReadOutputAsync(process.StandardOutput, request.ContinueAfterLine, stopSource);
        var errorTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            await WriteStandardInputAsync(process, request.StandardInput);
            await process.WaitForExitAsync(linkedSource.Token);
        }
        catch (OperationCanceledException)
        {
            // A CLI waiting for input that never comes would hang forever: always kill the whole tree.
            TryKill(process);
            await process.WaitForExitAsync(CancellationToken.None);

            if (cancellationToken.IsCancellationRequested)
                throw;

            var stopped = stopSource.IsCancellationRequested;
            return new CliProcessResult(true, -1, await outputTask, await errorTask, !stopped, Stopped: stopped);
        }

        var output = await outputTask;
        // The output may have been read to its end after the process exited, so the last lines can still ask to stop.
        return stopSource.IsCancellationRequested
            ? new CliProcessResult(true, -1, output, await errorTask, false, Stopped: true)
            : new CliProcessResult(true, process.ExitCode, output, await errorTask, false);
    }

    /// <summary>Reads standard output to its end, keeping it as it came, and shows each complete line to the observer.</summary>
    private static async Task<string> ReadOutputAsync(StreamReader reader, Func<string, bool>? continueAfterLine, CancellationTokenSource stop)
    {
        if (continueAfterLine is null)
            return await reader.ReadToEndAsync(CancellationToken.None);

        var output = new StringBuilder();
        var line = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer, CancellationToken.None)) > 0)
        {
            output.Append(buffer, 0, read);
            for (var index = 0; index < read; index++)
            {
                if (buffer[index] != '\n')
                {
                    line.Append(buffer[index]);
                    continue;
                }

                Observe(line.ToString().TrimEnd('\r'));
                line.Clear();
            }
        }

        if (line.Length > 0)
            Observe(line.ToString().TrimEnd('\r'));

        return output.ToString();

        void Observe(string text)
        {
            if (!stop.IsCancellationRequested && !continueAfterLine(text))
                stop.Cancel();
        }
    }

    private static async Task WriteStandardInputAsync(Process process, string? standardInput)
    {
        try
        {
            if (!string.IsNullOrEmpty(standardInput))
                await process.StandardInput.WriteAsync(standardInput);

            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The process exited before reading its input; the exit code and stderr explain why.
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
    }
}
