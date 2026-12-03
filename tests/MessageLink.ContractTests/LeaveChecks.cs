using System.Text.RegularExpressions;
using MessageLink.Presentation.Services;

// "Is the app free to leave?": one snapshot (LeaveFacts) and one rule (LeavePolicy) for every way of leaving, and one
// dialog at a time across every window (DialogGate). The rule is a table over every way and every fact; the Windows
// half (reading the facts, asking the questions) is WinUI, held here by its source.
internal static class LeaveChecks
{
    private static readonly TimeSpan Hidden = TimeSpan.FromMinutes(10);
    private static LeaveFacts Idle => LeaveFacts.Quiet(TimeSpan.FromMinutes(30));

    public static Task RunAsync()
    {
        Table();
        Answered();
        Gate();
        Source();
        return Task.CompletedTask;
    }

    private static void Table()
    {
        LeaveWay[] ways = [LeaveWay.Quit, LeaveWay.ToolQuit, LeaveWay.RestartToUpdate, LeaveWay.Update];
        // One fact at a time, and what each way says: quit, tool, Restart to update, the update's schedule.
        (string Fact, LeaveFacts Now, string?[] Says)[] rows =
        [
            ("nothing", Idle, [null, null, null, null]),
            ("shutting down", Idle with { ShuttingDown = true, Sending = true }, ["shutting_down", "shutting_down", "shutting_down", "shutting_down"]),
            ("busy", Idle with { Busy = true }, ["busy", "busy", "busy", "busy"]),
            ("notification", Idle with { HandlingNotification = true }, ["notification", "busy", "busy", "busy"]),
            // The photo viewer keeps only an update waiting: a person is looking at it, and can leave it themselves.
            ("photo", Idle with { PhotoOpen = true }, [null, null, "photo", "photo"]),
            // Unattended leaving waits for a sign-in and a change on its way; a person is asked about a change, and
            // leaves a sign-in as they choose.
            ("signing in", Idle with { SigningIn = true }, [null, "signing_in", "signing_in", "signing_in"]),
            ("changing", Idle with { Changing = true }, ["changing", "changing", "changing", "changing"]),
            // A send the outbox has not settled: the person's drafts question covers it ("may still arrive").
            ("sending", Idle with { Sending = true }, ["unsaved", "sending", "sending", "sending"]),
            // Held in its Undo wait: a person's quit returns it to its draft first (ReturnsHeldSends); nothing else
            // does.
            ("holding", Idle with { Holding = true }, [null, "sending", "sending", "sending"]),
            ("unsaved", Idle with { UnsavedDrafts = true }, ["unsaved", "unsaved", "unsaved", "unsaved"]),
            ("window shown", Idle with { WindowShown = true, HiddenFor = TimeSpan.Zero }, [null, null, null, "window_shown"]),
            ("hidden recently", Idle with { HiddenFor = TimeSpan.FromMinutes(9) }, [null, null, null, "hidden_recently"]),
        ];
        foreach (var (fact, now, says) in rows)
            for (var way = 0; way < ways.Length; way++)
                Check(LeavePolicy.Blocker(now, ways[way], Hidden) == says[way], $"{fact} for {ways[way].Name} said {LeavePolicy.Blocker(now, ways[way], Hidden) ?? "nothing"}");
        // Only a person's leaving asks, and only about what it may go ahead past.
        Check(ways.Count(way => way.PersonAnswers) == 1 && LeaveWay.Quit.PersonAnswers && LeaveWay.Quit.ReturnsHeldSends &&
            ways.Count(way => way.ReturnsHeldSends) == 1 && ways.Count(way => way.WaitsForTray) == 1 && LeaveWay.Update.WaitsForTray, "the ways' flags moved");
        Check(LeavePolicy.Asks("changing") && LeavePolicy.Asks("unsaved") &&
            !LeavePolicy.Asks("busy") && !LeavePolicy.Asks("notification") && !LeavePolicy.Asks("shutting_down"), "the asked words moved");
        // What matters most is named first: a send outranks a draft, a window and everything else unattended.
        Check(LeavePolicy.Blocker(Idle with { WindowShown = true, Sending = true, UnsavedDrafts = true, Busy = true }, LeaveWay.Update, Hidden) == "sending");
        Check(LeavePolicy.Blocker(Idle with { Busy = true, Changing = true }, LeaveWay.Quit) == "busy");
        // The update's own entry point says the same as the rule it asks.
        Check(StoreUpdatePolicy.Blocker(Idle with { PhotoOpen = true }, byPerson: true, Hidden) == "photo" &&
            StoreUpdatePolicy.Blocker(Idle with { WindowShown = true }, byPerson: true, Hidden) is null &&
            StoreUpdatePolicy.Blocker(Idle with { WindowShown = true }, byPerson: false, Hidden) == "window_shown");
        Check(StoreUpdatePolicy.Explain("photo") == StoreUpdatePolicy.Explain("busy") && StoreUpdatePolicy.Explain("changing") != StoreUpdatePolicy.Explain("sending"));
        Console.WriteLine("PASS Leaving: one rule for the tray's Quit, closing, a restart, a tool's quit and an update, over every fact");
    }

