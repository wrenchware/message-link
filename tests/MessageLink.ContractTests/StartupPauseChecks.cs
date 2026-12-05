using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// Pause notifications, Start with Windows and the shortcut that shows Message Link, as far as they run without WinUI:
// the pause's clock rules and how it reaches the notification observer, the Run value against a scratch registry key
// (the real Run key is never opened for writing), and the global hotkey on message-only windows of the test's own. The
// Settings rows and a real WM_HOTKEY reaching the main window are checked on the development copy.
internal static class StartupPauseChecks
{
    public static async Task RunAsync()
    {
        Pause();
        Morning();
        await Observer();
        await PauseFile();
        await Repeats();
        Preferences();
        if (OperatingSystem.IsWindows()) Startup();
        else Console.WriteLine("PASS Start with Windows checks need Windows; skipped here");
        Hotkey();
    }

    private static readonly TimeZoneInfo PlusTwo = TimeZoneInfo.CreateCustomTimeZone("Harness+2", TimeSpan.FromHours(2), "Harness+2", "Harness+2");

    private static void Pause()
    {
        var clock = new Clock(new DateTimeOffset(2026, 5, 10, 10, 0, 0, TimeSpan.FromHours(2)), PlusTwo);
        var pause = new NotificationPause(clock);
        var changes = 0;
        pause.Changed += (_, _) => changes++;
        Check(!pause.IsPaused && pause.Until is null && pause.Reason() is null && pause.Describe() == "");
        Console.WriteLine("PASS A pause that was never set reports nothing, and gives no reason to hold a banner back");

        pause.PauseFor(TimeSpan.FromHours(1));
        var eleven = new DateTime(2026, 5, 10, 11, 0, 0).ToString("t", CultureInfo.CurrentCulture);
        Check(changes == 1 && pause.IsPaused && pause.Until == clock.Now.AddHours(1));
        Check(pause.Reason() == "paused until " + eleven && pause.Describe() == "Paused until " + eleven);
        clock.Now = clock.Now.AddMinutes(59);
        Check(pause.IsPaused);
        clock.Now = clock.Now.AddMinutes(2);
        Check(!pause.IsPaused && pause.Until is null && pause.Reason() is null && pause.Describe() == "" && changes == 1);
        Console.WriteLine("PASS Paused for an hour is paused before the hour and not after, with nothing needed to end it");

        pause.Resume();
        Check(changes == 2 && !pause.IsPaused);
        pause.Resume();
        Check(changes == 2);
        Console.WriteLine("PASS Resume announces itself once, and not again when there is nothing to resume");

        pause.Restore(clock.Now.AddMinutes(-5));
        pause.Restore(null);
        Check(!pause.IsPaused && changes == 2);
        pause.Restore(clock.Now.AddMinutes(30));
        Check(pause.IsPaused && changes == 3 && pause.Until == clock.Now.AddMinutes(30));
        pause.Resume();
        Console.WriteLine("PASS A saved pause already past is ignored and announces nothing; one still ahead is restored");

        clock.Now = new DateTimeOffset(2026, 5, 10, 23, 0, 0, TimeSpan.FromHours(2));
        pause.PauseUntilMorning();
        var eight = new DateTime(2026, 5, 11, 8, 0, 0).ToString("t", CultureInfo.CurrentCulture);
        Check(pause.Until == new DateTimeOffset(2026, 5, 11, 8, 0, 0, TimeSpan.FromHours(2)));
        Check(pause.Describe() == "Paused until tomorrow, " + eight && pause.Reason() == "paused until " + eight);
        Console.WriteLine("PASS Until the morning names tomorrow in Settings and the plain time as the delivery reason");

        // Settings stays loaded, so the words must change at midnight as well as when the pause ends.
        Check(pause.NextChange() == new DateTimeOffset(2026, 5, 11, 0, 0, 0, TimeSpan.FromHours(2)));
        clock.Now = new DateTimeOffset(2026, 5, 11, 1, 30, 0, TimeSpan.FromHours(2));
        Check(pause.Describe() == "Paused until " + eight && pause.NextChange() == pause.Until);
        pause.Resume();
        Check(pause.NextChange() is null);
        pause.PauseFor(TimeSpan.FromHours(1));
        Check(pause.NextChange() == clock.Now.AddHours(1));
        pause.Resume();
        Console.WriteLine("PASS A pause across midnight is re-worded at midnight (\"tomorrow\" dropped), and otherwise when it ends");

        var threw = false;
        try { pause.PauseFor(TimeSpan.Zero); } catch (ArgumentOutOfRangeException) { threw = true; }
        Check(threw && !pause.IsPaused);
        Console.WriteLine("PASS A pause of no length is refused rather than recorded");
    }

