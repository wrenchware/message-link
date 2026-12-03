using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using MessageLink.App.Services;
using MessageLink.Client;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Repeats (protocol 31): a prompt a Hermes thread is sent on chosen days at one time, which the server keeps and fires in its own time zone. Offered
// only in a Hermes thread on a host that keeps them (ServerLimits.Repeats): Send later's menu has Repeat…, and the thread's repeats sit over the
// composer with Cancel. The rows are the server's; a create or a cancel is asked once, never again, and an answer lost on the way is said as such.
public sealed partial class ConversationView
{
    private IReadOnlyList<RepeatingSend> repeatsShown = [];
    private int repeatsRevision;

    private void InitializeRepeats()
    {
        History.ActiveChatChanged += RepeatsChatChanged;
        OnClose(() => History.ActiveChatChanged -= RepeatsChatChanged);
        if (App.Ports.RepeatRows is { } rows)
        {
            rows.RowsChanged += RepeatRowsChanged;
            OnClose(() => rows.RowsChanged -= RepeatRowsChanged);
        }
    }

    private void RepeatsChatChanged(object? sender, string? chatId) => _ = ShowRepeatsAsync();
    private void RepeatRowsChanged(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() => _ = ShowRepeatsAsync());

    // The thread repeats may be made for: a Hermes thread, on a server that keeps them.
    private string? RepeatChatId() =>
        App.Ports.RepeatRows is not null && History.ActiveChatId is { } id && RepeatServerLink.Offers(id, App.Ports.ServerLimits) ? id : null;

