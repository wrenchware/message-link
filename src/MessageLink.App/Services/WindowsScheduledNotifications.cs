using Microsoft.Win32;
using MessageLink.Core.Services;
using Windows.UI.Notifications;

namespace MessageLink.App.Services;

// Reminders Windows holds and shows at their moment, while Message Link is closed as much as while it runs (ReminderSchedule
// decides which). The Windows App SDK's notification manager has no schedule, so this is the older Windows toast notifier,
// under the same notification identity the Windows App SDK registered: a scheduled one shows as Message Link, with its
// name, icon and settings, and clicking it starts Message Link through the same activator with the same arguments as any other
// notification (WindowsNotifications.Payload builds both).
//
// That identity is not given by the Windows App SDK; for an app like this one (not packaged, no identity of its own set) it
// generates one at the first registration and keeps it at HKCU\Software\Classes\AppUserModelId\<the exe path with
// backslashes as dots>, value NotificationGUID, beside the identity's own key with the name and icon. It is read from there
// after registration (NotificationRegistration). Not found, not registered, or refused by Windows means unavailable: every
// reminder is then raised by the app. The program's rename to MessageLink.exe keeps the identity, and
// with it the reminders already scheduled under the old name (NotificationRegistration.AdoptEarlierName).
internal sealed class WindowsScheduledNotifications(WindowsNotifications notifications) : IScheduledNotifications
{
    private readonly Lock gate = new();
    private ToastNotifier? notifier;
    private bool looked;

    public bool IsAvailable => Notifier() is not null;

    public IReadOnlyList<ScheduledNotification> Pending()
    {
        if (Notifier() is not { } toasts) return [];
        return [.. toasts.GetScheduledToastNotifications().Where(toast => !string.IsNullOrEmpty(toast.Tag))
            .Select(toast => new ScheduledNotification(toast.Tag, toast.DeliveryTime))];
    }

    public void Add(NotificationContent content, DateTimeOffset at)
    {
        var toasts = Notifier() ?? throw new InvalidOperationException("Windows cannot hold notifications for this app.");
        var xml = new Windows.Data.Xml.Dom.XmlDocument();
        xml.LoadXml(notifications.Payload(content));
        // Kept in Notification Center for a day once shown, as every notification here is.
        toasts.AddToSchedule(new ScheduledToastNotification(xml, at)
        {
            Tag = content.Record.Id, Group = content.Record.GroupId ?? "messages",
            ExpirationTime = at.AddDays(1), SuppressPopup = content.Silent,
        });
    }

    public bool Remove(string id)
    {
        if (Notifier() is not { } toasts) return false;
        var removed = false;
        foreach (var toast in toasts.GetScheduledToastNotifications().Where(toast => toast.Tag == id).ToArray())
        {
            toasts.RemoveFromSchedule(toast);
            removed = true;
        }
        return removed;
    }

    private ToastNotifier? Notifier()
    {
        lock (gate)
        {
            if (notifier is not null || looked) return notifier;
            // Before registration there is nothing to look for yet; a development copy never registers.
            if (!notifications.IsReady) return null;
            looked = true;
            // A package's notifier is its own identity's; there is no registry entry to look up.
            if (AppPaths.IsPackaged)
            {
                try { notifier = ToastNotificationManager.CreateToastNotifier(); }
                catch (Exception failure) { AppLog.Write($"reminder schedule unavailable reason=notifier error={failure.GetType().Name}"); return null; }
                AppLog.Write("reminder schedule ready packaged=yes");
                return notifier;
            }
            var id = AppId();
            if (id is null) { AppLog.Write("reminder schedule unavailable reason=no_app_id"); return null; }
            try { notifier = ToastNotificationManager.CreateToastNotifier(id); }
            catch (Exception failure) { AppLog.Write($"reminder schedule unavailable reason=notifier error={failure.GetType().Name}"); return null; }
            AppLog.Write("reminder schedule ready");
            return notifier;
        }
    }

    private static string? AppId()
    {
        try
        {
            if (Environment.ProcessPath is not { Length: > 0 } exe) return null;
            if (NotificationRegistration.AppIdFor(Registry.CurrentUser, exe) is not { } id) return null;
            // Registered: the identity's own key names the app.
            using var registered = Registry.CurrentUser.OpenSubKey(NotificationRegistration.IdentityRoot + id);
            return registered?.GetValue("DisplayName") is string { Length: > 0 } ? id : null;
        }
        catch (Exception) { return null; }
    }
}
