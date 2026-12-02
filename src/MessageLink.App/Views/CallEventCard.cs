using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Ellipse = Microsoft.UI.Xaml.Shapes.Ellipse;
using MessageLink.Core.Messaging;
using Windows.UI;

namespace MessageLink.App.Views;

// A Google Voice call or voicemail, shown as the whole conversation rather than a row in one. Google gives each of
// these its own thread, so there is no history to scroll and nothing to compare it against: the pane has one thing to
// say and the room to say it properly.
//
// Colour carries the state, because that is what the eye reaches first: red for a missed call, blue for a voicemail,
// green for one that connected. Those three are fixed rather than borrowed from the theme, for the reason given where
// they are declared, and everything else is mixed from them against the window behind the card so both themes follow.
//
// Nothing here says twice what it has already said. The medallion and the headline both name the event, so there are
// no status pills under them; the player states the length, so nothing else does; the timestamp is the moment it
// arrived, so there is no second "received" line beneath. What is left is the event and the one thing worth doing
// about it.
public sealed class CallEventCard : UserControl
{
    private readonly Border card = new() { CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1) };
    private readonly Grid medallion = new() { HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Ellipse outerRing = new(), innerRing = new(), disc = new();
    private readonly FontIcon medallionGlyph = new();
    private readonly Viewbox voicemailMark = new() { Visibility = Visibility.Collapsed };
    private readonly Microsoft.UI.Xaml.Shapes.Path voicemailPath = new()
    {
        Data = (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry), "M4,2 A3,3 0 1 0 4,8 A3,3 0 1 0 4,2 M12,2 A3,3 0 1 0 12,8 A3,3 0 1 0 12,2 M4,8 L12,8"),
        Width = 16, Height = 10, Fill = null, StrokeThickness = 1.4,
        StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
    };
    private readonly TextBlock title = new() { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock when = new() { HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly Border transcriptCard = new() { CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 14, 16, 14), Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock transcript = new() { TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 21 };
    // HorizontalContentAlignment as well as HorizontalAlignment: a ContentControl stretches itself by default but
    // still parks its content on the left, which would keep the player at its natural width inside a full-width slot.
    private readonly ContentControl player = new() { HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch, Visibility = Visibility.Collapsed };
    private readonly Border divider = new() { Height = 1, Margin = new Thickness(0, 8, 0, 4), HorizontalAlignment = HorizontalAlignment.Stretch };
    // An ordinary Windows button, which is what the app's own primary action is elsewhere: New chat's Start chat is a
    // plain one too. Accent would put a second colour on a card whose whole job is to carry one, and a cyan button on
    // the red missed-call card fights it outright.
    private readonly Button textButton = new() { HorizontalAlignment = HorizontalAlignment.Center };
    private readonly StackPanel content = new() { Spacing = 14, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ScrollViewer scroll;
    private bool compact;

    // The person is only ever addressed by the title the conversation already shows; this control never formats a
    // number or a name of its own.
    public event EventHandler? TextRequested;

    public CallEventCard()
    {
        textButton.Click += (_, _) => TextRequested?.Invoke(this, EventArgs.Empty);

        voicemailMark.Child = voicemailPath;
        medallion.Children.Add(outerRing);
        medallion.Children.Add(innerRing);
        medallion.Children.Add(disc);
        medallion.Children.Add(medallionGlyph);
        medallion.Children.Add(voicemailMark);
        foreach (var part in new FrameworkElement[] { outerRing, innerRing, disc, medallionGlyph, voicemailMark })
        { part.HorizontalAlignment = HorizontalAlignment.Center; part.VerticalAlignment = VerticalAlignment.Center; }

        transcriptCard.Child = transcript;
        content.Children.Add(medallion);
        content.Children.Add(title);
        content.Children.Add(when);
        content.Children.Add(transcriptCard);
        content.Children.Add(player);
        content.Children.Add(divider);
        content.Children.Add(textButton);
        card.Child = content;

        // The card is as tall as what it holds. Stretching it down the pane would leave a missed call, which is four short
        // lines, as a mostly empty rectangle.
        card.VerticalAlignment = VerticalAlignment.Top;
        scroll = new ScrollViewer
        {
            Content = new Grid { Children = { card }, Padding = new Thickness(24, 16, 36, 28) },
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        Content = scroll;
        SizeChanged += (_, e) => Relayout(e.NewSize.Width);
    }

    private static Brush Theme(string key) => ThemeResources.Brush(key);

    // A theme resource is a Colour for some keys and a Brush for others.
    private static Color ThemeColor(string key) => ThemeResources.Value(key) switch
    {
        SolidColorBrush brush => brush.Color,
        Color colour => colour,
        _ => Colors.Transparent,
    };

    private static MessageLink.Presentation.Services.Rgba Rgba(Color colour) => new(colour.R, colour.G, colour.B, colour.A);
    private static Color Xaml(MessageLink.Presentation.Services.Rgba colour) => Color.FromArgb(255, colour.R, colour.G, colour.B);

    // Resolved against the window's own opaque background, because a surface brush is usually translucent.
    private static Color Surface(string key)
        => Xaml(MessageLink.Presentation.Services.CardTinting.Flatten(Rgba(ThemeColor(key)), Rgba(ThemeColor("SolidBackgroundFillColorBase"))));

    private static Color Blend(Color colour, Color onto, double amount)
        => Xaml(MessageLink.Presentation.Services.CardTinting.Mix(Rgba(colour), Rgba(onto), amount));

    // What kind of event this is, is part of what the card says, so its colour is fixed rather than borrowed.
    //
    // The system accent would make a voicemail cyan on a machine set to a cyan accent — the mark means "voicemail", not
    // "your favourite colour". And the theme's own critical fill is a pastel pink in the dark theme (#FF99A4), meant
    // for error *text* on a dark background rather than for filling a shape, which leaves a missed call looking washed
    // out instead of red. These three read as themselves in both themes and all take white ink.
    private static readonly Color MissedRed = Color.FromArgb(255, 0xE5, 0x48, 0x4D);
    private static readonly Color VoicemailBlue = Color.FromArgb(255, 0x2F, 0x80, 0xED);
    private static readonly Color AnsweredGreen = Color.FromArgb(255, 0x2F, 0x9E, 0x44);

    private static Brush Ink(Color background)
        => new SolidColorBrush(MessageLink.Presentation.Services.CardTinting.PrefersDarkInk(Rgba(background)) ? Color.FromArgb(255, 16, 16, 16) : Colors.White);

#if DEBUG
    // The message the card last drew, for the history probe: it must be the render's newest, not the one before it.
    internal ChatMessage? ProbeShown { get; private set; }
#endif
    public void Show(ChatMessage? message, string personName)
    {
#if DEBUG
        ProbeShown = message;
#endif
        var kind = message?.CallKind;
        var voicemail = kind == "voicemail";
        var missed = kind is "missed" or "unanswered";
        // The event's own colour, mixed into the pane's surface rather than painted over it, so the card reads as part
        // of the app and not as an alert dropped on top of it.
        var accent = missed ? MissedRed : voicemail ? VoicemailBlue : AnsweredGreen;
        var surface = Surface("CardBackgroundFillColorDefaultBrush");
        card.Background = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0.5, 0), EndPoint = new Windows.Foundation.Point(0.5, 1),
            GradientStops =
            {
                new GradientStop { Color = Blend(accent, surface, 0.16), Offset = 0 },
                new GradientStop { Color = Blend(accent, surface, 0.04), Offset = 1 },
            },
        };
        card.BorderBrush = new SolidColorBrush(Blend(accent, surface, 0.34));

        // Concentric rings fading outward: the glow in the design, drawn as shapes so it scales and themes cleanly.
        var discColour = Blend(accent, surface, 0.82);
        disc.Fill = new SolidColorBrush(discColour);
        innerRing.Fill = new SolidColorBrush(Blend(accent, surface, 0.26));
        outerRing.Fill = new SolidColorBrush(Blend(accent, surface, 0.12));
        medallionGlyph.Foreground = Ink(discColour);
        voicemailPath.Stroke = Ink(discColour);
        medallionGlyph.Glyph = missed ? "" : kind == "outgoing" ? "" : "";
        medallionGlyph.Visibility = voicemail ? Visibility.Collapsed : Visibility.Visible;
        voicemailMark.Visibility = voicemail ? Visibility.Visible : Visibility.Collapsed;

        title.Foreground = Theme("TextFillColorPrimaryBrush");
        when.Foreground = Theme("TextFillColorSecondaryBrush");
        divider.Background = Theme("DividerStrokeColorDefaultBrush");
        transcriptCard.Background = Theme("SubtleFillColorSecondaryBrush");
        transcript.Foreground = Theme("TextFillColorPrimaryBrush");

        title.Text = Headline(kind, message);
        // Written out rather than "Today at" or "Yesterday at": this card is built when the conversation opens and
        // never again, so a relative day would quietly go stale on a window left open overnight. The conversation list
        // beside it already carries the relative age.
        // The date in Windows' long date format and the time in its short time format, as everywhere else in the app (a
        // day-first date or a 24-hour clock stays one; a fixed "dddd, MMMM d, yyyy" would be US-ordered for everybody).
        var at = message?.Timestamp.ToLocalTime();
        when.Text = at is null ? "" : $"{at.Value.ToString("D", System.Globalization.CultureInfo.CurrentCulture)} at {at.Value.ToString("t", System.Globalization.CultureInfo.CurrentCulture)}";
        when.Visibility = when.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // The transcript is Google's, shown as it arrived. The preview prefix the conversation list uses is not part
        // of the message itself, so it is not repeated under a heading that already says Voicemail.
        var spoken = voicemail ? Spoken(message?.Text) : null;
        transcript.Text = spoken ?? "";
        transcriptCard.Visibility = spoken is null ? Visibility.Collapsed : Visibility.Visible;

        var recording = message?.Attachments.FirstOrDefault(a => a.Type == "audio");
        player.Content = recording is null ? null : new AudioAttachment(recording, stretch: true);
        player.Visibility = recording is null ? Visibility.Collapsed : Visibility.Visible;

        // The first name only: the header above already carries the full one, and the button is not the place to
        // repeat it. Someone with no saved name is addressed by what the action does rather than by their number.
        textButton.Content = HasName(personName) ? $"Send a message to {FirstName(personName)}" : "Send a message";
        AutomationProperties.SetName(textButton, HasName(personName) ? $"Send a message to {personName}" : "Send a message");

        AutomationProperties.SetName(this, string.Join(". ", new[] { title.Text, when.Text, spoken }.Where(s => !string.IsNullOrEmpty(s))));
        Relayout(ActualWidth);
        scroll.ChangeView(null, 0, null, true);
    }

    // A conversation with nobody saved is titled by its number, and "Text +1732…" reads like a command with an
    // argument rather than an offer. The header above already shows the number, so the button just says what it does.
    private static bool HasName(string name) => name.TrimStart() is { Length: > 0 } trimmed && char.IsLetter(trimmed[0]);

    private static string FirstName(string name)
        => name.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var first, ..] && first.Length > 1 && char.IsLetter(first[0]) ? first : name;

    // "Voicemail: hello there" is how the conversation list previews it; the card already says Voicemail above.
    private static string? Spoken(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        const string prefix = "Voicemail:";
        var value = text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? text[prefix.Length..] : text;
        value = value.Trim();
        return value.Length == 0 ? null : value;
    }

    private static string Headline(string? kind, ChatMessage? message) => kind switch
    {
        "voicemail" => "Voicemail",
        "missed" => "Missed voice call",
        "unanswered" => "Unanswered voice call",
        "incoming" => "Incoming voice call",
        "outgoing" => "Outgoing voice call",
        _ => string.IsNullOrWhiteSpace(message?.Text) ? "Call history" : message.Text!,
    };

    // One breakpoint, taken from the pane rather than the window: this card is shown in the main window and in a
    // conversation window, and it is the space it actually has that decides.
    private void Relayout(double width)
    {
        if (width <= 0) return;
        compact = width < 520;
        card.MaxWidth = Math.Min(660, Math.Max(280, width - (compact ? 32 : 60)));
        card.Padding = compact ? new Thickness(20, 24, 20, 20) : new Thickness(32, 30, 32, 26);
        var size = compact ? 104d : 148d;
        outerRing.Width = outerRing.Height = size;
        innerRing.Width = innerRing.Height = size * 0.72;
        disc.Width = disc.Height = size * 0.5;
        medallionGlyph.FontSize = compact ? 28 : 40;
        voicemailMark.Width = compact ? 38 : 54;
        voicemailMark.Height = compact ? 24 : 34;
        title.FontSize = compact ? 24 : 32;
        when.FontSize = compact ? 13 : 15;
        content.Spacing = compact ? 12 : 14;
    }
}
