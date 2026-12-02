using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using MessageLink.App.Services;
using MessageLink.Presentation.Services;
using Windows.UI;

namespace MessageLink.App.Views;

// Settings → Appearance › Message colours. Each row is its own preview: an outgoing bubble in that service's colour, on the
// conversation's own surface, beside the control that changes it. A choice applies at once.
internal sealed class BubbleColoursView : UserControl
{
    internal const string Title = "Message colors";
    private const string AdjustedNote = "Adjusted slightly so text stays readable.";
    private static readonly (BubbleFamily Family, string Label)[] Families =
    [
        (BubbleFamily.GoogleRcs, "Google Messages · RCS"),
        (BubbleFamily.GoogleSms, "Google Messages · SMS and MMS"),
        (BubbleFamily.GoogleUnknown, "Google Messages · route unknown"),
        (BubbleFamily.Messenger, "Messenger"),
        (BubbleFamily.GoogleVoice, "Google Voice"),
        (BubbleFamily.Instagram, "Instagram"),
        (BubbleFamily.Hermes, "Hermes"),
    ];
    // A faint edge so a pale swatch still has a shape on a pale surface.
    private static Brush SwatchEdge() => new SolidColorBrush(Color.FromArgb(0x40, 0x80, 0x80, 0x80));

    private readonly List<(BubbleFamily Family, Border Bubble, Ellipse Chip, DropDownButton Choice)> rows = [];
    private readonly Border incoming;
    private readonly ToggleSwitch linked;
    private readonly Button reset;
    private readonly TextBlock note;
    private bool refreshing;

    public BubbleColoursView()
    {
        // No minimum width: the rows wrap and the colour buttons sit in an Auto column, so the content fits a narrow window
        // instead of being clipped on the right.
        var content = new StackPanel { Spacing = 14 };
        // The conversation's own surface, so a colour is judged against what it will actually sit on.
        var preview = (Border)XamlReader.Load("<Border xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' " +
            "CornerRadius='8' Padding='12' Background='{ThemeResource HistorySurfaceBrush}'/>");
        var list = new StackPanel { Spacing = 6 };
        incoming = Bubble("Messages you receive");
        incoming.HorizontalAlignment = HorizontalAlignment.Left;
        list.Children.Add(incoming);
        foreach (var (family, label) in Families)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            var bubble = Bubble(label);
            bubble.HorizontalAlignment = HorizontalAlignment.Right;
            var chip = new Ellipse { Width = 16, Height = 16, Stroke = SwatchEdge(), StrokeThickness = 1 };
            var choice = new DropDownButton { Content = chip, VerticalAlignment = VerticalAlignment.Center, Flyout = new Flyout() };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(choice, "Color for " + label);
            choice.Flyout.Opening += (_, _) => ((Flyout)choice.Flyout).Content = Choices(family, (Flyout)choice.Flyout);
            Grid.SetColumn(choice, 1);
            row.Children.Add(bubble); row.Children.Add(choice);
            list.Children.Add(row);
            rows.Add((family, bubble, chip, choice));
        }
        preview.Child = list;
        content.Children.Add(preview);

        var toggleRow = new Grid { ColumnSpacing = 12 };
        toggleRow.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        toggleRow.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        const string linkedHelp = "When off, your messages there are all muted blue.";
        var toggleText = new TextBlock { Text = "Use service colors in linked conversations", TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(toggleText, linkedHelp);
        linked = new ToggleSwitch { MinWidth = 0, Width = 44, HorizontalAlignment = HorizontalAlignment.Right, OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center };
        // The switch takes focus and the text does not, so the explanation is on the switch too, for keyboard focus and
        // for screen readers.
        ToolTipService.SetToolTip(linked, linkedHelp);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(linked, "Use service colors in linked conversations");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(linked, linkedHelp);
        linked.Toggled += (_, _) => { if (!refreshing) { AppPreferences.MergedServiceColours = linked.IsOn; Refresh(); } };
        Grid.SetColumn(linked, 1);
        toggleRow.Children.Add(toggleText); toggleRow.Children.Add(linked);
        content.Children.Add(toggleRow);

        // A grid rather than a horizontal stack, so a note longer than the space beside the button wraps.
        var footer = new Grid { ColumnSpacing = 12 };
        footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        note = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Opacity = .78 };
        reset = new Button { Content = "Reset to defaults", VerticalAlignment = VerticalAlignment.Center };
        reset.Click += (_, _) => { AppPreferences.ResetBubbleColours(); note.Text = ""; Refresh(); };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(note, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        Grid.SetColumn(note, 1);
        footer.Children.Add(reset); footer.Children.Add(note);
        content.Children.Add(footer);

        Content = content;
        ActualThemeChanged += (_, _) => Refresh();
        Loaded += (_, _) => Refresh();
    }

