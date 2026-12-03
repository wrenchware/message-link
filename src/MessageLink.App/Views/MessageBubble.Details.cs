using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

public sealed partial class MessageBubble
{
    private async Task ShowMessageDetailsAsync(ChatMessage message, ChatSummary sourceChat)
    {
        if (!IsLoaded || XamlRoot is null) return;
        var actions = App.Ports.MessageActions;
        if (actions.BeginDialog() is not { } dialogLease) return;
        try
        {
            var details = MessageDetails.Create(message, sourceChat, App.Ports.Merges.AccountName(sourceChat.AccountId));
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "Message details", CloseButtonText = "Close",
                DefaultButton = ContentDialogButton.Close, Content = MessageDetailsView.Create(details, XamlRoot.Size.Height - 220) };
            await dialog.ShowAsync();
        }
        finally { dialogLease.Dispose(); }
    }
}
