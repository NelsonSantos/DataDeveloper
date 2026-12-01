namespace DataDeveloper.Data.Services.Ssh;

/// <summary>The two ends of an open tunnel, as a database provider needs them.</summary>
/// <param name="LocalHost">Where the driver connects.</param>
/// <param name="LocalPort">Port the driver connects to.</param>
/// <param name="RemoteHost">The real database server, as seen from the SSH server.</param>
/// <param name="RemotePort">The real database port.</param>
public sealed record SshTunnelEndpoint(string LocalHost, int LocalPort, string RemoteHost, int RemotePort);