    private async Task ShowRepeatsAsync()
    {
        var revision = ++repeatsRevision;
        var chat = RepeatChatId();
        IReadOnlyList<RepeatingSend> repeats = [];
        if (chat is not null && App.Ports.RepeatRows is { } rows)
        {
            try { repeats = await rows.ReadAsync(chat); }
            catch (Exception failure) { AppLog.Write($"repeats read error={failure.GetType().Name}"); }
        }
        if (closed || revision != repeatsRevision) return;
        repeatsShown = repeats;
        RepeatStrip.Children.Clear();
        foreach (var repeat in repeats) RepeatStrip.Children.Add(RepeatRow(repeat));
        RepeatStrip.Visibility = repeats.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private FrameworkElement RepeatRow(RepeatingSend repeat)
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var secondary = ThemeResources.Brush("TextFillColorSecondaryBrush");
        grid.Children.Add(new FontIcon { Glyph = "", FontSize = 14, Foreground = secondary, VerticalAlignment = VerticalAlignment.Center });
        var words = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        var described = HermesThreads.Describe(repeat);
        words.Children.Add(new TextBlock { Text = described, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
        if (HermesThreads.LastText(repeat) is { } last) words.Children.Add(new TextBlock { Text = last, FontSize = 12, Foreground = secondary });
        Grid.SetColumn(words, 1);
        grid.Children.Add(words);
        var cancel = new Button { Content = "Cancel", FontSize = 12, Padding = new Thickness(10, 3, 10, 4), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(cancel, "Cancel repeat: " + described);
        cancel.Click += async (_, _) => await CancelRepeatAsync(repeat, cancel);
        Grid.SetColumn(cancel, 2);
        grid.Children.Add(cancel);
        var row = new Border { Padding = new Thickness(10, 6, 8, 6), CornerRadius = new CornerRadius(6), Child = grid,
            Background = ThemeResources.Brush("SubtleFillColorSecondaryBrush") };
        ToolTipService.SetToolTip(row, repeat.Text);
        AutomationProperties.SetName(row, "Repeat: " + described);
        return row;
    }

    private async Task CancelRepeatAsync(RepeatingSend repeat, Button button)
    {
        if (closed) return;
        button.IsEnabled = false;
        var (problem, _) = await RepeatCommandAsync(rows => rows.CancelAsync(repeat.Id));
        if (closed) return;
        if (problem is not null) { ShowScheduledNotice(problem); button.IsEnabled = true; return; }
        AppLog.Write("repeat cancel outcome=done");
        await ShowRepeatsAsync();
    }

    private const string RepeatsUnsupported = "This server can't repeat prompts.";

    // A sentence for what went wrong, or null once the server said done; Unknown when the outcome is not known, which is never asked again (RepeatServerLink).
    private static async Task<(string? Problem, bool Unknown)> RepeatCommandAsync(Func<RepeatServerLink, Task<RepeatResult>> call)
    {
        if (App.Ports.RepeatRows is not { } rows) return (RepeatsUnsupported, false);
        var result = await call(rows);
        if (result.Outcome is not RepeatOutcome.Done) AppLog.Write($"repeat command outcome={result.Outcome.ToString().ToLowerInvariant()}");
        return result.Outcome switch
        {
            RepeatOutcome.Done => (null, false),
            RepeatOutcome.Refused => (result.Message ?? "The server didn't make that change.", false),
            RepeatOutcome.Offline => ("Message Link isn't connected to its server, so nothing was changed. Try again once it is.", false),
            RepeatOutcome.Unsupported => (RepeatsUnsupported, false),
            _ => ("The connection to the server was lost before it answered. Check this conversation's repeats before trying again.", true),
        };
    }

    private void AddRepeatChoice(MenuFlyout menu)
    {
        if (RepeatChatId() is not { } chat) return;
        menu.Items.Add(new MenuFlyoutSeparator());
        var item = new MenuFlyoutItem { Text = "Repeat…", Icon = new FontIcon { Glyph = "" } };
        ToolTipService.SetToolTip(item, "Send a prompt on the days and at the time you choose");
        item.Click += async (_, _) => await ShowRepeatDialogAsync(chat);
        menu.Items.Add(item);
    }

    private async Task ShowRepeatDialogAsync(string chatId)
    {
        if (closed || dialogOpen || XamlRoot is null) return;
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        var days = new ComboBox { Header = "Days", HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = new[] { "Every day", "Weekdays", "Weekends", "Choose days" }, SelectedIndex = 0 };
        var week = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Visibility = Visibility.Collapsed };
        var dayButtons = new List<(DayOfWeek Day, ToggleButton Button)>();
        for (var i = 0; i < 7; i++)
        {
            var day = (DayOfWeek)(((int)culture.DateTimeFormat.FirstDayOfWeek + i) % 7);
            var button = new ToggleButton { Content = culture.DateTimeFormat.GetShortestDayName(day), MinWidth = 40, Padding = new Thickness(6, 4, 6, 5) };
            AutomationProperties.SetName(button, culture.DateTimeFormat.GetDayName(day));
            dayButtons.Add((day, button));
            week.Children.Add(button);
        }
        days.SelectionChanged += (_, _) => week.Visibility = days.SelectedIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
        var time = new TimePicker { Header = "Time", Time = new TimeSpan(7, 0, 0), MinuteIncrement = 5, HorizontalAlignment = HorizontalAlignment.Stretch };
        var zone = new TextBlock { Text = "The time is your server's local time.", FontSize = 12, TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeResources.Brush("TextFillColorSecondaryBrush") };
        var prompt = new TextBox { Header = "Prompt", Text = Composer.Text.Trim(), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxLength = HermesThreads.MaxPromptLength,
            Height = 104, PlaceholderText = "What Hermes is asked each time" };
        var problem = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
            Foreground = ThemeResources.Brush("SystemFillColorCriticalBrush") };
        AutomationProperties.SetLiveSetting(problem, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        var content = new StackPanel { Spacing = 12, MinWidth = 300 };
        foreach (var part in new UIElement[] { days, week, time, zone, prompt, problem }) content.Children.Add(part);
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "Repeat", Content = content, PrimaryButtonText = "Create", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary };
        int Mask() => days.SelectedIndex switch
        {
            0 => RepeatRule.Everyday,
            1 => RepeatRule.Weekdays,
            2 => RepeatRule.Weekends,
            _ => HermesThreads.Days(dayButtons.Where(pair => pair.Button.IsChecked == true).Select(pair => pair.Day)),
        };
        string? created = null, unknown = null;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try
            {
                void Say(string sentence) { problem.Text = sentence; problem.Visibility = Visibility.Visible; args.Cancel = true; }
                var text = prompt.Text.Trim();
                var mask = Mask();
                if (HermesThreads.Problem(text, mask, repeatsShown.Count) is { } refused) { Say(refused); return; }
                dialog.IsPrimaryButtonEnabled = false;
                var minute = (int)time.Time.TotalMinutes;
                var (failed, lost) = await RepeatCommandAsync(rows => rows.CreateAsync(chatId, text, mask, minute));
                dialog.IsPrimaryButtonEnabled = true;
                // An answer lost on the way closes the dialog: pressing Create again could make a second repeat.
                if (lost) { unknown = failed; return; }
                if (failed is not null) { Say(failed); return; }
                created = text;
                AppLog.Write("repeat create outcome=done");
            }
            finally { deferral.Complete(); }
        };
        try { await ShowDialogAsync(dialog); }
        catch (Exception failure) { AppLog.Write($"repeat dialog failed error={failure.GetType().Name}"); return; }
        if (closed) return;
        if (unknown is not null) ShowScheduledNotice(unknown);
        // The prompt came from the box: once it repeats, it no longer waits there to be sent.
        if (created is not null && Composer.Text.Trim() == created) Composer.Text = "";
        await ShowRepeatsAsync();
    }
}
