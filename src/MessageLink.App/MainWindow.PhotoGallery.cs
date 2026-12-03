using Microsoft.UI.Xaml;
using MessageLink.Core.Messaging;
using MessageLink.App.Views;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    // The gallery's dialog lease: a photo opens over the gallery (OpenMediaFromGalleryAsync), and nothing else does.
    internal static readonly object GalleryDialog = "photo_gallery";

    private async Task ShowPhotoGalleryAsync(ChatSummary chat, XamlRoot root, ConversationWindow? window, SharedContentKind section = SharedContentKind.Media)
    {
        if (dialogOpen) return;
        using var lease = Dialogs.TryTake(GalleryDialog);
        if (lease is null) return;
        ChatMessage? goTo = null;
        ProfileEpoch? opened = null;
        try
        {
            // Whose history this is, so Go to message cannot open another account's conversation if the account
            // changed while the gallery was open. A read that fails leaves it unknown, which is not the same as changed.
            try { opened = await ProfileEpochs.ReadAsync(accessTokens); }
            catch (Exception) { }
            // The gallery opens its own photos, over itself, so a photo shown from there returns to the gallery rather
            // than dismissing it. The one thing it hands back is a message chosen with Go to message.
            var history = window?.View.History ?? History;
            goTo = await PhotoGalleryDialog.ShowAsync(chat, root, chatReader, history, Merges, section);
        }
        finally { lease.Dispose(); }
        if (goTo is not null && !closed) await GoToSharedMessageAsync(goTo, opened);
    }

    // The gallery has closed by now. The message opens the way a search result does: in the conversation's own window
    // when it has one, and a merged conversation shows it in its combined history. With no record of whose history the
    // gallery showed, nothing opens: there is nothing to compare the current account with.
    private async Task GoToSharedMessageAsync(ChatMessage message, ProfileEpoch? opened)
    {
        string outcome;
        try
        {
            if (opened is null)
            {
                outcome = "account-unknown";
                ShowActionNotice("Could not open that message. Check the connection and try again.");
            }
            else if (!await opened.StillAsync())
            {
                outcome = "account-changed";
                ShowActionNotice("This message belongs to an account that is no longer connected.");
            }
            else
            {
                var source = await chatReader.GetChatAsync(message.ChatId);
                if (closed) outcome = "window-closed";
                else
                {
                    await OpenSearchHitAsync(new(source, message));
                    outcome = "routed";
                }
            }
        }
        catch (Exception)
        {
            outcome = "failed";
            ShowActionNotice("Could not open that message. Check the connection and try again.");
        }
        MessageLink.App.Services.AppLog.Write($"shared link go to message outcome={outcome}");
    }

    internal void ConnectDetails(ConversationView view, ConversationWindow? window = null)
    {
        view.DetailsActionRequested += async (_, action) =>
        {
            if (view.History.CurrentChat is not { } current || closed || dialogOpen) return;
            var chat = Chats.Chats.FirstOrDefault(row => row.Chat.Id == current.Id)?.Chat ?? current;
            if (Enum.TryParse<SharedContentKind>(action, out var kind))
                await ShowPhotoGalleryAsync(chat, view.XamlRoot, window, kind);
            else if (action == "Search") await OpenSearchAsync(chatId: chat.Id, dialogRoot: view.XamlRoot);
            else if (action == "Saved") await ShowSavedMessagesAsync(chat, view.XamlRoot);
            // "Also on <service>": the Add dialog with that conversation checked. Nothing is added until its Add is chosen.
            else if (action.StartsWith(ConversationDetailsPane.AlsoOnAction, StringComparison.Ordinal) && MergedConversations.IsMerged(chat.Id))
                await AddToMergeAsync(chat, view.XamlRoot, action[ConversationDetailsPane.AlsoOnAction.Length..]);
            // An existing group's Rename, Add people and Remove: each asks its own confirmation before anything is sent.
            else if (await GroupDetailsActionAsync(chat, action, view.XamlRoot)) { }
            else if (action == "Mute")
            {
                await SetPreferenceAsync(chat, MessageLink.Core.Services.ChatSetting.Muted, !chat.IsMuted);
                view.ToggleDetails(); // Reopen with the current preference when next requested.
            }
        };
    }
}
