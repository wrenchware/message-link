using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App.Services;

// The picture a notification shows for "Show the sender's photo", from what this PC already keeps and in the order the list
// draws it: a photo chosen here, then the provider's picture kept on disk. In a group, the face of the person who wrote,
// falling back to the group's own picture. Kept pictures only (ProviderAvatarReader.ReadKeptAsync with check off): nothing
// here asks a service for a picture, or whether a kept one is still current. Shrunk to a small PNG, which Windows draws
// round. The stores are resolved when first used, so this adds nothing to what the notification observer is built from.
internal sealed class NotificationPhotoSource(Func<LocalAvatarStore> avatars, Func<ProviderAvatarReader> provider) : INotificationPhotoSource
{
    private const uint Size = 96;

    public async Task<byte[]?> ReadAsync(ChatSummary chat, string? senderId, CancellationToken token)
    {
        byte[]? bytes = null;
        if (senderId is not null && chat.Participants.FirstOrDefault(person => person.Id == senderId && person.IsSelf != true) is { } sender)
        {
            bytes = await avatars().ReadAsync(AvatarOverrideIdentity.ForParticipant(chat, sender.Id));
            if (bytes is null && sender.AvatarUrl is { Length: > 0 } face)
                bytes = await provider().ReadKeptAsync(null, face, token, "member:" + sender.Id, check: false);
        }
        bytes ??= await avatars().ReadAsync(AvatarOverrideIdentity.ForChat(chat), chat.Id);
        bytes ??= await provider().ReadKeptAsync(chat.Id, chat.AvatarUrl, token, check: false);
        // One person with no picture of the conversation's own: that person's face, as the row draws it.
        if (bytes is null && chat.Type != "group" && chat.MemberChatIds.Count == 0 &&
            chat.Participants.Where(person => person.IsSelf != true).ToArray() is [{ AvatarUrl: { Length: > 0 } url } other])
            bytes = await provider().ReadKeptAsync(null, url, token, "member:" + other.Id, check: false);
        // Hermes has no picture of its own: its app icon, as the list draws it (ChatAvatar.HermesPicture).
        if (bytes is null && MessageLink.Core.Services.HermesIds.Owns(chat.Id) &&
            Path.Combine(AppContext.BaseDirectory, "Assets", "AvatarHermes.png") is var hermes && File.Exists(hermes))
            bytes = await File.ReadAllBytesAsync(hermes, token);
        token.ThrowIfCancellationRequested();
        return bytes is { Length: > 0 } ? await ShrinkAsync(bytes) : null;
    }

    private static async Task<byte[]?> ShrinkAsync(byte[] bytes)
    {
        try
        {
            using var source = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(source);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return null;
            // The middle square, which is what a round crop shows.
            var crop = PictureSizing.MiddleSquare(decoder.PixelWidth, decoder.PixelHeight, decoder.OrientedPixelWidth != decoder.PixelWidth,
                Math.Min(1, (double)Size / Math.Min(decoder.PixelWidth, decoder.PixelHeight)));
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform
                {
                    ScaledWidth = crop.ScaledWidth, ScaledHeight = crop.ScaledHeight,
                    Bounds = new BitmapBounds { X = crop.X, Y = crop.Y, Width = crop.Side, Height = crop.Side },
                },
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
            using var encoded = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, encoded);
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync();
            var png = new byte[checked((int)encoded.Size)];
            using var reader = new DataReader(encoded.GetInputStreamAt(0));
            await reader.LoadAsync((uint)png.Length);
            reader.ReadBytes(png);
            return png;
        }
        catch (Exception) { return null; }
    }
}
