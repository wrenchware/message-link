using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace MessageLink.App.Views;

// Short, subtle motion (Fluent decelerate curve) that respects Windows' "Animation effects" setting. Every animation
// asks Enabled as it starts, so turning the setting off or on applies from the next one rather than the next launch.
// Motion is for consistency and orientation: it never plays for bulk data refreshes and never delays a keyboard action,
// focus or input.
internal static class Motion
{
    private static readonly Windows.UI.ViewManagement.UISettings settings = new();
    public static bool Enabled => settings.AnimationsEnabled;

    // Raised, on no particular thread, when the setting changes: for motion that runs until it is stopped (the tour's
    // pulse, the typing dots, the console's rain), which stops or starts again rather than keeping the choice it began
    // with. A handler keeps its owner alive, so it comes off when the owner goes.
    public static event Action? Changed;

    static Motion()
    {
        // WinUI hears this same event for its own transitions. Were a desktop app refused it, as it is
        // AccessibilitySettings.HighContrastChanged, looping motion would keep its choice until it next starts.
        try { settings.AnimationsEnabledChanged += (_, _) => Changed?.Invoke(); }
        catch (Exception) { }
    }

    // The shell keeps its inbox alive instead of navigating it through a Frame. Match WinUI's backward page entrance:
    // outgoing content moves down for 150 ms, then the retained parent fades in for 300 ms.
    public static void ConfigurePageReturn(UIElement outgoing, UIElement incoming, bool animate)
        => ConfigurePageTurn([outgoing], [incoming], back: true, animate);

    // Retained surfaces taking turns in one place (Settings and the inbox; a narrow window's list and conversation) move
    // as WinUI moves pages. Forward: the outgoing fades for 150 ms, then the incoming appears 140 pixels low and rises
    // for 300 ms. Back: ConfigurePageReturn's. Configure before Visibility changes so neither side can flash first. Reset
    // on every request, animated or not, so a rapid reopen cancels the old turn and a resize runs none left over.
    // Reference: microsoft-ui-xaml/dxaml/phone/lib/ThemeTransitions.cpp, EntranceNavigationTransitionInfo.
    public static void ConfigurePageTurn(UIElement[] outgoing, UIElement[] incoming, bool back, bool animate)
    {
        foreach (var element in outgoing.Concat(incoming))
        {
            ElementCompositionPreview.SetImplicitHideAnimation(element, null);
            ElementCompositionPreview.SetImplicitShowAnimation(element, null);
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            SetOpacity(element, 1);
        }
        if (!animate || !Enabled) return;
        foreach (var element in outgoing)
        {
            var compositor = ElementCompositionPreview.GetElementVisual(element).Compositor;
            var exit = compositor.CreateCubicBezierEasingFunction(new Vector2(0.7f, 0f), new Vector2(1f, 0.5f));
            ElementCompositionPreview.SetImplicitHideAnimation(element, back
                ? Vector(compositor, "Translation", Vector3.Zero, new(0, 140, 0), 150, exit)
                : Scalar(compositor, "Opacity", 1, 0, 150, exit));
        }
        foreach (var element in incoming)
        {
            var compositor = ElementCompositionPreview.GetElementVisual(element).Compositor;
            if (back)
            {
                var fade = Scalar(compositor, "Opacity", 0, 1, 300);
                fade.DelayTime = TimeSpan.FromMilliseconds(150);
                fade.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
                ElementCompositionPreview.SetImplicitShowAnimation(element, fade);
                continue;
            }
            // Unseen while the outgoing fades, then whole at once: WinUI's entrance does not fade the page in.
            var appear = compositor.CreateScalarKeyFrameAnimation();
            appear.Target = "Opacity";
            appear.InsertKeyFrame(0f, 0f);
            appear.InsertKeyFrame(.99f, 0f, compositor.CreateLinearEasingFunction());
            appear.InsertKeyFrame(1f, 1f, compositor.CreateLinearEasingFunction());
            appear.Duration = TimeSpan.FromMilliseconds(150);
            var rise = Vector(compositor, "Translation", new(0, 140, 0), Vector3.Zero, 300);
            rise.DelayTime = TimeSpan.FromMilliseconds(150);
            rise.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            var entrance = compositor.CreateAnimationGroup();
            entrance.Add(appear);
            entrance.Add(rise);
            ElementCompositionPreview.SetImplicitShowAnimation(element, entrance);
        }
    }

