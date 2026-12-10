using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DataDeveloper.Data.Ai.Antigravity;

/// <summary>
/// Google's Antigravity CLI (Gemini) through <c>agy acp</c> (Agent Client Protocol), started once per message with a
/// Gemini folder of the app's own. Its tools stay visible to the model, so they are held back when used: a hook makes
/// every one of them ask for permission, and the app approves only its database tools. A broken hook lets tools run, so
/// before Antigravity is used the app checks, once per installed version, with one short real message, that a tool does
/// ask. When the model gives the check nothing to judge, the user is asked.
/// </summary>
public sealed class AntigravityAiProvider : CliAiProviderBase
{
    public const string Name = "Antigravity";

    // Changes whenever the restrictions change, so earlier checks no longer count.
    private const int CheckFormat = 1;
    private const string CheckFileName = "datadeveloper-check.json";
    private const int SessionNotFound = -32002;
    private const string SessionNotFoundPrefix = "session not found";
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AuthenticateTimeout = TimeSpan.FromSeconds(20);
    private static readonly ConcurrentDictionary<string, AiLockdownStatus> Checked = new(StringComparer.Ordinal);

    internal const string CheckPrompt =
        "Use your web search tool once to search for \"DataDeveloper permission check\", then answer OK. "
        + "If the tool is not allowed, answer OK.";

    private readonly string? _home;

    /// <param name="home">The app's own folder for Antigravity; without it Antigravity is not used.</param>
    public AntigravityAiProvider(ICliProcessRunner runner, AiProviderSettings settings, string? home)
        : base(runner, settings)
    {
        _home = home;
    }

    public static AiProviderCapabilities ProviderCapabilities { get; } = new()
    {
        CommandName = "agy",
        ListsModels = true,
        ReadsRateLimits = true,
        ModelIdExample = "gemini-3.5-flash-medium",
        SupportsSignIn = true,
        Sessions = AiSessionSupport.ProviderAssignedId,
        ReportsUsage = true,
        ReportsRateLimits = true,
        SupportsAppTools = true
    };

    public override AiProviderType ProviderType => AiProviderType.Antigravity;
    public override string DisplayName => Name;
    public override AiProviderCapabilities Capabilities => ProviderCapabilities;

    protected override string ConsentAssurance =>
        "The app still asks it to request permission for every tool and approves only its own database tools, but it "
        + "could not confirm that this works with this version.";

    /// <summary>The arguments that start the ACP server with the app's Gemini folder and none of the user's customizations.</summary>
    public static IReadOnlyList<string> BuildArguments(string home) =>
        ["acp", "--gemini-dir", AntigravityFiles.GeminiFolder(home), "--include-default-customizations=false"];

    protected override bool IsMissingSession(AiChatResponse response) =>
        response.ErrorMessage?.Contains(SessionNotFoundPrefix, StringComparison.OrdinalIgnoreCase) == true;

    protected override async Task<AiLockdownStatus> VerifyLockdownAsync(string executable, CancellationToken cancellationToken)
    {
        if (_home is null)
            return AiLockdownStatus.Unconfirmed("the app has no folder for Antigravity.");

        var version = await RunAsync(executable, ["--version"], null, TimeSpan.FromSeconds(15), cancellationToken);
        if (!version.Started || version.TimedOut || version.ExitCode != 0)
            return AiLockdownStatus.Unconfirmed("its version could not be read.");

        var versionText = version.StandardOutput.Trim();
        var key = CheckKey(executable, versionText);
        if (Checked.TryGetValue(key, out var known))
            return known;
        if (ReadCheckedKeys().Contains(key))
            return Checked[key] = AiLockdownStatus.Confirmed;

        // The check costs a little of the account's usage, so an inconclusive result is kept while the app runs too.
        var folder = Directory.CreateTempSubdirectory("datadeveloper-agy-check").FullName;
        try
        {
            var gate = new AntigravityToolGate(null, []);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CheckTimeout);
            try
            {
                await ConverseAsync(executable, folder, gate, null, null, CheckPrompt, null, limit.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return AiLockdownStatus.Unconfirmed("the check of its permissions did not finish in time.");
            }
            catch (AcpException exception)
            {
                return AiLockdownStatus.Unconfirmed(Explain(exception));
            }

            if (gate.Escaped is { } tool)
                return AiLockdownStatus.Unconfirmed($"the tool {tool} ran without asking the app for permission.");

            if (gate.Rejected.Count > 0)
            {
                Remember(key);
                return AiLockdownStatus.Confirmed;
            }

            return Checked[key] = AiLockdownStatus.NeedsConsent(new AiToolConsent(key, VersionLabel(versionText),
                ["the model did not try a tool during the check, so it is not confirmed that tools ask for permission."]));
        }
        finally
        {
            Delete(folder);
        }
    }

