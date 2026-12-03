#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace MessageLink.App;

// Debug only: try text-colour sets on the dark theme while looking at the sample preview (Run-DevBuild.ps1 -Preview -Colours,
// which passes --colour-picker). It recolours the shared text brushes in App.xaml's dark dictionary in place, so every
// view that uses them repaints at once; nothing is saved, and the next launch is back to what App.xaml says. Backgrounds
// are a real setting (Settings → Appearance → Background).
internal sealed partial class ColourPickerWindow : Window
{
    public static bool Requested => Environment.GetCommandLineArgs().Contains("--colour-picker");

    private sealed record Role(string Key, string Label);
    private sealed record Preset(string Name, string Note, Color Tint, byte[] Alpha);

    private static readonly Role[] Roles =
    [
        new("MessageTextBrush", "Message text"),
        new("NameTextBrush", "Names and conversation title"),
        new("PreviewTextBrush", "Previews and quotes"),
        new("ChromeTextBrush", "Messages / Services filters"),
        new("MetadataTextBrush", "Phone, RCS, receipts, row icons"),
        new("TimestampTextBrush", "Timestamps and day labels"),
        new("BadgeTextBrush", "Pinned and label badges"),
        new("PlaceholderTextBrush", "Composer and search placeholders"),
        new("ChromeIconBrush", "Toolbar and menu icons"),
    ];

    private static readonly Color White = Color.FromArgb(255, 255, 255, 255);
    // Opacity of the tint per role, in Roles order. Alpha over whichever dark background is chosen,
    // the way the Fluent text levels are built, so one value reads alike on every one.
    private static readonly Preset[] Presets =
    [
        new("Before", "The earlier colours (row timestamps; bubble times dimmer)", White, [0xFF, 0xFF, 0xC5, 0xFF, 0xC5, 0xC5, 0xC5, 0xC5, 0xFF]),
        new("Fluent", "Windows' own four levels, mapped to your list (the default now)", White, [0xFF, 0xF0, 0xC5, 0x9E, 0xA8, 0x87, 0x87, 0x87, 0x9E]),
        new("Quiet chrome", "Content as today; only chrome and metadata step back", White, [0xFF, 0xF5, 0xC5, 0x8A, 0x9E, 0x80, 0x80, 0x80, 0x8A]),
        new("Strong separation", "Widest gap between people and everything else", White, [0xFF, 0xFA, 0xB3, 0x7A, 0x8A, 0x6B, 0x6B, 0x70, 0x80]),
        new("Soft", "Lower contrast throughout; nothing pure white", White, [0xE8, 0xE0, 0xAD, 0x8C, 0x94, 0x7A, 0x7A, 0x7A, 0x8C]),
        new("Warm", "Fluent levels with a faint warm tint", Color.FromArgb(255, 0xFF, 0xF5, 0xEA), [0xFF, 0xF0, 0xC5, 0x9E, 0xA8, 0x87, 0x87, 0x87, 0x9E]),
        new("Cool", "Fluent levels with a faint blue tint", Color.FromArgb(255, 0xEE, 0xF3, 0xFF), [0xFF, 0xF0, 0xC5, 0x9E, 0xA8, 0x87, 0x87, 0x87, 0x9E]),
    ];

    private readonly Window shell;
    private readonly ResourceDictionary dark;
    private readonly Slider[] sliders = new Slider[Roles.Length];
    private readonly TextBlock[] values = new TextBlock[Roles.Length];
    private readonly Border[] swatches = new Border[Roles.Length];
    private Color tint = White;
    private bool applying;

    public static void Open(Window shell) => new ColourPickerWindow(shell).Activate();

    private ColourPickerWindow(Window shell)
    {
        this.shell = shell;
        dark = ThemeResources.Theme(ResourceTheme.Dark);
        Title = "Text colours (Debug)";
        SystemBackdrop = new MicaBackdrop();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(440, 820));

