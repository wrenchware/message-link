using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;

namespace MessageLink.App.Views;

// A file in a conversation: a coloured tile that says what sort of file it is, then its name, size and a download
// button, on the same card surface as a voice message. A contact card in a conversation goes further and shows the
// person it describes, with Message and Copy, because the file name says little and opening a .vcf on Windows leads
// nowhere useful.
public sealed class AttachmentCard : UserControl
{
    // contact: draw a .vcf as the person in it. Only a conversation asks for this; a list of files keeps them as files.
    private readonly bool contact;
    private MessageAttachment attachment;
    private bool saving;

    public AttachmentCard(MessageAttachment attachment, bool contact = false)
    {
        this.attachment = attachment; this.contact = contact;
        Show(attachment);
    }

    // The same file refreshed in a reused row (its name, size or type from the service): the card is drawn again from it,
    // and its download saves that one. An unchanged file keeps the card it has.
    public void UpdateAttachment(MessageAttachment updated)
    {
        if (updated == attachment) return;
        attachment = updated;
        // A save under way keeps its busy button; the card is drawn from the refreshed file when it ends.
        if (!saving) Show(updated);
    }

    private void Show(MessageAttachment attachment)
    {
        // The name without format characters, so no bidi override can make "Invoice_[RLO]fdp.exe" read as a PDF here, and for
        // a service's identifier the sort of file it is ("ZIP file"). Its kind and tile are told by the name the save suggests,
        // with any ending the type adds, so the card describes the file that lands in the folder.
        var name = ReceivedFiles.Shown(attachment.Name, attachment.MimeType);
        var saved = ReceivedFiles.SaveName(attachment.Name, attachment.MimeType, ReceivedFiles.Unnamed);
        var category = AttachmentLabel.Category(saved, attachment.MimeType);
        // A file deleted from the server's store keeps its name and says it was deleted, with nothing to download.
        var deleted = AttachmentAvailability.IsDeleted(attachment);
        var canSave = !deleted && App.Ports.Attachments.CanSave(attachment);
        var download = deleted ? null : DownloadButton(attachment, name, canSave);
        var layout = download is not null && contact && category == FileCategory.Contact
            ? ContactLayout(attachment, ReceivedFiles.IsPlaceholder(attachment.Name) ? "" : name, download, canSave)
            : FileLayout(attachment, name, saved, category, download, canSave);
        Content = new Border { CornerRadius = new CornerRadius(8), Background = ThemeResources.Brush("CardBackgroundFillColorDefaultBrush"), Child = layout };
    }

