using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// Reminders that come on time while Message Link is closed (ReminderSchedule), and the sender's photo on notifications
// (NotificationPhotos). Windows is a fake that holds scheduled notifications across "runs" of the app and shows them
// only when a check says Windows' moment has come; time moves only when a check moves it. Nothing here reaches Windows
// or a service. The one rule every check comes back to: exactly one notification per reminder, from the app or from
// Windows.
internal static class ReminderScheduleChecks
{
    private const string Chat = "messenger:reminder-schedule-thread";
    private const string Words = "synthetic scheduled reminder words";
    private const string Title = "Synthetic scheduled person";
    private static readonly DateTimeOffset Start = new(2026, 9, 28, 10, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await ScheduledHeldAsync();
        await RunningAsync();
        await ClosedAsync();
        await RestartAroundAsync();
        await CrashAfterTakeBackAsync();
        await CancelAndChangeAsync();
        await OptionsAsync();
        await AccountsAsync();
        await UnavailableAsync();
        await SnoozesAsync();
        PhotoOption();
        await PhotoFilesAsync();
        await PhotoNotificationsAsync();
        await SnoozeScheduleReadsNothingAsync();
        await BackAfterSignOutAsync();
        await SnoozeFromClosedNotificationAsync();
        PhotoClearNeverThrows();
    }

