using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MessageLink.App.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using Windows.UI;

namespace MessageLink.App.Views;

// Outgoing bubble colours by service, with the person's own choices applied. Shared by bubbles, the send button and the
// Settings preview so all three always match. The table and every contrast rule live in BubbleColours, where they are
// checked offline.
internal static class BubblePalette
{
    public static BubbleFamily Family(MessageItemViewModel row) =>
        BubbleColours.Resolve(row.SourceNetwork, row.Message.Transport, row.IsMergedSource, AppPreferences.MergedServiceColours).Family;

    // The send button takes the colour its message will have: the service it goes to, and for Google the expected route.
    public static BubbleFamily Sending(string? sendNetwork, string? conversationNetwork, string? routeFamily, bool linked) =>
        BubbleColours.Sending(sendNetwork, conversationNetwork, routeFamily, linked, AppPreferences.MergedServiceColours).Family;

    public static Color Outgoing(BubbleFamily family, bool dark) => ToColor(BubbleColours.Fill(family, AppPreferences.BubbleColour(family), dark));

    // What an outgoing bubble of this family is painted with in place of its solid colour: its fade (BubbleColours.Fade).
    public static BubbleGradient Gradient(BubbleFamily family, bool dark) => BubbleColours.Gradient(family, AppPreferences.BubbleColour(family), dark);

