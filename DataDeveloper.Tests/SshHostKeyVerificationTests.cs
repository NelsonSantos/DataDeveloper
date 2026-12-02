using Avalonia.Media;
using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Services.Ssh;
using DataDeveloper.Enums;
using DataDeveloper.Services;
using DataDeveloper.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DataDeveloper.Tests;

public class SshHostKeyVerificationTests : IDisposable
{
    private sealed class FakePrompt : ISshHostKeyPrompt
    {
        public bool AcceptNew { get; set; }
        public bool Forget { get; set; }
        private int _newKeyQuestions;
        private int _forgetQuestions;

        public int NewKeyQuestions => Volatile.Read(ref _newKeyQuestions);
        public int ForgetQuestions => Volatile.Read(ref _forgetQuestions);
        public TaskCompletionSource<bool>? PendingAnswer { get; set; }

        public Task<bool> ConfirmNewHostKeyAsync(SshHostKey presented)
        {
            Interlocked.Increment(ref _newKeyQuestions);
            return PendingAnswer?.Task ?? Task.FromResult(AcceptNew);
        }

        public Task<bool> ConfirmForgetHostKeyAsync(SshHostKey saved, SshHostKey presented)
        {
            Interlocked.Increment(ref _forgetQuestions);
            return Task.FromResult(Forget);
        }
    }

    /// <summary>Behaves like the SSH client: the handshake only succeeds when the verifier trusts the server's key.</summary>
    private sealed class FakeServer : ISshTunnelClientFactory
    {
        private readonly ISshHostKeyVerifier _verifier;

        public FakeServer(ISshHostKeyVerifier verifier) => _verifier = verifier;

        public SshHostKey HostKey { get; set; } = Key(1);
        // Updated from the thread pool by concurrent tunnels, so the counters must be atomic.
        private int _attempts;
        private int _openedSessions;

        public int Attempts => Volatile.Read(ref _attempts);
        public int OpenedSessions => Volatile.Read(ref _openedSessions);
        public Func<int, SshHostKey>? KeyPerAttempt { get; set; }

        public ISshTunnelClient Create(SshTunnelRequest request, int localPort) => new Client(this);

        private sealed class Client(FakeServer server) : ISshTunnelClient
        {
            public bool IsOpen { get; set; }
            public int LocalPort => 50000;

            public Task OpenAsync(CancellationToken cancellationToken)
            {
                var attempt = Interlocked.Increment(ref server._attempts) - 1;
                var key = server.KeyPerAttempt?.Invoke(attempt) ?? server.HostKey;

                if (!server._verifier.IsTrusted(key))
                    throw new SshTunnelException(SshTunnelError.HostKeyRejected, "not trusted") { HostKey = key };

                Interlocked.Increment(ref server._openedSessions);
                IsOpen = true;
                return Task.CompletedTask;
            }

            public void Dispose() => IsOpen = false;
        }
    }

    private readonly string _tempDirectory;
    private readonly FakePrompt _prompt = new();

