using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

// The navigation probe's look at help: the tour walked stop by stop over the synthetic window (each anchored stop pointing
// at its element), its last button opening the guide, and the guide at a topic, searched, with pictures of each.
// Synthetic data only; the tour opens, reads and sends nothing, which the probe's closing check confirms.
public sealed partial class MainWindow
{
    private async Task CheckHelpAndTourAsync(Action<bool, string> check)
    {
        ShowSettings(false);
        await Task.Delay(300); Root.UpdateLayout();
        StartTour("probe");
        await Task.Delay(500);
        check(TourActive && TourView is { Title: "Welcome to Message Link" } && TourStepIndex == 0, "the tour opens on its welcome");
        await SaveWindowAsync("tour-welcome.png");
        var anchored = new List<string>();
        for (var step = 1; step < TourStepsShown.Count; step++)
        {
            NextTourStep();
            await Task.Delay(450);
            var shown = TourStepsShown[TourStepIndex];
            check(TourView is { } view && view.Title == shown.Title, $"tour stop {step} ({shown.Id}) is open with its title");
            var card = TourView!.CardRect;
            check(card.X >= 0 && card.Y >= 0 && card.Right <= Root.ActualWidth + .5 && card.Bottom <= Root.ActualHeight + .5, $"tour stop {shown.Id} card is inside the window card={card}");
            // The window's own furniture is all on screen here, so every stop that names an element points at it.
            if (shown.Target is not null and not "EmptyAddAccount")
            {
                check(TourView.TargetRect is { } hole && (TourView.Side is "below" or "above" ? TourView.ArrowTip.X >= hole.Left && TourView.ArrowTip.X <= hole.Right : TourView.ArrowTip.Y >= hole.Top && TourView.ArrowTip.Y <= hole.Bottom),
                    $"tour stop {shown.Id} points at {shown.Target} side={TourView.Side} tip={TourView.ArrowTip} hole={TourView.TargetRect}");
                anchored.Add(shown.Id);
            }
            if (shown.Id is "search" or "menu" or "filters" or "new" or "commands" or "console") await SaveWindowAsync($"tour-{shown.Id}.png");
        }
        check(anchored.Count >= 4, $"four or more stops anchored to the window: {string.Join(",", anchored)}");
        // The last stop's button ends the tour and opens the guide.
        NextTourStep();
        await Task.Delay(800);
        check(!TourActive && helpWindow is { IsClosed: false, Shown.Number: 1 }, "the last stop opens the guide at its start");
        var help = helpWindow!;
        await SaveElementAsync(help.Content, "help-start.png");
        help.Open("send later");
        await Task.Delay(500);
        check(help.Shown?.Id == "writing-and-sending" && help.PageText.Contains("Send later", StringComparison.Ordinal), "a topic opens the chapter that holds it");
        await SaveElementAsync(help.Content, "help-writing.png");
        help.Open("console");
        await Task.Delay(500);
        check(help.Shown?.Id == "the-chat-console", "the console's topic opens its chapter");
        await SaveElementAsync(help.Content, "help-console.png");
        help.Open("services");
        await Task.Delay(500);
        await SaveElementAsync(help.Content, "help-services.png");
        help.SearchFor("pair again");
        await Task.Delay(300);
        check(help.ResultCount > 0, $"searching the guide lists results count={help.ResultCount}");
        await SaveElementAsync(help.Content, "help-search.png");
        help.AppWindow.Resize(new Windows.Graphics.SizeInt32(600, 700));
        await Task.Delay(400);
        await SaveElementAsync(help.Content, "help-narrow.png");
        help.Close();
        // Skipping on the welcome ends it at once.
        StartTour("probe");
        await Task.Delay(300);
        EndTour("not_now");
        check(!TourActive && !Services.AppPreferences.TourDue, "Not now ends the tour, and it is not offered again");
    }

    private static async Task SaveElementAsync(UIElement element, string name)
    {
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        var pixels = (await bitmap.GetPixelsAsync()).ToArray();
        // Mica renders as nothing, so the picture is laid on the window's own base colour (dark here, light otherwise).
        var dark = element is FrameworkElement { ActualTheme: ElementTheme.Dark };
        var under = (byte)(dark ? 0x20 : 0xF3);
        for (var i = 0; i + 3 < pixels.Length; i += 4)
        {
            var alpha = pixels[i + 3] / 255d;
            for (var c = 0; c < 3; c++) pixels[i + c] = (byte)Math.Clamp(Math.Round(pixels[i + c] + under * (1 - alpha)), 0, 255);
            pixels[i + 3] = 255;
        }
        await SavePngAsync(pixels, bitmap.PixelWidth, bitmap.PixelHeight, name);
    }

    // The window as drawn, popups and teaching tips included, which an element render leaves out.
    private async Task SaveWindowAsync(string name)
    {
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (!GetClientRect(handle, out var client) || client.Right <= 0 || client.Bottom <= 0) return;
        int width = client.Right, height = client.Bottom;
        var screen = GetDC(0);
        var memory = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, width, height);
        var old = SelectObject(memory, bitmap);
        var pixels = new byte[width * height * 4];
        try
        {
            if (!PrintWindow(handle, memory, 1 | 2)) return;
            var info = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32 };
            GetDIBits(memory, bitmap, 0, (uint)height, pixels, ref info, 0);
        }
        finally { SelectObject(memory, old); DeleteObject(bitmap); DeleteDC(memory); ReleaseDC(0, screen); }
        for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        await SavePngAsync(pixels, width, height, name);
    }

    private static async Task SavePngAsync(byte[] pixels, int width, int height, string name)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)stream.Size);
        var bytes = new byte[(int)stream.Size];
        reader.ReadBytes(bytes);
        await File.WriteAllBytesAsync(Path.Combine(AppContext.BaseDirectory, name), bytes);
    }

    [StructLayout(LayoutKind.Sequential)] private struct ClientRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int Size, Width, Height; public short Planes, BitCount; public int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant;
        public int Colors;
    }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(nint window, out ClientRect rect);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PrintWindow(nint window, nint dc, uint flags);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint dc, int width, int height);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint item);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(nint item);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(nint dc, nint bitmap, uint start, uint lines, byte[] bits, ref BitmapInfo info, uint usage);
}