    // A bubble's background: the fill, or the gradient drawn as a browser draws it at the bubble's own size, kept so as
    // the bubble resizes. Relative to its bounding box, one gradient would turn its angle with every bubble's shape.
    public static void Paint(Border border, Color fill, BubbleGradient? gradient)
    {
        gradients.AddOrUpdate(border, new(gradient));
        if (gradient is null) { border.Background = new SolidColorBrush(fill); return; }
        var brush = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute };
        brush.GradientStops.Add(new() { Color = ToColor(gradient.From), Offset = gradient.FromStop });
        brush.GradientStops.Add(new() { Color = ToColor(gradient.To), Offset = gradient.ToStop });
        border.Background = brush;
        Place(border);
        if (sized.TryAdd(border, new())) border.SizeChanged += (_, _) => Place(border);
    }

    // Whether a bubble's background is what Paint gives this fill and gradient (the native probes). A stop's offset comes
    // back at single precision.
    internal static bool Paints(Brush? brush, Color fill, BubbleGradient? gradient) => gradient is null
        ? brush is SolidColorBrush solid && solid.Color == fill
        : brush is LinearGradientBrush { GradientStops: [var from, var to] } &&
          from.Color == ToColor(gradient.From) && Math.Abs(from.Offset - gradient.FromStop) < 1e-6 &&
          to.Color == ToColor(gradient.To) && Math.Abs(to.Offset - gradient.ToStop) < 1e-6;

    // A swatch's chip: round, so its own box is square and the gradient can be drawn relative to it.
    public static Brush Chip(Color fill, BubbleGradient? gradient)
    {
        if (gradient is null) return new SolidColorBrush(fill);
        var (x1, y1, x2, y2) = gradient.Line(1, 1);
        var brush = new LinearGradientBrush { StartPoint = new(x1, y1), EndPoint = new(x2, y2) };
        brush.GradientStops.Add(new() { Color = ToColor(gradient.From), Offset = gradient.FromStop });
        brush.GradientStops.Add(new() { Color = ToColor(gradient.To), Offset = gradient.ToStop });
        return brush;
    }

    private static readonly ConditionalWeakTable<Border, StrongBox<BubbleGradient?>> gradients = [];
    private static readonly ConditionalWeakTable<Border, object> sized = [];

    private static void Place(Border border)
    {
        if (border.Background is not LinearGradientBrush brush || !gradients.TryGetValue(border, out var held) || held.Value is not { } gradient) return;
        var (x1, y1, x2, y2) = gradient.Line(border.ActualWidth, border.ActualHeight);
        brush.StartPoint = new(x1, y1);
        brush.EndPoint = new(x2, y2);
    }

    // In the dark theme the incoming bubble belongs to the chosen background (Settings → Appearance → Background).
    public static Color Incoming(bool dark) => ToColor(dark ? ThemeSurfaces.Current.Incoming : BubbleColours.Incoming(false));

    // A reaction's badge, from the incoming bubble of the same background (BubbleColours.ReactionBadge).
    public static Color ReactionBadge(bool dark) => ToColor(BubbleColours.ReactionBadge(ToRgba(Incoming(dark))));

    /// <summary>
    /// A service tag's text colour in the console: the person's own colour for that service, moved only as far as it
    /// must be to read at 4.5:1 on the console's background in this theme. In high contrast the console draws its tags
    /// in the system text brush instead and does not call this.
    /// </summary>
    public static Color TagInk(BubbleFamily family, bool dark) =>
        ToColor(BubbleColours.TagInk(family, AppPreferences.BubbleColour(family), dark, ConsoleBackground(dark)));

    /// <summary>A message line's tag: Google by the message's own route (RCS, SMS or unknown), the others by service.</summary>
    public static Color TagInk(string? network, string? transport, bool dark) => TagInk(BubbleColours.TagFamily(network, transport), dark);

    /// <summary>
    /// A service's name on a plain card over the conversation panel (Send's change-of-service card), read at 4.5:1 as a console tag is: against
    /// Windows' card fill (white at 70% in light, 5% in dark) flattened over the panel.
    /// </summary>
    public static Color CardTagInk(string? network, string? transport, bool dark)
    {
        var panel = dark ? ThemeSurfaces.Current.History : new Rgba(0xFF, 0xFF, 0xFF);
        var card = CardTinting.Flatten(new Rgba(0xFF, 0xFF, 0xFF, dark ? (byte)0x0D : (byte)0xB3), panel);
        var family = BubbleColours.TagFamily(network, transport);
        return ToColor(BubbleColours.TagInk(family, AppPreferences.BubbleColour(family), dark, card));
    }

    // What ShellSurfaceBrush resolves to in this theme, read from App.xaml so a change there reaches the tags; the same
    // values are kept in BubbleColours for the offline checks.
    private static Rgba ConsoleBackground(bool dark)
    {
        try
        {
            if (ThemeResources.FindTheme(dark) is { } dictionary && dictionary.TryGetValue("ShellSurfaceBrush", out var brush) &&
                brush is Microsoft.UI.Xaml.Media.SolidColorBrush solid)
                return ToRgba(solid.Color).Opaque;
        }
        catch (Exception) { /* The resources are not there yet; the known values are the same. */ }
        return BubbleColours.ConsoleBackground(dark);
    }

    // Text, links and file cards on a fixed colour follow its ink: the dark theme's white text or the light theme's black.
    public static ElementTheme ContentTheme(Color fill) => Derive(fill).Theme;

    public static Color Ink(Color fill) => Derive(fill).Ink;

    public static Color Glyph(Color fill) => Derive(fill).Glyph;

    public static Color SelectionHighlight(Color fill) => Derive(fill).Highlight;

    public static Color ToColor(Rgba colour) => Color.FromArgb(colour.A, colour.R, colour.G, colour.B);

    public static Rgba ToRgba(Color colour) => new(colour.R, colour.G, colour.B, colour.A);

    // A bubble works these out on every row update, and there are only ever a handful of fills in use. Interface thread
    // only; the bound covers a custom colour being dragged across the picker.
    private readonly record struct Derived(ElementTheme Theme, Color Ink, Color Glyph, Color Highlight);
    private static readonly Dictionary<Color, Derived> derived = [];
    private static Derived Derive(Color fill)
    {
        if (derived.TryGetValue(fill, out var known)) return known;
        if (derived.Count >= 64) derived.Clear();
        var colour = ToRgba(fill);
        return derived[fill] = new(BubbleColours.LightInk(colour) ? ElementTheme.Dark : ElementTheme.Light,
            ToColor(BubbleColours.Ink(colour)), ToColor(BubbleColours.Glyph(colour)), ToColor(BubbleColours.SelectionHighlight(colour)));
    }
}
