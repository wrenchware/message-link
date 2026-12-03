using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

// The choices Send later and Remind me share: a few moments worked out from the clock (LaterTimes), and a date and a time
// picked in a small dialog. Nothing is kept or sent here; the caller does that with the moment chosen.
internal static class LaterPicker
{
    // The quick choices, each labelled by prefix ("Send in 1 hour", or "In 1 hour" inside Remind me), then Choose a time.
    internal static void AddChoices(IList<MenuFlyoutItemBase> items, string prefix, Func<DateTimeOffset, Task> chosen, Func<Task<DateTimeOffset?>> pick)
    {
        const string Custom = "Choose a time…";
        foreach (var preset in LaterTimes.Presets(DateTimeOffset.Now))
        {
            var item = new MenuFlyoutItem { Text = Label(prefix, preset.Label) };
            ToolTipService.SetToolTip(item, preset.At.ToLocalTime().ToString("f"));
            var at = preset.At;
            item.Click += async (_, _) => await chosen(at);
            items.Add(item);
        }
        var custom = new MenuFlyoutItem { Text = Custom, Icon = new FontIcon { Glyph = ((char)0xE787).ToString() } };
        custom.Click += async (_, _) => { if (await pick() is { } at) await chosen(at); };
        items.Add(custom);
    }

    private static string Label(string prefix, string label) =>
        prefix.Length == 0 ? label : prefix + " " + char.ToLowerInvariant(label[0]) + label[1..];

    // A date and a time; the primary button stays disabled until they make a moment still to come. show is the caller's
    // own dialog wrapper, so the view counts the dialog as open while it is.
    internal static async Task<DateTimeOffset?> PickAsync(XamlRoot root, string title, string primary, Func<ContentDialog, Task<ContentDialogResult>> show)
    {
        var now = DateTimeOffset.Now;
        var start = now.AddHours(1);
        var date = new CalendarDatePicker { Date = start.Date, MinDate = now.Date, Header = "Date", HorizontalAlignment = HorizontalAlignment.Stretch };
        var time = new TimePicker { Time = new TimeSpan(start.Hour, 0, 0), MinuteIncrement = 5, Header = "Time", HorizontalAlignment = HorizontalAlignment.Stretch };
        var note = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        note.Text = "Choose a time that hasn't passed yet.";
        var content = new StackPanel { Spacing = 12, MinWidth = 280 };
        content.Children.Add(date); content.Children.Add(time); content.Children.Add(note);
        var dialog = new ContentDialog { XamlRoot = root, Title = title, Content = content, PrimaryButtonText = primary,
            CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };
        DateTimeOffset? Chosen() => date.Date is { } day ? LaterTimes.Picked(day.Date, time.Time, DateTimeOffset.Now) : null;
        void Update()
        {
            var ok = Chosen() is not null;
            dialog.IsPrimaryButtonEnabled = ok;
            note.Visibility = ok || date.Date is null ? Visibility.Collapsed : Visibility.Visible;
        }
        date.DateChanged += (_, _) => Update();
        time.TimeChanged += (_, _) => Update();
        Update();
        if (await show(dialog) != ContentDialogResult.Primary) return null;
        return Chosen();
    }
}
