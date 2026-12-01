using System.Net;
using System.Net.Sockets;
using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Services.Ssh;
using Xunit;

namespace DataDeveloper.Tests;

public class SshTunnelServiceTests
{
    private sealed class RejectAllSshHostKeyVerifier : ISshHostKeyVerifier
    {
        public bool IsTrusted(SshHostKey hostKey) => false;

        public Task ResolveUntrustedAsync(SshHostKey hostKey, CancellationToken cancellationToken) =>
            throw new SshTunnelException(SshTunnelError.HostKeyRejected, "rejected by the test");
    }

    private sealed class FakeClient : ISshTunnelClient
    {
        private readonly FakeClientFactory _factory;

        public FakeClient(FakeClientFactory factory, int requestedLocalPort)
        {
            _factory = factory;
            RequestedLocalPort = requestedLocalPort;
        }

        public int RequestedLocalPort { get; }
        public bool IsOpen { get; set; }
        public bool IsDisposed { get; private set; }
        public int LocalPort { get; private set; }

        public async Task OpenAsync(CancellationToken cancellationToken)
        {
            if (_factory.OpenGate is not null)
                await _factory.OpenGate.Task.WaitAsync(cancellationToken);

            if (_factory.Failure?.Invoke(this) is { } error)
                throw new SshTunnelException(error, "fake failure");

            LocalPort = RequestedLocalPort != 0 ? RequestedLocalPort : _factory.NextFreePort++;
            IsOpen = true;
        }

        public void Dispose()
        {
            IsDisposed = true;
            IsOpen = false;
        }
    }

    private sealed class FakeClientFactory : ISshTunnelClientFactory
    {
        public List<FakeClient> Clients { get; } = new();
        public Func<FakeClient, SshTunnelError?>? Failure { get; set; }
        public TaskCompletionSource? OpenGate { get; set; }
        public int NextFreePort { get; set; } = 50000;

        public ISshTunnelClient Create(SshTunnelRequest request, int localPort)
        {
            var client = new FakeClient(this, localPort);
            lock (Clients)
                Clients.Add(client);
            return client;
        }
    }

    private readonly FakeClientFactory _factory = new();

    private static SshTunnelRequest Request(string remoteHost = "db.internal") =>
        new("bastion.example", 22, "tunnel", SshAuthenticationMethod.Password, "secret", "", "", remoteHost, 5432);

    [Fact]
    public async Task Acquire_ReusesOneTunnel_ForEqualRequests()
    {
        using var service = new SshTunnelService(_factory, new RejectAllSshHostKeyVerifier());

        using var first = await service.AcquireAsync(Request());
        using var second = await service.AcquireAsync(Request());

        Assert.Single(_factory.Clients);
        Assert.Equal("127.0.0.1", first.LocalHost);
        Assert.Equal(first.LocalPort, second.LocalPort);
    }

    [Fact]
    public async Task Acquire_OpensASingleSession_ForConcurrentCallers()
    {
        _factory.OpenGate = new TaskCompletionSource();
        using var service = new SshTunnelService(_factory, new RejectAllSshHostKeyVerifier());

        var pending = Enumerable.Range(0, 5).Select(_ => service.AcquireAsync(Request())).ToList();
        _factory.OpenGate.SetResult();
        var leases = await Task.WhenAll(pending);

        Assert.Single(_factory.Clients);
        Assert.Single(leases.Select(lease => lease.LocalPort).Distinct());
    }

    [Fact]
    public async Task Acquire_OpensSeparateTunnels_ForDifferentEndpoints()
    {
        using var service = new SshTunnelService(_factory, new RejectAllSshHostKeyVerifier());

        using var first = await service.AcquireAsync(Request("a.internal"));
        using var second = await service.AcquireAsync(Request("b.internal"));

        Assert.Equal(2, _factory.Clients.Count);
        Assert.NotEqual(first.LocalPort, second.LocalPort);
    }

    [Fact]
    public async Task Release_ClosesTheTunnel_OnlyAfterTheLastLease()
    {
        using var service = new SshTunnelService(_factory, new RejectAllSshHostKeyVerifier());
        var first = await service.AcquireAsync(Request());
        var second = await service.AcquireAsync(Request());
        var client = Assert.Single(_factory.Clients);

        first.Dispose();
        first.Dispose();
        Assert.False(client.IsDisposed);

        second.Dispose();
        Assert.True(client.IsDisposed);

        using var third = await service.AcquireAsync(Request());
        Assert.Equal(2, _factory.Clients.Count);
    }

