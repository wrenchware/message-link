using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MessageLink.Core.Services;
using MessageLink.App.Services;
using MessageLink.App.Services.Helpers;
using MessageLink.Presentation.Services;

// For someone who has never seen the app: windows that fit their display, the one-time note about the tray, the setup
// pages after the first sign-in, the notice after a crash (and never after a restart, a sign-out, Quit or an upgrade),
// and the developer bits kept out of the way. What runs without WinUI is checked directly; the wiring into the windows
// is checked in the source, and on screen by the native probes (tools\Probe-Tray.ps1, Probe-Shell.ps1,
// Probe-SessionEnd.ps1, Run-Probes).
internal static class FirstUseChecks
{
    public static async Task RunAsync()
    {
        Fit();
        ConsoleUnchanged();
        await LayoutCompatibleAsync();
        CrashDecision();
        CrashMarkerFiles();
        CrashSessionPaths();
        FirstUseRules();
        SetupRules();
        WelcomeRules();
        SampleRules();
#if DEBUG
        DevelopmentStartRules();
#endif
        Preferences();
        HelperWords();
        TimeFormats();
        LogSources();
        Wiring();
    }

    // ---- Windows fit their display ----

    private static void Fit()
    {
        Check(WindowFit.Physical(1240, 2) == 2480 && WindowFit.Physical(840, 1.5) == 1260 && WindowFit.Physical(580, 1.25) == 725);
        Check(WindowFit.Physical(100, 0) == 100 && WindowFit.Physical(100, double.NaN) == 100 && WindowFit.Physical(100, -1) == 100);

        // A 4K display at 200%: the first run is 1240 x 840 of layout, centred, and wide enough for the list beside a
        // conversation (1240 x 840 physical pixels would be 620 x 420 of layout, the narrow layout).
        var uhd = new PixelRect(0, 0, 3840, 2088);
        var first = WindowFit.Default(uhd, 2, 1240, 840);
        Check(first == new PixelRect(680, 204, 2480, 1680) && first.Width / 2.0 >= 800);

        // A 1366 x 768 laptop at 100%: no taller than the work area, so never under the taskbar.
        var laptop = new PixelRect(0, 0, 1366, 728);
        var small = WindowFit.Default(laptop, 1, 1240, 840);
        Check(small == new PixelRect(63, 0, 1240, 728) && small.Y + small.Height <= laptop.Y + laptop.Height);

        // 1920 x 1080 at 150%: as tall as the work area allows, still wide.
        var hd = WindowFit.Default(new PixelRect(0, 0, 1920, 1032), 1.5, 1240, 840);
        Check(hd == new PixelRect(30, 0, 1860, 1032) && hd.Width / 1.5 >= 800);

        // A second display left of the primary, with its own origin.
        var left = new PixelRect(-1920, 0, 1920, 1040);
        Check(WindowFit.Default(left, 1, 1240, 840) == new PixelRect(-1580, 100, 1240, 840));
        Console.WriteLine("PASS The main window's first-run size is 1240 x 840 of layout at the display's scale, centred and inside the work area");

        // Sign-in windows: their size at the owner's display's scale, no taller than the work area, centred over the
        // owner.
        var owner = new PixelRect(100, 50, 1600, 950);
        var work = new PixelRect(0, 0, 1920, 1032);
        var signIn = WindowFit.Over(owner, work, 1.5, 580, 760);
        Check(signIn.Width == 870 && signIn.Height == 1032 && signIn.X == 100 + (1600 - 870) / 2 && signIn.Y == 0);
        Check(WindowFit.Over(owner, work, 1, 580, 760) == new PixelRect(610, 145, 580, 760));
        // An owner hanging off the right edge: the window is pulled back on screen.
        var edge = WindowFit.Over(new PixelRect(1700, 600, 800, 600), work, 1, 620, 780);
        Check(edge.X + edge.Width <= work.Width && edge.Y + edge.Height <= work.Height && edge.X >= 0 && edge.Y >= 0);
        // A minimized owner (Windows reports it at -32000): centred in the work area instead.
        Check(WindowFit.Over(new PixelRect(-32000, -32000, 160, 28), work, 1, 580, 760) == WindowFit.Center(work, 580, 760));
        Console.WriteLine("PASS Sign-in windows are scaled for the owner's display, kept inside its work area and centred over the owner");
    }

    // The console's placement goes through the shared arithmetic and keeps its own numbers.
    private static void ConsoleUnchanged()
    {
        var works = new[] { new PixelRect(0, 0, 1920, 1040), new PixelRect(-1280, 200, 1280, 984), new PixelRect(0, 0, 300, 180) };
        foreach (var work in works)
            foreach (var (width, height) in new[] { (760, 440), (1140, 660), (5000, 5000), (100, 50) })
                foreach (var (x, y) in new[] { (10, 20), (-5000, -5000), (5000, 5000) })
                {
                    int minimum = 540, minimumHeight = 300;
                    var oldWidth = Math.Clamp(width, Math.Min(minimum, work.Width), work.Width);
                    var oldHeight = Math.Clamp(height, Math.Min(minimumHeight, work.Height), work.Height);
                    var (newWidth, newHeight) = WindowFit.Clamp(width, height, minimum, minimumHeight, work);
                    Check(newWidth == oldWidth && newHeight == oldHeight);
                    var placed = WindowFit.Inside(work, x, y, newWidth, newHeight);
                    Check(placed.X == Math.Clamp(x, work.X, work.X + work.Width - oldWidth) && placed.Y == Math.Clamp(y, work.Y, work.Y + work.Height - oldHeight));
                    var centred = WindowFit.Center(work, newWidth, newHeight);
                    Check(centred.X == work.X + (work.Width - oldWidth) / 2 && centred.Y == work.Y + (work.Height - oldHeight) / 2);
                }
        Console.WriteLine("PASS The chat console's placement gives the same sizes and places through the shared arithmetic");
    }

    // A saved size keeps meaning physical pixels; only a size never saved opens at the scaled first-run size.
    private static async Task LayoutCompatibleAsync()
    {
        var file = Path.Combine(HarnessIsolation.DataRoot, "shell-layout-v1.json");
        var before = File.Exists(file) ? File.ReadAllText(file) : null;
        try
        {
            File.WriteAllText(file, """{"Version":1,"ThreadWidth":360,"WindowWidth":1240,"WindowHeight":840,"Maximized":false}""");
            var old = ShellLayoutStore.Load();
            Check(old.WindowWidth == 1240 && old.WindowHeight == 840);
            File.WriteAllText(file, """{"Version":1,"ThreadWidth":360,"WindowWidth":1700,"WindowHeight":1100}""");
            Check(ShellLayoutStore.Load() is { WindowWidth: 1700, WindowHeight: 1100 });
            File.WriteAllText(file, """{"Version":1,"ThreadWidth":360}""");
            Check(ShellLayoutStore.Load() is { WindowWidth: null, WindowHeight: null });
            // A conversation window saving first on a new install does not invent a main window size.
            File.Delete(file);
            Check(ShellLayoutStore.Load() is { WindowWidth: null });
            await ShellLayoutStore.SaveConversationWindowsAsync([]);
            Check(ShellLayoutStore.Load() is { WindowWidth: null, WindowHeight: null, ConversationWindows.Count: 0 });
            Check(JsonNode.Parse(File.ReadAllText(file))!["WindowWidth"] is null);
            // The main window's own save is what writes a size, in physical pixels.
            await ShellLayoutStore.SaveAsync(new ShellLayout(WindowWidth: 2480, WindowHeight: 1680));
            Check(ShellLayoutStore.Load() is { WindowWidth: 2480, WindowHeight: 1680, ConversationWindows.Count: 0 });
            Console.WriteLine("PASS A saved window size still means physical pixels, and only a size never saved gets the first-run size");
        }
        finally
        {
            if (before is null) File.Delete(file); else File.WriteAllText(file, before);
            ShellLayoutStore.Load();
        }
    }

    // ---- The notice after a crash ----

    private static void CrashDecision()
    {
        Check(RunMarker.CrashNotice("unclean", "0.1.362.0", "0.1.362.0") == "show");
        Check(RunMarker.CrashNotice("unclean", "0.1.361.0", "0.1.362.0") == "upgraded");
        Check(RunMarker.CrashNotice("unclean", null, "0.1.362.0") == "upgraded");
        foreach (var exit in new[] { "clean", "session_unfinished", "unknown" })
            Check(RunMarker.CrashNotice(exit, "0.1.362.0", "0.1.362.0") == "none");
        Check(RunMarker.CurrentVersion.Length > 0 && RunMarker.CurrentVersion != "unknown");
        Console.WriteLine("PASS The crash notice is for an unclean exit of the same build only; a clean end, a session end and an upgrade have none");
    }

