using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;

// How a saved Messenger or Instagram session reconnects at launch, by the policy every server runs
// (MessengerRestore, InstagramRestore): how many times each service is asked, and that an answer only the user can
// change is never asked again. These are real accounts, so every extra try counts.
internal static class LaunchRestoreChecks
{
    public static async Task RunAsync()
    {
        var messengerDelay = MessengerRestore.RetryDelay;
        var instagramDelay = InstagramRestore.RetryDelay;
        MessengerRestore.RetryDelay = InstagramRestore.RetryDelay = TimeSpan.Zero;
        try
        {
            await MessengerAsync();
            await InstagramAsync();
        }
        finally { MessengerRestore.RetryDelay = messengerDelay; InstagramRestore.RetryDelay = instagramDelay; }
    }

    private static async Task MessengerAsync()
    {
        var calls = 0;
        Task<bool> Saved() => Task.FromResult(true);
        Func<Task<int>> Failing(params Exception?[] answers) => () =>
        {
            var answer = answers[Math.Min(calls++, answers.Length - 1)];
            return answer is null ? Task.FromResult(42) : Task.FromException<int>(answer);
        };

        // Nothing saved: nobody is asked.
        calls = 0;
        var skipped = await MessengerRestore.RunAsync(() => Task.FromResult(false), Failing((Exception?)null), () => false);
        Check(skipped.Skipped && calls == 0);
        // A checkpoint is Facebook's answer until the user acts: asked once, and the refusal is handed back.
        calls = 0;
        var refused = await MessengerRestore.RunAsync(Saved, Failing(new InvalidOperationException("checkpoint_required")), () => false);
        Check(calls == 1 && refused.Refusal is not null && refused.Conversations is null);
        // A network not up yet is tried again, at most three times in all.
        calls = 0;
        var late = await MessengerRestore.RunAsync(Saved, Failing(new IOException("down"), new IOException("down"), null), () => false);
        Check(calls == 3 && late.Conversations == 42);
        calls = 0;
        var thrown = false;
        try { await MessengerRestore.RunAsync(Saved, Failing(new IOException("down")), () => false); }
        catch (IOException) { thrown = true; }
        Check(thrown && calls == 3);
        // Closing stops it between tries.
        calls = 0;
        var stopped = await MessengerRestore.RunAsync(Saved, Failing(new IOException("down")), () => calls >= 1);
        Check(calls == 1 && stopped.Conversations is null && stopped.Refusal is null);
        // Signed out (or removed from the server) while it waited to try again: the retry looks again, finds none, and
        // signs nothing back in.
        calls = 0;
        var reads = 0;
        Task<bool> SignedOutAfterFirst() => Task.FromResult(reads++ == 0);
        var gone = await MessengerRestore.RunAsync(SignedOutAfterFirst, Failing(new IOException("down"), null), () => false);
        Check(calls == 1 && reads == 2 && gone is { Skipped: true, Conversations: null });
        // Signed out between the read and the connect, which finds no session under its lock: nothing to restore, and
        // not a refusal (the server would log Facebook's).
        calls = 0;
        var between = await MessengerRestore.RunAsync(Saved, Failing(new InvalidOperationException(MessengerFailure.SessionGone)), () => false);
        Check(calls == 1 && between is { Skipped: true, Refusal: null, Conversations: null });
        // The helper's missing_cookies is Facebook's session lacking a cookie it needs: a refusal, never "signed out
        // meanwhile".
        calls = 0;
        var lacking = await MessengerRestore.RunAsync(Saved, Failing(new InvalidOperationException("missing_cookies")), () => false);
        Check(calls == 1 && lacking is { Skipped: false, Conversations: null, Refusal.Message: "missing_cookies" });
        // A saved session that can't be read is no sign-out either: refused, and not tried again.
        calls = 0;
        var unusable = await MessengerRestore.RunAsync(Saved, Failing(new InvalidOperationException(MessengerFailure.SessionUnusable)), () => false);
        Check(calls == 1 && unusable is { Skipped: false, Conversations: null, Refusal.Message: MessengerFailure.SessionUnusable });
        Console.WriteLine("PASS Messenger's launch restore asks at most three times, never again after a refusal, and never with cookies kept from before a sign-out");
    }

    private static async Task InstagramAsync()
    {
        var calls = 0;
        var expected = new List<bool>();
        Func<Task<int>> Answers(params object[] answers) => () =>
        {
            var answer = answers[Math.Min(calls++, answers.Length - 1)];
            return answer is Exception failure ? Task.FromException<int>(failure) : Task.FromResult((int)answer);
        };
        Task<InstagramRestore.Outcome> Run(Func<Task<int>> resume, Func<bool>? stopped = null)
        {
            calls = 0; expected.Clear();
            return InstagramRestore.RunAsync(resume, () => "unreadable", expected.Add, stopped ?? (() => false));
        }

        var connected = await Run(Answers(12));
        Check(calls == 1 && connected.Conversations == 12 && expected.SequenceEqual([true, false]));
        // A session this user cannot read needs a fresh sign-in, not another try.
        var unreadable = await Run(Answers(-1));
        Check(calls == 1 && unreadable.Unreadable && unreadable.Conversations is null && expected.SequenceEqual([true, false]));
        // An account check: asked once. Every repeat is another connection to a flagged account.
        var checkpoint = await Run(Answers(new InvalidOperationException("checkpoint_required")));
        Check(calls == 1 && checkpoint.LastFailure is InvalidOperationException && expected.SequenceEqual([true, false]));
        // Anything else: three tries, then it stops and says what the last one answered.
        var down = await Run(Answers(new IOException("down")));
        Check(calls == 3 && down.LastFailure is IOException && down.Conversations is null && expected.SequenceEqual([true, false]));
        var late = await Run(Answers(new IOException("down"), 7));
        Check(calls == 2 && late.Conversations == 7);
        var stopped = await Run(Answers(new IOException("down")), () => calls >= 1);
        Check(calls == 1 && stopped.Conversations is null && expected.SequenceEqual([true, false]));
        Console.WriteLine("PASS Instagram's launch restore asks at most three times, never after an account check, and always ends its wait");
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Launch restore assertion failed at line {line}");
    }
}