    [Fact]
    public async Task EnsureOpen_ReopensADroppedTunnel_OnTheSameLocalPort()
    {
        using var service = new SshTunnelService(_factory, new RejectAllSshHostKeyVerifier());
        using var lease = await service.AcquireAsync(Request());
        var port = lease.LocalPort;
        _factory.Clients[0].IsOpen = false;

        await lease.EnsureOpenAsync();

        Assert.Equal(2, _factory.Clients.Count);
        Assert.True(_factory.Clients[0].IsDisposed);
        Assert.Equal(port, _factory.Clients[1].RequestedLocalPort);
        Assert.Equal(port, lease.LocalPort);
    }

    [Fact]
    public async Task EnsureOpen_UsesAnotherPort_WhenThePreviousOneWasTaken()
    {
        using var service = new SshTunnelService(_factory, new RejectAllSshHostKeyVerifier());
        using var lease = await service.AcquireAsync(Request());
        var port = lease.LocalPort;
        _factory.Clients[0].IsOpen = false;
        _factory.Failure = client => client.RequestedLocalPort == port ? SshTunnelError.ForwardingFailed : null;

        await lease.EnsureOpenAsync();

        Assert.NotEqual(port, lease.LocalPort);
        Assert.True(_factory.Clients[1].IsDisposed);
        Assert.True(_factory.Clients[2].IsOpen);
    }

    [Fact]
    public async Task Acquire_ReportsTheFailure_AndCanBeRetried()
    {
        _factory.Failure = _ => SshTunnelError.AuthenticationFailed;
        using var service = new SshTunnelService(_factory, new RejectAllSshHostKeyVerifier());

        var exception = await Assert.ThrowsAsync<SshTunnelException>(() => service.AcquireAsync(Request()));

        Assert.Equal(SshTunnelError.AuthenticationFailed, exception.Error);
        Assert.StartsWith(SshTunnelException.MessagePrefix, exception.Message);
        Assert.True(Assert.Single(_factory.Clients).IsDisposed);

        _factory.Failure = null;
        using var lease = await service.AcquireAsync(Request());
        Assert.True(_factory.Clients[1].IsOpen);
    }

    [Fact]
    public async Task EnsureOpen_ReopensOnTheNextUse_AfterAFailedReconnection()
    {
        using var service = new SshTunnelService(_factory, new RejectAllSshHostKeyVerifier());
        using var lease = await service.AcquireAsync(Request());
        var port = lease.LocalPort;
        _factory.Clients[0].IsOpen = false;
        _factory.Failure = _ => SshTunnelError.HostUnreachable;

        await Assert.ThrowsAsync<SshTunnelException>(() => lease.EnsureOpenAsync());
        _factory.Failure = null;
        await lease.EnsureOpenAsync();

        Assert.True(_factory.Clients[^1].IsOpen);
        Assert.Equal(port, lease.LocalPort);
    }

    [Fact]
    public async Task Acquire_Canceled_DoesNotKeepATunnel()
    {
        _factory.OpenGate = new TaskCompletionSource();
        using var service = new SshTunnelService(_factory, new RejectAllSshHostKeyVerifier());
        using var cancellation = new CancellationTokenSource();

        var pending = service.AcquireAsync(Request(), cancellation.Token);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.All(_factory.Clients, client => Assert.True(client.IsDisposed));
    }

