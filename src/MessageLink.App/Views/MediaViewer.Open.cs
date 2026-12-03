using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

// The floating viewer stays stationary and hidden during movement. A transparent companion HWND presents a
// composition surface of the already-decoded picture; its picture and rounded clip share one animated progress.
// No Rendering handler, layout changes, or native window-region updates are needed to produce individual frames.
public sealed partial class MediaViewer
{
    private bool openShowing, openGrowing, openClosing;
    private CancellationTokenSource? transitionLifetime;
    private CompositionPhotoTransition? transitionHost;
    private TaskCompletionSource? growthLanded;
    internal bool IsOpening => openShowing;
    internal bool HoldsPhotoBack => openShowing;
    internal event Action? OpeningEnded;
    internal event Action<bool>? TransitionHidden;
    internal Func<PhotoOpenPlan?>? PlanClose { get; set; }
    internal Func<Visual, PhotoRect, PhotoOpenPlan, CompositionPhotoTransition>? CreateTransition { get; set; }

    private bool BeginOpen(PhotoOpenOrigin origin, PhotoOpenPlan plan)
    {
        if (!Motion.Enabled || CreateTransition is null) return false;
        openShowing = openGrowing = true;
        growthLanded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PrepareTransitionPhoto(origin.Thumbnail, plan);
        var operation = transitionLifetime = new CancellationTokenSource();
        _ = RunOpenAsync(plan, operation);
        return true;
    }

    private void PrepareTransitionPhoto(Microsoft.UI.Xaml.Media.ImageSource source, PhotoOpenPlan plan)
    {
        OpenTransitionPhoto.Source = source;
        OpenTransitionPhoto.Width = plan.Landing.Width;
        OpenTransitionPhoto.Height = plan.Landing.Height;
        Motion.SetOpacity(OpenTransitionPhoto, 1);
        OpenTransitionPhoto.Visibility = Visibility.Visible;
    }

    private async Task<CompositionPhotoTransition> PrepareHostAsync(PhotoOpenPlan plan, CancellationToken token)
    {
        // Let ShowAsync make the viewer visible and hold its controls before layout runs.
        await Task.Yield();
        if (!IsLoaded)
        {
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnLoaded(object sender, RoutedEventArgs args) => loaded.TrySetResult();
            Loaded += OnLoaded;
            try { await loaded.Task.WaitAsync(TimeSpan.FromSeconds(2), token); }
            finally { Loaded -= OnLoaded; }
        }
        token.ThrowIfCancellationRequested();
        UpdateLayout();
        var visual = ElementCompositionPreview.GetElementVisual(OpenTransitionPhoto);
        await visual.Compositor.RequestCommitAsync().AsTask(token).WaitAsync(TimeSpan.FromSeconds(2), token);
        token.ThrowIfCancellationRequested();
        var host = CreateTransition!(visual, new(0, 0, plan.Landing.Width, plan.Landing.Height), plan);
        transitionHost = host;
        return host;
    }

    private async Task RunOpenAsync(PhotoOpenPlan plan, CancellationTokenSource operation)
    {
        CompositionPhotoTransition? host = null;
        try
        {
            host = await PrepareHostAsync(plan, operation.Token);
            TransitionHidden?.Invoke(true);
            await host.ShowAsync(false, operation.Token);
            await host.AnimateAsync(false, operation.Token);
            // Put the stationary copy beneath the overlay before removing it. Keep the thumbnail until the full
            // bitmap decodes; downloading can overlap movement, but decoding/uploading waits for landing.
            TransitionHidden?.Invoke(false);
            await host.CommitAsync(operation.Token);
            if (transitionLifetime != operation) return;
            openGrowing = false;
            ReleaseControlsAfterOpen();
            if (loading is not null && photoDownloading) { Status.Text = "Loading media…"; Status.Visibility = Visibility.Visible; }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            // Graphics initialization/device loss must never leave a clipped-away, unusable viewer.
            if (transitionLifetime == operation) EndOpen(fade: false);
        }
        finally
        {
            host?.Dispose();
            if (ReferenceEquals(transitionHost, host)) transitionHost = null;
            if (transitionLifetime == operation)
            {
                transitionLifetime = null;
                openGrowing = false;
                CompleteGrowth();
            }
            operation.Dispose();
        }
    }

    internal bool BeginClose()
    {
        if (openClosing) return true;
        if (!Motion.Enabled || CreateTransition is null || fullScreen || openShowing || Photo.Source is null) return false;
        if (Photo.Visibility != Visibility.Visible || PhotoScroll.ZoomFactor > 1.001f) return false;
        if (PlanClose?.Invoke() is not { } plan) return false;
        openClosing = true;
        PrepareTransitionPhoto(Photo.Source, plan);
        var operation = transitionLifetime = new CancellationTokenSource();
        _ = RunCloseAsync(plan, operation);
        return true;
    }

    private async Task RunCloseAsync(PhotoOpenPlan plan, CancellationTokenSource operation)
    {
        CompositionPhotoTransition? host = null;
        try
        {
            host = await PrepareHostAsync(plan, operation.Token);
            await host.ShowAsync(true, operation.Token);
            // The overlay now covers the photo. Hide the real window once, keeping its source visual laid out.
            HideControlsForClose();
            TransitionHidden?.Invoke(true);
            await host.AnimateAsync(true, operation.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* Closing still succeeds if composition is unavailable. */ }
        finally
        {
            if (transitionLifetime == operation)
            {
                transitionLifetime = null;
                openClosing = false;
                Dismissed?.Invoke(this, EventArgs.Empty);
            }
            host?.Dispose();
            if (ReferenceEquals(transitionHost, host)) transitionHost = null;
            operation.Dispose();
        }
    }

    private Task WaitForGrowthAsync(CancellationToken token) =>
        growthLanded is { } pending ? pending.Task.WaitAsync(token) : Task.CompletedTask;

    private void CompleteGrowth()
    {
        growthLanded?.TrySetResult();
        growthLanded = null;
    }

    private void OpenPhotoReady()
    {
        if (openShowing && !openGrowing) EndOpen(fade: true);
    }

    internal void CancelTransitionForPlacementChange()
    {
        if (transitionHost is null) return;
        if (openClosing) Close();
        else EndOpen(fade: false);
    }

    private void EndOpen(bool fade)
    {
        if (!openShowing && !openClosing && transitionLifetime is null) return;
        openShowing = openGrowing = openClosing = false;
        var operation = transitionLifetime;
        transitionLifetime = null;
        operation?.Cancel();
        transitionHost?.Dispose(); transitionHost = null;
        CompleteGrowth();
        ReleaseControlsAfterOpen();
        PhotoScroll.Visibility = Visibility.Visible;
        if (Photo.Source is not null) Photo.Visibility = Visibility.Visible;
        if (!fade) HideOpenTransition();
        else
        {
            var source = OpenTransitionPhoto.Source;
            Motion.FadeOut(OpenTransitionPhoto, PhotoOpenTransition.LandingFadeMilliseconds, () => DispatcherQueue.TryEnqueue(() =>
            {
                if (ReferenceEquals(OpenTransitionPhoto.Source, source)) HideOpenTransition();
            }));
        }
        TransitionHidden?.Invoke(false);
        OpeningEnded?.Invoke();
    }

    private void HideOpenTransition()
    {
        OpenTransitionPhoto.Visibility = Visibility.Collapsed;
        OpenTransitionPhoto.Source = null;
        OpenTransitionPhoto.Width = OpenTransitionPhoto.Height = double.NaN;
    }
}
