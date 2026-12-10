using System.Runtime.CompilerServices;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// The conversations at the top of the list kept ready before they are opened (KeepAhead), through its own interface over
// thread copies a check holds by hand: the top ten rows as the list shows them, pins included and a merge as its members;
// a copy already current skipped; a refused one left until the next reconnect; a newcomer to the top asked; one at a time
// with a pause after each; nothing more once a server is too old; and stopping on cancel. Nothing here reaches a server.
internal static class KeepAheadChecks
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await TopOfTheListAsync();
        await RefusedAndNewcomerAsync();
        await PacedAsync();
        await TooOldAsync();
        await WakesAsync();
    }

    // The list's first ten rows in the order it shows them: two pinned rows of last week stay first, the eleventh row is
    // left out, and a merge reads its members (not its call record). A copy already current is not asked; a kept one is
    // current after. The log line carries counts only.
    private static async Task TopOfTheListAsync()
    {
        var rows = new List<ChatSummary> { Chat("pin-1", Now.AddDays(-7)) with { IsPinned = true }, Chat("pin-2", Now.AddDays(-6)) with { IsPinned = true } };
        rows.AddRange(Enumerable.Range(0, 7).Select(index => Chat("c" + index, Now.AddMinutes(-index))));
        rows.Add(Chat("merged:m", Now.AddMinutes(-8)));
        rows.Add(Chat("eleventh", Now.AddMinutes(1)));
        var copies = new HeldCopies();
        copies.Hold("c1", [], fresh: true);
        copies.Hold("c2", [], fresh: false);
        var lines = new List<string>();
        var ahead = new KeepAhead(_ => Task.FromResult<IReadOnlyList<ChatSummary>>(rows), copies,
            members: chat => chat.Id == "merged:m" ? ["m-text", "m-voice"] : [chat.Id], log: lines.Add, limits: new(PaceSeconds: 0));
        var pass = await ahead.RunPassAsync(CancellationToken.None);
        Check(copies.AskedAhead.SequenceEqual(["pin-1", "pin-2", "c0", "c2", "c3", "c4", "c5", "c6", "m-text", "m-voice"]),
            "the top ten as shown, pins first, a merge as its members, the current one skipped: " + string.Join(",", copies.AskedAhead));
        Check(pass is { Wanted: 10, Kept: 10, Refused: 0 } && copies.Copy("pin-1") is { Fresh: true });
        Check(lines.SingleOrDefault() is { } line && line.StartsWith("history ahead wanted=10 kept=10 refused=0 ms=", StringComparison.Ordinal), "the counts line");
        var again = await ahead.RunPassAsync(CancellationToken.None);
        Check(again.Wanted == 0 && copies.AskedAhead.Count == 10 && lines.Count == 1, "a pass with every copy current asks nothing and logs nothing");
        Console.WriteLine("PASS Keep ahead: the top ten rows as the list shows them, pins included, a merge as its members, and none already current");
    }

    // A conversation the server does not hold is refused, then left alone until a reconnect; one that moves into the top
    // ten is asked on the next pass, alone.
    private static async Task RefusedAndNewcomerAsync()
    {
        var rows = Enumerable.Range(0, 10).Select(index => Chat("c" + index, Now.AddMinutes(-index))).ToList();
        var copies = new HeldCopies { AheadAnswer = id => id == "c3" ? ReadAhead.Refused : ReadAhead.Kept };
        var ahead = new KeepAhead(_ => Task.FromResult<IReadOnlyList<ChatSummary>>([.. rows]), copies, limits: new(PaceSeconds: 0));
        var first = await ahead.RunPassAsync(CancellationToken.None);
        Check(first is { Wanted: 10, Kept: 9, Refused: 1 } && copies.Copy("c3") is null, "the refused copy is left as it was");

        rows.Insert(0, Chat("newcomer", Now.AddMinutes(1)));
        copies.AskedAhead.Clear();
        var second = await ahead.RunPassAsync(CancellationToken.None);
        Check(copies.AskedAhead.SequenceEqual(["newcomer"]) && second is { Wanted: 1, Kept: 1 }, "only the newcomer: " + string.Join(",", copies.AskedAhead));

        // A reconnect leaves every copy not current, as ThreadCopies does, and the server may hold the refused one now.
        foreach (var row in rows.Take(10)) copies.Hold(row.Id, [], fresh: false);
        copies.AheadAnswer = _ => ReadAhead.Kept;
        copies.AskedAhead.Clear();
        ahead.Wake(reconnect: true);
        var third = await ahead.RunPassAsync(CancellationToken.None);
        Check(third is { Wanted: 10, Kept: 10 } && copies.AskedAhead.Contains("c3"), "after a reconnect every one is asked again, the refused one too");

        // One refused leaves the top and comes back once the server holds it: it is a newcomer again.
        var c6 = rows.Single(row => row.Id == "c6");
        copies.Hold("c6", [], fresh: false);
        copies.AheadAnswer = id => id == "c6" ? ReadAhead.Refused : ReadAhead.Kept;
        Check(await ahead.RunPassAsync(CancellationToken.None) is { Refused: 1 }, "refused");
        rows.Remove(c6);
        await ahead.RunPassAsync(CancellationToken.None);
        rows.Insert(0, c6);
        copies.AheadAnswer = _ => ReadAhead.Kept;
        copies.AskedAhead.Clear();
        var back = await ahead.RunPassAsync(CancellationToken.None);
        Check(copies.AskedAhead.SequenceEqual(["c6"]) && back is { Kept: 1 }, "back at the top, it is asked again: " + string.Join(",", copies.AskedAhead));
        Console.WriteLine("PASS Keep ahead: a refused conversation waits for the next reconnect, and a newcomer to the top is asked alone");
    }

    // One request at a time, with the pause after each; cancelling stops it mid-pass.
    private static async Task PacedAsync()
    {
        var rows = Enumerable.Range(0, 10).Select(index => Chat("c" + index, Now.AddMinutes(-index))).ToList();
        var copies = new HeldCopies();
        var clock = new ManualClock { Timers = ClockTimers.AtOnce };
        var ahead = new KeepAhead(_ => Task.FromResult<IReadOnlyList<ChatSummary>>(rows), copies, clock: clock, limits: new(PaceSeconds: 0.5));
        await ahead.RunPassAsync(CancellationToken.None);
        Check(clock.Elapsed == TimeSpan.FromSeconds(5), $"ten requests, half a second after each ({clock.Elapsed})");

        foreach (var row in rows) copies.Hold(row.Id, [], fresh: false);
        copies.AskedAhead.Clear();
        copies.AheadHold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var running = ahead.RunPassAsync(cancel.Token);
        await Until(() => { lock (copies) return copies.AskedAhead.Count == 1; });
        await Task.Delay(50);
        Check(copies.AskedAhead.Count == 1, "the second waits for the first");
        cancel.Cancel();
        var stopped = false;
        try { await running.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { stopped = true; }
        Check(stopped && copies.AskedAhead.Count == 1, "cancel stops the pass");

        var run = ahead.RunAsync(TimeSpan.FromMinutes(1), cancel.Token);
        Check(await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5))) == run && run.IsCompletedSuccessfully, "a cancelled run ends quietly");
        Console.WriteLine("PASS Keep ahead: one request at a time with a pause after each, and cancel stops it");
    }

    // A server below 34 answers nothing ahead: the pass stops at the first, asks nothing more and says nothing.
    private static async Task TooOldAsync()
    {
        var rows = Enumerable.Range(0, 10).Select(index => Chat("c" + index, Now.AddMinutes(-index))).ToList();
        var copies = new HeldCopies { AheadAnswer = _ => ReadAhead.NotSupported };
        var lines = new List<string>();
        var ahead = new KeepAhead(_ => Task.FromResult<IReadOnlyList<ChatSummary>>(rows), copies, log: lines.Add, limits: new(PaceSeconds: 0));
        var pass = await ahead.RunPassAsync(CancellationToken.None);
        Check(copies.AskedAhead.Count == 1 && pass.Wanted == 0 && lines.Count == 0, "nothing past the first, and nothing logged");
        Console.WriteLine("PASS Keep ahead: a server too old to read ahead is asked nothing more");
    }

    // The run: a first pass after the settle, then one after a wake, a burst of wakes making one.
    private static async Task WakesAsync()
    {
        var rows = new List<ChatSummary> { Chat("a", Now) };
        var listings = 0;
        var copies = new HeldCopies();
        var ahead = new KeepAhead(_ => { Interlocked.Increment(ref listings); lock (rows) return Task.FromResult<IReadOnlyList<ChatSummary>>([.. rows]); }, copies,
            limits: new(PaceSeconds: 0, QuietSeconds: 0.2));
        using var cancel = new CancellationTokenSource();
        // Woken before the first pass: that pass answers it.
        ahead.Wake(reconnect: true);
        var run = ahead.RunAsync(TimeSpan.Zero, cancel.Token);
        await Until(() => { lock (copies) return copies.AskedAhead.Count == 1; });
        await Task.Delay(400);
        Check(Volatile.Read(ref listings) == 1, $"one pass for the start and the wake before it ({listings})");

        lock (rows) rows.Insert(0, Chat("b", Now.AddMinutes(1)));
        for (var i = 0; i < 5; i++) ahead.Wake();
        await Until(() => { lock (copies) return copies.AskedAhead.Count == 2; });
        await Task.Delay(400);
        Check(Volatile.Read(ref listings) == 2 && copies.AskedAhead[1] == "b", $"a burst of wakes makes one pass, which asks the newcomer ({listings})");
        cancel.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Console.WriteLine("PASS Keep ahead: a pass after the start settles, then one for each burst of wakes");
    }

    private static async Task Until(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!done())
        {
            if (DateTime.UtcNow > deadline) throw new Exception("Keep ahead: timed out waiting");
            await Task.Delay(10);
        }
    }

    private static ChatSummary Chat(string id, DateTimeOffset at) => new(id, "account", "Synthetic", "Network", "single", at, 0,
        false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 1);

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Keep ahead assertion failed at KeepAheadChecks.cs:{line}{(what is null ? "" : ": " + what)}");
    }
}
