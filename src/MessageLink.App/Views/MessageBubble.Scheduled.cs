using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App.Views;

// A scheduled row's Send now, Edit and Cancel (Send later), and the message menu's Remind me.
public sealed partial class MessageBubble
{
    private ConversationView? OwningView()
    {
        for (var parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(this); parent is not null; parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(parent))
            if (parent is ConversationView view) return view;
        return null;
    }

    private async void ScheduledSendNow_Click(object sender, RoutedEventArgs args)
    {
        if (DataContext is MessageItemViewModel { IsScheduled: true } row && App.Ports.ScheduledSends is { } scheduled)
            await ScheduledActionAsync(ScheduledRowAction.SendNow, () => scheduled.SendNowAsync(row.Message.Id));
    }

    private async void ScheduledEdit_Click(object sender, RoutedEventArgs args)
    {
        if (DataContext is MessageItemViewModel { IsScheduled: true } row && OwningView() is { } view)
            await ScheduledActionAsync(ScheduledRowAction.Edit, () => view.EditScheduledAsync(row.Message.Id));
    }

    private async void ScheduledCancel_Click(object sender, RoutedEventArgs args)
    {
        if (DataContext is MessageItemViewModel { IsScheduled: true } row && App.Ports.ScheduledSends is { } scheduled)
            await ScheduledActionAsync(ScheduledRowAction.Cancel, () => scheduled.CancelAsync(row.Message.Id));
    }

    // These are async void, so a store that cannot be written (the protected state unavailable) would end the process.
    // The row stays as it was, which is what it says (a cancel or edit that is not kept puts the message back, still
    // scheduled), the failure is written by type only, and the conversation says what happened in the module's words.
    private async Task ScheduledActionAsync(ScheduledRowAction action, Func<Task<bool>> run)
    {
        var view = OwningView();
        try
        {
            if (!await run()) view?.ShowScheduledNotice(ScheduledSends.NotDoneSentence(action));
        }
        catch (Exception failure)
        {
            AppLog.Write($"scheduled-send action failed action={action switch { ScheduledRowAction.SendNow => "send_now", ScheduledRowAction.Edit => "edit", _ => "cancel" }} error={failure.GetType().Name}");
            view?.ShowScheduledNotice(ScheduledSends.FailedSentence(action, failure));
        }
    }

    // The menu of a scheduled row: what its footer offers, and Copy. It asks no service anything; the message is not sent.
    private void ShowScheduledActions(MessageItemViewModel row, FrameworkElement anchor)
    {
        var menu = new MenuFlyout();
        var now = new MenuFlyoutItem { Text = "Send now", Icon = new FontIcon { Glyph = ((char)0xE724).ToString() } };
        now.Click += (_, _) => ScheduledSendNow_Click(this, new RoutedEventArgs());
        var edit = new MenuFlyoutItem { Text = "Edit", Icon = new SymbolIcon(Symbol.Edit) };
        edit.Click += (_, _) => ScheduledEdit_Click(this, new RoutedEventArgs());
        var cancel = new MenuFlyoutItem { Text = "Cancel scheduled message", Icon = new SymbolIcon(Symbol.Cancel) };
        cancel.Click += (_, _) => ScheduledCancel_Click(this, new RoutedEventArgs());
        var copy = new MenuFlyoutItem { Text = "Copy", Icon = new SymbolIcon(Symbol.Copy) };
        var text = MessageText.PlainText(row.Message.Text ?? "");
        copy.Click += (_, _) =>
        {
            try { var content = new Windows.ApplicationModel.DataTransfer.DataPackage(); content.SetText(text); Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(content); }
            catch { /* Clipboard may be held briefly by another application. */ }
        };
        menu.Items.Add(now); menu.Items.Add(edit); menu.Items.Add(cancel);
        menu.Items.Add(new MenuFlyoutSeparator()); menu.Items.Add(copy);
        menu.Opened += (_, _) => { flyoutOpen = true; SetToolbarVisibility(); };
        menu.Closed += (_, _) => { flyoutOpen = false; pointerOver = false; keyboardWithin = HasKeyboardFocus(); SetToolbarVisibility(); };
        menu.ShowAt(anchor);
    }

    // Remind me: keeps the message in Saved Messages with a time (MessageReminders raises the notification). Saving it is
    // all this does; nothing reaches the service. Null when this message cannot have one (no current account for it).
    private MenuFlyoutSubItem? RemindMenu(ChatMessage message, ChatSummary? source, string? savedScope, SavedMessage? saved)
    {
        if (App.Ports.MessageReminders is null || source is null || savedScope is null || message.IsDeleted || message.IsHidden ||
            message.Id.StartsWith("local:", StringComparison.Ordinal)) return null;
        var remind = new MenuFlyoutSubItem { Text = "Remind me", Icon = new FontIcon { Glyph = ((char)0xE823).ToString() } };
        ToolTipService.SetToolTip(remind, "Keep this message in Saved Messages and get a notification about it later.");
        async Task SetAsync(DateTimeOffset? at)
        {
            try
            {
                if (await App.Ports.SavedMessageScopeAsync(source) != savedScope) throw new InvalidOperationException("The account changed.");
                await App.Ports.SavedMessages.SetReminderAsync(savedScope, source, message, at);
                AppLog.Write(at is { } when
                    ? $"message-reminder set id={ScheduledSends.Tag(message.ChatId + "\n" + message.Id)} in_min={(long)Math.Ceiling((when - DateTimeOffset.UtcNow).TotalMinutes)}"
                    : $"message-reminder cancelled id={ScheduledSends.Tag(message.ChatId + "\n" + message.Id)}");
            }
            catch
            {
                var actions = App.Ports.MessageActions;
                if (!IsLoaded || actions.BeginDialog() is not { } dialogLease) return;
                try { await new ContentDialog { XamlRoot = XamlRoot, Title = "Could not set the reminder",
                    Content = "Check that the original account is still signed in and try again.", CloseButtonText = "Close" }.ShowAsync(); }
                finally { dialogLease.Dispose(); }
            }
        }
        if (saved?.RemindAt is { } current)
        {
            remind.Items.Add(new MenuFlyoutItem { Text = "Reminder " + ScheduledSendRows.When(current, DateTimeOffset.UtcNow), IsEnabled = false });
            var cancel = new MenuFlyoutItem { Text = "Cancel reminder" };
            cancel.Click += async (_, _) => await SetAsync(null);
            remind.Items.Add(cancel);
            remind.Items.Add(new MenuFlyoutSeparator());
        }
        LaterPicker.AddChoices(remind.Items, "", at => SetAsync(at), PickReminderAsync);
        return remind;
    }

    private async Task<DateTimeOffset?> PickReminderAsync()
    {
        var actions = App.Ports.MessageActions;
        if (!IsLoaded || XamlRoot is null || actions.BeginDialog() is not { } dialogLease) return null;
        try { return await LaterPicker.PickAsync(XamlRoot, "Remind me", "Remind me", dialog => dialog.ShowAsync().AsTask()); }
        catch (Exception failure) { AppLog.Write($"later picker failed error={failure.GetType().Name}"); return null; }
        finally { dialogLease.Dispose(); }
    }
}
