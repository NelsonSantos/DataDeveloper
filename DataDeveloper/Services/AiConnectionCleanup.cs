using System;
using System.IO;
using System.Linq;
using DataDeveloper.Data.Ai;
using DataDeveloper.Interfaces;

namespace DataDeveloper.Services;

/// <summary>Deletes a connection's chats, the CLI sessions behind them and the connection's session folder.</summary>
public sealed class AiConnectionCleanup(
    IAiChatHistoryRepository history,
    IAiSettingsRepository settings,
    AiProviderFactoryService providerFactory) : IAiConnectionCleanup
{
    public void Forget(Guid connectionId)
    {
        var folder = providerFactory.GetSessionFolder(connectionId);

        // Each chat's session is kept by the CLI of its own provider.
        foreach (var chats in history.ListChats(connectionId).GroupBy(chat => chat.ProviderType))
        {
            try
            {
                var provider = providerFactory.Create(settings.Load(chats.Key));
                foreach (var chat in chats)
                    provider.ForgetSession(new AiSession(chat.Id, chat.SessionStarted, folder, chat.ProviderSessionId));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The sessions are only a cache of the conversations; a CLI that is missing, or a provider the app no
                // longer supports, must not block the deletion.
            }
        }

        history.DeleteConnectionChats(connectionId);

        try
        {
            if (folder is not null && Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
