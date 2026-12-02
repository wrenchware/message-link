using MessageLink.Core.Messaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App.Services;

public sealed partial class AttachmentTransfers
{
    public async Task CopyImageAsync(MessageAttachment attachment)
    {
        if (IsBusy || !CanSave(attachment)) return;
        using var hold = Hold(); Advisory("Copying photo…");
        try
        {
            // Copy the original, never the thumbnail bitmap or its downsampled decode.
            using var source = new InMemoryRandomAccessStream();
            using (var output = source.AsStreamForWrite())
            {
                await backend.CopyToAsync(attachment, output);
                await output.FlushAsync();
                using var retained = source.CloneStream();
                retained.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(retained);
                if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 || (ulong)decoder.PixelWidth * decoder.PixelHeight > 80_000_000)
                    throw new InvalidOperationException("Photo dimensions exceed the copy limit.");
                var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
                package.SetBitmap(RandomAccessStreamReference.CreateFromStream(retained));
                if (!Clipboard.SetContentWithOptions(package, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }))
                    throw new IOException("Clipboard could not accept the photo.");
                Clipboard.Flush();
            }
            Advisory("Photo copied.");
        }
        catch (Exception) { Status = "Could not copy the original photo. It may be unavailable, or another app may be using the clipboard."; }
    }
}
