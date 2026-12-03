using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.App.Services.Instagram;

// Instagram's own diagnostic log: that it is its own file beside the other services', starts each run afresh keeping
// the one before, answers to the diagnostics switch, is listed in the viewer, and that every line built from something
// that did not originate in the app — a conversation id, a folder, a helper's standard error, an exception — comes out
// as fixed words and one-way tags. The ids and names below are synthetic.
internal static class InstagramLogChecks
{
    private const string Account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
    private const string Thread = "340282366920938463463374607431768211455";

    public static Task RunAsync()
    {
        Listed();
        OwnFile();
        Switch();
        Reserve();
        Privacy();
        Moved();
        return Task.CompletedTask;
    }

    private static void Listed()
    {
        var sources = DiagnosticLogs.Sources;
        Check(InstagramLog.FilePath == Path.Combine(AppPaths.DataRoot, "Instagram", "app.log"));
        Check(sources.Single(source => source.Name == "Instagram").Path == InstagramLog.FilePath);
        Check(sources.Single(source => source.Name == "Instagram · previous run").Path == LogRotation.PreviousPath(InstagramLog.FilePath));
        // Beside the other services' own logs, in the order the viewer lists them: this run's, then the previous runs.
        var names = sources.Select(source => source.Name).ToList();
        Check(names.IndexOf("Instagram") < names.IndexOf("Message Link · previous run") && names.IndexOf("Instagram · previous run") > names.IndexOf("Message Link · previous run"));
        Console.WriteLine("PASS Instagram's log is listed in the diagnostic log viewer, this run's and the one before");
    }

