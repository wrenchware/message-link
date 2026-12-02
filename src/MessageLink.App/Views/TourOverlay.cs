using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using MessageLink.Presentation.Help;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace MessageLink.App.Views;

// The tour drawn over the main window: the window dimmed, a lit hole and a ring around the control a stop is about, and
// a card in the Windows accent colour with an arrow at that control. Placed by its own arithmetic rather than a teaching
// tip's: the card is kept wholly inside the window, beside the side of the control with the most room, and its arrow is
// moved along the card's edge to the control's centre. The dim takes every click, so nothing under it — a conversation
// that would open and read — can be reached while the tour is up.
internal sealed partial class TourOverlay : Grid
{
    private const double Edge = 12, Gap = 16, ArrowSize = 14, CardWidth = 360;
    private readonly Canvas canvas = new();
    private readonly Microsoft.UI.Xaml.Shapes.Path dim = new() { Fill = new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0)) };
    private readonly Border ring = new() { BorderThickness = new Thickness(3), CornerRadius = new CornerRadius(10), IsHitTestVisible = false };
    private readonly Border card = new() { CornerRadius = new CornerRadius(10), Padding = new Thickness(20, 16, 20, 16), Width = CardWidth };
    private readonly Rectangle arrow = new() { Width = ArrowSize, Height = ArrowSize, IsHitTestVisible = false };
    private readonly Storyboard pulse = new();
    private readonly Color accent, accentLight;
    private Func<Rect?>? locate;
    private Button? primary;

    public event Action? NextRequested, BackRequested, SkipRequested;
    public event Action<string>? ReadMoreRequested;

    /// <summary>What the probe reads: the card and the control's rectangles as last placed, and the side the card took.</summary>
    public Rect CardRect { get; private set; }
    public Rect? TargetRect { get; private set; }
    public Point ArrowTip { get; private set; }
    public string Side { get; private set; } = "center";
    public string Title { get; private set; } = "";

    public TourOverlay()
    {
        var settings = new UISettings();
        accent = Readable(settings);
        accentLight = Lighten(settings.GetColorValue(UIColorType.Accent));
        Background = null;
        // The dim and the hole's cover take every pointer, so nothing behind the tour can be clicked through it.
        canvas.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        canvas.Children.Add(dim);
        canvas.Children.Add(ring);
        canvas.Children.Add(arrow);
        canvas.Children.Add(card);
        Children.Add(canvas);
        card.Background = new SolidColorBrush(accent);
        card.Shadow = new ThemeShadow();
        card.Translation = new System.Numerics.Vector3(0, 0, 48);
        arrow.Fill = new SolidColorBrush(accent);
        arrow.RenderTransformOrigin = new Point(.5, .5);
        arrow.RenderTransform = new RotateTransform { Angle = 45 };
        ring.BorderBrush = new SolidColorBrush(accentLight);
        SizeChanged += (_, _) => Place();
        KeyDown += Overlay_KeyDown;
        IsTabStop = false;
        TabFocusNavigation = KeyboardNavigationMode.Cycle;
        var fade = new DoubleAnimation { From = 1, To = .35, Duration = new Duration(TimeSpan.FromMilliseconds(900)), AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
        Storyboard.SetTarget(fade, ring);
        Storyboard.SetTargetProperty(fade, "Opacity");
        pulse.Children.Add(fade);
        Loaded += (_, _) => { Motion.Changed -= Motion_Changed; Motion.Changed += Motion_Changed; };
        Unloaded += (_, _) => Motion.Changed -= Motion_Changed;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, "Tour");
    }

    // The accent's darker shades carry white text; the first that reads at 4.5:1 or better is used.
    private static Color Readable(UISettings settings)
    {
        foreach (var type in new[] { UIColorType.AccentDark1, UIColorType.AccentDark2, UIColorType.AccentDark3 })
        {
            var color = settings.GetColorValue(type);
            if (Contrast(color, Microsoft.UI.Colors.White) >= 4.5) return color;
        }
        return Color.FromArgb(255, 0x00, 0x4E, 0x8C);
    }

    private static Color Lighten(Color color) =>
        Color.FromArgb(255, (byte)(color.R + (255 - color.R) * .35), (byte)(color.G + (255 - color.G) * .35), (byte)(color.B + (255 - color.B) * .35));

    public static double Contrast(Color a, Color b)
    {
        static double Channel(byte value) { var c = value / 255d; return c <= .04045 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4); }
        static double Luminance(Color c) => .2126 * Channel(c.R) + .7152 * Channel(c.G) + .0722 * Channel(c.B);
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + .05) / (Math.Min(x, y) + .05);
    }

    public Color AccentColor => accent;

    /// <summary>One stop: its words, where it is in the tour, and how to find the control it is about (null for none).</summary>
    public void Show(TourStep step, int index, int count, Func<Rect?> target)
    {
        locate = target;
        Title = step.Title;
        card.Child = Content(step, index, count);
        Place();
        pulsing = TargetRect is not null;
        Pulse();
        // The main button takes focus, so Enter goes on and Esc leaves from the start.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => primary?.Focus(FocusState.Programmatic));
    }

    public void Stop() { pulsing = false; pulse.Stop(); }

    // The ring pulses while a stop points at a control and animation effects are on; it holds still otherwise.
    private bool pulsing;
    private void Pulse()
    {
        pulse.Stop();
        if (pulsing && Motion.Enabled) pulse.Begin();
    }
    private void Motion_Changed() => DispatcherQueue.TryEnqueue(Pulse);

    private UIElement Content(TourStep step, int index, int count)
    {
        var white = new SolidColorBrush(Microsoft.UI.Colors.White);
        var first = index == 0;
        var last = index == count - 1;
        var panel = new StackPanel { Spacing = 10 };
        if (first)
        {
            // The welcome's picture: the four services' colours as a strip across the top of the card.
            var strip = new Grid { Height = 6, Margin = new Thickness(-20, -16, -20, 4), CornerRadius = new CornerRadius(10, 10, 0, 0) };
            var families = new[] { Presentation.Services.BubbleFamily.GoogleRcs, Presentation.Services.BubbleFamily.Messenger, Presentation.Services.BubbleFamily.GoogleVoice, Presentation.Services.BubbleFamily.Instagram };
            for (var i = 0; i < families.Length; i++)
            {
                strip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var band = new Border { Background = new SolidColorBrush(BubblePalette.Outgoing(families[i], true)) };
                SetColumn(band, i);
                strip.Children.Add(band);
            }
            panel.Children.Add(strip);
        }
        panel.Children.Add(new TextBlock
        {
            Text = first ? "TOUR" : $"{index} OF {count - 1}", Foreground = white, Opacity = .78, FontSize = 11,
            FontWeight = FontWeights.SemiBold, CharacterSpacing = 120,
        });
        var title = new TextBlock { Text = step.Title, Foreground = white, FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, -6, 0, 0) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(title, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        panel.Children.Add(title);
        var renderer = new HelpRenderer(null) { FontSize = 14, Ink = white, OnAccent = true };
        panel.Children.Add(renderer.Text(HelpGuide.Inlines(step.Body)));
        if (first) panel.Children.Add(new TextBlock { Text = $"{count - 1} stops · about two minutes", Foreground = white, Opacity = .78, FontSize = 12 });

        var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Margin = new Thickness(0, 2, 0, 0) };
        if (!first) links.Children.Add(Link("← Back", () => BackRequested?.Invoke()));
        var topic = step.Topic;
        links.Children.Add(Link("Read more in the guide", () => ReadMoreRequested?.Invoke(topic)));
        panel.Children.Add(links);

        var buttons = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        primary = new Button
        {
            Content = first ? "Take a tour" : last ? "Open the guide" : "Next",
            HorizontalAlignment = HorizontalAlignment.Stretch, Background = white, Foreground = new SolidColorBrush(accent),
            FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), Padding = new Thickness(12, 7, 12, 7), CornerRadius = new CornerRadius(6),
        };
        Recolour(primary, white, new SolidColorBrush(accent));
        primary.Click += (_, _) => NextRequested?.Invoke();
        var skip = new Button
        {
            Content = first ? "Not now" : last ? "Done" : "Skip tour",
            HorizontalAlignment = HorizontalAlignment.Stretch, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Foreground = white,
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xB0, 255, 255, 255)), BorderThickness = new Thickness(1), Padding = new Thickness(12, 7, 12, 7),
            CornerRadius = new CornerRadius(6),
        };
        Recolour(skip, new SolidColorBrush(Color.FromArgb(0x26, 255, 255, 255)), white);
        skip.Click += (_, _) => SkipRequested?.Invoke();
        buttons.Children.Add(primary);
        SetColumn(skip, 1);
        buttons.Children.Add(skip);
        panel.Children.Add(buttons);
        return panel;
    }

    // A button's own pointer-over and pressed brushes, so it stays white-on-accent (or clear-on-accent) under the pointer.
    private static void Recolour(Button button, Brush background, Brush foreground)
    {
        foreach (var state in new[] { "", "PointerOver", "Pressed" })
        {
            button.Resources["ButtonBackground" + state] = background;
            button.Resources["ButtonForeground" + state] = foreground;
        }
        button.Resources["ButtonBorderBrushPointerOver"] = button.BorderBrush ?? background;
        button.Resources["ButtonBorderBrushPressed"] = button.BorderBrush ?? background;
    }

    private static HyperlinkButton Link(string text, Action action)
    {
        var link = new HyperlinkButton { Content = text, Padding = new Thickness(0), Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), FontSize = 13 };
        foreach (var state in new[] { "", "PointerOver", "Pressed" })
        {
            link.Resources["HyperlinkButtonForeground" + state] = new SolidColorBrush(state == "" ? Microsoft.UI.Colors.White : Color.FromArgb(0xDD, 255, 255, 255));
            link.Resources["HyperlinkButtonBackground" + state] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        link.Click += (_, _) => action();
        return link;
    }

    private void Overlay_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        switch (args.Key)
        {
            case Windows.System.VirtualKey.Escape: args.Handled = true; SkipRequested?.Invoke(); break;
            case Windows.System.VirtualKey.Right: args.Handled = true; NextRequested?.Invoke(); break;
            case Windows.System.VirtualKey.Left: args.Handled = true; BackRequested?.Invoke(); break;
        }
    }

    // ---- Placement ----

    /// <summary>Lays the dim, ring, card and arrow out for the window's size and the control's place now.</summary>
    public void Place()
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        var hole = locate?.Invoke();
        TargetRect = hole;
        var full = new RectangleGeometry { Rect = new Rect(0, 0, width, height) };
        var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
        group.Children.Add(full);
        Rect lit = default;
        if (hole is { } target)
        {
            lit = new Rect(target.X - 6, target.Y - 6, target.Width + 12, target.Height + 12);
            group.Children.Add(new RectangleGeometry { Rect = lit });
        }
        dim.Data = group;
        ring.Visibility = hole is null ? Visibility.Collapsed : Visibility.Visible;
        if (hole is not null)
        {
            Canvas.SetLeft(ring, lit.X - 3); Canvas.SetTop(ring, lit.Y - 3);
            ring.Width = lit.Width + 6; ring.Height = lit.Height + 6;
        }

        // Never under the arrow's two insets: a narrower card makes the arrow's clamp below throw (and a negative Width does too).
        var cardWidth = Math.Max(36, Math.Min(CardWidth, width - 2 * Edge));
        card.Width = cardWidth;
        card.Measure(new Size(cardWidth, double.PositiveInfinity));
        var cardHeight = card.DesiredSize.Height;

        double x, y;
        if (hole is not { } t)
        {
            Side = "center";
            x = (width - cardWidth) / 2;
            y = Math.Max(Edge, (height - cardHeight) / 2);
            arrow.Visibility = Visibility.Collapsed;
        }
        else
        {
            // The side with room for the whole card, in the order that reads best: below, right, above, left. With none,
            // the side with the most room, the card overlapping the control rather than leaving the window.
            var room = new Dictionary<string, double>
            {
                ["below"] = height - (lit.Bottom + Gap) - Edge - cardHeight,
                ["right"] = width - (lit.Right + Gap) - Edge - cardWidth,
                ["above"] = lit.Top - Gap - Edge - cardHeight,
                ["left"] = lit.Left - Gap - Edge - cardWidth,
            };
            Side = room.FirstOrDefault(r => r.Value >= 0).Key ?? room.OrderByDescending(r => r.Value).First().Key;
            var centerX = t.X + t.Width / 2;
            var centerY = t.Y + t.Height / 2;
            (x, y) = Side switch
            {
                "below" => (centerX - cardWidth / 2, lit.Bottom + Gap),
                "above" => (centerX - cardWidth / 2, lit.Top - Gap - cardHeight),
                "right" => (lit.Right + Gap, centerY - cardHeight / 2),
                _ => (lit.Left - Gap - cardWidth, centerY - cardHeight / 2),
            };
            x = Math.Clamp(x, Edge, Math.Max(Edge, width - cardWidth - Edge));
            y = Math.Clamp(y, Edge, Math.Max(Edge, height - cardHeight - Edge));
            // The arrow sits on the card's edge facing the control, slid along it to point at the control's centre.
            const double inset = 18;
            Point tip;
            switch (Side)
            {
                case "below":
                case "above":
                    var ax = Math.Clamp(centerX, x + inset, x + cardWidth - inset);
                    var ay = Side == "below" ? y : y + cardHeight;
                    Canvas.SetLeft(arrow, ax - ArrowSize / 2); Canvas.SetTop(arrow, ay - ArrowSize / 2);
                    tip = new Point(ax, Side == "below" ? ay - ArrowSize * .7 : ay + ArrowSize * .7);
                    break;
                default:
                    var ay2 = Math.Clamp(centerY, y + inset, y + cardHeight - inset);
                    var ax2 = Side == "right" ? x : x + cardWidth;
                    Canvas.SetLeft(arrow, ax2 - ArrowSize / 2); Canvas.SetTop(arrow, ay2 - ArrowSize / 2);
                    tip = new Point(Side == "right" ? ax2 - ArrowSize * .7 : ax2 + ArrowSize * .7, ay2);
                    break;
            }
            ArrowTip = tip;
            arrow.Visibility = Visibility.Visible;
        }
        Canvas.SetLeft(card, x); Canvas.SetTop(card, y);
        CardRect = new Rect(x, y, cardWidth, cardHeight);
    }
}
