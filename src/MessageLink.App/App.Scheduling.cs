using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Send later and "Remind me about this message", where they meet the application. Both are local: a time kept in the
// protected store and a timer that runs while Message Link does. Scheduled messages go through the one outbox every
// composer uses; reminders are raised through the one notification observer, and are also handed to Windows for their
// moment so they come while Message Link is closed (ReminderSchedule), as are snoozed conversations' reminders.
public partial class App
{
    partial void AddSchedulingServices(ServiceCollection collection)
    {
        // The scheduled sends themselves are the client composition's (SendLater); the window adds only how a conversation names its account.
        collection.AddSingleton(new ScheduledAccountOf(ScheduledScopeAsync));
        collection.AddSingleton(sp => new ScheduledHeldNotices(sp.GetRequiredService<ScheduledSends>(), sp.GetRequiredService<NotificationObserver>(), sp.GetRequiredService<IChatReader>()));
        // Reminders Windows holds for their moment, so they come on time while Message Link is closed (ReminderSchedule). The
        // snooze service picks the schedule up from the container through its optional parameter.
        collection.AddSingleton<IScheduledNotifications>(sp => new WindowsScheduledNotifications(sp.GetRequiredService<WindowsNotifications>()));
        collection.AddSingleton(sp => new ReminderSchedule(sp.GetRequiredService<IScheduledNotifications>(), sp.GetRequiredService<INotificationStore>(),
            sp.GetRequiredService<NotificationPreferences>(), log: AppLog.Write));
        collection.AddSingleton(sp => new MessageReminders(sp.GetRequiredService<SavedMessages>(),
            async _ => await Ports.SavedMessageAccountsAsync(), sp.GetRequiredService<NotificationObserver>(),
            dispatcher: sp.GetRequiredService<IUiDispatcher>(), log: AppLog.Write, windows: sp.GetRequiredService<ReminderSchedule>()));
    }

    // A conversation as this PC last showed it, for building what Windows holds for a snooze: the list's copy of a single
    // conversation (LocalSearchCatalog, with this PC's names and settings), and a merged one from its members' copies. Null
    // for one not shown this session. Both are safe off the interface thread, where a snooze pass can run. Never a service.
    private static Func<string, MessageLink.Core.Messaging.ChatSummary?> LocalChat(LocalSearchCatalog catalog, MergedConversations merges) => id =>
    {
        if (!MergedConversations.IsMerged(id)) return catalog.Chat(id);
        if (merges.Find(id) is null) return null;
        try { return merges.Summary(id); }
        catch (InvalidOperationException) { return null; }
    };