    private static Border Bubble(string text) => new()
    {
        CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 8, 14, 8),
        Child = new TextBlock { Text = text, FontSize = 14, TextWrapping = TextWrapping.Wrap },
    };

    // A preview keeps its chosen colour under high contrast, which ignores a requested theme, so its text is given the
    // fill's ink outright rather than left to the theme.
    private static void Paint(Border bubble, Color fill, BubbleGradient? gradient = null)
    {
        BubblePalette.Paint(bubble, fill, gradient);
        ((TextBlock)bubble.Child).Foreground = new SolidColorBrush(BubblePalette.Ink(fill));
    }

    private void Refresh()
    {
        refreshing = true;
        try
        {
            var dark = ActualTheme == ElementTheme.Dark;
            Paint(incoming, BubblePalette.Incoming(dark));
            foreach (var (family, bubble, chip, choice) in rows)
            {
                var fill = BubblePalette.Outgoing(family, dark);
                Paint(bubble, fill, BubblePalette.Gradient(family, dark));
                bubble.RequestedTheme = BubblePalette.ContentTheme(fill);
                chip.Fill = BubblePalette.Chip(fill, BubblePalette.Gradient(family, dark));
                ToolTipService.SetToolTip(choice, ChoiceName(family));
            }
            linked.IsOn = AppPreferences.MergedServiceColours;
            reset.IsEnabled = !AppPreferences.MergedServiceColours || BubbleColours.Families.Any(family => AppPreferences.BubbleColour(family) is not null);
            // High contrast draws every bubble in the system's own colours; these return when it is turned off.
            if (new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast) note.Text = "High contrast uses system colors instead.";
        }
        finally { refreshing = false; }
    }

#if DEBUG
    // What each preview drew, for the layout probe: the incoming one first, with no family.
    internal IReadOnlyList<(BubbleFamily? Family, Brush? Fill, ElementTheme Theme, Color? Ink)> ProbeRows()
    {
        static (BubbleFamily?, Brush?, ElementTheme, Color?) Read(BubbleFamily? family, Border bubble) =>
            (family, bubble.Background, bubble.RequestedTheme, (((TextBlock)bubble.Child).Foreground as SolidColorBrush)?.Color);
        return [Read(null, incoming), .. rows.Select(row => Read(row.Family, row.Bubble))];
    }

    // Whether every colour button lies inside the content, which a clipped dialog would cut off on the right.
    internal bool ProbeFits() =>
        rows.All(row => row.Choice.TransformToVisual(this).TransformPoint(new(row.Choice.ActualWidth, 0)).X <= ActualWidth + .5);
