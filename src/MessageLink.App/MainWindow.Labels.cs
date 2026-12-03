using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using MessageLink.App.Services;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// The user's own labels: the chat menu's Labels submenu, making and managing them, and filtering the list.
// Labels are local to this PC and the signed-in profile, like Pin; with no profile they are not offered at all.
public sealed partial class MainWindow
{
    private LabelStore Labels => App.Ports.Labels;
    private static readonly string LabelGlyph = ((char)0xE8EC).ToString(), LabelDotGlyph = ((char)0xEA3B).ToString(),
        LabelDeleteGlyph = ((char)0xE74D).ToString();
    private readonly Windows.UI.ViewManagement.AccessibilitySettings labelAccessibility = new();

    // A label's colour as a dot, in the ink of the menu's theme: the ink is the strong half of the pair in both themes.
    // High contrast keeps the system's colours, as the pills do there.
    private Brush? LabelInk(string color, XamlRoot root)
    {
        if (labelAccessibility.HighContrast) return null;
        var colour = LabelColors.Get(color);
        var ink = (root.Content as FrameworkElement)?.ActualTheme == ElementTheme.Dark ? colour.DarkInk : colour.LightInk;
        return new SolidColorBrush(Windows.UI.Color.FromArgb(255, ink.R, ink.G, ink.B));
    }
    private FontIcon LabelDot(string color, XamlRoot root)
    {
        var dot = new FontIcon { Glyph = LabelDotGlyph };
        if (LabelInk(color, root) is { } ink) dot.Foreground = ink;
        return dot;
    }

