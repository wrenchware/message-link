using System.Diagnostics;
using MessageLink.App.Services;
using MessageLink.Presentation.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.ShareTarget;
using Windows.Storage;

namespace MessageLink.App;

// Windows' Share sheet handing something to Message Link (the package's Share Target, installer\Package.appxmanifest): its
// files, web link, text and picture are read into a SheetContent, which ShareRequest.FromSheet turns into the share that
// MainWindow.Share then runs as it runs one from Send to. The sheet is told the data is retrieved and the share complete as
// soon as it is read, so it closes at once and never waits on the conversation picker.
//
// Program.Main reads a share that started this process, once the data folder is settled. App.Redirected reads one that
// reached the running copy inside its handler: there the operation is a live reference into the process Windows started,
// which Windows App SDK's redirection keeps alive only until the handler returns (Program.Redirect waits ReadLimit and a
// little more). An item with no file-system path, and a picture with no file behind it, are copied under ShareStaging and
// nowhere else. The log line has counts and kinds only.
internal static class ShareSheet
{
    public static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(20);

    // Never throws. The line is for app.log, which the caller writes when it can (Program.Main writes nothing itself).
    public static (ShareRequest Request, string LogLine) Read(ShareOperation operation, string dataRoot)
    {
        var clock = Stopwatch.StartNew();
        var reading = Task.Run(() => ReadAsync(operation, dataRoot));
        SheetContent content;
        string outcome;
        try { (content, outcome) = reading.Wait(ReadLimit) ? (reading.Result, "read") : (SheetContent.Unread, "timeout"); }
        catch (Exception failure) { (content, outcome) = (SheetContent.Unread, "failed error=" + (failure.InnerException ?? failure).GetType().Name); }
        try
        {
            if (!content.Failed) operation.ReportDataRetrieved();
            operation.ReportCompleted();
        }
        catch (Exception) { }
        return (ShareRequest.FromSheet(content),
            $"share sheet {outcome} items={content.Items.Count} unread={content.Items.Count(item => item.Path is null)} link={(content.WebLink is null ? 0 : 1)} " +
            $"text={(content.Text is null ? 0 : 1)} picture={(content.Picture is null ? 0 : 1)} ms={clock.ElapsedMilliseconds}");
    }

    private static async Task<SheetContent> ReadAsync(ShareOperation operation, string dataRoot)
    {
        ShareStaging.Sweep(dataRoot, DateTime.UtcNow);
        var view = operation.Data;
        string? staging = null;
        async Task<StorageFolder> Staging() => await StorageFolder.GetFolderFromPathAsync(staging ??= ShareStaging.Prepare(dataRoot));

        var items = new List<SheetItem>();
        if (view.Contains(StandardDataFormats.StorageItems))
        {
            var shared = await view.GetStorageItemsAsync();
            foreach (var item in shared)
            {
                if (!string.IsNullOrEmpty(item.Path)) { items.Add(new(item.Path)); continue; }
                // More than a share can stage is refused as too many: nothing is copied for it.
                if (shared.Count > AttachmentBatchRules.ItemLimit || item is not StorageFile file) { items.Add(new(null)); continue; }
                try
                {
                    if ((await file.GetBasicPropertiesAsync()).Size > (ulong)AttachmentBatchRules.ServiceFileBytes) { items.Add(new(null, Oversized: true)); continue; }
                    var name = string.IsNullOrWhiteSpace(file.Name) ? "Shared file" + file.FileType : file.Name;
                    items.Add(new((await file.CopyAsync(await Staging(), name, NameCollisionOption.GenerateUniqueName)).Path));
                }
                catch (Exception) { items.Add(new(null)); }
            }
        }
        var link = view.Contains(StandardDataFormats.WebLink) ? (await view.GetWebLinkAsync())?.OriginalString : null;
        var text = view.Contains(StandardDataFormats.Text) ? await view.GetTextAsync() : null;
        string? picture = null;
        // A picture with no file behind it (a Snipping Tool capture), only when no files came with it: the same picture.
        if (items.Count == 0 && view.Contains(StandardDataFormats.Bitmap))
        {
            try
            {
                using var stream = await (await view.GetBitmapAsync()).OpenReadAsync();
                var png = await ClipboardPhotoEncoder.EncodePngAsync(stream);
                picture = Path.Combine((await Staging()).Path, SheetContent.PictureName(DateTime.Now));
                await File.WriteAllBytesAsync(picture, png);
            }
            // The picture is what was shared, so the share is unreadable rather than empty.
            catch (Exception) { items.Add(new(null)); picture = null; }
        }
        return new(items, link, text, picture);
    }
}