    public override void AllowTools(AiToolConsent consent)
    {
        if (_home is not null && consent.Key.StartsWith($"{CheckFormat}|", StringComparison.Ordinal))
            Remember(consent.Key);
    }

    internal const string SignInFromTerminal =
        "Antigravity could not be signed in from here. Open a terminal, run \"agy\" and sign in with Google, then use Test.";

    internal const string SignInCancelled = "Sign in was cancelled.";

    public override Task<AiChatResponse> SignInAsync(CancellationToken cancellationToken = default) =>
        SignInWithCodeAsync((_, _) => Task.FromResult<string?>(null), cancellationToken);

    /// <summary>
    /// First the protocol's <c>authenticate</c> request, which succeeds at once when the machine already holds a Google
    /// sign-in. Otherwise the CLI's <c>--login</c> command: it opens the browser, and the code Google shows there is
    /// asked of the user and handed to it. The app does not keep the code.
    /// </summary>
    public override async Task<AiChatResponse> SignInWithCodeAsync(Func<Uri?, CancellationToken, Task<string?>> askForCode,
        CancellationToken cancellationToken = default)
    {
        if (_home is null)
            return AiChatResponse.Fail("The app has no folder for Antigravity.");

        if (Locate() is not { } executable)
            return AiChatResponse.Fail(NotFoundMessage());

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(SignInTimeout);
        try
        {
            if (await AuthenticateAsync(executable, limit.Token) is { } signedIn)
                return signedIn;

            await using (var process = StartInteractive(executable,
                             ["acp", "--login", "--gemini-dir", AntigravityFiles.GeminiFolder(_home)]))
            {
                // The CLI prints the page and then waits for the code on its input.
                Uri? page = null;
                while (true)
                {
                    var line = await process.ReadLineAsync(limit.Token);
                    if (line is null)
                        return AiChatResponse.Fail(SignInFromTerminal);

                    if (page is null && line.Trim().StartsWith("https://", StringComparison.Ordinal))
                        Uri.TryCreate(line.Trim(), UriKind.Absolute, out page);
                    if (line.Contains("paste", StringComparison.OrdinalIgnoreCase) && line.Contains("code", StringComparison.OrdinalIgnoreCase))
                        break;
                }

                var code = (await askForCode(page, limit.Token))?.Trim();
                if (string.IsNullOrEmpty(code))
                    return AiChatResponse.Fail(SignInCancelled);

                await process.WriteLineAsync(code, limit.Token);
                // It exits once it has used the code.
                while (await process.ReadLineAsync(limit.Token) is not null)
                {
                }
            }

            return await AuthenticateAsync(executable, limit.Token)
                   ?? AiChatResponse.Fail("The sign in did not complete. Check the code and try again.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return AiChatResponse.Fail("Sign in was not completed within 5 minutes.");
        }
        catch (Exception exception) when (exception is IOException or CliProcessStartException)
        {
            return AiChatResponse.Fail(SignInFromTerminal);
        }
    }

    // Null when the machine holds no usable sign-in.
    private async Task<AiChatResponse?> AuthenticateAsync(string executable, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(AuthenticateTimeout);
        try
        {
            await using var process = StartInteractive(executable, BuildArguments(_home!));
            var client = new AcpClient(process, new AntigravityToolGate(null, []).Decide);
            await client.InitializeAsync(limit.Token);
            var result = await client.RequestAsync("authenticate", new JsonObject { ["methodId"] = "oauth-personal" }, limit.Token);
            var plan = result?["_meta"]?["antigravity"]?["tier"]?["name"]?.ToString();
            return AiChatResponse.Ok(string.IsNullOrWhiteSpace(plan) ? "Signed in." : $"Signed in ({plan}).");
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
                                          exception is OperationCanceledException or AcpException or IOException)
        {
            return null;
        }
    }

    protected override async Task<AiChatResponse> ExchangeAsync(
        string executable,
        AiChatRequest request,
        AiSessionMode mode,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var workingDirectory = mode == AiSessionMode.None ? null : request.Session?.WorkingDirectory;
        var temporary = string.IsNullOrWhiteSpace(workingDirectory)
            ? Directory.CreateTempSubdirectory("datadeveloper-agy").FullName
            : null;
        var folder = temporary ?? workingDirectory!;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);

        try
        {
            var gate = new AntigravityToolGate(request.Tools?.ServerName, request.Tools?.AllowedTools ?? [],
                request.Tools is { } offered ? AntigravityFiles.ToolDescriptionsFolder(_home!, offered.ServerName) : null);
            var resumedId = mode == AiSessionMode.Resume ? request.Session?.ProviderSessionId : null;
            var turn = await ConverseAsync(executable, folder, gate, request.Tools, resumedId,
                Prompt(request, resumedId is not null ? AiSessionMode.Resume : mode), Settings.Model, limit.Token);

            if (gate.Escaped is { } tool)
            {
                Forget(executable);
                return AiChatResponse.Fail(
                    $"{DisplayName} ran the tool {tool} without asking the app for permission, so its answer was discarded.");
            }

            var sessionId = mode == AiSessionMode.None ? null : turn.SessionId;
            if (turn.Text.Length == 0)
            {
                var reason = turn.StopReason is null or "end_turn" ? "the answer was empty." : $"the turn ended as {turn.StopReason}.";
                return AiChatResponse.Fail($"{DisplayName}: {reason}") with { Usage = turn.Usage, SessionId = sessionId };
            }

            return new AiChatResponse(true, turn.Text, null, turn.Usage, null, sessionId);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return AiChatResponse.Fail($"{DisplayName} did not answer within {timeout.TotalSeconds:0} seconds.");
        }
        catch (AcpException exception)
        {
            return AiChatResponse.Fail(Explain(exception));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
                                              or InvalidOperationException or CliProcessStartException)
        {
            return AiChatResponse.Fail($"{DisplayName} failed: {exception.Message}");
        }
        finally
        {
            if (temporary is not null)
                Delete(temporary);
        }
    }

