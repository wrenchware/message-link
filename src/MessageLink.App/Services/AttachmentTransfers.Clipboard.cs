using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.Core.Services;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace MessageLink.App.Services;

public sealed partial class AttachmentTransfers
{
    // Viewable says the photo viewer can show it (a photo or a video); Width and Height are the original's, so a tile
    // can tell whether its thumbnail has the photo's shape. Appended, as positional records here are.
    public sealed record DraftPreview(string Id, ImageSource Preview, string Name, string Detail, bool Viewable = false,
        double? Width = null, double? Height = null);
    // Seconds marks a voice message recorded here, and how long it runs. Appended, as positional records here are.
    internal sealed record Photo(string Id, byte[] Bytes, ImageSource Preview, string? Profile, bool Allowed = false, bool IsGif = false, AttachmentFile? File = null, string MimeType = "image/png", double? Width = null, double? Height = null,
        double? Seconds = null) : StagedAttachment(Id, Bytes, Profile, IsGif, File, MimeType, Width, Height, Seconds);
    private readonly StagedByConversation<List<Photo>> photos = new(owners);
    private readonly HashSet<string> submittedPreviews = new(StringComparer.Ordinal);
    private Photo[] visiblePhotos = [];
    private DraftPreview[] visiblePhotoPreviews = [];
    private string? currentChat;
    public bool IsSendingAttachment => Holds.IsSendingTo(currentChat);
    public bool IsSendingTo(string chatId) => Holds.IsSendingTo(chatId);
    private IReadOnlyList<Photo> CurrentPhotos => currentChat is not null && photos.TryGetValue(currentChat, out var value) ? value : [];
    public bool HasPhoto => CurrentPhotos.Count > 0 && !IsSendingAttachment;
    public bool HasPhotoDrafts => photos.Count > 0;
    public string PhotoName => visiblePhotos is [var photo] ? photo.File?.Name ?? (photo.IsGif ? "GIF" : "Photo") : visiblePhotos.Length > 1 ? $"{visiblePhotos.Length} photos" : "";
    public string PhotoDetail => visiblePhotos is [var photo] ? AttachmentLabel.Detail(photo.File?.Name, photo.File?.MimeType ?? photo.MimeType, photo.Bytes.Length)
        : visiblePhotos.Length > 1 ? $"{visiblePhotos.Sum(item => item.Bytes.LongLength) / (1024.0 * 1024):0.#} MB total" : "";
    public bool CanSendPhoto => CurrentPhotos.Count > 0 && CurrentPhotos.All(photo => photo.Allowed) && live && !IsBusy;
    public IReadOnlyList<DraftPreview> PhotoPreviews => visiblePhotoPreviews;
    // Preflight retains the draft. Submission hands its preview to the optimistic
    // history row in one UI turn; accepting the receipt then changes no viewport size.
    // A recording is reviewed in its own player rather than as a tile on the strip (see StagedRecording).
    public bool ShowPhotoPreview => visiblePhotos.Length > 0 && !IsRecordingDraft;
    public double PhotoPreviewOpacity => IsSendingAttachment ? 0.55 : 1;
    private void UpdatePhoto()
    {
        OnPropertyChanged(nameof(HasPhoto)); OnPropertyChanged(nameof(HasPhotoDrafts));
        var visible = CurrentPhotos.Where(photo => !submittedPreviews.Contains(photo.Id)).ToArray();
        if (!visiblePhotos.SequenceEqual(visible))
        {
            visiblePhotos = visible;
            visiblePhotoPreviews = visible.Select(photo => new DraftPreview(photo.Id, photo.Preview,
                photo.File?.Name ?? (photo.IsGif ? "GIF" : "Photo"),
                AttachmentLabel.Detail(photo.File?.Name, photo.File?.MimeType ?? photo.MimeType, photo.Bytes.Length),
                IsViewable(photo), photo.Width, photo.Height)).ToArray();
            OnPropertyChanged(nameof(PhotoPreviews)); OnPropertyChanged(nameof(ShowPhotoPreview));
            OnPropertyChanged(nameof(PhotoName)); OnPropertyChanged(nameof(PhotoDetail));
            OnPropertyChanged(nameof(StagedRecording));
        }
        OnPropertyChanged(nameof(CanSendPhoto));
        OnPropertyChanged(nameof(CanArrangePhotos));
        OnPropertyChanged(nameof(IsSendingAttachment));
        OnPropertyChanged(nameof(PhotoPreviewOpacity));
    }
    private void HandPreviewToHistory(IEnumerable<string> drawn)
    {
        submittedPreviews.UnionWith(drawn);
        UpdatePhoto();
    }
    public void RemovePhoto(string id)
    {
        if (IsBusy || currentChat is null || !photos.TryGetValue(currentChat, out var items)) return;
        items.RemoveAll(photo => photo.Id == id);
        if (items.Count == 0) photos.Remove(currentChat);
        UpdatePhoto();
    }
    public void ClearPhotos() { photos.Clear(); UpdatePhoto(); }
    // The signed-in Messenger account changed: the photos shown for a Messenger conversation are the new account's own.
    public void AccountChanged() => UpdatePhoto();