    // A person's leaving asks each question once, in order, and goes ahead when every one is answered.
    private static void Answered()
    {
        var all = Idle with { Changing = true, UnsavedDrafts = true, Sending = true, SigningIn = true, PhotoOpen = true };
        var answered = new List<string>();
        var asked = new List<string>();
        while (LeavePolicy.Blocker(all, LeaveWay.Quit, answered: answered) is { } reason)
        {
            Check(LeavePolicy.Asks(reason) && asked.Count < 5, $"asked {reason}");
            asked.Add(reason);
            answered.Add(reason);
        }
        Check(asked.SequenceEqual(["changing", "unsaved"]), string.Join(",", asked));
        // An answer is never taken for anything that refuses: a dialog opened meanwhile still keeps the app open.
        Check(LeavePolicy.Blocker(all with { Busy = true }, LeaveWay.Quit, answered: answered) == "busy");
        // And unattended leaving takes no answers.
        Check(LeavePolicy.Blocker(Idle with { Changing = true }, LeaveWay.ToolQuit, answered: ["changing"]) == "changing");
        Console.WriteLine("PASS Leaving: a person is asked about a change on its way and unsaved messages, once each and in that order");
    }

    private static void Gate()
    {
        var gate = new DialogGate();
        var changes = new List<bool>();
        gate.Changed += changes.Add;
        object main = "main", view = "view";
        var first = gate.TryTake(main);
        Check(first is not null && gate.IsHeld && gate.IsHeldBy(main) && !gate.IsHeldBy(view));
        // One at a time: a second, from anywhere, gets nothing to show.
        Check(gate.TryTake(view) is null && gate.TryTake(main) is null);
        first!.Dispose();
        Check(!gate.IsHeld && changes.SequenceEqual([true, false]));
        // A lease disposed again, after the next one was taken, releases nothing it does not hold.
        var second = gate.TryTake(view);
        first.Dispose();
        Check(gate.IsHeldBy(view) && changes.Count == 3);
        // A dialog that throws still lets the next one open.
        try { using var lease = gate.TryTake(main); throw new InvalidOperationException(); } catch (InvalidOperationException) { }
        Check(gate.IsHeldBy(view));
        second!.Dispose();
        try { using var lease = gate.TryTake(main); throw new InvalidOperationException(); } catch (InvalidOperationException) { }
        Check(!gate.IsHeld && changes.SequenceEqual([true, false, true, false, true, false]));
        Console.WriteLine("PASS Dialogs: one at a time across every window, released by its lease whatever happens");
    }

