using System.Security.Cryptography;
using System.Text;
using MessageLink.App.Services.Instagram;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.App.Services.Helpers;
using MessageLink.Storage;

// How Instagram comes back: what a failed connection is called and whether it is asked again, what a refused action
// says about whether it happened, when a stopped helper is started again, and why a saved session could not be used.
// Each case is built so that only the rule under test can give its answer.
internal static class InstagramRestoreChecks
{
    private const string Account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
    private const string Other = "0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0";

    public static async Task RunAsync()
    {
        ConnectionFailures();
        Refusals();
        HelperExits();
        await SavedSessionProblems();
        await SavedListBesideConnect();
        await BackToBackChatReadsDeduplicate();
        AccountPort();
    }

    // The window reaches the account through IInstagramAccount, whose restore (LaunchRestoreChecks) says a failure back as
    // a sentence rather than as an exception.
    private static void AccountPort()
    {
        Check(Source("src/MessageLink.Backends/Services/Instagram/InstagramAccountLifecycle.cs").Contains("InstagramBackend.AnySavedSession", StringComparison.Ordinal));
        // The sentence is the one Connect shows: a backend failure's own message, otherwise the code's sentence.
        Check(InstagramConnectionFailure.SentenceFor(new BackendException(BackendFailure.Unavailable, $"The Instagram helper is not installed."))
            == "The Instagram helper is not installed.");
        Check(InstagramConnectionFailure.SentenceFor(Helper("checkpoint_required")) == InstagramConnectionFailure.Sentence("checkpoint_required"));
        Check(InstagramConnectionFailure.SentenceFor(Helper("invalid_cookies"), true) == InstagramConnectionFailure.Sentence("invalid_cookies", true));
        Check(InstagramConnectionFailure.SentenceFor(new IOException("private text")) == InstagramConnectionFailure.Sentence("IOException"));
        Check(Source("src/MessageLink.Backends/Services/BackendServices.cs").Contains("AddSingleton<IInstagramAccount, InstagramAccountLifecycle>()", StringComparison.Ordinal));

        // No window code names the concrete backend, except the static saved-session checks that run before a backend
        // exists (the first-run and startup decisions) and a comment.
        var app = Path.Combine(RepositoryRoot(), "src", "MessageLink.App");
        foreach (var path in Directory.EnumerateFiles(app, "*.cs").Where(path => Path.GetFileName(path).StartsWith("MainWindow", StringComparison.Ordinal)
                     || Path.GetFileName(path).StartsWith("ConversationView", StringComparison.Ordinal)))
            foreach (var line in File.ReadAllLines(path).Where(line => line.Contains("InstagramBackend", StringComparison.Ordinal)))
                Check(line.Contains("InstagramBackend.AnySavedSession", StringComparison.Ordinal) || line.TrimStart().StartsWith("//", StringComparison.Ordinal));
        var instagram = Source("src/MessageLink.App/MainWindow.Instagram.cs");
        // The window restores nothing itself: the server does, with --restore.
        Check(!instagram.Contains("SavedSessionProblem", StringComparison.Ordinal) && !instagram.Contains("RestoreAsync(", StringComparison.Ordinal));
        Console.WriteLine("PASS Instagram account port: a failure is said as the sentence Connect shows; the window holds no backend and restores nothing");
    }

    private static string Source(string path) => File.ReadAllText(Path.Combine(RepositoryRoot(), path));

    // What the helper answers, as the connection hands it over: its fixed code, through the same sanitizer.
    // The helper's answer of the code to a send, as the transport hands it over.
    private static InvalidOperationException Helper(string code) => HelperConnection.Answered("ui.sendText", HelperErrorCodes.Sanitize(code));