    // Staged photos can be put in another order while nothing is being prepared or sent. The order shown is the order
    // sent: SendPhotoAsync reads this same list front to back for the batch and for the one-by-one path alike.
    public bool CanArrangePhotos => !IsBusy && !IsSendingAttachment && CurrentPhotos.Count > 1;
    public bool MovePhoto(string id, int index)
    {
        if (!CanArrangePhotos || currentChat is null || !photos.TryGetValue(currentChat, out var items)) return false;
        if (!StagedPhotoOrder.Move(items, items.FindIndex(photo => photo.Id == id), index)) return false;
        UpdatePhoto();
        return true;
    }

    // The staged photos as the photo viewer takes them, and the one to open first. They carry the same local bytes the
    // send will read, under the ids the send will use, so looking at them copies, fetches and sends nothing, and the
    // draft is left exactly as it was. Null when that photo is not one the viewer shows (a document, say).
    public (MessageAttachment Selected, IReadOnlyList<MessageAttachment> Photos)? StagedForViewing(string id)
    {
        var viewable = visiblePhotos.Where(IsViewable).ToArray();
        var index = Array.FindIndex(viewable, photo => photo.Id == id);
        if (index < 0) return null;
        var attachments = viewable.Select(photo => photo.IsImage ? photo.PendingPicture() : ViewingVideo(photo)).ToArray();
        return (attachments[index], attachments);
    }
    private static bool IsViewable(Photo photo) =>
        photo.IsImage || photo.Type.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
    private static MessageAttachment ViewingVideo(Photo photo)
    {
        var mime = photo.File?.MimeType ?? photo.MimeType;
        return new(photo.File?.Name ?? "Video", "video", mime, photo.Bytes.LongLength, false, false, false, photo.Id,
            DraftMediaStore.Put(photo.Id, photo.Bytes, mime), Width: photo.Width, Height: photo.Height);
    }

    // A staged attachment follows its conversation between the main window and a conversation window, and so does what joins it later (AddTakenBack).
    // One on its way to a service or the schedule stays, with the conversation; the windows refuse to move it meanwhile.
    public void MoveDraft(string chatId, AttachmentTransfers destination)
    {
        if (ReferenceEquals(destination, this) || IsHolding(chatId)) return;
        Handoffs.HandTo(chatId, destination.Handoffs);
        if (!photos.Remove(chatId, out var photo)) return;
        destination.photos[chatId] = photo;
        UpdatePhoto(); destination.UpdatePhoto();
    }

