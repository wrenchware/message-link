using Microsoft.UI.Xaml;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;

namespace MessageLink.App;

// The main window's view of a conversation that also has a window of its own. The history shows here as it does anywhere
// else, and is read and scrolled here; the composer here holds nothing for it, since its draft, staged photos, reply, edit
// and typing notice belong to that window's composer (ConversationWindows). One button takes the composer's place, at the
// composer's size, and switches to that window. Reply and Edit message on a bubble here are taken by that window's
// composer, and switch to it.
public sealed partial class ConversationView
{
    // Set by the main window: whether a conversation's words are written in a window of its own (or are on their way
    // there), and that window's view. Left unset in a conversation window, which always writes its own conversation.
    internal Func<string, bool>? WrittenElsewhere { get; set; }
    internal Func<string, ConversationView?>? ElsewhereView { get; set; }
    // Switch to the window that writes this conversation: the button in the composer's place, or a reply or edit taken there.
    internal event EventHandler<string>? SwitchRequested;

    private bool composerElsewhere;

    private bool IsWrittenElsewhere(string? id) => id is not null && WrittenElsewhere?.Invoke(id) == true;

    // A recording in progress, or a finished one waiting for Add recording: it belongs to this composer and does not move
    // with the conversation, so the main window does not pop the conversation out under it (it would go on, hidden).
    internal bool HoldsRecording => IsHoldingRecording;

    // The header's padding, and the gutter on the view's right and bottom, outside the main window's surface: a
    // conversation window lays the gutter outside itself and ends its title bar the header's bottom padding below the
    // number (ConversationWindow). They change with the compact layout.
    internal readonly record struct ViewEdges(Thickness Header, double Gutter);
    internal ViewEdges OuterEdges { get; private set; } = Wide;
    private static readonly ViewEdges Wide = new(new Thickness(20, 16, 23, 12), 12), Compact = new(new Thickness(12, 12, 15, 8), 4);
    internal event EventHandler? OuterEdgesChanged;

    internal void FocusComposer() { if (!closed) ComposeBox.Focus(FocusState.Programmatic); }

    // The composer and the staged attachments follow the conversation's send route, unless its words are written elsewhere.
    private async Task SelectSendChatAsync(string? id)
    {
        var target = IsWrittenElsewhere(id) ? null : id;
        sendSelection = Task.WhenAll(Transfers.SelectAsync(target), Composer.SelectAsync(target));
        await sendSelection;
        UpdateCallHistoryUi();
        phoneLink.Refresh();
    }

    // The main window: the conversation shown here has just moved its writing to a window of its own, or that window closed
    // and the writing comes back here, its draft as that window saved it.
    internal async void ComposerHolderChanged()
    {
        if (closed) return;
        UpdateComposerElsewhere();
        var id = History.SendChatId;
        if (!IsWrittenElsewhere(id) && id is not null && Composer.ChatId == id) return;
        try { await SelectSendChatAsync(id); }
        catch (Exception failure) { AppLog.Write($"conversation composer move failed type={failure.GetType().Name}"); }
    }

    private void UpdateComposerElsewhere()
    {
        var elsewhere = IsWrittenElsewhere(History.ActiveChatId);
        if (elsewhere == composerElsewhere) return;
        composerElsewhere = elsewhere;
        // Focus in the composer would go nowhere once it is collapsed; the button takes it, as the next stop after the history.
        var hadFocus = elsewhere && ComposeBox.FocusState != FocusState.Unfocused;
        if (elsewhere && ComposeElsewhereButton is null) _ = FindName(nameof(ComposeElsewhereButton));
        ComposeSurface.Visibility = elsewhere ? Visibility.Collapsed : Visibility.Visible;
        if (ComposeElsewhereButton is not null) ComposeElsewhereButton.Visibility = elsewhere ? Visibility.Visible : Visibility.Collapsed;
        if (hadFocus && ComposeElsewhereButton is not null) ComposeElsewhereButton.Focus(FocusState.Programmatic);
        AppLog.Write($"conversation composer elsewhere={(elsewhere ? "true" : "false")}");
    }

    private void ComposeElsewhere_Click(object sender, RoutedEventArgs args)
    {
        if (!closed && composerElsewhere && History.ActiveChatId is { } id) SwitchRequested?.Invoke(this, id);
    }

    // Reply on a bubble here: the reply went to the composer of the window that writes this conversation (MessageActions
    // tries each composer), so that window comes forward with it.
    internal void ReplyChosen()
    {
        if (closed || !composerElsewhere || History.ActiveChatId is not { } id) return;
        if (ElsewhereView?.Invoke(id) is { Composer.HasReply: true }) SwitchRequested?.Invoke(this, id);
    }

    // Edit message on a bubble here: edited in that window's composer, which comes forward, with its notice when it
    // could not take the edit.
    private bool BeginEditElsewhere(ChatMessage message, MessageLink.Presentation.Services.ProfileEpoch? profile, int maxLength, string via)
    {
        if (History.ActiveChatId is not { } id || ElsewhereView?.Invoke(id) is not { } other) return false;
        var began = other.BeginComposerEdit(message, profile, maxLength, via);
        SwitchRequested?.Invoke(this, id);
        return began;
    }
}
