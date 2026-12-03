using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// A conversation's custom name: one flow for the list's menu, a conversation window's ⋯ and the conversation header's menu. The name is
// kept in the contact-names store, shared through the server, so it shows on every device that uses it and nowhere else: never in the phone's
// contacts, which is Add to contacts… (Views.AddContactDialog). A person's name follows them across their one-to-one conversations, the way a
// contact photo does; a group keeps its own; a merged conversation's is the merge's.
public sealed partial class MainWindow
{
    // The custom name, or null; a merged conversation's is the merge's own and is never read here.
    internal static async Task<string?> CustomNameAsync(ChatSummary chat)
    {
        if (MergedConversations.IsMerged(chat.Id) || await App.Ports.ProfileAsync() is not { } profile) return null;
        return await App.Ports.ContactNames.GetAsync(profile, AvatarOverrideIdentity.ForChat(chat));
    }

    // Set custom name… and Change custom name…. notice: where a failure is said, the window the menu was opened in. Reached from a menu item's async
    // click, so nothing may escape: a conversation window closed while the current name was read leaves a dialog root that can no longer show one.
    internal async Task NameConversationAsync(ChatSummary chat, XamlRoot dialogRoot, Action<string> notice)
    {
        try { await NameAsync(chat, dialogRoot, notice); }
        catch (Exception ex) { AppLog.Write($"conversation naming failed error={ex.GetType().Name}"); }
    }

