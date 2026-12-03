using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

// A small rounded label on a conversation row, just left of the time: "Pinned" and "+N" in neutral grey, or one of the
// user's labels in its own colour. The grey is the control's own theme styling (see the markup); the label colours are
// styles built once from LabelColors, so every colour follows light, dark and high contrast without code, and the
// values the contract checks test for contrast are the only copy of them.
public sealed partial class LabelPill : UserControl
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string),
        typeof(LabelPill), new PropertyMetadata("", (owner, args) => ((LabelPill)owner).Label.Text = args.NewValue as string ?? ""));
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }

    // What a row's slot shows: its text, colour and tooltip together. Null collapses the pill and the gap after it.
    // Registered as object, as ChatAvatar's Members is: the framework holds a .NET record only as an object.
    public static readonly DependencyProperty ChipProperty = DependencyProperty.Register(nameof(Chip), typeof(object),
        typeof(LabelPill), new PropertyMetadata(null, (owner, args) => ((LabelPill)owner).Show(args.NewValue as LabelChip)));
    public LabelChip? Chip { get => (LabelChip?)GetValue(ChipProperty); set => SetValue(ChipProperty, value); }

    // A label on a conversation row's preview line: a faint tint of its own ink rather than an opaque fill, so it reads
    // the same on a resting, hovered or selected card.
    private bool tint;
    public bool Tint
    {
        get => tint;
        set { tint = value; Show(Chip); }
    }

    public LabelPill()
    {
        InitializeComponent();
        // Trimming is known only after layout, so the tooltip follows it rather than being decided once.
        Label.IsTextTrimmedChanged += (_, _) => ShowToolTip(Chip);
    }

    private void Show(LabelChip? chip)
    {
        Visibility = chip is null ? Visibility.Collapsed : Visibility.Visible;
        if (chip is null) return;
        Text = chip.Text;
        ShowToolTip(chip);
        Paint(chip.Color);
    }

    // "+N" names the rest; a label the row had to shorten shows its whole name on hover, and one shown whole has
    // nothing to add.
    private void ShowToolTip(LabelChip? chip) =>
        ToolTipService.SetToolTip(this, chip?.ToolTip ?? (chip is not null && Label.IsTextTrimmed ? chip.Text : null));

    /// <summary>Colours the pill with a palette colour by key, or the neutral grey for null.</summary>
    public void Paint(string? color)
    {
        if (color is not null && ColourStyles() is { } styles)
        {
            var key = LabelColors.Get(color).Key;
            Surface.Style = (Style)styles[(tint ? "LabelTintSurface_" : "LabelSurface_") + key];
            Label.Style = (Style)styles["LabelText_" + key];
            return;
        }
        Surface.Style = (Style)Resources["LabelSurface"];
        Label.Style = (Style)Resources["LabelText"];
    }

    // One dictionary for the process: a fill, an ink and an outline per colour in each theme, and a style per colour
    // that refers to them as theme resources. High contrast draws every label as the Pinned one is drawn there, an
    // outline in the system colours, because a chosen colour cannot be trusted against a theme the user picked for legibility.
    // Should the markup ever fail to load, labels are drawn grey and the log says so once, rather than every row that
    // draws a label taking the list down with it.
    private static ResourceDictionary? colourStyles;
    private static bool colourStylesFailed;
    internal static ResourceDictionary? ColourStyles()
    {
        if (colourStyles is not null || colourStylesFailed) return colourStyles;
        try { return colourStyles = LoadColourStyles(); }
        catch (Exception ex)
        {
            colourStylesFailed = true;
            MessageLink.App.Services.AppLog.Write($"chat label colours unavailable error={ex.GetType().Name}");
            return null;
        }
    }
    private static ResourceDictionary LoadColourStyles()
    {
        static string Hex(Rgba c, byte alpha = 0xFF) => $"#{alpha:X2}{c.R:X2}{c.G:X2}{c.B:X2}";
        var markup = new System.Text.StringBuilder();
        markup.Append("<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"><ResourceDictionary.ThemeDictionaries>");
        foreach (var theme in new[] { "Default", "Light", "HighContrast" })
        {
            markup.Append($"<ResourceDictionary x:Key=\"{theme}\">");
            foreach (var colour in LabelColors.Colors)
            {
                var (fill, ink, stroke) = theme switch
                {
                    "Light" => (Hex(colour.LightFill), Hex(colour.LightInk), Hex(colour.LightFill)),
                    "Default" => (Hex(colour.DarkFill), Hex(colour.DarkInk), Hex(colour.DarkFill)),
                    _ => ("{ThemeResource SystemColorWindowColor}", "{ThemeResource SystemColorWindowTextColor}", "{ThemeResource SystemColorWindowTextColor}"),
                };
                markup.Append($"<SolidColorBrush x:Key=\"LabelFill_{colour.Key}\" Color=\"{fill}\"/>");
                markup.Append($"<SolidColorBrush x:Key=\"LabelInk_{colour.Key}\" Color=\"{ink}\"/>");
                markup.Append($"<SolidColorBrush x:Key=\"LabelStroke_{colour.Key}\" Color=\"{stroke}\"/>");
                // The preview line's pill (Tint): the ink at 14% in dark and 10% in light, no outline; high contrast as above.
                var (tintFill, tintStroke) = theme switch
                {
                    "Light" => (Hex(colour.LightInk, 0x1A), "Transparent"),
                    "Default" => (Hex(colour.DarkInk, 0x24), "Transparent"),
                    _ => (fill, stroke),
                };
                markup.Append($"<SolidColorBrush x:Key=\"LabelTint_{colour.Key}\" Color=\"{tintFill}\"/>");
                markup.Append($"<SolidColorBrush x:Key=\"LabelTintStroke_{colour.Key}\" Color=\"{tintStroke}\"/>");
            }
            markup.Append("</ResourceDictionary>");
        }
        markup.Append("</ResourceDictionary.ThemeDictionaries>");
        foreach (var colour in LabelColors.Colors)
        {
            markup.Append($"<Style x:Key=\"LabelSurface_{colour.Key}\" TargetType=\"Border\"><Setter Property=\"Background\" Value=\"{{ThemeResource LabelFill_{colour.Key}}}\"/><Setter Property=\"BorderBrush\" Value=\"{{ThemeResource LabelStroke_{colour.Key}}}\"/></Style>");
            markup.Append($"<Style x:Key=\"LabelTintSurface_{colour.Key}\" TargetType=\"Border\"><Setter Property=\"Background\" Value=\"{{ThemeResource LabelTint_{colour.Key}}}\"/><Setter Property=\"BorderBrush\" Value=\"{{ThemeResource LabelTintStroke_{colour.Key}}}\"/></Style>");
            markup.Append($"<Style x:Key=\"LabelText_{colour.Key}\" TargetType=\"TextBlock\"><Setter Property=\"Foreground\" Value=\"{{ThemeResource LabelInk_{colour.Key}}}\"/></Style>");
        }
        markup.Append("</ResourceDictionary>");
        var dictionary = (ResourceDictionary)Microsoft.UI.Xaml.Markup.XamlReader.Load(markup.ToString());
        // Merged into the application's resources so a theme resource in these styles resolves wherever a pill is.
        ThemeResources.Merge(dictionary);
        return dictionary;
    }
}
