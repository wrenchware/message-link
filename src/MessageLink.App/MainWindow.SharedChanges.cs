using Microsoft.UI.Xaml;
using MessageLink.App.Services;
using MessageLink.Client;

namespace MessageLink.App;

// A client of a Message Link Server: another device's pin, mute, marked unread, archive here, snooze, name and pinned order reach
// this window's list and the open conversations' headers with no reload (SharedListChanges).
public sealed partial class MainWindow
{
    private void InitializeSharedChanges()
    {
        // The in-process app and the loopback register none, so nothing below is attached for them.
        if (App.Ports.SharedListChanges is not { } shared) return;
        var chats = Chats;
        shared.Attach(new UiDispatcher(), chats, rows =>
        {
            if (closed) return;
            foreach (var row in rows) History.ApplyShared(row);
            if (conversationWindows.OpenChatIds.Count == 0) return;
            foreach (var row in rows) conversationWindows.ViewFor(row.Chat.Id)?.History.ApplyShared(row);
        },
        // A merge or label change made here that another device's left out: something asked for here did not happen.
        told: message => { if (!closed) ShowActionNotice(message); });
        // The instance attached: at a Windows restart the app's services end before this window's Closed runs.
        Closed += (_, _) => shared.Detach(chats);
    }
}
