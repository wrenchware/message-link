using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services;

// What became of a finished recording handed to the composer. Kept: the composer could not take it just then (another
// attachment being prepared or waiting), so the caller keeps it in memory to be added again; Lost: the conversation or
// connection changed, and it must not go to someone else.
public enum RecordingStaged { Staged, Kept, Lost }

// A voice message recorded in the composer waits here like any other attachment: in memory, with its conversation, until
// Send hands it to the same send path a chosen file takes, or Delete beside its player removes it. Only its review differs: the
// composer plays it in the recording player instead of drawing a tile for it.
public sealed partial class AttachmentTransfers
{
    private bool IsRecordingDraft => visiblePhotos is [{ Seconds: not null }];
    public bool HasRecordingDraft => CurrentPhotos.Any(photo => photo.Seconds is not null);

    // Set by the conversation while it records: every other way of staging (a drop, a paste, Send to, the file and GIF
    // pickers) is refused with this, so Stop finds the composer as recording left it. A drop already being read when the
    // recording started can still land; Stop then keeps the recording rather than losing it (StageRecordingAsync).
    public string? StagingHeld { get; set; }
    private bool RefusedWhileRecording()
    {
        if (StagingHeld is not { Length: > 0 } reason) return false;
        Status = reason;
        return true;
    }

    // The waiting recording as the recording player takes it: the same bytes the send will read, under the id the send
    // will use, so reviewing it reads nothing from disk and asks no service anything.
    public MessageAttachment? StagedRecording => visiblePhotos is [{ Seconds: not null } recording]
        ? new(VoiceNoteRules.FileName, "audio", VoiceNoteRules.MimeType, recording.Bytes.LongLength, false, false, false, recording.Id,
            DraftMediaStore.Put(recording.Id, recording.Bytes, VoiceNoteRules.MimeType), DurationSeconds: recording.Seconds)
        : null;

    /// <summary>
    /// Puts a finished recording in the composer, whatever the service says of it just now. A recording is not something
    /// to throw away because the phone dropped off for a moment: Send asks again and keeps it if the answer is still no, as
    /// it keeps a photo. Nor because the composer was busy or held another attachment: then it is Kept, with what to do in
    /// <paramref name="problem"/>, and the caller holds it to add again. Only a conversation or account that changed while
    /// it was being made loses it, since it would otherwise go to someone else.
    /// </summary>
    public async Task<(RecordingStaged Outcome, string? Problem)> StageRecordingAsync(string chatId, ProfileEpoch? atStart, VoiceNote note)
    {
        if (Refusal(chatId) is { } refused) return refused;
        using var hold = Hold();
        try
        {
            var still = atStart is not null && await atStart.StillAsync();
            if (currentChat != chatId) return (RecordingStaged.Lost, VoiceNoteRules.LeftConversation);
            if (!still) return (RecordingStaged.Lost, VoiceNoteRules.ConnectionChanged);
            var file = VoiceNoteRules.File(note.Bytes, note.Duration);
            SendPermission permission;
            try { permission = await backend.GetFilePermissionAsync(chatId, file); }
            catch (Exception) { permission = new(false, $""); }
            // And after it: an account that changed while the service was asked takes the recording with it, as one that changed while it was made does.
            still = await atStart!.StillAsync();
            if (currentChat != chatId) return (RecordingStaged.Lost, VoiceNoteRules.LeftConversation);
            if (!still) return (RecordingStaged.Lost, VoiceNoteRules.ConnectionChanged);
            // Asked again after the wait: a drop that was being read may have landed meanwhile.
            if (Refusal(chatId, ignoreBusy: true) is { } late) return late;
            var staged = new Photo(Guid.NewGuid().ToString("N"), note.Bytes, new BitmapImage(), atStart.Profile, true, File: file,
                MimeType: VoiceNoteRules.MimeType, Seconds: note.Duration.TotalSeconds);
            if (!TryAdd(chatId, [staged])) return (RecordingStaged.Kept, VoiceNoteRules.KeptFailed);
            if (!permission.Allowed && !string.IsNullOrWhiteSpace(permission.Reason)) Status = permission.Reason;
            else Status = "";
            return (RecordingStaged.Staged, null);
        }
        catch (Exception) { return (RecordingStaged.Kept, VoiceNoteRules.KeptFailed); }
    }

    private (RecordingStaged, string?)? Refusal(string chatId, bool ignoreBusy = false) =>
        VoiceNoteRules.StageRefusal(currentChat != chatId, !ignoreBusy && IsBusy,
            photos.TryGetValue(chatId, out var waiting) && waiting.Count > 0, !photos.ContainsKey(chatId) && photos.Count >= 4) is { } refused
            ? (refused.Keep ? RecordingStaged.Kept : RecordingStaged.Lost, refused.Text) : null;
}
