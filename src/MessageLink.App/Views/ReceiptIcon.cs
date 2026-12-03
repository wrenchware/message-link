using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MessageLink.App.Views;

// The delivery icon, with Delivery status as text off: the app's own checks rather than Google Messages' overlapping
// circles, which claimed Google's look under every service's messages. A clock (sending), one check
// (sent), two (delivered) in a quiet grey, two in full white (read): Material Symbols' schedule, check and done_all at weight 600,
// the paths android\New-Symbols.ps1 writes for the phone's receipts. A red alert (failed) and an amber question mark
// (outcome unknown) keep their own glyphs. One stage gives way to the next for the same message by crossfading, as the
// phone's ReceiptMark does.
public sealed class ReceiptIcon : UserControl
{
    public static readonly DependencyProperty StageProperty = DependencyProperty.Register(nameof(Stage), typeof(string), typeof(ReceiptIcon),
        new PropertyMetadata(null, (sender, _) => ((ReceiptIcon)sender).Render()));
    public string? Stage { get => (string?)GetValue(StageProperty); set => SetValue(StageProperty, value); }

    private static readonly string AlertGlyph = ((char)0xE783).ToString(), QuestionGlyph = ((char)0xE897).ToString();
    // Material Symbols (Rounded, weight 600, Apache License 2.0), on their 960 grid: the paths android\New-Symbols.ps1 writes
    // for the phone. Weight 400 reads too thin at this size.
    private const string ClockPath = "M528.48,459.48L528.48,331.3Q528.48,310.7 514.54,296.76Q500.6,282.83 480,282.83Q459.4,282.83 445.46,296.76Q431.52,310.7 431.52,331.3L431.52,477.3Q431.52,488.13 435.37,497.65Q439.22,507.17 446.91,514.78L569.87,637.74Q583.7,651.57 603.52,651.57Q623.35,651.57 637.74,637.74Q652.13,623.91 652.13,603.52Q652.13,583.13 637.74,568.74L528.48,459.48ZM480,899.22Q392.48,899.22 316.09,866.26Q239.71,833.3 183.21,776.79Q126.7,720.29 93.74,643.91Q60.78,567.52 60.78,480Q60.78,392.48 93.74,316.09Q126.7,239.71 183.21,183.21Q239.71,126.7 316.09,93.74Q392.48,60.78 480,60.78Q567.52,60.78 643.91,93.74Q720.29,126.7 776.79,183.21Q833.3,239.71 866.26,316.09Q899.22,392.48 899.22,480Q899.22,567.52 866.26,643.91Q833.3,720.29 776.79,776.79Q720.29,833.3 643.91,866.26Q567.52,899.22 480,899.22ZM480,480Q480,480 480,480Q480,480 480,480Q480,480 480,480Q480,480 480,480Q480,480 480,480Q480,480 480,480Q480,480 480,480Q480,480 480,480ZM479.99,793.22Q610.17,793.22 701.7,701.98Q793.22,610.74 793.22,480Q793.22,349.26 701.7,258.02Q610.18,166.78 480.01,166.78Q349.83,166.78 258.3,258.02Q166.78,349.26 166.78,480Q166.78,610.74 258.3,701.98Q349.82,793.22 479.99,793.22Z";
    private const string CheckPath = "M382,586.78L710.83,257.96Q726.78,242 748.43,242Q770.09,242 786.04,257.96Q802,273.91 802,295.78Q802,317.65 786.04,333.61L419.61,700.48Q403.65,716.44 382,716.44Q360.35,716.44 344.39,700.48L173.52,529.61Q157.56,513.65 157.78,491.78Q158,469.91 173.96,453.96Q189.91,438 211.78,438Q233.65,438 249.61,453.96L382,586.78Z";
    private const string DoubleCheckPath = "M61.52,549.13Q46.13,533.74 46.35,512.09Q46.56,490.44 61.96,475.04Q77.35,460.09 99,459.87Q120.65,459.65 136.04,475.04L269,608L269,608Q278.26,617.26 287.8,626.8Q297.35,636.35 306.61,645.61Q322,661 321.78,682.09Q321.57,703.18 306.17,718.57L306.17,718.57Q290.22,734.09 268.57,734.31Q246.91,734.52 230.96,718.57L61.52,549.13ZM494,588.35L823.83,258.52Q839.22,243.13 860.59,243.35Q881.96,243.56 897.91,258.96Q913.44,274.35 913.94,296Q914.44,317.65 898.48,333.61L531.61,700.48Q515.65,716.44 494,716.44Q472.35,716.44 456.39,700.48L286.39,530.48Q270.87,514.96 271.15,493.37Q271.43,471.78 286.96,455.83Q302.91,440.43 324.5,440.43Q346.09,440.43 361.48,455.83L494,588.35ZM654.52,332.91L531.04,456.39Q516.09,471.35 494.22,471.35Q472.35,471.35 456.96,456.39Q441.56,441 441.56,419.13Q441.56,397.26 456.96,381.87L580.43,258.39Q595.39,243.43 617.26,243.43Q639.13,243.43 654.52,258.39Q669.91,273.78 669.91,295.65Q669.91,317.52 654.52,332.91Z";
    // No inset of its own: the receipt row as a whole sits in from the bubble's edge (MessageBubble's MessageMetadata), and the
    // ticks end where the words would.
    private readonly Grid host = new() { VerticalAlignment = VerticalAlignment.Center };

