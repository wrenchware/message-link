using System.ComponentModel;
using Microsoft.UI.Xaml.Controls;

namespace MessageLink.App;

public sealed partial class ConversationView
{
    private object? composerNoticeOwner;
    private void InitializeNotices()
    {
        Composer.PropertyChanged += NoticeChanged;
        Transfers.PropertyChanged += NoticeChanged;
        Actions.PropertyChanged += NoticeChanged;
        History.PropertyChanged += NoticeChanged;
        var watch = ComposerNotice.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (_, _) => NoteNotice());
        OnClose(() =>
        {
            Composer.PropertyChanged -= NoticeChanged; Transfers.PropertyChanged -= NoticeChanged;
            Actions.PropertyChanged -= NoticeChanged; History.PropertyChanged -= NoticeChanged;
            ComposerNotice.UnregisterPropertyChangedCallback(InfoBar.IsOpenProperty, watch);
        });
    }

    // When a notice in the conversation appears, whose it is, and how long it stays: one that is gone within seconds is
    // a blink, which is otherwise invisible in the logs. Which source only; the wording is not written.
    private (object Owner, long At)? noticeShown;
    private void NoteNotice()
    {
        var owner = ComposerNotice.IsOpen ? composerNoticeOwner : null;
        if (ReferenceEquals(owner, noticeShown?.Owner)) return;
        if (noticeShown is { } shown)
            MessageLink.App.Services.AppLog.Write($"conversation notice closed source={NoticeSource(shown.Owner)} shown_ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(shown.At).TotalMilliseconds}");
        noticeShown = owner is null ? null : (owner, System.Diagnostics.Stopwatch.GetTimestamp());
        if (owner is not null)
            MessageLink.App.Services.AppLog.Write($"conversation notice shown source={NoticeSource(owner)} google={IsGoogleSend} after_launch_ms={(long)MessageLink.Presentation.Services.ProgressIndicator.SinceLaunch.TotalMilliseconds}");
    }
    private string NoticeSource(object owner) =>
        ReferenceEquals(owner, History) ? "history" : ReferenceEquals(owner, Composer) ? "composer" : ReferenceEquals(owner, Transfers) ? "transfers" : ReferenceEquals(owner, Actions) ? "actions" :
        ReferenceEquals(owner, RouteNoticeOwner) ? "route" : ReferenceEquals(owner, recordingNotice) ? "recording" : "other";

    private void NoticeChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (closed) return;
        if (sender == Transfers && args.PropertyName == nameof(Transfers.IsBusy) && Transfers.IsBusy)
        { ComposerNotice.IsOpen = false; return; }
        if (args.PropertyName is not ("Status" or "DraftStorageStatus" or "LengthHint")) return;
        // Message actions are shared by every window; their feedback belongs where the action was taken.
        if (sender == Actions && !windowActive) return;
        var text = sender == Composer ? args.PropertyName switch
        {
            "DraftStorageStatus" => Composer.DraftStorageStatus,
            "LengthHint" => Composer.LengthHint,
            _ => Composer.Status
        } : sender == Transfers ? Transfers.Status : sender == Actions ? Actions.Status :
            sender == History ? History.Status : "";
        // A change that worked clears the bar rather than replacing its message: the report is the conversation
        // changing, and leaving the old notice up would outlive the thing it described.
        if (string.IsNullOrWhiteSpace(text))
        {
            if (ReferenceEquals(composerNoticeOwner, sender)) { ComposerNotice.IsOpen = false; composerNoticeOwner = null; }
            return;
        }
        if (sender == Composer && args.PropertyName == "DraftStorageStatus" && Composer.DraftsSaved)
        {
            if (ComposerNotice.Message == "Text drafts saved." || ComposerNotice.Message.StartsWith("Could not save text drafts.")) ComposerNotice.IsOpen = false;
            return;
        }
        // Only what the person has to do something about occupies the conversation. Whether a message is that, or is
        // progress and success, is decided where it is written — see INoticeSource, rather than by a list of English
        // prefixes here that every new message would have to be remembered and added to.
        var routine = args.PropertyName != "Status" || (sender is MessageLink.Presentation.ViewModels.INoticeSource source && source.StatusIsAdvisory);
        if (routine)
        {
            // A routine message replaces nothing, and retires a notice this same source put up.
            if (ReferenceEquals(composerNoticeOwner, sender)) { ComposerNotice.IsOpen = false; composerNoticeOwner = null; }
            return;
        }
        ComposerNotice.Message = text;
        // Only a recording's notice carries a button (the microphone's settings); anyone else's replaces it without one.
        ComposerNotice.ActionButton = null;
        composerNoticeOwner = sender;
        ComposerNotice.Severity = InfoBarSeverity.Informational;
        ComposerNotice.IsOpen = true;
        NoteNotice(); // An open bar changing hands raises nothing.
    }
}