    private async Task NameAsync(ChatSummary chat, XamlRoot dialogRoot, Action<string> notice)
    {
        if (MergedConversations.IsMerged(chat.Id)) { await RenameMergeAsync(chat.Id, dialogRoot, notice); return; }
        if (await App.Ports.ProfileAsync() is not { } profile) { notice(SignInWords); return; }
        var identity = AvatarOverrideIdentity.ForChat(chat);
        string? existing = null;
        // Only the text the box starts with: one that can't be read is offered as none, and Save still replaces it.
        try { existing = await App.Ports.ContactNames.GetAsync(profile, identity); }
        catch (Exception) { }
        using var lease = Dialogs.TryTake(this);
        if (lease is null || closed) return;
        var input = NameBox(existing ?? "");
        var dialog = new ContentDialog
        {
            XamlRoot = dialogRoot,
            Title = ConversationMenu.Name(chat, existing is not null).Label.TrimEnd('…'),
            Content = NameContent(input, "Kept in Message Link only. It isn't saved to your account or sent to anyone."),
            PrimaryButtonText = "Save",
            // Only offered when there is something to remove, so the button never does nothing.
            SecondaryButtonText = existing is null ? null : ConversationMenu.RemoveName,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        var result = await dialog.ShowAsync();
        lease.Dispose();
        if (result == ContentDialogResult.None) return;
        // Removing is saving nothing: the conversation goes back to whatever the service calls it.
        await ApplyCustomNameAsync(chat, result == ContentDialogResult.Secondary ? null : input.Text, notice);
    }

    // Remove custom name: straight back to the service's name, without opening the dialog to do it.
    internal async Task RemoveCustomNameAsync(ChatSummary chat, Action<string> notice)
    {
        try { await ApplyCustomNameAsync(chat, null, notice); }
        catch (Exception ex) { AppLog.Write($"conversation naming failed error={ex.GetType().Name}"); }
    }

    private const string SignInWords = "Sign in before naming a conversation.";

    // chosen: the name to keep, or null to go back to the service's.
    private async Task ApplyCustomNameAsync(ChatSummary chat, string? chosen, Action<string> notice)
    {
        if (await App.Ports.ProfileAsync() is not { } profile) { notice(SignInWords); return; }
        try { await App.Ports.ContactNames.SetAsync(profile, AvatarOverrideIdentity.ForChat(chat), chosen); }
        catch (Exception)
        {
            notice(chosen is null ? "That name could not be removed." : "That name could not be saved.");
            return;
        }
        AppLog.Write($"conversation named removed={(chosen is null ? "yes" : "no")}");
        await ShowNamedAsync(chat.Id, AvatarOverrideIdentity.ForChat(chat));
    }

    // A merged conversation's name is the merge's own (its picker's name, the first member's when left blank), which the list, the header, the
    // phone and mlink all show. A name kept the per-person way under "chat:merged:..." reaches only the header's next read, so the list and the
    // next open would put the merge's name straight back. One saved that way is offered as the text and let go on Save.
    private async Task RenameMergeAsync(string id, XamlRoot dialogRoot, Action<string> notice)
    {
        if (App.Ports.Merges.Find(id) is not { } group) return;
        var profile = await App.Ports.ProfileAsync();
        var identity = "chat:" + id;
        string? leftover = null;
        try { if (profile is not null) leftover = await App.Ports.ContactNames.GetAsync(profile, identity); }
        catch (Exception) { /* Only a suggestion for the text box. */ }
        using var lease = Dialogs.TryTake(this);
        if (lease is null || closed) return;
        var input = NameBox(leftover ?? group.Title);
        var dialog = new ContentDialog
        {
            XamlRoot = dialogRoot,
            Title = ConversationMenu.ChangeName.TrimEnd('…'),
            Content = NameContent(input, "Kept in Message Link only. It isn't saved to your accounts or sent to anyone."),
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        input.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(input.Text);
        var result = await dialog.ShowAsync();
        lease.Dispose();
        if (result != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(input.Text)) return;
        var name = input.Text.Trim();
        try { await App.Ports.Merges.SetAsync(id, g => g with { Title = name }); }
        catch (Exception ex)
        {
            AppLog.Write($"merge rename failed error={ex.GetType().Name}");
            notice(MergedConversations.FailureWords(ex, "That name could not be saved."));
            return;
        }
        AppLog.Write("merge renamed leftover=" + (leftover is not null ? "cleared" : "none"));
        if (leftover is not null && profile is not null)
            try { await App.Ports.ContactNames.SetAsync(profile, identity, null); }
            catch (Exception) { /* The header shows it over the merge's name until it goes; the next Save tries again. */ }
        await ShowNamedAsync(id, identity);
    }

    private static TextBox NameBox(string current)
    {
        var input = new TextBox
        {
            PlaceholderText = "Name for this conversation",
            Text = current,
            MaxLength = LocalContactNameStore.MaxNameLength,
            SelectionStart = current.Length,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(input, "Name for this conversation");
        return input;
    }

    private static StackPanel NameContent(TextBox input, string kept) => new()
    {
        Spacing = 8,
        Children =
        {
            input,
            new TextBlock
            {
                Text = kept, TextWrapping = TextWrapping.Wrap, FontSize = 12,
                Foreground = ThemeResources.Brush("TextFillColorSecondaryBrush"),
            },
        },
    };

    // The list and the header both read the name through the same decorator: the list re-reads, and each open conversation the name reaches (the
    // conversation itself, or another of the same person's one-to-ones) takes the fresh copy's names as another device's change does
    // (ConversationViewModel.ApplyShared): no reload, so a merged conversation keeps its service filter, and one left while the copy was read is
    // left alone rather than opened again.
    private async Task ShowNamedAsync(string chatId, string identity)
    {
        ConversationView?[] views = [Conversation, .. conversationWindows.OpenChatIds.Select(conversationWindows.ViewFor)];
        foreach (var view in views)
        {
            if (closed) return;
            if (view?.History.CurrentChat is not { } shown || shown.Id != chatId && AvatarOverrideIdentity.ForChat(shown) != identity) continue;
            try { view.History.ApplyShared(new ReappliedChat(await App.Ports.ChatReader.GetChatAsync(shown.Id), 0, Names: true)); }
            catch (Exception) { /* The name is saved; the header catches up the next time it opens. */ }
        }
        await RefreshAfterNamingAsync();
    }
}
