namespace DataDeveloper.Data.Services.Ssh;

/// <summary>One SSH session with one local port forward. A dropped client is discarded, never reopened.</summary>
public interface ISshTunnelClient : IDisposable
{
    bool IsOpen { get; }

    /// <summary>The bound local port, valid once open.</summary>
    int LocalPort { get; }

    /// <exception cref="SshTunnelException">The session or the port forward could not be established.</exception>
    Task OpenAsync(CancellationToken cancellationToken);
}

public interface ISshTunnelClientFactory
{
    /// <param name="request">What to connect to.</param>
    /// <param name="localPort">Local port to bind, or 0 for any free one.</param>
    ISshTunnelClient Create(SshTunnelRequest request, int localPort);
}
