using MessageLink.App.Services;

// Conversation windows reopened after a restart, without WinUI: which windows are saved (and kept through the quit that
// closes them), which of the saved ones reopen and which are skipped, where a window goes when the monitors changed,
// and the rule that a reopened window is not read until the user turns to it. The windows themselves (drawn hidden,
// shown without focus, below the main window) are checked by the history probe's restored-window case.
internal static class ConversationWindowRestoreChecks
{
    public static async Task RunAsync()
    {
        Saving();
        Restoring();
        Placing();
        Attention();
        ProbeSelection();
        Order();
        await StoreAsync();
    }

    private static ConversationWindowLayout Layout(string id, int x = 100, int y = 100, int width = 560, int height = 780,
        bool maximized = false, bool minimized = false) => new(id, x, y, width, height, maximized, minimized);

    private static void Saving()
    {
        var list = new ConversationWindowList();
        list.Load(null);
        Check(list.Saved.Count == 0 && !list.HasPending && !list.Finish());
        Check(list.Opened(Layout("a")) && list.Opened(Layout("b")));
        Check(list.Saved.Select(l => l.ChatId).SequenceEqual(["a", "b"]));
        // Moving a window changes what is saved; the same place again changes nothing.
        Check(list.Changed(Layout("b", x: 300)) && !list.Changed(Layout("b", x: 300)) && list.Saved[1].X == 300);
        // A window the user closes is not reopened.
        Check(list.Closed("a") && list.Saved.Select(l => l.ChatId).SequenceEqual(["b"]));
        Console.WriteLine("PASS Conversation windows are saved in the order opened, follow their moves, and leave the list when the user closes them");

        // The quit closes every window on its way out; what was open when it began is what is saved.
        list.Opened(Layout("c", maximized: true));
        list.Freeze();
        Check(!list.Closed("b") && !list.Closed("c") && !list.Changed(Layout("c", x: 5)));
        Check(list.Saved.Select(l => l.ChatId).SequenceEqual(["b", "c"]) && list.Saved[1].Maximized && list.Saved[1].X == 100);
        // A window opened during the quit (it cannot be, but nothing may slip in) is not added.
        Check(!list.Opened(Layout("d")) && list.Saved.Count == 2);
        // A quit that did not happen: from then on what is open is what is saved.
        list.Thaw();
        Check(list.Closed("b") && list.Saved.Select(l => l.ChatId).SequenceEqual(["c"]));
        Console.WriteLine("PASS The quit's own closes leave the saved list as it was when the quit began, and a refused quit saves what is open again");

        // A run that ends before it reopened anything (a background launch never opened) saves the pending ones again.
        var early = new ConversationWindowList();
        early.Load([Layout("p"), Layout("q")]);
        early.Opened(Layout("r"));
        Check(early.Saved.Select(l => l.ChatId).SequenceEqual(["p", "q", "r"]));
        early.Freeze();
        Check(early.Saved.Count == 3);
        Console.WriteLine("PASS Windows still waiting to reopen are saved again by a run that ends before it reached them");
    }

