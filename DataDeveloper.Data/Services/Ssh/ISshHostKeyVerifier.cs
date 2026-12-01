namespace DataDeveloper.Data.Services.Ssh;

/// <summary>The identity an SSH server presented.</summary>
public sealed record SshHostKey(string Host, int Port, string Algorithm, string FingerprintSha256, byte[] Key);

public interface ISshHostKeyVerifier
{
    bool IsTrusted(SshHostKey hostKey);
}

/// <summary>Fails closed: used until host keys can be confirmed by the user, so none is ever accepted silently.</summary>
public sealed class RejectAllSshHostKeyVerifier : ISshHostKeyVerifier
{
    public bool IsTrusted(SshHostKey hostKey) => false;
}
