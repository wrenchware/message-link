using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

public sealed partial class MediaViewer
{
    // Account-free entry into the production transition state machine, used only by --photo-transition-probe.
    internal async Task ProbeOpenAsync(BitmapImage bitmap, PhotoOpenPlan plan)
    {
        Visibility = Visibility.Visible;
        Photo.Visibility = Status.Visibility = SaveStatus.Visibility = Visibility.Collapsed;
        PreviousButton.Visibility = NextButton.Visibility = Visibility.Collapsed;
        SaveButton.IsEnabled = false;
        PlanClose = () => plan;
        if (!BeginOpen(new(bitmap, default, true, () => null), plan)) throw new InvalidOperationException("Open animation did not start.");
        HoldControlsForOpen();
        await WaitForGrowthAsync(CancellationToken.None);
        if (Visibility == Visibility.Collapsed) return;
        Photo.Source = bitmap;
        FitPhoto();
        if (HoldsPhotoBack) OpenPhotoReady();
        else Photo.Visibility = Visibility.Visible;
    }
    internal bool ProbeTransitionActive => transitionHost is not null || transitionLifetime is not null;
}
