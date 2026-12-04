using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// "Is the app free to leave?" (LeavePolicy): the one snapshot every way of leaving reads, and a person's leaving with its questions.
// The dialog lease (DialogGate) is one dialog at a time across every window; whether one is open is part of the snapshot.
public sealed partial class MainWindow
{
    private DialogGate Dialogs => Actions.Dialogs;
    // Any dialog in any window: the main window's, a conversation's or a message action's.
    private bool dialogOpen => Dialogs.IsHeld;

    // A dialog is open: the Google sign-in keeper waits on it, and a host in another process is told (AppBusy, client.state).
    private void InitializeDialogs()
    {
        var busy = AppBusy.Shared.Set;
        // Held from here: by the time the window closes (a session end, a quit) the services it would be looked up in may be gone.
        var gate = Dialogs;
        gate.Changed += busy;
        Closed += (_, _) => gate.Changed -= busy;
    }

    // On the interface thread.
    internal LeaveFacts ReadLeaveFacts()
    {
        var shown = !closed && AppWindow.IsVisible;
        return new(
            WindowShown: shown || conversationWindows.OpenChatIds.Count > 0,
            HiddenFor: shown ? TimeSpan.Zero : TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - hiddenAt)),
            Busy: startingChat || dialogOpen || Transfers.IsBusy || conversationWindows.IsBusy,
            HandlingNotification: Notifications.IsHandlingAction,
            PhotoOpen: photoWindow is not null,
            SigningIn: Connection.IsBusy,
            Sending: outbox.HasUnsettled,
            Holding: outbox.IsHolding,
            Changing: Actions.IsBusy || App.Ports.MutationsInFlight,
            UnsavedDrafts: (Composer.HasDrafts && !Composer.DraftsSaved) || conversationWindows.HasUnsavedDrafts || Transfers.HasPhotoDrafts ||
                conversationWindows.HasPhotoDrafts || Actions.HasEditDrafts,
            ShuttingDown: closed || App.Current.IsShuttingDown);
    }

    // Layout, drafts, labels and the conversations' thread copies written, so a leaving that goes ahead loses nothing it
    // would have kept.
    private async Task FlushForLeaveAsync()
    {
        await layoutWriter.FlushAsync();
        await Composer.FlushDraftsAsync();
        await conversationWindows.FlushDraftsAsync();
        await FlushLabelsAsync();
        await FlushThreadCopiesAsync();
    }

    // The thread copies' last changes on this PC, a moment at most: one not written is read again from the server's newest,
    // or from the revision it was saved at.
    private static async Task FlushThreadCopiesAsync()
    {
        if (App.Ports.ThreadCopies is not { } copies) return;
        try { await copies.FlushAsync().WaitAsync(TimeSpan.FromSeconds(1)); }
        catch (Exception failure) { AppLog.Write($"thread copies flush outcome={failure.GetType().Name}"); }
    }

    // A person's own leaving (LeaveWay.Quit): the tray's Quit, closing the window, a restart they asked for. True when it may go ahead.
    // Whatever only a moment will finish (a dialog, a transfer) refuses, and refused says how; a change on its way and unsaved drafts
    // are asked about, once each. Held sends go back to their drafts first, so they are among the drafts saved here and no reason
    // to ask. Drafts are judged after they are written, and everything is read again after every await.
    private async Task<bool> ReadyToLeaveAsync(string action, Action<string> refused)
    {
        var answered = new HashSet<string>();
        var flushed = false;
        while (!closed)
        {
            var reason = LeavePolicy.Blocker(ReadLeaveFacts(), LeaveWay.Quit, answered: answered);
            if (!flushed && (reason is null || reason == LeavePolicy.Unsaved))
            {
                flushed = true;
                await ReturnHeldSendsAsync(action == CloseAction ? "close" : "tray");
                await FlushForLeaveAsync();
                continue;
            }
            if (reason is null) return true;
            if (!LeavePolicy.Asks(reason)) { refused(reason); return false; }
            if (!await AskToLeaveAsync(reason, action)) return false;
            answered.Add(reason);
        }
        return false;
    }

    private const string CloseAction = "Close app";

    // Choosing Stay here leaves everything as it was: held words stay in their composer, as Undo would.
    private async Task<bool> AskToLeaveAsync(string reason, string action)
    {
        var (title, content) = reason switch
        {
            LeavePolicy.Changing => ("Finish sending your change?",
                "An edit, delete or reaction is still on its way. If Message Link closes now, it may not go through, so check the conversation before making it again."),
            _ => ("Keep your unsaved messages?",
                "Your drafts are saved. Photos you haven't sent yet and an edit you're making may be lost. A message that was still sending may still arrive, so check the conversation before sending it again."),
        };
        using var lease = Dialogs.TryTake(this);
        if (lease is null || closed) return false;
        if (!AppWindow.IsVisible) BringToFront(); // Quitting from the tray may need this dialog.
        var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = title, Content = content,
            PrimaryButtonText = action, CloseButtonText = "Stay here", DefaultButton = ContentDialogButton.Close };
        var leave = await dialog.ShowAsync() == ContentDialogResult.Primary;
        AppLog.Write($"leave asked reason={reason} outcome={(leave ? "leave" : "stay")}");
        return leave;
    }
}
