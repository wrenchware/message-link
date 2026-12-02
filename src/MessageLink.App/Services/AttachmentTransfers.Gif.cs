using MessageLink.Presentation.Services;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App.Services;

public sealed partial class AttachmentTransfers
{
    public async Task<bool> StageGifAsync(CatalogGif gif, IGifCatalog catalog, string target, ProfileEpoch at, CancellationToken token)
    {
        if (IsBusy || currentChat != target || RefusedWhileRecording()) return false;
        if (!photos.ContainsKey(target) && photos.Count >= 4) { Status = "Send or remove an existing attachment draft first."; return false; }
        using var hold = Hold();
        var bytes = await catalog.DownloadAsync(gif.Original, token);
        var permission = await backend.GetFilePermissionAsync(target, StagedAttachment.Picture(bytes, "image/gif"), token);
        if (!permission.Allowed) { Status = permission.Reason; return false; }
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0))) { writer.WriteBytes(bytes); await writer.StoreAsync(); }
        var preview = new BitmapImage { DecodePixelWidth = 240 };
        var dimensions = await ReadPhotoDimensionsAsync(stream);
        stream.Seek(0); await preview.SetSourceAsync(stream);
        token.ThrowIfCancellationRequested();
        if (currentChat != target || !await at.StillAsync(token))
        { Status = "Conversation or connection changed. Choose the GIF again."; return false; }
        if (!TryAdd(target, [new(Guid.NewGuid().ToString("N"), bytes, preview, at.Profile, true, true, Width: dimensions.Width, Height: dimensions.Height)])) return false;
        Status = "";
        return true;
    }
}
