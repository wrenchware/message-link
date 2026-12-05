using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Views;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

// Offline WinUI checks. Runs before account setup and uses only generated rows and a one-pixel fixture image.
internal sealed partial class HistoryLayoutProbe : App
{
    private Window? window;
    private readonly System.Text.StringBuilder report = new();
    // As in the normal app, services are never disposed under a view: WinUI can defer recycled-container Unloaded
    // callbacks beyond removing it, and these provider-only fakes have no external resources. Nor are they all kept:
    // each scene's services hold its closed view through the composer's and transfers' handlers, and 28 kept views made
    // each full collection pause the run for up to 3.6 s, starving the timed checks after the photo sends. Only the
    // current scene's are held; earlier ones are left to the collector, undisposed.
    private readonly SceneProviders syntheticProviders = new();
    private sealed class SceneProviders
    {
        private Microsoft.Extensions.DependencyInjection.ServiceProvider? current;
        public void Add(Microsoft.Extensions.DependencyInjection.ServiceProvider provider) => current = provider;
    }
    private int unhandledFailure;
    private string probeStep = "launch";
    private static string ResultPath => System.IO.Path.Combine(AppContext.BaseDirectory, "history-layout-probe-result.txt");
    private void ProbeStep(string step)
    {
        probeStep = step;
        PaceStep(step);
        // Also replace a previous run's report immediately: a native failure may bypass both managed catches.
        System.IO.File.WriteAllText(ResultPath, report + "RUNNING " + probeStep + Environment.NewLine);
    }
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        UnhandledException += (_, error) =>
        {
            error.Handled = true;
            if (Interlocked.Exchange(ref unhandledFailure, 1) != 0) return;
            try
            {
                report.AppendLine("FAIL unhandled synthetic probe exception during " + probeStep);
                report.AppendLine(error.Exception.ToString());
                System.IO.File.WriteAllText(ResultPath, report.ToString());
            }
            // An App.Exit here unloads more XAML while already handling an unloading fault and can recurse.
            // This isolated probe owns no accounts or helpers; terminate once after preserving its diagnostic.
            finally { Environment.Exit(1); }
        };
        ProbeStep("launch");
        var root = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Black) };
        window = new Window { Title = "Message Link synthetic history and badge test", Content = root };
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32(840, 680));
        root.Loaded += async (_, _) =>
        {
            try
            {
                // Sized in pixels, the window is 840 x 680 only on a 100% display: it opens on whichever monitor the user is
                // working on, and on a scaled one it is smaller, which narrows the 620 px rigs (a Google photo tile draws 416
                // px wide rather than 420 there). The same size in the display's own units on every monitor.
                if (root.XamlRoot?.RasterizationScale is double scale and > 1.01)
                {
                    window!.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)Math.Round(840 * scale), (int)Math.Round(680 * scale)));
                    await Task.Delay(100); root.UpdateLayout();
                }
                // Away from the pointer. It opens where the user is working, and a pointer resting over it hovers a row, whose
                // toolbar takes its column's width: a photo drew 416 px wide rather than 420 with nothing wrong.
                var moved = AwayFromPointer(window!);
                report.AppendLine($"Probe window {root.ActualWidth:0}x{root.ActualHeight:0} at scale {root.XamlRoot?.RasterizationScale:0.##}{(moved ? ", moved from under the pointer" : "")}");
                if (ProbeCpuCap.Apply() is { } capped) report.AppendLine(capped);
                // For working on one part only: MESSAGELINK_PROBE_FROM=quote runs the jump to a quote, =cold the cold
                // conversations, =window both window cases, =restore only the reopened conversation window, and
                // =history-window only kept history around a search result. A full run (the release check)
                // leaves it unset.
                var only = Environment.GetEnvironmentVariable("MESSAGELINK_PROBE_FROM");
                if (only == "incoming")
                {
                    report.AppendLine("PARTIAL run of incoming photo warming");
                    ProbeStep("incoming photo warming");
                    await ExtraCaseIncomingPhotosAsync();
                    await ExtraCaseIncomingUpgradeAsync();
                    await CheckDecodedPreviewsAsync(ProbeRoot, report);
                    return;
                }
                if (only == "lock")
                {
                    report.AppendLine("PARTIAL run of the Google encryption lines and lock");
                    ProbeStep("Google encryption lines and lock");
                    await ExtraCaseGoogleEncryptionLinesAsync();
                    return;
                }
                if (only == "pixel")
                {
                    report.AppendLine("PARTIAL run of the Google single-pixel photo placeholder");
                    ProbeStep("Google single-pixel photo placeholder");
                    await ExtraCaseGooglePixelAsync();
                    return;
                }
                if (only == "details")
                {
                    report.AppendLine("PARTIAL run of conversation Details and Accounts");
                    ProbeStep("conversation Details and Accounts");
                    await CheckDetailsPaneAsync(root, report);
                    return;
                }
                if (only == "cold")
                {
                    report.AppendLine("PARTIAL run of the cold conversations");
                    ProbeStep("actual cold conversations");
                    await CheckColdConversationAsync(root, report);
                    return;
                }
                if (only == "tall")
                {
                    report.AppendLine("PARTIAL run of the tall newest row");
                    ProbeStep("tall newest row");
                    await CheckTallNewestRowAsync(root, report);
                    return;
                }
                if (only == "photo")
                {
                    report.AppendLine("PARTIAL run of the photo send confirmation");
                    ProbeStep("photo send confirmation");
                    await CheckPhotoSendAsync(root, report);
                    return;
                }
                if (only == "leak")
                {
                    ProbeStep("leaks");
                    await CheckLeaksAsync(report);
                    return;
                }
                if (only == "restore")
                {
                    report.AppendLine("PARTIAL run of the reopened conversation window");
                    await RunExtraCasesAsync(only);
                    return;
                }
                if (only == "private")
                {
                    report.AppendLine("PARTIAL run of private reading");
                    ProbeStep("private reading");
                    await ExtraCasePrivateReadingAsync();
                    return;
                }
                if (only is "window" or "history-window")
                {
                    report.AppendLine(only == "window" ? "PARTIAL run of both history window cases" : "PARTIAL run of the history window around a search result");
                    await RunExtraCasesAsync(only);
                    return;
                }
                if (only == "drag")
                {
                    report.AppendLine("PARTIAL run of the scroll bar drag, flick and second pointer while older pages land");
                    await RunExtraCasesAsync(only);
                    return;
                }
                if (only == "switch")
                {
                    report.AppendLine("PARTIAL run of the conversation switch benchmark");
                    await RunExtraCasesAsync(only);
                    return;
                }
                if (only == "short")
                {
                    report.AppendLine("PARTIAL run of a short history at the bottom of the pane");
                    await RunExtraCasesAsync(only);
                    return;
                }
                if (only == "scheduled")
                {
                    report.AppendLine("PARTIAL run of a scheduled message sent now");
                    await RunExtraCasesAsync(only);
                    return;
                }
                if (only == "gif")
                {
                    report.AppendLine("PARTIAL run of a GIF clip looping in an open conversation");
                    await RunExtraCasesAsync(only);
                    return;
                }
                if (only == "stale")
                {
                    report.AppendLine("PARTIAL run of the stale row heights");
                    ProbeStep("stale row heights");
                    await ExtraCaseStaleRowHeightAsync();
                    return;
                }
                if (only == "quote")
                {
                    report.AppendLine("PARTIAL run from the jump to a quote");
                    ProbeStep("jump to a quote");
                    await CheckJumpToQuoteAsync(root, report);
                    await RunExtraCasesAsync();
                    return;
                }
                ProbeStep("generic history layout");
                await CheckHistoryAsync(root, report);
                ProbeStep("actual cold conversations");
                await CheckColdConversationAsync(root, report);
                ProbeStep("tall newest row");
                await CheckTallNewestRowAsync(root, report);
                ProbeStep("merged startup recovery");
                await CheckStartupRecoveryAsync(root, report);
                ProbeStep("photo send confirmation");
                await CheckPhotoSendAsync(root, report);
                ProbeStep("reading changes and composer switch");
                await CheckReadingChangesAsync(root, report);
                ProbeStep("decoded thumbnail cache");
                await CheckDecodedPreviewsAsync(root, report);
                ProbeStep("photo collage sizing");
                await PhotoCollageLayoutProbeChecks.RunAsync(root, report);
                ProbeStep("badge rendering");
                await RenderBadgesAsync(root, report);
                ProbeStep("conversation details layout");
                await CheckDetailsPaneAsync(root, report);
                ProbeStep("floating date pill");
                await CheckDatePillAsync(root, report);
                ProbeStep("jump to a quote");
                await CheckJumpToQuoteAsync(root, report);
                await RunExtraCasesAsync();
            }
            catch (Exception error) { Environment.ExitCode = 1; report.AppendLine("FAIL synthetic probe during " + probeStep); report.AppendLine(error.ToString()); }
            finally
            {
                PaceStep(null);
                System.IO.File.WriteAllText(ResultPath, report.ToString());
                window.Close(); Exit();
            }
        };
        window.Activate();
    }

    // Extension point for cases another part of the app adds without editing this file: after the probe's own cases,
    // every private instance method of this class named ExtraCase…Async that takes no parameters and returns Task runs,
    // in ordinal name order, as a step of its own (ProbeStep "extra <name>") inside the same try/report as the rest: a
    // throw fails the run under that step's name. Such a case gets the window's root grid from ProbeRoot, writes its PASS
    // lines to `report`, throws (for example through Check) to fail, and leaves the root empty for the next case.
    private Grid ProbeRoot => (Grid)(window?.Content ?? throw new InvalidOperationException("The probe window has no content."));
    private async Task RunExtraCasesAsync(string? only = null)
    {
        var extras = typeof(HistoryLayoutProbe)
            .GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly)
            .Where(method => method.IsPrivate && !method.IsGenericMethodDefinition && method.GetParameters().Length == 0 && method.ReturnType == typeof(Task) &&
                method.Name.StartsWith("ExtraCase", StringComparison.Ordinal) && method.Name.EndsWith("Async", StringComparison.Ordinal))
            .ToDictionary(method => method.Name, StringComparer.Ordinal);
        foreach (var name in HistoryProbeCases.Select(extras.Keys, only))
        {
            ProbeStep("extra " + name);
            // A delegate rather than Invoke, so a case's failure arrives as itself and not wrapped in a reflection exception.
            await extras[name].CreateDelegate<Func<Task>>(this)();
        }
    }

    private static async Task CheckHistoryAsync(Grid root, System.Text.StringBuilder report)
    {
        var rows = new ObservableCollection<FrameworkElement>();
        for (var i = 0; i < 120; i++) rows.Add(new Border { Height = 30 + i % 4 * 12, Child = new TextBlock { Text = $"Synthetic row {i}", Margin = new Thickness(10) } });
        var image = new Image { Width = 320, Height = 240, Stretch = Stretch.Uniform };
        var photo = new Grid { Width = 320, Height = 240 };
        photo.Children.Add(image); rows[112] = photo;
        var list = new ListView { ItemsSource = rows, Width = 540, Height = 420, SelectionMode = ListViewSelectionMode.None, Padding = new Thickness(0, 8, 0, 12) };
        root.Children.Add(list);
        await Task.Delay(100);
        root.UpdateLayout();
        var viewer = ConversationView.FindScrollViewer(list) ?? throw new InvalidOperationException("Missing synthetic scroller");
        var following = true;
        var adjusting = false;
        long revision = 0;
        var corrections = 0;
        void Bottom()
        {
            corrections++; adjusting = true;
            try { list.ScrollIntoView(rows.Last()); list.UpdateLayout(); viewer.ChangeView(null, viewer.ScrollableHeight, null, true); }
            finally { adjusting = false; }
        }
        using var anchor = new HistoryBottomAnchor(list, viewer, () => following && !adjusting, () => revision, Bottom);
        HistoryBottomAnchor.SetFollowing(list, following);
        Bottom(); await AtBottomAsync();
        report.AppendLine("PASS virtualized variable-height history initially reaches its end");

        // Image decode happens well after the opening settle window, in a slot whose dimensions were reserved.
        var reserved = photo.ActualHeight;
        await Task.Delay(800);
        using (var stream = new InMemoryRandomAccessStream())
        {
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, 1, 1, 96, 96, [150, 110, 65, 255]);
            await encoder.FlushAsync(); stream.Seek(0);
            var bitmap = new BitmapImage(); await bitmap.SetSourceAsync(stream); image.Source = bitmap;
        }
        list.UpdateLayout(); await AtBottomAsync();
        Check(Math.Abs(photo.ActualHeight - reserved) < 1, "image decode changed the reserved height");
        report.AppendLine("PASS delayed image decode preserves its reserved footprint and bottom position");

        // Late metadata/content above the final rows can still change layout, even when the image slot is stable.
        photo.Height = 460;
        list.UpdateLayout(); await AtBottomAsync();
        photo.Height = 180;
        list.UpdateLayout(); await AtBottomAsync();
        list.Height = 300;
        list.UpdateLayout(); await AtBottomAsync();
        rows.Add(new Border { Height = 90, Child = new TextBlock { Text = "Synthetic incoming row" } });
        list.UpdateLayout(); await AtBottomAsync();
        report.AppendLine("PASS late growth, shrink, viewport resize and an incoming row stay bottom-aligned");

        following = false; revision++;
        HistoryBottomAnchor.SetFollowing(list, false);
        viewer.ChangeView(null, Math.Max(0, viewer.ScrollableHeight - 250), null, true);
        await Task.Delay(150); list.UpdateLayout();
        var before = corrections;
        var position = viewer.VerticalOffset;
        image.Source = null; photo.Height += 100;
        list.UpdateLayout(); await Task.Delay(150);
        Check(corrections == before && viewer.ScrollableHeight - viewer.VerticalOffset > 100, "history was pulled down while reading older rows");
        Check(Math.Abs(viewer.VerticalOffset - position) < 2, "visible history moved on a late row resize");
        report.AppendLine("PASS older-history reading remains anchored when a media row changes");

        viewer.ChangeView(null, Math.Max(0, viewer.ScrollableHeight - 32), null, true);
        await Task.Delay(100); list.UpdateLayout();
        before = corrections;
        image.Source = null; list.UpdateLayout(); await Task.Delay(100);
        Check(corrections == before && viewer.ScrollableHeight - viewer.VerticalOffset > 20, "a small upward scroll was undone");
        report.AppendLine("PASS a deliberate small upward scroll is not pulled back to the end");

        following = true; revision++;
        HistoryBottomAnchor.SetFollowing(list, true);
        Bottom(); await AtBottomAsync();
        var idle = corrections;
        for (var i = 0; i < 5; i++) { list.UpdateLayout(); await Task.Delay(20); }
        Check(corrections == idle, "stable history kept scheduling scrolls");
        report.AppendLine("PASS stable layout schedules no repeated corrections");
        anchor.Dispose();
        list.Height -= 70; list.UpdateLayout(); await Task.Delay(100);
        Check(corrections == idle, "disposed history still corrected its viewport");
        report.AppendLine("PASS disposed history cancels layout observation");
        root.Children.Clear();

        async Task AtBottomAsync()
        {
            for (var i = 0; i < 80; i++)
            {
                await Task.Delay(25); list.UpdateLayout();
                if (viewer.ScrollableHeight - viewer.VerticalOffset < 1) return;
            }
            throw new InvalidOperationException($"Bottom gap remained: {viewer.ScrollableHeight - viewer.VerticalOffset:0.0}");
        }
    }

    private static async Task CheckDecodedPreviewsAsync(Grid root, System.Text.StringBuilder report)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        var pixels = new byte[80 * 160 * 4];
        for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = 120; pixels[i + 1] = 80; pixels[i + 2] = 40; pixels[i + 3] = 255; }
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, 80, 160, 96, 96, pixels);
        await encoder.FlushAsync(); stream.Seek(0);
        using var input = new DataReader(stream.GetInputStreamAt(0));
        await input.LoadAsync((uint)stream.Size);
        var png = new byte[stream.Size]; input.ReadBytes(png);
        var reader = new PreviewReader(png);
        // A video-still attachment uses the same thumbnail control and decode path without requiring account DI
        // for the photograph's Copy menu. The reader returns only this generated PNG and has no network access.
        var attachment = new MessageLink.Core.Messaging.MessageAttachment("Synthetic preview", "video", "video/mp4", png.Length,
            false, false, false, "synthetic-preview", "synthetic:one", Width: 800, Height: 1600);
        var first = await ShowAsync(reader, attachment);
        var footprint = first.ActualHeight;
        Check(footprint > 300 && footprint <= 320, "portrait did not reserve its known aspect ratio");
        for (var i = 0; i < 8; i++)
        {
            var restored = await ShowAsync(reader, attachment);
            Check(Math.Abs(restored.ActualHeight - footprint) < 1, "revisited preview changed its footprint");
        }
        Check(reader.Reads == 1, "revisiting a decoded photo read or decoded it again");
        report.AppendLine("PASS eight media revisits reuse the decoded preview with one read and an unchanged portrait footprint");
        await ShowAsync(reader, attachment with { SourceUrl = "synthetic:two" });
        await ShowAsync(reader, attachment with { Width = 1600, Height = 800 });
        Check(reader.Reads == 3, "different source or preview size reused a stale bitmap");
        var independent = new PreviewReader(png);
        await ShowAsync(independent, attachment);
        Check(independent.Reads == 1, "independent media readers shared a decoded image");
        report.AppendLine("PASS decoded previews isolate source changes, display sizes and media readers");
        root.Children.Clear();

        async Task<AttachmentImage> ShowAsync(PreviewReader media, MessageLink.Core.Messaging.MessageAttachment value)
        {
            root.Children.Clear();
            await Task.Delay(30);
            var tile = new AttachmentImage(media, value) { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            root.Children.Add(tile);
            for (var attempt = 0; attempt < 80; attempt++)
            {
                await Task.Delay(25); root.UpdateLayout();
                if (Decoded(tile)) return tile;
            }
            throw new InvalidOperationException("Synthetic thumbnail did not decode");
        }
        static bool Decoded(DependencyObject item)
        {
            if (item is Image { Source: BitmapImage }) return true;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
                if (Decoded(VisualTreeHelper.GetChild(item, i))) return true;
            return false;
        }
    }

    private sealed class PreviewReader(byte[] png) : MessageLink.Core.Services.IMediaReader
    {
        public int Reads;
        public Task<byte[]> ReadImageAsync(MessageLink.Core.Messaging.MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
        { cancellationToken.ThrowIfCancellationRequested(); Reads++; return Task.FromResult(png); }
    }

    private static async Task RenderBadgesAsync(Grid root, System.Text.StringBuilder report)
    {
        var samples = new StackPanel { Width = 780, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        {
            var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 24, Padding = new Thickness(24), RequestedTheme = theme,
                Background = new SolidColorBrush(theme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 40, 40, 40) : Windows.UI.Color.FromArgb(255, 244, 244, 244)) };
            foreach (var name in new[] { "Google Messages", "Messenger", "Google Voice", "Instagram" })
            {
                var sample = new StackPanel { Spacing = 14, Width = 150 };
                sample.Children.Add(new TextBlock { Text = name, FontSize = 13 });
                var avatar = new Grid { Width = 42, Height = 42, HorizontalAlignment = HorizontalAlignment.Left };
                avatar.Children.Add(new Border { CornerRadius = new CornerRadius(21), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 80, 112, 122)),
                    Child = new TextBlock { Text = "A", FontSize = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } });
                avatar.Children.Add(new ServiceBadge { Network = name, Width = 18, Height = 18, Margin = new Thickness(0, 0, -3, -3), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom });
                sample.Children.Add(avatar);
                sample.Children.Add(new ServiceBadge { Network = name, Width = 54, Height = 54, HorizontalAlignment = HorizontalAlignment.Left });
                strip.Children.Add(sample);
            }
            samples.Children.Add(strip);
        }
        root.Children.Add(samples);
        await Task.Delay(100); root.UpdateLayout();
        foreach (var scale in new[] { 1.0, 1.5, 2.0 })
        {
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(samples, (int)(samples.ActualWidth * scale), (int)(samples.ActualHeight * scale));
            var pixels = await bitmap.GetPixelsAsync();
            using var reader = DataReader.FromBuffer(pixels);
            var bytes = new byte[pixels.Length]; reader.ReadBytes(bytes);
            using var output = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96 * scale, 96 * scale, bytes);
            await encoder.FlushAsync(); output.Seek(0);
            using var result = new DataReader(output.GetInputStreamAt(0));
            await result.LoadAsync((uint)output.Size);
            var png = new byte[output.Size]; result.ReadBytes(png);
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(AppContext.BaseDirectory, $"service-badges-{scale * 100:0}.png"), png);
        }
        report.AppendLine("PASS rendered actual badge controls in both themes at 100, 150 and 200 percent");
    }
    private static void Check(bool value, string failure) { if (!value) throw new InvalidOperationException(failure); }
}
