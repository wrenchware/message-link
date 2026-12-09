using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Conversations in their own windows. A conversation with its own window is written there: its draft, staged photos,
// reply, edit and typing notice belong to that window's composer. The main window still shows it when it is selected,
// read and scrolled as any other, with a button in the composer's place that switches to its window
// (ConversationView.WrittenElsewhere).
public sealed partial class MainWindow
{
    private readonly HashSet<string> movingToOwnWindow = [];

    private void InitializeConversationWindows()
    {
        conversationWindows.WindowClosed += ConversationWindowClosed;
        Closed += (_, _) => conversationWindows.WindowClosed -= ConversationWindowClosed;
        Conversation.WrittenElsewhere = id => IsInOwnWindow(Merges.DisplayId(id));
        Conversation.ElsewhereView = conversationWindows.ViewFor;
        Conversation.SwitchRequested += (_, id) => SwitchToOwnWindow(id);
    }

    private bool IsInOwnWindow(string chatId) => conversationWindows.IsOpen(chatId) || movingToOwnWindow.Contains(chatId);

    // What the conversation view treats as covered: it must not mark messages read or accept drops behind these.
    private bool ConversationObscured() => closed || dialogOpen || SettingsHost.Visibility == Visibility.Visible || WelcomeHost.Visibility == Visibility.Visible ||
        photoWindow is not null || NewChatHost.Visibility == Visibility.Visible || ConversationPane.Visibility != Visibility.Visible;

    // The person closed what covered the conversation to go back to it: Settings' close, New chat's Cancel, the viewer. Taking a cover
    // away moves nothing in the conversation, so a message that arrived behind it was never considered for a read. A cover closed on the way
    // somewhere else (opening another conversation closes Settings or New chat first) asks nothing: a read then was the left conversation's,
    // and Google's undoes its Mark unread at once. A dialog's own closing reaches the view through its gate.
    private void ReturnedToConversation()
    {
        if (!ConversationObscured()) Conversation.Uncovered();
    }

    // Its window comes forward with the caret in its composer.
    private void SwitchToOwnWindow(string chatId)
    {
        if (closed || conversationWindows.ViewFor(chatId) is not { } view || !conversationWindows.Show(chatId)) return;
        view.FocusComposer();
    }

    // The list row carries the latest local pin/mute state; fall back to the open conversation.
    private ChatSummary? SelectedChat() => History.ActiveChatId is { } id
        ? Chats.Chats.FirstOrDefault(row => row.Chat.Id == id)?.Chat ?? History.CurrentChat : null;

    private void ShowConversationMenu(FrameworkElement anchor)
    {
        if (SelectedChat() is { } chat)
            BuildChatMenu(chat, Root.XamlRoot).ShowAt(anchor, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
    }

    // The ⋯ menu of a conversation window, built here so both windows offer the same actions.
    internal void ShowWindowChatMenu(ConversationWindow window, FrameworkElement anchor)
    {
        if (closed) return;
        var chat = Chats.Chats.FirstOrDefault(row => row.Chat.Id == window.ChatId)?.Chat ?? window.View.History.CurrentChat;
        if (chat is not null)
            BuildChatMenu(chat, anchor.XamlRoot, window).ShowAt(anchor, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
    }

    // A conversation window's Ctrl+F: the search dialog scoped to its conversation, on its own screen.
    internal async Task SearchInWindowAsync(ConversationWindow window)
    {
        if (closed || window.Content?.XamlRoot is not { } root) return;
        AppLog.Write("shortcut search scope=conversation");
        await OpenSearchAsync(chatId: window.ChatId, dialogRoot: root);
    }

    // A conversation window's Ctrl+Shift+M and Ctrl+Shift+P, through the same local preference as the menu. Returns the
    // word to show ("Muted", "Unpinned" ...) once it is saved, or null when nothing changed.
    internal async Task<string?> ToggleWindowChatSettingAsync(ConversationWindow window, ChatSetting setting)
    {
        if (closed) return null;
        var chat = Chats.Chats.FirstOrDefault(row => row.Chat.Id == window.ChatId)?.Chat ?? window.View.History.CurrentChat;
        if (chat is null) return null;
        if (await WithPreferencesAsync(preferences => preferences.ToggleAsync(chat, setting)) is not { } toggled) return null;
        return PreferenceShown(toggled.Result) ? toggled.Word : null;
    }

    private async Task OpenCurrentInNewWindowAsync()
    {
        if (SelectedChat() is { } chat) await OpenInNewWindowAsync(chat);
    }

    internal async Task OpenInNewWindowAsync(ChatSummary chat)
    {
        if (closed || conversationWindows.Show(chat.Id)) return;
        var here = History.ActiveChatId == chat.Id;
        var targets = MergedConversations.IsMerged(chat.Id) ? chat.MemberChatIds : new[] { chat.Id };
        // Not only the open conversation: one switched away from while its photo still sends would hand its draft to the
        // new window, and a rejection then puts the caption back into a draft this window no longer owns.
        if (Transfers.IsBusy && (here || Transfers.IsHolding(chat.Id) || targets.Any(Transfers.IsHolding)))
        { Composer.Status = "Finish sending the attachment before opening this conversation in its own window."; return; }
        // A voice message being recorded, or waiting to be added, stays with this composer and would go on behind the button.
        if (here && Conversation.HoldsRecording)
        { Composer.Status = "Finish the voice message before opening this conversation in its own window."; return; }
        movingToOwnWindow.Add(chat.Id);
        try
        {
            // Keep this view and its in-memory draft authoritative until persistence acknowledges the handoff.
            var released = await Composer.ReleaseAsync(targets);
            if (!released)
            {
                Composer.Status = "The draft could not be saved, so the conversation stayed in this window.";
                return;
            }
            // The conversation stays on screen here; its composer here lets go of it, and the staged attachment, set aside
            // by that, moves with the window as the draft does.
            if (here) Conversation.ComposerHolderChanged();
            if (closed) return;
            conversationWindows.Open(chat, Transfers);
        }
        finally
        {
            movingToOwnWindow.Remove(chat.Id);
            WritingStaysHere(chat.Id);
        }
    }

    // A window that did not open (or closed before it was shown) leaves the writing here, whether the conversation was shown
    // here when the move began or was opened here while it ran: while the move lasted it counted as written elsewhere.
    private void WritingStaysHere(string chatId)
    {
        if (!closed && !conversationWindows.IsOpen(chatId) && IsShownHere(chatId)) Conversation.ComposerHolderChanged();
    }

    private bool IsShownHere(string chatId) => History.ActiveChatId is { } shown && Merges.DisplayId(shown) == Merges.DisplayId(chatId);

    // Its window closed: a conversation shown here is written here again, from the draft that window saved.
    private void ConversationWindowClosed(object? sender, string chatId)
    {
        if (!closed && IsShownHere(chatId)) Conversation.ComposerHolderChanged();
    }

    internal async Task MoveToMainWindowAsync(string chatId)
    {
        await conversationWindows.CloseAsync(chatId);
        // Closing waits for an attachment or dialog in that window to finish.
        if (closed || conversationWindows.IsOpen(chatId)) return;
        BringToFront();
        await OpenChatByIdAsync(chatId);
    }
}
