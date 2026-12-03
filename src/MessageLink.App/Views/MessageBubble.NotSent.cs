using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App.Views;

// A send its service refused, reported only on its own row: "Not sent" in the error color with the red alert,
// the service's reason as its tooltip, and Retry, Edit (words only) and Remove beside it. Retry sends the same message again from
// the row; nothing goes back through the composer, and nothing is ever resent without the click.
public sealed partial class MessageBubble
{
    private void ShowNotSent(MessageItemViewModel row)
    {
        var notSent = row.IsNotSent;
        if (NotSentActions is null) return;
        NotSentActions.Visibility = notSent ? Visibility.Visible : Visibility.Collapsed;
        if (!notSent) return;
        // What the row knows of its send (PendingRows). A send refused before it reached the service (its saved draft could not be
        // updated) has nothing to send again.
        var local = row.Message.Delivery.Local;
        NotSentRetry.Visibility = local?.CanRetry == true ? Visibility.Visible : Visibility.Collapsed;
        NotSentEdit.Visibility = row.IsNotSentText ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(NotSentWords, local?.Explanation);
    }

    private async void NotSentRetry_Click(object sender, RoutedEventArgs args)
    {
        if (DataContext is not MessageItemViewModel { IsNotSent: true } row) return;
        AppLog.Write("send retry");
        // The outbox settles every outcome itself, a failure included; this only keeps an async void from ending the process.
        try { if (OwningView() is { } view) await view.History.RetryNotSentAsync(row.Message.Id); }
        catch (Exception failure) { AppLog.Write($"send retry failed error={failure.GetType().Name}"); }
    }

    private void NotSentEdit_Click(object sender, RoutedEventArgs args)
    {
        if (DataContext is MessageItemViewModel { IsNotSentText: true } row) OwningView()?.EditNotSent(row.Message.Id);
    }

    private void NotSentRemove_Click(object sender, RoutedEventArgs args)
    {
        if (DataContext is MessageItemViewModel { IsNotSent: true } row) OwningView()?.History.DiscardNotSent(row.Message.Id);
    }
}