    private static void ConnectionFailures()
    {
        string[] codes = ["request_timeout", "connection_failed", "resnapshot_required", "login_required", "challenge_required",
            "checkpoint_required", "consent_required", "session_expired", "account_suspended", "invalid_session",
            "identity_mismatch", "invalid_cookies", "missing_cookies", "invalid_response", "session_failed", "internal_error"];
        // Every code survives the trip across the pipe and is logged as itself, not as unknown.
        foreach (var code in codes) Check(InstagramConnectionFailure.Code(Helper(code)) == code);
        // Text that is not one of them is one word, never itself, and a failure of another kind is named by its kind.
        Check(InstagramConnectionFailure.Code(new InvalidOperationException("private upstream text")) == "unknown_helper_error");
        Check(InstagramConnectionFailure.Code(new InvalidOperationException("unknown_method")) == "unknown_helper_error");
        Check(InstagramConnectionFailure.Code(new IOException("checkpoint_required")) == "IOException");
        Check(InstagramConnectionFailure.RealtimeState("connected") == "connected" && InstagramConnectionFailure.RealtimeState("resnapshot_required") == "resnapshot_required");
        Check(InstagramConnectionFailure.RealtimeState("private upstream text") == "other" && InstagramConnectionFailure.RealtimeState(null) == "other");
        // The helper's flap guard stopping the connection is logged by its own name rather than as "other".
        Check(InstagramConnectionFailure.RealtimeState("typing_unstable") == "typing_unstable");

        // A resnapshot has a sentence of its own, not the generic one; a timeout keeps its own too.
        var generic = InstagramConnectionFailure.Sentence("connection_failed");
        Check(InstagramConnectionFailure.Sentence("resnapshot_required") != generic && InstagramConnectionFailure.Sentence("request_timeout") != generic);
        Check(InstagramConnectionFailure.Sentence("invalid_cookies") == InstagramConnectionFailure.Sentence("session_expired"));
        Check(InstagramConnectionFailure.Sentence("unknown_helper_error") == generic);

        // Asked again only when the answer could change. An account check or an ended session could not, and asking
        // again repeats a connection to a flagged account.
        // Each code as Instagram's slot reads it: an account check or a suspension in its own sentence, an ended session
        // as a sign-in, a saved session this server can't read as one too.
        var refusals = InstagramConnectionFailure.Refusals;
        foreach (var code in new[] { "challenge_required", "checkpoint_required", "consent_required" })
            Check(refusals.Read(Final(code)) == HelperVerdict.SignIn(AccountHealthReasons.AccountCheck, InstagramConnectionFailure.Sentence(code)) && InstagramConnectionFailure.NeedsUser(code));
        Check(refusals.Read(Final("account_suspended")) == HelperVerdict.SignIn(AccountHealthReasons.AccountSuspended, InstagramConnectionFailure.Sentence("account_suspended")));
        foreach (var code in new[] { "session_expired", "invalid_session", "identity_mismatch", "invalid_cookies", "missing_cookies" })
            Check(refusals.Read(Final(code)) == HelperVerdict.SignIn(AccountHealthReasons.SignedOut) && InstagramConnectionFailure.NeedsUser(code));
        Check(refusals.Read(AccountHealthReasons.AccountCheck) == HelperVerdict.SignIn(AccountHealthReasons.AccountCheck,
            "Instagram wants an account check. Complete it in Instagram, then sign out and connect again in Settings."));
        var unreadable = InstagramConnectionFailure.SavedSession(null);
        Check(refusals.Read(unreadable) == HelperVerdict.SignIn(AccountHealthReasons.SessionUnreadable, InstagramConnectionFailure.Sentence(unreadable)));
        foreach (var code in new[] { "connection_failed", "request_timeout", "resnapshot_required", "login_required", "internal_error" })
            Check(refusals.Read(InstagramConnectionFailure.Code(Helper(code))) == HelperVerdict.Retry && !InstagramConnectionFailure.NeedsUser(code));
        Check(refusals.Read(InstagramConnectionFailure.Code(new IOException("Helper disconnected."))) == HelperVerdict.Retry);
        Check(refusals.Read(InstagramConnectionFailure.Code(new InvalidOperationException("Helper request failed."))) == HelperVerdict.Retry);
        // Final whatever its code: a helper missing or of another version, or a close that was asked for.
        Check(!InstagramConnectionFailure.FinalFailure(new IOException("Helper disconnected.")));
        Check(InstagramConnectionFailure.FinalFailure(new BackendException(BackendFailure.Unavailable, $"The Instagram helper is not installed.")));
        Check(InstagramConnectionFailure.FinalFailure(new BackendException(BackendFailure.Unsupported, $"The Instagram helper is a different version.")));
        Check(!InstagramConnectionFailure.FinalFailure(new BackendException(BackendFailure.InvalidResponse, $"Instagram did not say which account this is.")));
        Check(InstagramConnectionFailure.FinalFailure(new OperationCanceledException("Instagram is closing.")));
        Console.WriteLine("PASS Instagram connection failures: every helper code is logged as itself, and only a changeable one is retried");

        static string Final(string code)
        {
            var logged = InstagramConnectionFailure.Code(Helper(code));
            Check(logged == code && !InstagramConnectionFailure.FinalFailure(Helper(code)));
            return logged;
        }
    }