#endif

    private static string ChoiceName(BubbleFamily family)
    {
        var choice = AppPreferences.BubbleColour(family);
        if (BubbleColours.TryParseCustom(choice, out _)) return "Custom color";
        var swatch = BubbleColours.Swatch(choice) ?? BubbleColours.Swatch(BubbleColours.DefaultSwatch(family))!;
        return swatch.Id == BubbleColours.DefaultSwatch(family) ? swatch.Name + " (default)" : swatch.Name;
    }

    // Built each time the flyout opens, so it shows the current choice in the current theme.
    private FrameworkElement Choices(BubbleFamily family, Flyout flyout)
    {
        var dark = ActualTheme == ElementTheme.Dark;
        var chosen = AppPreferences.BubbleColour(family);
        var custom = BubbleColours.TryParseCustom(chosen, out _);
        var selected = custom ? null : BubbleColours.Swatch(chosen)?.Id ?? BubbleColours.DefaultSwatch(family);
        var panel = new StackPanel { Spacing = 10 };
        var grid = new Grid { ColumnSpacing = 4, RowSpacing = 4 };
        const int columns = 6;
        for (var c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        for (var r = 0; r < (BubbleColours.Swatches.Count + columns - 1) / columns; r++) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        for (var i = 0; i < BubbleColours.Swatches.Count; i++)
        {
            var swatch = BubbleColours.Swatches[i];
            var fill = BubblePalette.ToColor(swatch.For(dark));
            var face = new Grid { Width = 28, Height = 28 };
            face.Children.Add(new Ellipse { Fill = BubblePalette.Chip(fill, BubbleColours.Fade(swatch.For(dark), dark)), Stroke = SwatchEdge(), StrokeThickness = 1 });
            if (swatch.Id == selected)
                face.Children.Add(new FontIcon { Glyph = ((char)0xE73E).ToString(), FontSize = 14, Foreground = new SolidColorBrush(BubblePalette.Ink(fill)) });
            var name = swatch.Id == BubbleColours.DefaultSwatch(family) ? swatch.Name + " (default)" : swatch.Name;
            var button = new Button { Content = face, Padding = new Thickness(2), MinWidth = 0, MinHeight = 0, CornerRadius = new CornerRadius(16),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0) };
            ToolTipService.SetToolTip(button, name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, swatch.Id == selected ? name + ", selected" : name);
            button.Click += (_, _) => { AppPreferences.SetBubbleColour(family, swatch.Id); note.Text = ""; flyout.Hide(); Refresh(); };
            Grid.SetColumn(button, i % columns); Grid.SetRow(button, i / columns);
            grid.Children.Add(button);
        }
        panel.Children.Add(grid);

        // The colour picker is built only when asked for; most visits pick a swatch.
        var more = new Button { Content = custom ? "Custom color (in use)" : "Custom color", HorizontalAlignment = HorizontalAlignment.Stretch };
        more.Click += (_, _) => { panel.Children.Remove(more); panel.Children.Add(CustomChoice(family, flyout, dark)); };
        panel.Children.Add(more);
        return panel;
    }

    // A custom colour, with the text it will carry shown live. One that cannot carry readable text is moved to the
    // nearest one that can, and the sample shows the moved colour rather than the one picked.
    private StackPanel CustomChoice(BubbleFamily family, Flyout flyout, bool dark)
    {
        var customPanel = new StackPanel { Spacing = 8 };
        var start = BubblePalette.Outgoing(family, dark);
        var picker = new ColorPicker
        {
            Color = start, IsAlphaEnabled = false, IsMoreButtonVisible = false, IsColorChannelTextInputVisible = false,
            IsHexInputVisible = true, ColorSpectrumShape = ColorSpectrumShape.Box,
        };
        var sample = Bubble("Sample message");
        sample.HorizontalAlignment = HorizontalAlignment.Right;
        var sampleNote = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Opacity = .78 };
        void ShowSample(Color colour)
        {
            var (readable, adjusted) = BubbleColours.Readable(BubblePalette.ToRgba(colour));
            var fill = BubblePalette.ToColor(readable);
            Paint(sample, fill);
            sample.RequestedTheme = BubblePalette.ContentTheme(fill);
            sampleNote.Text = adjusted ? AdjustedNote : "";
            sampleNote.Visibility = adjusted ? Visibility.Visible : Visibility.Collapsed;
        }
        picker.ColorChanged += (_, args) => ShowSample(args.NewColor);
        ShowSample(start);
        var use = new Button { Content = "Use this color" };
        if (ThemeResources.FindStyle("AccentButtonStyle") is { } style) use.Style = style;
        use.Click += (_, _) =>
        {
            var (readable, adjusted) = BubbleColours.Readable(BubblePalette.ToRgba(picker.Color));
            AppPreferences.SetBubbleColour(family, BubbleColours.Hex(readable), adjusted);
            note.Text = adjusted ? AdjustedNote : "";
            flyout.Hide(); Refresh();
        };
        customPanel.Children.Add(picker); customPanel.Children.Add(sample); customPanel.Children.Add(sampleNote); customPanel.Children.Add(use);
        // The button that opened this is gone, so focus moves to what replaced it rather than out of the flyout.
        customPanel.Loaded += (_, _) => picker.Focus(FocusState.Programmatic);
        return customPanel;
    }
}
