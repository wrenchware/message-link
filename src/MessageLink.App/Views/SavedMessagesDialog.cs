using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using MessageLink.Presentation.Services;
using Windows.ApplicationModel.DataTransfer;

namespace MessageLink.App.Views;

internal sealed record SavedMessageRow(SavedMessage Saved)
{
    public string Title => Saved.Chat.Title;
    public string Detail => Saved.Chat.Network + " · " + Saved.Message.Timestamp.ToLocalTime().ToString("g") + Reminder(Saved);
    // A reminder still to come, or the one that last came: "Reminder tomorrow 8:00 AM", "Reminded 3:00 PM".
    internal static string Reminder(SavedMessage saved) =>
        saved.RemindAt is { } at ? " · Reminder " + ScheduledSendRows.When(at, DateTimeOffset.UtcNow)
        : saved.RemindedAt is { } done ? " · Reminded " + ScheduledSendRows.When(done, DateTimeOffset.UtcNow) : "";
    public string Preview => MessageText.PlainText(string.IsNullOrWhiteSpace(Saved.Message.Text)
        ? SavedMessages.AttachmentSummary(Saved) : MessageText.Markup(Saved.Message));
}

// Reading bookmarks never opens a conversation or emits a read receipt. Only the explicit
// Open conversation button leaves this local snapshot and follows the original provider route.
internal static class SavedMessagesDialog
{
    internal static async Task<SavedMessage?> ShowAsync(XamlRoot root, IReadOnlyCollection<string>? sourceChatIds = null)
    {
        var accounts = await App.Ports.SavedMessageAccountsAsync();
        var saved = (await App.Ports.SavedMessages.ListAsync(accounts.Values))
            .Where(item => accounts.TryGetValue(item.Chat.AccountId, out var scope) && scope == item.Scope &&
                (sourceChatIds is null || sourceChatIds.Contains(item.Chat.Id))).ToList();
        var view = new SavedMessagesView(saved, async selected =>
        {
            if (!await App.Ports.IsSavedMessageAccountCurrentAsync(selected)) return false;
            await App.Ports.SavedMessages.RemoveAsync(selected.Scope, selected.Chat.Id, selected.Message.Id);
            return true;
        }, async selected =>
        {
            if (!await App.Ports.IsSavedMessageAccountCurrentAsync(selected)) return null;
            await App.Ports.SavedMessages.SetReminderAsync(selected.Scope, selected.Chat, selected.Message, null);
            MessageLink.App.Services.AppLog.Write($"message-reminder cancelled id={ScheduledSends.Tag(selected.Message.ChatId + "\n" + selected.Message.Id)} from=saved");
            return await App.Ports.SavedMessages.GetAsync(selected.Scope, selected.Chat.Id, selected.Message.Id);
        });
        var dialog = Create(root, view, root.Size.Width, root.Size.Height);
        return await dialog.ShowAsync() == ContentDialogResult.Primary && view.Selected is { } chosen &&
            await App.Ports.IsSavedMessageAccountCurrentAsync(chosen) ? chosen : null;
    }

    internal static ContentDialog Create(XamlRoot root, SavedMessagesView view, double availableWidth, double availableHeight)
    {
        // ContentDialog caps its whole surface at 756px. Reserve its title, padding and command
        // area before sizing the scrollable content; a taller fixed Grid silently clips its footer.
        void Resize() => view.SetAvailableSize(Math.Min(availableWidth, root.Size.Width), Math.Min(availableHeight, root.Size.Height));
        Resize();
        var dialog = new ContentDialog { XamlRoot = root, Title = "Saved Messages", Content = view,
            PrimaryButtonText = "Open conversation", CloseButtonText = "Close", IsPrimaryButtonEnabled = false,
            DefaultButton = ContentDialogButton.Close };
        dialog.Resources["ContentDialogMaxWidth"] = 720d;
        view.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = view.Selected is not null;
        void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Resize();
        dialog.Opened += (_, _) => root.Changed += RootChanged;
        dialog.Closed += (_, _) => root.Changed -= RootChanged;
        return dialog;
    }
}

