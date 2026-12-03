using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;

namespace MessageLink.App.Views;

// The launch's one "still loading" sign (MainWindow.StartupIndicator): a 6 px dot in the accent colour, in the empty
// gap of the conversation list's header, right against the header's buttons. A loading bar over a list nobody touched
// reads as something being wrong, and rings that come and go read as a fault, so it breathes slowly rather than spins,
// and it never moves anything: it sits in the header's star column, which takes what the filters and the buttons leave,
// so showing or hiding it changes no other position.
//
// It stretches across that gap with a transparent background, so the whole gap answers a hover with the tooltip saying
// what is still loading, while the dot itself stays at its right end. With Windows' animation effects off it sits still.
public sealed class StartupDot : UserControl
{
    // A slow breath: between about a third and most of the accent, once every 1.8 s. Still, it rests at 0.6.
    private const float Low = .3f, High = .85f, Resting = .6f;
    private static readonly TimeSpan Breath = TimeSpan.FromMilliseconds(1800);
    private const double FadeInMs = 300, FadeOutMs = 400;
    private readonly FrameworkElement mark;
    // Breathing: shown with animation, until hidden. Hiding: fading out.
    private bool breathing, hiding;
    // Which show a fade-out belongs to, so one that finishes after a later Show does not collapse it.
    private int generation;

    public StartupDot()
    {
        IsTabStop = false;
        Visibility = Visibility.Collapsed;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        // Markup for the dot alone, so its fill follows the theme as {ThemeResource} does everywhere else.
        mark = (FrameworkElement)Microsoft.UI.Xaml.Markup.XamlReader.Load("""
            <Ellipse xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" Width="6" Height="6"
                HorizontalAlignment="Right" VerticalAlignment="Center" Margin="0,0,2,0" Fill="{ThemeResource AccentFillColorDefaultBrush}"/>
            """);
        Content = new Grid { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent), Children = { mark } };
        AutomationProperties.SetName(this, "Still loading");
        // Out of the tree nothing breathes; back in it, a dot still showing takes up its breath again.
        Unloaded += (_, _) => ElementCompositionPreview.GetElementVisual(mark).StopAnimation("Opacity");
        Loaded += (_, _) => { if (breathing && IsShowing) Breathe(); };
    }

    internal FrameworkElement Mark => mark;
    public bool IsShowing => Visibility == Visibility.Visible && !hiding;

    // What the tooltip says now.
    internal string PendingText { get; private set; } = "";

    // What is still loading, in plain words, one line each: the tooltip shows the lines, a screen reader hears them in turn.
    // Set again only when it changes, though the window asks four times a second.
    public void SetPending(IReadOnlyList<string> lines)
    {
        var text = lines.Count == 0 ? "Still loading" : string.Join("\n", lines);
        if (text == PendingText) return;
        PendingText = text;
        ToolTipService.SetToolTip(this, text);
        AutomationProperties.SetName(this, lines.Count == 0 ? "Still loading" : "Still loading: " + string.Join("; ", lines));
    }

    // Fades in over 300 ms and starts breathing; with animate false (Windows' animation effects off) it appears still.
    public void Show(bool animate)
    {
        if (IsShowing) return;
        hiding = false;
        generation++;
        var host = ElementCompositionPreview.GetElementVisual(this);
        var dot = ElementCompositionPreview.GetElementVisual(mark);
        host.StopAnimation("Opacity");
        dot.StopAnimation("Opacity");
        breathing = animate;
        if (!animate) { host.Opacity = 1; dot.Opacity = Resting; Visibility = Visibility.Visible; return; }
        host.Opacity = 0;
        dot.Opacity = Resting;
        Visibility = Visibility.Visible;
        var compositor = host.Compositor;
        var even = compositor.CreateCubicBezierEasingFunction(new Vector2(.25f, .1f), new Vector2(.25f, 1f));
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, even);
        fade.Duration = TimeSpan.FromMilliseconds(FadeInMs);
        host.StartAnimation("Opacity", fade);
        Breathe();
    }

    // Sine-like in and out, so the breath has no corner at either end.
    private void Breathe()
    {
        var dot = ElementCompositionPreview.GetElementVisual(mark);
        var compositor = dot.Compositor;
        var breath = compositor.CreateScalarKeyFrameAnimation();
        var smooth = compositor.CreateCubicBezierEasingFunction(new Vector2(.45f, 0f), new Vector2(.55f, 1f));
        breath.InsertKeyFrame(0f, Low);
        breath.InsertKeyFrame(.5f, High, smooth);
        breath.InsertKeyFrame(1f, Low, smooth);
        breath.Duration = Breath;
        breath.IterationBehavior = AnimationIterationBehavior.Forever;
        dot.StartAnimation("Opacity", breath);
    }

    // Fades out over 400 ms from wherever it is, then collapses and stops breathing; hidden runs once it has. Immediately
    // with animate false, or when it was not showing.
    public void Hide(bool animate, Action? hidden = null)
    {
        if (Visibility != Visibility.Visible) { hidden?.Invoke(); return; }
        if (hiding) return;
        hiding = true;
        var host = ElementCompositionPreview.GetElementVisual(this);
        var shown = generation;
        void Done()
        {
            if (shown != generation) return;
            ElementCompositionPreview.GetElementVisual(mark).StopAnimation("Opacity");
            host.StopAnimation("Opacity");
            host.Opacity = 1;
            Visibility = Visibility.Collapsed;
            hiding = false; breathing = false;
            hidden?.Invoke();
        }
        if (!animate) { Done(); return; }
        var compositor = host.Compositor;
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertExpressionKeyFrame(0f, "this.StartingValue");
        fade.InsertKeyFrame(1f, 0f, compositor.CreateLinearEasingFunction());
        fade.Duration = TimeSpan.FromMilliseconds(FadeOutMs);
        host.StartAnimation("Opacity", fade);
        batch.End();
        // Raised on the interface thread, whose compositor this is, as Motion.FadeOut relies on.
        batch.Completed += (_, _) => Done();
    }

    // Gone at once, whatever it was doing, and a fade still running finds nothing to finish. For a fade that never reports
    // its end, so the dot cannot stay up for the rest of the run.
    public void Remove()
    {
        generation++;
        hiding = false; breathing = false;
        ElementCompositionPreview.GetElementVisual(mark).StopAnimation("Opacity");
        var host = ElementCompositionPreview.GetElementVisual(this);
        host.StopAnimation("Opacity");
        host.Opacity = 1;
        Visibility = Visibility.Collapsed;
    }

    // Where the dot sits as the header lays out (MainWindow.FilterHeader_SizeChanged). Beside the buttons in the star
    // column; when the header wraps the buttons to their own row, on that row to their left, as far from them as the
    // column spacing would have put it.
    public static void Place(StartupDot dot, bool wrap, double actionsWidth, double columnSpacing)
    {
        Grid.SetRow(dot, wrap ? 1 : 0);
        Grid.SetColumn(dot, wrap ? 0 : 1);
        Grid.SetColumnSpan(dot, wrap ? 3 : 1);
        var margin = wrap ? new Thickness(0, 0, actionsWidth + columnSpacing, 0) : new Thickness(0);
        if (dot.Margin != margin) dot.Margin = margin;
    }
}
