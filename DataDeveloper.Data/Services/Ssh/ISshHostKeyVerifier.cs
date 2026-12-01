namespace DataDeveloper.Data.Services.Ssh;

/// <summary>The identity an SSH server presented.</summary>
public sealed record SshHostKey(string Host, int Port, string Algorithm, string FingerprintSha256, byte[] Key);

public interface ISshHostKeyVerifier
{
    /// <summary>Called during the SSH handshake, so it must answer without waiting for the user.</summary>
    bool IsTrusted(SshHostKey hostKey);

    /// <summary>
    /// Called after a connection was refused because of its host key. Returns only if the key became trusted, so
    /// that connecting can be tried again.
    /// </summary>
    /// <exception cref="SshTunnelException">The key stays untrusted.</exception>
    Task ResolveUntrustedAsync(SshHostKey hostKey, CancellationToken cancellationToken);
}
