using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using MessageLink.App.Services;
using MessageLink.App.Views;
using MessageLink.Presentation.Services;
using Windows.ApplicationModel.DataTransfer;

namespace MessageLink.App;

public sealed partial class ConversationView
{
    private string? composeRouteFamily;
    private (string? Send, string? Conversation) composeNetworks;
    private readonly Windows.UI.ViewManagement.AccessibilitySettings accessibility = new();
    private (Windows.UI.Color Fill, Windows.UI.Color Glyph)? sendColors;
    private string lastComposerText = "";
    private Storyboard? composerCollapse;

    // + is for real attachments: a photo or file from disk. Files can also be pasted into the composer or dropped on
    // the conversation, and GIFs live in the composer's picker beside emoji rather than here.
    //
    // The paperclip opens the file picker directly. When sending is unavailable (no connection, a transfer already in
    // flight) the picker can't open, and a click that did nothing would look broken. Then a one-item menu shows what
    // the button does, grayed out. A disabled button can't do that, because WinUI shows no tooltip on one.
    private void ComposeAdd_Click(object sender, RoutedEventArgs e)
    {
        if (!Composer.IsReady || Composer.IsEditing || sender is not FrameworkElement anchor) return;
        if (Transfers.CanSend) { SendAttachment_Click(sender, e); return; }
        var menu = new MenuFlyout();
        var file = new MenuFlyoutItem
        {
            Text = "Photo or file",
            Icon = new FontIcon { Glyph = ((char)0xE723).ToString() },
            IsEnabled = false,
        };
        menu.Items.Add(file);
        menu.ShowAt(anchor, new FlyoutShowOptions { Placement = FlyoutPlacementMode.TopEdgeAlignedLeft });
    }

    private ComposerPicker? picker;
    private void Emoji_Click(object sender, RoutedEventArgs e)
    {
        if (!Composer.IsReady || sender is not FrameworkElement anchor) return;
        picker ??= new ComposerPicker(InsertIntoComposer, StageGifAsync, ReadGifKey,
            () => GifKeyRequired?.Invoke(this, EventArgs.Empty), App.Ports.GifCatalog, App.Ports.State,
            App.Ports.Main?.QuickReplies, () => _ = ManageQuickRepliesAsync());
        picker.Show(anchor);
    }

    // The picker's "Manage quick replies…". The picker has closed by now; the dialog is this view's, so the window it is
    // in waits for it before closing, and nothing is marked read behind it.
    private async Task ManageQuickRepliesAsync()
    {
        if (closed || dialogOpen || XamlRoot is null || App.Ports.Main?.QuickReplies is not { } book) return;
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        try { await QuickRepliesDialog.ShowAsync(XamlRoot, book); }
        finally { lease.Dispose(); }
        if (!closed) ComposeBox.Focus(FocusState.Programmatic);
    }

    // Text chosen elsewhere — a quick reply — at the caret, over any selection. False when the composer is not ready
    // for it or the result would be longer than the composer takes; then nothing changes.
    internal bool InsertText(string text) => InsertIntoComposer(text);

    // A forwarded message: after whatever is already being written, on a line of its own, with the caret at the end.
    // The rule, and the "too long" line when it does not fit, are ComposerInsertion.Stage's; the box follows the
    // composer's text through its binding, and only the caret and focus are set here.
    internal ComposerInsertion.Staged AppendText(string text)
    {
        if (closed) return ComposerInsertion.Staged.NotReady;
        var staged = ComposerInsertion.Stage(Composer, text, ComposeBox.MaxLength);
        if (staged != ComposerInsertion.Staged.Inserted) return staged;
        ComposeBox.SelectionStart = (ComposeBox.Text ?? "").Length;
        ComposeBox.SelectionLength = 0;
        ComposeBox.Focus(FocusState.Programmatic);
        return staged;
    }

    private string? ReadGifKey()
    {
        try { return GiphyKeyStore.Read(); }
        catch { Composer.Status = "Windows could not read the GIF key. Check Settings."; return null; }
    }

    // The picker hands a chosen GIF back here, because the transfer, the conversation and the reply state belong to
    // the view. Null means it was staged; anything else is what the picker should say.
    private async Task<string?> StageGifAsync(CatalogGif gif)
    {
        if (Composer.IsEditing) return "Finish or cancel the edit before attaching a GIF.";
        if (Composer.HasReply) return "Cancel the selected reply before attaching a GIF.";
        if (!Transfers.CanSend) return "This conversation cannot take attachments right now.";
        if (History.SendChatId is not { } target) return "Open a conversation first.";
        if (ReadGifKey() is null) return Composer.Status;
        using var lifetime = new CancellationTokenSource();
        var at = await ProfileEpochs.ReadAsync(accessTokens);
        if (await Transfers.StageGifAsync(gif, App.Ports.GifCatalog, target, at, lifetime.Token)) return null;
        return string.IsNullOrEmpty(Transfers.Status) ? "Could not attach this GIF." : Transfers.Status;
    }