    public async Task PastePhotoAsync(DataPackageView clipboard)
    {
        if (IsBusy || currentChat is null || RefusedWhileRecording()) return;
        var target = currentChat;
        if (!photos.ContainsKey(target) && photos.Count >= 4) { Status = "Photos can wait to be sent in up to four conversations at once. Send or remove one of those first."; return; }
        // A GIF copied as a file (for example from the Windows emoji panel) is staged as is, so it stays animated (AttachmentPaste).
        Func<Task<IReadOnlyList<StorageFile?>>>? read = clipboard.Contains(StandardDataFormats.StorageItems)
            ? async () => (await clipboard.GetStorageItemsAsync()).Select(item => item as StorageFile).ToArray() : null;
        var said = await AttachmentPaste.StageAsync(() => Hold(), read, file => file.ContentType == "image/gif",
            async files =>
            {
                Advisory(files.Count > 1 ? "Preparing photos..." : "Preparing GIF...");
                await StageFilesAsync(target, files, await ProfileEpochs.ReadAsync(tokens));
            },
            () => StagePastedPictureAsync(target, clipboard));
        if (said is not null) Status = said;
    }

    // The copied picture, re-encoded. Runs under the paste's hold (AttachmentPaste).
    private async Task StagePastedPictureAsync(string target, DataPackageView clipboard)
    {
        Advisory("Preparing clipboard photo...");
        var at = await ProfileEpochs.ReadAsync(tokens);
        using var source = await OpenClipboardImageAsync(clipboard);
        var (bytes, mimeType) = await ClipboardPhotoEncoder.EncodeAsync(source);
        using var encoded = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(encoded.GetOutputStreamAt(0)))
        { writer.WriteBytes(bytes); await writer.StoreAsync(); }
        var dimensions = await ReadPhotoDimensionsAsync(encoded);
        // Decoded in the photo's own shape, so its tile crops it the way the viewer will show it and it can grow
        // into the viewer without changing shape on the way.
        var decode = StagedPhotoOrder.PreviewDecode(dimensions.Width, dimensions.Height);
        var preview = new BitmapImage { DecodePixelWidth = decode.Width, DecodePixelHeight = decode.Height };
        encoded.Seek(0); await preview.SetSourceAsync(encoded);
        if (!await at.StillAsync()) { Status = "Connection changed. Paste the photo again."; return; }
        var permission = await backend.GetFilePermissionAsync(target, StagedAttachment.Picture(bytes, mimeType));
        if (!permission.Allowed) { Status = permission.Reason; return; }
        if (!TryAdd(target, [new(Guid.NewGuid().ToString("N"), bytes, preview, at.Profile, true, MimeType: mimeType, Width: dimensions.Width, Height: dimensions.Height)])) return;
        // The photo appearing in the composer says it is ready.
        Advisory("Photo ready. Add text if you like, then press Enter to send.");
    }
    private static async Task<IRandomAccessStream> OpenClipboardImageAsync(DataPackageView clipboard)
    {
        if (clipboard.Contains(StandardDataFormats.Bitmap)) return await (await clipboard.GetBitmapAsync()).OpenReadAsync();
        var items = await clipboard.GetStorageItemsAsync();
        if (items.Count != 1 || items[0] is not StorageFile file || !TypeOf(file).StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException();
        return await file.OpenReadAsync();
    }
    private bool TryAdd(string chatId, IReadOnlyList<Photo> additions)
    {
        if (!photos.CanHold(chatId))
        { Status = "Messenger's signed-in account isn't confirmed yet, so attachments can't be added. Try again in a moment."; return false; }
        var existing = photos.TryGetValue(chatId, out var current) ? current : [];
        var problem = AttachmentBatchRules.Validate(chatId, existing.Count, existing.Sum(photo => photo.Bytes.LongLength),
            photos.Values.SelectMany(items => items).Sum(photo => photo.Bytes.LongLength),
            additions.Select(photo => new AttachmentBatchItem(photo.File?.MimeType ?? photo.MimeType, photo.Bytes.LongLength)).ToArray());
        if (problem is not null) { Status = problem; return false; }
        if (existing.Count > 0 && (!existing.All(photo => photo.IsImage) || !additions.All(photo => photo.IsImage)))
        { Status = "Send or remove the existing file before adding another. Multiple selection is available for photos."; return false; }
        if (!photos.TryGetValue(chatId, out var target)) photos[chatId] = target = [];
        target.AddRange(additions);
        UpdatePhoto();
        return true;
    }
    // The pending tile must reserve the same aspect ratio as the eventual provider copy. A decoded thumbnail's
    // dimensions are not the original dimensions, and clipboard previews may request both width and height.
    private static async Task<(double? Width, double? Height)> ReadPhotoDimensionsAsync(IRandomAccessStream source)
    {
        try
        {
            source.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(source);
            return decoder.OrientedPixelWidth > 0 && decoder.OrientedPixelHeight > 0 &&
                (ulong)decoder.OrientedPixelWidth * decoder.OrientedPixelHeight <= 80_000_000
                ? (decoder.OrientedPixelWidth, decoder.OrientedPixelHeight) : (null, null);
        }
        catch (Exception) { return (null, null); }
    }

    // The send's rules are AttachmentSend's (Presentation, run by the harness); this keeps the draft in step with it.
    public async Task<bool> SendPhotoAsync(string text, Action? textLeaving = null, Action? textReturned = null)
    {
        if (!CanSendPhoto || currentChat is null || !photos.TryGetValue(currentChat, out var set)) return false;
        var target = currentChat; var batch = set.ToArray(); var hold = Hold(AttachmentWork.Sending, target); UpdatePhoto();
        try
        {
            // The gate words queued during this upload wait on is in place before the send first calls the composer back.
            var sending = sender.Prepare(target, batch, text, new SendView(this, set, textLeaving, textReturned));
            queueTail = sending.Accepted;
            return await sending.RunAsync();
        }
        finally
        {
            // Every submitted photo has left the draft (a refused one is on its row, with Retry). Only an
            // unsubmitted remainder becomes visible again.
            submittedPreviews.ExceptWith(batch.Select(photo => photo.Id));
            hold.Dispose(); UpdatePhoto();
        }
    }

    // The draft's side of a send: its notices, the strip handing tiles to their rows, and the photos leaving the list this
    // send took them from (set), not found again by account: see RemoveInstance.
    private sealed class SendView(AttachmentTransfers transfers, List<Photo> set, Action? textLeaving, Action? textReturned) : IAttachmentSendView
    {
        public void Notice(string text) => transfers.Status = text;
        public void Advise(string text) => transfers.Advisory(text);
        public void Drawn(IReadOnlyCollection<string> ids) => transfers.HandPreviewToHistory(ids);
        public void Submitted(IReadOnlyCollection<string> ids)
        {
            set.RemoveAll(item => ids.Contains(item.Id));
            if (set.Count == 0) transfers.photos.RemoveInstance(set);
            transfers.UpdatePhoto();
        }
        public void TextLeaving() => textLeaving?.Invoke();
        public void TextReturned() => textReturned?.Invoke();
    }

    // Enter during an upload (AttachmentBatchRules.WhileUploading). What the words queued behind the upload in
    // progress wait for: the upload's own outcome (AttachmentSending.Accepted), then each set of words queued before them
    // (Outbox.SendAfter), so they reach the other person in the order written and never ahead of an attachment that did not go.
    private Task<bool>? queueTail;

    /// <summary>
    /// Words to send after the attachment uploading to <paramref name="chatId"/> now: drawn under it at once, submitted
    /// once it and everything queued before were accepted, and withheld otherwise (After then says false, and the caller
    /// gives the words back). Null when nothing is uploading there. Throws, before anything is added, when a hundred sends
    /// are already pending. Nothing here sends by itself: the words are what the user pressed Enter on.
    /// </summary>
    public (string LocalId, Task<bool> After, Task<bool> Accepted)? QueueAfterUpload(string chatId, string text)
    {
        if (!Holds.IsSendingTo(chatId) || queueTail is not { } after) return null;
        var (localId, accepted) = outbox.SendAfter(chatId, text, after);
        queueTail = accepted;
        return (localId, after, accepted);
    }
}
