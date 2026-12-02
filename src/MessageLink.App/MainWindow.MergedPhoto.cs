using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Storage.Streams;

namespace MessageLink.App;

// A merged conversation's photo, chosen from the photos its own conversations show. The one picked is
// copied as the conversation's custom photo, so it shows on every device as a chosen file does and stays as it is when the
// person changes theirs later; the dialog says so. One is offered as two are, never applied on its own;
// otherwise a merge whose first conversation has none would show initials while another's service photo goes unoffered. With none,
// Choose conversation photo goes straight to a file. Remove custom photo goes back to the first conversation's photo.
public sealed partial class MainWindow
{
    private sealed record PhotoChoice(ChatSummary Member, byte[] Picture, string? Detail = null);

    private async Task ChooseMergedPhotoAsync(ChatSummary chat, WindowId owner, XamlRoot dialogRoot)
    {
        if (savingChatPhoto || dialogOpen) return;
        List<PhotoChoice> choices;
        bool custom;
        savingChatPhoto = true;
        try
        {
            choices = await PhotoChoicesAsync(chat);
            custom = await App.Ports.Avatars.ReadAsync(AvatarOverrideIdentity.ForChat(chat), chat.Id) is not null;
        }
        finally { savingChatPhoto = false; }
        if (closed) return;
        // Held from here, while the tiles load, so no other dialog opens before this one shows (one could, between a check and the show).
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        AppLog.Write($"merged photo choices={choices.Count} custom={(custom ? "yes" : "no")}");
        if (choices.Count == 0) { lease.Dispose(); await SetChatPhotoAsync(chat, false, owner, dialogRoot); return; }

        var secondary = ThemeResources.Brush("TextFillColorSecondaryBrush");
        var tiles = new GridView { SelectionMode = ListViewSelectionMode.Single, Margin = new Thickness(-4, 0, -4, 0) };
        foreach (var choice in choices) tiles.Items.Add(await TileAsync(choice, secondary));
        // What shows now, when nothing custom has replaced it: the first conversation's photo.
        if (!custom && choices.FindIndex(choice => choice.Member.Id == chat.DefaultMemberChatId) is >= 0 and var shown) tiles.SelectedIndex = shown;
        var chooseFile = false;
        var dialog = new ContentDialog
        {
            XamlRoot = dialogRoot,
            Title = "Conversation photo",
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = tiles.SelectedIndex >= 0,
        };
        var file = new HyperlinkButton { Content = "Choose a file…", Padding = new Thickness(0), Margin = new Thickness(0, 4, 0, 0) };
        file.Click += (_, _) => { chooseFile = true; dialog.Hide(); };
        tiles.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = tiles.SelectedIndex >= 0;
        dialog.Content = new StackPanel
        {
            Spacing = 12, MaxWidth = 440,
            Children =
            {
                new TextBlock { Text = "Choose the photo this conversation shows. Message Link saves a copy, so it stays the same if they change theirs later.", TextWrapping = TextWrapping.Wrap },
                tiles,
                file,
            },
        };
        ContentDialogResult answer;
        try { answer = await dialog.ShowAsync(); }
        finally { lease.Dispose(); }
        if (closed) return;
        if (chooseFile) { await SetChatPhotoAsync(chat, false, owner, dialogRoot); return; }
        if (answer != ContentDialogResult.Primary || tiles.SelectedIndex < 0) return;

        var picked = choices[tiles.SelectedIndex];
        savingChatPhoto = true;
        try
        {
            var at = await ProfileEpochs.ReadAsync(accessTokens);
            if (at.Profile is null || closed) return;
            var redrawsBefore = Views.ChatAvatar.OverrideRedraws;
            await App.Ports.Avatars.SetCopyAsync(at, AvatarOverrideIdentity.ForChat(chat), chat.Id, picked.Picture);
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                AppLog.Write($"merged photo saved network={picked.Member.Network} choices={choices.Count} redrawn={Views.ChatAvatar.OverrideRedraws - redrawsBefore}"));
        }
        catch (Exception failure)
        {
            AppLog.Write($"merged photo failed error={failure.GetType().Name}");
            ConnectionNotice.Message = "Could not save this photo. Try another one, or choose a file.";
            ConnectionNotice.IsOpen = true;
            return;
        }
        finally { savingChatPhoto = false; }
        // Offered to the person's phone contact as a chosen file is, except the Google Messages photo, which is that contact's own already.
        if (!string.Equals(picked.Member.Network, "Google Messages", StringComparison.OrdinalIgnoreCase))
            await OfferGoogleContactPhotoAsync(chat, false, dialogRoot);
    }

    // Each conversation's photo as its own row shows it: its custom photo, else its service's (kept on this PC, or read as a
    // row reads it, for at most four seconds in all). Call records are left out: each call is a conversation of its own
    // with the same face. A picture two conversations share is offered once.
    private static async Task<List<PhotoChoice>> PhotoChoicesAsync(ChatSummary chat)
    {
        var found = new List<PhotoChoice>();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        foreach (var member in App.Ports.Merges.Members(chat.Id).Where(member => !member.IsCallHistory))
        {
            byte[]? picture = null;
            try
            {
                picture = await App.Ports.Avatars.ReadAsync(AvatarOverrideIdentity.ForChat(member), member.Id);
                if (picture is null && !limit.IsCancellationRequested) picture = await App.Ports.ProviderAvatars.ReadAsync(member.Id, member.AvatarUrl, limit.Token);
            }
            catch (Exception) { /* No photo to offer from this one. */ }
            if (picture is not { Length: > 0 } || found.Any(choice => choice.Picture.AsSpan().SequenceEqual(picture))) continue;
            found.Add(new(member, picture));
        }
        // Two on one service are told apart by number or handle, as Send using tells them apart.
        return [.. found.Select(choice => found.Count(other => other.Member.Network == choice.Member.Network) < 2 ? choice
            : choice with { Detail = ConversationAccounts.Collect([choice.Member]).FirstOrDefault() is { } account
                ? account.Phone ?? account.Username ?? account.DisplayName : null })];
    }

    private static async Task<GridViewItem> TileAsync(PhotoChoice choice, Brush secondary)
    {
        // 64 px circles, as the conversation header's photo, decoded at twice that for a high-DPI screen.
        var image = new BitmapImage { DecodePixelWidth = 128 };
        using (var stream = new InMemoryRandomAccessStream())
        {
            await stream.WriteAsync(choice.Picture.AsBuffer());
            stream.Seek(0);
            try { await image.SetSourceAsync(stream); } catch (Exception) { /* Drawn empty: the name still says which one it is. */ }
        }
        var tile = new StackPanel { Width = 104, Spacing = 6, Padding = new Thickness(0, 10, 0, 8) };
        tile.Children.Add(new Ellipse { Width = 64, Height = 64, Fill = new ImageBrush { ImageSource = image, Stretch = Stretch.UniformToFill } });
        tile.Children.Add(new TextBlock { Text = choice.Member.Network, FontSize = 12, Foreground = secondary, HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        if (choice.Detail is { } detail)
            tile.Children.Add(new TextBlock { Text = detail, FontSize = 12, Foreground = secondary, HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis });
        var item = new GridViewItem { Content = tile };
        AutomationProperties.SetName(item, choice.Detail is null ? choice.Member.Network : $"{choice.Member.Network}, {choice.Detail}");
        return item;
    }
}