    private static void Refusals()
    {
        var synthetic = new ContactPerson("instagram:account", "1", "Synthetic Person", null, null, null, false);
        // New chat's first-message prompt: no conversation yet is a request for the message that makes one, which the
        // sanitizer must keep, or the prompt never appears.
        var prompt = InstagramRefusal.Start(Helper("chat_not_started"), synthetic);
        Check(prompt is FirstMessageRequiredException && prompt.Message.Contains("Synthetic Person", StringComparison.Ordinal));
        Check(InstagramRefusal.Start(new InvalidOperationException("Helper request failed."), synthetic) is SendException { OutcomeUnknown: false });
        Check(InstagramRefusal.Start(Helper("chat_is_self"), synthetic) is SendException { OutcomeUnknown: false });

        // A refusal the helper gave before contacting Instagram is definite: nothing went, so it may be tried again.
        foreach (var code in new[] { "invalid_params", "chat_unknown", "chat_not_writable", "read_only", "login_required", "unsupported" })
        {
            Check(!InstagramRefusal.Send(Helper(code)).OutcomeUnknown);
            Check(!InstagramRefusal.File(Helper(code)).OutcomeUnknown);
            Check(!InstagramRefusal.FirstMessage(Helper(code)).OutcomeUnknown);
        }
        Check(!InstagramRefusal.File(Helper("no_media_staged")).OutcomeUnknown && !InstagramRefusal.File(Helper("upload_failed")).OutcomeUnknown);
        Check(!InstagramRefusal.FirstMessage(Helper("chat_is_self")).OutcomeUnknown && !InstagramRefusal.FirstMessage(Helper("invalid_response")).OutcomeUnknown);
        foreach (var code in new[] { "invalid_params", "chat_is_self", "read_only", "login_required", "unsupported" })
            Check(!InstagramRefusal.Group(Helper(code)).OutcomeUnknown);

        // Anything that may have happened stays unknown: an uncertain answer, a network code that can come from before
        // or after the send, a helper that died, or text that is not a code.
        Exception[] maybe = [Helper("send_uncertain"), Helper("connection_failed"), Helper("request_timeout"),
            Helper("checkpoint_required"), Helper("internal_error"), new IOException("Helper disconnected."),
            new InvalidOperationException("private upstream text")];
        foreach (var failure in maybe)
        {
            Check(InstagramRefusal.Send(failure).OutcomeUnknown && InstagramRefusal.File(failure).OutcomeUnknown);
            Check(InstagramRefusal.FirstMessage(failure).OutcomeUnknown && InstagramRefusal.Group(failure).OutcomeUnknown);
        }
        Check(InstagramRefusal.Group(Helper("group_uncertain")).OutcomeUnknown);
        // No refusal quotes what it was given.
        Check(!InstagramRefusal.Send(new InvalidOperationException("private upstream text")).Message.Contains("private", StringComparison.Ordinal));
        Console.WriteLine("PASS Instagram refusals: chat_not_started asks for the first message; definite refusals are not reported as unknown");
    }

