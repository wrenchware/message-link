using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App.Views;

// A command Hermes holds for approval (protocol 32): the card in place of the bubble, and its two answers. Approve runs the command once; Deny refuses it.
// The answer goes to the server, which answers Hermes and redraws the card on every device from the request's new state; a refusal is said on the card.
public sealed partial class MessageBubble
{
    private string? answeringId;

    // Called from UpdateAppearance. The card is loaded only for a request, and a recycled row that held one hides it.
    private void UpdateApprovalCard()
    {
        if (DataContext is not MessageItemViewModel { IsApprovalRequest: true } row)
        {
            if (ApprovalCard is not null) ApprovalCard.Visibility = Visibility.Collapsed;
            return;
        }
        if (ApprovalCard is null) FindName(nameof(ApprovalCard));
        ApprovalCard!.Visibility = Visibility.Visible;
        if (row.Message.Id != answeringId)
        {
            ApprovalError.Visibility = Visibility.Collapsed;
            ApproveButton.IsEnabled = DenyButton.IsEnabled = true;
        }
        // The safer answer leads: Approve unless Hermes's own safety check advised against the command (or it was cut short, when Deny is all there is).
        var accent = ThemeResources.Style("AccentButtonStyle");
        if (row.ApprovalAdvised || row.ApprovalCut) { ApproveButton.ClearValue(StyleProperty); DenyButton.Style = accent; }
        else { ApproveButton.Style = accent; DenyButton.ClearValue(StyleProperty); }
    }

    private void ApproveCommand_Click(object sender, RoutedEventArgs args) => _ = AnswerApprovalAsync(approve: true);
    private void DenyCommand_Click(object sender, RoutedEventArgs args) => _ = AnswerApprovalAsync(approve: false);

    private async Task AnswerApprovalAsync(bool approve)
    {
        if (DataContext is not MessageItemViewModel { IsApprovalRequest: true } row || answeringId is not null) return;
        var message = row.Message;
        answeringId = message.Id;
        ApproveButton.IsEnabled = DenyButton.IsEnabled = false;
        ApprovalError.Visibility = Visibility.Collapsed;
        string? failure = null;
        string state;
        try
        {
            state = await App.Ports.Hermes.AnswerApprovalAsync(message.ChatId, message.Id, approve);
            MessageLink.App.Services.AppLog.Write($"hermes approval answer from=window choice={(approve ? "once" : "deny")} state={state}");
        }
        catch (Exception exception)
        {
            MessageLink.App.Services.AppLog.Write($"hermes approval answer from=window choice={(approve ? "once" : "deny")} outcome=failed error={exception.GetType().Name}");
            // The server's sentence when it gave one (Hermes unreachable, the profile not set up); otherwise the outcome is unknown, which the card says
            // once the server reports it.
            failure = exception switch
            {
                MessageLink.Protocol.ProtocolException { Error.Message.Text: { Length: > 0 } said } => said,
                ArgumentException { Message: { Length: > 0 } refused } => refused,
                _ => "Couldn't send your answer. Try again.",
            };
            state = "";
        }
        finally { answeringId = null; }
        // The row may now show another message: the card belongs to whatever it shows, and the server's change redraws this one.
        if (!ReferenceEquals(DataContext, row) || ApprovalCard is null) return;
        ApproveButton.IsEnabled = DenyButton.IsEnabled = true;
        if (failure is not null)
        {
            ApprovalError.Text = failure;
            ApprovalError.Visibility = Visibility.Visible;
        }
        else if (state is not (MessageLink.Core.Messaging.AgentApprovalStates.Approved or MessageLink.Core.Messaging.AgentApprovalStates.Denied))
        {
            ApprovalError.Text = AgentApprovals.Outcome(state);
            ApprovalError.Visibility = Visibility.Visible;
        }
    }
}
