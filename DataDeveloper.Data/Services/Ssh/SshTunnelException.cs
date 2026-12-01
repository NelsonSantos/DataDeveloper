namespace DataDeveloper.Data.Services.Ssh;

public enum SshTunnelError
{
    InvalidSettings,
    HostUnreachable,
    HostKeyRejected,
    AuthenticationFailed,
    PrivateKeyNotFound,
    PrivateKeyInvalid,
    ForwardingFailed,
    ConnectionFailed
}

/// <summary>A failure of the SSH tunnel itself, as opposed to one reported by the database.</summary>
public sealed class SshTunnelException : Exception
{
    public const string MessagePrefix = "SSH tunnel: ";

    public SshTunnelException(SshTunnelError error, string detail, Exception? innerException = null)
        : base(MessagePrefix + detail, innerException)
    {
        Error = error;
    }

    public SshTunnelError Error { get; }

    /// <summary>The refused key, when the failure is about it.</summary>
    public SshHostKey? HostKey { get; init; }
}