    private static Grid FileLayout(MessageAttachment attachment, string name, string saved, FileCategory category, Button? download, bool canSave)
    {
        var layout = new Grid { ColumnSpacing = 12, Padding = new Thickness(12), MinWidth = 220, MaxWidth = 360 };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition());
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var tile = Tile(category, saved, attachment.MimeType);
        // Dimmed as a disabled control is: the kind of file it was, with nothing behind it.
        if (download is null) tile.Opacity = 0.4;
        layout.Children.Add(tile);
        var details = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        details.Children.Add(new TextBlock { Text = name, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        details.Children.Add(new TextBlock { Text = AttachmentLabel.CardStatus(attachment, saved, canSave), FontSize = 11, Opacity = 0.75, TextWrapping = TextWrapping.Wrap });
        ToolTipService.SetToolTip(details, name);
        Grid.SetColumn(details, 1); layout.Children.Add(details);
        if (download is null) return layout;
        Grid.SetColumn(download, 2); layout.Children.Add(download);
        return layout;
    }

    // Documents carry their letters, the way their own apps' icons do (a red PDF, a blue DOCX); everything else a
    // symbol. The fills are fixed rather than themed: they name the kind of file, and white reads on each in both themes.
    internal static FrameworkElement Tile(FileCategory category, string? name, string? mime)
    {
        var (fill, glyph) = category switch
        {
            FileCategory.Pdf => (Rgb(0xD1, 0x34, 0x38), null),
            FileCategory.Document => (Rgb(0x18, 0x5A, 0xBD), null),
            FileCategory.Spreadsheet => (Rgb(0x10, 0x7C, 0x41), null),
            FileCategory.Presentation => (Rgb(0xC4, 0x3E, 0x1C), null),
            FileCategory.Archive => (Rgb(0x8E, 0x6A, 0x00), "\uE7B8"),
            FileCategory.Audio => (Rgb(0x87, 0x64, 0xB8), "\uE8D6"),
            FileCategory.Video => (Rgb(0xB4, 0x00, 0x9E), "\uE714"),
            FileCategory.Image => (Rgb(0x0B, 0x7A, 0x75), "\uE91B"),
            FileCategory.Text => (Rgb(0x5C, 0x69, 0x70), "\uE8A5"),
            FileCategory.Code => (Rgb(0x3B, 0x4A, 0x63), "\uE943"),
            FileCategory.Contact => (Rgb(0x0F, 0x6C, 0xBD), "\uE77B"),
            FileCategory.Calendar => (Rgb(0x4F, 0x52, 0xB2), "\uE787"),
            FileCategory.App => (Rgb(0x4A, 0x4A, 0x4A), "\uE71D"),
            _ => (Rgb(0x6E, 0x6E, 0x6E), (string?)"\uE8A5"),
        };
        var ink = new SolidColorBrush(Colors.White);
        var tile = new Border { Width = 40, Height = 44, CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(fill) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(tile, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        if (glyph is not null)
            tile.Child = new FontIcon { Glyph = glyph, FontSize = 18, Foreground = ink, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        else
        {
            var letters = category == FileCategory.Pdf ? "PDF" : AttachmentLabel.Kind(name, mime);
            if (letters.Length > 4) letters = letters[..4];
            tile.Child = new TextBlock { Text = letters, FontSize = letters.Length > 3 ? 10 : 11, FontWeight = FontWeights.Bold, Foreground = ink,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        }
        return tile;
    }
    private static Windows.UI.Color Rgb(byte red, byte green, byte blue) => Windows.UI.Color.FromArgb(255, red, green, blue);

    private Button DownloadButton(MessageAttachment attachment, string name, bool canSave)
    {
        var download = new Button { Content = new FontIcon { Glyph = "\uE896", FontSize = 16 }, Width = 32, Height = 32, Padding = new Thickness(6), BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Colors.Transparent), VerticalAlignment = VerticalAlignment.Center, IsEnabled = canSave };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(download, "Download " + name);
        ToolTipService.SetToolTip(download, "Download");
        download.Click += async (_, _) =>
        {
            download.IsEnabled = false;
            saving = true;
            var normal = download.Content;
            download.Content = new ProgressRing { IsActive = true, Width = 16, Height = 16 };
            try { await App.Ports.AttachmentsFor(download.XamlRoot).SaveAsync(attachment); }
            finally
            {
                download.Content = normal; download.IsEnabled = true; saving = false;
                if (this.attachment != attachment) Show(this.attachment);
            }
        };
        return download;
    }

    // The card keeps one size from the start: the name from the file (phones name the file after the person) until the
    // card itself is read, a line held for the number, and the two actions, which wake once there is a number to use.
    private static Grid ContactLayout(MessageAttachment attachment, string name, Button download, bool canSave)
    {
        var provisional = Path.GetFileNameWithoutExtension(name) is { Length: > 0 } stem ? stem : "Contact";
        var layout = new Grid { ColumnSpacing = 12, RowSpacing = 10, Padding = new Thickness(12), MinWidth = 240, MaxWidth = 360 };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition());
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var face = new PersonPicture { Width = 40, Height = 40, DisplayName = provisional, VerticalAlignment = VerticalAlignment.Top };
        layout.Children.Add(face);
        var details = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var title = new TextBlock { Text = provisional, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var number = new TextBlock { FontSize = 12, MinHeight = 16, TextTrimming = TextTrimming.CharacterEllipsis, IsTextSelectionEnabled = true };
        var kind = new TextBlock { Text = canSave ? "Contact card" : "Contact card · Unavailable", FontSize = 11, Opacity = 0.65 };
        details.Children.Add(title); details.Children.Add(number); details.Children.Add(kind);
        Grid.SetColumn(details, 1); layout.Children.Add(details);
        Grid.SetColumn(download, 2); layout.Children.Add(download);
        var (message, _) = ActionButton("\uE8BD", "Message");
        var (copy, copyLabel) = ActionButton("\uE8C8", "Copy number");
        message.IsEnabled = copy.IsEnabled = false;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(message); actions.Children.Add(copy);
        Grid.SetRow(actions, 1); Grid.SetColumn(actions, 1); Grid.SetColumnSpan(actions, 2); layout.Children.Add(actions);

        ContactCardFile? shown = null;
        void Show(ContactCardFile? card)
        {
            if (card is null) return;
            shown = card;
            title.Text = card.Name; face.DisplayName = card.Name;
            var phone = card.Phones.FirstOrDefault();
            number.Text = phone ?? card.Emails.FirstOrDefault() ?? "";
            copyLabel.Text = phone is null ? "Copy email" : "Copy number";
            var others = card.Phones.Count + card.Emails.Count - (number.Text.Length > 0 ? 1 : 0);
            kind.Text = card.Count > 1 ? $"Contact card · {card.Count} people" : others > 0 ? $"Contact card · {others} more" : "Contact card";
            var everything = new[] { card.Name, card.Organization }.Concat(card.Phones).Concat(card.Emails).OfType<string>();
            ToolTipService.SetToolTip(details, string.Join("\n", everything));
            copy.IsEnabled = number.Text.Length > 0;
            message.IsEnabled = phone is not null && App.Ports.Main?.CanStartChats == true;
            if (card.Photo is { } photo) _ = ShowPhotoAsync(face, photo);
        }
        message.Click += async (_, _) =>
        {
            if (shown?.Phones.FirstOrDefault() is { } phone && App.Ports.Main is { } main) await main.StartChatWithNumberAsync(phone);
        };
        // The label at rest, and which click shows "Copied": a second click within the pause took "Copied" as the label to go back to.
        string? resting = null;
        var copies = 0;
        copy.Click += async (_, _) =>
        {
            if (number.Text.Length == 0) return;
            var package = new DataPackage(); package.SetText(number.Text); Clipboard.SetContent(package);
            resting ??= copyLabel.Text;
            var mine = ++copies;
            copyLabel.Text = "Copied";
            await Task.Delay(1500);
            if (mine != copies) return;
            copyLabel.Text = resting;
            resting = null;
        };
        if (!canSave || attachment.Availability is not null || attachment.Size > ContactCardFile.ReadLimit) return layout;
        var reading = ReadContactAsync(attachment);
        if (reading.IsCompleted) Show(reading.Result);
        else _ = ShowWhenReadAsync();
        return layout;

        async Task ShowWhenReadAsync() => Show(await reading);
    }

    private static (Button Button, TextBlock Label) ActionButton(string glyph, string text)
    {
        var label = new TextBlock { Text = text, FontSize = 12 };
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 13 });
        content.Children.Add(label);
        return (new Button { Content = content, Padding = new Thickness(10, 4, 10, 5) }, label);
    }

    private static async Task ShowPhotoAsync(PersonPicture face, byte[] photo)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0))) { writer.WriteBytes(photo); await writer.StoreAsync(); }
            stream.Seek(0);
            var image = new BitmapImage { DecodePixelWidth = 80, DecodePixelType = DecodePixelType.Logical };
            await image.SetSourceAsync(stream);
            face.ProfilePicture = image;
        }
        catch (Exception) { /* A picture that will not decode leaves the initials, which were already right. */ }
    }

    // One read per contact card for as long as the app runs. Conversations rebuild their rows as they scroll, and a
    // card coming back into view should not be downloaded again. A read that fails is forgotten, so a later view retries.
    private static readonly Dictionary<string, Task<ContactCardFile?>> contacts = new(StringComparer.Ordinal);
    private static Task<ContactCardFile?> ReadContactAsync(MessageAttachment attachment)
    {
        var key = attachment.Id ?? attachment.SourceUrl;
        if (key is not null && contacts.TryGetValue(key, out var known)) return known;
        var reading = ReadAsync();
        if (key is not null && !reading.IsCompleted)
        {
            if (contacts.Count >= 200) contacts.Clear();
            contacts[key] = reading;
        }
        return reading;

        async Task<ContactCardFile?> ReadAsync()
        {
            try { return ContactCardFile.Parse(await App.Ports.Attachments.ReadAsync(attachment, ContactCardFile.ReadLimit)); }
            catch (Exception)
            {
                if (key is not null) contacts.Remove(key);
                return null;
            }
        }
    }
}