    private static void Restoring()
    {
        var list = new ConversationWindowList();
        list.Load([Layout("a"), Layout(""), Layout("b", width: 0), Layout("a", x: 9), Layout("gone"), Layout("member"), Layout("merged:1"),
            Layout("late")]);
        // Blank, sizeless and repeated entries never reach the list.
        Check(list.Saved.Select(l => l.ChatId).SequenceEqual(["a", "gone", "member", "merged:1", "late"]) && list.Saved[0].X == 100);
        Check(list.IsPending("a") && list.HasPending);

        // Listed now: a and late; member has since been merged into merged:1, which is itself saved.
        var listed = new Dictionary<string, string> { ["a"] = "a", ["member"] = "merged:1", ["merged:1"] = "merged:1" };
        var ready = list.TakeReady(id => listed.GetValueOrDefault(id), _ => false, final: false);
        Check(ready.Select(l => l.ChatId).SequenceEqual(["a", "merged:1"]));
        // The member folded into its merged conversation is a repeat of it and is dropped; gone and late wait for their
        // services while loading is not over.
        Check(list.Skipped == 1 && list.IsPending("gone") && list.IsPending("late") && !list.IsPending("a") && !list.Finish());
        // Waiting for their window, they are still what would be saved.
        Check(list.Saved.Select(l => l.ChatId).SequenceEqual(["a", "gone", "merged:1", "late"]));

        // A service still connecting lists its rows later.
        listed["late"] = "late";
        Check(list.TakeReady(id => listed.GetValueOrDefault(id), _ => false, final: false).Select(l => l.ChatId).SequenceEqual(["late"]));

        // Every service has loaded: a conversation still not listed has gone, or its service has.
        Check(list.TakeReady(id => listed.GetValueOrDefault(id), _ => false, final: true).Count == 0 && list.Skipped == 2 && !list.HasPending);
        // Windows opening count as restored; one that could not open as skipped.
        Check(list.Opened(Layout("a", x: 120)) && list.Opened(Layout("merged:1")) && list.Failed("late"));
        Check(list.Finish() && !list.Finish());
        Check(list.Summary == "restored=2 skipped=3 opened_in_main=0");
        Check(list.Saved.Select(l => l.ChatId).SequenceEqual(["a", "merged:1"]));
        Console.WriteLine("PASS Saved windows reopen once their conversation is listed; gone ones, repeats and failed ones are skipped and counted");

        // Opened in the main window before its window came back: it is left there, and not saved again.
        var here = new ConversationWindowList();
        here.Load([Layout("x"), Layout("y")]);
        Check(here.OpenedElsewhere("x") && !here.OpenedElsewhere("x") && !here.IsPending("x"));
        // One already in a window of its own (the user opened it meanwhile) is not opened twice.
        Check(here.TakeReady(id => id, id => id == "y", final: false).Count == 0 && here.Skipped == 1);
        Check(here.Finish() && here.Summary == "restored=0 skipped=1 opened_in_main=1" && here.Saved.Count == 0);
        Console.WriteLine("PASS A conversation opened in the main window first stays there, and one already open is not opened again");

        // A damaged file cannot open more than the limit.
        var many = new ConversationWindowList();
        many.Load(Enumerable.Range(0, ConversationWindowList.Limit + 5).Select(i => Layout("chat" + i)));
        Check(many.Saved.Count == ConversationWindowList.Limit && many.Skipped == 5);
        Console.WriteLine($"PASS At most {ConversationWindowList.Limit} windows are reopened");
    }

    private static void Placing()
    {
        var left = new ScreenArea(0, 0, 1920, 1040);
        var right = new ScreenArea(1920, 0, 2560, 1400);
        ScreenArea[] both = [left, right];

        // Where it was, on a monitor that is still there, it stays.
        var kept = ConversationWindowPlacement.Place(Layout("a", 2200, 100, 560, 780), both, left);
        Check(kept == new ScreenArea(2200, 100, 560, 780));

        // Across the seam between two monitors it goes wholly onto the one it overlaps most.
        var seam = ConversationWindowPlacement.Place(Layout("a", 1500, 100, 560, 780), both, left);
        Check(seam == new ScreenArea(1360, 100, 560, 780) && left.Contains(seam));

        // Below the taskbar, or partly off the top, it is brought inside the work area.
        var low = ConversationWindowPlacement.Place(Layout("a", 100, 900, 560, 780), both, left);
        Check(left.Contains(low) && low.Y == 1040 - 780);
        var high = ConversationWindowPlacement.Place(Layout("a", 100, -50, 560, 780), both, left);
        Check(left.Contains(high) && high.Y == 0);

        // The right-hand monitor has gone: to the middle of the primary, a step further for each such window.
        var first = ConversationWindowPlacement.Place(Layout("a", 2200, 100, 560, 780), [left], left, cascade: 0);
        var second = ConversationWindowPlacement.Place(Layout("b", 2300, 200, 560, 780), [left], left, cascade: 1);
        Check(first == new ScreenArea((1920 - 560) / 2, (1040 - 780) / 2, 560, 780));
        Check(second.X == first.X + ConversationWindowPlacement.CascadeStep && second.Y == first.Y + ConversationWindowPlacement.CascadeStep);
        Check(left.Contains(first) && left.Contains(second));

        // Larger than the monitor it is on now: shrunk to it. Absurdly small: grown to something usable.
        var huge = ConversationWindowPlacement.Place(Layout("a", 0, 0, 5000, 3000), [left], left);
        Check(huge == left);
        var tiny = ConversationWindowPlacement.Place(Layout("a", 10, 10, 20, 20), [left], left);
        Check(tiny.Width == ConversationWindowPlacement.MinimumWidth && tiny.Height == ConversationWindowPlacement.MinimumHeight && left.Contains(tiny));

        // Far off every monitor, and a monitor with an offset origin (to the left of the primary).
        var offset = new ScreenArea(-1280, 200, 1280, 984);
        var far = ConversationWindowPlacement.Place(Layout("a", -100000, -100000, 560, 780), [left, offset], left);
        Check(left.Contains(far));
        var onOffset = ConversationWindowPlacement.Place(Layout("a", -1300, 150, 560, 780), [left, offset], left);
        Check(onOffset == new ScreenArea(-1280, 200, 560, 780) && offset.Contains(onOffset));
        Console.WriteLine("PASS A reopened window stays where it was on a monitor still there, moves wholly into the work area it overlaps most, and goes to the primary one when its monitor has gone");
    }

