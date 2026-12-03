using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MessageLink.App;

// The Ctrl+Tab switcher's card on its own, with synthetic conversations, in both themes, laid out as Alt+Tab is: tiles
// left to right at RecentSwitcherStrip's size, a 64 px round avatar centred in each with its service badge (or the
// service's name when badges are off), a long name trimmed on one line, the frame moving one tile per Tab (wrapping as
// RecentConversations.Step does) on a card whose size never changes as it moves, and in a narrow window fewer tiles with
// the framed one scrolled into view. Synthetic names, no account.
internal static class RecentSwitcherProbeChecks
{
    internal static async Task RunAsync(Grid root, System.Text.StringBuilder report)
    {
        var at = new DateTimeOffset(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);
        ChatSummary Chat(string id, string title, string network) => new(id, "synthetic", title, network, "single", at, 0, false, false, false,
            false, null, null, [], null, null, ChatCapabilities.Unknown, [], 1);
        var entries = new[]
        {
            new RecentSwitcherEntry(Chat("synthetic:switch-1", "Alex Morgan", "Messenger"), "Messenger"),
            new RecentSwitcherEntry(Chat("synthetic:switch-2", "A conversation with a very long name that cannot fit on one line of the switcher", "Google Messages"), "Google Messages"),
            new RecentSwitcherEntry(Chat("synthetic:switch-3", "Jordan Lee", "Instagram"), "Instagram"),
            new RecentSwitcherEntry(Chat("synthetic:switch-4", "Sam Rivera", "Google Voice"), "Google Voice", ShowBadge: false),
        };
        var edge = RecentSwitcherStrip.Inset + RecentSwitcherStrip.Stroke;
        foreach (var theme in new[] { ElementTheme.Dark, ElementTheme.Light })
        {
            var view = new RecentSwitcherView { RequestedTheme = theme };
            var surface = new Grid { Padding = new Thickness(24), RequestedTheme = theme, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(theme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 32, 32, 32) : Windows.UI.Color.FromArgb(255, 245, 245, 245)) };
            surface.Children.Add(view);
            root.Children.Clear(); root.Children.Add(surface);
            view.SetEntries(entries, 1);
            await Task.Delay(150); root.UpdateLayout();

            var width = RecentSwitcherStrip.Width(entries.Length);
            Check(view.VisibleCount == entries.Length, "A wide window did not show every tile.");
            Check(Math.Abs(view.ActualWidth - width) < .5 && Math.Abs(view.PanelWidth - width) < .5, "The switcher is not its tiles plus its padding wide.");
            Check(Math.Abs(view.ActualHeight - RecentSwitcherStrip.Height) < .5, "The switcher is not one tile plus its padding high.");
            Check(view.Rows.Count == entries.Length, "The switcher did not list every conversation.");
            var shortTitle = view.Rows[0].Title;
            for (var i = 0; i < view.Rows.Count; i++)
            {
                var tile = view.Rows[i];
                Check(Math.Abs(tile.Element.ActualWidth - RecentSwitcherStrip.TileWidth) < .5 && Math.Abs(tile.Element.ActualHeight - RecentSwitcherStrip.TileHeight) < .5,
                    "A switcher tile is not its fixed size.");
                // Left to right in a row, newest first, just inside the card's padding.
                var place = tile.Element.TransformToVisual(view).TransformPoint(new(0, 0));
                Check(Math.Abs(place.X - (edge + i * (RecentSwitcherStrip.TileWidth + RecentSwitcherStrip.Spacing))) < .5 && Math.Abs(place.Y - edge) < .5,
                    "The tiles are not in one row inside the card's padding.");
                Check(Math.Abs(tile.Avatar.ActualWidth - RecentSwitcherView.AvatarSize) < .5 && Math.Abs(tile.Avatar.ActualHeight - RecentSwitcherView.AvatarSize) < .5,
                    "The switcher's avatar is not 64 px.");
                var face = tile.Avatar.TransformToVisual(tile.Element).TransformPoint(new(0, 0));
                Check(Math.Abs(face.X + RecentSwitcherView.AvatarSize / 2 - RecentSwitcherStrip.TileWidth / 2) < .5, "An avatar is not centred in its tile.");
                Check(Math.Abs(tile.Title.ActualHeight - shortTitle.ActualHeight) < .5, "A title took more than one line.");
                var bounds = tile.Title.TransformToVisual(tile.Element).TransformBounds(new(0, 0, tile.Title.ActualWidth, tile.Title.ActualHeight));
                Check(bounds.Left >= -.5 && bounds.Right <= tile.Element.ActualWidth + .5 && bounds.Bottom <= tile.Element.ActualHeight + .5, "A title runs past its tile.");
                var badged = entries[i].ShowBadge;
                Check((tile.Badge.Visibility == Visibility.Visible) == badged && (tile.Service.Visibility == Visibility.Visible) == !badged,
                    "A tile shows neither or both of its service badge and its service's name.");
            }
            Check(view.Rows[1].Title.IsTextTrimmed && !view.Rows[0].Title.IsTextTrimmed, "The long title was not trimmed, or a short one was.");

            // One Tab, one tile, wrapping at the end; the card keeps its size throughout.
            var index = 1;
            foreach (var delta in new[] { 1, 1, 1, -1, -1 })
            {
                var next = RecentConversations.Step(entries.Length, index, delta);
                Check(Math.Abs(next - index) == 1 || Math.Abs(next - index) == entries.Length - 1, "A step moved more than one tile.");
                view.Highlight(next);
                await Task.Delay(20); root.UpdateLayout();
                Check(view.Highlighted == next, "The frame did not move to the next tile.");
                for (var i = 0; i < view.Rows.Count; i++)
                    Check((view.Rows[i].Highlight.Visibility == Visibility.Visible) == (i == next), "Other than exactly one tile is framed.");
                Check(Math.Abs(view.ActualWidth - width) < .5 && Math.Abs(view.ActualHeight - RecentSwitcherStrip.Height) < .5, "The switcher changed size as the frame moved.");
                index = next;
            }
            await SaveAsync(surface, $"recent-switcher-{theme.ToString().ToLowerInvariant()}.png");
            report.AppendLine($"PASS native recent switcher one row of tiles, 64 px centred avatars, badges or service names, one-line titles, one tile per step, fixed size theme={theme}");

            // The next use, in another order: every tile and its avatar are the ones already made, so no avatar starts a
            // second picture pass (which, for a conversation with no picture kept, would ask its service again).
            var avatars = view.Rows.ToDictionary(tile => tile.Avatar.ChatId!, tile => tile.Avatar);
            Check(view.LastBuilt == entries.Length, "The first use did not build one tile per conversation.");
            view.SetEntries(Enumerable.Reverse(entries).ToArray(), 1);
            await Task.Delay(20); root.UpdateLayout();
            Check(view.LastBuilt == 0, "The next use built tiles again.");
            Check(view.Rows.Count == entries.Length && view.Rows.All(tile => ReferenceEquals(avatars[tile.Avatar.ChatId!], tile.Avatar)), "The next use did not reuse each conversation's avatar.");
            Check(view.Rows[0].Avatar.ChatId == entries[^1].Chat.Id, "The reused tiles are not in the new order.");
            Check(view.Highlighted == 1 && view.Rows.Count(tile => tile.Highlight.Visibility == Visibility.Visible) == 1, "The reused tiles kept an old frame.");
            Check(Math.Abs(view.ActualWidth - width) < .5, "The reused tiles changed the switcher's size.");
            report.AppendLine($"PASS native recent switcher reuses each conversation's tile and avatar on the next use theme={theme}");

            // A narrow window: fewer tiles at once, and the framed one always scrolled into view, back to the start on a wrap.
            var many = Enumerable.Range(1, 8).Select(n => new RecentSwitcherEntry(Chat("synthetic:narrow-" + n, "Person " + n, "Messenger"), "Messenger")).ToArray();
            view.SetEntries(many, 0, 400);
            await Task.Delay(50); root.UpdateLayout();
            var shown = RecentSwitcherStrip.Visible(many.Length, 400);
            Check(view.VisibleCount == shown && shown == 3 && Math.Abs(view.ActualWidth - RecentSwitcherStrip.Width(shown)) < .5, "A narrow window did not take fewer tiles.");
            foreach (var target in new[] { 5, 7, 0 })
            {
                view.Highlight(target);
                await Task.Delay(50); root.UpdateLayout();
                var left = view.Rows[target].Element.TransformToVisual(view).TransformPoint(new(0, 0)).X;
                Check(left >= edge - .5 && left + RecentSwitcherStrip.TileWidth <= view.ActualWidth - edge + .5, $"The framed tile {target} is not scrolled into view.");
            }
            await SaveAsync(surface, $"recent-switcher-narrow-{theme.ToString().ToLowerInvariant()}.png");
            report.AppendLine($"PASS native recent switcher in a narrow window shows {shown} tiles and scrolls the framed one into view theme={theme}");
        }
        root.Children.Clear();
    }

    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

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
