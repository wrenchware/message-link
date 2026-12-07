using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Core.Services;
using MessageLink.Presentation.ViewModels;
using Windows.System;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    // Keys: the shortcut that does the same thing, shown at the row's end. Only the label is searched.
    internal sealed record PaletteChoice(string Label, Func<Task> Run, string? Keys = null)
    {
        // What a screen reader says for the row.
        public override string ToString() => Keys is null ? Label : $"{Label}, {Keys}";
    }

    private static DataTemplate PaletteChoiceTemplate() => (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
          <Grid ColumnSpacing="12">
            <Grid.ColumnDefinitions><ColumnDefinition Width="*"/><ColumnDefinition Width="Auto"/></Grid.ColumnDefinitions>
            <TextBlock Text="{Binding Label}" TextTrimming="CharacterEllipsis" VerticalAlignment="Center"/>
            <TextBlock Grid.Column="1" Text="{Binding Keys}" FontSize="12" VerticalAlignment="Center" Foreground="{ThemeResource TextFillColorSecondaryBrush}"/>
          </Grid>
        </DataTemplate>
        """);
    private static Style PaletteChoiceStyle() => (Style)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
        <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="ListViewItem" BasedOn="{StaticResource DefaultListViewItemStyle}">
          <Setter Property="HorizontalContentAlignment" Value="Stretch"/>
        </Style>
        """);

    private async Task ShowCommandPaletteAsync()
    {
        if (!CanRunCommand()) return;
        // Read before the list is built, so the palette opens with them already in it.
        IReadOnlyList<MessageLink.Presentation.Services.QuickReply> replies = SelectedChat() is null ? [] : await PaletteQuickRepliesAsync();
        if (!CanRunCommand()) return;
        var choices = new List<PaletteChoice>
        {
            new("Search messages", () => OpenSearchAsync()),
            new("Chat console", () => OpenChatConsole("palette"), "Ctrl+`"),
            new("Saved messages", () => ShowSavedMessagesAsync()),
            new("New chat", () => ShowNewChatAsync(false), "Ctrl+N"),
            new("Open unread", () => { ShowSettings(false); SetScope(InboxScope.Unread); return Task.CompletedTask; }),
            new("Settings", () => { ShowSettings(true); return Task.CompletedTask; }, "Ctrl+,"),
            new("Settings →Accounts", () => { ShowSettings(true, SettingsPage.Accounts); return Task.CompletedTask; }),
            new("Settings →Notifications", () => { ShowSettings(true, SettingsPage.Notifications); return Task.CompletedTask; }),
            new("Settings →Messaging", () => { ShowSettings(true, SettingsPage.Conversations); return Task.CompletedTask; }),
            new("Settings →Appearance", () => { ShowSettings(true, SettingsPage.Appearance); return Task.CompletedTask; }),
            new("Settings →Startup and tray", () => { ShowSettings(true, SettingsPage.Windows); return Task.CompletedTask; }),
            new("Settings →Storage and backup", () => { ShowSettings(true, SettingsPage.Data); return Task.CompletedTask; }),
            new("Settings →Troubleshooting", () => { ShowSettings(true, SettingsPage.Troubleshooting); return Task.CompletedTask; }),
            new("Settings →About", () => { ShowSettings(true, SettingsPage.About); return Task.CompletedTask; }),
            new("Connection health", () => OpenConnectionHealthAsync()),
            new("Refresh conversations", () => Chats.RefreshChosenAsync()),
            new($"{(Chats.ShowServiceBadges ? "Hide" : "Show")} service badges", () => { SetServiceBadges(!Chats.ShowServiceBadges); return Task.CompletedTask; }, "Ctrl+Shift+I"),
            new("Keyboard shortcuts", () => ShowShortcutsAsync(), "Ctrl+/"),
            new("Help guide", () => { OpenHelp(null, "palette"); return Task.CompletedTask; }, "F1"),
            new("Quick tour", () => { StartTour("palette"); return Task.CompletedTask; }),
        };
        // The same pause the tray and Settings change. Offered while there is something to pause, and Resume while paused.
        if (Notifications.IsPaused)
            choices.Add(new("Resume notifications", () => { Notifications.Resume("palette"); return Task.CompletedTask; }));
        else if (Notifications.CanPause)
        {
            choices.Add(new("Pause notifications for 1 hour", () => { Notifications.PauseFor(TimeSpan.FromHours(1), "palette"); return Task.CompletedTask; }));
            choices.Add(new("Pause notifications until tomorrow morning", () => { Notifications.PauseUntilMorning("palette"); return Task.CompletedTask; }));
        }
        foreach (var (name, address) in new[] { ("Instagram", "https://www.instagram.com/direct/inbox/"), ("Messenger", "https://www.messenger.com/"), ("Google Messages", "https://messages.google.com/web/"), ("Google Voice", "https://voice.google.com/") })
            choices.Add(new("Open " + name + " in browser", async () => { await Launcher.LaunchUriAsync(new Uri(address)); }));
        // Labels need a profile to be kept against, as in the chat menu.
        var labels = Labels.IsAvailable ? Labels.Labels : [];
        if (Labels.IsAvailable) choices.Add(new("New label…", () => NewLabelAsync(Root.XamlRoot, null)));
        foreach (var label in labels)
            choices.Add(new($"Show label: {label.Name}", () => { ShowLabel(label.Id); return Task.CompletedTask; }));
        if (SelectedChat() is { } current)
        {
            choices.Add(new("Conversation details", () => { Conversation.ToggleDetails(); return Task.CompletedTask; }));
            choices.Add(new("Shared media, links, files and audio", () => ShowPhotoGalleryAsync(current, Root.XamlRoot, null)));
            var hermes = MessageLink.Presentation.Services.HermesThreads.Is(current);
            if (Transfers.CanSend && (History.SendChatId ?? History.ActiveChatId) is { } route)
                choices.Add(new("Attach a photo or file", () => Transfers.ChooseAndSendAsync(route, current.Title, Root.XamlRoot)));
            if (hermes) choices.Add(new("New conversation", () => NewHermesConversationAsync(current.Id)));
            var shown = Merges.DisplayId(current.Id);
            foreach (var label in labels)
            {
                var on = Labels.Has(shown, label.Id);
                choices.Add(new($"{(on ? "Remove label" : "Add label")} {label.Name}", () => { SetLabel(shown, label.Id, !on); return Task.CompletedTask; }));
            }
            // Into the composer only; the user sends it. A conversation window uses its picker's Replies tab instead. Not
            // where there is no box to write in (read-only, or Voice call history), as Forward leaves those out too.
            var writable = !current.IsReadOnly && !current.IsCallHistory && !Services.GoogleVoice.GoogleVoiceModels.CallHistoryOnly(current);
            foreach (var reply in writable ? replies : [])
                choices.Add(new($"Insert quick reply: {reply.Name}", () => InsertQuickReplyAsync(reply)));
        }
        choices.Add(new("Quick replies…", () => ShowQuickRepliesAsync()));
        foreach (var chat in Merges.Project(Chats.Inbox.AllLoadedChats).Where(c => !c.IsSpam && c.MergedIntoChatId is null).OrderByDescending(c => c.LastActivity))
        {
            choices.Add(new($"Message {chat.Title} · {chat.Network}", () => OpenChatByIdAsync(chat.Id, "palette")));
            choices.Add(new($"{(chat.IsMuted ? "Unmute" : "Mute")} {chat.Title} · {chat.Network}",
                () => SetPreferenceAsync(chat, ChatSetting.Muted, !chat.IsMuted)));
        }
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        PaletteChoice? selected = null;
        try
        {
            var query = new TextBox { PlaceholderText = "Type a command or a person's name", MaxLength = 200 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(query, "Command");
            var results = new ListView { Height = 330, SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true,
                ItemTemplate = PaletteChoiceTemplate(), ItemContainerStyle = PaletteChoiceStyle() };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(results, "Commands");
            var content = new StackPanel { Spacing = 12, Width = Math.Clamp(Root.ActualWidth - 96, 280, 560) };
            content.Children.Add(query); content.Children.Add(results);
            var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = "Commands", Content = content, CloseButtonText = "Close" };
            void Filter()
            {
                var words = query.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                results.ItemsSource = choices.Where(choice => words.All(word => choice.Label.Contains(word, StringComparison.CurrentCultureIgnoreCase))).Take(40).ToArray();
                results.SelectedIndex = results.Items.Count > 0 ? 0 : -1;
            }
            void Choose() { if (results.SelectedItem is PaletteChoice choice) { selected = choice; dialog.Hide(); } }
            query.TextChanged += (_, _) => Filter();
            query.KeyDown += (_, key) =>
            {
                if (key.Key == VirtualKey.Enter) { key.Handled = true; Choose(); }
                else if (key.Key is VirtualKey.Down or VirtualKey.Up && results.Items.Count > 0)
                {
                    key.Handled = true;
                    results.SelectedIndex = Math.Clamp(results.SelectedIndex + (key.Key == VirtualKey.Down ? 1 : -1), 0, results.Items.Count - 1);
                    results.ScrollIntoView(results.SelectedItem);
                }
            };
            results.ItemClick += (_, args) => { selected = args.ClickedItem as PaletteChoice; dialog.Hide(); };
            results.KeyDown += (_, key) => { if (key.Key == VirtualKey.Enter) { key.Handled = true; Choose(); } };
            dialog.Opened += (_, _) => query.Focus(FocusState.Programmatic);
            Filter();
            await dialog.ShowAsync();
        }
        finally { lease.Dispose(); }
        if (selected is null || closed) return;
        try { await selected.Run(); }
        catch { ShowActionNotice("Could not complete that command. Try again."); }
    }
}