    public SshHostKeyVerificationTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "DataDeveloperTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);
    }

    private SqliteSshHostKeyStore CreateStore() => new(Path.Combine(_tempDirectory, "state", "DataDeveloper.db"));

    private static SshHostKey Key(byte seed, string host = "bastion.example", int port = 22, string algorithm = "ssh-ed25519") =>
        new(host, port, algorithm, $"fingerprint-{seed}", [seed, 2, 3]);

    private static SshTunnelRequest Request(string remoteHost = "db.internal") =>
        new("bastion.example", 22, "tunnel", SshAuthenticationMethod.Password, "secret", "", "", remoteHost, 5432);

    private (SshTunnelService Service, FakeServer Server) CreateService(SqliteSshHostKeyStore store)
    {
        var verifier = new SshKnownHostsVerifier(store, _prompt);
        var server = new FakeServer(verifier);
        return (new SshTunnelService(server, verifier), server);
    }

    /// <summary>Polls a condition, failing the test instead of hanging the run when it never becomes true.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("The condition was not met within 10 seconds.");

            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task FirstUse_AsksTheUser_AndStoresTheAcceptedKey()
    {
        var store = CreateStore();
        _prompt.AcceptNew = true;
        var (service, server) = CreateService(store);

        using var lease = await service.AcquireAsync(Request());

        Assert.Equal(1, _prompt.NewKeyQuestions);
        Assert.Equal(2, server.Attempts);
        Assert.Equal(1, server.OpenedSessions);
        Assert.Equal("fingerprint-1", store.Find("bastion.example", 22)!.FingerprintSha256);
    }

    [Fact]
    public async Task AcceptedKey_ConnectsWithoutAsking_EvenAfterRestarting()
    {
        CreateStore().Save(Key(1));
        var (service, server) = CreateService(CreateStore());

        using var lease = await service.AcquireAsync(Request());

        Assert.Equal(0, _prompt.NewKeyQuestions);
        Assert.Equal(1, server.Attempts);
    }

    [Fact]
    public async Task RejectedKey_CancelsTheConnection_AndStoresNothing()
    {
        var store = CreateStore();
        var (service, server) = CreateService(store);

        var exception = await Assert.ThrowsAsync<SshTunnelException>(() => service.AcquireAsync(Request()));

        Assert.Equal(SshTunnelError.HostKeyRejected, exception.Error);
        Assert.Equal(0, server.OpenedSessions);
        Assert.Null(store.Find("bastion.example", 22));
    }

    [Fact]
    public async Task ChangedKey_BlocksTheConnection_AndKeepsTheSavedKey()
    {
        var store = CreateStore();
        store.Save(Key(1));
        _prompt.AcceptNew = true;
        var (service, server) = CreateService(store);
        server.HostKey = Key(9);

        var exception = await Assert.ThrowsAsync<SshTunnelException>(() => service.AcquireAsync(Request()));

        Assert.Equal(SshTunnelError.HostKeyRejected, exception.Error);
        Assert.Contains("fingerprint-1", exception.Message);
        Assert.Contains("fingerprint-9", exception.Message);
        Assert.Equal(1, _prompt.ForgetQuestions);
        Assert.Equal(0, _prompt.NewKeyQuestions);
        Assert.Equal(0, server.OpenedSessions);
        Assert.Equal("fingerprint-1", store.Find("bastion.example", 22)!.FingerprintSha256);
    }

    [Fact]
    public async Task ChangedKey_IsReplacedOnlyAfterForgettingAndAcceptingTheNewOne()
    {
        var store = CreateStore();
        store.Save(Key(1));
        _prompt.Forget = true;
        _prompt.AcceptNew = true;
        var (service, server) = CreateService(store);
        server.HostKey = Key(9);

        // Forgetting does not let the current attempt through.
        await Assert.ThrowsAsync<SshTunnelException>(() => service.AcquireAsync(Request()));
        Assert.Null(store.Find("bastion.example", 22));
        Assert.Equal(0, server.OpenedSessions);

        using var lease = await service.AcquireAsync(Request());

        Assert.Equal(1, _prompt.NewKeyQuestions);
        Assert.Equal("fingerprint-9", store.Find("bastion.example", 22)!.FingerprintSha256);
    }

    [Fact]
    public async Task AKeyThatChangesBetweenAttempts_IsNotAccepted()
    {
        var store = CreateStore();
        _prompt.AcceptNew = true;
        var (service, server) = CreateService(store);
        server.KeyPerAttempt = attempt => Key((byte)(attempt + 1));

        var exception = await Assert.ThrowsAsync<SshTunnelException>(() => service.AcquireAsync(Request()));

        Assert.Equal(SshTunnelError.HostKeyRejected, exception.Error);
        Assert.Equal(2, server.Attempts);
        Assert.Equal(0, server.OpenedSessions);
        Assert.Equal("fingerprint-1", store.Find("bastion.example", 22)!.FingerprintSha256);
    }

    [Fact]
    public async Task TunnelsToTheSameServer_AskOnlyOnce()
    {
        _prompt.PendingAnswer = new TaskCompletionSource<bool>();
        var (service, server) = CreateService(CreateStore());

        var first = service.AcquireAsync(Request("a.internal"));
        var second = service.AcquireAsync(Request("b.internal"));
        await WaitUntilAsync(() => server.Attempts >= 2);
        _prompt.PendingAnswer.SetResult(true);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, _prompt.NewKeyQuestions);
    }

    [Fact]
    public async Task ClosingWhileAsking_StoresNothing()
    {
        _prompt.PendingAnswer = new TaskCompletionSource<bool>();
        var store = CreateStore();
        var (service, _) = CreateService(store);

        var pending = service.AcquireAsync(Request());
        await WaitUntilAsync(() => _prompt.NewKeyQuestions > 0);
        service.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        _prompt.PendingAnswer.SetResult(true);
        Assert.Null(store.Find("bastion.example", 22));
    }

    [Theory]
    [InlineData("ssh-ed25519", 1, true)]
    [InlineData("ssh-ed25519", 9, false)]
    [InlineData("ssh-rsa", 1, false)]
    public void Verifier_TrustsOnlyTheSavedKeyAndAlgorithm(string algorithm, byte seed, bool trusted)
    {
        var store = CreateStore();
        store.Save(Key(1));

        var verifier = new SshKnownHostsVerifier(store, _prompt);

        Assert.Equal(trusted, verifier.IsTrusted(Key(seed, algorithm: algorithm)));
    }

    [Fact]
    public void Store_KeepsOneKeyPerHostAndPort_IgnoringHostCase()
    {
        var store = CreateStore();
        store.Save(Key(1));
        store.Save(Key(2, port: 2222));
        store.Save(Key(3, host: "BASTION.example"));

        Assert.Equal("fingerprint-3", store.Find("Bastion.Example", 22)!.FingerprintSha256);
        Assert.Equal([3, 2, 3], store.Find("bastion.example", 22)!.Key);
        Assert.Equal("fingerprint-2", store.Find("bastion.example", 2222)!.FingerprintSha256);

        store.Remove("bastion.example", 22);

        Assert.Null(store.Find("bastion.example", 22));
        Assert.NotNull(store.Find("bastion.example", 2222));
    }

    [Theory]
    [InlineData(DialogResult.Yes, true)]
    [InlineData(DialogResult.Cancel, false)]
    [InlineData(DialogResult.No, false)]
    [InlineData(default(DialogResult), false)]
    public async Task Dialog_AcceptsOnlyAnExplicitConfirmation(DialogResult answer, bool accepted)
    {
        var prompt = new SshHostKeyDialogPrompt(_ => Task.FromResult(answer));

        Assert.Equal(accepted, await prompt.ConfirmNewHostKeyAsync(Key(1)));
        Assert.Equal(accepted, await prompt.ConfirmForgetHostKeyAsync(Key(1), Key(9)));
    }

    [Fact]
    public async Task Dialog_ShowsTheFingerprints_AndDefaultsToCancel()
    {
        var shown = new List<AppDialogViewModel>();
        var prompt = new SshHostKeyDialogPrompt(viewModel =>
        {
            shown.Add(viewModel);
            return Task.FromResult(DialogResult.Cancel);
        });

        await prompt.ConfirmNewHostKeyAsync(Key(1));
        await prompt.ConfirmForgetHostKeyAsync(Key(1), Key(9));

        Assert.Contains("SHA256:fingerprint-1", shown[0].Message);
        Assert.Contains("SHA256:fingerprint-1", shown[1].Message);
        Assert.Contains("SHA256:fingerprint-9", shown[1].Message);
        Assert.All(shown, viewModel =>
        {
            var defaultButton = Assert.Single(viewModel.Buttons, button => button.IsDefault);
            Assert.Equal(DialogResult.Cancel, defaultButton.Result);
            Assert.True(defaultButton.IsCancel);
        });
    }

    /// <summary>The question comes from the thread opening the tunnel, but the dialog is drawn by the UI one.</summary>
    [Fact]
    public async Task Dialog_BuiltOffTheUiThread_UsesNoThreadBoundBrush()
    {
        var shown = new List<AppDialogViewModel>();
        var prompt = new SshHostKeyDialogPrompt(viewModel =>
        {
            shown.Add(viewModel);
            return Task.FromResult(DialogResult.Cancel);
        });

        await Task.Run(() => prompt.ConfirmNewHostKeyAsync(Key(1)));
        await Task.Run(() => prompt.ConfirmForgetHostKeyAsync(Key(1), Key(9)));

        Assert.Equal(2, shown.Count);
        Assert.All(shown, viewModel => Assert.IsAssignableFrom<IImmutableBrush>(viewModel.IconBackground));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDirectory))
            Directory.Delete(_tempDirectory, recursive: true);
    }
}
