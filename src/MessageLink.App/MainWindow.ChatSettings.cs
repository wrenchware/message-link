using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.Presentation.Services;
using MessageLink.Core.Messaging;
using Microsoft.UI;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    private bool savingChatPhoto;
    private async Task SetChatPhotoAsync(ChatSummary chat, bool reset, WindowId owner, Microsoft.UI.Xaml.XamlRoot dialogRoot)
    {
        if (savingChatPhoto || Dialogs.TryTake(this) is not { } lease) return;
        savingChatPhoto = true;
        try
        {
            var at = await ProfileEpochs.ReadAsync(accessTokens);
            if (at.Profile is null) return;
            string? path = null;
            if (!reset)
            {
                var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(owner);
                foreach (var extension in new[] { ".png", ".jpg", ".jpeg", ".webp" }) picker.FileTypeFilter.Add(extension);
                var selected = await picker.PickSingleFileAsync();
                if (selected is null) return;
                path = selected.Path;
            }
            if (closed || !await at.StillAsync()) return;
            var redrawsBefore = Views.ChatAvatar.OverrideRedraws;
            await App.Ports.Avatars.SetAsync(at, AvatarOverrideIdentity.ForChat(chat), chat.Id, path);
            // The photos showing this conversation redraw from the change event, queued on this thread: counted once they have had their turn. 0 with the
            // conversation on screen is a photo that waits for a restart.
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                AppLog.Write($"chat photo saved removed={(reset ? "yes" : "no")} merged={(MergedConversations.IsMerged(chat.Id) ? "yes" : "no")} redrawn={Views.ChatAvatar.OverrideRedraws - redrawsBefore}"));
        }
        catch
        {
            ConnectionNotice.Message = "Could not save this photo. Try a smaller image or check the connection.";
            ConnectionNotice.IsOpen = true;
            return;
        }
        finally { savingChatPhoto = false; lease.Dispose(); }
        await OfferGoogleContactPhotoAsync(chat, reset, dialogRoot);
    }

    // The photo just chosen (or removed) here, offered to the person's contact too, so Google Messages and the phone show it: asked every
    // time, since it replaces what the contact has. Only for one person with a number, while a phone saves contacts (protocol 29); the phone sets it.
    // A merged conversation is one person too: its photo is the conversation's, and the number comes from its members (the first one with a number), so
    // the contact the phone finds by that number gets it.
    private bool offeringContactPhoto;
    private async Task OfferGoogleContactPhotoAsync(ChatSummary chat, bool reset, Microsoft.UI.Xaml.XamlRoot dialogRoot)
    {
        if (closed || offeringContactPhoto || dialogOpen || chat.Type != "single") return;
        var merged = MergedConversations.IsMerged(chat.Id);
        var sources = merged ? App.Ports.Merges.Members(chat.Id) : [chat];
        var overrideId = AvatarOverrideIdentity.ForChat(chat);
        if (!merged && !overrideId.StartsWith("contact:", StringComparison.Ordinal)) return;
        if (ConversationAccounts.Phones(ConversationAccounts.Collect(sources)).FirstOrDefault()?.Value is not { } phone)
        {
            MessageLink.App.Services.AppLog.Write($"phone contacts photo offer outcome=skipped why=no_number merged={(merged ? "yes" : "no")} members={sources.Count}");
            return;
        }
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        offeringContactPhoto = true;
        try
        {
            if (await App.Ports.PhoneContacts.PhoneAsync() is not { } saver)
            {
                MessageLink.App.Services.AppLog.Write($"phone contacts photo offer outcome=skipped why=no_phone merged={(merged ? "yes" : "no")}");
                return;
            }
            if (closed) return;
            MessageLink.App.Services.AppLog.Write($"phone contacts photo offer outcome=shown merged={(merged ? "yes" : "no")}");
            var secondary = ThemeResources.Brush("TextFillColorSecondaryBrush");
            var dialog = new ContentDialog
            {
                XamlRoot = dialogRoot,
                Title = reset ? "Remove the contact's photo too?" : "Use this photo for the contact?",
                Content = new StackPanel
                {
                    Spacing = 12,
                    Children =
                    {
                        new TextBlock { Text = reset ? "Google Messages and your phone stop showing it too." : "Google Messages and your phone show it too.", TextWrapping = TextWrapping.Wrap },
                        new StackPanel { Spacing = 2, Children = { new TextBlock { Text = "Phone" }, new TextBlock { Text = phone, Foreground = secondary } } },
                        new StackPanel { Spacing = 2, Children = { new TextBlock { Text = "Google account" }, new TextBlock { Text = Views.AddContactDialog.AccountLine(saver), Foreground = secondary, TextWrapping = TextWrapping.Wrap } } },
                    },
                },
                PrimaryButtonText = reset ? "Remove" : "Use photo",
                CloseButtonText = "Not now",
                DefaultButton = ContentDialogButton.Primary,
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                MessageLink.App.Services.AppLog.Write("phone contacts photo offer outcome=declined");
                return;
            }
            if (closed) return;
            var png = reset ? null : await App.Ports.Avatars.ReadAsync(overrideId, chat.Id);
            if (!reset && png is null) return;
            if (png is { Length: > MessageLink.Protocol.PhoneContactLimits.PhotoBytes })
            {
                Notice("The photo is too large for the contact. Choose a smaller one.");
                return;
            }
            var request = new MessageLink.Protocol.PhoneContactRequest(PhoneContacts.NewId(), MessageLink.Protocol.PhoneContactKinds.Photo, Phone: phone,
                Photo: png is null ? null : Convert.ToBase64String(png));
            var state = await App.Ports.PhoneContacts.SubmitAsync(request,
                later: answered => DispatcherQueue.TryEnqueue(() => { if (Views.AddContactDialog.Said(answered, saver.Name, photo: true, removed: reset) is { } said) Notice(said); }));
            if (!closed && Views.AddContactDialog.Said(state, saver.Name, photo: true, removed: reset) is { } told) Notice(told);
        }
        catch (Exception error)
        {
            MessageLink.App.Services.AppLog.Write($"phone contacts photo dialog outcome=error error={error.GetType().Name}");
        }
        finally { offeringContactPhoto = false; lease.Dispose(); }

        void Notice(string message)
        {
            if (closed) return;
            ConnectionNotice.Message = message;
            ConnectionNotice.IsOpen = true;
        }
    }
}
