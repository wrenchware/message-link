using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

// Quick replies: the list on the left and the one being edited beside it, stacked when the window is narrow. Everything
// is edited in place — only one ContentDialog can be open, so there is no second dialog to add, rename or confirm a
// delete — and nothing is written until Save. Close leaves the saved replies as they were. The caller holds its window's
// dialog flag while this shows.
internal static class QuickRepliesDialog
{
    private sealed class Entry(string id, string name, string text) : INotifyPropertyChanged
    {
        public string Id { get; } = id;
        public string Text { get; set; } = text;
        private string name = name;
        public string Name { get => name; set { name = value; PropertyChanged?.Invoke(this, new(nameof(Shown))); } }
        // What the list shows: the name, or the start of the text while the name is still empty.
        public string Shown => QuickReplyBook.CleanName(Name) ?? QuickReplyBook.CleanName(Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()) ?? "Quick reply";
        public void TextChanged() => PropertyChanged?.Invoke(this, new(nameof(Shown)));
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    internal static async Task ShowAsync(XamlRoot root, QuickReplyBook book)
    {
        string? profile = null;
        try { profile = await book.ProfileAsync(); } catch (Exception) { }
        // A book that could not be read is shown as such and cannot be saved: Save writes the whole list, so saving an
        // empty stand-in would replace every reply the store still holds.
        var read = profile is null ? new QuickReplyRead([], false) : await book.ReadAsync(profile);
        var saved = read.Replies;
        var entries = new ObservableCollection<Entry>(saved.Select(reply => new Entry(reply.Id, reply.Name, reply.Text)));

        var list = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single, MinHeight = 200, MaxHeight = 320,
            ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                  <TextBlock Text="{Binding Shown}" TextTrimming="CharacterEllipsis" TextWrapping="NoWrap" AutomationProperties.Name="{Binding Shown}"/>
                </DataTemplate>
                """),
            ItemsSource = entries,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(list, "Quick replies");
        var add = new Button { Content = "Add" };
        var delete = new Button { Content = "Delete" };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(add); buttons.Children.Add(delete);
        var limit = new TextBlock { Text = "Up to 50 quick replies.", FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = .78 };
        var left = new StackPanel { Spacing = 8 };
        left.Children.Add(list); left.Children.Add(buttons); left.Children.Add(limit);

        var nameBox = new TextBox { Header = "Name", MaxLength = QuickReplyBook.MaxNameLength };
        var textBox = new TextBox { Header = "Text", MaxLength = QuickReplyBook.MaxTextLength, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 140, MaxHeight = 240 };
        ScrollViewer.SetVerticalScrollBarVisibility(textBox, ScrollBarVisibility.Auto);
        var feedback = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(feedback, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var editor = new StackPanel { Spacing = 12 };
        editor.Children.Add(nameBox); editor.Children.Add(textBox); editor.Children.Add(feedback);

        // Side by side where there is room, the list above the editor where there is not.
        var narrow = root.Size.Width < 640;
        var layout = new Grid { ColumnSpacing = 16, RowSpacing = 16, Width = narrow ? Math.Max(260, root.Size.Width - 96) : 500 };
        if (narrow)
        {
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            list.MaxHeight = 180; list.MinHeight = 0;
            Grid.SetRow(editor, 1);
        }
        else
        {
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(editor, 1);
        }
        layout.Children.Add(left); layout.Children.Add(editor);

        var loading = false;
        Entry? Selected() => list.SelectedItem as Entry;
        void Refresh()
        {
            var entry = Selected();
            loading = true;
            try { nameBox.Text = entry?.Name ?? ""; textBox.Text = entry?.Text ?? ""; }
            finally { loading = false; }
            nameBox.IsEnabled = textBox.IsEnabled = delete.IsEnabled = entry is not null;
            add.IsEnabled = read.Readable && entries.Count < QuickReplyBook.MaxEntries;
            limit.Visibility = entries.Count >= QuickReplyBook.MaxEntries ? Visibility.Visible : Visibility.Collapsed;
        }
        list.SelectionChanged += (_, _) => Refresh();
        nameBox.TextChanged += (_, _) => { if (!loading && Selected() is { } entry) entry.Name = nameBox.Text; };
        textBox.TextChanged += (_, _) => { if (!loading && Selected() is { } entry) { entry.Text = textBox.Text; entry.TextChanged(); } };
        add.Click += (_, _) =>
        {
            if (!read.Readable || entries.Count >= QuickReplyBook.MaxEntries) return;
            var entry = new Entry(Guid.NewGuid().ToString("N"), "", "");
            entries.Add(entry);
            list.SelectedItem = entry;
            list.ScrollIntoView(entry);
            nameBox.Focus(FocusState.Programmatic);
        };
        delete.Click += (_, _) =>
        {
            if (Selected() is not { } entry) return;
            var index = entries.IndexOf(entry);
            entries.Remove(entry);
            list.SelectedItem = entries.Count == 0 ? null : entries[Math.Min(index, entries.Count - 1)];
            Refresh();
        };
        if (entries.Count > 0) list.SelectedIndex = 0;
        Refresh();
        if (!read.Readable) feedback.Text = "Could not load quick replies. Try again.";

        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = "Quick replies", Content = layout,
            PrimaryButtonText = "Save", CloseButtonText = "Close", IsPrimaryButtonEnabled = read.Readable,
            DefaultButton = read.Readable ? ContentDialogButton.Primary : ContentDialogButton.Close,
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                var owner = await book.ProfileAsync();
                if (!read.Readable || owner is null || owner != profile) { feedback.Text = "Could not save quick replies. Try again."; args.Cancel = true; return; }
                // Only over the book this dialog opened with: another window's Quick replies may have saved meanwhile.
                var kept = await book.SaveOverAsync(owner, saved, [.. entries.Select(entry => new QuickReply(entry.Id, entry.Name, entry.Text))]);
                if (kept is null)
                {
                    AppLog.Write("quick replies save refused reason=changed");
                    feedback.Text = "Quick replies changed in another window. Close and open them again.";
                    args.Cancel = true;
                    return;
                }
                AppLog.Write($"quick replies saved count={kept.Count}");
            }
            catch (Exception error)
            {
                AppLog.Write($"quick replies save failed error={error.GetType().Name}");
                feedback.Text = "Could not save quick replies. Try again.";
                args.Cancel = true;
            }
            finally { deferral.Complete(); }
        };
        dialog.Opened += (_, _) => { if (entries.Count == 0) add.Focus(FocusState.Programmatic); else list.Focus(FocusState.Programmatic); };
        await dialog.ShowAsync();
    }
}
