using System.Diagnostics;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Files and web links shared into Message Link from outside it: Explorer's Send to → Message Link (a shortcut the installer
// puts in the user's SendTo folder), or files dropped on MessageLink.exe. The Windows Share sheet lists only apps that
// declare a Share Target, and Message Link declares none, so it does not appear there. A share reaches this window from the launch that
// started Message Link or, redirected, from a later one (App.Redirected); a closed Message Link handles it after its first show.
//
// The user picks the conversation (the Forward… picker: this PC's loaded conversations, never a remote search), which
// then opens as the user's own navigation, so its ordinary read rule applies, and the files are staged in its composer as
// a drop stages them. Nothing is sent. The startup conversation is never opened for a share, so the launch itself reads
// nothing the user did not choose. app.log has counts and kinds only, never a name or a path.
public sealed partial class MainWindow
{
    // One share at a time; a newer one arriving meanwhile replaces one still waiting its turn.
    private (ShareRequest Request, string Origin)? queuedShare;
    private bool sharing;
    // Long enough for the list to load after a cold start, or for a dialog the user already had open to be closed.
    private static readonly TimeSpan ShareWait = TimeSpan.FromMinutes(5);

    internal void RunShare(ShareRequest request, string origin)
    {
        if (closed) return;
        CancelStartupConversation();
        if (queuedShare is not null) AppLog.Write("share replaced");
        queuedShare = (request, origin);
        if (!sharing) _ = RunQueuedSharesAsync();
    }

    private async Task RunQueuedSharesAsync()
    {
        sharing = true;
        try
        {
            while (!closed && queuedShare is { } next)
            {
                queuedShare = null;
                try { await ShareAsync(next.Request, next.Origin); }
                catch (Exception error) { AppLog.Write($"share failed error={error.GetType().Name}"); }
            }
        }
        finally { sharing = false; }
    }

    private async Task ShareAsync(ShareRequest request, string origin)
    {
        var clock = Stopwatch.StartNew();
        var check = await Task.Run(() => ShareInspection.Inspect(request));
        AppLog.Write($"share received origin={origin} offered={request.Offered} {check.LogFields}");
        if (!await WaitToShareAsync())
        {
            AppLog.Write($"share dropped reason={(closed ? "closed" : chatsReady ? "busy" : "not_ready")} ms={clock.ElapsedMilliseconds}");
            return;
        }
        // A newer share arrived while this one waited: that one is what the user did last.
        if (queuedShare is not null) { AppLog.Write("share superseded"); return; }
        if (check.Refusal is { } refusal) { await ShowShareRefusalAsync(refusal); return; }

        if (Actions.BeginDialog() is not { } dialogLease) { AppLog.Write("share dropped reason=busy"); return; }
        ChatSummary? chosen;
        try
        {
            chosen = await ChooseForwardTargetAsync(Root.XamlRoot, check.Links > 0 && check.AttachmentPaths.Count == 0 ? "Add to" : "Attach to",
                $"{check.Describe()} will wait in the message box until you press Send.");
        }
        finally { dialogLease.Dispose(); }
        if (chosen is null || closed) { AppLog.Write("share cancelled"); return; }

        var target = Merges.DisplayId(chosen.Id);
        ConversationView view;
        string where;
        if (conversationWindows.ViewFor(target) is { } popout)
        {
            conversationWindows.Show(target);
            (view, where) = (popout, "popout");
        }
        else
        {
            await OpenChatByIdAsync(target, "share");
            if (closed) return;
            BringToFront();
            (view, where) = (Conversation, "main");
        }
        // The main window's or the conversation's own: whichever the chosen conversation is shown in.
        var composer = new ConversationView.ShareComposer(view, shown => ForwardTargetShown(view, shown));
        var outcome = await ShareHandOff.StageAsync(composer, target, check, TimeProvider.System);
        AppLog.Write(outcome == ShareOutcome.Staged
            ? $"share staged {check.LogFields} target={where} ms={clock.ElapsedMilliseconds}"
            : $"share not staged reason={Word(outcome)} {check.LogFields} target={where} ms={clock.ElapsedMilliseconds}");
    }

    private static string Word(ShareOutcome outcome) => outcome switch
    {
        ShareOutcome.NotReady => "not_ready",
        ShareOutcome.Reply => "reply",
        ShareOutcome.NoAttachments => "no_attachments",
        ShareOutcome.FilesRefused => "files_refused",
        ShareOutcome.TooLong => "too_long",
        _ => "staged",
    };

    // The window is on screen with its conversations listed, and nothing else is being asked of the user in it.
    private async Task<bool> WaitToShareAsync()
    {
        var clock = Stopwatch.StartNew();
        while (!closed && (!chatsReady || !AppWindow.IsVisible || HeldForLaunch || preparingFirstShow || startingChat ||
            dialogOpen))
        {
            if (clock.Elapsed > ShareWait) return false;
            await Task.Delay(250);
        }
        return !closed;
    }

    private async Task ShowShareRefusalAsync(string refusal)
    {
        if (Actions.BeginDialog() is not { } dialogLease) return;
        try
        {
            var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = "Can't share that", Content = refusal, CloseButtonText = "OK" };
            await dialog.ShowAsync();
        }
        finally { dialogLease.Dispose(); }
    }
}
