using MessageLink.App.Services.GoogleMessages;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// When the phone says whether Google Messages is its default SMS app (GoogleDefaultSmsApp), whatever is open says it
// too: a Google Messages composer re-reads its permission, which carries the caution, and Settings its card's line.
// Nothing here asks the phone anything.
public sealed partial class MainWindow
{
    private void InitializeGoogleDefaultSms()
    {
        if (App.Ports.GoogleAccount is not { } backend) return;
        void Changed(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
        {
            if (closed) return;
            UpdateSettingsStatus();
            foreach (var composer in (IEnumerable<ComposerViewModel>)[Composer, .. conversationWindows.Composers])
                if (composer.ChatId is { } id && GoogleModels.Owns(id)) _ = composer.RefreshPermissionAsync();
        });
        backend.DefaultSmsAppChanged += Changed;
        Closed += (_, _) => backend.DefaultSmsAppChanged -= Changed;
    }
}