    // Fades in (optionally rising or growing) whenever the element becomes visible; overlays also fade out.
    // Implicit animations are attached whatever the setting is now: WinUI asks it as each show or hide plays, and one
    // attached only if it was on at startup would stay missing after it was turned on.
    public static void AnimateVisibility(UIElement element, float rise = 0, float scale = 1, bool hide = true)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        var show = compositor.CreateAnimationGroup();
        show.Add(Scalar(compositor, "Opacity", 0, 1, 180));
        if (rise != 0)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            show.Add(Vector(compositor, "Translation", new(0, rise, 0), Vector3.Zero, 240));
        }
        if (scale != 1)
        {
            if (element is FrameworkElement framework)
                framework.SizeChanged += (_, args) => visual.CenterPoint = new((float)args.NewSize.Width / 2, (float)args.NewSize.Height / 2, 0);
            show.Add(Vector(compositor, "Scale", new(scale, scale, 1), Vector3.One, 200));
        }
        ElementCompositionPreview.SetImplicitShowAnimation(element, show);
        if (hide) ElementCompositionPreview.SetImplicitHideAnimation(element, Scalar(compositor, "Opacity", 1, 0, HideMilliseconds));
    }

    // Content put in the place of other content (a Help chapter, a picker tab) arrives as WinUI brings in a page: from
    // `offset` to where layout put it, over 300 ms on the decelerate curve, at full opacity. A page rises 140 pixels
    // (EntranceNavigationTransitionInfo); a tab comes 200 pixels from the side of the one it replaces
    // (SlideNavigationTransitionInfo, what SelectorBar's guidance pairs it with). The old content goes at once rather
    // than in WinUI's 150 ms exit, so neither the new content nor the keyboard waits behind it.
    public static void Arrive(UIElement element, Vector2 offset)
    {
        if (!Enabled) return;
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StartAnimation("Translation", Vector(visual.Compositor, null, new(offset, 0), Vector3.Zero, 300));
    }

    // AnimateVisibility's entrance for something shown without a Visibility change (a popup opening): it fades in and
    // grows from `scale` about `center`, in its own coordinates. Whatever an earlier exit left is put back first.
    public static void Appear(UIElement element, float scale, Vector2 center)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Scale");
        visual.Scale = Vector3.One;
        SetOpacity(element, 1);
        if (!Enabled) return;
        var compositor = visual.Compositor;
        visual.CenterPoint = new Vector3(center, 0);
        visual.StartAnimation("Opacity", Scalar(compositor, null, 0, 1, 180));
        visual.StartAnimation("Scale", Vector(compositor, null, new(scale, scale, 1), Vector3.One, 200));
    }

    // How long AnimateVisibility's hide runs. What empties an element it hides waits this long first, so the element
    // fades out whole rather than emptying and then fading (New chat's dismissal).
    public const double HideMilliseconds = 120;

    // A small thing arriving in its place (a reaction on a message): it grows from nothing about its middle and fades
    // in, as the phone's reactions spring in. A hair past full size before it settles, no more: a larger overshoot reads
    // as a bounce, as a 24-pixel rise of Settings' rows 30 ms apart did. Settings pages use WinUI's entrance instead
    // (ConfigurePageTurn).
    public static void Pop(FrameworkElement element)
    {
        if (!Enabled) return;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        visual.CenterPoint = new(element.ActualSize / 2, 0);
        visual.StartAnimation("Scale", Vector(compositor, null, new(0, 0, 1), Vector3.One, 240,
            compositor.CreateCubicBezierEasingFunction(new Vector2(0.3f, 1.2f), new Vector2(0.6f, 1f))));
        visual.StartAnimation("Opacity", Scalar(compositor, null, 0, 1, 120, Even(compositor)));
    }

    // Pop's way out: it shrinks to nothing about its middle as it fades, then completed runs (at once with animations off)
    // so the caller can take it away. Scale and opacity are put back first if it is shown again (Unpop).
    public static void Shrink(FrameworkElement element, Action completed)
    {
        if (!Enabled) { completed(); return; }
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        visual.CenterPoint = new(element.ActualSize / 2, 0);
        var accelerate = compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0f), new Vector2(1f, 1f));
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        visual.StartAnimation("Scale", Vector(compositor, null, Vector3.One, new(0, 0, 1), 160, accelerate));
        visual.StartAnimation("Opacity", Scalar(compositor, null, 1, 0, 160, accelerate));
        batch.End();
        batch.Completed += (_, _) => completed();
    }

    // A spark thrown out from where it starts (a reaction's burst, as Telegram's): it travels `offset`, slowing, as it shrinks
    // and fades over `milliseconds`; then completed runs to take it away. At once with animations off.
    public static void Fly(FrameworkElement element, Vector2 offset, double milliseconds, Action completed)
    {
        if (!Enabled) { completed(); return; }
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        visual.CenterPoint = new((float)element.Width / 2, (float)element.Height / 2, 0);
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        visual.StartAnimation("Translation", Vector(compositor, null, Vector3.Zero, new(offset, 0), milliseconds));
        visual.StartAnimation("Scale", Vector(compositor, null, Vector3.One, new(.4f, .4f, 1), milliseconds, Even(compositor)));
        visual.StartAnimation("Opacity", Scalar(compositor, null, 1, 0, milliseconds, Even(compositor)));
        batch.End();
        batch.Completed += (_, _) => completed();
    }

    // Whatever Pop or Shrink left on an element shown again: full size, fully drawn.
    public static void Unpop(UIElement element)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Scale");
        visual.Scale = Vector3.One;
        SetOpacity(element, 1);
    }

    // Words changing in place (a receipt, a conversation row's newest line): `leaving`, already holding what was shown,
    // fades out quickly over what replaces it, which fades in, rising `rise` from below when set, as the phone's row line
    // does (its parent clips it, ClipToBounds). Then `done` runs to hide `leaving`; at once with animations off. Even
    // curves, as FadeIn's: the decelerate curve reads a fade as a cut and a ghost.
    public static void CrossFade(UIElement leaving, float rise, Action done, params UIElement[] arriving)
    {
        if (!Enabled) { done(); return; }
        var leavingVisual = ElementCompositionPreview.GetElementVisual(leaving);
        var compositor = leavingVisual.Compositor;
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        leavingVisual.StartAnimation("Opacity", Scalar(compositor, null, 1, 0, 120, Even(compositor)));
        batch.End();
        batch.Completed += (_, _) => done();
        foreach (var element in arriving)
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StartAnimation("Opacity", Scalar(compositor, null, 0, 1, 200, Even(compositor)));
            if (rise == 0) continue;
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            visual.StartAnimation("Translation", Vector(compositor, null, new(0, rise, 0), Vector3.Zero, 300, GlideCurve(compositor)));
        }
    }

    // Draws nothing of an element's content outside its own bounds: what rises into it (CrossFade) comes up from inside.
    public static void ClipToBounds(UIElement element) =>
        ElementCompositionPreview.GetElementVisual(element).Clip = ElementCompositionPreview.GetElementVisual(element).Compositor.CreateInsetClip();

    // Something tucked behind an edge that clips it (the typing avatar behind the composer): it glides up out from
    // behind the edge when shown and sinks back behind it when hidden. No fades — the clip does the hiding — and even
    // curves on both sides, because the decelerate curve covers most of the distance in the first frames and reads as
    // a pop rather than a rise. Attached whatever the setting is now, as AnimateVisibility's are.
    public static void Peek(UIElement element, float distance)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var rise = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0f), new Vector2(0f, 1f));
        var sink = compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0f), new Vector2(1f, 1f));
        ElementCompositionPreview.SetImplicitShowAnimation(element, Vector(compositor, "Translation", new(0, distance, 0), Vector3.Zero, 380, rise));
        ElementCompositionPreview.SetImplicitHideAnimation(element, Vector(compositor, "Translation", Vector3.Zero, new(0, distance, 0), 280, sink));
    }

    // One-shot entrance: a newly arrived or sent message fades in and rises a little. The list around it glides up by
    // its height at the same time, so the rise is small; on the glide curve both read as one movement.
    public static void Enter(UIElement element, float rise = 24)
    {
        if (!Enabled) return;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        visual.StartAnimation("Opacity", Scalar(visual.Compositor, null, 0, 1, 240, Even(visual.Compositor)));
        visual.StartAnimation("Translation", Vector(visual.Compositor, null, new(0, rise, 0), Vector3.Zero, 340, GlideCurve(visual.Compositor)));
#if DEBUG
        ProbeGlide?.Invoke(element, rise, 340);
#endif
    }