    /// <summary>
    /// The chat menu's Labels submenu: a check per label that puts it on or takes it off, then New label and, once
    /// there are labels, Manage labels. Null with no profile, because there is nowhere to keep a label.
    /// </summary>
    private MenuFlyoutSubItem? LabelsMenuItem(ChatSummary chat, XamlRoot dialogRoot)
    {
        if (!Labels.IsAvailable) return null;
        // Labels are kept against the row a conversation is listed as, so a merged conversation's are the merged row's.
        var shown = Merges.DisplayId(chat.Id);
        var menu = new MenuFlyoutSubItem { Text = "Labels", Icon = new FontIcon { Glyph = LabelGlyph }, IsEnabled = !ChatBusy };
        foreach (var label in Labels.Labels)
        {
            var item = new ToggleMenuFlyoutItem { Text = label.Name, IsChecked = Labels.Has(shown, label.Id), Icon = LabelDot(label.Color, dialogRoot) };
            item.Click += (_, _) => SetLabel(shown, label.Id, item.IsChecked);
            menu.Items.Add(item);
        }
        if (menu.Items.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        var create = new MenuFlyoutItem { Text = "New label…" };
        create.Click += async (_, _) => await NewLabelAsync(dialogRoot, shown);
        menu.Items.Add(create);
        if (Labels.Count > 0)
        {
            var manage = new MenuFlyoutItem { Text = "Manage labels…" };
            manage.Click += async (_, _) => await ManageLabelsAsync(dialogRoot);
            menu.Items.Add(manage);
        }
        return menu;
    }

    private bool SetLabel(string shown, string labelId, bool on)
    {
        try { if (Labels.Set(shown, labelId, on)) LabelsChanged(on ? "add" : "remove"); return true; }
        catch (Exception failure) { ShowChatListNotice(LabelStore.FailureWords(failure, "Could not change this conversation's labels. Try again.")); return false; }
    }

    // Narrows the list to one label, or back to every conversation with null.
    private void SetLabelFilter(string? labelId)
    {
        Chats.LabelFilter = labelId;
        AppLog.Write($"chat list label filter on={Chats.HasLabelFilter} definitions={Labels.Count}");
    }

    // Commands' "Show label": the narrowed list on screen, where the filter button says it is narrowed. Archived and
    // Spam have no filter button, so the list goes back to the inbox first; a narrow window showing a conversation
    // has no list on screen, so it goes back to the list, as choosing a view does.
    private void ShowLabel(string labelId)
    {
        ShowSettings(false);
        if (Chats.Scope is InboxScope.Archived or InboxScope.Spam) Chats.Scope = InboxScope.Inbox;
        SetLabelFilter(labelId);
        showingConversation = false; UpdateLayoutMode();
    }

    // Every change to labels ends here: the list shows it, the filter button reflects it, and the log records counts
    // only — never a name. The write is already under way; a failure is said rather than swallowed, because the change
    // on screen would otherwise quietly not be there after a restart.
    private async void LabelsChanged(string change)
    {
        if (closed) return;
        Chats.ApplyLabels();
        UpdateScopePills();
        AppLog.Write($"labels change={change} definitions={Labels.Count} assignments={Labels.AssignmentCount}");
        try { await Labels.LastSave; }
        catch (Exception) { if (!closed) ShowChatListNotice("Could not save the label change. Try again."); }
    }

    // Label changes are written behind them, so leaving waits a moment for the last write: a label made just before
    // quitting would otherwise be gone at the next start. A failed write was already said by LabelsChanged, and one
    // that hangs must not keep the app from closing.
    private async Task FlushLabelsAsync()
    {
        var last = Labels.LastSave;
        if (last.IsCompleted) return;
        string outcome;
        try { await last.WaitAsync(TimeSpan.FromSeconds(3)); outcome = "saved"; }
        catch (TimeoutException) { outcome = "timeout"; }
        catch (Exception) { outcome = "failed"; }
        AppLog.Write($"labels flush on leave outcome={outcome}");
    }

    // A change from Manage labels, which runs from a click or a key where nothing else would catch what it throws. False when it threw (and was said).
    private bool ManageLabel(Func<bool> change)
    {
        try { return change(); }
        catch (Exception failure) { ShowChatListNotice(LabelStore.FailureWords(failure, "Could not change labels. Try again.")); return false; }
    }

    // The labels changed without this window asking (one undone, let go, or another device's): the list draws them, unless it already has.
    private void InitializeLabelChanges() => Labels.Changed += (_, _) => DispatcherQueue.TryEnqueue(() =>
    {
        if (closed) return;
        if (Chats.ApplyLabelsIfChanged()) UpdateScopePills();
    });

    // A merge, an unmerge or a delete has already happened by the time labels follow it, so a failure here must not
    // be reported as that action failing.
    private void TransferLabels(Func<bool> transfer, string change)
    {
        try { if (transfer()) LabelsChanged(change); }
        catch (Exception) { ShowChatListNotice("Could not move this conversation's labels. Check them in its Labels menu."); }
    }

    /// <summary>A row of colour swatches, one selected. Picking one reports its key.</summary>
    private GridView LabelColorPicker(string selected, XamlRoot root, Action<string> picked)
    {
        var grid = new GridView { SelectionMode = ListViewSelectionMode.Single, Padding = new Thickness(0) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(grid, "Color");
        foreach (var colour in LabelColors.Colors)
        {
            var dot = new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Background = LabelInk(colour.Key, root) };
            if (dot.Background is null)
            {
                // High contrast: an outline in the system's text colour, the colour's name said by the tooltip and reader.
                dot.BorderThickness = new Thickness(2);
                dot.BorderBrush = ThemeResources.Brush("TextFillColorPrimaryBrush");
            }
            var item = new GridViewItem { Content = dot, Tag = colour.Key, MinWidth = 36, MinHeight = 36 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, colour.Name);
            ToolTipService.SetToolTip(item, colour.Name);
            grid.Items.Add(item);
            if (colour.Key == selected) grid.SelectedItem = item;
        }
        grid.SelectionChanged += (_, _) => { if (grid.SelectedItem is GridViewItem { Tag: string key }) picked(key); };
        return grid;
    }

    /// <summary>
    /// Makes a label: a name and a colour. Made from a conversation's menu, it goes on that conversation at once,
    /// which is what making it from there was for.
    /// </summary>
    private async Task NewLabelAsync(XamlRoot root, string? applyTo)
    {
        if (dialogOpen || closed || !Labels.IsAvailable) return;
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        try
        {
            var color = Labels.NextColor();
            var name = new TextBox { Header = "Name", MaxLength = LabelBook.MaxNameLength };
            var taken = new TextBlock { Text = "A label with this name already exists.", FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeResources.Brush("SystemFillColorCriticalBrush"), Visibility = Visibility.Collapsed };
            var preview = new LabelPill { HorizontalAlignment = HorizontalAlignment.Left };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(preview, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            var content = new StackPanel { Spacing = 8, MinWidth = 300, MaxWidth = 400 };
            content.Children.Add(name);
            content.Children.Add(taken);
            content.Children.Add(new TextBlock { Text = "Color", Margin = new Thickness(0, 4, 0, 0) });
            var dialog = new ContentDialog { XamlRoot = root, Title = "New label", Content = content, PrimaryButtonText = "Create",
                CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary, IsPrimaryButtonEnabled = false };
            void Validate()
            {
                var clean = LabelBook.CleanName(name.Text);
                var duplicate = clean is not null && Labels.NameTaken(clean);
                taken.Visibility = duplicate ? Visibility.Visible : Visibility.Collapsed;
                dialog.IsPrimaryButtonEnabled = clean is not null && !duplicate;
                preview.Chip = new(clean ?? "Label", color);
            }
            content.Children.Add(LabelColorPicker(color, root, key => { color = key; Validate(); }));
            content.Children.Add(preview);
            name.TextChanged += (_, _) => Validate();
            dialog.Opened += (_, _) => name.Focus(FocusState.Programmatic);
            Validate();
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed) return;
            if (!Labels.IsAvailable || LabelBook.CleanName(name.Text) is null || Labels.NameTaken(name.Text)) return;
            Labels.Create(name.Text, color, applyTo);
            LabelsChanged(applyTo is null ? "create" : "create-applied");
        }
        catch (Exception failure) { ShowChatListNotice(LabelStore.FailureWords(failure, "Could not make this label. Try again.")); }
        finally { lease.Dispose(); }
    }

    /// <summary>
    /// Renames, recolours and deletes labels. Each change takes effect as it is made, so there is only Done; a name
    /// that is empty or already used goes back to what it was. Deleting asks first, beside the button, and says how
    /// many conversations lose the label, because a second dialog cannot open over this one.
    /// </summary>
    private async Task ManageLabelsAsync(XamlRoot root)
    {
        if (dialogOpen || closed || !Labels.IsAvailable) return;
        using var lease = Dialogs.TryTake(this);
        if (lease is null) return;
        try
        {
            var rows = new StackPanel { Spacing = 6 };
            var none = new TextBlock { Text = "No labels yet.", Foreground = ThemeResources.Brush("TextFillColorSecondaryBrush") };
            var renames = new List<Action>();
            void Empty() => none.Visibility = rows.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var label in Labels.Labels) rows.Children.Add(ManageLabelRow(label, root, rows, renames, Empty));
            Empty();
            var content = new StackPanel { Spacing = 8, MinWidth = 320, MaxWidth = 420 };
            content.Children.Add(none);
            content.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 360, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
            var dialog = new ContentDialog { XamlRoot = root, Title = "Manage labels", Content = content, CloseButtonText = "Done", DefaultButton = ContentDialogButton.Close };
            // Esc closes without moving focus, so a name still being typed is kept here rather than on losing focus.
            dialog.Closing += (_, _) => { foreach (var rename in renames) rename(); };
            await dialog.ShowAsync();
        }
        catch (Exception) { ShowChatListNotice("Could not change labels. Try again."); }
        finally { lease.Dispose(); }
    }

