namespace DataDeveloper.Data.Services.Ssh;

/// <summary>The host keys the user accepted, one per SSH host and port.</summary>
public interface ISshHostKeyStore
{
    SshHostKey? Find(string host, int port);

    /// <summary>Saves the key, replacing the one of the same host and port.</summary>
    void Save(SshHostKey hostKey);

    void Remove(string host, int port);
}

/// <summary>Asks the user about host keys. Anything but an explicit confirmation must answer false.</summary>
public interface ISshHostKeyPrompt
{
    /// <summary>First connection to a server: should its key be trusted?</summary>
    Task<bool> ConfirmNewHostKeyAsync(SshHostKey presented);

    /// <summary>The server's key changed and the connection is blocked: should the saved key be forgotten?</summary>
    Task<bool> ConfirmForgetHostKeyAsync(SshHostKey saved, SshHostKey presented);
}

/// <summary>Trusts only the keys the user accepted before.</summary>
public sealed class SshKnownHostsVerifier : ISshHostKeyVerifier
{
    private readonly ISshHostKeyStore _store;
    private readonly ISshHostKeyPrompt _prompt;
    // One question at a time, so tunnels to the same server opening together ask only once.
    private readonly SemaphoreSlim _promptGate = new(1, 1);

    public SshKnownHostsVerifier(ISshHostKeyStore store, ISshHostKeyPrompt prompt)
    {
        _store = store;
        _prompt = prompt;
    }

    public bool IsTrusted(SshHostKey hostKey) =>
        _store.Find(hostKey.Host, hostKey.Port) is { } saved && IsSameKey(saved, hostKey);

    public async Task ResolveUntrustedAsync(SshHostKey hostKey, CancellationToken cancellationToken)
    {
        await _promptGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var server = $"{hostKey.Host}:{hostKey.Port}";
            var saved = _store.Find(hostKey.Host, hostKey.Port);

            if (saved is null)
            {
                var accepted = await _prompt.ConfirmNewHostKeyAsync(hostKey)
                    .WaitAsync(cancellationToken).ConfigureAwait(false);

                if (!accepted)
                    throw Rejected($"the host key of {server} was not accepted.", hostKey);

                cancellationToken.ThrowIfCancellationRequested();
                _store.Save(hostKey);
                return;
            }

            // Accepted while this connection was waiting for its turn.
            if (IsSameKey(saved, hostKey))
                return;

            var forget = await _prompt.ConfirmForgetHostKeyAsync(saved, hostKey)
                .WaitAsync(cancellationToken).ConfigureAwait(false);

            if (forget)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _store.Remove(hostKey.Host, hostKey.Port);

                // This attempt stays blocked: the new key still has to be reviewed and accepted.
                throw Rejected(
                    $"the saved host key of {server} was removed. Connect again to review the new key.", hostKey);
            }

            throw Rejected(
                $"connection blocked because the host key of {server} changed. " +
                $"Saved: {saved.Algorithm} SHA256:{saved.FingerprintSha256}. " +
                $"Received: {hostKey.Algorithm} SHA256:{hostKey.FingerprintSha256}.",
                hostKey);
        }
        finally
        {
            _promptGate.Release();
        }
    }

    private static bool IsSameKey(SshHostKey saved, SshHostKey presented) =>
        string.Equals(saved.Algorithm, presented.Algorithm, StringComparison.Ordinal) &&
        saved.Key.AsSpan().SequenceEqual(presented.Key);

    private static SshTunnelException Rejected(string detail, SshHostKey hostKey) =>
        new(SshTunnelError.HostKeyRejected, detail) { HostKey = hostKey };
}
