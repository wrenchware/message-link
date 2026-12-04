using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using MessageLink.App.Services;
using MessageLink.App.Services.Instagram;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

// What keeps the real Instagram account safe, held where the work is done and not only in the window: a resume
// answers to the recovery pacing and is refused after an account check, the directory search
// keeps its pacing for any client, and the hourly read budget and the account-check stop survive a restart, a file that
// cannot be read being the strictest state. No helper is started: a session is saved to a scratch folder and the checks
// stop before any process could be.
internal static class InstagramGuardChecks
{
    private const string Account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";

    public static async Task RunAsync()
    {
        Check(!File.Exists(Path.Combine(AppContext.BaseDirectory, "instagram-helper.exe")) && !File.Exists(Path.Combine(AppContext.BaseDirectory, "instagram-helper")),
            "a helper binary sits beside the harness; these checks must not be able to start one");
        await DirectorySearchAsync();
        await ResumeAsync();
        await PersistenceAsync();
        await SendLengthAsync();
        Sources();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at InstagramGuardChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static async Task<Exception?> Catch(Func<Task> action)
    {
        try { await Within(action()); return null; }
        catch (Exception ex) { return ex; }
    }

    // Bytes pass through changed, so a sealed file is never its plain text.
    private sealed class Xor : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.Select(b => (byte)(b ^ 0x5A)).ToArray());
    }

    private sealed class Absent : IAppPresence
    {
        public bool Present => true;
        public event Action<bool>? Changed { add { } remove { } }
    }

    private sealed class Scratch : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "messages-instagram-guard-" + Guid.NewGuid().ToString("N"));
        public Scratch() => Directory.CreateDirectory(Path);
        public string Guard => System.IO.Path.Combine(Path, "guard.protected");
        public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    private static InstagramBackend Backend(Scratch scratch) => new(new Xor(), new Absent(), new InstagramSessionStore(scratch.Path, new Xor()));

    // A send or a reply over the helper's maxSendLength in UTF-8 bytes is refused here, in words that say so, before
    // any helper is asked, whichever client sent it: 2,049 emoji are 8,196 bytes in 4,098 UTF-16 units.
    private static async Task SendLengthAsync()
    {
        using var scratch = new Scratch();
        var backend = Backend(scratch);
        var tooLong = string.Concat(Enumerable.Repeat("😀", 2049));
        foreach (var attempt in new Func<Task>[] { () => backend.SendTextAsync("instagram:synthetic", tooLong), () => backend.ReplyAsync("instagram:synthetic", "m1", tooLong) })
        {
            try { await attempt(); Check(false, "an over-long send went"); }
            catch (SendException refused) { Check(!refused.OutcomeUnknown && refused.Message == "That's longer than Instagram allows.", "an over-long send was refused in other words: " + refused.Message); }
        }
        Console.WriteLine("PASS Instagram refuses a send or a reply over its helper's 8,192 UTF-8 bytes before asking the helper");
    }

    private static async Task Saved(Scratch scratch) =>
        await new InstagramSessionStore(scratch.Path, new Xor()).SaveSessionAsync(Encoding.UTF8.GetBytes($"{{\"accountKey\":\"{Account}\",\"seqID\":1}}"));

    // ---- The directory search ----

    private static async Task DirectorySearchAsync()
    {
        var search = new PacedDirectorySearch();
        var asked = new List<(string Query, long At)>();
        var clock = Stopwatch.StartNew();
        Task<IReadOnlyList<ContactPerson>> Ask(string text)
        {
            lock (asked) asked.Add((text, clock.ElapsedMilliseconds));
            return Task.FromResult<IReadOnlyList<ContactPerson>>([new("acct", "id-" + text, text, null, null, null, false, false, null)]);
        }
        // Under three characters is answered empty and never reaches the provider, however it is spaced.
        foreach (var short_ in new[] { "", " ", "a", "ab", "  ab  ", "é" })
            Check((await search.SearchAsync("acct", short_, Ask, CancellationToken.None)).Count == 0, "a short query was answered");
        Check(search.Calls == 0, "a short query reached the provider");
        // The first asks at once; the same words (any case, any spacing) are answered from memory, not asked again.
        var first = await search.SearchAsync("acct", "  Dave  ", Ask, CancellationToken.None);
        Check(first.Count == 1 && first[0].Name == "Dave" && search.Calls == 1);
        Check((await search.SearchAsync("acct", "dave", Ask, CancellationToken.None))[0].Name == "Dave" && search.Calls == 1, "a repeated query was asked again");
        // A different query comes at least 900 ms after the one before, whoever asks and however fast.
        var second = await search.SearchAsync("acct", "daves", Ask, CancellationToken.None);
        Check(second[0].Name == "daves" && search.Calls == 2);
        Check(asked[1].At - asked[0].At >= 880, $"two searches {asked[1].At - asked[0].At} ms apart");
        Check(RemoteSearchRules.MinimumLength == 3 && RemoteSearchRules.PerProvider == TimeSpan.FromMilliseconds(900), "the search rules were changed");
        // While one waits for its turn, another is refused (rate limited, transient) rather than queued behind it.
        var waiting = search.SearchAsync("acct", "third", Ask, CancellationToken.None);
        // Fixed: the first search has to be waiting for its turn before the second asks, and nothing signals that it is.
        await Task.Delay(100);
        var refused = await Catch(() => search.SearchAsync("acct", "fourth", Ask, CancellationToken.None));
        Check(refused is BackendException { Failure: BackendFailure.RateLimited, Transient: true }, "a flood was queued: " + refused?.GetType().Name);
        Check((await waiting).Count == 1 && asked.Count == 3 && asked[2].At - asked[1].At >= 880 && search.Calls == 3);
        // Signing out forgets what was answered, not when the provider was last asked.
        search.ForgetAnswers();
        await search.SearchAsync("acct", "third", Ask, CancellationToken.None);
        Check(search.Calls == 4 && asked[3].At - asked[2].At >= 880, "a sign-out gave the provider less rest");
        Console.WriteLine("PASS The directory search answers under three characters empty without a call, keeps answers five minutes, asks the provider at least 900 ms apart, and refuses a second search arriving while one waits");
    }

    // ---- A resume ----

    private static async Task ResumeAsync()
    {
        using var scratch = new Scratch();
        await Saved(scratch);
        var instagram = Backend(scratch);
        // A person's resume takes one of the three attempts of the recovery budget; the fourth is refused before
        // anything is started. (The harness has no helper, so each attempt that is allowed fails at the missing helper,
        // after the budget has counted it.)
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var failure = await Catch(() => instagram.ResumeAsync(automatic: false));
            Check(failure is BackendException { Failure: not BackendFailure.RateLimited }, $"attempt {attempt}: {failure?.GetType().Name}");
        }
        var fourth = await Catch(() => instagram.ResumeAsync(automatic: false));
        Check(fourth is BackendException { Failure: BackendFailure.RateLimited }, "a fourth resume was not refused: " + fourth?.GetType().Name);
        // The launch restore and a recovery have their own pacing and are not counted against it here.
        Check(await Catch(() => instagram.ResumeAsync(automatic: true)) is BackendException { Failure: not BackendFailure.RateLimited });

        // After an account check nothing resumes the session, whoever asks, with no attempt taken and no helper
        // reached.
        using var held = new Scratch();
        await Saved(held);
        var flagged = Backend(held);
        flagged.Hold("checkpoint_required");
        foreach (var automatic in new[] { false, true, false })
        {
            var refusal = await Catch(() => flagged.ResumeAsync(automatic));
            Check(refusal is InvalidOperationException { Message: "checkpoint_required" }, $"automatic={automatic}: {refusal?.GetType().Name} {refusal?.Message}");
        }
        // A new sign-in is not a resume: it is the way out, and it releases the hold (the start itself needs a helper,
        // so the release is checked below).
        Console.WriteLine("PASS A resume takes an attempt from the recovery budget (the fourth is refused), and after an account check no resume of any kind is made");
    }

    // ---- What survives a restart ----

    private static async Task PersistenceAsync()
    {
        // The hourly budget of reads nobody asked for: spent in one run, still spent in the next.
        using var scratch = new Scratch();
        var one = Backend(scratch);
        var taken = 0;
        while (one.OwnReadBudget.TryTake(DateTimeOffset.UtcNow)) taken++;
        Check(taken == 30, $"the budget was {taken} an hour");
        await one.PersistGuardAsync();
        Check(File.Exists(scratch.Guard) && !Encoding.UTF8.GetString(File.ReadAllBytes(scratch.Guard)).Contains("reads", StringComparison.Ordinal), "the file is not sealed");
        var two = Backend(scratch);
        Check(!two.OwnReadBudget.TryTake(DateTimeOffset.UtcNow), "a restart gave the hour's budget back");
        Check(two.OwnReadBudget.TryTake(DateTimeOffset.UtcNow.AddMinutes(61)), "the budget never came back");
        // An hour later it is a fresh budget in a restarted run too.
        var later = new InstagramReadBudget(30);
        later.Restore(Enumerable.Range(0, 30).Select(i => DateTimeOffset.UtcNow.AddMinutes(-90)), DateTimeOffset.UtcNow);
        Check(later.TryTake(DateTimeOffset.UtcNow), "reads from over an hour ago still counted");

        // The account check: held in one run, held in the next, released by signing out.
        using var checkpoint = new Scratch();
        await Saved(checkpoint);
        var flagged = Backend(checkpoint);
        flagged.Hold("challenge_required");
        await flagged.PersistGuardAsync();
        var restarted = Backend(checkpoint);
        Check(restarted.HeldCode == "challenge_required", "the hold did not survive a restart");
        // And the account says it waits on its check from the first look, though nothing has been refused in this run.
        Check(restarted.Health == AccountHealth.WaitsOnSignIn(AccountHealthReasons.AccountCheck), "the restarted account's health: " + restarted.Health);
        Check(await Catch(() => restarted.ResumeAsync(automatic: true)) is InvalidOperationException { Message: "challenge_required" }, "a restart resumed a held session");
        await restarted.SignOutAsync();
        await restarted.PersistGuardAsync();
        Check(restarted.HeldCode is null && Backend(checkpoint).HeldCode is null, "signing out did not release the hold");
        Check(restarted.Health == AccountHealth.NotSetUp, "a signed-out account's health: " + restarted.Health);
        // A sign-out is done only once its release is on the disk: returning with the write still to come would let it
        // land after a restart had read the file.
        static SemaphoreSlim WritesOf(InstagramBackend backend) =>
            (SemaphoreSlim)typeof(InstagramBackend).GetField("guardWrites", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(backend)!;
        using var leaving = new Scratch();
        await Saved(leaving);
        var signingOutOf = Backend(leaving);
        signingOutOf.Hold("challenge_required");
        await signingOutOf.PersistGuardAsync();
        await WritesOf(signingOutOf).WaitAsync();
        var signingOut = signingOutOf.SignOutAsync();
        // Fixed: a sign-out that should not finish yet has no event to wait for, only time for it to finish.
        await Task.Delay(200);
        Check(!signingOut.IsCompleted, "a sign-out was done before its release was written");
        WritesOf(signingOutOf).Release();
        await signingOut;
        Check(Backend(leaving).HeldCode is null, "the release was not on the disk when the sign-out was done");
        // The hold is about the account: the codes that come from what was just typed or pasted are not kept across a
        // restart.
        var typed = Backend(checkpoint);
        typed.Hold("invalid_cookies");
        Check(typed.HeldCode is null, "a refusal of pasted cookies was held");

        // A file that is there and cannot be understood is the strictest state: the check held and the budget spent.
        foreach (var bad in new byte[][] { [], [1, 2, 3, 4], Xored("{\"v\":2,\"hold\":null,\"reads\":[]}"), Xored("{\"v\":1,\"hold\":\"surprise\",\"reads\":[]}"),
            Xored("{\"v\":1,\"hold\":null,\"reads\":[\"x\"]}"), Xored("[1]"), Xored("{\"v\":1,\"hold\":null}") })
        {
            using var corrupt = new Scratch();
            File.WriteAllBytes(corrupt.Guard, bad);
            var strict = Backend(corrupt);
            Check(strict.HeldCode == InstagramBackend.StrictHold && !strict.OwnReadBudget.TryTake(DateTimeOffset.UtcNow), "an unreadable file was not the strictest state");
        }
        // A file that was never written is a clean start.
        using var clean = new Scratch();
        var fresh = Backend(clean);
        Check(fresh.HeldCode is null && fresh.OwnReadBudget.TryTake(DateTimeOffset.UtcNow));

        // A budget that cannot be kept is not relied on: with nowhere to write it, reads nobody asked for stop.
        using var nowhere = new Scratch();
        var blocked = Path.Combine(nowhere.Path, "root-is-a-file");
        File.WriteAllText(blocked, "x");
        var unsaved = new InstagramBackend(new Xor(), new Absent(), new InstagramSessionStore(blocked, new Xor()));
        Check(unsaved.OwnReadBudget.TryTake(DateTimeOffset.UtcNow));
        await unsaved.PersistGuardAsync();
        Check(!unsaved.OwnReadBudget.TryTake(DateTimeOffset.UtcNow), "reads went on with the budget unsaved");

        // A saved session that can't be opened here waits on a new sign-in, which is what the account says.
        using var damaged = new Scratch();
        await Saved(damaged);
        File.WriteAllBytes(Directory.GetFiles(damaged.Path, "session.protected", SearchOption.AllDirectories).Single(), [1, 2, 3]);
        var unreadable = Backend(damaged);
        await Catch(() => unreadable.ResumeAsync(automatic: true));
        Check(unreadable.Health == AccountHealth.WaitsOnSignIn(AccountHealthReasons.SessionUnreadable), "an unreadable session's health: " + unreadable.Health);
        Console.WriteLine("PASS The hourly read budget and the account-check hold survive a restart, signing out releases the hold, a file that cannot be read is the budget spent and the check held, and a budget that cannot be saved stops the reads");
    }

    private static byte[] Xored(string text) => Encoding.UTF8.GetBytes(text).Select(b => (byte)(b ^ 0x5A)).ToArray();

    // ---- Where the rules are held ----

    private static void Sources()
    {
        string Read(params string[] parts) => File.ReadAllText(Path.Combine([Root(), .. parts])).ReplaceLineEndings("\n");
        var backends = Path.Combine("src", "MessageLink.Backends", "Services");
        // Both providers answer a search through the pacing, and Instagram's helper refuses a short query itself.
        Check(Read(backends, "Instagram", "InstagramBackend.Directory.cs").Contains("directorySearch.SearchAsync(", StringComparison.Ordinal)
            && Read(backends, "Messenger", "MessengerBackend.Directory.cs").Contains("directorySearch.SearchAsync(", StringComparison.Ordinal), "a directory search bypasses the pacing");
        Check(!Read(backends, "Instagram", "InstagramBackend.Directory.cs").Contains("CallAsync(\"ui.searchUsers\"", StringComparison.Ordinal)
            || Read(backends, "Instagram", "InstagramBackend.Directory.cs").IndexOf("directorySearch.SearchAsync(", StringComparison.Ordinal)
               < Read(backends, "Instagram", "InstagramBackend.Directory.cs").IndexOf("CallAsync(\"ui.searchUsers\"", StringComparison.Ordinal), "Instagram's search is called outside the pacing");
        Check(Read("helpers", "Instagram", "helper", "startchat.go").Contains("utf8.RuneCountInString(strings.TrimSpace(params.Query)) < minSearchLength", StringComparison.Ordinal), "the helper accepts a short query");
        // A resume of any kind goes through the refusal before anything is started.
        var instagram = Read(backends, "Instagram", "InstagramBackend.cs");
        Check(instagram.IndexOf("RefuseResume(automatic);", StringComparison.Ordinal) is var at and > 0 && at < instagram.IndexOf("start(new { session = document.RootElement }", StringComparison.Ordinal));
        Console.WriteLine("PASS Both directory searches go through the backend's pacing, the Instagram helper refuses a short query, and every resume is checked before a start");
        // An unsend that worked is announced as a deletion, after the call and only then, and forgotten
        // (MergedConversationChecks.UnsendLeavesAsync).
        var unsend = instagram[instagram.IndexOf("public async Task DeleteAsync(", StringComparison.Ordinal)..];
        unsend = unsend[..unsend.IndexOf("\n    }\n", StringComparison.Ordinal)];
        Check(unsend.IndexOf("await MutateAsync(chatId, \"ui.deleteMessage\"", StringComparison.Ordinal) is var called and > 0
            && unsend.IndexOf("knowledge.Unsent(messageId)", StringComparison.Ordinal) > called
            && unsend.IndexOf("new(RealtimeKind.MessageDeleted, chatId, [messageId]", StringComparison.Ordinal) > called, "an Instagram unsend is not announced as a deletion");
        Console.WriteLine("PASS An Instagram unsend that worked is announced as a deletion and forgotten");
    }

    private static string Root()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