    private static void Attention()
    {
        // A window the user opened reads while it has focus.
        var opened = new ConversationWindowAttention(restored: false);
        Check(opened.Engaged && !opened.Reading);
        Check(opened.Activated(WindowActivationKind.Code) && opened.Reading);
        Check(!opened.Activated(WindowActivationKind.Deactivated));

        // A reopened window, shown without focus, is not being read.
        var restored = new ConversationWindowAttention(restored: true);
        Check(!restored.Engaged && !restored.Reading);
        // Focus Windows hands it (the main window hidden or closed, Alt+Tab past it) is not the user turning to it.
        Check(!restored.Activated(WindowActivationKind.Code) && !restored.Reading);
        Check(!restored.Activated(WindowActivationKind.Deactivated));
        // Scrolling it without focus turns to it, but reading still waits for focus.
        Check(!restored.Engage() && restored.Engaged);
        Check(restored.Activated(WindowActivationKind.Code));

        // A click into it is the user choosing it.
        var clicked = new ConversationWindowAttention(restored: true);
        Check(clicked.Activated(WindowActivationKind.Pointer) && clicked.Engaged);

        // Focused but not yet turned to, then a key or a click in it: reading from then on.
        var typed = new ConversationWindowAttention(restored: true);
        Check(!typed.Activated(WindowActivationKind.Code) && typed.Engage() && typed.Reading);
        Check(!typed.Activated(WindowActivationKind.Deactivated) && typed.Activated(WindowActivationKind.Code));
        Console.WriteLine("PASS A reopened window reads nothing until the user clicks, types or scrolls in it or asks for it, focus Windows gives it included");
    }