    private static void HelperExits()
    {
        // Fixed words only: whatever the runtime printed is never repeated.
        var panic = InstagramHelperExit.Describe("the helper closed its output: panic: synthetic-private-value | [goroutine 7]");
        Check(panic == "how=closed_output said=panic" && !panic.Contains("synthetic", StringComparison.Ordinal));
        Check(InstagramHelperExit.Describe("exit 2: fatal error: synthetic-private-value") == "how=exited said=fatal");
        Check(InstagramHelperExit.Describe("the connection to the helper failed (IOException)") == "how=pipe_failed said=none");
        Check(InstagramHelperExit.Describe("the helper closed its output: synthetic-private-value") == "how=closed_output said=other");
        Check(InstagramHelperExit.Describe(null) == "how=unknown said=none");
        Console.WriteLine("PASS Instagram helper exits are described in fixed words, never by what the helper printed");
    }

    private static async Task SavedSessionProblems()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MessageLink-instagram-restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var protector = new AesProtector();
            var store = new InstagramSessionStore(directory, protector);
            async Task<string?> Problem() => (await store.ReadSessionAsync()).Problem;
            var pointer = Path.Combine(directory, "active.protected");

            Check(await Problem() == "pointer_missing");
            await store.SaveSessionAsync(Envelope(Account));
            var read = await store.ReadSessionAsync();
            Check(read.Session is not null && read.Problem is null);

            var session = Path.Combine(directory, "accounts", Account, "session.protected");
            var kept = await File.ReadAllBytesAsync(session);
            await File.WriteAllBytesAsync(session, [1, 2, 3]);
            Check(await Problem() == "session_unreadable");
            await File.WriteAllBytesAsync(session, await protector.ProtectAsync(Encoding.UTF8.GetBytes("not json")));
            Check(await Problem() == "session_invalid");
            await File.WriteAllBytesAsync(session, await protector.ProtectAsync(Envelope(Other)));
            Check(await Problem() == "account_mismatch");
            File.Delete(session);
            Check(await Problem() == "session_missing");
            await File.WriteAllBytesAsync(session, kept);

            await File.WriteAllBytesAsync(pointer, await protector.ProtectAsync(Encoding.UTF8.GetBytes("../escape")));
            Check(await Problem() == "pointer_invalid");
            await File.WriteAllBytesAsync(pointer, [4, 5, 6]);
            Check(await Problem() == "pointer_unreadable" && await store.LoadSessionAsync() is null);

