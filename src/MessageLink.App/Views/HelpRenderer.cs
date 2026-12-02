using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using MessageLink.Presentation.Help;

namespace MessageLink.App.Views;

// The guide drawn natively: each block becomes WinUI text, lists, tables and asides in the app's own theme, with keys as
// keycaps and the guide's links as links that stay inside the help. Shared by the Help window and the tour's tips.
internal sealed class HelpRenderer(Action<string>? navigate)
{
    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas");

    private static Brush Resource(string key, Brush fallback) =>
        ThemeResources.FindBrush(key) ?? fallback;

    // Neutral greys with transparency, so they read on the window whichever theme it resolved: a brush looked up in the
    // app's resources follows the app's theme, which a window drawn in the other one does not share.
    private static Brush Grey(byte alpha) => new SolidColorBrush(Windows.UI.Color.FromArgb(alpha, 0x80, 0x80, 0x80));
    internal static Brush Subtle => Grey(0x1E);
    internal static Brush Card => Grey(0x12);
    internal static Brush Stroke => Grey(0x55);
    internal static Brush Accent => Resource("AccentTextFillColorPrimaryBrush", new SolidColorBrush(Microsoft.UI.Colors.SteelBlue));
    internal static Brush Divider => Grey(0x33);

    /// <summary>Headings by id, as the last <see cref="Blocks"/> drew them, so a section can be scrolled to.</summary>
    public Dictionary<string, FrameworkElement> Anchors { get; } = new(StringComparer.OrdinalIgnoreCase);

    public double FontSize { get; init; } = 14;
    /// <summary>Text colour for every run, keys included; the theme's when null. White on the tour's accent card.</summary>
    public Brush? Ink { get; init; }
    /// <summary>Drawn on a coloured card: keycaps and code are translucent white rather than grey.</summary>
    public bool OnAccent { get; init; }

    public IEnumerable<UIElement> Blocks(IEnumerable<HelpBlock> blocks)
    {
        foreach (var block in blocks)
            if (Block(block) is { } element) yield return element;
    }

