using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Views;
using MessageLink.Presentation.Services;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

// The App constructor supplies XAML resources only. Overriding OnLaunched bypasses DI, accounts and messaging.
internal sealed class PhotoTransitionProbe : App
{
    private Window? window, photoWindow;
    private readonly CancellationTokenSource lifetime = new();
    private readonly string resultPath = System.IO.Path.Combine(AppContext.BaseDirectory, "photo-probe-result.txt");
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var canvas = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.LightGoldenrodYellow) };
        var status = new TextBlock { Text = "Synthetic viewer integration test", Foreground = new SolidColorBrush(Microsoft.UI.Colors.Black), Margin = new Thickness(20), FontSize = 20 };
        canvas.Children.Add(status);
        window = new Window { Title = "Message Link synthetic photo probe", Content = canvas };
        window.AppWindow.MoveAndResize(new RectInt32(100, 100, 1100, 800));
        window.Closed += (_, _) => { lifetime.Cancel(); photoWindow?.Close(); Exit(); };
        canvas.Loaded += async (_, _) =>
        {
            try
            {
                System.IO.File.WriteAllText(resultPath, "Running synthetic viewer tests\n");
                var bitmap = await CreateBitmapAsync();
                var tile = new Image { Source = bitmap, Stretch = Stretch.UniformToFill, Width = 160, Height = 120,
                    Margin = new Thickness(230, 250, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
                canvas.Children.Insert(0, tile);
                await RunViewerAsync(bitmap, 15000, false);
                Record("PASS: compositor opening, full-photo handoff, compositor closing");
                await RunViewerAsync(bitmap, 0, true);
                Record("PASS: close during opening releases host and pending growth");
                await RunViewerAsync(bitmap, 0, false, unavailable: true);
                Record("PASS: unavailable compositor falls back to a usable viewer and plain close");
                for (var i = 0; i < 10; i++) await RunViewerAsync(bitmap, 50, false);
                Record("PASS: 10 repeated open/close cycles");
                status.Text = "PASS: open, close, cancellation and 10 repeat cycles";
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { status.Text = $"FAIL: {error.GetType().Name}: {error.Message}"; Record(error.ToString()); }
        };
        window.Activate();
    }
    private void Record(string result) => System.IO.File.AppendAllText(resultPath, result + "\n");

    private async Task RunViewerAsync(BitmapImage bitmap, int holdMilliseconds, bool cancel, bool unavailable = false)
    {
        lifetime.Token.ThrowIfCancellationRequested();
        var viewer = new MediaViewer();
        var owner = photoWindow = new Window { Title = "Synthetic expanded photo", Content = viewer };
        ((OverlappedPresenter)owner.AppWindow.Presenter).SetBorderAndTitleBar(false, false);
        owner.AppWindow.MoveAndResize(new RectInt32(300, 200, 640, 480));
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(owner);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = false;
        var hosts = 0;
        var completedBefore = CompositionPhotoTransition.ProbeCompletedAnimations;
        viewer.TransitionHidden += hidden =>
        {
            SetWindowRgn(handle, hidden ? CreateRectRgn(0, 0, 0, 0) : 0, true);
            var policy = hidden ? 1u : 0u;
            DwmSetWindowAttribute(handle, 2, ref policy, 4);
        };
        viewer.CreateTransition = (source, rect, plan) =>
        {
            hosts++;
            if (unavailable) throw new InvalidOperationException("Synthetic composition initialization failure.");
            var scale = (float)viewer.XamlRoot.RasterizationScale;
            // Use the actual client origin (the production MediaWindow removes the nonclient inset).
            var origin = new Point(); ClientToScreen(handle, ref origin);
            return new(handle, source, rect, new(origin.X, origin.Y, (int)(viewer.ActualWidth * scale), (int)(viewer.ActualHeight * scale)), plan, scale)
            { ProbeMilliseconds = holdMilliseconds == 15000 ? 6000 : null };
        };
        viewer.Dismissed += (_, _) => { if (!closing) owner.Close(); };
        owner.Closed += (_, _) => { closing = true; viewer.Close(); owner.Content = null; closed.TrySetResult(); };
        SetWindowRgn(handle, CreateRectRgn(0, 0, 0, 0), true);
        owner.Activate();
        await Task.Delay(100, lifetime.Token);
        viewer.UpdateLayout();
        var landing = PhotoOpenTransition.Fit(4.0 / 3, viewer.ActualWidth, viewer.ActualHeight);
        var plan = new PhotoOpenPlan(new(30, 150, 160, 120), new(30, 150, 160, 120), landing);
        var opened = viewer.ProbeOpenAsync(bitmap, plan);
        if (cancel)
        {
            await Task.Delay(80, lifetime.Token);
            viewer.Close();
        }
        await opened.WaitAsync(TimeSpan.FromSeconds(10), lifetime.Token);
        if (!cancel)
        {
            await Task.Delay(holdMilliseconds, lifetime.Token);
            if (!viewer.BeginClose()) throw new InvalidOperationException("Close animation did not start.");
        }
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), lifetime.Token);
        await Task.Delay(50, lifetime.Token);
        if (viewer.ProbeTransitionActive) throw new InvalidOperationException("Transition survived window close.");
        if (hosts != (cancel ? 1 : 2)) throw new InvalidOperationException($"Unexpected host count: {hosts}.");
        if (CompositionPhotoTransition.ProbeCompletedAnimations - completedBefore != (cancel || unavailable ? 0 : 2))
            throw new InvalidOperationException("An animation fell back instead of completing on the compositor.");
        photoWindow = null;
    }

    private static async Task<BitmapImage> CreateBitmapAsync()
    {
        const int width = 800, height = 600;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var offset = (y * width + x) * 4;
            var grid = x % 100 < 4 || y % 100 < 4;
            pixels[offset] = grid ? (byte)255 : (byte)(x * 255 / width);
            pixels[offset + 1] = grid ? (byte)255 : (byte)(y * 255 / height);
            pixels[offset + 2] = grid ? (byte)255 : (byte)120;
            pixels[offset + 3] = 255;
        }
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, width, height, 96, 96, pixels);
        await encoder.FlushAsync(); stream.Seek(0);
        var bitmap = new BitmapImage(); await bitmap.SetSourceAsync(stream); return bitmap;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref Point point);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint window, nint region, bool redraw);
    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint window, uint attribute, ref uint value, uint size);
}