            // The reasons are fixed words: none carries the account, a path or anything from the envelope.
            foreach (var problem in new[] { "pointer_missing", "pointer_unreadable", "pointer_invalid", "session_missing", "session_unreadable", "session_invalid", "account_mismatch" })
                Check(!problem.Contains(Account, StringComparison.Ordinal) && problem.All(c => c is '_' or >= 'a' and <= 'z'));
            Console.WriteLine("PASS Instagram saved session: each reason it cannot be resumed is named in a fixed word");
        }
        finally { try { Directory.Delete(directory, true); } catch (Exception) { } }
    }

    // The saved list is being read as the launch connects. The launch waits for that read, as its catch-up is measured
    // from the saved list, and the list it then reads from Instagram is the one kept. The helper is a stand-in that
    // answers every list read with the connection's list. (ChatListHolderChecks holds a helper's list against the saved
    // one at every step of the read.)
    private static async Task SavedListBesideConnect()
    {
        var directory = Path.Combine(Path.GetTempPath(), "MessageLink-instagram-list-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var protector = new HoldingProtector(new AesProtector());
            var store = new InstagramSessionStore(directory, protector);
            await store.SaveSessionAsync(Envelope(Account));
            await store.SaveChatsAsync(Account, Encoding.UTF8.GetBytes(Row("thread-saved", "Saved row")));
            await using var backend = new InstagramBackend(protector, new Present(), store);
            backend.Helper.Launcher = new FakeHelper((method, _, _) => Task.FromResult<object?>(method switch
            {
                "hello" => new { protocol = 2 },
                "session" => new { accountKey = Account, seqID = 1 },
                "ui.chats" => System.Text.Json.JsonDocument.Parse(Row("thread-fresh", "Fresh row")).RootElement,
                _ => new { },
            }));
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            protector.Hold = async plain =>
            {
                if (!Encoding.UTF8.GetString(plain).Contains("Saved row", StringComparison.Ordinal)) return;
                held.TrySetResult();
                await release.Task;
            };
            var listing = backend.GetChatsAsync();
            await Within(held.Task);
            var resuming = backend.ResumeAsync(automatic: true);
            release.SetResult();
            Check(await Within(resuming) == 1 && backend.IsConnected);
            await Within(listing);
            Check((await Within(backend.GetChatsAsync())).Items.Select(chat => chat.Title).SequenceEqual(["Fresh row"]));
        }
        finally { try { Directory.Delete(directory, true); } catch (Exception) { } }
        Console.WriteLine("PASS Instagram's saved list never replaces the list a launch reads beside it");
    }

    // Back-to-back GetChatAsync reads of the same Instagram thread within ListFreshness reuse the ui.chat answer
    // instead of firing duplicate live helper reads, and a mutation marking the list stale lets the next read refresh.
    private static async Task BackToBackChatReadsDeduplicate()
    {
        var directory = Path.Combine(Path.GetTempPath(), "messages-ig-dedupe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var protector = new AesProtector();
            var store = new InstagramSessionStore(directory, protector);
            await store.SaveSessionAsync(Envelope(Account));
            var uiChats = 0;
            await using var backend = new InstagramBackend(protector, new Present(), store);
            backend.Helper.Launcher = new FakeHelper((method, _, _) => Task.FromResult<object?>(method switch
            {
                "hello" => new { protocol = 2 },
                "session" => new { accountKey = Account, seqID = 1 },
                "ui.chats" => System.Text.Json.JsonDocument.Parse(Row("thread-1", "Thread One")).RootElement,
                "ui.sendText" => new { id = "sent-1" },
                "ui.chat" => IncrementAndReturn(),
                _ => new { },
            }));
            object IncrementAndReturn()
            {
                Interlocked.Increment(ref uiChats);
                return System.Text.Json.JsonDocument.Parse("""{"id":"thread-1","title":"Thread One Fresh","participants":[],"at":2,"folder":"inbox"}""").RootElement;
            }
            Check(await Within(backend.ResumeAsync(automatic: true)) == 1 && backend.IsConnected);
            var chatId = (await Within(backend.GetChatsAsync())).Items.Single().Id;
            // Mark the whole list stale via a send, then read the same chat twice in a row.
            await Within(backend.SendTextAsync(chatId, "synthetic"));
            var first = await Within(backend.GetChatAsync(chatId));
            var second = await Within(backend.GetChatAsync(chatId));
            Check(first.Title == "Thread One Fresh" && second.Title == "Thread One Fresh" && uiChats == 1);
            // Another mutation clears per-chat freshness too, so the next read asks ui.chat again.
            await Within(backend.SendTextAsync(chatId, "synthetic 2"));
            _ = await Within(backend.GetChatAsync(chatId));
            Check(uiChats == 2);
        }
        finally { try { Directory.Delete(directory, true); } catch (Exception) { } }
        Console.WriteLine("PASS Back-to-back Instagram GetChatAsync calls reuse one ui.chat read within ListFreshness until stale");
    }

    private static string Row(string id, string title) =>
        $$"""[{"id":"{{id}}","title":"{{title}}","participants":[],"at":1,"folder":"inbox"}]""";

    private static byte[] Envelope(string accountKey) =>
        Encoding.UTF8.GetBytes($"{{\"accountKey\":\"{accountKey}\",\"cookies\":{{\"sessionid\":\"synthetic\"}},\"seqID\":42}}");

    private static void Check(bool value) { if (!value) throw new Exception("Instagram restore assertion failed"); }

    private sealed class Present : IAppPresence
    {
        bool IAppPresence.Present => true;
        public event Action<bool>? Changed { add { } remove { } }
    }
}
