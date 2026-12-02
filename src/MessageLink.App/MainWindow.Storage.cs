using System.Diagnostics;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using MessageLink.App.Services;
using MessageLink.App.Services.Backup;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

namespace MessageLink.App;

// Settings → Storage and backup › Storage: what Message Link keeps on this PC, by kind, with the things that can safely be done
// about it while the app runs: compacting its own three databases, clearing the pictures kept for quick display, and
// clearing the originals kept for saved messages (which Clear pictures leaves alone). Messenger's history is
// sized and never touched: it is the only copy there is.
public sealed partial class MainWindow
{
    internal async void Storage_Click(object sender, RoutedEventArgs e)
    {
        if (closed || settingsView is null) return;
        var button = sender as Button;
        // Measured before the screen opens, so it never shows a size that is then replaced. The row says it is at work by being unavailable, and nothing else changes.
        if (button is not null) button.IsEnabled = false;
        try
        {
            var sizes = await StorageView.MeasureAsync();
            var savedPhotos = await StorageView.CountSavedPhotosAsync(App.Ports.SavedPhotos);
            if (closed || settingsView is null) return;
            var view = new StorageView(sizes, App.Ports.LocalStateStore, App.Ports.MediaCache, App.Ports.SavedPhotos, savedPhotos, App.Ports.VideoStillsCache, UsesRemoteServer, AskFromScreenAsync);
            settingsView.ShowScreen(StorageView.Title, ScreenCard(view.Content), view.Leave);
        }
        catch (Exception) { /* Measuring and the screen report nothing worth a notice; one that escapes must not take the window with it. */ }
        finally
        {
            if (button is not null) button.IsEnabled = true;
        }
    }

    // Server storage: a row of its own on a PC that uses a server elsewhere, out to the server page's Storage. A server on this PC keeps its stores in this data root, so the Storage screen already sizes them.
    private void UpdateServerStorageRow()
    {
        if (settingsView?.FindName("ServerStorageRow") is FrameworkElement row) row.Visibility = UsesRemoteServer ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void ServerStorage_Click(object sender, RoutedEventArgs e) => _ = App.Current.OpenServerPageAsync("storage");
}

/// <summary>
/// The Storage screen: one row per kind of thing kept here, name on the left and size on the right, then the total.
/// Compact, Clear pictures… and Clear saved photos… act; the two clears ask first. After any of them, everything is measured
/// again and every size is replaced in one update, in rows that were there from the start, so the screen keeps its height.
/// </summary>
internal sealed class StorageView
{
    internal const string Title = "Storage";
    private const long OneMegabyte = 1024 * 1024;
    private const string MessengerTip = "Kept by Messenger on this PC. It's the only copy of that history, so Message Link doesn't change it here.";
    private const string PicturesWarning = "Pictures and videos are downloaded again when they're next shown. Some older ones may no longer be available from the service.";
    private const string SavedWarning = "Your saved messages stay saved. Their photos are downloaded again when they're next opened, and any the service no longer has can't be shown.";

    // What a PC that uses a server elsewhere keeps there: the server's page lists it (Storage), and these rows would only read 0 here.
    private static readonly HashSet<string> OnServer = [StorageUsage.Archive, StorageUsage.Messenger, StorageUsage.Profiles];