#if DEBUG
    // Composition translation never reaches layout, so the history probe rebuilds where an element is drawn from where
    // layout put it and what of its glide is still to run: the element, its starting offset and the glide's length.
    internal static event Action<UIElement, float, double>? ProbeGlide;
    // Where on the glide curve (0.2,0)-(0,1) a glide is after `elapsed` of `duration`, from 0 at the start to 1 at rest.
    internal static double ProbeGlideProgress(double elapsed, double duration)
    {
        var t = Math.Clamp(elapsed / duration, 0, 1);
        double low = 0, high = 1;
        for (var i = 0; i < 40; i++)
        {
            var s = (low + high) / 2;
            var x = 3 * (1 - s) * (1 - s) * s * 0.2 + s * s * s;
            if (x < t) low = s; else high = s;
        }
        var at = (low + high) / 2;
        return 3 * (1 - at) * at * at + at * at * at;
    }
#endif

    // Starts an element offsetY below where layout put it and glides it up into place, easing in gently as well as out.
    // The decelerate and smooth curves both cover most of the distance in the first frames, which reads as a jump.
    public static void Glide(UIElement element, float offsetY, double milliseconds)
    {
        if (!Enabled) return;
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StartAnimation("Translation", Vector(visual.Compositor, null, new(0, offsetY, 0), Vector3.Zero, milliseconds, GlideCurve(visual.Compositor)));
#if DEBUG
        ProbeGlide?.Invoke(element, offsetY, milliseconds);
#endif
    }

    private static CompositionEasingFunction GlideCurve(Compositor compositor)
        => compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0f), new Vector2(0f, 1f));

    // Starts an element offsetY above or below its laid-out position and slides it into place (list reordering).
    // smooth spreads the movement over the duration instead of finishing most of it in the first frames.
    public static void SlideFrom(UIElement element, float offsetY, double milliseconds = 300, bool smooth = false)
    {
        if (!Enabled) return;
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        visual.StartAnimation("Translation", Vector(compositor, null, new(0, offsetY, 0), Vector3.Zero, milliseconds, smooth ? Smooth(compositor) : null));
    }

    // Moves an element to offsetY from its laid-out position, from wherever it is now, so a target that changes mid-move
    // turns smoothly (pins sliding aside for a dragged pin). With animations off it is there at once.
    public static void ShiftTo(UIElement element, float offsetY, double milliseconds = 200)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        if (!Enabled) { visual.StopAnimation("Translation"); visual.Properties.InsertVector3("Translation", new(0, offsetY, 0)); return; }
        var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
        animation.InsertExpressionKeyFrame(0f, "this.StartingValue");
        animation.InsertKeyFrame(1f, new(0, offsetY, 0), Decelerate(visual.Compositor));
        animation.Duration = TimeSpan.FromMilliseconds(milliseconds);
        visual.StartAnimation("Translation", animation);
    }

    // Back to the laid-out position at once, with no movement: layout has just put the element where its shift showed it.
    public static void ClearShift(UIElement element)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Translation");
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
    }

    // The same sideways, on the glide curve: an element layout has just moved starts offsetX back where it was.
    public static void SlideFromX(UIElement element, float offsetX, double milliseconds)
    {
        if (!Enabled) return;
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StartAnimation("Translation", Vector(visual.Compositor, null, new(offsetX, 0, 0), Vector3.Zero, milliseconds, GlideCurve(visual.Compositor)));
    }

    // Moves an element's right edge on the glide curve by clipping it, inset `from` to `to` DIPs from its laid-out
    // right edge, fading it out on the way when fade is set; completed runs when it lands (at once when animations are
    // off). The clip stays until ClearClip.
    public static void ClipRight(UIElement element, float from, float to, double milliseconds, bool fade, Action completed)
    {
        if (!Enabled) { completed(); return; }
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        var clip = compositor.CreateInsetClip();
        clip.RightInset = from;
        visual.Clip = clip;
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        clip.StartAnimation("RightInset", Scalar(compositor, null, from, to, milliseconds, GlideCurve(compositor)));
        if (fade) visual.StartAnimation("Opacity", Scalar(compositor, null, 1, 0, milliseconds, Even(compositor)));
        batch.End();
        batch.Completed += (_, _) => completed();
    }

    public static void ClearClip(UIElement element) => ElementCompositionPreview.GetElementVisual(element).Clip = null;

    // Fades out from the current opacity, then runs completed (immediately when animations are off). ResetOpacity
    // restores it for reuse.
    public static void FadeOut(UIElement element, double milliseconds, Action completed)
    {
        if (!Enabled) { completed(); return; }
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertExpressionKeyFrame(0f, "this.StartingValue");
        fade.InsertKeyFrame(1f, 0f, compositor.CreateLinearEasingFunction());
        fade.Duration = TimeSpan.FromMilliseconds(milliseconds);
        visual.StartAnimation("Opacity", fade);
        batch.End();
        batch.Completed += (_, _) => completed();
    }

    public static void ResetOpacity(UIElement element) => SetOpacity(element, 1);

    public static void SetOpacity(UIElement element, float opacity)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity");
        visual.Opacity = opacity;
    }

    // Standalone fades use an even curve: the decelerate curve completes about 70% of a fade in the first frame, so a
    // fade reads as a cut followed by a faint ghost.
    public static void FadeIn(UIElement element, double milliseconds = 160)
    {
        if (!Enabled) return;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StartAnimation("Opacity", Scalar(visual.Compositor, null, 0, 1, milliseconds, Even(visual.Compositor)));
    }

    // From wherever the opacity is now to `opacity` (the media viewer's controls going idle and coming back); straight
    // there with animations off.
    public static void FadeTo(UIElement element, float opacity, double milliseconds)
    {
        if (!Enabled) { SetOpacity(element, opacity); return; }
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(1, opacity);
        animation.Duration = TimeSpan.FromMilliseconds(milliseconds);
        visual.StartAnimation("Opacity", animation);
    }

    // A connected open, in two steps so the caller can decide which frame the movement begins on. PlaceForGrowth puts
    // the element's content scaled down and offset onto the thumbnail that was clicked — it always applies, so the
    // first frame drawn is the small one. StartGrowth then takes it to the placement layout already gave it, landing
    // exactly rather than nearly, and runs completed when it does; with animations off it completes at once and
    // ClearGrowth puts the element back.  center is the point the scaling happens about, in the element's own
    // coordinates.
    public static void PlaceForGrowth(UIElement element, float scale, Vector2 offset, Vector2 center)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.CenterPoint = new Vector3(center, 0);
        visual.Scale = new Vector3(scale, scale, 1);
        visual.Properties.InsertVector3("Translation", new Vector3(offset, 0));
    }

    public static void StartGrowth(UIElement element, float scale, Vector2 offset, double milliseconds, Action completed)
    {
        if (!Enabled) { completed(); return; }
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        // Even on both sides: the decelerate and smooth curves cover most of the distance in the first frames, which
        // reads as the photo arriving at full size and then settling rather than as one growth.
        var curve = Even(compositor);
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        visual.StartAnimation("Scale", Vector(compositor, null, new Vector3(scale, scale, 1), Vector3.One, milliseconds, curve));
        visual.StartAnimation("Translation", Vector(compositor, null, new Vector3(offset, 0), Vector3.Zero, milliseconds, curve));
        batch.End();
        batch.Completed += (_, _) => completed();
    }

    // Puts an element grown by GrowInto back the way layout left it, whether or not its animation finished.
    public static void ClearGrowth(UIElement element)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Scale");
        visual.StopAnimation("Translation");
        visual.Scale = Vector3.One;
        visual.CenterPoint = Vector3.Zero;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        SetOpacity(element, 1);
    }

    private static CompositionEasingFunction Decelerate(Compositor compositor)
        => compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1f));

    private static CompositionEasingFunction Even(Compositor compositor)
        => compositor.CreateCubicBezierEasingFunction(new Vector2(0.25f, 0.1f), new Vector2(0.25f, 1f));

    private static CompositionEasingFunction Smooth(Compositor compositor)
        => compositor.CreateCubicBezierEasingFunction(new Vector2(0f, 0f), new Vector2(0.2f, 1f));

    private static ScalarKeyFrameAnimation Scalar(Compositor compositor, string? target, float from, float to, double milliseconds, CompositionEasingFunction? easing = null)
    {
        var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(0f, from);
        animation.InsertKeyFrame(1f, to, easing ?? Decelerate(compositor));
        animation.Duration = TimeSpan.FromMilliseconds(milliseconds);
        if (target is not null) animation.Target = target;
        return animation;
    }

    private static Vector3KeyFrameAnimation Vector(Compositor compositor, string? target, Vector3 from, Vector3 to, double milliseconds, CompositionEasingFunction? easing = null)
    {
        var animation = compositor.CreateVector3KeyFrameAnimation();
        animation.InsertKeyFrame(0f, from);
        animation.InsertKeyFrame(1f, to, easing ?? Decelerate(compositor));
        animation.Duration = TimeSpan.FromMilliseconds(milliseconds);
        if (target is not null) animation.Target = target;
        return animation;
    }
}