    [Fact]
    public async Task Dispose_ClosesEveryTunnel_AndRefusesNewOnes()
    {
        var service = new SshTunnelService(_factory, new RejectAllSshHostKeyVerifier());
        var first = await service.AcquireAsync(Request("a.internal"));
        await service.AcquireAsync(Request("b.internal"));

        service.Dispose();
        first.Dispose();

        Assert.All(_factory.Clients, client => Assert.True(client.IsDisposed));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => service.AcquireAsync(Request()));
    }

    [Fact]
    public async Task Dispose_CancelsAnOpeningTunnel()
    {
        _factory.OpenGate = new TaskCompletionSource();
        var service = new SshTunnelService(_factory, new RejectAllSshHostKeyVerifier());
        var pending = service.AcquireAsync(Request());

        service.Dispose();

        await Assert.ThrowsAnyAsync<Exception>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(pending.IsCompleted);
        Assert.All(_factory.Clients, client => Assert.True(client.IsDisposed));
    }

    [Theory]
    [InlineData("", 22, "u", "db", 5432)]
    [InlineData("h", 0, "u", "db", 5432)]
    [InlineData("h", 22, "", "db", 5432)]
    [InlineData("h", 22, "u", "", 5432)]
    [InlineData("h", 22, "u", "db", 70000)]
    public async Task Acquire_RejectsIncompleteSettings(string host, int port, string user, string remoteHost, int remotePort)
    {
        using var service = new SshTunnelService(_factory, new RejectAllSshHostKeyVerifier());
        var request = new SshTunnelRequest(
            host, port, user, SshAuthenticationMethod.Password, "", "", "", remoteHost, remotePort);

        var exception = await Assert.ThrowsAsync<SshTunnelException>(() => service.AcquireAsync(request));

        Assert.Equal(SshTunnelError.InvalidSettings, exception.Error);
        Assert.Empty(_factory.Clients);
    }

    [Fact]
    public void Create_KeepsOnlyTheSecretOfTheChosenMethod_AndHidesSecretsInText()
    {
        var settings = new SshTunnelSettings
        {
            Host = " bastion.example ",
            User = "tunnel",
            Password = "ssh-password",
            Passphrase = "key-passphrase",
            PrivateKeyPath = "/keys/id",
            AuthenticationMethod = SshAuthenticationMethod.PrivateKey
        };

        var withKey = SshTunnelRequest.Create(settings, "db.internal", 5432);
        settings.AuthenticationMethod = SshAuthenticationMethod.Password;
        var withPassword = SshTunnelRequest.Create(settings, "db.internal", 5432);

        Assert.Equal("bastion.example", withKey.SshHost);
        Assert.Equal(string.Empty, withKey.Password);
        Assert.Equal("key-passphrase", withKey.Passphrase);
        Assert.Equal(string.Empty, withPassword.Passphrase);
        Assert.Equal(string.Empty, withPassword.PrivateKeyPath);
        Assert.DoesNotContain("key-passphrase", withKey.ToString());
        Assert.DoesNotContain("ssh-password", withPassword.ToString());
    }

    // The SSH.NET client, in the situations that need no SSH server.

    private static ISshTunnelClient CreateRealClient(SshTunnelRequest request) =>
        new SshNetTunnelClientFactory(new RejectAllSshHostKeyVerifier()).Create(request, 0);

    [Fact]
    public async Task SshNetClient_ReportsAMissingPrivateKey()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var client = CreateRealClient(Request() with
        {
            AuthenticationMethod = SshAuthenticationMethod.PrivateKey,
            PrivateKeyPath = path
        });

        var exception = await Assert.ThrowsAsync<SshTunnelException>(() => client.OpenAsync(CancellationToken.None));

        Assert.Equal(SshTunnelError.PrivateKeyNotFound, exception.Error);
    }

    [Fact]
    public async Task SshNetClient_ReportsAnUnreadablePrivateKey()
    {
        var path = Path.GetTempFileName();
        await File.WriteAllTextAsync(path, "not a key");
        try
        {
            using var client = CreateRealClient(Request() with
            {
                AuthenticationMethod = SshAuthenticationMethod.PrivateKey,
                PrivateKeyPath = path
            });

            var exception = await Assert.ThrowsAsync<SshTunnelException>(() => client.OpenAsync(CancellationToken.None));

            Assert.Equal(SshTunnelError.PrivateKeyInvalid, exception.Error);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task SshNetClient_ReportsAnUnreachableServer()
    {
        // A port that was just free: nothing is listening on it.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var client = CreateRealClient(Request() with { SshHost = "127.0.0.1", SshPort = port });

        var exception = await Assert.ThrowsAsync<SshTunnelException>(() => client.OpenAsync(CancellationToken.None));

        Assert.Equal(SshTunnelError.HostUnreachable, exception.Error);
        Assert.False(client.IsOpen);
    }
}