    // Emoji land at the caret, replacing a selection, and the caret follows them so several can be chosen in a row.
    private bool InsertIntoComposer(string text)
    {
        if (closed || !Composer.IsReady || string.IsNullOrEmpty(text)) return false;
        if (ComposerInsertion.Insert(ComposeBox.Text ?? "", ComposeBox.SelectionStart, ComposeBox.SelectionLength, text, ComposeBox.MaxLength) is not { } result) return false;
        ComposeBox.Text = result.Text;
        ComposeBox.SelectionStart = result.Caret;
        ComposeBox.SelectionLength = 0;
        ComposeBox.Focus(FocusState.Programmatic);
        return true;
    }
    // Clipboard.GetContent calls into another process, and while it waits COM hands this thread its window messages. Made
    // inside a XAML event (the composer's Paste or KeyDown), a pointer move delivered then re-enters XAML, which ends the
    // process (0xc000027b from CXcpDispatcher::CheckReentrancy, seen on a text paste). So the
    // event only asks Windows which formats are there, which sends no messages, and the clipboard is opened after it.
    // These are the formats behind DataPackageView's Bitmap and StorageItems.
    private static bool ClipboardMayHoldPhoto() =>
        IsClipboardFormatAvailable(2 /* CF_BITMAP */) || IsClipboardFormatAvailable(8 /* CF_DIB */) ||
        IsClipboardFormatAvailable(17 /* CF_DIBV5 */) || IsClipboardFormatAvailable(15 /* CF_HDROP */);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    private async Task PasteClipboardPhotoAsync()
    {
        await Task.Yield(); // Out of the event that asked, before the clipboard is opened.
        if (closed) return;
        DataPackageView content;
        try { content = Clipboard.GetContent(); }
        catch (Exception) { return; }
        try
        {
            if (content.Contains(StandardDataFormats.Bitmap) || content.Contains(StandardDataFormats.StorageItems)) { await Transfers.PastePhotoAsync(content); return; }
            // The formats said a picture and the clipboard said otherwise: the paste was already taken from the box, so
            // its text goes in here instead.
            AppLog.Write("composer paste photo=none fallback=text");
            if (content.Contains(StandardDataFormats.Text)) InsertIntoComposer(await content.GetTextAsync());
        }
        catch (Exception) { }
    }
    private async void Composer_Paste(object sender, TextControlPasteEventArgs e)
    {
        if (!Composer.IsReady) { e.Handled = true; return; }
        if (Composer.IsEditing || !ClipboardMayHoldPhoto()) return;
        e.Handled = true; await PasteClipboardPhotoAsync();
    }
    private async void SendComposer_Click(object sender, RoutedEventArgs e) => await SendComposerAsync();
    // Send, from the button or Enter: in a merged conversation the change-of-service card may ask first (ConversationView.RouteAsk), and while it
    // shows, Send is its answer.
    private async Task SendComposerAsync()
    {
        if (Composer.IsEditing) { await SaveComposerEditAsync(); return; }
        if (RouteAskOpen) { await ConfirmRouteAskAsync(); return; }
        if (WouldSendNow && AsksRouteFirst(SendComposerNowAsync, () => WouldSendNow)) return;
        await SendComposerNowAsync();
    }
    // Something Send would hand over now, rather than refuse with a reason or queue behind an upload already on its way.
    private bool WouldSendNow => !Transfers.IsBusy && (Transfers.HasPhoto ? !Composer.HasReply && Transfers.CanSendPhoto && Composer.CanSendFiles : Composer.CanSendOrQueue);
    // Never an edit's save: an edit is saved only by Send itself (above), not by a send the change-of-service card held.
    private async Task SendComposerNowAsync()
    {
        if (Composer.IsEditing) return;
        if (Transfers.IsBusy)
        {
            // Enter while this conversation's attachment uploads queues the words behind it; anything else
            // waits for the upload, as AttachmentBatchRules.WhileUploading says.
            var here = Composer.ChatId is { } chat && Transfers.IsSendingTo(chat);
            switch (AttachmentBatchRules.WhileUploading(here, true, Transfers.HasPhoto, Composer.IsEditing, Composer.HasReply, Composer.Text))
            {
                case AttachmentBatchRules.UploadEnter.Queue when Composer.CanSendOrQueue: await QueueAfterUploadAsync(Composer.ChatId!); break;
                case AttachmentBatchRules.UploadEnter.ReplyWaits: Composer.Status = AttachmentBatchRules.ReplyWaitsForUpload; break;
            }
            return;
        }
        // Where the words were when sent, so the new bubble can fly up from there. Measured in the message list's own
        // coordinates, the same ones its rows are measured in, and before the composer shrinks.
        try { sendOrigin = Transfers.HasPhoto ? null : (ComposeBox.TransformToVisual(MessageList).TransformPoint(default).Y, DateTimeOffset.UtcNow); }
        catch (ArgumentException) { sendOrigin = null; }
        if (Transfers.HasPhoto && Composer.HasReply) { Composer.Status = "A photo can't be sent as a reply. Remove the photo to send a text reply, or cancel the reply first."; return; }
        // Not while this window lets the conversation go (closing, or opening it in a window of its own), as words don't go then either.
        if (Transfers.HasPhoto && !Composer.CanSendFiles) return;
        if (Transfers.HasPhoto && History.SendChatId is { } target)
        {
            var text = Composer.Text;
            // The text leaves the composer as its message is drawn (see SendPhotoAsync). Its saved draft goes with it
            // then, before the outcome is known: an uncertain send must not leave a retryable copy behind, and a
            // rejected one puts it back. Clearing again on return covers a path that did not hand it over. Only what was
            // taken goes back, so text edited before the hand-off is not followed by a second copy of the original.
            var taken = false;
            // Sent from this composer: a merged conversation's filter shows every service again if it hides this one.
            if (Transfers.CanSendPhoto) History.ShowAllForOwnSend(target);
            if (await Transfers.SendPhotoAsync(text, () =>
                {
                    taken = Composer.ClearSubmittedText(target, text);
                    // What was typed after Send stays; the caret stays after it rather than jumping to the start.
                    if (taken && ComposeBox.Text is { Length: > 0 } left) ComposeBox.SelectionStart = left.Length;
                },
                () => { if (taken) Composer.RestoreSubmittedText(target, text); }))
            { Composer.ClearSubmittedText(target, text); await Composer.FlushDraftsAsync(); }
        }
        else await Composer.SendOrQueueAsync();
    }