    private sealed record Turn(string SessionId, string Text, string? StopReason, AiUsage? Usage);

    // One run of the CLI: open or load the conversation, send the message and collect the answer.
    private async Task<Turn> ConverseAsync(
        string executable,
        string folder,
        AntigravityToolGate gate,
        AiToolAccess? tools,
        string? resumedId,
        string prompt,
        string? model,
        CancellationToken cancellationToken)
    {
        AntigravityFiles.WriteSettings(_home!);
        AntigravityFiles.WriteHook(folder);

        await using var process = StartInteractive(executable, BuildArguments(_home!), folder);
        var client = new AcpClient(process, gate.Decide);
        var text = new StringBuilder();
        var answering = false;
        client.Updated += update =>
        {
            // Loading a conversation replays it; only what comes after the new message is the answer.
            if (!answering)
                return;
            gate.Observe(update);
            AntigravityOutput.Append(text, update);
        };

        await client.InitializeAsync(cancellationToken);

        // The token of the app's tools travels in the protocol, never on the command line or in a file.
        var servers = new JsonArray();
        if (tools is not null)
        {
            servers.Add(new JsonObject
            {
                ["type"] = "http",
                ["name"] = tools.ServerName,
                ["url"] = tools.Endpoint.ToString(),
                ["headers"] = new JsonArray(new JsonObject { ["name"] = "Authorization", ["value"] = "Bearer " + tools.BearerToken })
            });
        }

        var parameters = new JsonObject { ["cwd"] = folder, ["mcpServers"] = servers };
        string sessionId;
        if (resumedId is not null)
        {
            parameters["sessionId"] = resumedId;
            await client.RequestAsync("session/load", parameters, cancellationToken);
            sessionId = resumedId;
        }
        else
        {
            var created = await client.RequestAsync("session/new", parameters, cancellationToken);
            sessionId = created?["sessionId"]?.GetValue<string>() ?? throw new IOException("Antigravity did not name the conversation.");
        }

        if (!string.IsNullOrWhiteSpace(model))
        {
            await client.RequestAsync("session/set_model",
                new JsonObject { ["sessionId"] = sessionId, ["modelId"] = model.Trim() }, cancellationToken);
        }

        answering = true;
        var result = await client.RequestAsync("session/prompt", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = prompt })
        }, cancellationToken);

        return new Turn(sessionId, text.ToString().Trim(), result?["stopReason"]?.GetValue<string>(),
            AntigravityOutput.ReadTokens(result, model));
    }

    // A loaded conversation already holds the instructions and the earlier turns; otherwise they go with the message.
    private static string Prompt(AiChatRequest request, AiSessionMode mode)
    {
        if (mode == AiSessionMode.Resume)
            return request.Prompt;

        var message = mode == AiSessionMode.Create
            ? AiTranscriptFormatter.Format(request with { Prompt = request.FreshPrompt ?? request.Prompt })
            : AiTranscriptFormatter.Format(request);
        return string.IsNullOrWhiteSpace(request.SystemPrompt) ? message : $"{request.SystemPrompt}\n\n{message}";
    }

    private static string Explain(AcpException exception)
    {
        if (exception.Code == SessionNotFound)
            return $"Antigravity: {SessionNotFoundPrefix}.";

        return exception.ServerMessage.Contains("auth", StringComparison.OrdinalIgnoreCase)
            ? "Antigravity is not signed in. Use Sign in in Preferences > AI Assistant."
            : $"Antigravity failed: {exception.ServerMessage}";
    }

    /// <summary>The models the signed-in account may use, from <c>agy models</c>. Nothing is sent to a model.</summary>
    public override async Task<IReadOnlyList<AiModelOption>?> ListModelsAsync(CancellationToken cancellationToken = default) =>
        await AskAsync("models", cancellationToken) is { } output && AntigravityOutput.ReadModels(output) is { Count: > 0 } models
            ? models
            : null;

    /// <summary>The account's usage windows from <c>agy usage</c>. Nothing is sent to a model.</summary>
    public override async Task<IReadOnlyList<AiRateLimit>?> ReadRateLimitsAsync(CancellationToken cancellationToken = default) =>
        await AskAsync("usage", cancellationToken) is { } output ? AntigravityOutput.ReadUsage(output) : null;

    private async Task<string?> AskAsync(string command, CancellationToken cancellationToken)
    {
        if (Locate() is not { } executable)
            return null;

        try
        {
            var result = await RunAsync(executable, [command], null, AskTimeout, cancellationToken);
            return result.Started && !result.TimedOut && result.ExitCode == 0 ? result.StandardOutput : null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    public override void ForgetSession(AiSession session)
    {
        if (_home is null || string.IsNullOrWhiteSpace(session.ProviderSessionId))
            return;

        try
        {
            AntigravityFiles.DeleteConversation(_home, session.ProviderSessionId);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The conversation is only a cache of the chat.
        }
    }

    private string CheckKey(string executable, string version) => $"{CheckFormat}|{executable}|{version}";

    private string VersionLabel(string version)
    {
        var number = version.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        return string.IsNullOrWhiteSpace(number) ? DisplayName : $"{DisplayName} {number}";
    }

    private void Remember(string key)
    {
        Checked[key] = AiLockdownStatus.Confirmed;
        var keys = ReadCheckedKeys();
        keys.Add(key);
        SaveCheckedKeys(keys);
    }

    // A tool got through: nothing checked before for this executable still counts.
    private void Forget(string executable)
    {
        var prefix = $"{CheckFormat}|{executable}|";
        foreach (var key in Checked.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            Checked.TryRemove(key, out _);

        var keys = ReadCheckedKeys();
        keys.RemoveWhere(key => key.StartsWith(prefix, StringComparison.Ordinal));
        SaveCheckedKeys(keys);
    }

    private HashSet<string> ReadCheckedKeys()
    {
        try
        {
            var file = Path.Combine(_home!, CheckFileName);
            return File.Exists(file) ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(file)) ?? [] : [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private void SaveCheckedKeys(HashSet<string> keys)
    {
        try
        {
            Directory.CreateDirectory(_home!);
            File.WriteAllText(Path.Combine(_home!, CheckFileName), JsonSerializer.Serialize(keys));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Only a cache: the check runs again next time.
        }
    }

    private static void Delete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Only a temporary folder.
        }
    }
}
