using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App.Views;

public sealed partial class MessageBubble
{
    private ConversationView? ParentView()
    {
        for (var parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(this); parent is not null; parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(parent))
            if (parent is ConversationView view) return view;
        return null;
    }
    // Edit message: the text goes into the composer of the conversation this bubble is in (ConversationView.InlineEdit).
    private void EditMessage(ChatMessage message, MessageLink.Presentation.Services.ProfileEpoch? profile, int maxLength) => ParentView()?.BeginComposerEdit(message, profile, maxLength, "menu");
    // Reply: in a conversation written in its own window as well, the reply is taken there and that window comes forward
    // (ConversationView.WrittenElsewhere).
    private async Task ReplyAsync(MessageActionsViewModel actions, ChatMessage message, MessageLink.Presentation.Services.ProfileEpoch? profile)
    {
        await actions.ReplyAsync(message, profile);
        if (IsLoaded) ParentView()?.ReplyChosen();
    }
    private async Task DeleteMessageAsync(ChatMessage message, MessageLink.Presentation.Services.ProfileEpoch? profile, bool everyone)
    {
        var actions = App.Ports.MessageActions;
        if (actions.BeginDialog() is not { } dialogLease) return;
        ContentDialogResult answer;
        try
        {
            var scope = everyone ? "Delete for everyone" : "Delete for me";
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new TextBlock { Text = everyone ? "Request removal of this message for everyone in the conversation?" : "Remove this message only for your account? Other participants keep their copy.", TextWrapping = TextWrapping.Wrap });
            content.Children.Add(new TextBlock { Text = MessageRow.PreviewText(message), TextWrapping = TextWrapping.Wrap });
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = scope, Content = content,
                PrimaryButtonText = scope, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
            answer = await dialog.ShowAsync();
        }
        finally { dialogLease.Dispose(); }
        // The dialog closes at once and the conversation shows the delete (ConversationViewModel.ShowPendingChange); a refusal brings the message back and
        // the conversation's notice says why.
        if (answer == ContentDialogResult.Primary) _ = actions.DeleteAsync(message, everyone, profile);
    }
}