    // The Windows half: every way of leaving asks the rule, the facts are read in one place, and every dialog takes the
    // lease.
    private static void Source()
    {
        var root = RepositoryRoot();
        var app = Path.Combine(root, "src", "MessageLink.App");
        string Read(string file) => File.ReadAllText(Path.Combine(app, file));
        var files = new[] { app, Path.Combine(root, "src", "MessageLink.Client") }.SelectMany(folder => Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToDictionary(file => Path.GetRelativePath(app, file), File.ReadAllText);
        // The busy list is written once, in the snapshot.
        foreach (var (file, text) in files)
        {
            if (file != "MainWindow.Leaving.cs")
                Check(!text.Contains("Transfers.IsBusy || conversationWindows.IsBusy", StringComparison.Ordinal), $"{file} writes out the busy check");
            // No dialog flag set by hand: every dialog takes the lease.
            Check(!Regex.IsMatch(text, @"\bdialogOpen\s*=\s*(true|false)") && !text.Contains("EndDialog()", StringComparison.Ordinal), $"{file} sets a dialog flag by hand");
        }
        var leaving = Read("MainWindow.Leaving.cs");
        Check(leaving.Contains("LeavePolicy.Blocker(ReadLeaveFacts(), LeaveWay.Quit, answered: answered)", StringComparison.Ordinal) &&
            leaving.Contains("var gate = Dialogs;", StringComparison.Ordinal) && leaving.Contains("gate.Changed += busy;", StringComparison.Ordinal) && leaving.Contains("Closed += (_, _) => gate.Changed -= busy;", StringComparison.Ordinal) && leaving.Contains("var busy = AppBusy.Shared.Set;", StringComparison.Ordinal));
        var tray = Read("MainWindow.Tray.cs");
        Check(tray.Contains("await ReadyToLeaveAsync(stopServer ? TrayMenuModel.QuitBothText : TrayMenuModel.QuitText(ProtocolMode.Current.OwnServer), _ => BringToFront())", StringComparison.Ordinal) &&
            Regex.Matches(tray, @"LeavePolicy\.Blocker\([^;]*LeaveWay\.ToolQuit\)").Count == 2);
        var window = Read("MainWindow.xaml.cs");
        Check(window.Contains("LeavePolicy.Blocker(ReadLeaveFacts(), LeaveWay.Quit)", StringComparison.Ordinal) &&
            window.Contains("await ReadyToLeaveAsync(CloseAction, _ => { })", StringComparison.Ordinal));
        Check(Read("MainWindow.Server.cs").Contains("return await ReadyToLeaveAsync(\"Quit Message Link\", _ => ShowActionNotice(ServerWords.Busy));", StringComparison.Ordinal));
        var updates = Read("App.StoreUpdates.cs");
        Check(updates.Contains("now = window?.ReadLeaveFacts();", StringComparison.Ordinal) && updates.Contains("window?.ReadLeaveFacts() is { } now", StringComparison.Ordinal));
        // The pages hold the lease until they end, released in a finally; the gallery's lease is the one a photo opens
        // over.
        var setup = Read("MainWindow.Setup.cs");
        var end = setup[setup.IndexOf("private async Task EndSetupAsync(", StringComparison.Ordinal)..];
        Check(Regex.IsMatch(end, @"finally\s*\{\s*Root\.Children\.Remove\(view\);\s*setupLease\?\.Dispose\(\);"));
        Check(Read("MainWindow.Media.cs").Contains("Dialogs.IsHeld && !Dialogs.IsHeldBy(GalleryDialog)", StringComparison.Ordinal) &&
            Read("MainWindow.PhotoGallery.cs").Contains("Dialogs.TryTake(GalleryDialog)", StringComparison.Ordinal));
        // The merged photo holds the lease from its check, across the tiles' loading, to the dialog's close.
        var merged = Read("MainWindow.MergedPhoto.cs");
        var take = merged.IndexOf("using var lease = Dialogs.TryTake(this);", StringComparison.Ordinal);
        Check(take > 0 && take < merged.IndexOf("await TileAsync(", StringComparison.Ordinal) && !merged.Contains("if (closed || dialogOpen) return;", StringComparison.Ordinal));
        Console.WriteLine("PASS Leaving: every way of leaving asks the one rule over the one snapshot, and every dialog takes the lease");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool condition, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Leaving regression at LeaveChecks.cs:{line}{(what is null ? "" : ": " + what)}"); }
}
