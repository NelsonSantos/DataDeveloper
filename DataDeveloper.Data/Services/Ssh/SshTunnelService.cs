namespace DataDeveloper.Data.Services.Ssh;

public sealed class SshTunnelService : ISshTunnelService
{
    private const string Loopback = "127.0.0.1";

    private readonly ISshTunnelClientFactory _clientFactory;
    private readonly ISshHostKeyVerifier _hostKeyVerifier;
    private readonly Dictionary<SshTunnelRequest, Tunnel> _tunnels = new();
    private readonly object _sync = new();
    private bool _isDisposed;

    public SshTunnelService(ISshTunnelClientFactory clientFactory, ISshHostKeyVerifier hostKeyVerifier)
    {
        _clientFactory = clientFactory;
        _hostKeyVerifier = hostKeyVerifier;
    }

    public async Task<ISshTunnelLease> AcquireAsync(SshTunnelRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();

        Tunnel tunnel;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);

            if (!_tunnels.TryGetValue(request, out tunnel!))
                _tunnels[request] = tunnel = new Tunnel(request, _clientFactory, _hostKeyVerifier);

            tunnel.LeaseCount++;
        }

        var lease = new Lease(this, tunnel);
        try
        {
            await lease.EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        List<Tunnel> tunnels;
        lock (_sync)
        {
            if (_isDisposed)
                return;

            _isDisposed = true;
            tunnels = _tunnels.Values.ToList();
            _tunnels.Clear();
        }

        foreach (var tunnel in tunnels)
            tunnel.Close();
    }

    private void Release(Tunnel tunnel)
    {
        lock (_sync)
        {
            if (--tunnel.LeaseCount > 0 || _isDisposed)
                return;

            _tunnels.Remove(tunnel.Request);
        }

        tunnel.Close();
    }

    private sealed class Lease : ISshTunnelLease
    {
        private readonly SshTunnelService _service;
        private readonly Tunnel _tunnel;
        private int _isDisposed;

        public Lease(SshTunnelService service, Tunnel tunnel)
        {
            _service = service;
            _tunnel = tunnel;
        }

        public string LocalHost => Loopback;
        public int LocalPort => _tunnel.LocalPort;

        public Task EnsureOpenAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _isDisposed) != 0, this);
            return _tunnel.EnsureOpenAsync(cancellationToken);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _isDisposed, 1) == 0)
                _service.Release(_tunnel);
        }
    }

    private sealed class Tunnel
    {
        private readonly ISshTunnelClientFactory _clientFactory;
        private readonly ISshHostKeyVerifier _hostKeyVerifier;
        // Serializes opening, so concurrent users of a tunnel create a single SSH session.
        private readonly SemaphoreSlim _openGate = new(1, 1);
        private readonly CancellationTokenSource _closing = new();
        private readonly object _sync = new();
        private ISshTunnelClient? _client;
        private bool _isClosed;

        public Tunnel(
            SshTunnelRequest request, ISshTunnelClientFactory clientFactory, ISshHostKeyVerifier hostKeyVerifier)
        {
            Request = request;
            _clientFactory = clientFactory;
            _hostKeyVerifier = hostKeyVerifier;
        }

        public SshTunnelRequest Request { get; }

        /// <summary>Guarded by the service's lock.</summary>
        public int LeaseCount { get; set; }

        public int LocalPort { get; private set; }

        public async Task EnsureOpenAsync(CancellationToken cancellationToken)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);

            await _openGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                ISshTunnelClient? dropped;
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_isClosed, typeof(SshTunnelService));

                    if (_client is { IsOpen: true })
                        return;

                    dropped = _client;
                    _client = null;
                }

                // Off the caller's thread: name resolution and private key decryption are synchronous work.
                var client = await Task.Run(
                    async () =>
                    {
                        dropped?.Dispose();
                        return await OpenClientAsync(linked.Token).ConfigureAwait(false);
                    },
                    linked.Token).ConfigureAwait(false);

                lock (_sync)
                {
                    if (!_isClosed)
                    {
                        _client = client;
                        LocalPort = client.LocalPort;
                        return;
                    }
                }

                client.Dispose();
                throw new ObjectDisposedException(nameof(SshTunnelService));
            }
            finally
            {
                _openGate.Release();
            }
        }

        public void Close()
        {
            ISshTunnelClient? client;
            lock (_sync)
            {
                _isClosed = true;
                client = _client;
                _client = null;
            }

            _closing.Cancel();
            client?.Dispose();
        }

        private async Task<ISshTunnelClient> OpenClientAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await OpenOnLocalPortAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (SshTunnelException exception)
                when (exception is { Error: SshTunnelError.HostKeyRejected, HostKey: not null })
            {
                // Throws unless the key becomes trusted. Only one new attempt: a second refusal is reported.
                await _hostKeyVerifier.ResolveUntrustedAsync(exception.HostKey, cancellationToken).ConfigureAwait(false);
                return await OpenOnLocalPortAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task<ISshTunnelClient> OpenOnLocalPortAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await OpenClientAsync(LocalPort, cancellationToken).ConfigureAwait(false);
            }
            catch (SshTunnelException exception)
                when (exception.Error == SshTunnelError.ForwardingFailed && LocalPort != 0)
            {
                // Another program took the previous port while the tunnel was down.
                return await OpenClientAsync(0, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task<ISshTunnelClient> OpenClientAsync(int localPort, CancellationToken cancellationToken)
        {
            var client = _clientFactory.Create(Request, localPort);
            try
            {
                await client.OpenAsync(cancellationToken).ConfigureAwait(false);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
    }
}