// The same native surface is exercised by the offline layout probe using in-memory snapshots.
internal sealed class SavedMessagesView : Grid
{
    private readonly List<SavedMessage> saved;
    private readonly Func<SavedMessage, Task<bool>> removeSaved;
    private readonly TextBox query = new() { PlaceholderText = "Search saved messages", MaxLength = 1000 };
    private readonly TextBlock status = SecondaryText();
    private readonly ListView list = new() { SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = false,
        HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly StackPanel details = new() { Spacing = 6, Visibility = Visibility.Collapsed };
    private readonly TextBlock heading = SecondaryText();
    private readonly TextBlock body = new() { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly TextBlock attachments = SecondaryText();
    private readonly TextBlock note = SecondaryText();
    private readonly Button copy = new() { Content = "Copy", IsEnabled = false };
    private readonly Button remove = new() { Content = "Unsave", IsEnabled = false };
    // Shown only for a message with a reminder still to come; the message stays saved.
    private readonly Button cancelReminder = new() { Content = "Cancel reminder", Visibility = Visibility.Collapsed };
    private readonly Func<SavedMessage, Task<SavedMessage?>>? endReminder;
    private bool removing;
    internal SavedMessage? Selected => (list.SelectedItem as SavedMessageRow)?.Saved;
    internal event EventHandler? SelectionChanged;

    // endReminder ends a reminder and returns the message as it is saved now; null when the account changed.
    internal SavedMessagesView(IEnumerable<SavedMessage> messages, Func<SavedMessage, Task<bool>> removeSaved,
        Func<SavedMessage, Task<SavedMessage?>>? endReminder = null)
    {
        saved = messages.ToList(); this.removeSaved = removeSaved; this.endReminder = endReminder;
        RowSpacing = 10;
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        attachments.IsTextSelectionEnabled = true;
        AutomationProperties.SetName(query, "Search saved messages");
        Children.Add(query);
        Grid.SetRow(status, 1); Children.Add(status);
        // Selection actions stay above the list, including when a long saved message is selected.
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(copy); actions.Children.Add(remove); actions.Children.Add(cancelReminder);
        Grid.SetRow(actions, 2); Children.Add(actions);
        cancelReminder.Click += async (_, _) => { if (Selected is { } selected) await EndReminderAsync(selected); };
        list.ItemTemplate = (DataTemplate)XamlReader.Load("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <StackPanel Spacing="4">
                <TextBlock Text="{Binding Title}" FontWeight="SemiBold" TextTrimming="CharacterEllipsis"/>
                <TextBlock Text="{Binding Preview}" TextWrapping="Wrap" MaxLines="2" TextTrimming="CharacterEllipsis"/>
                <TextBlock Text="{Binding Detail}" FontSize="12" TextWrapping="Wrap" Foreground="{ThemeResource TextFillColorSecondaryBrush}"/>
              </StackPanel>
            </DataTemplate>
            """);
        list.ItemContainerStyle = (Style)XamlReader.Load("""
            <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                   xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                   TargetType="ListViewItem" BasedOn="{StaticResource DefaultListViewItemStyle}">
              <Setter Property="HorizontalContentAlignment" Value="Stretch"/>
              <Setter Property="Padding" Value="12,10"/>
              <Setter Property="Margin" Value="0,0,0,6"/>
              <Setter Property="Background" Value="Transparent"/>
              <Setter Property="Template">
                <Setter.Value>
                  <ControlTemplate TargetType="ListViewItem">
                    <Grid Background="Transparent">
                      <VisualStateManager.VisualStateGroups>
                        <VisualStateGroup x:Name="CommonStates">
                          <VisualState x:Name="Normal"/>
                          <VisualState x:Name="PointerOver">
                            <VisualState.Setters><Setter Target="SavedRowSurface.Background" Value="{ThemeResource ListViewItemBackgroundPointerOver}"/></VisualState.Setters>
                          </VisualState>
                          <VisualState x:Name="Pressed">
                            <VisualState.Setters><Setter Target="SavedRowSurface.Background" Value="{ThemeResource ListViewItemBackgroundPressed}"/></VisualState.Setters>
                          </VisualState>
                          <VisualState x:Name="Selected">
                            <VisualState.Setters>
                              <Setter Target="SavedRowSurface.Background" Value="{ThemeResource ListViewItemBackgroundSelected}"/>
                              <Setter Target="SavedRowContent.Foreground" Value="{ThemeResource ListViewItemForegroundSelected}"/>
                              <Setter Target="SavedSelectionIndicator.Visibility" Value="Visible"/>
                            </VisualState.Setters>
                          </VisualState>
                          <VisualState x:Name="PointerOverSelected">
                            <VisualState.Setters>
                              <Setter Target="SavedRowSurface.Background" Value="{ThemeResource ListViewItemBackgroundSelectedPointerOver}"/>
                              <Setter Target="SavedRowContent.Foreground" Value="{ThemeResource ListViewItemForegroundSelected}"/>
                              <Setter Target="SavedSelectionIndicator.Visibility" Value="Visible"/>
                            </VisualState.Setters>
                          </VisualState>
                          <VisualState x:Name="PressedSelected">
                            <VisualState.Setters>
                              <Setter Target="SavedRowSurface.Background" Value="{ThemeResource ListViewItemBackgroundSelectedPressed}"/>
                              <Setter Target="SavedRowContent.Foreground" Value="{ThemeResource ListViewItemForegroundSelected}"/>
                              <Setter Target="SavedSelectionIndicator.Visibility" Value="Visible"/>
                            </VisualState.Setters>
                          </VisualState>
                        </VisualStateGroup>
                      </VisualStateManager.VisualStateGroups>
                      <Border x:Name="SavedRowSurface" CornerRadius="8" Padding="{TemplateBinding Padding}"
                              Background="{ThemeResource CardBackgroundFillColorDefaultBrush}" Control.IsTemplateFocusTarget="True">
                        <ContentPresenter x:Name="SavedRowContent" Content="{TemplateBinding Content}" ContentTemplate="{TemplateBinding ContentTemplate}"
                                          Foreground="{TemplateBinding Foreground}" HorizontalContentAlignment="Stretch" VerticalContentAlignment="Center"/>
                      </Border>
                      <Border x:Name="SavedSelectionIndicator" Width="3" Height="18" CornerRadius="1.5" Margin="2,0,0,0"
                              Background="{ThemeResource ListViewItemSelectionIndicatorBrush}" HorizontalAlignment="Left"
                              VerticalAlignment="Center" Visibility="Collapsed" IsHitTestVisible="False"/>
                    </Grid>
                  </ControlTemplate>
                </Setter.Value>
              </Setter>
            </Style>
            """);
        AutomationProperties.SetName(list, "Saved messages");
        Grid.SetRow(list, 3); Children.Add(list);
        details.Children.Add(heading); details.Children.Add(body); details.Children.Add(attachments);
        var detailScroll = new ScrollViewer { Content = details, MaxHeight = 120, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(detailScroll, 4); Children.Add(detailScroll);
        // Photos are kept full size beside the message (SavedPhotos); videos, files and recordings stay with the service.
        note.Text = "Saved with full-size copies of its photos. Other media stays in its source conversation.";
        Grid.SetRow(note, 5); Children.Add(note);
        list.SelectionChanged += (_, _) => UpdateSelection();
        list.ContainerContentChanging += (_, args) =>
        {
            args.ItemContainer.ContextFlyout = args.InRecycleQueue || args.Item is not SavedMessageRow row ? null : CreateMenu(row);
        };
        query.TextChanged += (_, _) => Refresh();
        copy.Click += (_, _) =>
        {
            if (Selected?.Message is not { Text: not null } message) return;
            try { var data = new DataPackage(); data.SetText(MessageText.PlainText(message)); Clipboard.SetContent(data); }
            catch { status.Text = "Could not copy this message. Try again."; }
        };
        remove.Click += async (_, _) => { if (Selected is { } selected) await RemoveAsync(selected); };
        Refresh();
    }

    internal void SetAvailableSize(double width, double height)
    {
        Width = Math.Clamp(Math.Min(width, 720) - 96, 240, 620);
        Height = Math.Clamp(Math.Min(height, 756) - 208, 220, 540);
    }

    // A ThemeResource stays scoped to the dialog's actual theme, including a theme changed
    // after construction. Looking up Application.Resources here freezes the application's ink.
    private static TextBlock SecondaryText() => (TextBlock)XamlReader.Load("""
        <TextBlock xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                   FontSize="12" TextWrapping="Wrap" Foreground="{ThemeResource TextFillColorSecondaryBrush}"/>
        """);

    private MenuFlyout CreateMenu(SavedMessageRow row)
    {
        var menu = new MenuFlyout();
        var unsave = new MenuFlyoutItem { Text = "Unsave", Icon = new SymbolIcon(Symbol.Remove) };
        unsave.Click += async (_, _) => await RemoveAsync(row.Saved);
        menu.Items.Add(unsave);
        if (endReminder is not null && row.Saved.RemindAt is not null)
        {
            var cancel = new MenuFlyoutItem { Text = "Cancel reminder" };
            cancel.Click += async (_, _) => await EndReminderAsync(row.Saved);
            menu.Items.Add(cancel);
        }
        return menu;
    }

    private async Task EndReminderAsync(SavedMessage selected)
    {
        if (removing || endReminder is null || !saved.Contains(selected)) return;
        removing = true; UpdateSelection();
        try
        {
            if (await endReminder(selected) is not { } now) { status.Text = "The account changed. Close and reopen Saved Messages."; return; }
            saved[saved.IndexOf(selected)] = now; Refresh();
            list.SelectedItem = (list.ItemsSource as SavedMessageRow[])?.FirstOrDefault(row => row.Saved == now);
        }
        catch { status.Text = "Could not cancel the reminder. Try again."; }
        finally { removing = false; UpdateSelection(); }
    }

    private void Refresh()
    {
        var selected = Selected;
        var rows = saved.Where(s => SavedMessages.Matches(s, query.Text)).Select(s => new SavedMessageRow(s)).ToArray();
        list.ItemsSource = rows;
        list.SelectedItem = rows.FirstOrDefault(row => row.Saved == selected);
        status.Text = rows.Length == 0 ? saved.Count == 0 ? "Use Save in a message's menu to keep it here. Saved items appear for accounts signed in on this PC."
            : "No saved messages match your search." : $"{rows.Length} saved {(rows.Length == 1 ? "message" : "messages")}";
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        var selected = Selected;
        remove.IsEnabled = !removing && selected is not null;
        cancelReminder.Visibility = endReminder is not null && selected?.RemindAt is not null ? Visibility.Visible : Visibility.Collapsed;
        cancelReminder.IsEnabled = !removing;
        copy.IsEnabled = !string.IsNullOrWhiteSpace(selected?.Message.Text);
        details.Visibility = selected is null ? Visibility.Collapsed : Visibility.Visible;
        heading.Text = selected is null ? "" : (selected.Message.IsOutgoing ? "You" : selected.Message.SenderName ?? selected.Chat.Title) +
            " · " + selected.Message.Timestamp.ToLocalTime().ToString("f");
        body.Text = selected is null ? "" : MessageText.PlainText(selected.Message);
        attachments.Text = selected is null ? "" : SavedMessages.AttachmentSummary(selected);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task RemoveAsync(SavedMessage selected)
    {
        if (removing || !saved.Contains(selected)) return;
        removing = true; remove.IsEnabled = false;
        try
        {
            if (!await removeSaved(selected)) { status.Text = "The account changed. Close and reopen Saved Messages."; return; }
            saved.Remove(selected); Refresh();
        }
        catch { status.Text = "Could not unsave this message. Try again."; }
        finally { removing = false; UpdateSelection(); }
    }

#if DEBUG
    internal ListView ProbeList => list;
    internal Button ProbeRemove => remove;
    internal Button ProbeCopy => copy;
    internal TextBox ProbeQuery => query;
    internal string ProbeStatus => status.Text;
    internal IReadOnlyList<TextBlock> ProbeSecondaryText => [status, heading, attachments, note];
#endif
}