    private static void OwnFile()
    {
        // Only against the harness's scratch data folder: this writes the log for real.
        if (!AppPaths.IsIsolated) { Console.WriteLine("SKIP Instagram's log writes its own file (set MESSAGELINK_DATA_ROOT)"); return; }
        var file = InstagramLog.FilePath;
        var previous = LogRotation.PreviousPath(file);
        // A run that has not written yet opens the log on its first line, which is when an earlier run's is set aside.
        var fresh = !File.Exists(file);
        if (fresh)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "synthetic earlier run\n");
        }
        var marker = "instagram contract line " + Guid.NewGuid().ToString("N");
        InstagramLog.Write(marker);
        InstagramLog.Flush();
        AppLog.Flush();
        var lines = File.ReadAllLines(file);
        Check(lines.Length > 0 && lines[0].EndsWith(" app started", StringComparison.Ordinal));
        Check(lines.Any(line => line.EndsWith(" " + marker, StringComparison.Ordinal)));
        // Its own file and not the application's.
        Check(!File.Exists(AppLog.FilePath) || !File.ReadAllText(AppLog.FilePath).Contains(marker, StringComparison.Ordinal));
        Console.WriteLine("PASS Instagram's log writes its own file under the Instagram folder, not the application's log");
        if (!fresh) { Console.WriteLine("SKIP Instagram's log keeps the run before it (the log was opened earlier in this run)"); return; }
        Check(File.ReadAllText(previous) == "synthetic earlier run\n" && !File.ReadAllText(file).Contains("synthetic earlier run", StringComparison.Ordinal));
        Console.WriteLine("PASS Instagram's log starts each run afresh and keeps the one before it beside it");
    }

    private static void Switch()
    {
        if (!AppPaths.IsIsolated) { Console.WriteLine("SKIP Instagram's log obeys the diagnostics switch (set MESSAGELINK_DATA_ROOT)"); return; }
        var recording = Diagnostics.Recording;
        try
        {
            var off = "instagram contract off " + Guid.NewGuid().ToString("N");
            Diagnostics.Recording = false;
            InstagramLog.Write(off);
            InstagramLog.Flush();
            Check(!File.ReadAllText(InstagramLog.FilePath).Contains(off, StringComparison.Ordinal));
            var on = "instagram contract on " + Guid.NewGuid().ToString("N");
            Diagnostics.Recording = true;
            InstagramLog.Write(on);
            // No wait: Flush writes what is queued on this thread, the way a process about to end relies on.
            InstagramLog.Flush();
            var text = File.ReadAllText(InstagramLog.FilePath);
            Check(text.Contains(on, StringComparison.Ordinal) && !text.Contains(off, StringComparison.Ordinal));
        }
        finally { Diagnostics.Recording = recording; }
        Console.WriteLine("PASS Instagram's log writes nothing while diagnostics are off, and resumes when they are on");
    }

    private static void Reserve()
    {
        // What happened to the connection keeps a reserve past the cap; what it carried does not.
        foreach (var line in new[]
        {
            "instagram connect resumed=True hello_ms=1 login_ms=1 connect_ms=1 chats_ms=1 total_ms=4",
            "instagram connect resnapshot=reload_failed", "instagram connection phase=restore code=checkpoint_required",
            "instagram restore gave_up attempts=3", "instagram helper stopped after 5s ready=True how=exited said=none recover=yes",
            "instagram helper recovery gave_up attempts=3 code=budget_spent", "instagram poll stopped code=checkpoint_required",
            "instagram realtime state=disconnected", "instagram session not saved after=close",
        })
            Check(InstagramLog.Reserved(line));
        foreach (var line in new[]
        {
            "instagram history returned=20 older=False positions=0 withReaders=0 chat=abc123", "instagram receipts moved=1 redrawn=0 announced=0",
            "instagram requests polls=45 index=0 mailbox=45 pages=45 threads=0 messages=0 mutations=0 directory=0 media=0 failures=0 cancelled=0",
            "instagram typing in=0 out=0 unplaced=0 failed=0 skipped=0 reopened=0 reconnects=0 ttl=0", "instagram poll failing code=helper_failed consecutive=1 next=40s",
            "instagram realtime frames_first_minute=3", "instagram arrivals announced=1 complete=1",
        })
            Check(!InstagramLog.Reserved(line));
        Console.WriteLine("PASS Instagram's connection lines keep a reserve past the log's cap, and its traffic lines do not");
    }

    private static void Privacy()
    {
        var identity = new InstagramIdentity(Account);
        var chat = identity.Chat(Thread);
        // A conversation is six hex characters, the same from the app's id or Instagram's own, and neither id survives.
        var tag = InstagramLog.Tag(chat);
        Check(tag.Length == 6 && tag.All(Uri.IsHexDigit) && tag == InstagramLog.Tag(Thread) && tag != InstagramLog.Tag(identity.Chat(Thread + "1")));
        Check(InstagramLog.Tag(null) == "none" && InstagramLog.Tag("") == "none");

        var lines = new[]
        {
            InstagramLog.History(chat, 20, true, 3, 2),
            InstagramLog.MarkRead(Thread, true, false, "message"),
            InstagramLog.MarkReadSkipped(Thread, "spam"),
            InstagramLog.ArrivalResolved(chat, "list"),
            InstagramLog.Send(chat, 12, false, 340),
            InstagramLog.Send(Thread, 5, true, null),
            InstagramLog.MarkRead(Thread, true, true, "message", 640),
            InstagramLog.MarkReadFailed(Thread, "rate_limited"),
            InstagramLog.MarkReadFailed(chat, "Some exception text: " + Thread),
            InstagramLog.MarkRead(Thread, true, true, "message", 0, 456154),
        };
        Check(lines[0] == $"instagram history returned=20 older=True positions=3 withReaders=2 chat={tag}");
        Check(lines[1] == $"instagram markread validated=True answered=False at=message chat={tag}");
        Check(lines[2] == $"instagram markread skipped folder=spam chat={tag}");
        Check(lines[3] == $"instagram arrival resolved from=list chat={tag}");
        // The send line's typing measurement (TypingPings): a duration, or none when no typing went out first.
        Check(lines[4] == $"instagram send length=12 reply=False since_typing_ms=340 chat={tag}");
        Check(lines[5] == $"instagram send length=5 reply=True since_typing_ms=none chat={tag}");
        // How far Instagram's recorded watermark falls short of the thread's activity, and a read it did not take, by
        // fixed word only.
        Check(lines[6] == $"instagram markread validated=True answered=True at=message short_ms=640 chat={tag}");
        Check(lines[7] == $"instagram markread failed reason=rate_limited chat={tag}");
        Check(lines[8] == $"instagram markread failed reason=other chat={tag}");
        // A read carried past the hidden notices after its message says how far.
        Check(lines[9] == $"instagram markread validated=True answered=True at=message short_ms=0 lifted_ms=456154 chat={tag}");
        foreach (var line in lines)
            Check(!line.Contains(Thread, StringComparison.Ordinal) && !line.Contains(Account[..12], StringComparison.Ordinal)
                && !line.Contains("instagram:", StringComparison.Ordinal) && !line.Contains(chat.Split(':')[^1], StringComparison.Ordinal));

        // A helper's standard error is runtime output that can quote anything: only which kind of ending it was is
        // kept.
        Check(InstagramLog.HelperStopped(TimeSpan.FromSeconds(95.7), true, "exit 2: panic: synthetic.person token=synthetic-cookie-value", null)
            == "instagram helper stopped after 95s ready=True how=exited said=panic recover=yes");
        Check(InstagramLog.HelperStopped(TimeSpan.Zero, false, null, "never_ready") == "instagram helper stopped after 0s ready=False how=unknown said=none recover=never_ready");
        // An exception's message is never written: an unknown one is one word, a known helper code passes as itself.
        Check(InstagramLog.Connection("restore", InstagramConnectionFailure.Code(new InvalidOperationException("synthetic.person needs a check")))
            == "instagram connection phase=restore code=unknown_helper_error");
        Check(InstagramLog.Connection("manual", InstagramConnectionFailure.Code(new InvalidOperationException("checkpoint_required")))
            == "instagram connection phase=manual code=checkpoint_required");
        Check(InstagramLog.Connection("restore", InstagramConnectionFailure.Code(new HttpRequestException("synthetic.person")))
            == "instagram connection phase=restore code=HttpRequestException");
        Check(InstagramLog.Connection("restore", "saved_session_unreadable") == "instagram connection phase=restore code=saved_session_unreadable");
        // And if a future caller hands one of them something that is not a fixed word, it is written as one.
        Check(InstagramLog.Connection("synthetic person", "code=secret value") == "instagram connection phase=other code=other");
        Check(InstagramLog.MarkReadSkipped(Thread, "Synthetic Person's folder").Contains(" folder=other ", StringComparison.Ordinal));
        Check(InstagramLog.ArrivalResolved(chat, "synthetic.person").Contains(" from=other ", StringComparison.Ordinal));
        Check(InstagramLog.MarkRead(chat, false, false, "a@b").Contains(" at=other ", StringComparison.Ordinal));
        Check(InstagramLog.HelperStopped(TimeSpan.Zero, true, "", "synthetic person").EndsWith(" recover=other", StringComparison.Ordinal));
        Console.WriteLine("PASS Instagram's log lines carry conversations as one-way tags and helper output, folders and failures as fixed words");
    }

    // Every Instagram line the app writes goes to Instagram's log, so none can be left behind in the application's
    // where nobody looking at Instagram would read it.
    private static void Moved()
    {
        var root = RepositoryRoot();
        var app = Path.Combine(root, "src", "MessageLink.App");
        var stray = new Regex("AppLog\\.Write(Now)?\\(\\$?\"instagram ", RegexOptions.CultureInvariant);
        foreach (var file in new[] { app, Path.Combine(root, "src", "MessageLink.Client"), Path.Combine(root, "src", "MessageLink.Backends") }.SelectMany(folder => Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            var text = File.ReadAllText(file);
            Check(!stray.IsMatch(text));
            if (file.Contains(Path.Combine("Services", "Instagram"), StringComparison.OrdinalIgnoreCase)) Check(!text.Contains("AppLog.", StringComparison.Ordinal));
        }
        // The local archive's lines are all about Instagram conversations, and they reach a log through this event.
        var mute = File.ReadAllText(Path.Combine(app, "MainWindow.TimedMute.cs"));
        Check(mute.Contains("Action<string> log = Services.Instagram.InstagramLog.Write;", StringComparison.Ordinal));
        // Written out at the end of a run with the other logs.
        Check(File.ReadAllText(Path.Combine(app, "App.Lifecycle.cs")).Contains("InstagramLog.Flush();", StringComparison.Ordinal));
        Console.WriteLine("PASS No Instagram line is written to the application's log, and Instagram's log is flushed with the others");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Instagram log assertion failed at line {line}"); }
}
