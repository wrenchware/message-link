using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace MessageLink.App.Views;

// Each service's own mark in one colour, as the services' Android apps draw their notification and themed icons:
// coloured discs and brand colours read as louder than the text beside them. On a photo the mark sits on a disc in the
// window's surface colour that cuts it out of the picture; elsewhere it is drawn alone in the inherited text colour.
// The same geometry is in the Android app's ServiceGlyphs.kt.
public sealed class ServiceBadge : UserControl
{
    private readonly Grid badge = new() { Width = 20, Height = 20 };
    // High contrast keeps one dark disc and a white mark.
    private static readonly SolidColorBrush ContrastInk = new(Microsoft.UI.Colors.White);
    private static readonly SolidColorBrush ContrastGround = new(Windows.UI.Color.FromArgb(255, 44, 44, 44));
    public static readonly DependencyProperty NetworkProperty = DependencyProperty.Register(nameof(Network), typeof(string),
        typeof(ServiceBadge), new PropertyMetadata("", (owner, _) => ((ServiceBadge)owner).Update()));
    public string Network { get => (string)GetValue(NetworkProperty); set => SetValue(NetworkProperty, value); }
    public static readonly DependencyProperty ShowAvatarHaloProperty = DependencyProperty.Register(nameof(ShowAvatarHalo), typeof(bool),
        typeof(ServiceBadge), new PropertyMetadata(true, (owner, _) => ((ServiceBadge)owner).Update()));
    public bool ShowAvatarHalo { get => (bool)GetValue(ShowAvatarHaloProperty); set => SetValue(ShowAvatarHaloProperty, value); }
    public static readonly DependencyProperty ShowBackgroundProperty = DependencyProperty.Register(nameof(ShowBackground), typeof(bool),
        typeof(ServiceBadge), new PropertyMetadata(true, (owner, _) => ((ServiceBadge)owner).Update()));
    public bool ShowBackground { get => (bool)GetValue(ShowBackgroundProperty); set => SetValue(ShowBackgroundProperty, value); }

    // Marks in a 24-unit box, each with the scale and offset that sets it in the box's middle 17.6 units (Messenger's
    // round bubble a little larger, Voice's handset from a 20-unit drawing). "F0" (even-odd) leaves Messenger's bolt as a hole.
    private static readonly Dictionary<string, (string[] Fills, string[] Strokes, double Scale, double Offset)> Marks = new()
    {
        // Google Messages' own list badge: a wide bubble whose left side sweeps down into a tail just left of centre.
        ["Google Messages"] = (["M9.6,3.8 H14.75 A6.25,6.25 0 0 1 14.75,16.3 H11.5 V20.5 Q11.5,21.3 10.9,20.8 L4.9,14.6 C3.7,13.4 3,11.8 3,10.1 C3,6.6 6,3.8 9.6,3.8 Z"],
            [], 17.6 / 24, 3.2),
        ["Messenger"] = (["F0 M12,2 C6.36,2 2,6.13 2,11.7 C2,14.61 3.19,17.14 5.14,18.87 C5.3,19.01 5.4,19.22 5.41,19.44 L5.46,21.22 C5.48,21.79 6.06,22.16 6.58,21.93 L8.56,21.06 C8.73,20.98 8.92,20.97 9.09,21.02 C10,21.27 10.97,21.4 12,21.4 C17.64,21.4 22,17.27 22,11.7 C22,6.13 17.64,2 12,2 Z "
            + "M6,14.54 L8.94,9.88 A1.5,1.5 0 0 1 11.11,9.48 L13.45,11.23 A0.6,0.6 0 0 0 14.17,11.23 L17.33,8.83 C17.75,8.51 18.3,9.01 18.02,9.46 L15.08,14.12 A1.5,1.5 0 0 1 12.91,14.52 L10.57,12.77 A0.6,0.6 0 0 0 9.85,12.77 L6.69,15.17 C6.27,15.49 5.72,14.99 6,14.54 Z"],
            [], 17.6 / 24 * 1.08, 3.2 - 17.6 / 24 * 0.96),
        ["Google Voice"] = ([
            "M5.5,4 H7.2 L8.5,7.5 L6.9,9 C7.9,10.9 9.2,12.2 11,13 L12.5,11.4 L16,12.8 V14.4 Q16,16 14.3,16 C8.4,16 4,11.6 4,5.7 Q4,4 5.5,4 Z",
            "M11,4 V8.5 H15.5 C15.5,6 13.5,4 11,4 Z"], [], 17.6 / 24 * 1.4, 3.2 - 17.6 / 24 * 2.4),
        ["Instagram"] = ([], [
            "M8.4,3.2 H15.6 A5.2,5.2 0 0 1 20.8,8.4 V15.6 A5.2,5.2 0 0 1 15.6,20.8 H8.4 A5.2,5.2 0 0 1 3.2,15.6 V8.4 A5.2,5.2 0 0 1 8.4,3.2 Z",
            "M16.1,12 A4.1,4.1 0 1 1 7.9,12 A4.1,4.1 0 1 1 16.1,12 Z"], 17.6 / 24, 3.2),
        // Hermes: the wing from Hermes Agent's own site, traced in a few curves so it reads at badge size.
        // A thread's picture is the app's icon (ChatAvatar); this is the one-colour mark beside it. 20 units tall, so set in 17.6.
        ["Hermes"] = (["M17.94,2 C13,4.5 8.6,8 6.6,11.5 C5.25,13.5 5.52,15.5 6.47,17 L7.14,19.4 L6.06,19.9 L7.28,22 C8.63,20.5 10.11,18.5 10.79,16.6 " +
            "C11.33,15.6 11.87,14.8 12.14,14.1 C14.43,12.8 16.86,11.3 17.94,9.4 C16.32,10.7 14.6,11.6 13.2,12 C15.51,9.8 17.81,7.8 18.62,5.9 " +
            "C16.86,7.6 14.8,9 12.8,9.8 C15.65,7.2 17.67,4.8 17.94,2 Z"], [], 17.6 / 20, 12 - 12 * 17.6 / 20),
    };

