using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using Windows.Storage.Streams;

namespace MessageLink.App.Services;

// Send later with the staged photos and files, and Edit on a scheduled message with photos or files (protocol 37): its files come
// back to this composer with its words. The server keeps nothing of a message taken back, so every file is read and made ready here first, and added only once the edit has taken the message back: a file that cannot be read, or a
// composer that could not take them, leaves the message scheduled rather than losing them.
public sealed partial class AttachmentTransfers
{
    /// <summary>
    /// Send later with the photos and files staged in this conversation, checked as Send checks them (<see cref="CanSendPhoto"/>): <paramref name="schedule"/> is handed
    /// them in the order shown, and they leave the composer only once it says the message was kept. Nothing else can take or change them meanwhile.
    /// </summary>
    public async Task<bool> ScheduleStagedAsync(Func<IReadOnlyList<ScheduledAttachment>, Task<bool>> schedule)
    {
        if (!CanSendPhoto || currentChat is null || !photos.TryGetValue(currentChat, out var set)) return false;
        var staged = set.ToArray();
        // Held to this conversation while it uploads, as a send is (IsHolding): its draft is not handed to a window of its own meanwhile, where Send would send it too.
        var hold = Hold(AttachmentWork.Scheduling, currentChat);
        try
        {
            if (!await schedule([.. staged.Select(photo => new ScheduledAttachment(photo.SendFile, Pixels(photo.Width), Pixels(photo.Height)))])) return false;
            set.RemoveAll(photo => staged.Contains(photo));
            if (set.Count == 0) photos.RemoveInstance(set);
            return true;
        }
        finally { hold.Dispose(); UpdatePhoto(); }
    }

    /// <summary>A photo or file of <paramref name="chatId"/> is on its way to a service or to the schedule: its draft stays with this composer.</summary>
    public bool IsHolding(string chatId) => Holds.IsHolding(chatId);

    // A held file's bytes, as staged (a staged file is already in memory, under its conversation's limit).
    private static async Task<byte[]> ReadHeldAsync(AttachmentFile file, CancellationToken cancellationToken)
    {
        await using var source = await file.OpenRead(cancellationToken);
        using var copy = new MemoryStream(checked((int)file.Length));
        await source.CopyToAsync(copy, cancellationToken);
        return copy.ToArray();
    }

    private static int? Pixels(double? measured) => measured is > 0 and <= int.MaxValue ? (int)measured.Value : null;

    /// <summary>A scheduled message's files, read and ready for this composer, waiting for its Edit to be taken.</summary>
    public sealed class TakenBack
    {
        internal TakenBack(string chatId, IReadOnlyList<Photo> files) { ChatId = chatId; Files = files; }
        internal string ChatId { get; }
        internal IReadOnlyList<Photo> Files { get; }
    }

