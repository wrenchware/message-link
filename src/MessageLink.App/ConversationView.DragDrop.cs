using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;

namespace MessageLink.App;

// Drop a photo or file anywhere on the open conversation to stage it in the composer, the same as picking one.
public sealed partial class ConversationView
{
    private void InitializeDragDrop()
    {
        ConversationPane.AllowDrop = true;
        // Handled-too: the message list and the composer text box see the drag first.
        ConversationPane.AddHandler(UIElement.DragEnterEvent, new DragEventHandler(ConversationPane_DragOver), true);
        ConversationPane.AddHandler(UIElement.DragOverEvent, new DragEventHandler(ConversationPane_DragOver), true);
    }

    private bool CanDropAttachment(DataPackageView data) =>
        !closed && History.SendChatId is not null && (Composer.IsReady || composerElsewhere) && !IsObscured() &&
        (data.Contains(StandardDataFormats.StorageItems) || data.Contains(StandardDataFormats.Bitmap));

    private bool dropOverlayLoaded;
    private void EnsureDropOverlay()
    {
        if (dropOverlayLoaded) return;
        dropOverlayLoaded = true;
        _ = FindName(nameof(DropOverlay));
        Views.Motion.AnimateVisibility(DropOverlay);
    }

    // The overlay covers the conversation once a drag arrives, so the drop never lands in the text box.
    private void ConversationPane_DragOver(object sender, DragEventArgs e)
    {
        if (!CanDropAttachment(e.DataView)) return;
        EnsureDropOverlay();
        DropOverlay.Visibility = Visibility.Visible;
        AcceptAttachmentDrag(e);
    }

    private void DropOverlay_DragOver(object sender, DragEventArgs e)
    {
        if (CanDropAttachment(e.DataView)) { AcceptAttachmentDrag(e); return; }
        e.AcceptedOperation = DataPackageOperation.None;
        DropOverlay.Visibility = Visibility.Collapsed;
    }

    private void AcceptAttachmentDrag(DragEventArgs e)
    {
        // While recording nothing else is staged, so Stop finds the composer as recording left it.
        // Shown, with where to drop instead, rather than refusing the drag without a word (WrittenElsewhere).
        var blocked = composerElsewhere ? "This conversation is open in another window. Drop it there."
            : recording is not null ? MessageLink.Presentation.Services.VoiceNoteRules.Recording
            : Composer.IsEditing ? "Finish or cancel the edit to attach a file."
            : Composer.HasReply ? "Cancel the reply to attach a file."
            : Transfers.IsBusy ? "Finishing another attachment…"
            : !Transfers.CanSend ? "Attachments aren't available in this conversation right now." : null;
        e.AcceptedOperation = blocked is null ? DataPackageOperation.Copy : DataPackageOperation.None;
        e.DragUIOverride.Caption = "Attach";
        e.DragUIOverride.IsCaptionVisible = blocked is null;
        DropOverlayTitle.Text = blocked is null ? "Drop to attach" : "Can't attach right now";
        DropOverlayDetail.Text = blocked ?? "Up to 10 photos, or one video or file. Add a message if you like, then press Enter to send.";
        e.Handled = true;
    }

    private void DropOverlay_DragLeave(object sender, DragEventArgs e) => DropOverlay.Visibility = Visibility.Collapsed;

    private async void DropOverlay_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (composerElsewhere) return;
        if (recording is not null) { ShowRecordingNotice(MessageLink.Presentation.Services.VoiceNoteRules.Recording, false); return; }
        if (!CanDropAttachment(e.DataView) || History.SendChatId is not { } chatId || Composer.HasReply || Composer.IsEditing || !Transfers.CanSend) return;
        e.Handled = true;
        var deferral = e.GetDeferral();
        var released = false;
        void Release() { if (!released) { released = true; deferral.Complete(); } }
        try
        {
            if (e.DataView.Contains(StandardDataFormats.StorageItems))
                // Reading a large file happens after the drag source has been released, once the dropped items are in hand.
                await Transfers.StageDroppedAsync(chatId, async () => { try { return await e.DataView.GetStorageItemsAsync(); } finally { Release(); } });
            else await Transfers.PastePhotoAsync(e.DataView);
        }
        catch (Exception) { Composer.Status = MessageLink.Presentation.Services.AttachmentDrop.Unreadable; }
        // StageDroppedAsync may refuse before reading anything.
        finally { Release(); }
        if (!closed) ComposeBox.Focus(FocusState.Programmatic);
    }
}
