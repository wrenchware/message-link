using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Presentation.ViewModels;
using MessageLink.Presentation.Services;
using Windows.ApplicationModel.DataTransfer;

namespace MessageLink.App.Views;

public sealed partial class MessageBubble
{
    private async void Message_ContextRequested(UIElement sender, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs args)
    {
        if (args.Handled || DataContext is not MessageItemViewModel item) return;
        args.Handled = true;
        var anchor = sender as FrameworkElement ?? MessageRoot;
        await ShowMessageActionsAsync(item.ActionMessage, anchor, at: args.TryGetPosition(anchor, out var point) ? point : null);
    }
    // Right-click on the words. A selectable TextBlock brings its own menu, which offers only Select All and handles the
    // request before the message's menu could see it. Its menu is removed (MessageBubble()), and this is
    // registered for handled requests too, so the words show the same menu as the ⋯ button, with Copy link over a link
    // and Copy selection when some of the words are selected.
    private async void Text_ContextRequested(UIElement sender, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs args)
    {
        if (DataContext is not MessageItemViewModel item || sender is not FrameworkElement text) return;
        // A TextBlock, or a Hermes reply's paragraphs (MessageBubble.Markdown's Flow).
        (IEnumerable<Microsoft.UI.Xaml.Documents.Inline> inlines, string selected, bool whole) words = text switch
        {
            TextBlock block => (block.Inlines, block.SelectedText, block.SelectedText == block.Text),
            RichTextBlock flow => (flow.Blocks.OfType<Microsoft.UI.Xaml.Documents.Paragraph>().SelectMany(p => p.Inlines), flow.SelectedText,
                flow.SelectionStart?.Offset == flow.ContentStart.Offset && flow.SelectionEnd?.Offset == flow.ContentEnd.Offset),
            _ => ([], "", false),
        };
        args.Handled = true;
        Windows.Foundation.Point? at = args.TryGetPosition(text, out var point) ? point : null;
        var link = at is { } spot ? LinkAt(words.inlines, spot) : null;
        var selection = words.selected is { Length: > 0 } selected && !words.whole ? selected : null;
        await ShowMessageActionsAsync(item.ActionMessage, text, link, selection, at);
    }
    internal static Uri? LinkAt(TextBlock text, Windows.Foundation.Point point) => LinkAt(text.Inlines, point);
    // The link under a point in the words. A Hyperlink is not an element and is never hit-tested on its own, so each of its
    // characters is measured: from its leading edge to its trailing edge, when both are on one line.
    private static Uri? LinkAt(IEnumerable<Microsoft.UI.Xaml.Documents.Inline> inlines, Windows.Foundation.Point point)
    {
        foreach (var link in inlines.OfType<Microsoft.UI.Xaml.Documents.Hyperlink>())
        {
            var position = link.ContentStart;
            while (position.Offset < link.ContentEnd.Offset &&
                position.GetPositionAtOffset(1, Microsoft.UI.Xaml.Documents.LogicalDirection.Forward) is { } next && next.Offset > position.Offset)
            {
                var from = position.GetCharacterRect(Microsoft.UI.Xaml.Documents.LogicalDirection.Forward);
                var to = next.GetCharacterRect(Microsoft.UI.Xaml.Documents.LogicalDirection.Backward);
                if (Math.Abs(from.Top - to.Top) < 1 && point.Y >= from.Top && point.Y <= from.Bottom &&
                    point.X >= Math.Min(from.X, to.X) && point.X <= Math.Max(from.X, to.X)) return link.NavigateUri;
                position = next;
            }
        }
        return null;
    }
    private static void CopyText(string value)
    {
        try { var content = new DataPackage(); content.SetText(value); Clipboard.SetContent(content); }
        catch { /* Clipboard may be held briefly by another application. */ }
    }
    private async void MessageActions_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MessageItemViewModel item || sender is not Button button) return;
        button.IsEnabled = false;
        try { await ShowMessageActionsAsync(item.ActionMessage, button); }
        finally { button.IsEnabled = true; }
    }
    private async Task ShowMessageActionsAsync(MessageLink.Core.Messaging.ChatMessage message, FrameworkElement anchor,
        Uri? link = null, string? selection = null, Windows.Foundation.Point? at = null)
    {
        var row = DataContext;
        if (row is MessageItemViewModel { IsScheduled: true } scheduledRow) { ShowScheduledActions(scheduledRow, anchor); return; }
        var actions = App.Ports.MessageActions;
        var source = (row as MessageItemViewModel)?.SourceChat;
        var savedScope = source is null ? null : await App.Ports.SavedMessageScopeAsync(source);
        var savedItem = savedScope is null ? null : await App.Ports.SavedMessages.GetAsync(savedScope, message.ChatId, message.Id);
        var isSaved = savedItem is not null;
        var (options, profile) = await actions.GetMenuAsync(message);
        if (!ReferenceEquals(DataContext, row) || !IsLoaded || !anchor.IsLoaded ||
            DataContext is not MessageItemViewModel current ||
            current.Message.Id != message.Id && !current.PhotoGroupMessages.Any(m => m.Id == message.Id)) return;
        var menu = new MenuFlyout();
        // What was right-clicked first: the link under the pointer (the whole address, not the shortened one shown), then
        // the words selected.
        if (link is not null)
        {
            var copyLink = new MenuFlyoutItem { Text = "Copy link", Icon = new FontIcon { Glyph = ((char)0xE71B).ToString() } };
            ToolTipService.SetToolTip(copyLink, link.AbsoluteUri);
            copyLink.Click += (_, _) => CopyText(link.AbsoluteUri);
            menu.Items.Add(copyLink);
        }
        if (selection is not null)
        {
            var copySelection = new MenuFlyoutItem { Text = "Copy selection", Icon = new SymbolIcon(Symbol.Copy) };
            copySelection.Click += (_, _) => CopyText(selection);
            menu.Items.Add(copySelection);
        }
        // A sign-in code in a message someone sent, first so it is the one click away. Found locally from the text, and
        // copied out of clipboard history; the code itself is never logged.
        if (!message.IsOutgoing && !message.IsDeleted && !message.IsHidden && OneTimeCode.Find(message.Text) is { } code)
        {
            var copyCode = new MenuFlyoutItem { Text = $"Copy code {code}", Icon = new FontIcon { Glyph = ((char)0xE8D7).ToString() } };
            copyCode.Click += (_, _) =>
                MessageLink.App.Services.AppLog.Write(MessageLink.App.Services.CodeClipboard.Copy(code) ? "code copied from=menu" : "code copy failed from=menu");
            menu.Items.Add(copyCode);
        }
        if (!string.IsNullOrWhiteSpace(message.Text) && !message.IsDeleted && !message.IsHidden)
        {
            var copy = new MenuFlyoutItem { Text = "Copy", Icon = new SymbolIcon(Symbol.Copy) };
            copy.Click += (_, _) => CopyText(MessageText.PlainText(message));
            menu.Items.Add(copy);
        }
        // The message's words, and its photos, go into another conversation's composer, and the user presses
        // Send. Its photos are read only once a conversation is chosen, because reading a received one can fetch it from
        // the service; ones its service cannot hand over now stay behind, and with no words either Forward is unavailable.
        var forwardText = ForwardContent.Text(message);
        var forwardPhotos = ForwardContent.Photos(message, current.PhotoGroupMessages);
        if (forwardText is not null || forwardPhotos.Count > 0)
        {
            var transfers = App.Ports.AttachmentsFor(XamlRoot);
            var readable = forwardPhotos.Count > 0 && forwardPhotos.All(transfers.CanSave) ? forwardPhotos : [];
            var forward = new MenuFlyoutItem { Text = "Forward…", IsEnabled = forwardText is not null || readable.Count > 0 };
            if (forwardPhotos.Count > 0 && readable.Count == 0)
                ToolTipService.SetToolTip(forward, "Photos can be forwarded while their service is connected.");
            forward.Click += async (_, _) => { if (App.Ports.Main is { } main) await main.ForwardAsync(forwardText, readable, XamlRoot); };
            menu.Items.Add(forward);
        }
        var bookmark = new MenuFlyoutItem { Text = isSaved ? "Unsave" : "Save", Icon = new FontIcon { Glyph = isSaved ? "\uE735" : "\uE734" },
            IsEnabled = savedScope is not null && (isSaved || !message.IsDeleted && !message.IsHidden) };
        ToolTipService.SetToolTip(bookmark, "Keep this message in Saved Messages.");
        bookmark.Click += async (_, _) =>
        {
            try
            {
                if (source is null || savedScope is null || await App.Ports.SavedMessageScopeAsync(source) != savedScope)
                    throw new InvalidOperationException("The account changed.");
                if (isSaved) await App.Ports.SavedMessages.RemoveAsync(savedScope, message.ChatId, message.Id);
                else await App.Ports.SavedMessages.SaveAsync(savedScope, source, message);
            }
            catch
            {
                if (!IsLoaded || actions.BeginDialog() is not { } dialogLease) return;
                try { await new ContentDialog { XamlRoot = XamlRoot, Title = "Could not update Saved Messages",
                    Content = "Check that the original account is still signed in and try again.", CloseButtonText = "Close" }.ShowAsync(); }
                finally { dialogLease.Dispose(); }
            }
        };
        menu.Items.Add(bookmark);
        if (RemindMenu(message, source, savedScope, savedItem) is { } remind) menu.Items.Add(remind);
        menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var attachment in message.Attachments.Where(App.Ports.Attachments.CanSave))
        {
            var save = new MenuFlyoutItem { Text = "Save attachment", Icon = new SymbolIcon(Symbol.Save) };
            save.Click += async (_, _) => await App.Ports.AttachmentsFor(XamlRoot).SaveAsync(attachment);
            menu.Items.Add(save);
        }
        if (options.CanEdit)
        {
            var edit = new MenuFlyoutItem { Text = "Edit message" };
            edit.Click += (_, _) => EditMessage(message, profile, options.MaxEditLength);
            menu.Items.Add(edit);
        }
        foreach (var everyone in new[] { false, true })
        {
            if (!(everyone ? options.CanDeleteForEveryone : options.CanDeleteForMe)) continue;
            var delete = new MenuFlyoutItem { Text = everyone ? "Delete for everyone" : "Delete for me" };
            delete.Click += async (_, _) => await DeleteMessageAsync(message, profile, everyone);
            menu.Items.Add(delete);
        }
        if (options.CanReply)
        {
            var reply = new MenuFlyoutItem { Text = "Reply" };
            reply.Click += async (_, _) => await ReplyAsync(actions, message, profile);
            menu.Items.Add(reply);
        }
        // What clicking the quote does, for keyboard users: the conversation finds and scrolls to the quoted message.
        if (current.Message.ReplyToId is { Length: > 0 } && !current.Message.IsDeleted)
        {
            var original = new MenuFlyoutItem { Text = "Go to original message" };
            original.Click += async (_, _) =>
            {
                for (var parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(this); parent is not null; parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(parent))
                    if (parent is ConversationView view) { await view.JumpToQuoteAsync(current); return; }
            };
            menu.Items.Add(original);
        }
        if (options.AddReactions.Count > 0 || options.AnyReaction)
        {
            var add = new MenuFlyoutSubItem { Text = "React" };
            foreach (var key in options.AddReactions)
            {
                var entry = new MenuFlyoutItem { Text = key };
                entry.Click += async (_, _) => { MarkOwnReaction(key); await actions.ReactAsync(message, key, false, profile); };
                add.Items.Add(entry);
            }
            if (options.AnyReaction)
            {
                if (add.Items.Count > 0) add.Items.Add(new MenuFlyoutSeparator());
                var more = new MenuFlyoutItem { Text = "More reactions…", Icon = new FontIcon { Glyph = "\uE76E" } };
                // Opened over the message once the menu has gone, so the two never stand together.
                more.Click += (_, _) => DispatcherQueue.TryEnqueue(() => { if (IsLoaded) ShowEveryReaction(MessageRoot, actions, message, options, profile); });
                add.Items.Add(more);
            }
            menu.Items.Add(add);
        }
        if (options.RemoveReactions.Count > 0)
        {
            var remove = new MenuFlyoutSubItem { Text = "Remove my reaction" };
            foreach (var key in options.RemoveReactions)
            {
                var entry = new MenuFlyoutItem { Text = key };
                entry.Click += async (_, _) => await actions.ReactAsync(message, key, true, profile);
                remove.Items.Add(entry);
            }
            menu.Items.Add(remove);
        }
        if (PendingRows.Of(message) == MessageLink.Core.Messaging.LocalSendState.Unconfirmed)
        {
            // A lookup only: the message was accepted for sending and is never submitted again from here.
            var check = new MenuFlyoutItem { Text = "Check again", Icon = new SymbolIcon(Symbol.Refresh) };
            check.Click += async (_, _) => { if (OwningView() is { } view) await view.History.CheckUnconfirmedAsync(message.ChatId); };
            menu.Items.Add(check);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        var sourceChat = current.SourceChat;
        var details = new MenuFlyoutItem { Text = "Message details", Icon = new FontIcon { Glyph = "\uE946" } };
        details.Click += async (_, _) => await ShowMessageDetailsAsync(message, sourceChat);
        menu.Items.Add(details);
        menu.Opened += (_, _) => { flyoutOpen=true; SetToolbarVisibility(); };
        menu.Closed += (_, _) => { flyoutOpen=false; pointerOver=false; keyboardWithin=HasKeyboardFocus(); SetToolbarVisibility(); };
        // A right-click opens it where the pointer is; the ⋯ button and the keyboard open it against their element.
        // Over selected words it opens without taking focus: selected words are highlighted only while they have it, and the highlight
        // would go the moment the menu opened, leaving Copy selection with nothing shown to copy.
        if (at is { } point) menu.ShowAt(anchor, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
        {
            Position = point,
            ShowMode = selection is null ? Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowMode.Auto : Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowMode.Transient,
        });
        else menu.ShowAt(anchor);
    }
}
