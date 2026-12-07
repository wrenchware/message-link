using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using Windows.System;

namespace MessageLink.App;

// Forward… and quick replies. Neither sends: forwarding puts a message's text and photos into the chosen conversation's composer,
// and a quick reply goes into the open one; the user presses Send. Choosing where to forward is a local lookup over
// the conversations this PC has already loaded, never a remote search, and opening the one chosen is the user's own
// navigation, so its ordinary read rule applies.
public sealed partial class MainWindow
{
    private const string TooLongToAdd = ComposerInsertion.TooLongToAdd;

    // One book for every window; each opening reads the protected row again, so nothing here goes stale.
    private QuickReplyBook? quickReplies;
    internal QuickReplyBook QuickReplies => quickReplies ??= new(App.Ports.State);

    internal sealed record ForwardChoice(string Label, ChatSummary Chat)
    {
        // What a screen reader says for the row.
        public override string ToString() => Label;
    }

    // The message menu's Forward…, from whichever window the message is in; root is that window's, so the choice opens
    // over the message that was chosen. photos are the message's pictures (ForwardContent.Photos): read from
    // the message only once a conversation is chosen, then staged in its composer with the text, as a share stages files
    // (ShareHandOff). Still nothing is sent: the photos wait in the box until the user presses Send, on every service.
    internal async Task ForwardAsync(string? text, IReadOnlyList<MessageAttachment> photos, XamlRoot? root)
    {
        if (closed || string.IsNullOrEmpty(text) && photos.Count == 0 || dialogOpen) return;
        root ??= Root.XamlRoot;
        // The shared dialog flag: no reading behind it, no other dialog over it, and no window closing under it.
        if (Actions.BeginDialog() is not { } dialogLease) return;
        ChatSummary? chosen;
        try
        {
            chosen = await ChooseForwardTargetAsync(root, detail: photos.Count == 0 ? null
                : $"{(photos.Count == 1 ? "The photo" : $"{photos.Count} photos")} will wait in the message box until you press Send.");
        }
        finally { dialogLease.Dispose(); }
        if (chosen is null || closed) { AppLog.Write("forward cancelled"); return; }
        IReadOnlyList<ForwardedPhoto>? pictures = null;
        if (photos.Count > 0)
        {
            var clock = Stopwatch.StartNew();
            pictures = await App.Ports.AttachmentsFor(root).ReadForForwardAsync(photos);
            if (closed) return;
            // All of them or none: part of a set staged looks like the whole of it.
            if (pictures is null)
            {
                AppLog.Write($"forward not staged reason=photos_unavailable count={photos.Count} ms={clock.ElapsedMilliseconds}");
                ShowActionNotice("Couldn't load the photos to forward. Check the service is connected, then try again.");
                return;
            }
        }
        var target = Merges.DisplayId(chosen.Id);
        ConversationView view;
        string where;
        if (conversationWindows.ViewFor(target) is { } popout)
        {
            conversationWindows.Show(target);
            (view, where) = (popout, "popout");
        }
        else
        {
            await OpenChatByIdAsync(target, "forward");
            if (closed) return;
            BringToFront();
            (view, where) = (Conversation, "main");
        }
        if (pictures is null) { await StageForwardAsync(view, target, text!, where); return; }
        var started = Stopwatch.StartNew();
        var composer = new ConversationView.ShareComposer(view, shown => ForwardTargetShown(view, shown));
        var outcome = await ShareHandOff.StageAsync(composer, target, () => view.StageForwardedPhotosAsync(pictures), text, TimeProvider.System);
        AppLog.Write(outcome == ShareOutcome.Staged
            ? $"forward staged kind=photos count={pictures.Count} text={text is not null} target={where} ms={started.ElapsedMilliseconds}"
            : $"forward not staged reason={Word(outcome)} kind=photos count={pictures.Count} target={where}");
    }

