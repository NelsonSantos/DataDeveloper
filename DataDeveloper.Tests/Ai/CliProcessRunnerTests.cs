using DataDeveloper.Data.Ai;
using Xunit;

namespace DataDeveloper.Tests.Ai;

public class CliProcessRunnerTests
{
    private readonly CliProcessRunner _runner = new();

    [Fact]
    public async Task RunAsync_ReportsMissingExecutable()
    {
        var result = await _runner.RunAsync(new CliProcessRequest("/definitely/not/here", [], null, null, TimeSpan.FromSeconds(5)));

        Assert.False(result.Started);
        Assert.NotNull(result.StartError);
    }

    [Fact]
    public async Task RunAsync_CapturesStdoutAndPassesStdinAndArgumentsUntouched()
    {
        if (OperatingSystem.IsWindows())
            return;

        var result = await _runner.RunAsync(new CliProcessRequest("/bin/sh", ["-c", "cat; echo \"$0\"", "a b;c"], "from stdin", null, TimeSpan.FromSeconds(10)));

        Assert.True(result.Started);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("from stdina b;c\n", result.StandardOutput);
    }

    [Fact]
    public async Task RunAsync_KillsProcessThatExceedsTheTimeout()
    {
        if (OperatingSystem.IsWindows())
            return;

        var result = await _runner.RunAsync(new CliProcessRequest("/bin/sh", ["-c", "sleep 30"], null, null, TimeSpan.FromMilliseconds(300)));

        Assert.True(result.TimedOut);
    }

    [Fact]
    public async Task RunAsync_ThrowsWhenCallerCancels()
    {
        if (OperatingSystem.IsWindows())
            return;

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _runner.RunAsync(new CliProcessRequest("/bin/sh", ["-c", "sleep 30"], null, null, TimeSpan.FromSeconds(60)), cancellation.Token));
    }

    [Fact]
    public async Task RunAsync_StopsAtOnceWhenTheWatcherRefusesALine()
    {
        if (OperatingSystem.IsWindows())
            return;

        var seen = new List<string>();
        var started = DateTime.UtcNow;
        var result = await _runner.RunAsync(new CliProcessRequest(
            "/bin/sh", ["-c", "echo first; echo stop; sleep 30; echo never"], null, null, TimeSpan.FromSeconds(20),
            line => { seen.Add(line); return line != "stop"; }));

        Assert.True(result.Stopped);
        Assert.False(result.TimedOut);
        Assert.Equal(["first", "stop"], seen);
        Assert.Equal("first\nstop\n", result.StandardOutput);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task RunAsync_AWatcherThatAcceptsEverythingChangesNothing()
    {
        if (OperatingSystem.IsWindows())
            return;

        var seen = new List<string>();
        var result = await _runner.RunAsync(new CliProcessRequest(
            "/bin/sh", ["-c", "printf 'a\\r\\nb'"], null, null, TimeSpan.FromSeconds(10), line => { seen.Add(line); return true; }));

        Assert.False(result.Stopped);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("a\r\nb", result.StandardOutput);
        Assert.Equal(["a", "b"], seen);
    }
}