    // A reopened window that Windows left above the window it was placed below (the placement answered success): the
    // window in front is raised over it, read back after every placement; never a window the user is not looking at.
    private static void Order()
    {
        Check(ConversationWindowOrder.RaiseAnchor(below: false, anchorInFront: true));
        Check(!ConversationWindowOrder.RaiseAnchor(below: true, anchorInFront: true));
        Check(!ConversationWindowOrder.RaiseAnchor(below: false, anchorInFront: false));
        Check(!ConversationWindowOrder.RaiseAnchor(below: true, anchorInFront: false));
        var source = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(Path.Combine(TestKit.AppSourceRoot(), "src", "MessageLink.App", "ConversationWindow.xaml.cs")), "//[^\r\n]*", "");
        var place = source[source.IndexOf("private void PlaceBelow(nint handle, nint below, string phase)", StringComparison.Ordinal)..];
        place = place[..place.IndexOf("private Task<bool> WaitForFramesAsync", StringComparison.Ordinal)];
        // Not once the user has turned to the reopened window (a wheel or a click without focus), here or in the
        // re-placements after the uncloak.
        Check(place.Contains("if (!attention.Engaged && ConversationWindowOrder.RaiseAnchor(IsBelow(handle, below), GetForegroundWindow() == below))", StringComparison.Ordinal)
            && source.Contains("if (closed || below == 0 || attention.Engaged || GetForegroundWindow() == handle) return;", StringComparison.Ordinal)
            && place.Contains("SetWindowPos(below, HwndTop, 0, 0, 0, 0, NoSize | NoMove | NoActivate)", StringComparison.Ordinal)
            && place.Contains("conversation window restored below_ignored phase=", StringComparison.Ordinal)
            && place.IndexOf("SetWindowPos(handle, below,", StringComparison.Ordinal) < place.IndexOf("RaiseAnchor(", StringComparison.Ordinal));
        Check(source.Contains("private static readonly nint HwndTop = 0;", StringComparison.Ordinal) && !place.Contains("SWP_SHOWWINDOW", StringComparison.Ordinal));
        Console.WriteLine("PASS A reopened window's placement below is read back, and when Windows left it above the window in front, that window is raised over it without activating anything");
    }

    private static void ProbeSelection()
    {
        // A "window" rerun that never calls the restore case must not pass as clearing a restore failure. Execute the
        // same selection the native runner uses, with windowless stand-ins for its two different cases.
        const string history = "ExtraCaseHistoryWindowAsync", restore = "ExtraCaseRestoredWindowsAsync";
        var called = new List<string>();
        var cases = new Dictionary<string, Action>(StringComparer.Ordinal)
        {
            [restore] = () => called.Add("restored"),
            [history] = () => called.Add("search"),
            ["ExtraCaseOtherAsync"] = () => called.Add("other"),
        };
        void Run(string? only)
        {
            called.Clear();
            foreach (var name in MessageLink.App.HistoryProbeCases.Select(cases.Keys, only)) cases[name]();
        }
        Run(null);
        Check(called.SequenceEqual(["search", "other", "restored"]));
        Run("window");
        Check(called.SequenceEqual(["search", "restored"]));
        Run("restore");
        Check(called.SequenceEqual(["restored"]));
        Run("history-window");
        Check(called.SequenceEqual(["search"]));
        cases[restore] = () => throw new InvalidOperationException("Synthetic restore failure");
        foreach (var only in new string?[] { null, "window", "restore" })
        {
            var failed = false;
            try { Run(only); }
            catch (InvalidOperationException error) when (error.Message == "Synthetic restore failure") { failed = true; }
            Check(failed);
        }

        // The selector refuses a missing registration or an unknown extra-case selection.
        var missing = false;
        try { MessageLink.App.HistoryProbeCases.Select([history], "window"); }
        catch (InvalidOperationException) { missing = true; }
        Check(missing);
        var unknown = false;
        try { Run("windows"); }
        catch (ArgumentException) { unknown = true; }
        Check(unknown);
        Console.WriteLine("PASS The full and window history probes both exercise restored windows; restore isolates that case and a missing case fails the rerun");
    }

    private static async Task StoreAsync()
    {
        var file = Path.Combine(HarnessIsolation.DataRoot, "shell-layout-v1.json");
        var before = File.Exists(file) ? File.ReadAllText(file) : null;
        // The windows' ids are written sealed, and without a protector not at all (LocalDataHygieneChecks).
        var protector = ShellLayoutStore.Protector;
        ShellLayoutStore.Protector = new LocalDataHygieneChecks.Xor();
        try
        {
            // The main window and the conversation windows each save their part without losing the other's..
            await ShellLayoutStore.SaveAsync(new ShellLayout(ThreadWidth: 400));
            await ShellLayoutStore.SaveConversationWindowsAsync([Layout("a", 5, 6, 700, 800, maximized: true), Layout("merged:1", minimized: true)]);
            await ShellLayoutStore.SaveAsync(new ShellLayout(ThreadWidth: 420, ThreadListCollapsed: true));
            var read = ShellLayoutStore.Load();
            Check(read.ThreadWidth == 420 && read.ThreadListCollapsed);
            Check(read.ConversationWindows is { Count: 2 } windows && windows[0] == Layout("a", 5, 6, 700, 800, maximized: true) &&
                windows[1] == Layout("merged:1", minimized: true));
            Check(ShellLayoutStore.LoadConversationWindows().Count == 2);
            // Closing the last one saves an empty list, which the main window's next save keeps.
            await ShellLayoutStore.SaveConversationWindowsAsync([]);
            await ShellLayoutStore.SaveAsync(new ShellLayout(ThreadWidth: 430));
            Check(ShellLayoutStore.Load().ConversationWindows is { Count: 0 });
            Console.WriteLine("PASS The layout file keeps the conversation windows beside the main window's part");

            // A file with no conversation windows (the older shape), and one damaged by hand.
            File.WriteAllText(file, """{"Version":1,"ThreadWidth":360}""");
            Check(ShellLayoutStore.Load().ConversationWindows is null && !ShellLayoutStore.Load().ThreadListCollapsed && ShellLayoutStore.LoadConversationWindows().Count == 0);
            File.WriteAllText(file, """{"Version":1,"ThreadWidth":360,"ConversationWindows":[{"ChatId":"a","X":1,"Y":2,"Width":300,"Height":400},""" +
                """{"ChatId":"","X":0,"Y":0,"Width":300,"Height":400},{"ChatId":"b","X":0,"Y":0,"Width":0,"Height":400},""" +
                """{"ChatId":"a","X":9,"Y":9,"Width":300,"Height":400}]}""");
            var cleaned = ShellLayoutStore.Load().ConversationWindows ?? [];
            Check(cleaned.Count == 1 && cleaned[0] == Layout("a", 1, 2, 300, 400));
            File.WriteAllText(file, """{"Version":1,"ThreadWidth":360,"ConversationWindows":"not a list"}""");
            var damaged = ShellLayoutStore.Load();
            Check(damaged.ConversationWindows is null && damaged.ThreadWidth == 340 && ShellLayoutStore.LoadConversationWindows().Count == 0);
            Console.WriteLine("PASS An older layout file reopens nothing, and damaged entries are dropped");
        }
        finally
        {
            ShellLayoutStore.Protector = protector;
            if (before is null) File.Delete(file); else File.WriteAllText(file, before);
            ShellLayoutStore.Load();
        }
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Conversation window restore assertion failed at ConversationWindowRestoreChecks.cs:{line}");
    }
}
