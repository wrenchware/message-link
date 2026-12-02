using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App.Views;

// A reader's face drops down from the message it was on to the one they have now read, as Messenger shows it.
//
// The face in the new row is a different element from the one in the old row, so the movement is reconstructed: each
// face's position is remembered in the coordinates of the list's own content — which scrolling does not change — along
// with the message it sat on. When a face appears on a different message from last time, it starts at the old
// position and slides to the new one. A face that reappears on the same message (a row recycled while scrolling, or
// older history loading above) only updates its record.
public sealed partial class MessageBubble
{
    private static readonly Dictionary<string, (string MessageId, double Y)> facePositions = [];
    private const double FaceTravelLimit = 900;

    private void ReadFace_Loaded(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement face || face.DataContext is not ReadFace reader ||
            DataContext is not MessageItemViewModel { Message: var message }) return;
        // Position is only final once this layout pass is done.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!face.IsLoaded || FindListContent(this) is not { } content) return;
            double y;
            try { y = face.TransformToVisual(content).TransformPoint(default).Y; }
            catch (ArgumentException) { return; }
            var key = message.ChatId + "\n" + reader.ParticipantId;
            if (facePositions.TryGetValue(key, out var previous) && previous.MessageId != message.Id)
            {
                var offset = previous.Y - y;
                // Only a drop to a newer message, and only from somewhere nearby; a record from far away (history
                // reloaded, or a jump between distant pages) would streak across the conversation.
                if (offset < -1 && offset > -FaceTravelLimit) Motion.SlideFrom(face, (float)offset, 420, smooth: true);
            }
            if (facePositions.Count > 2000) facePositions.Clear();
            facePositions[key] = (message.Id, y);
        });
    }

    private static UIElement? FindListContent(DependencyObject start)
    {
        for (var node = VisualTreeHelper.GetParent(start); node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is ListViewBase list) return list.ItemsPanelRoot;
        return null;
    }
}
