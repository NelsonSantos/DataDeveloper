namespace DataDeveloper.Data.Services.Ssh;

/// <summary>Opens SSH tunnels and shares each one among everything that connects to the same endpoint.</summary>
public interface ISshTunnelService : IDisposable
{
    /// <summary>
    /// Returns a lease on an open tunnel, opening or reopening it if needed. The tunnel stays open until every lease
    /// on it is disposed. The connection work runs off the calling thread.
    /// </summary>
    /// <exception cref="SshTunnelException">The tunnel could not be opened.</exception>
    Task<ISshTunnelLease> AcquireAsync(SshTunnelRequest request, CancellationToken cancellationToken = default);
}

public interface ISshTunnelLease : IDisposable
{
    /// <summary>Loopback address to connect the database driver to.</summary>
    string LocalHost { get; }

    /// <summary>
    /// Local port of the tunnel. It is kept across reconnections; it only changes if another program took it while the
    /// tunnel was down.
    /// </summary>
    int LocalPort { get; }

    /// <summary>Call before each use: reopens the tunnel if the SSH session dropped.</summary>
    /// <exception cref="SshTunnelException">The tunnel could not be reopened.</exception>
    Task EnsureOpenAsync(CancellationToken cancellationToken = default);
}
