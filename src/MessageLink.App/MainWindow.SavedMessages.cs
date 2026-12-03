using Microsoft.UI.Xaml;
using MessageLink.Core.Messaging;
using MessageLink.App.Views;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    private async Task ShowSavedMessagesAsync(ChatSummary? conversation = null, XamlRoot? dialogRoot = null)
    {
        if (dialogOpen || closed) return;
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        MessageLink.Presentation.Services.SavedMessage? selected = null;
        try
        {
            IReadOnlyCollection<string>? sources = conversation is null ? null : conversation.MemberChatIds.Count > 0
                ? conversation.MemberChatIds.ToArray() : [conversation.Id];
            selected = await SavedMessagesDialog.ShowAsync(dialogRoot ?? Root.XamlRoot, sources);
        }
        catch { ShowActionNotice("Saved messages could not be loaded. Try again."); }
        finally { lease.Dispose(); }
        if (selected is null || closed) return;
        try
        {
            if (!await App.Ports.IsSavedMessageAccountCurrentAsync(selected))
            { ShowActionNotice("This message belongs to an account that is no longer connected."); return; }
            var chat = await chatReader.GetChatAsync(selected.Chat.Id);
            if (!closed && await App.Ports.IsSavedMessageAccountCurrentAsync(selected))
                await OpenSearchHitAsync(new(chat, selected.Message));
        }
        catch { ShowActionNotice("The original conversation is unavailable. Your saved copy is still in Saved messages."); }
    }
}
