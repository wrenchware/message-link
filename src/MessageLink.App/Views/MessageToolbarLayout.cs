using Microsoft.UI.Xaml;

namespace MessageLink.App.Views;

internal static class MessageToolbarLayout
{
    // Both elements are direct children of the untransformed body stack, itself a direct child of MessageContent.
    // ActualOffset is a value, unlike TransformToVisual which creates a native transform and managed WinRT wrappers.
    // Keeping these reads allocation-free matters even for the one revealed toolbar during repeated layouts.
    public static double Top(FrameworkElement body, FrameworkElement first, FrameworkElement last)
    {
        double start = body.ActualOffset.Y + first.ActualOffset.Y;
        double end = body.ActualOffset.Y + last.ActualOffset.Y + last.ActualHeight;
        return Math.Max(0, Math.Round(start + (end - start - 32) / 2));
    }
}