    // What Windows is handed for a snooze is built from this PC's copy of the conversation: scheduling again and again
    // (a snooze, Notification options, Pause, sign-out) never asks a service, which on Instagram is a live request. One
    // this PC has not shown yet keeps what Windows holds, and is looked for again until it is.
    private static async Task SnoozeScheduleReadsNothingAsync()
    {
        var pc = new Pc();
        var reads = new Chats(Summary(Chat) with { UnreadCount = 1 });
        var snoozes = new ObservedChatSnoozes(new Snoozes());
        var profile = (await NotificationIdentity.ProfileAsync(pc.Tokens))!;
        ChatSummary? shown = null;
        var service = new NotificationSnoozeService(snoozes, reads, pc.Observer(), pc.Tokens, null, pc.Schedule(), pc.Clock, localChat: _ => shown);
        var until = Start.AddHours(1);
        await snoozes.SetAsync(profile, Chat, until);
        await service.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 0 && reads.Reads == 0);
        // Shown in the list now: the next pass, with nothing else changed, hands it over.
        shown = Summary(Chat);
        await service.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 1 && pc.Windows.Held.Values.Single().Content.Title == Title);
        for (var change = 0; change < 5; change++)
        {
            service.Reschedule(rebuildAll: change % 2 == 0);
            await service.DeliverDueAsync();
        }
        service.SignedOut("instagram:");
        await service.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 1 && reads.Reads == 0);
        // Gone from the list again (a start still loading it): Windows keeps what it holds.
        shown = null;
        service.Reschedule(rebuildAll: true);
        await service.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 1 && reads.Reads == 0);
        Console.WriteLine("PASS Reminder schedule: a snooze is handed to Windows from this PC's copy of the conversation; scheduling again never reads a service");
    }

    // A service signed out and back: its reminders are with Windows again, and a later moment when its account is only
    // not known (a helper restarting) keeps them there rather than treating it as still signed out.
    private static async Task BackAfterSignOutAsync()
    {
        var pc = new Pc();
        using var run = pc.Launch();
        var at = Start.AddHours(1);
        await pc.SetAsync(at);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 1);
        lock (pc.Accounts) pc.Accounts.Clear();
        run.Reminders.SignedOut("messenger:");
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 0);
        lock (pc.Accounts) pc.Accounts["messenger:me"] = "scope-a";
        run.Reminders.Connected("messenger:");
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 1);
        // The helper restarts: for a moment the account is not known. Unknown is not signed out.
        lock (pc.Accounts) pc.Accounts.Clear();
        run.Reminders.Reschedule(rebuildAll: false);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 1);
        // Another service connecting hands back nothing of this one's.
        run.Reminders.SignedOut("messenger:");
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        run.Reminders.Connected("instagram:");
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 0);

        // Snoozes, the same way.
        var snoozePc = new Pc();
        var snoozes = new ObservedChatSnoozes(new Snoozes());
        var profile = (await NotificationIdentity.ProfileAsync(snoozePc.Tokens))!;
        ChatSummary? shown = Summary(Chat);
        var service = new NotificationSnoozeService(snoozes, new Chats(Summary(Chat)), snoozePc.Observer(), snoozePc.Tokens, null, snoozePc.Schedule(),
            snoozePc.Clock, localChat: _ => shown);
        await snoozes.SetAsync(profile, Chat, Start.AddHours(2));
        await service.DeliverDueAsync();
        Check(snoozePc.Windows.Held.Count == 1);
        shown = null;
        service.SignedOut("messenger:");
        await service.DeliverDueAsync();
        Check(snoozePc.Windows.Held.Count == 0);
        shown = Summary(Chat);
        service.Connected("messenger:");
        await service.DeliverDueAsync();
        Check(snoozePc.Windows.Held.Count == 1);
        shown = null;
        service.Reschedule(rebuildAll: false);
        await service.DeliverDueAsync();
        Check(snoozePc.Windows.Held.Count == 1);
        Console.WriteLine("PASS Reminder schedule: a service signed back in has its reminders and snoozes with Windows again, and a restart's unknown account keeps them");
    }

    // "Remind me in 1 hour" on a notification while Message Link is closed: the process Windows starts for the click
    // hands that snooze's reminder to Windows itself, since nothing else will before it ends; without Windows' schedule
    // it waits for the app's own run.
    private static async Task SnoozeFromClosedNotificationAsync()
    {
        foreach (var available in new[] { true, false })
        {
            var pc = new Pc();
            pc.Windows.Available = available;
            var snoozes = new ObservedChatSnoozes(new Snoozes());
            var profile = (await NotificationIdentity.ProfileAsync(pc.Tokens))!;
            var reads = new Chats(Summary(Chat));
            // Not started: the notification-only process never runs the snooze passes.
            var service = new NotificationSnoozeService(snoozes, reads, pc.Observer(), pc.Tokens, null, pc.Schedule(), pc.Clock, localChat: _ => null);
            var router = new NotificationActionRouter(pc.Records, pc.Tokens, null!, null!, pc.Presenter, snoozes, snoozeReminders: service);
            var clicked = new NotificationRecord(NotificationIdentity.Hash("synthetic-clicked"), profile, Chat, "incoming-1", DateTimeOffset.UtcNow, true, true,
                GroupId: NotificationIdentity.Hash(profile + "\n" + Chat));
            await pc.Records.UpdateAsync(clicked.Id, _ => (clicked, true));
            await router.HandleAsync(clicked.Id, "snooze", null);
            var snoozed = (await snoozes.ListAsync()).Single();
            Check(snoozed.ChatId == Chat && reads.Reads == 0);
            if (!available) { Check(pc.Windows.Held.Count == 0); continue; }
            var held = pc.Windows.Held.Values.Single();
            Check(held.At == snoozed.Until && held.Content.Record.Id == NotificationObserver.SnoozeReminderId(profile, Chat, snoozed.Until) &&
                held.Content.Title == "Message Link" && held.Content.Preview == "Snoozed reminder" && held.Content.Record.ChatId == Chat);
            // The next full run finds it already held, and neither adds a second nor raises its own.
            var next = new NotificationSnoozeService(snoozes, reads, pc.Observer(), pc.Tokens, null, pc.Schedule(), pc.Clock, localChat: _ => Summary(Chat));
            await next.DeliverDueAsync();
            Check(pc.Windows.Held.Count == 1 && pc.Presenter.Shown.Count == 0);
            pc.CheckLogPrivate();
        }
        Console.WriteLine("PASS Reminder schedule: a snooze clicked on a notification while Message Link is closed is handed to Windows in that process, without a service read");
    }

    // Clearing the senders' photos runs after a sign-out has worked; a folder that cannot be read must not throw back
    // into it.
    private static void PhotoClearNeverThrows()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Path.Combine(HarnessIsolation.DataRoot, "photos-locked-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "a.png"), [1]);
        var lines = new List<string>();
        var photos = new NotificationPhotos(folder, new PhotoSource(), log: lines.Add);
        var info = new DirectoryInfo(folder);
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var deny = new System.Security.AccessControl.FileSystemAccessRule(user, System.Security.AccessControl.FileSystemRights.ListDirectory,
            System.Security.AccessControl.AccessControlType.Deny);
        var security = info.GetAccessControl();
        security.AddAccessRule(deny);
        info.SetAccessControl(security);
        try
        {
            var removed = photos.Clear("signed_out");
            Check(removed == 0 && lines.Any(line => line.StartsWith("notification photos clear failed reason=signed_out error=", StringComparison.Ordinal)));
        }
        finally
        {
            security = info.GetAccessControl();
            security.RemoveAccessRule(deny);
            info.SetAccessControl(security);
        }
        Check(photos.Clear("signed_out") == 1);
        Console.WriteLine("PASS Sender's photo: clearing a folder that cannot be read says so in the log and never throws into the sign-out that asked");
    }

    // Running throughout: Windows holds it until just before its moment, the app takes it back and raises it, once.
    private static async Task RunningAsync()
    {
        var pc = new Pc();
        using var run = pc.Launch();
        var at = Start.AddHours(1);
        await pc.SetAsync(at);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        var held = pc.Windows.Held.Values.Single();
        Check(held.At == at && held.Content.Title == "Reminder · " + Title && held.Content.Preview == "A message you saved" && !held.Content.Silent);
        Check(held.Content.Record is { IsReminder: true, TakenBack: false } && held.Content.Record.ScheduledFor == at);
        Check(pc.Records.Get(held.Content.Record.Id) is { ScheduledFor: not null, TakenBack: false });
        await pc.MoveAsync(run, at - TimeSpan.FromSeconds(40) - pc.Clock.GetUtcNow());
        Check(pc.Windows.Held.Count == 0 && pc.Presenter.Shown.Count == 0 && pc.Records.Get(held.Content.Record.Id) is { TakenBack: true });
        await pc.MoveAsync(run, TimeSpan.FromSeconds(40));
        pc.Windows.DeliverDue();
        Check(pc.Presenter.Shown.Count == 1 && pc.Windows.Shown.Count == 0 && pc.Presenter.Shown[0].Preview == Words);
        for (var pass = 0; pass < 3; pass++) await pc.MoveAsync(run, TimeSpan.FromMinutes(5));
        pc.Windows.DeliverDue();
        Check(pc.Presenter.Shown.Count + pc.Windows.Shown.Count == 1);
        Check(pc.Logged("reminder scheduled kind=message") == 1 && pc.Logged("reminder unscheduled", "reason=app_running") == 1 && pc.Logged("reminder delivered_by=app kind=message") == 1);
        pc.CheckLogPrivate();
        Console.WriteLine("PASS Reminder schedule: while Message Link runs, Windows holds a reminder until just before its moment, then the app takes it back and raises it once");
    }

    // Closed at the moment: Windows shows it on time, and the next start only ends it. Clicking it opens through the
    // record checks, which refuse it once another account is signed in.
    private static async Task ClosedAsync()
    {
        var pc = new Pc();
        var at = Start.AddHours(1);
        string id;
        using (var first = pc.Launch())
        {
            await pc.SetAsync(at);
            await pc.MoveAsync(first, TimeSpan.FromSeconds(1));
            id = pc.Windows.Held.Keys.Single();
        }
        pc.Clock.Advance(at - pc.Clock.GetUtcNow() + TimeSpan.FromSeconds(1));
        pc.Windows.DeliverDue();
        Check(pc.Windows.Shown.Single() is { Record.IsReminder: true } shown && shown.Record.Id == id && !shown.Preview.Contains("synthetic", StringComparison.Ordinal));
        // The click, cold: the same record the app's own reminder has, and the account checks every notification has.
        var router = new NotificationActionRouter(pc.Records, pc.Tokens, null!, null!, pc.Presenter, null!);
        Check(await router.OpenAsync(id) is { IsReminder: true, ChatId: Chat } opened && opened.MessageId == "incoming-1");
        var other = new NotificationActionRouter(pc.Records, new FixedTokens("synthetic-other-account"), null!, null!, pc.Presenter, null!);
        Check(await other.OpenAsync(id) is null);
        pc.Clock.Advance(TimeSpan.FromHours(2));
        using (var second = pc.Launch(TimeSpan.FromSeconds(10)))
        {
            await pc.MoveAsync(second, TimeSpan.FromSeconds(11));
            Check(pc.Presenter.Shown.Count == 0 && (await pc.Saved.GetAsync("scope-a", Chat, "incoming-1")) is { RemindAt: null, RemindedAt: { } done } && done == at);
            await pc.MoveAsync(second, TimeSpan.FromMinutes(5));
            Check(pc.Presenter.Shown.Count == 0 && pc.Windows.Shown.Count == 1);
        }
        Check(pc.Logged("reminder delivered_by=windows kind=message") == 1 && pc.Logged("message-reminder delivered", "by=windows") == 1);
        pc.CheckLogPrivate();
        Console.WriteLine("PASS Reminder schedule: with Message Link closed Windows shows it on time, the next start only ends it, and another account's click opens nothing");
    }

    // Started just before the moment: the first pass takes it back. Started just after, with Windows late: taken back
    // and raised at once. Either way one notification.
    private static async Task RestartAroundAsync()
    {
        foreach (var offset in new[] { TimeSpan.FromSeconds(-30), TimeSpan.FromSeconds(10) })
        {
            var pc = new Pc();
            var at = Start.AddHours(1);
            using (var first = pc.Launch())
            {
                await pc.SetAsync(at);
                await pc.MoveAsync(first, TimeSpan.FromSeconds(1));
                Check(pc.Windows.Held.Count == 1);
            }
            pc.Clock.Advance(at + offset - pc.Clock.GetUtcNow());
            using (var second = pc.Launch())
            {
                await pc.MoveAsync(second, TimeSpan.FromSeconds(1));
                Check(pc.Windows.Held.Count == 0);
                await pc.MoveAsync(second, TimeSpan.FromSeconds(40));
                pc.Windows.DeliverDue();
                await pc.MoveAsync(second, TimeSpan.FromMinutes(3));
                Check(pc.Presenter.Shown.Count == 1 && pc.Windows.Shown.Count == 0);
            }
        }
        Console.WriteLine("PASS Reminder schedule: started just before or just after its moment, the app takes it back from Windows and it comes once");
    }

    // A run that took it back and then ended before its moment (a crash, or a quit inside the last 45 seconds): Windows
    // no longer holds it, and the next start raises it, late, once.
    private static async Task CrashAfterTakeBackAsync()
    {
        var pc = new Pc();
        var at = Start.AddHours(1);
        using (var first = pc.Launch())
        {
            await pc.SetAsync(at);
            await pc.MoveAsync(first, TimeSpan.FromSeconds(1));
            await pc.MoveAsync(first, at - TimeSpan.FromSeconds(30) - pc.Clock.GetUtcNow());
            Check(pc.Windows.Held.Count == 0 && pc.Presenter.Shown.Count == 0);
        }
        pc.Clock.Advance(TimeSpan.FromMinutes(10));
        pc.Windows.DeliverDue();
        using (var second = pc.Launch())
        {
            await pc.MoveAsync(second, TimeSpan.FromSeconds(1));
            await pc.MoveAsync(second, TimeSpan.FromMinutes(2));
        }
        Check(pc.Presenter.Shown.Count == 1 && pc.Windows.Shown.Count == 0 && pc.Presenter.Shown[0].Attribution!.StartsWith("Reminder for ", StringComparison.Ordinal));
        Console.WriteLine("PASS Reminder schedule: a run that took a reminder back and ended before its moment leaves it for the next start, which raises it once");
    }

    // Cancelled, unsaved or moved: Windows stops holding it at once, and holds a moved one for its new moment.
    private static async Task CancelAndChangeAsync()
    {
        var pc = new Pc();
        using var run = pc.Launch();
        var at = Start.AddHours(1);
        await pc.SetAsync(at);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        await pc.SetAsync(null);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 0 && pc.Logged("reminder unscheduled", "reason=gone") == 1);
        // Set again for the same moment: held again (the record Windows gave back is Windows' once more).
        await pc.SetAsync(at);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Values.Single().At == at);
        await pc.SetAsync(at.AddHours(1));
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Values.Single().At == at.AddHours(1));
        await pc.Saved.RemoveAsync("scope-a", Chat, "incoming-1");
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 0);
        pc.Clock.Advance(TimeSpan.FromHours(3));
        pc.Windows.DeliverDue();
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Shown.Count == 0 && pc.Presenter.Shown.Count == 0);
        Console.WriteLine("PASS Reminder schedule: a cancelled, unsaved or moved reminder is taken from Windows at once, and a moved one is held for its new moment");
    }

    // What Windows holds follows the options: never the words, No details, Pause at its moment, notifications off and
    // on.
    private static async Task OptionsAsync()
    {
        var pc = new Pc();
        using var run = pc.Launch();
        var at = Start.AddHours(1);
        await pc.SetAsync(at);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        NotificationContent Held() => pc.Windows.Held.Values.Single().Content;
        Check(!Held().Title.Contains("synthetic scheduled reminder", StringComparison.Ordinal) && !Held().Preview.Contains("synthetic", StringComparison.Ordinal));
        async Task ChangeAsync(Action change)
        {
            change();
            run.Reminders.Reschedule(rebuildAll: true);
            await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        }
        await ChangeAsync(() => pc.Preferences.Options = NotificationOptions.Default with { Detail = NotificationDetail.None });
        Check(Held() is { Title: "Message Link", Preview: "Reminder" });
        await ChangeAsync(() => pc.Preferences.Options = NotificationOptions.Default with { Detail = NotificationDetail.SenderOnly });
        Check(Held().Title == "Reminder · " + Title && Held().Preview == "A message you saved");
        await ChangeAsync(() => pc.Preferences.PausedUntil = () => at.AddMinutes(30));
        Check(Held().Silent);
        await ChangeAsync(() => pc.Preferences.PausedUntil = () => at.AddMinutes(-30));
        Check(!Held().Silent);
        await ChangeAsync(() => pc.Preferences.Enabled = false);
        Check(pc.Windows.Held.Count == 0 && pc.Logged("reason=notifications_off") == 1);
        await ChangeAsync(() => pc.Preferences.Enabled = true);
        Check(pc.Windows.Held.Count == 1);
        // Rebuilt in place: still one scheduled, still one notification in the end.
        await pc.MoveAsync(run, at - pc.Clock.GetUtcNow() + TimeSpan.FromSeconds(1));
        pc.Windows.DeliverDue();
        Check(pc.Presenter.Shown.Count + pc.Windows.Shown.Count == 1);
        pc.CheckLogPrivate();
        Console.WriteLine("PASS Reminder schedule: Windows never holds the words, and No details, Pause and notifications off rebuild or remove what it holds");
    }

    // Signed out here: Windows stops holding it. Not known yet (a start still connecting): kept. Back: held again.
    private static async Task AccountsAsync()
    {
        var pc = new Pc();
        using var run = pc.Launch();
        var at = Start.AddHours(1);
        await pc.SetAsync(at);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        lock (pc.Accounts) pc.Accounts.Clear();
        run.Reminders.Reschedule(rebuildAll: false);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 1);
        run.Reminders.SignedOut("messenger:");
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 0);
        lock (pc.Accounts) pc.Accounts["messenger:me"] = "scope-a";
        run.Reminders.Reschedule(rebuildAll: false);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 1);
        await pc.MoveAsync(run, at - pc.Clock.GetUtcNow() + TimeSpan.FromSeconds(1));
        pc.Windows.DeliverDue();
        Check(pc.Presenter.Shown.Count + pc.Windows.Shown.Count == 1);
        Console.WriteLine("PASS Reminder schedule: signing a service out takes its reminders from Windows, an account not known yet keeps them, signing back in holds them again");
    }

    // Where Windows cannot hold one (a development copy), or refuses it, the app raises it itself.
    private static async Task UnavailableAsync()
    {
        foreach (var failing in new[] { false, true })
        {
            var pc = new Pc();
            pc.Windows.Available = failing; pc.Windows.FailAdd = failing;
            using var run = pc.Launch();
            var at = Start.AddHours(1);
            await pc.SetAsync(at);
            await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
            Check(pc.Windows.Held.Count == 0 && (!failing || pc.Logged("reminder schedule failed") == 1));
            await pc.MoveAsync(run, at - pc.Clock.GetUtcNow() + TimeSpan.FromSeconds(1));
            Check(pc.Presenter.Shown.Count == 1);
        }
        Console.WriteLine("PASS Reminder schedule: without Windows' schedule, or when it refuses one, the app raises the reminder itself");
    }

    // Snoozes: held by Windows as they are set, shown by Windows while closed and then only ended, taken back while
    // running (the app's own knows what is unread), and taken away when the snooze ends early.
    private static async Task SnoozesAsync()
    {
        var pc = new Pc();
        var chats = new Chats(Summary(Chat) with
        {
            UnreadCount = 1, Preview = Message("incoming-9", Chat, Start.AddMinutes(-1), Words, false),
        });
        var snoozes = new ObservedChatSnoozes(new Snoozes());
        var profile = (await NotificationIdentity.ProfileAsync(pc.Tokens))!;
        NotificationSnoozeService Service(Pc machine) =>
            new(snoozes, chats, machine.Observer(), machine.Tokens, null, machine.Schedule(), machine.Clock, localChat: _ => chats.Summary);
        var first = Service(pc);
        await first.DeliverDueAsync();
        var until = Start.AddHours(1);
        await snoozes.SetAsync(profile, Chat, until);
        await first.DeliverDueAsync();
        var held = pc.Windows.Held.Values.Single();
        Check(held.At == until && held.Content.Record is { IsReminder: false } record && record.Id == NotificationObserver.SnoozeReminderId(profile, Chat, until));
        Check(held.Content.Title == Title && held.Content.Preview == "Snoozed reminder" && !held.Content.Preview.Contains("synthetic", StringComparison.Ordinal));
        // Closed at the moment: Windows shows it; the next start ends the snooze and raises nothing.
        pc.Clock.Advance(until - pc.Clock.GetUtcNow() + TimeSpan.FromSeconds(1));
        pc.Windows.DeliverDue();
        var second = Service(pc);
        Check(await second.DeliverDueAsync() == 0 && (await snoozes.ListAsync()).Count == 0 && pc.Presenter.Shown.Count == 0 && pc.Windows.Shown.Count == 1);
        // Running: taken back within the last 45 seconds, then raised by the app at its moment.
        var next = pc.Clock.GetUtcNow().AddHours(1);
        await snoozes.SetAsync(profile, Chat, next);
        await second.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 1);
        pc.Clock.Advance(next - TimeSpan.FromSeconds(30) - pc.Clock.GetUtcNow());
        await second.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 0 && pc.Presenter.Shown.Count == 0);
        pc.Clock.Advance(TimeSpan.FromSeconds(31));
        pc.Windows.DeliverDue();
        Check(await second.DeliverDueAsync() == 1 && pc.Presenter.Shown.Count == 1 && pc.Windows.Shown.Count == 1 && (await snoozes.ListAsync()).Count == 0);
        // Ended early (the conversation read, or unsnoozed): Windows lets it go.
        await snoozes.SetAsync(profile, Chat, pc.Clock.GetUtcNow().AddHours(2));
        await second.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 1);
        await snoozes.SetAsync(profile, Chat, null);
        await second.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 0);
        pc.CheckLogPrivate();
        Console.WriteLine("PASS Reminder schedule: a snooze is held by Windows, shown by it while closed and only ended after, taken back while running, let go when it ends early");
    }

    private static void PhotoOption()
    {
        Check(NotificationOptions.Default.SenderPhoto);
        Check(NotificationOptions.FromJson("""{"detail":"sender_only"}""").SenderPhoto);
        Check(NotificationOptions.FromJson("""{"sender_photo":"false"}""").SenderPhoto);
        var off = NotificationOptions.Default with { SenderPhoto = false };
        Check(!NotificationOptions.FromJson(off.ToJson()).SenderPhoto && NotificationOptions.FromJson(NotificationOptions.Default.ToJson()).SenderPhoto);
        Console.WriteLine("PASS Sender's photo: on unless turned off, and only an explicit false in the options file turns it off");
    }

    // The files: named by a one-way tag, gone when released, when Windows no longer has the notification, after a day,
    // or all at once.
    private static async Task PhotoFilesAsync()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var directory = Path.Combine(Path.GetTempPath(), "nb-photo-checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var source = new PhotoSource();
            var photos = new NotificationPhotos(directory, source, clock);
            var chat = Summary(Chat);
            string a = NotificationIdentity.Hash("a"), b = NotificationIdentity.Hash("b"), c = NotificationIdentity.Hash("c");
            var path = (await photos.PrepareAsync(a, chat, null))!;
            Check(File.Exists(path) && Path.GetFileName(path) == NotificationPhotos.FileName(a) && File.ReadAllBytes(path).SequenceEqual(PhotoSource.Bytes));
            Check(!path.Contains(Chat, StringComparison.Ordinal) && !path.Contains(a, StringComparison.OrdinalIgnoreCase));
            await photos.PrepareAsync(b, chat, null);
            photos.Release(a);
            Check(!File.Exists(path) && File.Exists(Path.Combine(directory, NotificationPhotos.FileName(b))));
            await photos.PrepareAsync(a, chat, null);
            await photos.PrepareAsync(c, chat, null);
            // Windows still has a; b and c are gone, but only after a moment's settling.
            clock.Advance(TimeSpan.FromMinutes(1));
            Check(photos.Sweep([a]) == 0);
            clock.Advance(TimeSpan.FromMinutes(2));
            Check(photos.Sweep([a]) == 2 && File.Exists(Path.Combine(directory, NotificationPhotos.FileName(a))));
            // Unknown what Windows has: only age decides, and a day is the most any picture lives.
            Check(photos.Sweep(null) == 0);
            clock.Advance(NotificationPhotos.Lifetime);
            Check(photos.Sweep([a]) == 1 && Directory.GetFiles(directory).Length == 0);
            await photos.PrepareAsync(a, chat, null);
            await photos.PrepareAsync(b, chat, null);
            Check(photos.Clear("option_off") == 2 && Directory.GetFiles(directory).Length == 0);
            source.Next = null;
            Check(await photos.PrepareAsync(a, chat, null) is null && Directory.GetFiles(directory).Length == 0);
        }
        finally { try { Directory.Delete(directory, true); } catch (DirectoryNotFoundException) { } }
        Console.WriteLine("PASS Sender's photo: a file named by a one-way tag, gone when released, when Windows drops the notification, after a day, or all at once");
    }

    // Which notifications get one: only with the option on, never with No details or for spam, not on a repeat once
    // turned off, and a merged conversation's own picture.
    private static async Task PhotoNotificationsAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "nb-photo-checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var source = new PhotoSource();
            var photos = new NotificationPhotos(directory, source);
            var tokens = new FixedTokens("synthetic-photo-token");
            var state = new PrivateState(new MemoryStore(), tokens);
            var merges = new MergedConversations(state);
            var preferences = new NotificationPreferences { RequireUnreadSnapshot = false };
            var presenter = new Presenter();
            var observer = new NotificationObserver(null!, null!, null!, tokens, new Records(), presenter, preferences, merges, null, photos);
            var chat = Summary(Chat);
            var at = DateTimeOffset.UtcNow;
            var index = 0;
            async Task<NotificationContent> RemindAsync(ChatSummary about)
            {
                var message = Message("incoming-" + ++index, about.Id, at, Words, false);
                Check(await observer.RemindAboutMessageAsync(about, message, "scope-a", at) == ReminderOutcome.Shown);
                return presenter.Shown[^1];
            }
            preferences.Options = NotificationOptions.Default with { SenderPhoto = false };
            Check((await RemindAsync(chat)).Photo is null && source.Asked.Count == 0);
            preferences.Options = NotificationOptions.Default with { SenderPhoto = true };
            var shown = await RemindAsync(chat);
            Check(shown.Photo is { } photo && File.Exists(photo) && Path.GetFileName(photo) == NotificationPhotos.FileName(shown.Record.Id) && source.Asked[^1] == Chat);
            Check(observer.ForRepeat(shown with { IsRepeat = true })!.Photo == shown.Photo);
            preferences.Options = NotificationOptions.Default with { SenderPhoto = true, Detail = NotificationDetail.None };
            Check((await RemindAsync(chat)).Photo is null && observer.ForRepeat(shown with { IsRepeat = true })!.Photo is null);
            preferences.Options = NotificationOptions.Default with { SenderPhoto = true };
            Check((await RemindAsync(chat with { IsSpam = true })).Photo is null);
            preferences.Options = NotificationOptions.Default with { SenderPhoto = false };
            Check(observer.ForRepeat(shown with { IsRepeat = true })!.Photo is null);
            // Merged: the conversation's own picture, as its row shows it.
            preferences.Options = NotificationOptions.Default with { SenderPhoto = true };
            var other = Summary("instagram:reminder-schedule-other") with { Network = "Instagram", AccountId = "instagram:me" };
            var merged = await merges.MergeAsync("Synthetic merged person", [chat, other]);
            var asked = source.Asked.Count;
            Check((await RemindAsync(other)).Photo is not null && source.Asked.Count == asked + 1 && source.Asked[^1] == merged);
        }
        finally { try { Directory.Delete(directory, true); } catch (DirectoryNotFoundException) { } }
        Console.WriteLine("PASS Sender's photo: only with the option on, never with No details or for spam, dropped from repeats once off, a merged conversation's own picture");
    }

    private static ChatSummary Summary(string id) => new(id, "messenger:me", Title, "Messenger",
        "single", Start, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [new("synthetic-contact", "Synthetic person")], 1);
    private static ChatMessage Message(string id, string chat, DateTimeOffset at, string text, bool outgoing) =>
        new(id, chat, outgoing ? "self" : "synthetic-contact", outgoing ? "You" : "Synthetic person", at, at.ToUnixTimeMilliseconds().ToString(), text, "text",
            outgoing, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Reminder schedule assertion failed at ReminderScheduleChecks.cs:{line}"); }

    // One PC: what outlives a run of the app (the saved messages, the notification records, Windows' schedule, the
    // clock) and what each run builds again (Launch). A scheduled message held as not sent says so once, across a
    // restart, naming nothing it said; the ones worth telling are recent, and held for a reason that isn't the person's
    // own doing.
    private static async Task ScheduledHeldAsync()
    {
        var pc = new Pc();
        var chat = Summary(Chat);
        Check(await pc.Observer().ScheduledHeldAsync(chat, "local:scheduled:held-1"));
        var shown = pc.Presenter.Shown.Single();
        Check(shown.Title == chat.Title && shown.Preview.Contains("wasn't sent", StringComparison.Ordinal) && shown.Record is { ChatId: Chat, IsReminder: true, CanReply: false });
        Check(await pc.Observer().ScheduledHeldAsync(chat, "local:scheduled:held-1") && pc.Presenter.Shown.Count == 1);
        Check(await pc.Observer().ScheduledHeldAsync(chat, "local:scheduled:held-2") && pc.Presenter.Shown.Count == 2);
        pc.Preferences.Options = NotificationOptions.Default with { Detail = NotificationDetail.None };
        Check(await pc.Observer().ScheduledHeldAsync(chat, "local:scheduled:held-3") && pc.Presenter.Shown[^1].Title == "Message Link");

        var now = Start;
        ScheduledSend Row(ScheduledSendState state, ScheduledSendReason reason, TimeSpan age) => new("local:scheduled:x", Chat, "words", now - age, now - age - TimeSpan.FromDays(1), State: state, Reason: reason);
        Check(ScheduledHeldNotices.Tellable(Row(ScheduledSendState.NotSent, ScheduledSendReason.Refused, TimeSpan.FromMinutes(5)), now));
        Check(ScheduledHeldNotices.Tellable(Row(ScheduledSendState.NotSent, ScheduledSendReason.None, -TimeSpan.FromDays(3)), now));
        Check(!ScheduledHeldNotices.Tellable(Row(ScheduledSendState.NotSent, ScheduledSendReason.Closed, TimeSpan.FromDays(2)), now));
        Check(!ScheduledHeldNotices.Tellable(Row(ScheduledSendState.Waiting, ScheduledSendReason.None, TimeSpan.Zero), now));
        Check(!ScheduledHeldNotices.Tellable(Row(ScheduledSendState.NotSent, ScheduledSendReason.Moved, TimeSpan.FromMinutes(5)), now));
        Console.WriteLine("PASS A scheduled message held as not sent says so once on the PC, across a restart, and only recent ones do");
    }

    private sealed class Pc
    {
        public readonly ManualClock Clock = new(Start);
        public readonly MemoryStore Store = new();
        public readonly SavedMessages Saved;
        public readonly Records Records = new();
        public readonly FakeWindows Windows;
        public readonly Presenter Presenter = new();
        public readonly NotificationPreferences Preferences = new() { RequireUnreadSnapshot = false };
        public readonly FixedTokens Tokens = new("synthetic-schedule-token");
        public readonly Dictionary<string, string> Accounts = new() { ["messenger:me"] = "scope-a" };
        private readonly List<string> log = [];

        public Pc() { Saved = new SavedMessages(Store, Clock); Windows = new FakeWindows(Clock); }

        public NotificationObserver Observer() => new(null!, null!, null!, Tokens, Records, Presenter, Preferences);
        public ReminderSchedule Schedule() => new(Windows, Records, Preferences, Clock, Log);

        public Run Launch(TimeSpan? quiet = null)
        {
            var reminders = new MessageReminders(Saved, _ =>
            {
                lock (Accounts) return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(Accounts));
            }, Observer(), Clock, log: Log, windows: Schedule());
            reminders.Start(quiet ?? TimeSpan.Zero);
            return new Run(reminders);
        }

        public Task SetAsync(DateTimeOffset? at) =>
            Saved.SetReminderAsync("scope-a", Summary(Chat), Message("incoming-1", Chat, Start.AddMinutes(-3), Words, false), at);

        public async Task MoveAsync(Run run, TimeSpan by)
        {
            Clock.Advance(by);
            await run.Reminders.Idle;
            // A change announced during the pass (a reminder ended) asks for one more.
            Clock.Advance(TimeSpan.Zero);
            await run.Reminders.Idle;
        }

        private void Log(string line) { lock (log) log.Add(line); }
        public int Logged(params string[] parts) { lock (log) return log.Count(line => parts.All(part => line.Contains(part, StringComparison.Ordinal))); }
        public void CheckLogPrivate()
        {
            lock (log)
                foreach (var line in log)
                    Check(!line.Contains("synthetic", StringComparison.Ordinal) && !line.Contains(Chat, StringComparison.Ordinal) &&
                        !line.Contains(Title, StringComparison.Ordinal) && !line.Contains("scope-a", StringComparison.Ordinal));
        }
    }

    private sealed class Run(MessageReminders reminders) : IDisposable
    {
        public MessageReminders Reminders { get; } = reminders;
        // A quit, or a crash: nothing is handed back to Windows on the way out.
        public void Dispose() => Reminders.Dispose();
    }

    // Windows' schedule: kept across runs, refuses a moment already past, and shows what is due only when told to.
    private sealed class FakeWindows(TimeProvider clock) : IScheduledNotifications
    {
        public bool Available = true, FailAdd;
        public readonly Dictionary<string, (NotificationContent Content, DateTimeOffset At)> Held = new(StringComparer.Ordinal);
        public readonly List<NotificationContent> Shown = [];
        public bool IsAvailable => Available;
        public IReadOnlyList<ScheduledNotification> Pending() { lock (Held) return [.. Held.Select(pair => new ScheduledNotification(pair.Key, pair.Value.At))]; }
        public void Add(NotificationContent content, DateTimeOffset at)
        {
            if (FailAdd) throw new InvalidOperationException("Synthetic refusal.");
            if (at <= clock.GetUtcNow()) throw new ArgumentException("A moment already past.");
            lock (Held) Held[content.Record.Id] = (content, at);
        }
        public bool Remove(string id) { lock (Held) return Held.Remove(id); }
        public void DeliverDue()
        {
            lock (Held)
                foreach (var (id, item) in Held.Where(pair => pair.Value.At <= clock.GetUtcNow()).ToArray())
                { Held.Remove(id); Shown.Add(item.Content); }
        }
    }

    private sealed class Presenter : INotificationPresenter
    {
        public readonly List<NotificationContent> Shown = [];
        public Task ShowMessageAsync(NotificationContent content) { lock (Shown) Shown.Add(content); return Task.CompletedTask; }
        public Task ShowResultAsync(NotificationRecord record, string status) => Task.CompletedTask;
        public Task RemoveAsync(string id) => Task.CompletedTask;
    }

    private sealed class Records : INotificationStore
    {
        private readonly Dictionary<string, NotificationRecord> records = [];
        public NotificationRecord? Get(string id) { lock (records) return records.GetValueOrDefault(id); }
        public Task<T> UpdateAsync<T>(string id, Func<NotificationRecord?, (NotificationRecord? Record, T Result)> mutation, CancellationToken cancellationToken = default)
        {
            lock (records)
            {
                records.TryGetValue(id, out var prior);
                var (next, result) = mutation(prior);
                if (next is not null) records[id] = next;
                return Task.FromResult(result);
            }
        }
    }

    private sealed class Snoozes : IChatSnoozes
    {
        private readonly Dictionary<(string, string), DateTimeOffset> items = [];
        public Task<DateTimeOffset?> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default)
        { lock (items) return Task.FromResult<DateTimeOffset?>(items.TryGetValue((profile, chatId), out var until) ? until : null); }
        public Task SetAsync(string profile, string chatId, DateTimeOffset? until, CancellationToken cancellationToken = default)
        {
            lock (items) { if (until is { } value) items[(profile, chatId)] = value; else items.Remove((profile, chatId)); }
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<ChatSnooze>> ListAsync(CancellationToken cancellationToken = default)
        { lock (items) return Task.FromResult<IReadOnlyList<ChatSnooze>>([.. items.Select(pair => new ChatSnooze(pair.Key.Item1, pair.Key.Item2, pair.Value))]); }
    }

    // Counts each conversation read, which scheduling must never make.
    private sealed class Chats(ChatSummary summary) : IChatReader
    {
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>([summary], false, null, null));
        public int Reads;
        public ChatSummary Summary => summary;
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) { Interlocked.Increment(ref Reads); return Task.FromResult(summary); }
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(summary.Preview is { } preview ? [preview] : [], false, null, null));
    }

    // A picture this PC "keeps": fixed bytes, and which conversation each one was asked for.
    private sealed class PhotoSource : INotificationPhotoSource
    {
        public static readonly byte[] Bytes = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4];
        public byte[]? Next = Bytes;
        public readonly List<string> Asked = [];
        public Task<byte[]?> ReadAsync(ChatSummary chat, string? senderId, CancellationToken token)
        {
            lock (Asked) Asked.Add(chat.Id);
            return Task.FromResult(Next);
        }
    }

    private sealed class FixedTokens(string token) : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>(token);
    }

    private sealed class MemoryStore : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = new(StringComparer.Ordinal);
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) { lock (values) return Task.FromResult(values.TryGetValue(key, out var value) ? value.ToArray() : null); }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) { lock (values) values[key] = value.ToArray(); return Task.CompletedTask; }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { lock (values) values.Remove(key); return Task.CompletedTask; }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        { lock (values) return Task.FromResult<IReadOnlyList<string>>([.. values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]); }
    }

    // Time moves only when a check advances it; a timer fires when its moment is passed.
    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private readonly object gate = new();
        private DateTimeOffset now = start;
        private readonly List<Timer> timers = [];
        public override DateTimeOffset GetUtcNow() { lock (gate) return now; }
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public void Advance(TimeSpan by)
        {
            Timer[] due;
            lock (gate)
            {
                now += by;
                due = [.. timers.Where(t => t.Due <= now)];
                foreach (var timer in due) timers.Remove(timer);
            }
            foreach (var timer in due) timer.Fire();
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }
        private sealed class Timer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset Due { get; private set; }
            public void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock.gate)
                {
                    clock.timers.Remove(this);
                    if (dueTime == Timeout.InfiniteTimeSpan) return true;
                    Due = clock.now + dueTime;
                    clock.timers.Add(this);
                }
                return true;
            }
            public void Dispose() { lock (clock.gate) clock.timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
