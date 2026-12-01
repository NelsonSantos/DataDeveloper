using ReactiveUI.SourceGenerators;

namespace DataDeveloper.Data.Models;

/// <summary>A connection to a database server reached over the network, which can go through an SSH tunnel.</summary>
public partial class ServerConnectionSettings : ConnectionSettings
{
    [Reactive] private SshTunnelSettings _sshTunnel = new();
}
