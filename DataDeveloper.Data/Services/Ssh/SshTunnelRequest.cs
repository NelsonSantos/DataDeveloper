using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Models;

namespace DataDeveloper.Data.Services.Ssh;

/// <summary>
/// Everything needed to open a tunnel to one database endpoint. It is a snapshot with value equality: equal requests
/// share a tunnel, and editing a connection's settings leads to a new one.
/// </summary>
public sealed record SshTunnelRequest(
    string SshHost,
    int SshPort,
    string SshUser,
    SshAuthenticationMethod AuthenticationMethod,
    string Password,
    string PrivateKeyPath,
    string Passphrase,
    string RemoteHost,
    int RemotePort)
{
    /// <param name="settings">Tunnel settings with their secrets already loaded.</param>
    /// <param name="remoteHost">Database server as seen from the SSH server.</param>
    /// <param name="remotePort">Database port on that server.</param>
    public static SshTunnelRequest Create(SshTunnelSettings settings, string remoteHost, int remotePort)
    {
        ArgumentNullException.ThrowIfNull(settings);

        // Only the secret of the chosen method takes part, so a leftover one neither is sent nor splits tunnels.
        var usesKey = settings.AuthenticationMethod == SshAuthenticationMethod.PrivateKey;

        return new SshTunnelRequest(
            settings.Host.Trim(),
            settings.Port,
            settings.User.Trim(),
            settings.AuthenticationMethod,
            usesKey ? string.Empty : settings.Password,
            usesKey ? settings.PrivateKeyPath : string.Empty,
            usesKey ? settings.Passphrase : string.Empty,
            remoteHost.Trim(),
            remotePort);
    }

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(SshHost))
            throw Invalid("the SSH host is required.");

        if (SshPort is < 1 or > 65535)
            throw Invalid("the SSH port must be between 1 and 65535.");

        if (string.IsNullOrWhiteSpace(SshUser))
            throw Invalid("the SSH user is required.");

        if (AuthenticationMethod == SshAuthenticationMethod.PrivateKey && string.IsNullOrWhiteSpace(PrivateKeyPath))
            throw Invalid("the private key file is required.");

        if (string.IsNullOrWhiteSpace(RemoteHost))
            throw Invalid("the database server is required.");

        if (RemotePort is < 1 or > 65535)
            throw Invalid("the database port must be between 1 and 65535.");
    }

    private static SshTunnelException Invalid(string detail) => new(SshTunnelError.InvalidSettings, detail);

    /// <summary>Leaves the secrets out, so a request can be logged or shown safely.</summary>
    public override string ToString() => $"{SshUser}@{SshHost}:{SshPort} -> {RemoteHost}:{RemotePort}";
}
