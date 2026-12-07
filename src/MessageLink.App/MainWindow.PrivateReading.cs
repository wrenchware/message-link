using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Private reading in the main window: its Settings row and dialog, and the conversation menu's Send read receipt for a
// conversation read here that its service was not told of. See PrivateReading.
public sealed partial class MainWindow
{
    private TextBlock? PrivateReadingStatus => settingsView?.FindName("PrivateReadingStatus") as TextBlock;

    // The row's one line: what it does while nothing is on, else which services it is on for.
    private void UpdatePrivateReadingRow()
    {
        if (closed || PrivateReadingStatus is not { } line || App.Ports.PrivateReading is not { } reading) return;
        FollowPrivateReading(reading);
        line.Text = PrivateReadingLine(reading);
    }

    private const string PrivateReadingExplanation = "Read without sending read receipts or typing indicators.";

    private static string PrivateReadingLine(PrivateReading reading)
    {
        var on = PrivateReading.All.Where(reading.IsOn).Select(PrivateReading.Name).ToArray();
        return on.Length == 0 ? PrivateReadingExplanation
            : on.Length == PrivateReading.All.Count ? "On for every service."
            : "On for " + PrivateReadingServices(on) + ".";
    }


    private static string PrivateReadingServices(string[] on) => string.Join(", ", on[..^1]) + (on.Length > 1 ? " and " : "") + on[^1];

    // The row follows the choice when it changes from elsewhere (another device's change, or the server becoming known after a start where every service is
    // private), once, and lets go with the window.
    private bool followingPrivateReading;

    private void FollowPrivateReading(PrivateReading reading)
    {
        if (followingPrivateReading) return;
        followingPrivateReading = true;
        EventHandler changed = (_, _) => DispatcherQueue.TryEnqueue(UpdatePrivateReadingRow);
        reading.Changed += changed;
        Closed += (_, _) => reading.Changed -= changed;
    }

    // Choices apply as they are made, so the dialog only needs a way out.
    internal void PrivateReading_Click(object sender, RoutedEventArgs args)
    {
        if (closed || settingsView is null || App.Ports.PrivateReading is not { } reading) return;
        try { settingsView.ShowScreen(Views.PrivateReadingView.Title, ScreenCard(new Views.PrivateReadingView(reading)), UpdatePrivateReadingRow); }
        catch (Exception e) { Services.AppLog.Write($"private-reading screen failed error={e.GetType().Name}"); }
    }

    // Offered while a conversation behind this row was read here without its service being told and the service still
    // has it unread. Choosing it tells the service, which is the one thing private reading held back.
    private MenuFlyoutItem? SendReadReceiptItem(ChatSummary chat, Func<string, string, Func<Task>, MenuFlyoutItem> item)
    {
        if (Chats.Inbox.ReadHereOnly(chat) is not { Count: > 0 } ids) return null;
        var services = ids.Select(PrivateReading.Of).OfType<ReadService>().Select(PrivateReading.Name).Distinct().ToArray();
        var send = item("Send read receipt", ReadGlyph, () => SendReadReceiptAsync(chat, ids));
        ToolTipService.SetToolTip(send, $"Tells {string.Join(" and ", services)} it's read. Private reading held that back.");
        return send;
    }

    private async Task SendReadReceiptAsync(ChatSummary chat, IReadOnlyList<string> ids)
    {
        if (ChatBusy) return;
        chatActionBusy = true;
        try
        {
            var members = Chats.Inbox.AllLoadedChats.Where(c => ids.Contains(c.Id)).ToArray();
            var target = new ChatTarget(chat.Id, chat.Title, chat.Title, chat.Type == "group", members,
                [.. members.Select(m => m.Network).Distinct()], chat.LastActivity, false);
            // Only the conversations read here privately: a merged row's other members are not read by this.
            var outcome = await new ExplicitRead(App.Ports.ExplicitReadStateWriter, Chats.Inbox, Merges, ClearMergedSnoozeAsync).MarkAsync(target, _ => null);
            Services.AppLog.Write($"private-reading receipt members={members.Length} outcome={outcome.ToString().ToLowerInvariant()}");
            if (outcome is ReadOutcome.Failed) ShowChatListNotice("Couldn't send the read receipt. Nothing was retried.");
            else if (outcome is ReadOutcome.Unavailable) ShowChatListNotice("A read receipt isn't available for this conversation right now.");
        }
        catch (Exception) { ShowChatListNotice("Couldn't send the read receipt. Nothing was retried."); }
        finally { chatActionBusy = false; }
    }

    // Reading a merged conversation by hand ends its snooze, as reading it in its window does.
    private async Task ClearMergedSnoozeAsync(string chatId)
    {
        if (await NotificationIdentity.ProfileAsync(accessTokens) is { } profile)
            await App.Ports.ChatSnoozes.SetAsync(profile, chatId, null);
    }
}
