using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace MessageLink.App;

public sealed partial class MainWindow
{
    private double threadListWidth = 340;
    private double MaximumThreadWidth => Math.Max(240, Math.Min(640, Root.ActualWidth - 400));
    private void ResizeThreads(double delta)
    {
        if (threadListCollapsed || Root.ActualWidth < 800) return;
        threadListWidth = Math.Clamp(ChatColumn.ActualWidth + delta, 240, MaximumThreadWidth);
        UpdateLayoutMode();
        SaveLayout();
    }
    private void ThreadDivider_DragDelta(object sender, DragDeltaEventArgs args) => ResizeThreads(args.HorizontalChange);
    private void ThreadDivider_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is VirtualKey.Left or VirtualKey.Right) { ResizeThreads(args.Key == VirtualKey.Left ? -16 : 16); args.Handled = true; }
    }
}