        var panel = new StackPanel { Spacing = 6, Padding = new Thickness(20, 16, 20, 20) };
        panel.Children.Add(new TextBlock { Text = "Colour set", Style = ThemeResources.Style("BodyStrongTextBlockStyle") });
        var choices = new RadioButtons();
        foreach (var preset in Presets)
        {
            var item = new StackPanel { Spacing = 0 };
            item.Children.Add(new TextBlock { Text = preset.Name });
            item.Children.Add(new TextBlock { Text = preset.Note, FontSize = 12, Opacity = .6, TextWrapping = TextWrapping.Wrap });
            var choice = new RadioButton { Content = item, Tag = preset, Margin = new Thickness(0, 0, 0, 2) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(choice, preset.Name);
            choices.Items.Add(choice);
        }
        choices.SelectionChanged += (_, _) => { if (choices.SelectedItem is RadioButton { Tag: Preset preset }) Apply(preset); };
        panel.Children.Add(choices);

        panel.Children.Add(new TextBlock { Text = "Fine-tune (opacity of the tint)", Margin = new Thickness(0, 14, 0, 0), Style = ThemeResources.Style("BodyStrongTextBlockStyle") });
        for (var i = 0; i < Roles.Length; i++)
        {
            var index = i;
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
            swatches[i] = new Border { Width = 14, Height = 14, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center, Background = Brush(Roles[i].Key) };
            var label = new TextBlock { Text = Roles[i].Label, FontSize = 12, Foreground = Brush(Roles[i].Key) };
            sliders[i] = new Slider { Minimum = 0, Maximum = 100, StepFrequency = 1, Margin = new Thickness(0, -6, 0, -6) };
            ToolTipService.SetToolTip(sliders[i], Roles[i].Key);
            sliders[i].ValueChanged += (_, args) => { if (!applying) Set(index, (byte)Math.Round(args.NewValue * 2.55)); };
            var stack = new StackPanel();
            stack.Children.Add(label);
            stack.Children.Add(sliders[i]);
            values[i] = new TextBlock { FontSize = 12, Opacity = .7, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            Grid.SetColumn(stack, 1);
            Grid.SetColumn(values[i], 2);
            row.Children.Add(swatches[i]);
            row.Children.Add(stack);
            row.Children.Add(values[i]);
            panel.Children.Add(row);
        }

        var copy = new Button { Content = "Copy values", Margin = new Thickness(0, 12, 0, 0) };
        copy.Click += (_, _) =>
        {
            var package = new DataPackage();
            package.SetText(string.Join(Environment.NewLine, Roles.Select(role => $"{role.Key} #{Hex(Brush(role.Key).Color)}")));
            Clipboard.SetContent(package);
        };
        panel.Children.Add(copy);
        panel.Children.Add(new TextBlock { Text = "Dark theme only. Nothing is saved; relaunching resets.", FontSize = 12, Opacity = .6, TextWrapping = TextWrapping.Wrap });

        Content = new ScrollViewer { Content = panel, RequestedTheme = ElementTheme.Dark };
        choices.SelectedIndex = 1;
    }

    private SolidColorBrush Brush(string key) => (SolidColorBrush)dark[key];

    private void Apply(Preset preset)
    {
        tint = preset.Tint;
        applying = true;
        for (var i = 0; i < Roles.Length; i++)
        {
            sliders[i].Value = Math.Round(preset.Alpha[i] / 2.55);
            Set(i, preset.Alpha[i]);
        }
        applying = false;
    }

    private void Set(int index, byte alpha)
    {
        var colour = Color.FromArgb(alpha, tint.R, tint.G, tint.B);
        Brush(Roles[index].Key).Color = colour;
        values[index].Text = $"{Math.Round(alpha / 2.55)}%";
        if (Roles[index].Key == "PlaceholderTextBrush") SetSearch("TextControlPlaceholderForeground", colour);
    }

    // The title search keeps its own surface and placeholder brushes (MainWindow.xaml, TitleSearch resources).
    private void SetSearch(string key, Color colour)
    {
        if ((shell.Content as FrameworkElement)?.FindName("TitleSearch") is AutoSuggestBox search
            && search.Resources.TryGetValue(key, out var local) && local is SolidColorBrush brush)
            brush.Color = colour;
    }

    private static string Hex(Color colour) => $"{colour.A:X2}{colour.R:X2}{colour.G:X2}{colour.B:X2}";
}
#endif