    public UIElement? Block(HelpBlock block)
    {
        switch (block)
        {
            case HelpBlock.Paragraph paragraph:
                return Text(paragraph.Inlines);
            case HelpBlock.Heading heading:
                var title = new TextBlock
                {
                    Text = heading.Text,
                    FontSize = heading.Level == 3 ? 20 : 15,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, heading.Level == 3 ? 22 : 12, 0, 0),
                    IsTextSelectionEnabled = true,
                };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetHeadingLevel(title,
                    heading.Level == 3 ? Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2 : Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level3);
                Anchors[heading.Id] = title;
                return title;
            case HelpBlock.List list:
                return List(list.Items, list.Ordered, 0);
            case HelpBlock.Table table:
                return Table(table);
            case HelpBlock.Callout callout:
                return Callout(callout);
            case HelpBlock.Code code:
                return new Border
                {
                    Background = Subtle, CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 8, 12, 8),
                    Child = new TextBlock { Text = code.Text, FontFamily = Mono, FontSize = FontSize - 1, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap },
                };
            default:
                return null;
        }
    }

    private static TextBlock Inked(TextBlock block, Brush? ink)
    {
        if (ink is not null) block.Foreground = ink;
        return block;
    }

    /// <summary>Inline runs as a selectable, wrapping text block.</summary>
    public RichTextBlock Text(IReadOnlyList<HelpInline> inlines, double? size = null)
    {
        var block = new RichTextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontSize = size ?? FontSize, LineHeight = (size ?? FontSize) * 1.45 };
        if (Ink is not null) block.Foreground = Ink;
        var paragraph = new Paragraph();
        foreach (var inline in inlines) foreach (var run in Inline(inline, size ?? FontSize)) paragraph.Inlines.Add(run);
        block.Blocks.Add(paragraph);
        return block;
    }

    private IEnumerable<Inline> Inline(HelpInline inline, double size)
    {
        switch (inline.Kind)
        {
            case HelpInlineKind.Bold:
                yield return new Run { Text = inline.Text, FontWeight = FontWeights.SemiBold };
                break;
            case HelpInlineKind.Italic:
                yield return new Run { Text = inline.Text, FontStyle = Windows.UI.Text.FontStyle.Italic };
                break;
            case HelpInlineKind.Code:
                yield return new InlineUIContainer
                {
                    Child = new Border
                    {
                        Background = OnAccent ? new SolidColorBrush(Windows.UI.Color.FromArgb(0x33, 255, 255, 255)) : Subtle, CornerRadius = new CornerRadius(4), Padding = new Thickness(4, 0, 4, 1), Margin = new Thickness(0, 0, 0, -4),
                        Child = Inked(new TextBlock { Text = inline.Text, FontFamily = Mono, FontSize = size - 1 }, Ink),
                    },
                };
                break;
            case HelpInlineKind.Key:
                yield return new InlineUIContainer { Child = Keys(inline.Text, size, Ink, OnAccent) };
                break;
            case HelpInlineKind.Link when navigate is not null:
                var link = new Hyperlink { UnderlineStyle = UnderlineStyle.None };
                link.Inlines.Add(new Run { Text = inline.Text });
                var target = inline.Target!;
                link.Click += (_, _) => navigate(target);
                yield return link;
                break;
            default:
                yield return new Run { Text = inline.Text };
                break;
        }
    }

    /// <summary>"Ctrl+Shift+K" as keycaps joined by a thin plus; "Ctrl+1 … Ctrl+9" keeps its words between caps.</summary>
    public static FrameworkElement Keys(string keys, double size, Brush? ink = null, bool onAccent = false)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(0, 0, 0, -5) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row, keys);
        var parts = System.Text.RegularExpressions.Regex.Split(keys, @"(\s+…\s+|\s*/\s*|\s+or\s+)");
        foreach (var part in parts)
        {
            if (part.Trim() is "…" or "/" or "or" || part.Length == 0 || part.Trim().Length == 0)
            {
                if (part.Trim().Length > 0) row.Children.Add(Inked(new TextBlock { Text = " " + part.Trim() + " ", FontSize = size - 1, VerticalAlignment = VerticalAlignment.Center, Opacity = .68 }, ink));
                continue;
            }
            // "+" alone is a key ("Ctrl++" is not used); otherwise split on the plus between keys.
            var caps = part.Trim().Split('+', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < caps.Length; i++)
            {
                if (i > 0) row.Children.Add(Inked(new TextBlock { Text = "+", FontSize = size - 2, VerticalAlignment = VerticalAlignment.Center, Opacity = .68 }, ink));
                row.Children.Add(new Border
                {
                    BorderBrush = onAccent ? new SolidColorBrush(Windows.UI.Color.FromArgb(0x99, 255, 255, 255)) : Stroke, BorderThickness = new Thickness(1, 1, 1, 2), CornerRadius = new CornerRadius(4),
                    Background = onAccent ? new SolidColorBrush(Windows.UI.Color.FromArgb(0x2E, 255, 255, 255)) : Card,
                    Padding = new Thickness(5, 0, 5, 1), MinWidth = size + 6,
                    Child = Inked(new TextBlock { Text = caps[i], FontSize = size - 2, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center }, ink),
                });
            }
        }
        return row;
    }

    private UIElement List(IReadOnlyList<HelpListItem> items, bool ordered, int depth)
    {
        var panel = new StackPanel { Spacing = 4, Margin = new Thickness(depth == 0 ? 2 : 22, depth == 0 ? 0 : 4, 0, 0) };
        for (var i = 0; i < items.Count; i++)
        {
            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ordered ? 22 : 12) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var marker = new TextBlock { Text = ordered ? (i + 1) + "." : depth == 0 ? "•" : "◦", FontSize = FontSize, Opacity = .68, Margin = new Thickness(0, 1, 0, 0) };
            var content = new StackPanel();
            content.Children.Add(Text(items[i].Inlines));
            if (items[i].Children.Count > 0) content.Children.Add(List(items[i].Children, false, depth + 1));
            Grid.SetColumn(content, 1);
            grid.Children.Add(marker); grid.Children.Add(content);
            panel.Children.Add(grid);
        }
        return panel;
    }

    private UIElement Table(HelpBlock.Table table)
    {
        var columns = table.Header.Count;
        var grid = new Grid();
        // A two-column table reads as keys and meanings: the first column takes what it needs. Wider ones share evenly.
        for (var c = 0; c < columns; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = columns == 2 && c == 0 ? GridLength.Auto : new GridLength(c == 0 && columns > 2 ? 1.3 : 1, GridUnitType.Star),
                MaxWidth = columns == 2 && c == 0 ? 320 : double.PositiveInfinity,
            });
        void Row(IReadOnlyList<IReadOnlyList<HelpInline>> cells, bool header, int index)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var row = grid.RowDefinitions.Count - 1;
            var band = new Border
            {
                Background = header ? Subtle : index % 2 == 1 ? Card : null,
                BorderBrush = Divider, BorderThickness = new Thickness(0, 0, 0, 1),
            };
            Grid.SetRow(band, row); Grid.SetColumnSpan(band, columns);
            grid.Children.Add(band);
            for (var c = 0; c < columns; c++)
            {
                var inlines = c < cells.Count ? cells[c] : [];
                var text = Text(header ? [.. inlines.Select(i => i with { Kind = i.Kind == HelpInlineKind.Text ? HelpInlineKind.Bold : i.Kind })] : inlines, FontSize - 1);
                text.Margin = new Thickness(10, 6, 10, 6);
                Grid.SetRow(text, row); Grid.SetColumn(text, c);
                grid.Children.Add(text);
            }
        }
        Row(table.Header, true, 0);
        for (var r = 0; r < table.Rows.Count; r++) Row(table.Rows[r], false, r);
        return new Border { BorderBrush = Divider, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Child = grid, Margin = new Thickness(0, 4, 0, 4) };
    }

    private UIElement Callout(HelpBlock.Callout callout)
    {
        var (glyph, label) = callout.Kind switch
        {
            "Tip" => ("", "Tip"),
            "Careful" => ("", "Careful"),
            "Safe" => ("", "Safe by design"),
            "Try it" => ("", "Try it"),
            _ => ("", "Note"),
        };
        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new FontIcon { Glyph = glyph, FontSize = 16, Foreground = Accent, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) });
        var body = new StackPanel { Spacing = 2 };
        body.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, FontSize = FontSize - 1 });
        body.Children.Add(Text(callout.Inlines));
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);
        return new Border
        {
            Background = Card, BorderBrush = Accent, BorderThickness = new Thickness(3, 0, 0, 0), CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 10, 12, 10), Child = grid, Margin = new Thickness(0, 4, 0, 4),
        };
    }
}
