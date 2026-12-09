using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using Windows.ApplicationModel.DataTransfer;

namespace MessageLink.App;

public sealed partial class ConversationView
{
    private string? headerMenuChatId;
    private ConversationAccount[] headerMenuAccounts = [];

    private void CloseStaleIdentityMenu()
    {
        if (headerMenuChatId is not null && (headerMenuChatId != History.CurrentChat?.Id || !headerMenuAccounts.SequenceEqual(History.Accounts)))
            ConversationTitle.ContextFlyout?.Hide();
    }

    private void InitializeCopyNumber()
    {
        // Set or Change custom name… and Remove custom name: the list menu's words and flow (MainWindow.ConversationNames), for every conversation,
        // a one-to-one Google Messages chat too.
        ChatSummary? named = null;
        var name = new MenuFlyoutItem { Icon = new FontIcon { Glyph = "\uE8AC" } };
        name.Click += async (_, _) => { if (named is { } chat && App.Ports.Main is { } main) await main.NameConversationAsync(chat, XamlRoot, ShowNameNotice); };
        var remove = new MenuFlyoutItem { Text = ConversationMenu.RemoveName, Icon = new FontIcon { Glyph = "\uE7A7" } };
        remove.Click += async (_, _) => { if (named is { } chat && App.Ports.Main is { } main) await main.RemoveCustomNameAsync(chat, ShowNameNotice); };
        var menu = new MenuFlyout();
        menu.Opening += async (_, _) =>
        {
            if (History.CurrentChat is not { } chat) { menu.Hide(); return; }
            // The same source projection as Details, rebuilt each time this shared header opens its menu.
            menu.Items.Clear();
            headerMenuChatId = chat.Id; headerMenuAccounts = [.. History.Accounts];
            foreach (var item in HeaderCopyItems()) menu.Items.Add(item);
            // Found as the menu opens (it reads the names given in Google Messages), put in after the copy items.
            AddContactItem(menu, menu.Items.Count, chat, ++headerMenuOpening);
            menu.Items.Add(new MenuFlyoutSeparator());
            named = chat;
            name.Text = ConversationMenu.Name(chat, named: false).Label;
            remove.Visibility = Visibility.Collapsed;
            menu.Items.Add(name); menu.Items.Add(remove);
            NameOffer offer;
            try { offer = ConversationMenu.Name(chat, await MainWindow.CustomNameAsync(chat) is not null); }
            catch (Exception) { return; }
            if (History.CurrentChat?.Id != chat.Id) return;
            name.Text = offer.Label;
            remove.Visibility = offer.Remove ? Visibility.Visible : Visibility.Collapsed;
        };
        menu.Closed += (_, _) => { headerMenuChatId = null; headerMenuAccounts = []; headerMenuOpening++; };
        ConversationTitle.ContextFlyout = menu;
        ConversationSubtitle.ContextFlyout = menu;
    }

    internal IReadOnlyList<MenuFlyoutItemBase> HeaderCopyItems()
    {
        if (History.CurrentChat is not { } chat) return [];
        var identities = History.Accounts;
        var items = new List<MenuFlyoutItemBase>();
        if (!string.IsNullOrWhiteSpace(chat.Title)) items.Add(CopyItem("Copy name", chat.Title));
        var phones = ConversationAccounts.Phones(identities);
        if (phones.Count == 1) items.Add(CopyItem("Copy number", phones[0].Value));
        else if (phones.Count > 1) items.Add(Submenu("Copy number", phones));
        var names = ConversationAccounts.Names(identities);
        if (!SimplePhoneHeader(chat) && names.Count > 0) items.Add(Submenu("Copy account name", names));
        return items;

        MenuFlyoutItem CopyItem(string label, string value)
        {
            var item = new MenuFlyoutItem { Text = label, Tag = value, Icon = new FontIcon { Glyph = "\uE8C8" } };
            // An open menu must never copy a previous conversation after switching underneath it.
            item.Click += (_, _) => { if (History.CurrentChat?.Id == chat.Id) CopyIdentityValue(value); };
            return item;
        }
        MenuFlyoutSubItem Submenu(string label, IReadOnlyList<AccountCopyValue> values)
        {
            var submenu = new MenuFlyoutSubItem { Text = label, Icon = new FontIcon { Glyph = "\uE8C8" } };
            foreach (var value in values) submenu.Items.Add(CopyItem(value.Label, value.Value));
            return submenu;
        }
    }

    // A naming or Add to contacts failure, said under this conversation.
    internal void ShowNameNotice(string message)
    {
        ComposerNotice.Severity = InfoBarSeverity.Informational;
        ComposerNotice.Message = message;
        ComposerNotice.IsOpen = true;
    }

    // Add to contacts' answer: a contact saved passes over this window (Views.FloatingConfirmation); a refusal stays under the conversation.
    internal void ShowContactOutcome(Services.ActionOutcome outcome)
    {
        if (outcome.Done) Views.FloatingConfirmation.Show(XamlRoot, outcome.Text);
        else ShowNameNotice(outcome.Text);
    }

    // Where the composer's box is within host, for a confirmation that floats just above it; null while no composer shows. Inside the area's padding,
    // so the pill centres on the box rather than on the margins around it.
    internal Windows.Foundation.Rect? ComposerBox(UIElement host)
    {
        if (ComposerArea.Visibility != Visibility.Visible || ComposerArea.ActualWidth <= 0 || XamlRoot is null || !IsLoaded) return null;
        var at = ComposerArea.TransformToVisual(host).TransformPoint(new Windows.Foundation.Point(ComposerArea.Padding.Left, ComposerArea.Padding.Top));
        return new Windows.Foundation.Rect(at.X, at.Y, Math.Max(0, ComposerArea.ActualWidth - ComposerArea.Padding.Left - ComposerArea.Padding.Right), 0);
    }

    private static bool SimplePhoneHeader(ChatSummary chat) => chat.MemberChatIds.Count == 0 && chat.Type == "single" &&
        chat.Network.Equals("Google Messages", StringComparison.OrdinalIgnoreCase);

    private void CopyIdentityValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        try
        {
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetText(value);
            Clipboard.SetContent(package);
        }
        catch (Exception)
        {
            ComposerNotice.Severity = InfoBarSeverity.Informational;
            ComposerNotice.Message = "The clipboard could not accept the value.";
            ComposerNotice.IsOpen = true;
        }
    }
}
