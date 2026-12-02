using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using Windows.Storage.Streams;

namespace MessageLink.App.Services;

// Forward with photos (MainWindow.Forward): the pictures are read from the message in the window it is in,
// then staged in the chosen conversation's composer here, as pasted photos are. The composer's own Send sends them.
public sealed partial class AttachmentTransfers
{
    /// <summary>
    /// The photos of a message, read as the service holds them, for Forward. Null when one cannot be handed over now (its
    /// service is not connected, or it is not one this build reads) or is not a picture the composer takes; the forward
    /// then stages nothing rather than part of a set. Reading a received photo can fetch it from the service, so this runs
    /// only for Forward's own choice.
    /// </summary>
    public async Task<IReadOnlyList<ForwardedPhoto>?> ReadForForwardAsync(IReadOnlyList<MessageAttachment> attachments, CancellationToken cancellationToken = default)
    {
        if (attachments.Count == 0 || attachments.Any(attachment => !CanSave(attachment))) return null;
        var read = new List<ForwardedPhoto>(attachments.Count);
        foreach (var attachment in attachments)
        {
            byte[] bytes;
            // Read before a conversation is chosen. A forward never goes to Hermes (ForwardContent.IsTarget), so no target takes more.
            try { bytes = await ReadAsync(attachment, AttachmentBatchRules.ServiceFileBytes, cancellationToken); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { return null; }
            if (ForwardContent.MimeType(bytes, attachment.MimeType) is not { } mime) return null;
            read.Add(new(bytes, mime, ForwardContent.FileName(attachment.Name, mime)));
        }
        return read;
    }

    /// <summary>
    /// Stages forwarded photos in this conversation's composer, with the same limits and service check as a paste. False
    /// when nothing was added; the composer then says why.
    /// </summary>
    public async Task<bool> StageForwardedAsync(string chatId, IReadOnlyList<ForwardedPhoto> items)
    {
        if (!CanSend || currentChat != chatId || RefusedWhileRecording() || items.Count == 0) return false;
        if (!photos.ContainsKey(chatId) && photos.Count >= 4) { Status = "Send or remove an existing attachment draft first."; return false; }
        using var hold = Hold(); Advisory(items.Count == 1 ? "Preparing the forwarded photo..." : "Preparing the forwarded photos...");
        try
        {
            var at = await ProfileEpochs.ReadAsync(tokens);
            var additions = new List<Photo>(items.Count);
            foreach (var item in items)
            {
                var bytes = item.Bytes;
                var file = new AttachmentFile(item.Name, item.MimeType, bytes.Length,
                    ct => { ct.ThrowIfCancellationRequested(); return Task.FromResult<Stream>(new MemoryStream(bytes, false)); });
                var permission = await backend.GetFilePermissionAsync(chatId, file);
                if (!permission.Allowed) { Status = permission.Reason; return false; }
                using var encoded = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(encoded.GetOutputStreamAt(0))) { writer.WriteBytes(bytes); await writer.StoreAsync(); }
                var dimensions = await ReadPhotoDimensionsAsync(encoded);
                // Decoded in the photo's own shape, as a pasted photo's tile is (PastePhotoAsync).
                var decode = StagedPhotoOrder.PreviewDecode(dimensions.Width, dimensions.Height);
                var preview = new BitmapImage { DecodePixelWidth = decode.Width, DecodePixelHeight = decode.Height };
                encoded.Seek(0); await preview.SetSourceAsync(encoded);
                additions.Add(new(Guid.NewGuid().ToString("N"), bytes, preview, at.Profile, true, item.MimeType == "image/gif", file, item.MimeType,
                    dimensions.Width, dimensions.Height));
            }
            if (currentChat != chatId || !await at.StillAsync())
            { Status = "Conversation or connection changed. Forward the photos again."; return false; }
            if (!TryAdd(chatId, additions)) return false;
            Advisory(items.Count == 1 ? "Photo ready. Add text if you like, then press Enter to send." : "Photos ready. Add text if you like, then press Enter to send.");
            return true;
        }
        catch (Exception) { Status = "Could not prepare the forwarded photos. Forward them again."; return false; }
    }
}
