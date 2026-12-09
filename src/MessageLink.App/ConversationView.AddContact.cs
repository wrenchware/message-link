using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Add to contacts… in the header's menu (Views.AddContactDialog has the dialog and which numbers are offered, shared with the conversation list's menu).
public sealed partial class ConversationView
{
    // Each opening of the header's menu, and each close: a lookup finishing for an opening since closed or replaced puts nothing in.
    private int headerMenuOpening;

    private async void AddContactItem(MenuFlyout menu, int at, ChatSummary chat, int opening)
    {
        try
        {
            var sources = MergedConversations.IsMerged(chat.Id) ? App.Ports.Merges.Members(chat.Id) : [chat];
            var offers = await Views.AddContactDialog.OffersAsync(chat, sources);
            if (opening != headerMenuOpening || History.CurrentChat?.Id != chat.Id) return;
            if (Views.AddContactDialog.MenuItem(offers, stillThere: () => History.CurrentChat?.Id == chat.Id, root: () => XamlRoot, DispatcherQueue, ShowContactOutcome) is { } item)
                menu.Items.Insert(Math.Min(at, menu.Items.Count), item);
        }
        catch (Exception) { /* Not offered this time; the menu is otherwise whole. */ }
    }
}
