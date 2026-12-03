using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

internal static class SavedMessagesLayoutProbeChecks
{
    internal static async Task RunAsync(Grid root, System.Text.StringBuilder report)
    {
        root.Children.Clear();
        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        foreach (var size in new[] { (Width: 360d, Height: 620d), (Width: 720d, Height: 756d) })
        {
            var now = new DateTimeOffset(2026, 9, 22, 12, 0, 0, TimeSpan.Zero);
            var records = Enumerable.Range(1, 3).Select(i =>
            {
                var message = new ChatMessage("saved-" + i, "synthetic:saved", "synthetic-person", "Alex", now, i.ToString(),
                    "Synthetic saved message " + i + (i == 1 ? ". " + string.Join(" ", Enumerable.Repeat("A longer local preview stays readable.", 12)) : ""),
                    "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
                var chat = new ChatSummary(message.ChatId, "synthetic-account", "Alex Morgan", "Messenger", "single", now, 0,
                    false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 1);
                return new SavedMessage("synthetic-scope", chat, message, now.AddMinutes(-i));
            }).ToArray();
            var removed = new List<string>();
            var reject = false;
            var view = new SavedMessagesView(records, async saved =>
            {
                await Task.Delay(10);
                if (reject) return false;
                removed.Add(saved.Message.Id); return true;
            });
            var dialog = SavedMessagesDialog.Create(root.XamlRoot, view, size.Width, size.Height);
            dialog.RequestedTheme = theme;
            var shown = dialog.ShowAsync();
            try
            {
                await Task.Delay(180); view.UpdateLayout();
                var surface = Descendants(dialog).OfType<Border>().FirstOrDefault(b => b.Name == "BackgroundElement")
                    ?? throw new InvalidOperationException("Saved Messages did not show its native dialog surface.");
                Check(!view.ProbeRemove.IsEnabled && !view.ProbeCopy.IsEnabled && !dialog.IsPrimaryButtonEnabled,
                    "Saved actions were enabled without a selection.");
                view.ProbeList.SelectedIndex = 0;
                await Task.Delay(60); view.UpdateLayout();
                Check(view.ProbeRemove.IsEnabled && view.ProbeCopy.IsEnabled && dialog.IsPrimaryButtonEnabled,
                    "Selecting a saved message did not enable its actions.");
                Check(view.ProbeList.ActualHeight >= 70, "A long saved preview displaced the message list.");
                foreach (var element in new FrameworkElement[] { view, view.ProbeRemove, view.ProbeCopy, (FrameworkElement)view.Children.Last() })
                {
                    var bounds = element.TransformToVisual(surface).TransformBounds(new(0, 0, element.ActualWidth, element.ActualHeight));
                    Check(bounds.X >= -1 && bounds.Y >= -1 && bounds.Right <= surface.ActualWidth + 1 && bounds.Bottom <= surface.ActualHeight + 1,
                        "A saved-message action or footer was clipped by the native dialog.");
                }
                var selectedContainer = (ListViewItem)view.ProbeList.ContainerFromIndex(0);
                Check(Descendants(selectedContainer).OfType<Border>().Any(p => p.Name == "SavedRowSurface" && p.CornerRadius.TopLeft >= 8),
                    "The actual saved-row surface did not receive rounded corners.");
                await CheckRoundedPixelsAsync(selectedContainer);
                foreach (var text in view.ProbeSecondaryText)
                {
                    var color = (text.Foreground as SolidColorBrush)?.Color;
                    Check(color is { A: > 0 } ink && (theme == ElementTheme.Light
                        ? ink.R + ink.G + ink.B < 384 : ink.R + ink.G + ink.B > 384),
                        "Saved secondary text used ink from the wrong dialog theme.");
                }
                await SaveAsync(surface, $"saved-messages-{theme.ToString().ToLowerInvariant()}-{size.Width:0}.png");
                // Each step waits for the state it checks, up to 2 s, instead of a fixed 50-80 ms: a removal goes through an
                // awaited delete and a dispatcher turn, and on a loaded thread 80 ms fell short now and then.
                async Task Settled(Func<bool> done)
                {
                    for (var waited = 0; waited < 2000 && !done(); waited += 20) await Task.Delay(20);
                    view.UpdateLayout();
                }
                Invoke(new ButtonAutomationPeer(view.ProbeRemove));
                await Settled(() => removed.Count == 1 && view.ProbeList.Items.Count == 2);
                Check(removed.SequenceEqual(["saved-1"]) && view.ProbeList.Items.Count == 2 && view.Selected is null &&
                    !view.ProbeRemove.IsEnabled && !dialog.IsPrimaryButtonEnabled, "Toolbar Unsave left a stale selection or removed the wrong message.");

                view.ProbeQuery.Text = "Synthetic saved message 3";
                await Settled(() => view.ProbeList.Items.Count == 1);
                Check(view.ProbeList.Items.Count == 1 && view.Selected is null, "Saved search selected an unrelated message.");
                var container = (ListViewItem)view.ProbeList.ContainerFromIndex(0);
                var menu = container.ContextFlyout as MenuFlyout ?? throw new InvalidOperationException("Saved row has no context menu.");
                // Waited for by its Opened event: a menu shown while the probe window is losing activation (the PC in use)
                // can close at once, and its item then invoked nothing. Shown once more if so; a second loss says so.
                var opened = false;
                menu.Opened += (_, _) => opened = true;
                for (var attempt = 0; attempt < 2 && !opened; attempt++)
                {
                    menu.ShowAt(container);
                    await Settled(() => opened);
                }
                Check(opened, "Context Unsave did not remove its unselected filtered row (its menu did not open twice: focus taken).");
                var item = menu.Items.OfType<MenuFlyoutItem>().Single();
                Check(item.Text == "Unsave", "Saved context menu has no Unsave action.");
                Invoke(new MenuFlyoutItemAutomationPeer(item));
                menu.Hide();
                await Settled(() => removed.Count == 2 && view.ProbeList.Items.Count == 0);
                Check(removed.SequenceEqual(["saved-1", "saved-3"]) && view.ProbeList.Items.Count == 0 && view.Selected is null,
                    $"Context Unsave did not remove its unselected filtered row (removed={string.Join(",", removed)}, rows={view.ProbeList.Items.Count}).");
                view.ProbeQuery.Text = "";
                await Settled(() => view.ProbeList.Items.Count == 1);
                view.ProbeList.SelectedIndex = 0;
                reject = true;
                Invoke(new ButtonAutomationPeer(view.ProbeRemove));
                await Settled(() => view.ProbeStatus.Contains("account changed"));
                Check(view.ProbeList.Items.Count == 1 && view.ProbeStatus.Contains("account changed") && removed.Count == 2,
                    "An account change removed a bookmark from the visible list.");
                reject = false;
                Invoke(new ButtonAutomationPeer(view.ProbeRemove));
                await Settled(() => view.ProbeList.Items.Count == 0 && !view.ProbeRemove.IsEnabled);
                Check(view.ProbeList.Items.Count == 0 && view.Selected is null && !view.ProbeRemove.IsEnabled &&
                    !view.ProbeCopy.IsEnabled && !dialog.IsPrimaryButtonEnabled, "Removing the last bookmark left stale actions.");
                report.AppendLine($"PASS native Saved Messages bounds, toolbar/context Unsave, search and account guard theme={theme} width={size.Width:0}");
            }
            finally { dialog.Hide(); await shown; }
        }
    }

    private static void Invoke(AutomationPeer peer) => ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    private static IEnumerable<DependencyObject> Descendants(DependencyObject item)
    {
        yield return item;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
            foreach (var descendant in Descendants(VisualTreeHelper.GetChild(item, i))) yield return descendant;
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static async Task CheckRoundedPixelsAsync(FrameworkElement row)
    {
        var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(row);
        var pixels = await bitmap.GetPixelsAsync(); using var reader = DataReader.FromBuffer(pixels);
        var bytes = new byte[pixels.Length]; reader.ReadBytes(bytes);
        var scale = bitmap.PixelWidth / row.ActualWidth;
        var y = Math.Clamp((int)scale, 0, bitmap.PixelHeight - 1);
        var corner = (y * bitmap.PixelWidth + Math.Clamp((int)scale, 0, bitmap.PixelWidth - 1)) * 4;
        var filled = (y * bitmap.PixelWidth + Math.Clamp((int)(12 * scale), 0, bitmap.PixelWidth - 1)) * 4;
        Check(Enumerable.Range(0, 4).Any(i => Math.Abs(bytes[corner + i] - bytes[filled + i]) >= 3),
            "The saved-row raster remained square at its top corner.");
    }
    private static async Task SaveAsync(FrameworkElement sample, string name)
    {
        var bitmap = new RenderTargetBitmap(); await bitmap.RenderAsync(sample);
        var pixels = await bitmap.GetPixelsAsync(); using var reader = DataReader.FromBuffer(pixels);
        var bytes = new byte[pixels.Length]; reader.ReadBytes(bytes);
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, bytes);
        await encoder.FlushAsync(); output.Seek(0);
        using var result = new DataReader(output.GetInputStreamAt(0)); await result.LoadAsync((uint)output.Size);
        var png = new byte[output.Size]; result.ReadBytes(png);
        System.IO.File.WriteAllBytes(System.IO.Path.Combine(AppContext.BaseDirectory, name), png);
    }
}