    // The words leave the box now and are drawn under the upload; they go once it, and anything queued before them, has
    // been accepted (AttachmentTransfers.QueueAfterUpload). If it was not, they were never submitted and come back here,
    // after anything typed since, or into this conversation's draft if another is open; never resent by themselves.
    // app.log: "upload enter outcome=queued", then "outcome=withheld" when they come back.
    private async Task QueueAfterUploadAsync(string target)
    {
        var text = Composer.Text;
        (string LocalId, Task<bool> After, Task<bool> Accepted)? queued;
        try { queued = Transfers.QueueAfterUpload(target, text); }
        catch (InvalidOperationException) { Composer.Status = "Review pending sends before sending more messages."; return; }
        if (queued is not { } words) return;
        History.ShowAllForOwnSend(target);
        var taken = Composer.ClearSubmittedText(target, text);
        _ = Composer.FlushDraftAsync(target);
        AppLog.Write("upload enter outcome=queued");
        if (await words.After) return;
        if (taken) Composer.RestoreSubmittedText(target, text);
        if (!closed && Composer.ChatId == target) Composer.Status = AttachmentBatchRules.QueuedTextKept;
        AppLog.Write("upload enter outcome=withheld");
    }

    // After Send the multiline composer would lose all of its height in one layout frame. Hold its current height
    // for that frame and ease it back to the one-line surface while the outgoing bubble appears above it.
    //
    // Not on a conversation switch. That empties the box before the next draft is restored, and easing it would squeeze
    // the incoming draft (or its staged photos) into the shrinking height until it snapped to its own; the composer is not
    // ready then, while a send keeps it ready. Nor while a photo is handed to the history: the strip, the
    // caption's lines and the new row then change in one layout pass, and the arrival glide covers the list's movement.
    // Easing there starts at full speed against a glide that starts at rest, and the list drifts down before rising.
    private void ComposerTextChanged()
    {
        var prior = lastComposerText;
        lastComposerText = Composer.Text;
        // Text arriving while the ease runs (a restored draft, a rejected caption put back) takes its own height now.
        if (Composer.Text.Length != 0 && composerCollapse is { } running)
        { composerCollapse = null; running.Stop(); ComposeSurface.Height = double.NaN; }
        if (!Composer.IsReady || Transfers.IsSendingAttachment) return;
        if (prior.Length == 0 || Composer.Text.Length != 0 || !Motion.Enabled || ComposeSurface.ActualHeight < 46) return;
        composerCollapse?.Stop();
        var from = ComposeSurface.ActualHeight;
        // A reply or edit strip that stays keeps the box's top, so the box eases down to the text line under it. Which one
        // stays is the composer's state after the change, not what is drawn: ending an edit empties the box before its bar
        // goes. The two strips are drawn alike (their margins cancel out), so whichever was laid out gives the height.
        var target = ComposeBox.MinHeight + ComposeSurface.Padding.Top + ComposeSurface.Padding.Bottom +
            ComposeSurface.BorderThickness.Top + ComposeSurface.BorderThickness.Bottom +
            (Composer.HasReply || Composer.IsEditing ? Math.Max(ReplyPreview.ActualHeight, EditingBar.ActualHeight) : 0);
        ComposeSurface.Height = from;
        var animation = new DoubleAnimation
        {
            From = from, To = target, Duration = TimeSpan.FromMilliseconds(180),
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(animation, ComposeSurface);
        Storyboard.SetTargetProperty(animation, "Height");
        var storyboard = new Storyboard(); storyboard.Children.Add(animation);
        composerCollapse = storyboard;
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(composerCollapse, storyboard)) return;
            composerCollapse = null; ComposeSurface.Height = double.NaN;
        };
        storyboard.Begin();
    }
    private void InitializeSendButton()
    {
        ActualThemeChanged += (_, _) => UpdateSendButton();
        Loaded += (_, _) => UpdateSendButton();
        // A colour chosen in Settings reaches an open composer at once, as it does the bubbles above it.
        void ColoursChanged() { if (!closed) UpdateSendButton(); }
        AppPreferences.Changed += ColoursChanged;
        OnClose(() => AppPreferences.Changed -= ColoursChanged);
        // A quick fade and grow when the button appears for the first character. Attached whatever the setting is now,
        // as Motion.AnimateVisibility's are: WinUI asks it each time the button appears.
        var visual = ElementCompositionPreview.GetElementVisual(ComposerSend);
        var compositor = visual.Compositor;
        visual.CenterPoint = new Vector3(16, 16, 0);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Target = "Opacity"; fade.InsertKeyFrame(0, 0); fade.InsertKeyFrame(1, 1); fade.Duration = TimeSpan.FromMilliseconds(140);
        var grow = compositor.CreateVector3KeyFrameAnimation();
        grow.Target = "Scale"; grow.InsertKeyFrame(0, new Vector3(.6f, .6f, 1)); grow.InsertKeyFrame(1, Vector3.One); grow.Duration = TimeSpan.FromMilliseconds(140);
        var show = compositor.CreateAnimationGroup();
        show.Add(fade); show.Add(grow);
        ElementCompositionPreview.SetImplicitShowAnimation(ComposerSend, show);
    }
    // The send button appears only when there is something to send, filled with the colour its message will have: the
    // service it goes to, and for Google the expected route.
    private void UpdateSendButton()
    {
        UpdateMicButton();
        // Text can be sent while the conversation's send check is still running; it goes out when the check allows.
        ComposerSend.IsEnabled = !Transfers.IsBusy &&
            (Composer.IsEditing ? Composer.CanSaveEdit : Transfers.HasPhoto ? Transfers.CanSendPhoto && Composer.CanSendFiles : Composer.CanSendOrQueue);
        ComposerSend.Visibility = Transfers.HasPhoto || !string.IsNullOrWhiteSpace(Composer.Text) ? Visibility.Visible : Visibility.Collapsed;
        if (accessibility.HighContrast)
        {
            if (sendColors is null) return;
            sendColors = null;
            ComposerSend.ClearValue(Control.BackgroundProperty); ComposerSend.ClearValue(Control.ForegroundProperty);
            return;
        }
        var dark = ActualTheme == ElementTheme.Dark;
        var fill = BubblePalette.Outgoing(BubblePalette.Sending(composeNetworks.Send, composeNetworks.Conversation, composeRouteFamily, History.IsMerged), dark);
        (Windows.UI.Color Fill, Windows.UI.Color Glyph) colors = (fill, BubblePalette.Glyph(fill));
        if (sendColors.Equals(colors)) return;
        sendColors = colors;
        ComposerSend.Background = new SolidColorBrush(colors.Fill);
        ComposerSend.Foreground = new SolidColorBrush(colors.Glyph);
    }
    private async void SendAttachment_Click(object sender, RoutedEventArgs e)
    {
        if (Composer.HasReply) { Composer.Status = "A file can't be sent as a reply. Cancel the reply first."; return; }
        if (History.SendChatId is { } id)
            await Transfers.ChooseAndSendAsync(id, History.Title, XamlRoot);
    }
}
