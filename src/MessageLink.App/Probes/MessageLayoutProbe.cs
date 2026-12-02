using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Views;

namespace MessageLink.App;

// Offline WinUI layout/allocation regression: no DI, profiles, helpers or real conversations are opened.
internal sealed class MessageLayoutProbe : App
{
    private Window? window;
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var root = new Grid();
        window = new Window { Title = "Message Link synthetic layout test", Content = root };
        root.Loaded += async (_, _) =>
        {
            await Task.Yield();
            var report = new System.Text.StringBuilder();
            try
            {
                foreach (var width in new[] { 280d, 620d })
                foreach (var headerVisible in new[] { false, true })
                foreach (var kind in new[] { "text", "photo", "captioned-photo", "link-card" })
                {
                    var content = new Grid { Width = width, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
                    content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
                    content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    var body = new StackPanel { Spacing = 2, Margin = new Thickness(0, 7, 0, 0) };
                    Grid.SetColumn(body, 1);
                    content.Children.Add(body);
                    body.Children.Add(new Border { Height = 18, Margin = new Thickness(2, 0, 2, 2), Visibility = headerVisible ? Visibility.Visible : Visibility.Collapsed });
                    body.Children.Add(new Border { Height = 35, Margin = new Thickness(0, 0, 20, -11) }); // reply
                    var bubble = new Border { Child = new TextBlock { Text = "Synthetic layout sample that wraps in a narrow message bubble.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(14, 10, 14, 10) }, Visibility = kind == "photo" ? Visibility.Collapsed : Visibility.Visible };
                    var media = new StackPanel { Margin = new Thickness(0, 2, 0, 0), Visibility = kind == "text" ? Visibility.Collapsed : Visibility.Visible };
                    media.Children.Add(new Border { Height = 180 });
                    body.Children.Add(bubble);
                    body.Children.Add(media);
                    body.Children.Add(new Border { Height = 20 }); // footer is not part of the toolbar's centre
                    root.Children.Clear();
                    root.Children.Add(content);
                    root.UpdateLayout();
                    FrameworkElement first = kind is "photo" or "captioned-photo" ? media : bubble;
                    FrameworkElement last = kind == "text" ? bubble : media;
                    double OldTop()
                    {
                        var start = first.TransformToVisual(content).TransformPoint(default).Y;
                        var end = last.TransformToVisual(content).TransformPoint(default).Y + last.ActualHeight;
                        return Math.Max(0, Math.Round(start + (end - start - 32) / 2));
                    }
                    double NewTop() => MessageToolbarLayout.Top(body, first, last);
                    if (Math.Abs(OldTop() - NewTop()) > .5) throw new InvalidOperationException($"Placement mismatch: {kind}, {width}, {headerVisible}");
                    // Warm interop/JIT caches before measuring repeated layout calls, not one-time setup.
                    for (var i = 0; i < 100; i++) { OldTop(); NewTop(); }
                    const int iterations = 2000;
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    for (var i = 0; i < iterations; i++) OldTop();
                    var oldBytes = GC.GetAllocatedBytesForCurrentThread() - before;
                    before = GC.GetAllocatedBytesForCurrentThread();
                    for (var i = 0; i < iterations; i++) NewTop();
                    var newBytes = GC.GetAllocatedBytesForCurrentThread() - before;
                    if (newBytes > 1024 || oldBytes < newBytes + iterations * 100) throw new InvalidOperationException($"Allocation regression: old={oldBytes}, new={newBytes}");
                    report.AppendLine($"PASS kind={kind} width={width} header={headerVisible} old_bytes={oldBytes} new_bytes={newBytes} iterations={iterations}");
                }
            }
            catch (Exception error) { Environment.ExitCode = 1; report.AppendLine(error.ToString()); }
            finally
            {
                System.IO.File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "message-layout-probe-result.txt"), report.ToString());
                window.Close();
                Exit();
            }
        };
        window.Activate();
    }
}