    /// <summary>
    /// Reads <paramref name="files"/> (the attachments of a scheduled row, read from the server by id, or from <paramref name="held"/>: the same files as this run staged them,
    /// for a stand-in the server may never have made) and makes their tiles. Null, with the reason in Status, when one cannot be read or this composer could not take them now
    /// (another attachment is waiting in it or on its way); nothing has changed then.
    /// </summary>
    public async Task<TakenBack?> PrepareTakenBackAsync(string chatId, IReadOnlyList<MessageAttachment> files, IReadOnlyList<ScheduledAttachment>? held = null,
        CancellationToken cancellationToken = default)
    {
        if (RefusedWhileRecording()) return null;
        // Another attachment is being prepared, sent or scheduled: this waits for it, so the files read here never meet a composer still changing.
        if (IsBusy) { Status = "Wait for the attachment on its way to finish, then choose Edit again."; return null; }
        if (photos.TryGetValue(chatId, out var waiting) && waiting.Count > 0 || !photos.ContainsKey(chatId) && photos.Count >= 4 || !photos.CanHold(chatId))
        { Status = "Send or remove the attachment in this conversation before editing a scheduled message with files."; return null; }
        // The composer's own limits, all its conversations' drafts counted, asked before the edit: once the message is taken back these files are only here.
        if (AttachmentBatchRules.Validate(chatId, 0, 0, photos.Values.SelectMany(items => items).Sum(photo => photo.Bytes.LongLength),
            [.. files.Select(file => new AttachmentBatchItem(file.MimeType ?? "application/octet-stream", file.Size ?? 0))]) is { } problem)
        { Status = problem; return null; }
        using var hold = Hold();
        var at = await ProfileEpochs.ReadAsync(tokens);
        var prepared = new List<Photo>(files.Count);
        foreach (var (attachment, place) in files.Select((attachment, place) => (attachment, place)))
        {
            byte[] bytes;
            try { bytes = held is null ? await ReadAsync(attachment, AttachmentBatchRules.FileBytesLimit(chatId), cancellationToken) : await ReadHeldAsync(held[place].File, cancellationToken); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { Status = "Couldn't edit this message: its files couldn't be read."; return null; }
            var mimeType = attachment.MimeType ?? "application/octet-stream";
            var name = attachment.Name ?? "Attachment";
            var file = new AttachmentFile(name, mimeType, bytes.Length,
                ct => { ct.ThrowIfCancellationRequested(); return Task.FromResult<Stream>(new MemoryStream(bytes, false)); }, attachment.IsVoiceNote, attachment.DurationSeconds);
            ImageSource preview = new BitmapImage();
            (double? Width, double? Height) dimensions = (attachment.Width, attachment.Height);
            if (mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                // Decoded in the photo's own shape, as a forwarded or pasted photo's tile is.
                using var encoded = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(encoded.GetOutputStreamAt(0))) { writer.WriteBytes(bytes); await writer.StoreAsync(); }
                dimensions = await ReadPhotoDimensionsAsync(encoded);
                var decode = StagedPhotoOrder.PreviewDecode(dimensions.Width, dimensions.Height);
                var picture = new BitmapImage { DecodePixelWidth = decode.Width, DecodePixelHeight = decode.Height };
                encoded.Seek(0); await picture.SetSourceAsync(encoded);
                preview = picture;
            }
            prepared.Add(new(Guid.NewGuid().ToString("N"), bytes, preview, at.Profile, true, mimeType == "image/gif", file, mimeType, dimensions.Width, dimensions.Height));
        }
        if (!await at.StillAsync()) { Status = "Connection changed. Choose Edit again."; return null; }
        return new TakenBack(chatId, prepared);
    }

    /// <summary>
    /// The edit took the message back with <paramref name="left"/> files still to go: the last that many of those read (a message sending while its files were read went on
    /// from the first) join its conversation's composer, the one open or not: the composer holding the conversation when the edit returns (ComposerHandoffs), as its
    /// window may have closed meanwhile and handed the conversation back. Never lost: the server holds nothing of them now, so a composer that would refuse them (room
    /// was checked before the edit, and something was added meanwhile) keeps them all the same, and says why above the box.
    /// </summary>
    public void AddTakenBack(TakenBack taken, int left)
    {
        if (Handoffs.Holder(taken.ChatId) is var holder && !ReferenceEquals(holder, this)) { holder.AddTakenBack(taken, left); return; }
        // More left than were read (the message changed between the window's look and the server's answer): the window checks the row again just before it asks, so this
        // is a race it lost; what was read still joins, and the count says what could not.
        if (left > taken.Files.Count) AppLog.Write($"scheduled-send edit files_missing={left - taken.Files.Count}");
        var files = taken.Files.Skip(Math.Max(0, taken.Files.Count - left)).ToList();
        if (files.Count == 0 || TryAdd(taken.ChatId, files)) return;
        try
        {
            if (!photos.TryGetValue(taken.ChatId, out var target)) photos[taken.ChatId] = target = [];
            target.AddRange(files);
            UpdatePhoto();
        }
        catch (Exception failure) { AppLog.Write($"scheduled-send edit files_unkept error={failure.GetType().Name}"); }
    }
}
