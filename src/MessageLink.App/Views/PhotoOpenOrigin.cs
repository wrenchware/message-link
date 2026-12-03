using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

// Where a photo was opened from: the thumbnail already decoded in the conversation, its rectangle on screen, and a
// way to ask for that rectangle again when the photo is put back. The viewer is its own window, so screen pixels are
// the only space both surfaces share. Nothing here reads message content; a thumbnail's own bitmap and its position
// are all that travel.
public sealed record PhotoOpenOrigin(BitmapImage Thumbnail, PhotoRect OnScreen, bool CropsToFill, Func<PhotoRect?> Locate)
{
    // Captured before the viewer window is created, while the thumbnail is still laid out and visible. Returns null
    // whenever the position cannot be established exactly, in which case the photo opens without a transition
    // instead of animating from a guess.
    internal static PhotoOpenOrigin? Capture(Image thumbnail)
    {
        if (!Motion.Enabled) return null;
        if (thumbnail.Source is not BitmapImage bitmap) return null;
        if (Measure(thumbnail) is not { } rect) return null;
        // Closing re-measures rather than reusing this rectangle: the conversation may have scrolled, the window may
        // have moved, and the row may have been recycled away entirely. A stale rectangle would shrink the photo to
        // somewhere the thumbnail no longer is.
        return new PhotoOpenOrigin(bitmap, rect, thumbnail.Stretch == Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
            () => ReferenceEquals(thumbnail.Source, bitmap) ? Measure(thumbnail) : null);
    }

    private static PhotoRect? Measure(Image thumbnail)
    {
        if (!thumbnail.IsLoaded || thumbnail.Source is null) return null;
        if (thumbnail.XamlRoot is not { IsHostVisible: true, RasterizationScale: > 0 } root) return null;
        if (!(thumbnail.ActualWidth >= 1) || !(thumbnail.ActualHeight >= 1)) return null;
        try
        {
            if (root.ContentIslandEnvironment is not { } environment) return null;
            var handle = Microsoft.UI.Win32Interop.GetWindowFromWindowId(environment.AppWindowId);
            var origin = new ScreenPoint();
            if (handle == 0 || !ClientToScreen(handle, ref origin)) return null;
            // The tile may sit inside a Viewbox that scales it; the transform accounts for that.
            var bounds = thumbnail.TransformToVisual(null)
                .TransformBounds(new Windows.Foundation.Rect(0, 0, thumbnail.ActualWidth, thumbnail.ActualHeight));
            var scale = root.RasterizationScale;
            var rect = new PhotoRect(origin.X + bounds.X * scale, origin.Y + bounds.Y * scale, bounds.Width * scale, bounds.Height * scale);
            return rect.IsEmpty ? null : rect;
        }
        catch (Exception) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)] private struct ScreenPoint { public int X, Y; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ClientToScreen(nint window, ref ScreenPoint point);
}
