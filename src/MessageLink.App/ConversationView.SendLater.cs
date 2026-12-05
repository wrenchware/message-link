using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using MessageLink.App.Services;
using MessageLink.App.Views;

namespace MessageLink.App;

// Send later, from the composer: right-click (or the context key on) the send button, or Ctrl+Shift+Enter in the box, for
// a few times and Choose a time. The text and its reply leave the box as the scheduled row appears in the conversation;
// that row carries Send now, Edit and Cancel (MessageBubble). Staged photos and files go with them, uploaded to the server as it keeps the message.
public sealed partial class ConversationView
{
    private MenuFlyout? sendLaterMenu;

    private void InitializeSendLater()
    {
        if (App.Ports.ScheduledSends is null) return;
        sendLaterMenu = new MenuFlyout { Placement = FlyoutPlacementMode.TopEdgeAlignedRight };
        sendLaterMenu.Opening += (_, _) => FillSendLater(sendLaterMenu);
        ComposerSend.ContextFlyout = sendLaterMenu;
    }

    private void FillSendLater(MenuFlyout menu)
    {
        menu.Items.Clear();
        if (Composer.IsEditing)
        { menu.Items.Add(new MenuFlyoutItem { Text = "Send later isn't available while editing", IsEnabled = false }); return; }
        // Photos and files go as Send would take them now: not with a reply, and only once each is ready.
        if (Transfers.HasPhoto && Composer.HasReply) menu.Items.Add(new MenuFlyoutItem { Text = "A photo can't be sent as a reply", IsEnabled = false });
        else if (!CanScheduleHere) menu.Items.Add(new MenuFlyoutItem { Text = "Write a message to send later", IsEnabled = false });
        else LaterPicker.AddChoices(menu.Items, "Send", ScheduleComposerAsync, () => PickLaterAsync("Send later", "Schedule"));
        AddRepeatChoice(menu);
    }

    // What Send would send now can be scheduled: the words, or the staged photos and files with any words.
    private bool CanScheduleHere => Transfers.HasPhoto ? !Composer.HasReply && Transfers.CanSendPhoto && Composer.CanScheduleWith(files: true) : Composer.CanSchedule;

    // Ctrl+Shift+Enter: the same menu, from the keyboard (ComposerKeys.Route decides when).
    private void ShowSendLaterMenu() => sendLaterMenu?.ShowAt(ComposerSend.Visibility == Visibility.Visible ? ComposerSend : ComposeBox);

    // Kept for later as Send would go now: the change-of-service card asks first here too (ConversationView.RouteAsk).
    private async Task ScheduleComposerAsync(DateTimeOffset at)
    {
        if (closed || !CanScheduleHere) return;
        if (!AsksRouteFirst(() => ScheduleComposerNowAsync(at), () => CanScheduleHere)) await ScheduleComposerNowAsync(at);
    }

    private async Task ScheduleComposerNowAsync(DateTimeOffset at)
    {
        if (closed || !CanScheduleHere) return;
        var kept = Transfers.HasPhoto ? await Transfers.ScheduleStagedAsync(files => Composer.ScheduleAsync(at, files)) : await Composer.ScheduleAsync(at);
        if (kept && !closed) ComposeBox.Focus(FocusState.Programmatic);
    }

    private async Task<DateTimeOffset?> PickLaterAsync(string title, string primary)
    {
        if (closed || dialogOpen || XamlRoot is null) return null;
        try { return await LaterPicker.PickAsync(XamlRoot, title, primary, ShowDialogAsync); }
        catch (Exception failure) { AppLog.Write($"later picker failed error={failure.GetType().Name}"); return null; }
    }

    // A scheduled row's Send now, Cancel or Edit that did nothing or failed: the message is as its row shows, and the composer says why.
    internal void ShowScheduledNotice(string message)
    {
        if (closed) return;
        ComposerNotice.Severity = InfoBarSeverity.Informational;
        ComposerNotice.Message = message;
        ComposerNotice.IsOpen = true;
    }

    // A scheduled row's Edit: its words, reply and files come back to this view's composer, and it is no longer scheduled. False
    // when nothing came back. Its files are read first and joined once the edit is taken (AttachmentTransfers.PrepareTakenBackAsync). One Edit of a row at a time, its files'
    // read included, in this window or the other one showing the conversation, is the schedule's to hold (ScheduledSends.TakeForEditAsync): a second gets nothing back.
    internal async Task<bool> EditScheduledAsync(string id)
    {
        if (closed) return false;
        AttachmentTransfers.TakenBack? files = null;
        async Task<bool> ReadFilesAsync()
        {
            if (Composer.ScheduledFilesOf(id) is not { } carried) return true;
            files = await Transfers.PrepareTakenBackAsync(carried.ChatId, carried.Files, carried.Held);
            // The row may have moved on while its files were read (a piece sent, or one refused and put back): asked only for the files that were read, never for more.
            return files is not null && Composer.ScheduledFilesOf(id) is { } now && now.Files.Select(file => file.Id).SequenceEqual(carried.Files.Select(file => file.Id));
        }
        if (await Composer.EditScheduledAsync(id, ReadFilesAsync) is not { } left) return false;
        if (files is not null) Transfers.AddTakenBack(files, left);
        if (!closed) ComposeBox.Focus(FocusState.Programmatic);
        return true;
    }

    // A refused message's Edit: its words and reply come back to this view's composer, and its row goes.
    internal void EditNotSent(string localId)
    {
        if (!closed && Composer.EditNotSent(localId)) ComposeBox.Focus(FocusState.Programmatic);
    }

    // Goes to a message already in the history and lights it up, as a jump to a quote does, without reading more pages: one
    // held below the drawn rows is drawn first. What opening a reminder's notification uses once the conversation is open
    // at that message.
    internal async Task<bool> SpotlightMessageAsync(string chatId, string messageId)
    {
        if (closed) return false;
        if (MessageLink.Presentation.Services.QuotePaging.Target(History.Messages, chatId, messageId) is null && History.IsHeld(chatId, messageId))
        {
            StopFollowingForJump();
            History.Reach(chatId, messageId);
            await AfterPrependAsync();
            if (closed) return false;
        }
        if (MessageLink.Presentation.Services.QuotePaging.Target(History.Messages, chatId, messageId) is not { } target) return false;
        StopFollowingForJump();
        CentreOn(target);
        var scrolls = userScrolls;
        var bubble = await SettleOnAsync(target, () => closed || !History.ContainsChat(chatId) || userScrolls != scrolls);
        bubble?.Spotlight();
        UpdateJumpButton();
        return bubble is not null;
    }
}
