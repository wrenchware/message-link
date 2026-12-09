using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Notification options, where they meet the application: unread repeats routed through the options, sender photos, and
// the one-time tray note's click.
public partial class App
{
    partial void AddNotificationOptionServices(ServiceCollection collection)
    {
        // Registered after the Windows presenter, so this is the one resolved. Unread repeats reach the presenter from
        // NotificationRepeatService without passing the observer; here they pick up the service's sound and the "Show in
        // notifications" choice, and stop for a service turned off. Everything else passes straight through.
        collection.AddSingleton<INotificationPresenter>(sp => new NotificationOptionsPresenter(sp.GetRequiredService<WindowsNotifications>(),
            () => sp.GetService<NotificationObserver>()));
        // "Show the sender's photo" (off unless turned on): the observer takes this through its optional parameter. Both picture
        // folders are named where the uninstaller's cleanup lists them, as it removes them whatever the user chooses.
        collection.AddSingleton(sp => new NotificationPhotos(AppPaths.Combine(PictureFolders.NotificationPhotos),
            new NotificationPhotoSource(() => sp.GetRequiredService<LocalAvatarStore>(), () => sp.GetRequiredService<ProviderAvatarReader>()),
            log: AppLog.Write));
        // The taskbar jump list's pictures, from the same pictures this PC keeps (MainWindow.JumpList).
        collection.AddSingleton(sp => new JumpListIcons(AppPaths.Combine(PictureFolders.JumpListIcons),
            new NotificationPhotoSource(() => sp.GetRequiredService<LocalAvatarStore>(), () => sp.GetRequiredService<ProviderAvatarReader>())));
    }

    // A sender's photo lives as long as its notification: it goes when the app takes the notification away, and every one
    // goes when the option is turned off or details are hidden. Clicking one is handled where activations arrive.
    partial void StartNotificationOptionServices(ServiceProvider provider)
    {
        if (provider.GetService<NotificationPhotos>() is not { } photos) return;
        if (provider.GetService<WindowsNotifications>() is { } toasts)
        {
            toasts.Removed += (_, id) => photos.Release(id);
            if (provider.GetService<NotificationObserver>() is { } observer) observer.LiveIds = toasts.LiveIdsAsync;
        }
        if (provider.GetService<NotificationSettings>() is { } settings)
            settings.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(NotificationSettings.Options) && settings.Options is var options &&
                    (!options.SenderPhoto || options.Detail == NotificationDetail.None))
                    photos.Clear(options.SenderPhoto ? "details_hidden" : "option_off");
            };
    }

    // With the window, after notifications are registered: photos whose notification Windows no longer has (dismissed,
    // expired) or older than a day go now and every hour. A notification-only process leaves this to the next full run.
    private void StartNotificationPhotoSweeps()
    {
        if (services?.GetService<NotificationPhotos>() is not { } photos || services.GetService<WindowsNotifications>() is not { } toasts) return;
        _ = photos.RunAsync(toasts.LiveIdsAsync, snoozeLifetime.Token);
    }

    // Clicking a notification, or one of its buttons, ends it: its photo goes off the UI thread.
    private void ReleaseNotificationPhoto(string? id)
    {
        if (id is not null && services?.GetService<NotificationPhotos>() is { } photos)
            _ = Task.Run(() => photos.Release(id));
    }

    partial void HandleNotificationActionFirst(string action, string id, ref bool handled)
    {
        // The one-time "Message Link is still running" note (MainWindow.FirstRun): clicking it opens the window it explains.
        if (action == FirstUse.TrayHintAction)
        {
            handled = true;
            AppLog.Write("tray hint opened");
            _ = EnsureWindow(origin: "notification").OpenFromShellAsync(new("notification"));
        }
    }
}