    // What Windows holds for reminders follows what they should show: notifications on or off, Notification options (the
    // detail shown, a service off, its sound) and Pause each build them again. An account signing in or out changes which
    // reminders are wanted at all. Hooked once, with the reminders; the settings live as long as the app.
    private bool reminderSettingsHooked;
    private void HookReminderSettings()
    {
        if (reminderSettingsHooked || services?.GetService<NotificationSettings>() is not { } settings) return;
        reminderSettingsHooked = true;
        settings.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(NotificationSettings.Options) or nameof(NotificationSettings.Enabled)) RescheduleReminders(rebuild: true);
        };
        settings.PauseChanged += (_, _) => RescheduleReminders(rebuild: true);
    }

    private void RescheduleReminders(bool rebuild)
    {
        services?.GetService<MessageReminders>()?.Reschedule(rebuild);
        services?.GetService<NotificationSnoozeService>()?.Reschedule(rebuild);
    }

    // After a service signs out, named by the prefix its conversations' ids share: Windows stops holding its reminders (they
    // stay on this PC for when it is back), and every sender's photo on disk goes, since it may show someone from that
    // account. Called once the sign-out has worked, inside its caller's try: each step on its own, and none of them throws,
    // so a photo that could not be deleted never reads as "Could not sign out" or skips what the caller does next.
    internal void AccountSignedOut(string chatPrefix)
    {
        Step("reminders", () => services?.GetService<MessageReminders>()?.SignedOut(chatPrefix));
        Step("snoozes", () => services?.GetService<NotificationSnoozeService>()?.SignedOut(chatPrefix));
        Step("photos", () => services?.GetService<NotificationPhotos>()?.Clear("signed_out"));
        Step("jump list pictures", () => services?.GetService<JumpListIcons>()?.Clear("signed_out"));
        Step("saved photos", () => ForgetSavedPhotos(chatPrefix, "signed_out"));
    }

    // Google Messages' local data was reset: the service stays signed in, so its reminders are not set aside as a sign-out's
    // are (the reset ends Google's snoozes and reminders itself, and Windows lets them go as they end); only the photos go,
    // the senders' and the originals kept for its saved messages.
    internal void AccountDataReset()
    {
        Step("photos", () => services?.GetService<NotificationPhotos>()?.Clear("reset"));
        Step("jump list pictures", () => services?.GetService<JumpListIcons>()?.Clear("reset"));
        Step("saved photos", () => ForgetSavedPhotos("google-direct:", "reset"));
    }

    // The originals kept for saved messages from that account's conversations (SavedPhotos). The saved messages stay, as
    // they do through a sign-out; their photos are read from the service again once it is back. In the background: a
    // database delete must not hold up the sign-out's interface, and a failure is a line in the log, never a notice.
    private void ForgetSavedPhotos(string chatPrefix, string reason)
    {
        if (services?.GetService<SavedPhotos>() is not { } kept) return;
        _ = Task.Run(async () =>
        {
            try { await kept.ForgetAsync(chatPrefix, reason); }
            catch (Exception failure) { AppLog.Write($"saved photos forget failed reason={reason} error={failure.GetType().Name}"); }
        });
    }

    // A service reported itself connected (ConnectionHealth.Connected, brought to the interface thread): one signed out
    // here has its reminders handed back to Windows, and what Windows holds is looked at again, since a service that has
    // just signed in brings reminders of its own. A helper restarting, or a service still connecting, never set anything
    // aside: an account that is only not known keeps its reminders with Windows (ReminderSchedule).
    private void AccountConnected(string scope)
    {
        Step("reminders", () => services?.GetService<MessageReminders>()?.Connected(scope));
        Step("snoozes", () => services?.GetService<NotificationSnoozeService>()?.Connected(scope));
    }

    private static void Step(string what, Action step)
    {
        try { step(); }
        catch (Exception failure) { AppLog.Write($"account change step failed step={what} error={failure.GetType().Name}"); }
    }

    // Which Messenger account a conversation belongs to now, from the list this PC shows (never a service request); null for
    // any other service, whose ids already name their account or are cleared by their own reset, and for a conversation
    // not listed yet. On the interface thread, where the schedule runs.
    private Task<string?> ScheduledScopeAsync(string chatId) =>
        chatId.StartsWith("messenger:", StringComparison.Ordinal) && window?.Chats.Inbox.AllLoadedChats.FirstOrDefault(chat => chat.Id == chatId) is { } source
            ? Ports.SavedMessageScopeAsync(source) : Task.FromResult<string?>(null);

    // With the window, after notifications are registered: overdue scheduled messages are judged against this moment
    // (held rather than sent when long past), and reminders that came due while Message Link was closed are raised once the
    // start-up quiet period has passed, so they do not arrive among the start's own catching up.
    private void StartScheduling()
    {
        if (services?.GetService<ScheduledSends>() is { } scheduled)
            _ = StartScheduledSendsAsync(scheduled);
        services?.GetService<MessageReminders>()?.Start(ProgressIndicator.QuietRemaining(ProgressIndicator.StartupQuiet) + TimeSpan.FromSeconds(5));
        HookReminderSettings();
        HookAccountConnections();
    }

    // Once, with the reminders. Nothing has been signed out before this in a run, so a connection reported earlier at the
    // start has nothing to hand back. Taken to the interface thread, where the reminders' account lookups belong.
    private bool accountConnectionsHooked;
    private void HookAccountConnections()
    {
        if (accountConnectionsHooked) return;
        accountConnectionsHooked = true;
        Ports.ConnectionHealth.Connected += scope =>
        {
            try { _ = dispatcher?.InvokeAsync(() => { AccountConnected(scope); return Task.CompletedTask; }); }
            catch (Exception) { /* Shutting down: nothing to hand back. */ }
        };
    }

    private static async Task StartScheduledSendsAsync(ScheduledSends scheduled)
    {
        try { await scheduled.StartAsync(); }
        catch (Exception failure) { AppLog.Write($"scheduled-send load failed error={failure.GetType().Name}"); }
    }

    // First thing at quit: nothing scheduled starts sending once the app is closing. A message only waiting stays for the
    // next run, and is not sent at quit (nor is an Undo send's held message: that goes back to its draft).
    private void StopScheduling()
    {
        services?.GetService<ScheduledSends>()?.Stop();
        services?.GetService<MessageReminders>()?.Stop();
    }
}