    private static void Morning()
    {
        var offset = TimeSpan.FromHours(2);
        Check(NotificationPause.MorningAfter(new(2026, 5, 10, 23, 0, 0, offset), PlusTwo) == new DateTimeOffset(2026, 5, 11, 8, 0, 0, offset));
        Check(NotificationPause.MorningAfter(new(2026, 5, 10, 2, 0, 0, offset), PlusTwo) == new DateTimeOffset(2026, 5, 10, 8, 0, 0, offset));
        Check(NotificationPause.MorningAfter(new(2026, 5, 10, 4, 0, 0, offset), PlusTwo) == new DateTimeOffset(2026, 5, 11, 8, 0, 0, offset));
        Check(NotificationPause.MorningAfter(new(2026, 5, 10, 9, 0, 0, offset), PlusTwo) == new DateTimeOffset(2026, 5, 11, 8, 0, 0, offset));
        // Given in another offset, the moment is still read on this zone's clock: 22:30 UTC is 00:30 here.
        Check(NotificationPause.MorningAfter(new(2026, 5, 10, 22, 30, 0, TimeSpan.Zero), PlusTwo) == new DateTimeOffset(2026, 5, 11, 8, 0, 0, offset));
        var eight = new DateTime(2026, 5, 11, 8, 0, 0).ToString("t", CultureInfo.CurrentCulture);
        Check(NotificationPause.MorningLabel(new(2026, 5, 10, 23, 0, 0, offset), PlusTwo) == $"Until {eight} tomorrow");
        Check(NotificationPause.MorningLabel(new(2026, 5, 10, 2, 0, 0, offset), PlusTwo) == $"Until {eight}");
        Console.WriteLine("PASS Until the morning is 8:00 the next day, or this day's 8:00 in the small hours, and says which");

        var local = NotificationPause.MorningAfter(DateTimeOffset.Now);
        var onClock = TimeZoneInfo.ConvertTime(local, TimeZoneInfo.Local);
        Check(onClock.Hour == 8 && onClock.Minute == 0 && local > DateTimeOffset.Now && local - DateTimeOffset.Now <= TimeSpan.FromHours(30));
        Console.WriteLine("PASS On this PC's own clock the morning is at 8:00 and within the next day and a bit");

        if (Eastern() is not { } eastern)
        {
            Console.WriteLine("PASS Daylight saving checks skipped: no Eastern time zone on this system");
            return;
        }
        // 1 November 2026: clocks go back at 2:00, so the night is an hour longer and 8:00 is at -5 rather than -4.
        var before = new DateTimeOffset(2026, 10, 31, 23, 0, 0, TimeSpan.FromHours(-4));
        var fallMorning = NotificationPause.MorningAfter(before, eastern);
        Check(fallMorning == new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.FromHours(-5)) && fallMorning - before == TimeSpan.FromHours(10));
        Check(NotificationPause.MorningAfter(new DateTimeOffset(2026, 11, 1, 1, 30, 0, TimeSpan.FromHours(-4)), eastern) ==
            new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.FromHours(-5)));
        // 8 March 2026: clocks go forward, so the night is an hour shorter.
        var spring = new DateTimeOffset(2026, 3, 7, 23, 0, 0, TimeSpan.FromHours(-5));
        var springMorning = NotificationPause.MorningAfter(spring, eastern);
        Check(springMorning == new DateTimeOffset(2026, 3, 8, 8, 0, 0, TimeSpan.FromHours(-4)) && springMorning - spring == TimeSpan.FromHours(8));
        Console.WriteLine("PASS Across a daylight saving change the morning is still 8:00 on the clock");
    }

    private static TimeZoneInfo? Eastern()
    {
        foreach (var id in new[] { "Eastern Standard Time", "America/New_York" })
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        return null;
    }

    private static async Task Observer()
    {
        var pause = new NotificationPause();
        pause.PauseFor(TimeSpan.FromHours(1));
        var f = new Fixture();
        var observer = new NotificationObserver(f.Backend, f.Backend, f.Backend, f.Tokens, f.Store, f.Presenter,
            new() { AwayReason = NotificationPause.Compose(pause, () => null) });
        await observer.ObserveAsync(new(RealtimeKind.Connected), default);
        f.Backend.Message = f.Backend.Message with { Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
        await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"]), default);
        Check(f.Presenter.Shown == 1 && f.Presenter.Last is { Silent: true } && observer.DeliverySummary.Contains("silent (paused until"));
        Check(f.Backend.Reads == 0 && f.Backend.Sends == 0);
        Console.WriteLine("PASS While paused a message still reaches Notification Center, silently, and nothing is read or sent");

        // A snooze that ends during a pause is reminded, silently, rather than dropped.
        f.Store.Record = null;
        var chat = f.Backend.Chat with { UnreadCount = 1, Preview = f.Backend.Message };
        Check(await observer.RemindAsync(chat, DateTimeOffset.UtcNow) && f.Presenter.Shown == 2 && f.Presenter.Last is { Silent: true, Attribution: "Snoozed reminder" });
        Console.WriteLine("PASS A snooze reminder due during a pause arrives silently");

        pause.Resume();
        var g = new Fixture();
        var plain = new NotificationObserver(g.Backend, g.Backend, g.Backend, g.Tokens, g.Store, g.Presenter,
            new() { AwayReason = NotificationPause.Compose(pause, () => null) });
        await plain.ObserveAsync(new(RealtimeKind.Connected), default);
        g.Backend.Message = g.Backend.Message with { Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
        await plain.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"]), default);
        Check(g.Presenter.Shown == 1 && g.Presenter.Last is { Silent: false } && plain.DeliverySummary.Contains("banner") && !plain.DeliverySummary.Contains("silent"));
        Console.WriteLine("PASS Neither paused nor away, a message shows its banner");

        var away = new Fixture();
        var locked = new NotificationObserver(away.Backend, away.Backend, away.Backend, away.Tokens, away.Store, away.Presenter,
            new() { AwayReason = NotificationPause.Compose(pause, () => "PC locked") });
        await locked.ObserveAsync(new(RealtimeKind.Connected), default);
        away.Backend.Message = away.Backend.Message with { Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
        await locked.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"]), default);
        Check(away.Presenter.Last is { Silent: true } && locked.DeliverySummary.Contains("silent (PC locked)"));
        Console.WriteLine("PASS Not paused, being away from the PC still sends notifications silently as before");
    }

    // NotificationSettings joins its pause to the app's one NotificationPreferences, restores it and saves it only
    // through NotificationPauseFile; these are those same calls against a scratch file, so dropping the join breaks a
    // check here.
    private static async Task PauseFile()
    {
        var folder = Path.Combine(Path.GetTempPath(), "MessageLink-HarnessPause-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder, "notifications-paused-until.txt");
        try
        {
            var fresh = new NotificationPreferences { AwayReason = () => "PC locked" };
            var none = new NotificationPause();
            Check(!NotificationPauseFile.Attach(fresh, none, path) && !none.IsPaused && !File.Exists(path) && fresh.AwayReason() == "PC locked");
            none.PauseFor(TimeSpan.FromHours(1));
            Check(fresh.AwayReason() is { } reason && reason.StartsWith("paused until ", StringComparison.Ordinal));
            none.Resume();
            Check(fresh.AwayReason() == "PC locked");
            Console.WriteLine("PASS Attaching the pause puts it ahead of being away, and being away still answers when it is not paused");

            var first = new NotificationPause();
            first.PauseFor(TimeSpan.FromHours(1));
            Check(NotificationPauseFile.Save(first, path) is null);
            var text = File.ReadAllText(path);
            Check(text.EndsWith("+00:00", StringComparison.Ordinal) &&
                DateTimeOffset.ParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) == first.Until);
            var preferences = new NotificationPreferences();
            var restored = new NotificationPause();
            Check(NotificationPauseFile.Attach(preferences, restored, path) && restored.Until == first.Until && File.Exists(path));
            var f = new Fixture();
            var observer = new NotificationObserver(f.Backend, f.Backend, f.Backend, f.Tokens, f.Store, f.Presenter, preferences);
            await observer.ObserveAsync(new(RealtimeKind.Connected), default);
            f.Backend.Message = f.Backend.Message with { Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"]), default);
            Check(f.Presenter.Shown == 1 && f.Presenter.Last is { Silent: true } && observer.DeliverySummary.Contains("silent (paused until"));
            Console.WriteLine("PASS A pause saved as UTC by one run is restored by the next, and the preferences it is attached to go silent");

            restored.Resume();
            Check(NotificationPauseFile.Save(restored, path) is null && !File.Exists(path));
            File.WriteAllText(path, DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O", CultureInfo.InvariantCulture));
            var late = new NotificationPreferences();
            var ended = new NotificationPause();
            Check(!NotificationPauseFile.Attach(late, ended, path) && !ended.IsPaused && !File.Exists(path) && late.AwayReason() is null);
            File.WriteAllText(path, "not a time");
            Check(!NotificationPauseFile.Attach(new NotificationPreferences(), new NotificationPause(), path) && !File.Exists(path));
            Console.WriteLine("PASS Saving no pause removes the file; a saved pause already over, or unreadable, counts as not paused and is removed");
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    // NotificationRepeatService's own quiet rule, reached through DeliverDueAsync: a repeat due during a pause waits,
    // and is delivered once the pause is over.
    private static async Task Repeats()
    {
        var pause = new NotificationPause();
        var f = new Fixture();
        var clock = new RepeatClock();
        var preferences = new NotificationPreferences { RepeatInterval = TimeSpan.FromMinutes(15), AwayReason = NotificationPause.Compose(pause, () => null) };
        var observer = new NotificationObserver(f.Backend, f.Backend, f.Backend, f.Tokens, f.Store, f.Presenter, preferences);
        using var repeats = new NotificationRepeatService(observer, f.Backend, f.Backend, f.Tokens, f.Store, f.Presenter, preferences, clock: clock);
        await observer.ObserveAsync(new(RealtimeKind.Connected), default);
        f.Backend.Message = f.Backend.Message with { Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
        await observer.ObserveAsync(new(RealtimeKind.MessageChanged, "c", ["m"]), default);
        Check(f.Presenter.Shown == 1);
        pause.PauseFor(TimeSpan.FromHours(1));
        Check(preferences.AwayReason() is not null);
        clock.Advance();
        Check(await repeats.DeliverDueAsync() == 0 && f.Presenter.Shown == 1);
        pause.Resume();
        clock.Advance();
        Check(await repeats.DeliverDueAsync() == 1 && f.Presenter.Shown == 2 && f.Presenter.Last is { IsRepeat: true });
        Check(f.Backend.Reads == 0 && f.Backend.Sends == 0);
        Console.WriteLine("PASS Unread repeats stay quiet while paused and resume with the pause");
    }

    private static void Preferences()
    {
        Check(GlobalHotkey.Parse("ctrl_alt_m") == HotkeyChoice.CtrlAltM && GlobalHotkey.Parse("win_alt_m") == HotkeyChoice.WinAltM);
        Check(GlobalHotkey.Parse("off") == HotkeyChoice.Off && GlobalHotkey.Parse(null) == HotkeyChoice.Off &&
            GlobalHotkey.Parse("") == HotkeyChoice.Off && GlobalHotkey.Parse("CTRL_ALT_M") == HotkeyChoice.Off && GlobalHotkey.Parse("ctrl_shift_m") == HotkeyChoice.Off);
        foreach (var choice in Enum.GetValues<HotkeyChoice>()) Check(GlobalHotkey.Parse(GlobalHotkey.Store(choice)) == choice);
        Check(GlobalHotkey.Label(HotkeyChoice.CtrlAltM) == "Ctrl+Alt+M" && GlobalHotkey.Label(HotkeyChoice.WinAltM) == "Win+Alt+M" && GlobalHotkey.Label(HotkeyChoice.Off) == "Off");
        // The ComboBox rows are in this order.
        Check((int)HotkeyChoice.Off == 0 && (int)HotkeyChoice.CtrlAltM == 1 && (int)HotkeyChoice.WinAltM == 2 && (int)HotkeyChoice.CtrlAltShiftM == 3);
        Check(GlobalHotkey.Parse("ctrl_alt_shift_m") == HotkeyChoice.CtrlAltShiftM && GlobalHotkey.Label(HotkeyChoice.CtrlAltShiftM) == "Ctrl+Alt+Shift+M");
        Console.WriteLine("PASS The saved shortcut reads back as the choice made, and anything else is off");
        // Never chosen is Ctrl+Alt+Shift+M (then Ctrl+Alt+M) on the installed app and nothing on an isolated copy; any
        // choice, Off included, stays.
        Check(GlobalHotkey.Defaults is [HotkeyChoice.CtrlAltShiftM, HotkeyChoice.CtrlAltM] && GlobalHotkey.Effective(null, isolated: false) == HotkeyChoice.CtrlAltShiftM && GlobalHotkey.Effective(null, isolated: true) == HotkeyChoice.Off);
        Check(GlobalHotkey.Effective("off", isolated: false) == HotkeyChoice.Off && GlobalHotkey.Effective("ctrl_alt_m", isolated: false) == HotkeyChoice.CtrlAltM &&
            GlobalHotkey.Effective("win_alt_m", isolated: true) == HotkeyChoice.WinAltM);
        Console.WriteLine("PASS A shortcut never chosen is Ctrl+Alt+Shift+M, then Ctrl+Alt+M, never on an isolated copy, and a choice of Off stays off");

        if (!AppPaths.IsIsolated) { Console.WriteLine("SKIP Shortcut preference checks need MESSAGELINK_DATA_ROOT; they write the preferences file"); return; }
        var path = AppPaths.Combine("app-preferences.json");
        var saved = File.Exists(path) ? File.ReadAllText(path) : null;
        var recording = Diagnostics.Recording;
        try
        {
            // A file written before the shortcut existed has no such key; loaded (here through a restore, which
            // rebuilds the preferences from the file), the shortcut is off.
            File.WriteAllText(path, """{"MinimizeToTray":false}""");
            Check(AppPreferences.RestoreMissing(new JsonObject { ["KeepRunningInTray"] = true }).Added == 1);
            Check(AppPreferences.ShowShortcut is null && GlobalHotkey.Parse(AppPreferences.ShowShortcut) == HotkeyChoice.Off);
            Console.WriteLine("PASS A preferences file from before the shortcut loads with the shortcut off");

            AppPreferences.ShowShortcut = GlobalHotkey.Store(HotkeyChoice.WinAltM);
            Check(JsonNode.Parse(File.ReadAllText(path))!["ShowShortcut"]!.GetValue<string>() == "win_alt_m");
            Check(AppPreferences.ReadForBackup()!["ShowShortcut"]!.GetValue<string>() == "win_alt_m");
            Console.WriteLine("PASS The shortcut is saved with the other preferences, and a backup carries it");

            AppPreferences.ShowShortcut = "off";
            Check(AppPreferences.RestoreMissing(new JsonObject { ["ShowShortcut"] = "ctrl_alt_m" }) == (0, 1) && AppPreferences.ShowShortcut == "off");
            AppPreferences.ShowShortcut = null;
            Check(AppPreferences.RestoreMissing(new JsonObject { ["ShowShortcut"] = "ctrl_alt_m" }).Added == 1 &&
                GlobalHotkey.Parse(AppPreferences.ShowShortcut) == HotkeyChoice.CtrlAltM);
            Console.WriteLine("PASS A restore brings the shortcut only to a PC that never chose, and never over an explicit off");
        }
        finally
        {
            AppPreferences.ShowShortcut = null;
            AppPreferences.KeepRunningInTray = true;
            Diagnostics.Recording = recording;
            if (saved is null) { try { File.Delete(path); } catch (IOException) { } }
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void Startup()
    {
        // Only the Store package's startup task: the app writes no per-user Run value, and a copy with its own data
        // folder has nothing Windows could start with it.
        Check(AppPaths.IsIsolated && !StartupRegistration.CanRegister);
        Check(StartupRegistration.Read() == StartupState.Off && StartupRegistration.Approval() == "unknown" && StartupRegistration.Set(true, out var error) == "unchanged" && error is null);
        var source = File.ReadAllText(Path.Combine(Root(), "src", "MessageLink.App", "Services", "StartupRegistration.cs"));
        Check(source.Contains("public static bool CanRegister => PackagedStartup.Applies;", StringComparison.Ordinal) && !source.Contains("Registry", StringComparison.Ordinal));
        Console.WriteLine("PASS Start with Windows is the Store package's startup task only, and a copy with its own data folder never registers");
    }

    private static string Root()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new InvalidOperationException("Repository root not found.");
    }

    // Message-only windows stand in for the main one: they never reach the desktop or the taskbar. Ctrl+Alt+Shift+F24
    // is a chord no keyboard in use here has, so the check cannot take one somebody relies on.
    private static void Hotkey()
    {
        const uint chord = GlobalHotkey.Control | GlobalHotkey.Alt | GlobalHotkey.Shift | GlobalHotkey.NoRepeat, f24 = 0x87;
        var first = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, MessageOnly, 0, 0, 0);
        var second = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, MessageOnly, 0, 0, 0);
        Check(first != 0 && second != 0);
        WindowMessages? messages = null;
        try
        {
            Check(GlobalHotkey.Register(first, HotkeyChoice.Off) == (false, 0));
            Console.WriteLine("PASS Off registers nothing");

            Check(GlobalHotkey.Register(first, chord, f24) == (true, 0));
            Check(GlobalHotkey.Register(second, chord, f24) == (false, GlobalHotkey.AlreadyRegistered));
            Console.WriteLine("PASS A chord another window holds is refused with ERROR_HOTKEY_ALREADY_REGISTERED");

            messages = WindowMessages.Install(first);
            Check(messages is not null);
            var pressed = 0;
            messages!.Add(GlobalHotkey.Message, (wParam, _) => { if (!GlobalHotkey.IsOurs(wParam)) return null; pressed++; return 0; });
            Check(SendMessage(first, GlobalHotkey.Message, GlobalHotkey.Id, 0) == 0 && pressed == 1);
            SendMessage(first, GlobalHotkey.Message, 2, 0);
            Check(pressed == 1);
            Console.WriteLine("PASS WM_HOTKEY with this shortcut's id reaches the handler, and another id does not");

            GlobalHotkey.Unregister(first);
            Check(GlobalHotkey.Register(second, chord, f24) == (true, 0));
            GlobalHotkey.Unregister(second);
            Check(GlobalHotkey.Register(first, chord, f24) == (true, 0));
            GlobalHotkey.Unregister(first);
            Console.WriteLine("PASS After Unregister the chord is free to register again");

            Check(GlobalHotkey.Action(false, true, null) == "show" && GlobalHotkey.Action(false, false, "dialog") == "show");
            Check(GlobalHotkey.Action(true, true, null) == "hide");
            Check(GlobalHotkey.Action(true, true, "dialog") == "minimize" && GlobalHotkey.Action(true, true, "photo") == "minimize" &&
                GlobalHotkey.Action(true, false, null) == "minimize");
            Console.WriteLine("PASS The shortcut shows a window not in front, and hides one that is to the tray unless a hide would strand something");
        }
        finally
        {
            GlobalHotkey.Unregister(first);
            GlobalHotkey.Unregister(second);
            messages?.Dispose();
            DestroyWindow(first);
            DestroyWindow(second);
        }
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Startup and pause assertion failed at StartupPauseChecks.cs:{line}"); }

    private sealed class Clock(DateTimeOffset now, TimeZoneInfo zone) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
        public override TimeZoneInfo LocalTimeZone => zone;
    }

    private sealed class RepeatClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance() => now += TimeSpan.FromMinutes(15);
    }

    // The notification fakes from NotificationChecks, as much of them as these checks use.
    private sealed class Fixture
    {
        public Store Store { get; } = new(); public Credentials Tokens { get; } = new(); public Backend Backend { get; } = new(); public Presenter Presenter { get; } = new();
    }
    private sealed class Store : INotificationStore
    {
        public NotificationRecord? Record;
        public Task<T> UpdateAsync<T>(string id, Func<NotificationRecord?, (NotificationRecord? Record, T Result)> mutation, CancellationToken cancellationToken = default)
        { lock (this) { var (record, result) = mutation(Record); Record = record; return Task.FromResult(result); } }
    }
    private sealed class Presenter : INotificationPresenter
    {
        public int Shown;
        public NotificationContent? Last;
        public Task ShowMessageAsync(NotificationContent content) { Shown++; Last = content; return Task.CompletedTask; }
        public Task ShowResultAsync(NotificationRecord record, string status) => Task.CompletedTask;
        public Task RemoveAsync(string id) => Task.CompletedTask;
    }
    private sealed class Credentials : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("credential");
    }
    private sealed class Backend : IMessageSender, IReadStateWriter, IChatReader
    {
        public int Sends, Reads;
        public ChatSummary Chat = new("c", "a", "Chat", "Network", "single", null, 1, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
        public ChatMessage Message = new("m", "c", "s", "Sender", DateTimeOffset.UtcNow, "1", "Text", "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) { Sends++; return Task.FromResult(new SendReceipt(chatId, "pending")); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Task.FromResult(Message);
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) { Reads++; return Task.CompletedTask; }
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static readonly nint MessageOnly = -3;
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string name, uint style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint handle);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint handle, uint message, nint wParam, nint lParam);
}
