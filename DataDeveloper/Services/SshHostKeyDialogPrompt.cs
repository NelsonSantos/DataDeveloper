using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using DataDeveloper.Data.Services.Ssh;
using DataDeveloper.Enums;
using DataDeveloper.Models;
using DataDeveloper.ViewModels;
using DataDeveloper.Views;

namespace DataDeveloper.Services;

/// <summary>
/// Asks about SSH host keys in a dialog. The safe answer is the default one, so Enter, Escape or closing the dialog
/// never trusts or forgets a key.
/// </summary>
public class SshHostKeyDialogPrompt : ISshHostKeyPrompt
{
    private readonly Func<AppDialogViewModel, Task<DialogResult>> _showDialog;

    public SshHostKeyDialogPrompt()
        : this(ShowOnUiThreadAsync)
    {
    }

    public SshHostKeyDialogPrompt(Func<AppDialogViewModel, Task<DialogResult>> showDialog)
    {
        _showDialog = showDialog;
    }

    public Task<bool> ConfirmNewHostKeyAsync(SshHostKey presented) => AskAsync(
        "Unknown SSH server",
        $"This is the first connection to {presented.Host}:{presented.Port}, so its identity cannot be checked yet.\n\n" +
        $"{Describe(presented)}\n\n" +
        "Compare this fingerprint with the one given by the server's administrator. " +
        "Trust it only if they match.",
        DialogIcon.Question,
        "Trust and connect");

    public Task<bool> ConfirmForgetHostKeyAsync(SshHostKey saved, SshHostKey presented) => AskAsync(
        "SSH server key changed",
        $"The connection to {presented.Host}:{presented.Port} was blocked: the server presented a different key " +
        "from the one you accepted. Someone may be intercepting the connection, or the server may have been " +
        "reinstalled or reconfigured.\n\n" +
        $"Saved key\n{Describe(saved)}\n\n" +
        $"Received key\n{Describe(presented)}\n\n" +
        "Confirm the change with the server's administrator before forgetting the saved key. " +
        "You will be asked to review the new key on the next connection.",
        DialogIcon.Warning,
        "Forget saved key");

    private static string Describe(SshHostKey key) => $"{key.Algorithm}\nSHA256:{key.FingerprintSha256}";

    private async Task<bool> AskAsync(string title, string message, DialogIcon icon, string confirmLabel)
    {
        var viewModel = AppDialogViewModel.Create(message, title, icon,
        [
            new AppDialogButton { Label = "Cancel", Result = DialogResult.Cancel, IsDefault = true, IsCancel = true },
            new AppDialogButton { Label = confirmLabel, Result = DialogResult.Yes }
        ]);

        // A window closed any other way returns the enum's default value, which is not Yes.
        return await _showDialog(viewModel).ConfigureAwait(false) == DialogResult.Yes;
    }

    private static Task<DialogResult> ShowOnUiThreadAsync(AppDialogViewModel viewModel) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var desktop = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            var owner = desktop?.Windows.FirstOrDefault(window => window.IsActive)
                        ?? desktop?.Windows.LastOrDefault(window => window.IsVisible);

            // Without a window to ask in, nothing is accepted.
            return owner is null
                ? DialogResult.Cancel
                : await new AppDialogWindow(viewModel).ShowDialog<DialogResult>(owner);
        });
}
