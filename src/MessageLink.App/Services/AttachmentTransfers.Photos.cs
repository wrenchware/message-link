using Microsoft.Windows.Storage.Pickers;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services;

public sealed partial class AttachmentTransfers
{
    public async Task SavePhotosAsync(IReadOnlyList<MessageAttachment> photos)
    {
        if (IsBusy || owner is null || photos.Count == 0) return;
        using var hold = Hold(); Advisory("");
        try
        {
            var chosen = await new FolderPicker(owner.AppWindow.Id).PickSingleFolderAsync();
            if (chosen is null) return;
            Advisory($"Saving {photos.Count} photos…");
            var result = await PhotoSetSaver.SaveAsync(photos, chosen.Path, backend.CopyToAsync);
            if (result.Failed > 0) Status = $"Saved {result.Saved} of {photos.Count} photos. {result.Failed} could not be saved. Check the connection and destination, then try again.";
            else Advisory($"Saved {result.Saved} photos.");
        }
        catch (Exception) { Status = "Could not save the photo set. Check the destination and try again."; }
    }
}
