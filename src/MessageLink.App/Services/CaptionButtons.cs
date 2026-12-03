using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MessageLink.App.Services;

// The minimize, maximize and close glyphs in the color of the title bar's own icons (ChromeIconBrush), the same whether
// the window is active or not. In full text white they read brighter than every icon beside them (255 against 170 in the
// dark theme). Windows draws these glyphs opaque and ignores alpha, so a translucent icon color is
// blended over the window's own surface first.
internal static class CaptionButtons
{
    internal static void Match(AppWindow window, Brush? icon, Brush? surface)
    {
        if (icon is not SolidColorBrush { Color: var color } brush) return;
        var alpha = color.A / 255.0 * brush.Opacity;
        var under = surface is SolidColorBrush { Color: var back } ? back : Color.FromArgb(255, 0, 0, 0);
        byte Mix(byte top, byte bottom) => (byte)Math.Round(top * alpha + bottom * (1 - alpha));
        var shown = Color.FromArgb(255, Mix(color.R, under.R), Mix(color.G, under.G), Mix(color.B, under.B));
        window.TitleBar.ButtonForegroundColor = shown;
        window.TitleBar.ButtonInactiveForegroundColor = shown;
    }
}
