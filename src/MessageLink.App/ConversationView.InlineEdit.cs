using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;

namespace MessageLink.App;

// Editing a sent message in the composer: Up in an empty composer, or Edit message on a bubble, puts the message's text
// in the box under an "Editing message" bar, with the bubble picked out above. Enter (or the send button, a tick while
// editing) saves through the message actions' edit call; Esc or the bar's X puts back what the box held. The rules —
// what is set aside, what is sent, what ends an edit — are ComposerViewModel.Editing's. While editing nothing but text
// is offered: no attachments, recording, Send later, route choice or typing notice.
public sealed partial class ConversationView
{
    private void InitializeInlineEdit()
    {
        var was = Composer.IsEditing;
        void EditingChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (closed || e.PropertyName is not (nameof(Composer.IsEditing) or nameof(Composer.IsSavingEdit))) return;
            MessageBubble.SetEditing(this, Composer.EditingMessage);
            ComposeAddButton.IsEnabled = History.HasConversation && !Composer.IsEditing;
            UpdateComposeTransport();
            if (was == Composer.IsEditing) return;
            was = Composer.IsEditing;
            AppLog.Write($"edit inline state editing={(was ? "true" : "false")}");
        }
        Composer.PropertyChanged += EditingChanged;
        OnClose(() =>
        {
            Composer.PropertyChanged -= EditingChanged;
            MessageBubble.SetEditing(this, null);
            Composer.CancelEdit();
        });
    }

    // From the message menu (MessageBubble) and from Up. False when the composer could not take the edit; the reason, when
    // the person can do something about it, is the composer's notice.
    internal bool BeginComposerEdit(ChatMessage message, MessageLink.Presentation.Services.ProfileEpoch? profile, int maxLength, string via)
    {
        if (closed || !History.ContainsChat(message.ChatId)) return false;
        if (composerElsewhere) return BeginEditElsewhere(message, profile, maxLength, via);
        // An edit is text only, and a staged attachment or recording would otherwise sit under it unsendable.
        if (Transfers.HasPhoto || Transfers.HasPhotoDrafts || Transfers.IsBusy || IsHoldingRecording)
        {
            Composer.Status = "Send or remove the attachment before editing a message.";
            AppLog.Write($"edit inline none via={via} reason=attachment");
            return false;
        }
        if (!Composer.BeginEdit(message, profile, maxLength, Actions.SavedEdit(message, profile)))
        { AppLog.Write($"edit inline none via={via} reason=not_ready"); return false; }
        var network = History.SourceChat(message.ChatId).Network == "Instagram" ? "Instagram" : "Messenger";
        AppLog.Write($"edit inline began via={via} network={network} merged={(History.IsMerged ? "true" : "false")} other_route={(message.ChatId != History.SendChatId ? "true" : "false")}");
        CaretToEnd();
        return true;
    }

    private async Task SaveComposerEditAsync()
    {
        if (!Composer.IsEditing) return;
        var outcome = await Composer.SaveEditAsync(Actions);
        AppLog.Write($"edit inline save outcome={outcome switch { null => "none", { } value => value.ToString().ToLowerInvariant() }}");
        if (!closed && !Composer.IsEditing) CaretToEnd();
    }

    private void CancelComposerEdit(string how)
    {
        if (!Composer.IsEditing || Composer.IsSavingEdit) return;
        Composer.CancelEdit();
        AppLog.Write($"edit inline cancelled how={how}");
        CaretToEnd();
    }

    private void EditingCancel_Click(object sender, RoutedEventArgs e) => CancelComposerEdit("button");

    private void CaretToEnd()
    {
        if (closed) return;
        ComposeBox.Focus(FocusState.Programmatic);
        ComposeBox.SelectionStart = (ComposeBox.Text ?? "").Length;
        ComposeBox.SelectionLength = 0;
    }

    // The composer's own words while editing, over what UpdateComposeTransport sets for a new message: the send button
    // becomes a tick that saves, and the placeholder says what an emptied box is for.
    private void ApplyEditingComposer()
    {
        var editing = Composer.IsEditing;
        // An edit changes a sent message, which has already left from its SIM.
        UpdateSimChip();
        if (ComposerSend.Content is FontIcon glyph) glyph.Glyph = ((char)(editing ? 0xE73E : 0xE724)).ToString();
        if (!editing) return;
        ComposeBox.PlaceholderText = "Edit message";
        ComposeTransportLabel.Visibility = Visibility.Collapsed;
        ToolTipService.SetToolTip(ComposerSend, "Save edit (Enter)");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ComposerSend, "Save edit");
    }
}
