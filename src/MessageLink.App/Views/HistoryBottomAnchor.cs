using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MessageLink.App.Views;

// ViewChanged describes scrolling, not every layout/extent change. A late media row or a resized composer can
// change the viewport without it. Keep following until the user scrolls away; never pull older history to the end.
internal sealed class HistoryBottomAnchor : IDisposable
{
    private readonly ListView list;
    private readonly ScrollViewer viewer;
    private readonly Func<bool> canFollow;
    private readonly Func<long> revision;
    private readonly Action scroll;
    private bool queued, disposed;

    public HistoryBottomAnchor(ListView list, ScrollViewer viewer, Func<bool> canFollow, Func<long> revision, Action scroll)
    {
        this.list = list; this.viewer = viewer; this.canFollow = canFollow; this.revision = revision; this.scroll = scroll;
        list.LayoutUpdated += LayoutUpdated;
    }

    public static void SetFollowing(ListView list, bool follow)
    {
        if (list.ItemsPanelRoot is ItemsStackPanel panel)
            panel.ItemsUpdatingScrollMode = follow ? ItemsUpdatingScrollMode.KeepLastItemInView : ItemsUpdatingScrollMode.KeepItemsInView;
    }

    private bool correcting;
    private void LayoutUpdated(object? sender, object args)
    {
        if (disposed || queued || correcting || !list.IsLoaded || !canFollow() || viewer.ScrollableHeight - viewer.VerticalOffset < 1) return;
        var expected = revision();
        // Put back at the end in this pass too, not only by the deferred scroll: a frame drawn in between would show the newest
        // row off the end (switching a merge back to every service drew it 11.83 px low for one pass). The deferred scroll
        // still follows, for what has to be realized before the end can be reached.
        correcting = true;
        try { viewer.ChangeView(null, viewer.ScrollableHeight, null, true); }
        finally { correcting = false; }
        queued = true;
        if (!list.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            queued = false;
            if (!disposed && list.IsLoaded && canFollow() && revision() == expected && viewer.ScrollableHeight - viewer.VerticalOffset >= 1) scroll();
        })) queued = false;
    }

    public void Dispose() { disposed = true; list.LayoutUpdated -= LayoutUpdated; }
}