    public ReceiptIcon()
    {
        IsTabStop = false;
        Content = host;
        ActualThemeChanged += (_, _) => Render();
    }

    // The stage last drawn, and for which message: a recycled bubble drawing another message's stage changes it at once.
    private string? drawnStage;
    private object? drawnFor;

    private void Render()
    {
        var changing = IsLoaded && drawnStage is { Length: > 0 } && Stage is { Length: > 0 } && Stage != drawnStage && ReferenceEquals(DataContext, drawnFor);
        drawnStage = Stage;
        drawnFor = DataContext;
        var leaving = changing ? host.Children.LastOrDefault() : null;
        host.Children.Clear();
        if (leaving is not null) host.Children.Add(leaving);
        var dark = ActualTheme == ElementTheme.Dark;
        var ink = new SolidColorBrush(dark ? QuietDark : QuietLight);
        UIElement? mark = Stage switch
        {
            "sending" => Symbol(ClockPath, ink),
            "sent" => Symbol(CheckPath, ink),
            "delivered" => Symbol(DoubleCheckPath, ink),
            "read" => Symbol(DoubleCheckPath, new SolidColorBrush(dark ? ReadDark : ReadLight)),
            "failed" => Glyph(AlertGlyph, dark ? Color.FromArgb(255, 255, 153, 164) : Color.FromArgb(255, 196, 43, 28)),
            "unknown" => Glyph(QuestionGlyph, dark ? Color.FromArgb(255, 252, 225, 0) : Color.FromArgb(255, 157, 93, 0)),
            _ => null,
        };
        if (mark is not null) host.Children.Add(mark);
        if (leaving is not null && mark is not null) Motion.CrossFade(leaving, 0, () => host.Children.Remove(leaving), mark);
        else if (leaving is not null) host.Children.Remove(leaving);
    }

    // Sending, sent and delivered in a quiet grey; read in the theme's full ink (white in dark, near-black in light),
    // the phone's ReceiptInk. No colour: the Windows accent can be a pale teal that reads as jarring in the dark theme,
    // and Google's blue fares no better; grey then white says read without guessing only with the grey well below white
    // (78% white is too close).
    private static readonly Color QuietDark = Color.FromArgb(107, 255, 255, 255), QuietLight = Color.FromArgb(97, 0, 0, 0);
    private static readonly Color ReadDark = Color.FromArgb(255, 255, 255, 255), ReadLight = Color.FromArgb(255, 0x1A, 0x1A, 0x1A);

    private static FontIcon Glyph(string glyph, Color color) => new() { Glyph = glyph, FontSize = 12, Foreground = new SolidColorBrush(color) };

    // A symbol at 16 px, the phone's size: its 960 grid scaled down whole, so each keeps its place in the square as the phone's do.
    private static Viewbox Symbol(string data, Brush fill) => new()
    {
        Width = 16, Height = 16,
        Child = new Canvas
        {
            Width = 960, Height = 960,
            Children = { new Microsoft.UI.Xaml.Shapes.Path { Fill = fill, Data = (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry), data) } },
        },
    };
}