    public ServiceBadge()
    {
        UseLayoutRounding = true;
        Content = new Viewbox { Child = badge, Stretch = Stretch.Uniform };
        ActualThemeChanged += (_, _) => Update();
        // A bare mark is drawn in the text color it inherits, which may arrive after the network is set (the list
        // header's service icons are built before they are in the window).
        RegisterPropertyChangedCallback(ForegroundProperty, (_, _) => { if (!ShowBackground) Update(); });
        Loaded += (_, _) => { FollowRowSurface(); Update(); };
        Unloaded += (_, _) => { rowSurface?.UnregisterPropertyChangedCallback(ContentPresenter.BackgroundProperty, rowSurfaceToken); rowSurface = null; };
    }

    // The conversation row card this badge sits on (MainWindow.xaml's RowSurface), if any, and the disc that follows its fill.
    private ContentPresenter? rowSurface;
    private long rowSurfaceToken;
    private Ellipse? haloTint;

    private void FollowRowSurface()
    {
        ContentPresenter? found = null;
        for (var parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is ContentPresenter { Name: "RowSurface" } surface) { found = surface; break; }
        if (ReferenceEquals(found, rowSurface)) return;
        rowSurface?.UnregisterPropertyChangedCallback(ContentPresenter.BackgroundProperty, rowSurfaceToken);
        rowSurface = found;
        if (found is not null)
            rowSurfaceToken = found.RegisterPropertyChangedCallback(ContentPresenter.BackgroundProperty, (_, _) => { if (haloTint is not null) haloTint.Fill = rowSurface?.Background; });
        if (haloTint is not null) haloTint.Fill = rowSurface?.Background;
    }

    private void Update()
    {
        badge.Children.Clear();
        haloTint = null;
        if (Network is not ("Google Messages" or "Messenger" or "Google Voice" or "Instagram" or "Hermes" or "Merged")) return;
        var dark = ActualTheme != ElementTheme.Light;
        var contrast = ShowBackground && new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        // The cut-out disc is the badge's own size, so the mark sits where the photo's corner was; high contrast keeps
        // its larger dark disc.
        if (contrast) badge.Children.Add(new Ellipse { Width = 70d / 3, Height = 70d / 3, Fill = ContrastGround });
        else if (ShowBackground && ShowAvatarHalo)
        {
            badge.Children.Add(new Ellipse { Fill = ShellSurface(dark) });
            // On a conversation row the disc also takes the row card's own see-through fill, so a hovered or selected
            // card shows no darker ring around the mark.
            badge.Children.Add(haloTint = new Ellipse { Fill = rowSurface?.Background });
        }
        // Windows' secondary text colour, as the list's previews and times are drawn: in the primary colour the marks would be
        // brighter than the names.
        var ink = contrast ? ContrastInk : ShowBackground
            ? new SolidColorBrush(dark ? Windows.UI.Color.FromArgb(0xC5, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0x9E, 0, 0, 0)) : Foreground;
        if (Network == "Merged")
        {
            badge.Children.Add(new FontIcon { Glyph = "", FontSize = contrast ? 13 : 14, Foreground = ink });
            return;
        }
        var (fills, strokes, scale, offset) = Marks[Network];
        // On the dark disc the mark keeps its room.
        if (contrast) { scale *= 0.88; offset = 12 - (12 - offset) * 0.88; }
        var drawing = new Canvas
        {
            Width = 24, Height = 24, UseLayoutRounding = false,
            RenderTransform = new CompositeTransform { ScaleX = scale, ScaleY = scale, TranslateX = offset, TranslateY = offset },
        };
        foreach (var data in fills) drawing.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = Geometry(data), Fill = ink });
        foreach (var data in strokes)
            drawing.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = Geometry(data), Stroke = ink, StrokeThickness = 2.5, StrokeLineJoin = PenLineJoin.Round });
        if (Network == "Instagram")
        {
            var dot = new Ellipse { Width = 2.9, Height = 2.9, Fill = ink };
            Canvas.SetLeft(dot, 17.1 - 1.45); Canvas.SetTop(dot, 6.9 - 1.45);
            drawing.Children.Add(dot);
        }
        badge.Children.Add(new Viewbox { Width = 20, Height = 20, Child = new Canvas { Width = 24, Height = 24, Children = { drawing } }, UseLayoutRounding = false });
    }

    private static Geometry Geometry(string data) => (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), data);

    // The window's surface for this theme (Settings → Appearance → Background recolours the dark one in place).
    private static Brush ShellSurface(bool dark) =>
        ThemeResources.FindTheme(dark) is { } dictionary && dictionary.TryGetValue("ShellSurfaceBrush", out var brush) && brush is Brush surface
            ? surface : new SolidColorBrush(dark ? Windows.UI.Color.FromArgb(255, 32, 32, 32) : Windows.UI.Color.FromArgb(255, 245, 245, 245));
}
