using Microsoft.UI.Xaml;
using MessageLink.Presentation.Services;
using Windows.Storage;

namespace MessageLink.App;

// Files shared into Message Link from Explorer's Send to menu (MainWindow.Share) are staged here exactly as a drop is:
// the same transfer, limits and composer notice. Nothing is sent.
public sealed partial class ConversationView
{
    // True when the composer holds more staged attachments than before. The transfer says why when it adds nothing.
    internal async Task<bool> StageSharedFilesAsync(IReadOnlyList<string> paths)
    {
        if (closed || History.SendChatId is not { } chatId || paths.Count == 0) return false;
        // Not into a recording: Stop has to find the composer as recording left it. Said, and the files left where they are.
        if (recording is not null) { ShowRecordingNotice(VoiceNoteRules.Recording, false); return false; }
        // Not into an edit either, which is text only: the same refusal as a drop.
        if (Composer.IsEditing) { Composer.Status = "Finish or cancel the edit to attach a file."; return false; }
        var before = Transfers.PhotoPreviews.Count;
        var items = new List<IStorageItem>();
        try
        {
            foreach (var path in paths) items.Add(await StorageFile.GetFileFromPathAsync(path));
        }
        catch (Exception)
        {
            Composer.Status = "Could not read a shared file. Check it is still there, then share it again.";
            return false;
        }
        if (closed || History.SendChatId != chatId) return false;
        await Transfers.StageDroppedAsync(chatId, () => Task.FromResult<IReadOnlyList<IStorageItem>>(items));
        if (!closed) ComposeBox.Focus(FocusState.Programmatic);
        return Transfers.PhotoPreviews.Count > before;
    }

    // Forward with photos (MainWindow.ForwardAsync): pictures already read from a message, staged here as pasted photos
    // are, with the same refusals as a shared file. True when they were added. Nothing is sent.
    internal async Task<bool> StageForwardedPhotosAsync(IReadOnlyList<ForwardedPhoto> pictures)
    {
        if (closed || History.SendChatId is not { } chatId || pictures.Count == 0) return false;
        if (recording is not null) { ShowRecordingNotice(VoiceNoteRules.Recording, false); return false; }
        if (Composer.IsEditing) { Composer.Status = "Finish or cancel the edit to attach a file."; return false; }
        var staged = await Transfers.StageForwardedAsync(chatId, pictures);
        if (staged && !closed) ComposeBox.Focus(FocusState.Programmatic);
        return staged;
    }

    // This view's composer as ShareHandOff sees it. Ready is Forward's rule (on the chosen conversation's send route);
    // isShown says whether the chosen conversation is still on screen in this view, which only its host knows.
    internal sealed class ShareComposer(ConversationView view, Func<string, bool> isShown) : IShareComposer
    {
        public bool IsReadyFor(string target) => MainWindow.ForwardReady(view, target);
        public bool IsShown(string target) => isShown(target);
        public bool CanAttach => view.Transfers.CanSend;
        public bool HasReply => view.Composer.HasReply;
        public string Status { set => view.Composer.Status = value; }
        public ComposerInsertion.Staged AppendText(string text) => view.AppendText(text);
        public Task<bool> StageFilesAsync(IReadOnlyList<string> paths) => view.StageSharedFilesAsync(paths);
    }
}