    private Grid ManageLabelRow(Label label, XamlRoot root, StackPanel rows, List<Action> renames, Action empty)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });

        var swatch = new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(8) };
        var recolour = new Button { Content = swatch, Padding = new Thickness(8), VerticalAlignment = VerticalAlignment.Center };
        var name = new TextBox { Text = label.Name, MaxLength = LabelBook.MaxNameLength, VerticalAlignment = VerticalAlignment.Center };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(name, "Label name");
        var delete = new Button { Content = new FontIcon { Glyph = LabelDeleteGlyph, FontSize = 14 }, Padding = new Thickness(8), VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(delete, "Delete label");

        // A screen reader reaches the colour button before the name box, so both buttons say which label they are for,
        // by its name as it is now: after a rename as well as when the dialog opened.
        void Describe()
        {
            var current = Labels.Find(label.Id) ?? label;
            var colour = LabelColors.Get(current.Color);
            swatch.Background = LabelInk(colour.Key, root);
            if (swatch.Background is null) { swatch.BorderThickness = new Thickness(2); swatch.BorderBrush = ThemeResources.Brush("TextFillColorPrimaryBrush"); }
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(recolour, $"Color of {current.Name}, {colour.Name}");
            ToolTipService.SetToolTip(recolour, $"Color: {colour.Name}");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(delete, $"Delete {current.Name}");
        }
        Describe();

        // Colour: the swatch opens the same picker New label uses, and a pick applies at once and closes it. Arrow keys
        // only move between swatches here and Space or a click picks, so reaching a colour three along does not apply
        // the two before it on the way.
        var picker = new Flyout();
        picker.Opening += (_, _) =>
        {
            var grid = LabelColorPicker(Labels.Find(label.Id)?.Color ?? label.Color, root, key =>
            {
                picker.Hide();
                if (ManageLabel(() => Labels.Recolor(label.Id, key))) { Describe(); LabelsChanged("recolor"); }
            });
            grid.SingleSelectionFollowsFocus = false;
            picker.Content = grid;
        };
        recolour.Flyout = picker;
        row.Children.Add(recolour);

        // Name: kept when the box is left, on Enter, and when the dialog closes.
        void Rename()
        {
            if (Labels.Find(label.Id) is not { } current) return;
            if (ManageLabel(() => Labels.Rename(label.Id, name.Text))) { Describe(); LabelsChanged("rename"); }
            else name.Text = Labels.Find(label.Id)?.Name ?? current.Name;
        }
        name.LostFocus += (_, _) => Rename();
        name.KeyDown += (_, key) => { if (key.Key == Windows.System.VirtualKey.Enter) { key.Handled = true; Rename(); } };
        renames.Add(Rename);
        Grid.SetColumn(name, 1);
        row.Children.Add(name);

        // Delete: confirmed in a flyout beside the button, which counts the conversations as it opens.
        var question = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 260 };
        var confirm = new Button { Content = "Delete", HorizontalAlignment = HorizontalAlignment.Right };
        var confirmation = new StackPanel { Spacing = 12 };
        confirmation.Children.Add(question); confirmation.Children.Add(confirm);
        var ask = new Flyout { Content = confirmation };
        ask.Opening += (_, _) => question.Text = LabelStore.DeleteQuestion(Labels.Find(label.Id)?.Name ?? label.Name, Labels.CountUsing(label.Id));
        confirm.Click += (_, _) =>
        {
            ask.Hide();
            if (!ManageLabel(() => { Labels.Delete(label.Id); return true; })) return;
            renames.Remove(Rename);
            rows.Children.Remove(row);
            empty();
            LabelsChanged("delete");
        };
        delete.Flyout = ask;
        Grid.SetColumn(delete, 2);
        row.Children.Add(delete);
        return row;
    }
}
