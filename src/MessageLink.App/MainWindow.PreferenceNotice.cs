using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MessageLink.App.Services;

namespace MessageLink.App;

// A setting that could not be written (AppPreferences.SaveFailed), or a settings file that could not be read at launch
// (AppPreferences.TakeUnreadableNotice). The choice stays in effect until Message Link closes, which the first notice says,
// because a privacy choice that quietly does not survive a restart is worse than one that refuses; the second says why
// private reading is on, because nothing else would. Over the whole window rather than in ActionNotice: Settings, where
// these changes are made, hides the chat list that bar lives in.
public sealed partial class MainWindow
{
    internal const string PreferenceSaveFailedMessage = "That setting couldn't be saved, so it may not last after Message Link closes.";
    internal const string PreferencesUnreadableMessage = "Your settings couldn't be read, so private reading is on for every service until you change it.";
    private InfoBar? preferenceNotice;

    private void InitializePreferenceNotice()
    {
        void Failed() { if (!closed) DispatcherQueue.TryEnqueue(() => ShowPreferenceNotice(PreferenceSaveFailedMessage)); }
        AppPreferences.SaveFailed += Failed;
        Closed += (_, _) => AppPreferences.SaveFailed -= Failed;
        // Once per run, after the window has been built.
        if (AppPreferences.TakeUnreadableNotice()) DispatcherQueue.TryEnqueue(() => ShowPreferenceNotice(PreferencesUnreadableMessage));
    }

    private void ShowPreferenceNotice(string message)
    {
        if (closed) return;
        if (preferenceNotice is null)
        {
            preferenceNotice = new InfoBar { Severity = InfoBarSeverity.Warning, IsClosable = true, VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(24, 56, 24, 0), MaxWidth = 560 };
            Microsoft.UI.Xaml.Controls.Canvas.SetZIndex(preferenceNotice, 20);
            Grid.SetRowSpan(preferenceNotice, Root.RowDefinitions.Count);
            Root.Children.Add(preferenceNotice);
        }
        preferenceNotice.Message = message;
        preferenceNotice.IsOpen = true;
    }
}