    private readonly Func<ContentDialog, Task<ContentDialogResult>> ask;
    private readonly bool remote;
    private readonly ICompactableStore? state;
    private readonly MediaDiskCache? media;
    // The video stills a client of a Message Link server made: pictures for quick display too, cleared with media.db (sized with it by StorageUsage).
    private readonly MediaDiskCache? stills;
    private readonly SavedPhotos? savedPhotos;
    private readonly StackPanel sizesPanel = new() { Spacing = 14 };
    private readonly Dictionary<string, (Run Freeable, TextBlock Size)> rows = new(StringComparer.Ordinal);
    private readonly TextBlock total = new() { FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
    // One line, and there from the start with nothing in it, so text arriving in it never moves anything.
    private readonly TextBlock status = new() { FontSize = 12, MinHeight = 16, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button compact = new() { Content = "Free up space" }, clear = new() { Content = "Clear pictures…" },
        clearSaved = new() { Content = "Clear saved photos…" };
    private StorageSizes sizes;
    // How many saved photos are kept: the database's file is never empty, so its size alone cannot say whether there is
    // anything to clear.
    private int savedCount;
    private bool working, closed;

    public StorageView(StorageSizes sizes, ICompactableStore? state, MediaDiskCache? media,
        SavedPhotos? savedPhotos, int savedCount, MediaDiskCache? stills, bool remote, Func<ContentDialog, Task<ContentDialogResult>> ask)
    {
        this.sizes = sizes; this.state = state; this.media = media;
        this.savedPhotos = savedPhotos; this.savedCount = savedCount; this.stills = stills; this.remote = remote; this.ask = ask;
        BuildSizes();
        Apply(sizes);
    }

    /// <summary>The sizes and what can be done about them, to go in a card.</summary>
    public FrameworkElement Content => sizesPanel;

    /// <summary>The person left; work under way finishes without writing to a screen nobody sees.</summary>
    public void Leave() => closed = true;

    /// <summary>Measures the data root off the interface thread, and logs what it found.</summary>
    public static async Task<StorageSizes> MeasureAsync()
    {
        var watch = Stopwatch.StartNew();
        var measured = await Task.Run(() => StorageUsage.Measure(AppPaths.DataRoot));
        AppLog.Write(measured.LogLine(watch.ElapsedMilliseconds));
        return measured;
    }

    /// <summary>How many saved photos are kept; none where there is no store or it cannot be read.</summary>
    public static async Task<int> CountSavedPhotosAsync(SavedPhotos? saved)
    {
        if (saved is null) return 0;
        try { return (await saved.UsageAsync()).Photos; }
        catch (Exception) { return 0; }
    }

    private void BuildSizes()
    {
        var table = new Grid { RowSpacing = 8, ColumnSpacing = 16 };
        table.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        table.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var row = 0;
        foreach (var (key, name) in StorageUsage.Order.Where(kind => !remote || !OnServer.Contains(kind.Key)))
        {
            table.RowDefinitions.Add(new() { Height = GridLength.Auto });
            // Smaller and quieter than the name it follows, so the longest name and its note still fit on the one line.
            var freeable = new Run { FontSize = 12 };
            if (SecondaryBrush() is { } secondary) freeable.Foreground = secondary;
            var label = new TextBlock { TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            label.Inlines.Add(new Run { Text = name });
            label.Inlines.Add(freeable);
            var size = new TextBlock { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(label, row); Grid.SetRow(size, row); Grid.SetColumn(size, 1);
            if (key == StorageUsage.Messenger) { ToolTipService.SetToolTip(label, MessengerTip); ToolTipService.SetToolTip(size, MessengerTip); }
            table.Children.Add(label);
            table.Children.Add(size);
            rows[key] = (freeable, size);
            row++;
        }
        table.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var line = new Border { Height = 1, Margin = new Thickness(0, 2, 0, 2), Background = Resource("DividerStrokeColorDefaultBrush") };
        Grid.SetRow(line, row++); Grid.SetColumnSpan(line, 2);
        table.Children.Add(line);
        table.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var totalLabel = new TextBlock { Text = "Total", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRow(totalLabel, row); Grid.SetRow(total, row); Grid.SetColumn(total, 1);
        table.Children.Add(totalLabel);
        table.Children.Add(total);
        sizesPanel.Children.Add(table);

        if (SecondaryBrush() is { } quiet) status.Foreground = quiet;
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        sizesPanel.Children.Add(status);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(compact);
        actions.Children.Add(clear);
        actions.Children.Add(clearSaved);
        sizesPanel.Children.Add(actions);
        compact.Click += async (_, _) => await CompactAsync();
        clear.Click += async (_, _) => await ConfirmAsync(saved: false);
        clearSaved.Click += async (_, _) => await ConfirmAsync(saved: true);
    }

    private async Task ConfirmAsync(bool saved)
    {
        var answer = await ask(new ContentDialog
        {
            Title = saved ? "Clear saved photos?" : "Clear pictures?", Content = new TextBlock { Text = saved ? SavedWarning : PicturesWarning, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = saved ? "Clear saved photos" : "Clear pictures", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
        });
        if (answer != ContentDialogResult.Primary) return;
        if (saved) await ClearSavedAsync();
        else await ClearAsync();
    }

    // Every size, the freeable notes, the total and what the buttons allow, from one measurement, in one pass.
    private void Apply(StorageSizes measured, string? message = null)
    {
        sizes = measured;
        foreach (var bucket in measured.Buckets)
        {
            if (!rows.TryGetValue(bucket.Key, out var row)) continue;
            row.Size.Text = BackupSettings.Size(bucket.Bytes);
            row.Freeable.Text = StorageUsage.Compactable.Contains(bucket.Key) && bucket.Reclaimable >= OneMegabyte
                ? $" · {BackupSettings.Size(bucket.Reclaimable)} can be freed" : "";
        }
        total.Text = BackupSettings.Size(measured.Buckets.Where(bucket => rows.ContainsKey(bucket.Key)).Sum(bucket => bucket.Bytes));
        if (message is not null) status.Text = message;
        compact.IsEnabled = !working && measured.Reclaimable >= OneMegabyte;
        clear.IsEnabled = !working && measured[StorageUsage.Media] > 0;
        clearSaved.IsEnabled = !working && savedPhotos is not null && savedCount > 0;
    }

    private async Task CompactAsync()
    {
        if (working) return;
        working = true;
        compact.IsEnabled = clear.IsEnabled = clearSaved.IsEnabled = false;
        status.Text = "Freeing up space…";
        var watch = Stopwatch.StartNew();
        // One at a time: each holds its own store's gate for as long as it runs, and never two at once.
        var stateResult = await Compact(state is null ? null : state.CompactAsync);
        var mediaResult = await Compact(media is null ? null : media.CompactAsync);
        var results = new[] { stateResult, mediaResult };
        var outcome = results.Any(result => result.Outcome == "space") ? "space" : results.Any(result => result.Outcome == "failed") ? "failed" : "ok";
        AppLog.Write($"storage compact result={outcome} state_before_kb={Kb(stateResult.Before)} state_after_kb={Kb(stateResult.After)} " +
            $"media_before_kb={Kb(mediaResult.Before)} media_after_kb={Kb(mediaResult.After)} ms={watch.ElapsedMilliseconds}");
        var freed = results.Sum(result => Math.Max(0, result.Before - result.After));
        var measured = await MeasureAsync();
        working = false;
        if (closed) return;
        Apply(measured, outcome switch
        {
            "space" => "There isn't enough free space on this PC to compact.",
            "failed" => "Compacting didn't finish. Try again later.",
            _ => $"Freed {BackupSettings.Size(freed)}.",
        });
    }

    private async Task ClearAsync()
    {
        if (working) return;
        working = true;
        compact.IsEnabled = clear.IsEnabled = clearSaved.IsEnabled = false;
        var before = sizes[StorageUsage.Media];
        var watch = Stopwatch.StartNew();
        string? message = null;
        // The picture cache and the video stills a client of a server made, each in its own gate (StorageUsage.ClearPicturesAsync).
        var cleared = await StorageUsage.ClearPicturesAsync(media, stills);
        AppLog.Write(cleared.LogLine(watch.ElapsedMilliseconds));
        // The picture cache is what the button promises; stills it could not reach are said beside what was freed, not in place of it.
        if (cleared.MediaFailure is not null) message = "The pictures couldn't be cleared. Try again later.";
        var measured = await MeasureAsync();
        working = false;
        if (closed) return;
        var freed = $"Freed {BackupSettings.Size(Math.Max(0, before - measured[StorageUsage.Media]))}.";
        Apply(measured, message ?? (cleared.StillFailure is null ? freed : freed + " The video stills couldn't be cleared."));
    }

    // The originals kept for saved messages go; no message is unsaved, and Clear pictures' cache is not touched.
    private async Task ClearSavedAsync()
    {
        if (working || savedPhotos is null) return;
        working = true;
        compact.IsEnabled = clear.IsEnabled = clearSaved.IsEnabled = false;
        var before = sizes[StorageUsage.SavedPhotos];
        var watch = Stopwatch.StartNew();
        string? message = null;
        try
        {
            var change = await savedPhotos.ClearAsync();
            AppLog.Write($"storage saved photos cleared photos={change.Photos} kb={Kb(change.Bytes)} ms={watch.ElapsedMilliseconds}");
        }
        catch (Exception e)
        {
            AppLog.Write($"storage saved photos clear failed reason={e.GetType().Name} ms={watch.ElapsedMilliseconds}");
            message = "The saved photos couldn't be cleared. Try again later.";
        }
        var measured = await MeasureAsync();
        savedCount = await CountSavedPhotosAsync(savedPhotos);
        working = false;
        if (closed) return;
        Apply(measured, message ?? $"Freed {BackupSettings.Size(Math.Max(0, before - measured[StorageUsage.SavedPhotos]))}.");
    }

    // A store that is not there compacts nothing; one that throws is a failed compact, named by type in the log.
    private static async Task<StoreCompaction> Compact(Func<CancellationToken, Task<StoreCompaction>>? run)
    {
        if (run is null) return StoreCompaction.Nothing;
        try { return await run(CancellationToken.None); }
        catch (Exception e)
        {
            AppLog.Write($"storage compact threw reason={e.GetType().Name}");
            return new("failed", 0, 0);
        }
    }

    private static long Kb(long bytes) => StorageSizes.Kb(bytes);

    private static Brush? Resource(string key) =>
        ThemeResources.FindBrush(key);

    private static Brush? SecondaryBrush() => Resource("TextFillColorSecondaryBrush");
}
