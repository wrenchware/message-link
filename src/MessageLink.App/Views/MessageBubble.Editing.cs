using Microsoft.UI.Xaml.Media;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App.Views;

// The message being edited in a composer stays picked out in the history while the edit lasts: the spotlight's accent
// tint behind its row, held rather than faded. Only the row's background changes, so nothing is measured again.
public sealed partial class MessageBubble
{
    // Which message each conversation view is editing. Views, not composers, own the entries, so a window closing
    // takes its entry with it.
    private static readonly Dictionary<object, (string Chat, string Id)> editing = [];
    private static event Action? EditingChanged;

    internal static void SetEditing(object owner, ChatMessage? message)
    {
        var had = editing.TryGetValue(owner, out var before);
        if (message is null) { if (!had) return; editing.Remove(owner); }
        else
        {
            var key = (message.ChatId, message.Id);
            if (had && before == key) return;
            editing[owner] = key;
        }
        EditingChanged?.Invoke();
    }

    private bool editTinted;
    private bool editingSubscribed;
    private void SubscribeEditing(bool on)
    {
        if (editingSubscribed == on) return;
        editingSubscribed = on;
        if (on) EditingChanged += ShowEditing; else EditingChanged -= ShowEditing;
    }

    private void ShowEditing()
    {
        // Only the edit of this bubble's own view: the same message shown in another window (a pop-out, or a merged view
        // holding that conversation) is not the one being edited there.
        var edited = DataContext is MessageItemViewModel row && editing.Count > 0 && OwningView() is { } view &&
            editing.TryGetValue(view, out var key) && key == (row.Message.ChatId, row.Message.Id);
        // A spotlight running on this row owns the background until it ends; StopSpotlight calls back here.
        if (spotlightRow is not null || edited == editTinted) return;
        editTinted = edited;
        if (!edited) { MessageRoot.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent); return; }
        var accent = SpotlightColour();
        MessageRoot.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(31, accent.R, accent.G, accent.B)); // 12 % of 255
    }
#if DEBUG
    internal bool ProbeEditTinted => editTinted;
#endif
}