    private static void CrashMarkerFiles()
    {
        var folder = Path.Combine(HarnessIsolation.DataRoot, "crash-notice-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder, "run.marker");
        string Next(string version) => RunMarker.CrashNotice(RunMarker.Begin(path, version), RunMarker.PreviousVersion, version);
        try
        {
            // A first run, then Quit or a close: the shutdown removes both files, and the next launch says nothing.
            Check(Next("v1") == "none" && File.ReadAllText(path) == "running\n" && File.ReadAllText(RunMarker.VersionPath(path)) == "v1\n");
            RunMarker.End(path);
            Check(!File.Exists(path) && !File.Exists(RunMarker.VersionPath(path)));
            Check(Next("v1") == "none");
            // A crash: the next launch of the same build says so, once.
            Check(Next("v1") == "show" && RunMarker.PreviousVersion == "v1");
            RunMarker.End(path);
            Check(Next("v1") == "none");
            // The forced stop before an install (Release.ps1, or the repository guide's stop before Setup), then the
            // new build.
            Check(Next("v2") == "upgraded" && RunMarker.PreviousVersion == "v1");
            // A marker with no version in it (an older build's): an upgrade too.
            RunMarker.End(path);
            File.WriteAllText(path, "running\n");
            Check(Next("v2") == "upgraded" && RunMarker.PreviousVersion is null);
            // The marker's own text is fixed, as tools\Probe-SessionEnd.ps1 reads it.
            RunMarker.MarkSessionEnding(path);
            Check(File.ReadAllText(path) == "session\n");
            RunMarker.MarkRunning(path);
            Check(File.ReadAllText(path) == "running\n");
            RunMarker.End(path);
            Console.WriteLine("PASS The run marker records its build beside it, its own text unchanged, and both go at a clean end");
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (Exception) { }
        }
    }

    // Windows ending the session, as the main window routes it (SessionEnd.Route) with the app's own answers standing
    // in: agreeing marks the session ending, a refusal marks the run running again, and the end closes and removes the
    // marker.
    private static void CrashSessionPaths()
    {
        var folder = Path.Combine(HarnessIsolation.DataRoot, "crash-session-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(folder, "run.marker");
        var window = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, MessageOnly, 0, 0, 0);
        Check(window != 0);
        WindowMessages? messages = null;
        try
        {
            messages = WindowMessages.Install(window);
            Check(messages is not null);
            SessionEnd.Route(messages!, _ => RunMarker.MarkSessionEnding(path), () => RunMarker.MarkRunning(path), _ => RunMarker.End(path));
            string Next() => RunMarker.CrashNotice(RunMarker.Begin(path, "v1"), RunMarker.PreviousVersion, "v1");

            // A restart, a shutdown or a sign-out whose close finished in time.
            Check(Next() == "none");
            Check(SendMessage(window, SessionEnd.WM_QUERYENDSESSION, 0, unchecked((nint)0x80000000L)) == 1);
            Check(File.ReadAllText(path) == "session\n");
            Check(SendMessage(window, SessionEnd.WM_ENDSESSION, 1, unchecked((nint)0x80000000L)) == 0);
            Check(!File.Exists(path) && Next() == "none");
            Console.WriteLine("PASS A restart or sign-out whose close finished leaves no marker, and the next launch shows no crash notice");
        }
        finally
        {
            messages?.Dispose();
            DestroyWindow(window);
        }

        // Routing ends a session once per window, so each further path gets a window of its own.
        void Path2(Action<nint> act)
        {
            var other = CreateWindowEx(0, "STATIC", "", 0, 0, 0, 0, 0, MessageOnly, 0, 0, 0);
            var routed = WindowMessages.Install(other);
            try
            {
                SessionEnd.Route(routed!, _ => RunMarker.MarkSessionEnding(path), () => RunMarker.MarkRunning(path), _ => RunMarker.End(path));
                act(other);
            }
            finally { routed?.Dispose(); DestroyWindow(other); }
        }
        try
        {
            // The installer's Restart Manager close (close_app), ended by Windows before the close finished: the marker
            // says session, which the next launch reads as session_unfinished and does not call a crash.
            Path2(handle =>
            {
                Check(SendMessage(handle, SessionEnd.WM_QUERYENDSESSION, 0, 0x1) == 1);
                Check(File.ReadAllText(path) == "session\n");
            });
            Check(RunMarker.Begin(path, "v1") == "session_unfinished" && RunMarker.CrashNotice("session_unfinished", RunMarker.PreviousVersion, "v1") == "none");
            Console.WriteLine("PASS The installer's Restart Manager close cut short by Windows reads as session_unfinished, never as a crash");

            // Another application refused the session end, so the run went on and later crashed: that is still a crash.
            Path2(handle =>
            {
                Check(SendMessage(handle, SessionEnd.WM_QUERYENDSESSION, 0, 0) == 1);
                Check(SendMessage(handle, SessionEnd.WM_ENDSESSION, 0, 0) == 0);
                Check(File.ReadAllText(path) == "running\n");
            });
            Check(RunMarker.CrashNotice(RunMarker.Begin(path, "v1"), RunMarker.PreviousVersion, "v1") == "show");
            RunMarker.End(path);
            Console.WriteLine("PASS A session end another application refused leaves the run marked running, so a later crash is still reported");
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (Exception) { }
        }

        // Quit from the tray and closing the window both end in the ordinary shutdown, whose last step removes the
        // marker.
        var lifecycle = Source("src/MessageLink.App/App.Lifecycle.cs");
        var shutdown = lifecycle[lifecycle.IndexOf("private async Task RunShutdownAsync", StringComparison.Ordinal)..];
        Check(shutdown.IndexOf("finally", StringComparison.Ordinal) is var at and > 0 && shutdown.IndexOf("Program.EndRun();", StringComparison.Ordinal) > at);
        var tray = Source("src/MessageLink.App/MainWindow.Tray.cs");
        // Quit and the tray's "Quit Message Link and server" are one quit.
        Check(tray.Contains("private void QuitFromTray() => QuitFromTray(stopServer: false);", StringComparison.Ordinal)
            && Regex.IsMatch(tray, @"private async void QuitFromTray\(bool stopServer\)[\s\S]*?CloseWithConversationWindowsAsync\(\)"));
        Check(Source("src/MessageLink.App/App.xaml.cs").Contains("window.Closed += (_, _) => Shutdown(\"close\");", StringComparison.Ordinal));
        Console.WriteLine("PASS Quit from the tray goes through the window's close to the shutdown that removes the run marker");
    }

    // ---- One-time notes ----

    private static void FirstUseRules()
    {
        // A new install: both notes still to come.
        Check(FirstUse.AtLaunch(null, null, false) == (false, false));
        // An existing install with an account saved: neither is ever shown.
        Check(FirstUse.AtLaunch(null, null, true) == (true, true));
        // A later launch of a new install that has since signed in: the tray note was decided at its first read and is
        // still to come; the offer belongs to the first sign-in's run, so a restore settles it unasked.
        Check(FirstUse.AtLaunch(false, false, true) == (false, true));
        Check(FirstUse.AtLaunch(false, false, false) == (false, false));
        Check(FirstUse.AtLaunch(true, true, false) == (true, true));
        Check(FirstUse.NeedsAccountCheck(null, null, null) && FirstUse.NeedsAccountCheck(true, false, true) && FirstUse.NeedsAccountCheck(false, null, true));
        // Setup pages still undecided (an older install) or still to come: the launch looks.
        Check(FirstUse.NeedsAccountCheck(true, true, null) && FirstUse.NeedsAccountCheck(true, true, false));
        Check(!FirstUse.NeedsAccountCheck(true, true, true) && !FirstUse.NeedsAccountCheck(false, true, true));
        Console.WriteLine("PASS An install with an account saved never sees the tray note or the offer; a new one sees each once");

        Check(FirstUse.TrayHint(true, false, true) == "show");
        Check(FirstUse.TrayHint(false, false, true) == "skipped_off" && FirstUse.TrayHint(true, true, true) == "skipped_paused");
        Check(FirstUse.TrayHint(true, false, false) == "skipped_unavailable");
        // AppNotificationBuilder writes one argument as key=value; Parse in WindowsNotifications compares against this.
        Check(FirstUse.TrayHintArgument == "action=trayhint" && MessageLink.App.Services.NotificationActivationArguments.Parse(FirstUse.TrayHintArgument) is (null, null));
        Console.WriteLine("PASS The tray note is skipped when notifications are off, paused or unavailable, and its click is its own action");

        Check(FirstUse.OfferBlocker(true, false, false) is null);
        Check(FirstUse.OfferBlocker(false, false, false) == "hidden" && FirstUse.OfferBlocker(true, true, false) == "dialog" && FirstUse.OfferBlocker(true, false, true) == "signing_in");
        Check(FirstUse.OfferBlocker(false, true, true) == "hidden");
        Check(FirstUse.OfferQuietTicks >= 2 && FirstUse.OfferTick >= TimeSpan.FromMilliseconds(500));
        Console.WriteLine("PASS The setup pages wait for a visible window with no dialog and no sign-in still running");
    }

    // ---- The setup pages after the first sign-in (MainWindow.Setup) ----

    private static void SetupRules()
    {
        // A new install's launches: due until shown. One that finds an account saved settles them unasked, as it does
        // the startup offer.
        Check(!FirstUse.SetupAtLaunch(null, null, false) && !FirstUse.SetupAtLaunch(false, false, false));
        Check(FirstUse.SetupAtLaunch(null, null, true) && FirstUse.SetupAtLaunch(false, false, true) && FirstUse.SetupAtLaunch(true, false, false));
        // An older install, with the startup offer made and the pages undecided, may have all its accounts on a server
        // with no session saved here: never.
        Check(FirstUse.SetupAtLaunch(null, true, false) && FirstUse.SetupAtLaunch(false, true, false));
        // Never in a probe, the development preview or the sample.
        Check(FirstUse.SetupOffered(true, false, false) && !FirstUse.SetupOffered(false, false, false));
        Check(!FirstUse.SetupOffered(true, true, false) && !FirstUse.SetupOffered(true, false, true));
        Console.WriteLine("PASS The setup pages are due on a new install until shown, never on one with an account saved or from before them, and never in a probe or the sample");

        // They wait while the window is hidden, a dialog is open or a sign-in runs, and never go over the welcome; over
        // Settings they may, where the sign-in is usually made.
        Check(FirstUse.SetupBlocker(true, false, false, false) is null && FirstUse.SetupBlocker(true, false, false, true) == "welcome");
        Check(FirstUse.SetupBlocker(false, false, false, true) == "hidden" && FirstUse.SetupBlocker(true, true, false, false) == "dialog" &&
            FirstUse.SetupBlocker(true, false, true, true) == "signing_in");
        // The tour comes after them: welcome, then the pages, then Settings.
        Check(FirstUse.TourBlocker(true, false, false) == "welcome" && FirstUse.TourBlocker(true, true, true) == "welcome");
        Check(FirstUse.TourBlocker(false, true, true) == "setup" && FirstUse.TourBlocker(false, false, true) == "setup");
        Check(FirstUse.TourBlocker(false, true, false) == "settings" && FirstUse.TourBlocker(false, false, false) is null);
        // The tour holds for them once armed, even while the only connection drops for a moment; before that while an
        // account is connected, or on a client of a server elsewhere (no welcome) while its accounts are still to
        // arrive. Never once they are shown or not offered.
        Check(FirstUse.TourHeldForSetup(true, true, true, false, false) && FirstUse.TourHeldForSetup(true, true, false, true, false) &&
            FirstUse.TourHeldForSetup(true, true, false, false, true));
        Check(!FirstUse.TourHeldForSetup(true, true, false, false, false) && !FirstUse.TourHeldForSetup(true, false, true, true, true) &&
            !FirstUse.TourHeldForSetup(false, true, true, true, true));
        Console.WriteLine("PASS The setup pages go up after the welcome, over Settings if need be, and the tour waits for them");

        // The startup step opens on Start with Windows where it can be written, and is left out where it cannot.
        Check(SetupChoices.RecommendedStart(false) == true && SetupChoices.RecommendedStart(true) == true && SetupChoices.RecommendedStart(null) is null);
        // A theme takes as Message Link starts: a choice other than the one this run started with restarts it as the
        // pages close.
        Check(!SetupChoices.RestartsForTheme("system", "system") && SetupChoices.RestartsForTheme("dark", "system") && SetupChoices.RestartsForTheme("system", "light"));
        Check(SetupChoices.Themes.SequenceEqual(["light", "dark", "system"]) && SetupChoices.ThemeSystem == "system");
        Console.WriteLine("PASS The setup pages open the startup step on Start with Windows, and restart only for a theme this run did not start with");

        var fresh = new SetupChoices("system", true, true, NotificationDetail.SenderAndMessage, false, NotificationOptions.DefaultSound, false);
        var changed = new SetupChoices("dark", false, false, NotificationDetail.None, true, NotificationSound.Ding, true);
        Check(SetupChoices.Differences(fresh, fresh) == 0 && SetupChoices.Differences(fresh, fresh with { StartWithWindows = true }) == 1 && SetupChoices.Differences(fresh, changed) == 7);
        Check(SetupChoices.Differences(fresh, fresh with { StartWithWindows = null, Sound = null }) == 2);
        Check(SetupChoices.DoneLine("done", 1, true) == "setup wizard done via=done changed=1 restart=yes" &&
            SetupChoices.DoneLine("skipped", 0, false) == "setup wizard done via=skipped changed=0 restart=no" && SetupChoices.ShownLine == "setup wizard shown");
        Console.WriteLine("PASS The setup pages log how they ended, how many settings changed and whether they restart, in counts only");

        // One sound for every service: the three kept by name whether connected or not, and each Google Voice account
        // connected now.
        var voice = NotificationOptions.VoiceKey("voice-account");
        var keys = SetupChoices.SoundKeys([voice, "Messenger", "not a key"]);
        Check(keys.SequenceEqual(["Google Messages", "Messenger", "Instagram", voice]));
        var options = NotificationOptions.Default;
        Check(SetupChoices.SharedSound(options, keys) == NotificationSound.Pulse);
        var dinged = SetupChoices.WithSound(options, keys, NotificationSound.Ding);
        Check(keys.All(key => dinged.SoundFor(key) == NotificationSound.Ding) && SetupChoices.SharedSound(dinged, keys) == NotificationSound.Ding);
        // Back to the default leaves nothing saved, as Settings does.
        Check(SetupChoices.WithSound(dinged, keys, NotificationOptions.DefaultSound).Sounds.Count == 0);
        Check(SetupChoices.SharedSound(dinged.WithSound("Messenger", NotificationSound.Chimes), keys) is null);
        Check(SetupChoices.SharedSound(options.WithCustomSound("Instagram", "mine.wav").WithCustomSound("Messenger", "mine.wav")
            .WithCustomSound("Google Messages", "mine.wav").WithCustomSound(voice, "mine.wav"), keys) is null);
        Console.WriteLine("PASS The setup pages' one sound reaches every service and connected Google Voice account, and shows none while they differ");
    }

    // ---- The welcome, and no silent control while nothing is set up ----

    private static void WelcomeRules()
    {
        // Done once an account connected or a server was joined, and an install with an account saved is past it.
        Check(!FirstUse.WelcomeDoneAtLaunch(null, false) && !FirstUse.WelcomeDoneAtLaunch(false, false));
        Check(FirstUse.WelcomeDoneAtLaunch(null, true) && FirstUse.WelcomeDoneAtLaunch(false, true) && FirstUse.WelcomeDoneAtLaunch(true, false));
        // Shown only while nothing is set up, never to a client of a server elsewhere or in the sample. A new copy runs
        // its own server before the window opens, and still gets it.
        Check(FirstUse.WelcomeShows(welcomeDone: false, anySavedAccount: false, serverClient: false, ownServer: false, sample: false));
        Check(FirstUse.WelcomeShows(welcomeDone: false, anySavedAccount: false, serverClient: true, ownServer: true, sample: false));
        Check(!FirstUse.WelcomeShows(true, false, true, true, false) && !FirstUse.WelcomeShows(false, true, true, true, false));
        Check(!FirstUse.WelcomeShows(true, false, false, false, false) && !FirstUse.WelcomeShows(false, true, false, false, false) &&
            !FirstUse.WelcomeShows(false, false, true, false, false) && !FirstUse.WelcomeShows(false, false, false, false, true));
        Console.WriteLine("PASS The welcome is the first screen only while nothing is set up, and ends for good with the first account or server");

        // A refusal is said in front of the person: Settings or the welcome when either hides the list's bar, else the
        // bar.
        Check(FirstUse.NoticeGoes(settingsShown: true, welcomeShown: false) == NoticePlace.Settings && FirstUse.NoticeGoes(true, true) == NoticePlace.Settings);
        Check(FirstUse.NoticeGoes(false, true) == NoticePlace.Welcome && FirstUse.NoticeGoes(false, false) == NoticePlace.Inbox);
        // The tray's Open shows the welcome; Settings opens Settings; New chat, Search and a conversation say an
        // account comes first.
        Check(FirstUse.WhileWelcome(false, null) is null && FirstUse.WhileWelcome(false, "new_chat") is null);
        Check(FirstUse.WhileWelcome(true, null) == WelcomeRequest.ShowWelcome && FirstUse.WhileWelcome(true, "settings") is null);
        Check(new[] { "new_chat", "search", "open_chat", "unread" }.All(action => FirstUse.WhileWelcome(true, action) == WelcomeRequest.SayAccountFirst));
        var words = new[] { "new_chat", "search", "inbox", "tour" }.Select(FirstUse.NeedsAccount).ToArray();
        Check(words.Distinct().Count() == words.Length && words.All(word => word.StartsWith("Connect an account", StringComparison.Ordinal) || word.StartsWith("The tour", StringComparison.Ordinal)));
        Check(FirstUse.NeedsAccount("new_chat") == "Connect an account to start a chat." && FirstUse.NeedsAccount("anything") == FirstUse.NeedsAccount("new_chat"));
        Check(FirstUse.TourBlocker(true, false, false) == "welcome" && FirstUse.TourBlocker(false, true, false) == "settings" && FirstUse.TourBlocker(false, false, false) is null);
        Console.WriteLine("PASS With nothing set up, Open shows the welcome, Settings opens, and New chat, Search and the inbox keys say what comes first where the person is looking");

        // The website is written once.
        Check(Uri.TryCreate(FirstUse.Website, UriKind.Absolute, out var site) && site.Scheme == "https");
        var root = RepositoryRoot();
        var naming = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.*", SearchOption.AllDirectories)
            .Where(file => file.EndsWith(".cs", StringComparison.Ordinal) || file.EndsWith(".xaml", StringComparison.Ordinal))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(file => File.ReadAllText(file).Contains(FirstUse.Website, StringComparison.OrdinalIgnoreCase))
            .Select(file => Path.GetFileName(file)).ToArray();
        // The join link's page is part of the wire a phone reads, so the protocol names it, on the same site.
        Check(naming.Order(StringComparer.Ordinal).SequenceEqual(["FirstUse.cs", "JoinLink.cs"]) && MessageLink.Protocol.JoinLink.Page.StartsWith(FirstUse.Website.TrimEnd('/') + "/", StringComparison.Ordinal));

        // The wiring, in the source: the welcome is decided before the first frame, the launch leaves it up and runs a
        // waiting launch command, every shell request and launch command asks it first, the notice bar's words follow
        // the person, and the tour waits.
        var window = Source("src/MessageLink.App/MainWindow.xaml.cs");
        Check(Regex.IsMatch(window, @"InitializeFirstRun\(\);\s*InitializeWelcome\(\);") &&
            window.IndexOf("InitializeWelcome();", StringComparison.Ordinal) < window.IndexOf("InitializeStartupReveal();", StringComparison.Ordinal));
        Check(Regex.IsMatch(window, @"if \(!welcomeDue\) ShowSettings\(true\);\s*RunPendingLaunch\(\);") && window.Contains("var welcome = !show && welcomeDue;", StringComparison.Ordinal));
        Check(Source("src/MessageLink.App/MainWindow.Shell.cs").Contains("if (AnswerWhileWelcome(request.Command, request.Origin))", StringComparison.Ordinal));
        var shortcuts = Source("src/MessageLink.App/MainWindow.Shortcuts.cs");
        var launch = shortcuts[shortcuts.IndexOf("private async Task RunLaunchCommandAsync", StringComparison.Ordinal)..];
        Check(launch.IndexOf("AnswerWhileWelcome(command, from)", StringComparison.Ordinal) is > 0 and var asked && asked < launch.IndexOf("switch (command.Action)", StringComparison.Ordinal));
        Check(shortcuts.Contains("if (inbox is not null && WelcomeShown)", StringComparison.Ordinal) && shortcuts.Contains("ToggleUnread, \"inbox\");", StringComparison.Ordinal));
        var notices = Source("src/MessageLink.App/MainWindow.Notices.cs");
        Check(notices.Contains("FirstUse.NoticeGoes(SettingsShown, WelcomeShown)", StringComparison.Ordinal) && notices.Contains("case NoticePlace.Welcome: ShowWelcomeNotice(message); return;", StringComparison.Ordinal));
        Check(Source("src/MessageLink.App/MainWindow.NewChat.cs").Contains("ShowActionNotice(NoAccountForNewChat, needsAccount: true); return; }", StringComparison.Ordinal));
        var help = Source("src/MessageLink.App/MainWindow.Help.cs");
        Check(help.Contains("FirstUse.TourBlocker(WelcomeShown, SettingsShown, setup) is null", StringComparison.Ordinal) && help.Contains("tour refused via={via} reason=welcome", StringComparison.Ordinal));
        var xaml = Source("src/MessageLink.App/MainWindow.xaml");
        foreach (var choice in new[] { "Sign in on this PC", "Connect to a Message Link Server", "Try sample conversations" })
            Check(xaml.Contains($"Text=\"{choice}\"", StringComparison.Ordinal));
        // The title bar's conversation controls wait for something to be set up, and Ctrl+E, which a hidden box does
        // not hear, still answers.
        var hides = Source("src/MessageLink.App/MainWindow.Welcome.cs");
        Check(Regex.IsMatch(hides, @"if \(!welcomeDue\) return;\s*SetTitleBarControls\(false\);") && hides.Contains("SetTitleBarControls(true);", StringComparison.Ordinal));
        Check(shortcuts.Contains("Add(VirtualKey.E, VirtualKeyModifiers.Control, FocusHeaderSearch);", StringComparison.Ordinal));
        Check(xaml.Contains("x:Name=\"WelcomeNotice\"", StringComparison.Ordinal) && xaml.Contains("Click=\"WelcomeServer_Click\"", StringComparison.Ordinal) &&
            xaml.Contains("Sample conversations. Nothing here is real", StringComparison.Ordinal) && xaml.Contains("Content=\"Leave sample\"", StringComparison.Ordinal));
        var welcome = Source("src/MessageLink.App/MainWindow.Welcome.cs");
        foreach (var line in new[] { "welcome shown reason={reason}", "welcome done reason={reason}", "welcome choice=accounts", "welcome choice=server", "welcome choice=sample" })
            Check(welcome.Contains(line, StringComparison.Ordinal));
        Console.WriteLine("PASS The welcome is wired before the first frame, answers every shell request and launch command, carries the notice bar's words and holds the tour back");
    }

#if DEBUG
    // A development build started with no data folder of its own (Windows starting it again from its taskbar button,
    // Explorer, a shortcut) is refused; one given a folder runs on it, and a probe picks a scratch one. Release builds
    // compile no DevelopmentStart.
    private static void DevelopmentStartRules()
    {
        const string exe = @"C:\dev\MessageLink.exe";
        Check(DevelopmentStart.Choose([exe], null) == DevelopmentStart.Folder.Refused);
        Check(DevelopmentStart.Choose([exe], "") == DevelopmentStart.Folder.Refused);
        Check(DevelopmentStart.Choose([exe, "--sign-in=messenger"], null) == DevelopmentStart.Folder.Refused);
        Check(DevelopmentStart.Choose([exe, LaunchCommand.QuitServerArgument], "") == DevelopmentStart.Folder.Refused);
        Check(DevelopmentStart.Choose([exe], @"C:\scratch\dev") == DevelopmentStart.Folder.Given);
        Check(DevelopmentStart.Choose([exe, "--shell-preview"], @"C:\scratch\dev") == DevelopmentStart.Folder.Given);
        // The welcome's sample names its own folder next (SampleMode).
        Check(DevelopmentStart.Choose([exe, SampleMode.Argument], null) == DevelopmentStart.Folder.Sample);
        Console.WriteLine("PASS A development build with no data folder of its own, or an empty one, is refused; one given a folder, or the sample, runs on it");
        Check(DevelopmentStart.Choose([exe, "--history-layout-probe"], null) == DevelopmentStart.Folder.ProbeScratch);
        Check(DevelopmentStart.Choose([exe, "--merged-layout-probe"], "") == DevelopmentStart.Folder.ProbeScratch);
        Check(DevelopmentStart.Choose([exe, "--history-layout-probe"], @"C:\scratch\probe") == DevelopmentStart.Folder.Given);
        // The program's own path is never read as an argument.
        Check(DevelopmentStart.Choose(["--history-layout-probe"], null) == DevelopmentStart.Folder.Refused);
        Console.WriteLine("PASS A probe started without a data folder picks a scratch one, and a folder it is given still wins");
    }
#endif

    private static void SampleRules()
    {
        Check(SampleMode.Requested(["MessageLink.exe", "--sample"]) && !SampleMode.Requested(["MessageLink.exe"]) && !SampleMode.Requested(["--sample"]));
        Check(!SampleMode.Active);
        var temp = Path.Combine(HarnessIsolation.DataRoot, "sample-temp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var root = SampleMode.NewRoot(temp);
            Check(SampleMode.IsSampleFolder(root, temp) && Path.GetDirectoryName(root) == Path.GetFullPath(temp) && !AppPaths.IsRealData(root));
            Check(!SampleMode.IsSampleFolder(Path.Combine(temp, SampleMode.FolderPrefix + "not-an-id"), temp) &&
                !SampleMode.IsSampleFolder(Path.Combine(temp, "nested", Path.GetFileName(root)), temp) && !SampleMode.IsSampleFolder(Path.Combine(temp, "other"), temp));
            Console.WriteLine("PASS A sample's folder is a new one in the temporary folder, by name alone, and never the real data");

            // Leaving the sample hands the next run the environment the sample started with: a development copy its
            // folder, the installed app none, and the PC's protocol switch as it was. Any other run passes on its own
            // environment untouched.
            var next = new Dictionary<string, string?> { ["MESSAGELINK_DATA_ROOT"] = root, ["MESSAGELINK_PROTOCOL"] = null, ["OTHER"] = "kept" };
            SampleMode.PrepareNext(next, sample: true, new Dictionary<string, string?> { ["MESSAGELINK_DATA_ROOT"] = null, ["MESSAGELINK_PROTOCOL"] = "loopback" });
            Check(!next.ContainsKey("MESSAGELINK_DATA_ROOT") && next["MESSAGELINK_PROTOCOL"] == "loopback" && next["OTHER"] == "kept");
            next = new() { ["MESSAGELINK_DATA_ROOT"] = root };
            SampleMode.PrepareNext(next, sample: true, new Dictionary<string, string?> { ["MESSAGELINK_DATA_ROOT"] = @"D:\dev-copy", ["MESSAGELINK_PROTOCOL"] = null });
            Check(next["MESSAGELINK_DATA_ROOT"] == @"D:\dev-copy" && !next.ContainsKey("MESSAGELINK_PROTOCOL"));
            next = new() { ["MESSAGELINK_DATA_ROOT"] = root };
            SampleMode.PrepareNext(next, sample: true, new Dictionary<string, string?>());
            Check(!next.ContainsKey("MESSAGELINK_DATA_ROOT"));
            next = new() { ["MESSAGELINK_DATA_ROOT"] = @"D:\dev-copy" };
            SampleMode.PrepareNext(next, sample: false, new Dictionary<string, string?> { ["MESSAGELINK_DATA_ROOT"] = null });
            Check(next["MESSAGELINK_DATA_ROOT"] == @"D:\dev-copy");
            var remembered = SampleMode.Remember(name => name == "MESSAGELINK_PROTOCOL" ? "remote" : null);
            Check(remembered.Count == 2 && remembered["MESSAGELINK_PROTOCOL"] == "remote" && remembered["MESSAGELINK_DATA_ROOT"] is null);
            Console.WriteLine("PASS Leave sample starts Message Link with the folder and protocol switch the sample started with, never the sample's own folder");

            // A leftover is swept; one still running (its lock held), this run's own, and anything not named as a
            // sample stay.
            string Make(string name) { var folder = Path.Combine(temp, name); Directory.CreateDirectory(Path.Combine(folder, "Logs")); File.WriteAllText(Path.Combine(folder, "Logs", "app.log"), "x"); return folder; }
            var left = Make(Path.GetFileName(SampleMode.NewRoot(temp)));
            var running = Make(Path.GetFileName(SampleMode.NewRoot(temp)));
            var own = Make(Path.GetFileName(SampleMode.NewRoot(temp)));
            var stranger = Make(SampleMode.FolderPrefix + "keep-me");
            var other = Make("someone-else");
            Check(SampleMode.SweepLeftovers(temp, folder => folder == running, own) == 1);
            Check(!Directory.Exists(left) && Directory.Exists(running) && Directory.Exists(own) && Directory.Exists(stranger) && Directory.Exists(other));
            Console.WriteLine("PASS The next launch removes what a sample left, never a sample still running, its own folder or anything else");
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (Exception) { }
        }

        // The data lock a sample takes is the one the sweep looks for: AppPaths names both the same way.
        if (Environment.GetEnvironmentVariable("MESSAGELINK_DATA_ROOT") is { Length: > 0 } given && AppPaths.IsIsolated)
            Check(AppPaths.DataLockNameFor(given) == AppPaths.AppDataLockName && AppPaths.DataLockNameFor(given + Path.DirectorySeparatorChar) == AppPaths.AppDataLockName);
        Check(AppPaths.DataLockNameFor(@"C:\a\b") == AppPaths.DataLockNameFor(@"c:\A\B\") && AppPaths.DataLockNameFor(@"C:\a\b") != AppPaths.DataLockNameFor(@"C:\a\c"));

        // The wiring: the folder is chosen first thing, before anything reads a path; leftovers are swept holding the
        // lock; the next run gets its environment from the sample; the folder goes at the end; the sample starts
        // nothing else, keeps no tray icon or jump list, and says it sends nothing.
        var program = Source("src/MessageLink.App/Program.cs");
        var begin = program.IndexOf("SampleMode.Begin();", StringComparison.Ordinal);
        Check(begin > 0 && begin < program.IndexOf("WinRT.ComWrappersSupport.InitializeComWrappers();", StringComparison.Ordinal) &&
            begin < program.IndexOf("ShellLayoutStore.Protector", StringComparison.Ordinal));
        Check(program.IndexOf("SampleMode.SweepLeftovers();", StringComparison.Ordinal) > program.IndexOf("AppPaths.Settle(", StringComparison.Ordinal) &&
            program.IndexOf("AppPaths.Settle(", StringComparison.Ordinal) > program.IndexOf("dataLock.WaitOne(0)", StringComparison.Ordinal));
        Check(program.Contains("SampleMode.PrepareNext(start.Environment);", StringComparison.Ordinal) &&
            program.IndexOf("SampleMode.End();", StringComparison.Ordinal) > program.IndexOf("StartAgain(arguments, dataLock, started);", StringComparison.Ordinal));
        var app = Source("src/MessageLink.App/App.xaml.cs");
        var sample = app.IndexOf("if (SampleMode.Active)\n        {", StringComparison.Ordinal) is var at and > 0 ? at : app.IndexOf("if (SampleMode.Active)\r\n        {", StringComparison.Ordinal);
        Check(sample > 0 && sample < app.IndexOf("StartActivityServices(services);", StringComparison.Ordinal) &&
            app.IndexOf("window.Closed += (_, _) => Shutdown(\"close\");", sample, StringComparison.Ordinal) is > 0 and var shut && shut < app.IndexOf("return;", sample, StringComparison.Ordinal));
        Check(Source("src/MessageLink.App/MainWindow.Tray.cs").Contains("if (!SampleMode.Active)", StringComparison.Ordinal) &&
            Source("src/MessageLink.App/MainWindow.JumpList.cs").Contains("if (TaskbarJumpList.Part != JumpListPart.Kept)", StringComparison.Ordinal));
        var fixture = Source("src/MessageLink.App/SampleConversations.cs");
        // The welcome's sample shows the ordinary-looking people, merged and labelled; the plain preview the probe
        // counts keeps its own.
        Check(fixture.Contains("public static bool Storefront => StoreShots || SampleMode.Active;", StringComparison.Ordinal) &&
            fixture.Contains("Storefront ? [.. StorePeople.Select(StoreRow)]", StringComparison.Ordinal) && fixture.Contains(".. StoreShots ? HermesRows : Storefront ? Array.Empty<ChatSummary>() : [.. CallRows, .. HermesRows]]", StringComparison.Ordinal) &&
            fixture.Contains("StoreMerges = [(\"Becca\", [0, 16, 17]), (\"Kyle Brennan\", [3, 18]), (\"Dad\", [6, 19, 20])];", StringComparison.Ordinal));
        // Every photo the sample's people send is one the app carries (MessageLink.App.csproj), and so is each group member's face.
        var photos = System.Text.RegularExpressions.Regex.Matches(fixture, "Photo: \"([a-z]+)\"").Select(match => match.Groups[1].Value).ToArray();
        var members = System.Text.RegularExpressions.Regex.Matches(fixture, "\\[\"([A-Z][a-z]+)\", \"([A-Z][a-z]+)\", \"([A-Z][a-z]+)\"\\]")
            .SelectMany(match => match.Groups.Values.Skip(1).Select(group => group.Value.ToLowerInvariant())).ToArray();
        Check(photos.Length == 6 && photos.All(photo => File.Exists(Path.Combine(RepositoryRoot(), "src", "MessageLink.App", "Assets", "SamplePhotos", photo + ".jpg"))) &&
            members.Length == 9 && members.All(member => File.Exists(Path.Combine(RepositoryRoot(), "android", "app", "src", "main", "resources", "sample-faces", member + ".jpg"))));
        var loader = Source("src/MessageLink.App/MainWindow.Sample.cs");
        Check(loader.Contains("foreach (var (name, color, ids) in SampleConversations.Storefront ?", StringComparison.Ordinal) &&
            loader.Contains("foreach (var (title, members) in SampleConversations.Fixture.StoreMerges)", StringComparison.Ordinal) &&
            loader.Contains("await Merges.MergeAsync(title, [.. members.Select(index => rows[index])]);", StringComparison.Ordinal) && loader.Contains("await OpenChatByIdAsync(opening, \"sample\");", StringComparison.Ordinal));
        Check(fixture.Contains("SampleMode.Active ? Sentence.Of(NothingSent)", StringComparison.Ordinal) && fixture.Contains("if (SampleMode.Active) return Task.FromException(new SendException(false, Sentence.Of(ReactionNotSent)));", StringComparison.Ordinal) &&
            !fixture.Contains("#if DEBUG\nusing", StringComparison.Ordinal));
        var view = Source("src/MessageLink.App/SettingsView.xaml.cs");
        foreach (var refused in new[] { "backup", "reset_google" })
            Check(view.Contains($"Owner.RefusedInSample(\"{refused}\")", StringComparison.Ordinal));
        Check(Source("src/MessageLink.App/MainWindow.Server.cs").Contains("if (!RefusedInSample(\"server\"))", StringComparison.Ordinal));
        // An account's card would open the server's page, which the sample doesn't have.
        Check(Source("src/MessageLink.App/MainWindow.ServiceAccounts.cs").Contains("RefusedInSample(\"server_page\")", StringComparison.Ordinal));
        Console.WriteLine("PASS Sample conversations take their own folder before any path is read, start nothing real, refuse every server page and send in words, and remove the folder after");
    }

    // The harness's own preferences file: the notes are written there and nothing else changes for them.
    private static void Preferences()
    {
        var path = Path.Combine(HarnessIsolation.DataRoot, "app-preferences.json");
        var changed = 0;
        void Count() => changed++;
        AppPreferences.Changed += Count;
        try
        {
            var first = AppPreferences.SettleFirstUse(() => false);
            // Another check may have settled them already; from a fresh file both are still to come, and so is the
            // welcome.
            if (first == "no_accounts") Check(AppPreferences.TrayHintDue && AppPreferences.StartupOfferDue && AppPreferences.SetupDue && !AppPreferences.WelcomeDone);
            var asked = 0;
            var second = AppPreferences.SettleFirstUse(() => { asked++; return true; });
            Check(!AppPreferences.StartupOfferDue && !AppPreferences.SetupDue && AppPreferences.WelcomeDone);
            if (first == "no_accounts") Check(second == "saved_accounts" && asked == 1 && AppPreferences.TrayHintDue);
            AppPreferences.MarkTrayHintShown();
            AppPreferences.MarkStartupOffered();
            Check(!AppPreferences.TrayHintDue && !AppPreferences.StartupOfferDue);
            asked = 0;
            Check(AppPreferences.SettleFirstUse(() => { asked++; return false; }) == "settled" && asked == 0);
            var saved = JsonNode.Parse(File.ReadAllText(path))!;
            Check(saved["TrayHintShown"]!.GetValue<bool>() && saved["StartupOffered"]!.GetValue<bool>() && saved["WelcomeDone"]!.GetValue<bool>() &&
                saved["SetupShown"]!.GetValue<bool>());
            // Nothing follows these, and every open message bubble redraws on Changed.
            Check(changed == 0);
            Console.WriteLine("PASS The one-time notes are recorded in the preferences file without raising Changed, and settled launches look for no accounts");
        }
        finally { AppPreferences.Changed -= Count; }
        SetupPreferences(path);
    }

    // Two launches read from files written here, and the harness's own file put back after: an older install settled
    // without the setup pages, and a new one whose pages open.
    private static void SetupPreferences(string path)
    {
        var original = File.Exists(path) ? File.ReadAllText(path) : null;
        var changed = 0;
        void Count() => changed++;
        AppPreferences.Changed += Count;
        try
        {
            // Settled without the pages (an older install), with no account saved here (a server's accounts):
            // decided once, as shown, never due.
            File.WriteAllText(path, """{"TrayHintShown":true,"StartupOffered":true,"TourShown":true,"WelcomeDone":true}""");
            AppPreferences.Reload();
            var asked = 0;
            Check(AppPreferences.SettleFirstUse(() => { asked++; return false; }) == "no_accounts" && asked == 1 && !AppPreferences.SetupDue);
            Check(JsonNode.Parse(File.ReadAllText(path))!["SetupShown"]!.GetValue<bool>());
            asked = 0;
            Check(AppPreferences.SettleFirstUse(() => { asked++; return false; }) == "settled" && asked == 0);

            // A new install's run: due, and shown also settles the startup offer the pages replace, written before
            // anything can close it.
            File.WriteAllText(path, """{"TrayHintShown":false,"StartupOffered":false,"SetupShown":false,"TourShown":false,"WelcomeDone":true}""");
            AppPreferences.Reload();
            Check(AppPreferences.SettleFirstUse(() => false) == "no_accounts" && AppPreferences.SetupDue && AppPreferences.StartupOfferDue);
            AppPreferences.MarkSetupShown();
            Check(!AppPreferences.SetupDue && !AppPreferences.StartupOfferDue);
            var saved = JsonNode.Parse(File.ReadAllText(path))!;
            Check(saved["SetupShown"]!.GetValue<bool>() && saved["StartupOffered"]!.GetValue<bool>() && !saved["TourShown"]!.GetValue<bool>());
            Check(changed == 0);

            // An unreadable file belongs to an install that has run before: with no session saved here (a server's
            // accounts), the pages still never open over its fail-closed values, and the file is left as it was.
            File.WriteAllText(path, "{ not json");
            AppPreferences.Reload();
            Check(AppPreferences.SettleFirstUse(() => false) == "no_accounts" && !AppPreferences.SetupDue && !AppPreferences.StartupOfferDue);
            Check(File.ReadAllText(path) == "{ not json");
            Console.WriteLine("PASS The setup pages are recorded as shown with the offer they replaced, never due on an install from before them or with an unreadable file, without raising Changed");
        }
        finally
        {
            AppPreferences.Changed -= Count;
            if (original is null) File.Delete(path); else File.WriteAllText(path, original);
            AppPreferences.Reload();
        }
    }

    // ---- Developer bits ----

    private static void HelperWords()
    {
        var now = DateTimeOffset.UtcNow;
        var at = now.AddMinutes(-5);
        ServerHelper Stopped(string how, string code) => new("messenger:", at.AddHours(-1), 1, new(how, code, at), false);
        var time = at.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
        Check(HelperStatusWords.Line(null, now) == "Connection: not started");
        Check(HelperStatusWords.Line(Stopped("gone", "2"), now) == $"Connection: stopped on its own at {time}");
        Check(HelperStatusWords.Line(Stopped("killed", "-1"), now) == $"Connection: closed at {time} after it stopped responding");
        Check(HelperStatusWords.Line(Stopped("eof", "0"), now) == $"Connection: stopped at {time}");
        Check(HelperStatusWords.Line(new("messenger:", now.AddMinutes(-90), 3, null, true), now) == "Connection: running for 1 h 30 min · restarted twice this session");
        Check(HelperStatusWords.Line(new("messenger:", now, 1, null, false), now) == "Connection: stopped");
        foreach (var how in new[] { "gone", "killed", "eof" })
            Check(!HelperStatusWords.Line(Stopped(how, "3221225477"), now).Contains("exit code", StringComparison.OrdinalIgnoreCase) &&
                !HelperStatusWords.Line(Stopped(how, "3221225477"), now).Contains("3221225477", StringComparison.Ordinal));
        var health = Source("src/MessageLink.App/MainWindow.ConnectionHealth.cs");
        Check(!health.Contains("(exit code", StringComparison.Ordinal) && !health.Contains("exit.Code", StringComparison.Ordinal) &&
            health.Contains("HelperStatusWords.Line(helper, now)", StringComparison.Ordinal));
        Console.WriteLine("PASS Connection health says how a helper ended in words; its exit code stays in the log");
    }

    private static void TimeFormats()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            var twentyFour = (CultureInfo)CultureInfo.GetCultureInfo("en-US").Clone();
            twentyFour.DateTimeFormat.ShortTimePattern = "HH:mm";
            foreach (var chosen in new[] { CultureInfo.GetCultureInfo("en-US"), CultureInfo.GetCultureInfo("de-DE"), CultureInfo.GetCultureInfo("ja-JP"), twentyFour })
            {
                CultureInfo.CurrentCulture = chosen;
                foreach (var now in new[] { new DateTimeOffset(2026, 9, 20, 9, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 9, 20, 23, 30, 0, TimeSpan.Zero) })
                {
                    var (text, until) = SnoozeOptions.For(now).ToArray()[3];
                    var clock = until.LocalDateTime.ToString("t", chosen);
                    Check(text == $"At {clock}" + (until.LocalDateTime.Date == now.LocalDateTime.Date ? "" : " tomorrow"));
                }
            }
            CultureInfo.CurrentCulture = twentyFour;
            var evening = SnoozeOptions.For(new DateTimeOffset(DateTime.Today.AddHours(9), TimeZoneInfo.Local.GetUtcOffset(DateTime.Today.AddHours(9)))).ToArray()[3].Text;
            Check(evening == "At 18:00" && !evening.Contains("PM", StringComparison.Ordinal));
        }
        finally { CultureInfo.CurrentCulture = culture; }

        // No hard-coded 12-hour clock anywhere in the app's own code: every time on screen is Windows' short time.
        var root = RepositoryRoot();
        var offenders = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(file => Regex.IsMatch(File.ReadAllText(file), @"\bh{1,2}:mm(:ss)? ?tt\b|:tt\}|""tt"""))
            .Select(file => Path.GetRelativePath(root, file)).ToArray();
        Check(offenders.Length == 0);
        Console.WriteLine("PASS Remind me and the call card write times in Windows' short time format, 24-hour clocks included");
    }

    private static void LogSources()
    {
        var sources = DiagnosticLogs.Sources;
        var helper = sources.Single(source => source.Name == "Messenger helper · previous run");
        Check(helper.Path == LogRotation.PreviousPath(AppPaths.Combine("Messenger", "helper.log")));
        var names = sources.Select(source => source.Name).ToList();
        Check(names.IndexOf("Messenger helper · previous run") == names.IndexOf("Messenger · previous run") + 1);
        Console.WriteLine("PASS Saved logs include the Messenger helper's previous run beside the app's");
    }

    // What needs a window to run is checked where it is wired; the dev copy shows it on screen.
    private static void Wiring()
    {
        foreach (var file in new[] { "src/MessageLink.App/GoogleSignInWindow.cs", "src/MessageLink.App/MessengerSignInWindow.cs",
            "src/MessageLink.App/GoogleVoiceSignInWindow.cs", "src/MessageLink.App/Services/Instagram/InstagramSignInWindow.cs" })
        {
            var text = Source(file);
            Check(text.Contains("WindowPlacement.CenterOver(AppWindow, owner.AppWindow,", StringComparison.Ordinal) && !text.Contains("SizeInt32(", StringComparison.Ordinal));
        }
        var layout = Source("src/MessageLink.App/MainWindow.LayoutPreferences.cs");
        Check(layout.Contains("WindowPlacement.CenterOnDisplay(AppWindow, FirstRunWidth, FirstRunHeight", StringComparison.Ordinal) &&
            layout.Contains("value.Maximized && !DeferMaximize()", StringComparison.Ordinal));
        Console.WriteLine("PASS The sign-in windows and the main window's first run are placed by the shared helper, and a hidden window is never maximized");

        var settings = Source("src/MessageLink.App/SettingsView.xaml");
        Check(!settings.Contains("MeasureFrames", StringComparison.Ordinal) && settings.Contains("RecordDiagnosticsToggle", StringComparison.Ordinal));
        var logs = Source("src/MessageLink.App/MainWindow.DiagnosticLogs.cs");
        Check(logs.Contains("\"Record typing smoothness\"", StringComparison.Ordinal) && logs.Contains("AppPreferences.MeasureFrames = frames.IsOn", StringComparison.Ordinal));
        Console.WriteLine("PASS Record typing smoothness lives in the log viewer, not in Settings");

        var picker = Source("src/MessageLink.App/Views/ComposerPicker.cs");
        var show = picker[picker.IndexOf("internal void Show(FrameworkElement anchor)", StringComparison.Ordinal)..];
        show = show[..show.IndexOf("flyout.ShowAt(anchor);", StringComparison.Ordinal)];
        // The tab itself is always there; the key chooses between the search and the setup note.
        Check(show.Contains("GiphyKeyStore.IsSaved", StringComparison.Ordinal) && !show.Contains("gifTab.Visibility", StringComparison.Ordinal) &&
            show.Contains("gifSearchPanel.Visibility", StringComparison.Ordinal) && show.Contains("gifSetupPanel.Visibility", StringComparison.Ordinal));
        Check(picker.Contains("if (GifsReady && !gifLoaded) await LoadGifsAsync", StringComparison.Ordinal) &&
            picker.Contains("gifSetup.Click += (_, _) => { flyout.Hide(); gifKeyMissing(); };", StringComparison.Ordinal));
        var store = Source("src/MessageLink.App/Services/GiphyKeyStore.cs");
        Check(Regex.IsMatch(store, @"public static void Save\(string key\)\s*\{[^}]*saved, 1\)") && Regex.IsMatch(store, @"public static void Forget\(\)[\s\S]*?saved, 0\)"));
        Console.WriteLine("PASS The GIF tab searches only while a GIPHY key is saved, otherwise offers Set up without asking GIPHY, and follows Save and Forget at the next opening");

        var xaml = Source("src/MessageLink.App/MainWindow.xaml");
        var notices = xaml[xaml.IndexOf("x:Name=\"ChatNotices\"", StringComparison.Ordinal)..];
        notices = notices[..notices.IndexOf("</StackPanel>", StringComparison.Ordinal)];
        Check(notices.Contains("x:Name=\"CrashNotice\"", StringComparison.Ordinal) && notices.Contains("Message Link closed unexpectedly last time.", StringComparison.Ordinal) &&
            notices.Contains("Content=\"Save logs\"", StringComparison.Ordinal));
        Check(Source("src/MessageLink.App/MainWindow.Navigation.cs").Contains("new[] { CrashNotice, ChatListNotice, ConnectionNotice, ActionNotice, JoinNotice }", StringComparison.Ordinal));
        var firstRun = Source("src/MessageLink.App/MainWindow.FirstRun.cs");
        Check(firstRun.Contains("RunMarker.CrashNotice(Program.PreviousExit, RunMarker.PreviousVersion, RunMarker.CurrentVersion)", StringComparison.Ordinal));
        foreach (var line in new[] { "crash notice shown", "crash notice dismissed", "crash notice {(outcome == \"saved\" ? \"saved\"", "tray hint {outcome}" })
            Check(firstRun.Contains(line, StringComparison.Ordinal));
        // Called from the constructor, ahead of the reveal (InitializeStartupReveal) and the layout restore.
        var constructor = Source("src/MessageLink.App/MainWindow.xaml.cs");
        Check(Regex.IsMatch(constructor, @"InitializeTray\(\);\s*InitializeFirstRun\(\);") &&
            constructor.IndexOf("InitializeFirstRun();", StringComparison.Ordinal) < constructor.IndexOf("InitializeStartupReveal();", StringComparison.Ordinal));
        Console.WriteLine("PASS The crash notice sits with the list's notices, is opened before the first frame, and logs shown, dismissed and saved");

        var trayCode = Source("src/MessageLink.App/MainWindow.Tray.cs");
        Check(Regex.IsMatch(trayCode, @"if \(closingApproved \|\| !AppPreferences\.KeepRunningInTray \|\| !HideInTray\(""close""\)\) return false;\s*ExplainTrayOnce\(\);"));
        Check(Source("src/MessageLink.App/Services/WindowsNotifications.cs").Contains("argument == FirstUse.TrayHintArgument ? (FirstUse.TrayHintAction, FirstUse.TrayHintAction)", StringComparison.Ordinal));
        Check(Source("src/MessageLink.App/App.NotificationOptions.cs").Contains("if (action == FirstUse.TrayHintAction)", StringComparison.Ordinal));
        Console.WriteLine("PASS The tray note follows only a close that hid the window, and its click opens it");

        // The setup pages: armed from the first run after the crash notice, never in a probe, the preview or the
        // sample, recorded before they show, and each setting written by the call Settings makes for it.
        var setup = Source("src/MessageLink.App/MainWindow.Setup.cs");
        Check(Regex.IsMatch(firstRun, @"OpenCrashNoticeIfDue\(\);\s*InitializeSetup\(\);") && firstRun.Contains("setup={(AppPreferences.SetupDue ? \"due\" : \"done\")}", StringComparison.Ordinal));
        // The development hook opens them only over the preview's invented inbox, never over a copy that may hold real
        // sessions.
        Check(setup.Contains("if (ShellNavigationProbe.Preview && Environment.GetCommandLineArgs().Contains(\"--setup-preview\"))", StringComparison.Ordinal) &&
            Source("tools/Run-DevBuild.ps1").Contains("if ($Setup -and -not $Preview) { throw", StringComparison.Ordinal));
        Check(setup.Contains("private bool SetupWaiting => FirstUse.TourHeldForSetup(setupOffered, AppPreferences.SetupDue, setupArmed, AnyServiceConnected(),", StringComparison.Ordinal));
        Check(setup.Contains("probe |= ShellNavigationProbe.Enabled;", StringComparison.Ordinal) &&
            setup.Contains("setupOffered = FirstUse.SetupOffered(AppPreferences.SetupDue, probe, SampleMode.Active);", StringComparison.Ordinal));
        Check(setup.Contains("FirstUse.SetupBlocker(shown, dialog, signingIn, WelcomeShown) is null", StringComparison.Ordinal));
        Check(setup.IndexOf("AppPreferences.MarkSetupShown();", StringComparison.Ordinal) is > 0 and var marked && marked < setup.IndexOf("Root.Children.Add(view);", StringComparison.Ordinal));
        // Over everything, as a dialog: nothing else opens over them and the conversation behind is not read.
        Check(Regex.IsMatch(setup, @"setupLease = Dialogs\.TryTake\(this\);\s*setupView = view;[\s\S]*?Root\.Children\.Add\(view\);") &&
            Regex.IsMatch(setup, @"finally\s*\{\s*Root\.Children\.Remove\(view\);\s*setupLease\?\.Dispose\(\);"));
        Check(setup.Contains("SetupChoices.DoneLine(outcome,", StringComparison.Ordinal) && setup.Contains("SetupChoices.ShownLine", StringComparison.Ordinal) &&
            setup.Contains("SetupChoices.DoneLine(\"closed\",", StringComparison.Ordinal));
        // The startup switch is written by Done only, and before any restart; the theme restart starts the same way
        // Settings' own does.
        Check(setup.Contains("if (outcome == \"done\" && view.HasStartupStep", StringComparison.Ordinal) &&
            setup.IndexOf("await new SetupWrites(this).StartWithWindows(view.StartChosen);", StringComparison.Ordinal) < setup.IndexOf("await StartAgainAsync(\"\", \"setup theme restart\");", StringComparison.Ordinal));
        Check(setup.Contains("SetupChoices.RestartsForTheme(AppPreferences.AppTheme, App.ThemeAtStart)", StringComparison.Ordinal));
        foreach (var write in new[] { "AppPreferences.AppTheme = theme;", "window.SetServiceBadges(on)", "Settings.Enabled = on", "Settings.SetOptions(Settings.Options with { Detail = detail })",
            "Settings.SetOptions(Settings.Options with { SenderPhoto = on })", "window.SetStartWithWindowsAsync(on, \"setup\")" })
            Check(setup.Contains(write, StringComparison.Ordinal));
        // Start with Windows from the pages and from Settings is one method: the same queue, the same registry call,
        // never from a copy that cannot register.
        var settingsCode = Source("src/MessageLink.App/MainWindow.Settings.cs");
        Check(settingsCode.Contains("await SetStartWithWindowsAsync(on, null);", StringComparison.Ordinal));
        var startWrite = settingsCode[settingsCode.IndexOf("private async Task<StartupState?> SetStartWithWindowsAsync", StringComparison.Ordinal)..];
        Check(startWrite.Contains("if (!StartupRegistration.CanRegister) return null;", StringComparison.Ordinal) && startWrite.Contains("startupWrites.ContinueWith", StringComparison.Ordinal) &&
            startWrite.Contains("StartupRegistration.Set(on, out var error)", StringComparison.Ordinal));
        // No separate startup offer dialog, and the tour waits for the pages.
        Check(!new[] { "MessageLink.App", "MessageLink.Client" }.SelectMany(project => Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", project), "*.cs", SearchOption.AllDirectories))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Any(file => File.ReadAllText(file).Contains("startup offer shown", StringComparison.Ordinal)));
        Check(Source("src/MessageLink.App/MainWindow.Help.cs").Contains("var setup = SetupWaiting;", StringComparison.Ordinal));
        // What they say is Settings' own words, in American spelling; a few choices only, the rest left to Settings.
        var page = Source("src/MessageLink.App/Views/SetupView.xaml");
        var pageCode = Source("src/MessageLink.App/Views/SetupView.xaml.cs");
        foreach (var words in new[] { "Light", "Dark", "Same as Windows", "Service icons", "Message notifications", "Show contact name", "Show message content", "Show contact photo", "Sound",
            "Start with Windows", "Skip setup", "Back", "Next", "Done", "Set up Message Link", "Choose how it looks", "Set up notifications",
            "On conversation photos", "Message Link starts in the system tray, so new messages reach you before you open it.", "Message Link restarts to apply the theme." })
            Check(page.Contains($"\"{words}\"", StringComparison.Ordinal) || pageCode.Contains($"\"{words}\"", StringComparison.Ordinal));
        foreach (var gone in new[] { "Remind me about unread messages", "Message colors", "Delivery status as text", "Keep running when the window closes", "Photos in the taskbar menu",
            "Private reading", "Link previews", "Use recommended settings", "Only when I open it" })
            Check(!page.Contains(gone, StringComparison.Ordinal) && !Source("src/MessageLink.App/Views/SetupView.xaml.cs").Contains(gone, StringComparison.Ordinal));
        // No badge selling a choice: the startup step is one switch, as Settings has it.
        Check(!page.Contains("Text=\"Recommended\"", StringComparison.Ordinal));
        // The look picture carries the four services in their usual order, its badges follow the switch, and every
        // picture stays out of the accessibility tree; the restart is said beside Done only when the theme picked is
        // not the one this run started with.
        Check(page.IndexOf("Network=\"Google Messages\"", StringComparison.Ordinal) is > 0 and var gm && gm < page.IndexOf("Network=\"Messenger\"", StringComparison.Ordinal) &&
            page.IndexOf("Network=\"Messenger\"", StringComparison.Ordinal) < page.IndexOf("Network=\"Google Voice\"", StringComparison.Ordinal) &&
            page.IndexOf("Network=\"Google Voice\"", StringComparison.Ordinal) < page.IndexOf("Network=\"Instagram\"", StringComparison.Ordinal));
        Check(pageCode.Contains("foreach (var badge in new[] { BadgeGoogleMessages, BadgeMessenger, BadgeGoogleVoice, BadgeInstagram })", StringComparison.Ordinal) &&
            pageCode.Contains("HideFromAutomation(Picture);", StringComparison.Ordinal));
        Check(pageCode.Contains("Last && SetupChoices.RestartsForTheme(read().Theme, themeAtStart)", StringComparison.Ordinal) &&
            setup.Contains("via == \"preview\", App.ThemeAtStart, tailnet);", StringComparison.Ordinal));
        // The Tailscale step comes from the Server screen's own state and actions, redrawn as Tailscale changes, before
        // the startup step.
        Check(setup.Contains("return TailnetActions();", StringComparison.Ordinal) && Source("src/MessageLink.App/MainWindow.Server.cs").Contains("setupView?.ShowTailnet();", StringComparison.Ordinal)
            && pageCode.Contains("[LookPage, NotificationsPage, AnywherePage, StartupPage, SupportPage]", StringComparison.Ordinal));
        // The support step is always last, in Settings' own words, opens Ko-fi through Settings' own call, and has no
        // Skip setup from the startup step on, whose switch only Done writes.
        Check(pageCode.Contains(".. startupStep ? [StartupPage] : Array.Empty<StackPanel>(), SupportPage];", StringComparison.Ordinal)
            && pageCode.Contains("SkipButton.Visibility = Last || pages[Page] == StartupPage ?", StringComparison.Ordinal)
            && page.Contains("Text=\"Message Link is free and has no ads. An optional donation helps pay for its development. Donations do not unlock features or benefits.\"", StringComparison.Ordinal)
            && Source("src/MessageLink.App/SettingsView.xaml").Contains("Text=\"Message Link is free and has no ads. An optional donation helps pay for its development. Donations do not unlock features or benefits.\"", StringComparison.Ordinal)
            && page.Contains("Text=\"Support on Ko-fi\"", StringComparison.Ordinal) && setup.Contains("view.SupportPressed += () => _ = OpenSupportPageAsync(\"setup\");", StringComparison.Ordinal));
        // Only on a PC that joined a server elsewhere: a PC running its own server is Local, never Remote
        // (ProtocolMode), and the step asks for Remote.
        Check(setup.Contains("SetupStepOffered(UsesRemoteServer && !ServerPreview", StringComparison.Ordinal)
            && Source("src/MessageLink.App/MainWindow.Backup.cs").Contains("UsesRemoteServer => ProtocolMode.Current is { Remote: true }", StringComparison.Ordinal)
            && Source("src/MessageLink.App/Services/ProtocolMode.cs").Contains("[\"protocol local_server mode=local\"], OwnServer: true);", StringComparison.Ordinal));
        Check(!Regex.IsMatch(page, @"(Text|ToolTip|Name)=""[^""]*colour", RegexOptions.IgnoreCase));
        Console.WriteLine("PASS The setup pages are armed after the first sign-in, never in a probe or the sample, and write each setting through Settings' own call");
    }

    private static string Source(string path) => File.ReadAllText(Path.Combine(RepositoryRoot(), path));

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"First-use assertion failed at FirstUseChecks.cs:{line}"); }

    private static readonly nint MessageOnly = -3;
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string name, uint style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint handle);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint SendMessage(nint handle, uint message, nint wParam, nint lParam);
}
