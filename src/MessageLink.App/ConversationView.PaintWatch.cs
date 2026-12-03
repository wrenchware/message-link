using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Time from the bound text change to the next Rendering callback (not an input-to-display/present measurement).
// Watching frames asks the compositor to keep producing them; opt in only for a focused diagnostic run.
public sealed partial class ConversationView
{
    private bool watchingFrames;

    // Normal use must not request a frame every refresh just to measure it. The environment variable remains for a
    // scripted run; the preference is there so a bad spell can be measured the moment it happens, without a restart.
    private static bool MeasurePaint =>
        string.Equals(Environment.GetEnvironmentVariable("MESSAGELINK_MEASURE_PAINT"), "1", StringComparison.Ordinal)
        || MessageLink.App.Services.AppPreferences.MeasureFrames;

    private void InitializePaintWatch()
    {
        ComposeBox.GotFocus += (_, _) => WatchFrames(MeasurePaint);
        ComposeBox.LostFocus += (_, _) => WatchFrames(false);
        void PreferenceChanged() => WatchFrames(MeasurePaint && !closed && ComposeBox.FocusState != FocusState.Unfocused);
        MessageLink.App.Services.AppPreferences.Changed += PreferenceChanged;
        OnClose(() => { MessageLink.App.Services.AppPreferences.Changed -= PreferenceChanged; WatchFrames(false); });
    }

    private void WatchFrames(bool watch)
    {
        if (watch == watchingFrames || closed && watch) return;
        watchingFrames = watch;
        if (watch) CompositionTarget.Rendering += FramePainted;
        else CompositionTarget.Rendering -= FramePainted;
    }

    private void FramePainted(object? sender, object e) => UiActivity.Frame();
}