    // Also where a share goes (MainWindow.Share), under its own title and a line saying what will be staged.
    private async Task<ChatSummary?> ChooseForwardTargetAsync(XamlRoot root, string title = "Forward to", string? detail = null)
    {
        await Merges.EnsureLoadedAsync();
        var choices = Merges.Project(Chats.Inbox.AllLoadedChats)
            .Where(chat => !chat.IsSpam && chat.MergedIntoChatId is null && !chat.IsReadOnly && !chat.IsCallHistory &&
                !Services.GoogleVoice.GoogleVoiceModels.CallHistoryOnly(chat) && MessageLink.Presentation.Services.ForwardContent.IsTarget(chat))
            .OrderByDescending(chat => chat.LastActivity)
            .Select(chat => new ForwardChoice($"{chat.Title} · {chat.Network}", chat))
            .ToArray();
        ChatSummary? selected = null;
        var query = new TextBox { PlaceholderText = "Find a conversation", MaxLength = 200 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(query, "Find a conversation");
        var results = new ListView { Height = 330, SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true,
            ItemTemplate = ForwardChoiceTemplate(), ItemContainerStyle = PaletteChoiceStyle() };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(results, "Conversations");
        var width = root.Size.Width > 0 ? root.Size.Width : Root.ActualWidth;
        var content = new StackPanel { Spacing = 12, Width = Math.Clamp(width - 96, 280, 560) };
        if (detail is not null) content.Children.Add(new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, Opacity = .78 });
        content.Children.Add(query); content.Children.Add(results);
        var dialog = new ContentDialog { XamlRoot = root, Title = title, Content = content, CloseButtonText = "Cancel" };
        void Filter()
        {
            var words = query.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            results.ItemsSource = choices.Where(choice => words.All(word => choice.Label.Contains(word, StringComparison.CurrentCultureIgnoreCase))).Take(60).ToArray();
            results.SelectedIndex = results.Items.Count > 0 ? 0 : -1;
        }
        void Choose() { if (results.SelectedItem is ForwardChoice choice) { selected = choice.Chat; dialog.Hide(); } }
        query.TextChanged += (_, _) => Filter();
        query.KeyDown += (_, key) =>
        {
            if (key.Key == VirtualKey.Enter) { key.Handled = true; Choose(); }
            else if (key.Key is VirtualKey.Down or VirtualKey.Up && results.Items.Count > 0)
            {
                key.Handled = true;
                results.SelectedIndex = Math.Clamp(results.SelectedIndex + (key.Key == VirtualKey.Down ? 1 : -1), 0, results.Items.Count - 1);
                results.ScrollIntoView(results.SelectedItem);
            }
        };
        results.ItemClick += (_, args) => { if (args.ClickedItem is ForwardChoice choice) { selected = choice.Chat; dialog.Hide(); } };
        results.KeyDown += (_, key) => { if (key.Key == VirtualKey.Enter) { key.Handled = true; Choose(); } };
        dialog.Opened += (_, _) => query.Focus(FocusState.Programmatic);
        Filter();
        await dialog.ShowAsync();
        return selected;
    }

    private static DataTemplate ForwardChoiceTemplate() => (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
          <TextBlock Text="{Binding Label}" TextTrimming="CharacterEllipsis" VerticalAlignment="Center"/>
        </DataTemplate>
        """);

    // Waits for the chosen conversation's composer to be ready for it (ComposerInsertion.KeepWaiting: while that
    // conversation is still shown, so a combined one still finding its send route, or waiting for a service to be picked,
    // gets the text once it has one), then adds the text after anything already written there, on a line of its own. The
    // composer is the end of it: nothing here sends.
    private async Task StageForwardAsync(ConversationView view, string target, string text, string where)
    {
        var clock = Stopwatch.StartNew();
        while (!ForwardReady(view, target))
        {
            if (closed || !ComposerInsertion.KeepWaiting(clock.Elapsed, ForwardTargetShown(view, target)))
            { AppLog.Write($"forward not staged reason=not_ready target={where} ms={clock.ElapsedMilliseconds}"); return; }
            await Task.Delay(clock.Elapsed > ComposerInsertion.ForwardFirstWait ? 250 : 50);
        }
        switch (view.AppendText(text))
        {
            case ComposerInsertion.Staged.Inserted:
                AppLog.Write($"forward staged kind=text target={where} ms={clock.ElapsedMilliseconds}");
                break;
            case ComposerInsertion.Staged.TooLong:
                // The composer already says so (ComposerInsertion.Stage).
                AppLog.Write($"forward not staged reason=too_long target={where}");
                break;
            default:
                AppLog.Write($"forward not staged reason=not_ready target={where}");
                break;
        }
    }

    // The conversation is the one chosen and its composer is on its send route and ready. A combined conversation's
    // composer is on one of its services, so it is compared with the route rather than with the conversation's own id.
    internal static bool ForwardReady(ConversationView view, string target) =>
        view.History.ActiveChatId == target && view.History.SendChatId is { } route &&
        view.Composer.IsReady && view.Composer.ChatId == route;

    // The chosen conversation is still what this view shows, and the view is still on screen: the main window's, or the
    // conversation's own window while it stays open.
    private bool ForwardTargetShown(ConversationView view, string target) =>
        view.History.ActiveChatId == target && (ReferenceEquals(view, Conversation) || ReferenceEquals(conversationWindows.ViewFor(target), view));

    // Ctrl+K: each quick reply goes into the open conversation's composer at the caret.
    private async Task<IReadOnlyList<QuickReply>> PaletteQuickRepliesAsync()
    {
        try { return await QuickReplies.ProfileAsync() is { } profile ? await QuickReplies.LoadAsync(profile) : []; }
        catch (Exception) { return []; }
    }

    private Task InsertQuickReplyAsync(QuickReply reply)
    {
        if (Conversation.InsertText(reply.Text)) AppLog.Write("quick reply inserted from=palette");
        else if (Composer.IsReady) Composer.Status = TooLongToAdd;
        return Task.CompletedTask;
    }

    private async Task ShowQuickRepliesAsync()
    {
        if (dialogOpen || closed) return;
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        try { await QuickRepliesDialog.ShowAsync(Root.XamlRoot, QuickReplies); }
        finally { lease.Dispose(); }
    }
}
