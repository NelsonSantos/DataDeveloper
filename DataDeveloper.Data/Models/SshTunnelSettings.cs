using DataDeveloper.Data.Enums;
using ReactiveUI;
using ReactiveUI.Reactive;
using ReactiveUI.SourceGenerators;

namespace DataDeveloper.Data.Models;

/// <summary>How to reach a database server through an SSH server.</summary>
public partial class SshTunnelSettings : ReactiveObject
{
    public const int DefaultPort = 22;

    [Reactive] private bool _enabled;
    [Reactive] private string _host = string.Empty;
    [Reactive] private int _port = DefaultPort;
    [Reactive] private string _user = string.Empty;
    [Reactive] private SshAuthenticationMethod _authenticationMethod = SshAuthenticationMethod.Password;
    [Reactive] private string _privateKeyPath = string.Empty;
    [Reactive] private string _password = string.Empty;
    [Reactive] private string _passphrase = string.Empty;
    [Reactive] private Guid? _passwordCredentialId;
    [Reactive] private Guid? _passphraseCredentialId;

    /// <summary>Whether the password and passphrase were already read from the secret store.</summary>
    public bool AreSecretsLoaded { get; set; }
    public string? LoadedPasswordSnapshot { get; set; }
    public string? LoadedPassphraseSnapshot { get; set; }

    /// <summary>Detaches a copy from the original's secret store entries, so saving it creates its own.</summary>
    public void ResetSecretReferences()
    {
        PasswordCredentialId = null;
        PassphraseCredentialId = null;
        LoadedPasswordSnapshot = null;
        LoadedPassphraseSnapshot = null;
    }
}
