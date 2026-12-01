using System.Net.Sockets;
using DataDeveloper.Data.Enums;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace DataDeveloper.Data.Services.Ssh;

public sealed class SshNetTunnelClientFactory : ISshTunnelClientFactory
{
    private readonly ISshHostKeyVerifier _hostKeyVerifier;

    public SshNetTunnelClientFactory(ISshHostKeyVerifier hostKeyVerifier)
    {
        _hostKeyVerifier = hostKeyVerifier;
    }

    public ISshTunnelClient Create(SshTunnelRequest request, int localPort) =>
        new SshNetTunnelClient(request, localPort, _hostKeyVerifier);
}

/// <summary>SSH.NET implementation of a tunnel.</summary>
internal sealed class SshNetTunnelClient : ISshTunnelClient
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(30);

    private readonly SshTunnelRequest _request;
    private readonly int _requestedLocalPort;
    private readonly ISshHostKeyVerifier _hostKeyVerifier;
    private readonly List<IDisposable> _resources = new();
    private SshClient? _client;
    private ForwardedPortLocal? _forwardedPort;
    private volatile bool _hasFailed;
    private SshHostKey? _rejectedHostKey;

    public SshNetTunnelClient(SshTunnelRequest request, int localPort, ISshHostKeyVerifier hostKeyVerifier)
    {
        _request = request;
        _requestedLocalPort = localPort;
        _hostKeyVerifier = hostKeyVerifier;
    }

    public bool IsOpen => !_hasFailed && _client is { IsConnected: true } && _forwardedPort is { IsStarted: true };

    public int LocalPort => (int)(_forwardedPort?.BoundPort ?? 0);

    public async Task OpenAsync(CancellationToken cancellationToken)
    {
        var connectionInfo = CreateConnectionInfo();

        _client = new SshClient(connectionInfo) { KeepAliveInterval = KeepAliveInterval };
        _client.HostKeyReceived += OnHostKeyReceived;
        // A dropped session is reported here from a background thread; the tunnel is reopened on its next use.
        _client.ErrorOccurred += (_, _) => _hasFailed = true;

        try
        {
            await _client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw TranslateConnectError(exception);
        }

        try
        {
            _forwardedPort = new ForwardedPortLocal(
                "127.0.0.1", (uint)_requestedLocalPort, _request.RemoteHost, (uint)_request.RemotePort);
            // Errors of individual forwarded connections surface in the database driver; they must not go unhandled here.
            _forwardedPort.Exception += (_, _) => { };
            _client.AddForwardedPort(_forwardedPort);
            _forwardedPort.Start();
        }
        catch (Exception exception) when (exception is SocketException or SshException)
        {
            throw new SshTunnelException(
                SshTunnelError.ForwardingFailed, $"could not open the local port. {exception.Message}", exception);
        }
    }

    public void Dispose()
    {
        // Closing a session that already dropped can fail, and there is nothing left to do about it.
        TryDispose(_forwardedPort);
        TryDispose(_client);

        foreach (var resource in _resources)
            TryDispose(resource);

        _resources.Clear();
        _forwardedPort = null;
        _client = null;
    }

    private static void TryDispose(IDisposable? resource)
    {
        try
        {
            resource?.Dispose();
        }
        catch (Exception exception) when (exception is SshException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private ConnectionInfo CreateConnectionInfo()
    {
        var methods = _request.AuthenticationMethod == SshAuthenticationMethod.PrivateKey
            ? new AuthenticationMethod[] { CreatePrivateKeyMethod() }
            : CreatePasswordMethods();

        return new ConnectionInfo(_request.SshHost, _request.SshPort, _request.SshUser, methods)
        {
            Timeout = ConnectTimeout
        };
    }

    private AuthenticationMethod CreatePrivateKeyMethod()
    {
        if (!File.Exists(_request.PrivateKeyPath))
        {
            throw new SshTunnelException(
                SshTunnelError.PrivateKeyNotFound, $"private key file not found: {_request.PrivateKeyPath}");
        }

        PrivateKeyFile keyFile;
        try
        {
            keyFile = string.IsNullOrEmpty(_request.Passphrase)
                ? new PrivateKeyFile(_request.PrivateKeyPath)
                : new PrivateKeyFile(_request.PrivateKeyPath, _request.Passphrase);
        }
        catch (Exception exception)
        {
            // A wrong passphrase surfaces as different exception types depending on the key format.
            throw new SshTunnelException(
                SshTunnelError.PrivateKeyInvalid,
                $"could not read the private key. Check the file format and the passphrase. {exception.Message}",
                exception);
        }

        var method = new PrivateKeyAuthenticationMethod(_request.SshUser, keyFile);
        _resources.Add(keyFile);
        _resources.Add(method);
        return method;
    }

    private AuthenticationMethod[] CreatePasswordMethods()
    {
        var password = new PasswordAuthenticationMethod(_request.SshUser, _request.Password);

        // Many servers ask for the password through keyboard-interactive instead.
        var interactive = new KeyboardInteractiveAuthenticationMethod(_request.SshUser);
        interactive.AuthenticationPrompt += (_, e) =>
        {
            foreach (var prompt in e.Prompts.Where(prompt => !prompt.IsEchoed))
                prompt.Response = _request.Password;
        };

        _resources.Add(password);
        _resources.Add(interactive);
        return [password, interactive];
    }

    private void OnHostKeyReceived(object? sender, HostKeyEventArgs e)
    {
        // SSH.NET trusts the key unless told otherwise.
        e.CanTrust = false;
        var hostKey = new SshHostKey(
            _request.SshHost, _request.SshPort, e.HostKeyName, e.FingerPrintSHA256, e.HostKey);
        e.CanTrust = _hostKeyVerifier.IsTrusted(hostKey);
        _rejectedHostKey = e.CanTrust ? null : hostKey;
    }

    private SshTunnelException TranslateConnectError(Exception exception)
    {
        var server = $"{_request.SshHost}:{_request.SshPort}";

        if (_rejectedHostKey is not null)
        {
            return new SshTunnelException(
                SshTunnelError.HostKeyRejected, $"the host key of {server} is not trusted.", exception)
            {
                HostKey = _rejectedHostKey
            };
        }

        return exception switch
        {
            SshAuthenticationException => new SshTunnelException(
                SshTunnelError.AuthenticationFailed,
                $"authentication failed for user {_request.SshUser} on {server}. {exception.Message}",
                exception),
            SocketException or SshOperationTimeoutException or OperationCanceledException => new SshTunnelException(
                SshTunnelError.HostUnreachable, $"could not reach {server}. {exception.Message}", exception),
            _ => new SshTunnelException(
                SshTunnelError.ConnectionFailed, $"could not connect to {server}. {exception.Message}", exception)
        };
    }
}
