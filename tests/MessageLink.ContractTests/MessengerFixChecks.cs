using MessageLink.App.Services.Messenger;
using MessageLink.App.Services.Helpers;
using MessageLink.Core.Services;

internal static class MessengerFixChecks
{
    public static async Task RunAsync()
    {
        // A conversation delete whose request errored may have happened, so it must never read as a known outcome;
        // a refusal, an unloaded conversation or a helper not connected is definite.
        Check(Said("ui.deleteChat", "delete_failed", MessengerFailure.ExplainDelete).OutcomeUnknown);
        Check(Said("ui.deleteChat", "delete_unconfirmed", MessengerFailure.ExplainDelete).OutcomeUnknown);
        Check(Said("ui.deleteChat", "upstream prose", MessengerFailure.ExplainDelete).OutcomeUnknown);
        foreach (var code in new[] { "delete_rejected", "chat_unavailable", "not_connected", "login_required", "invalid_input" })
            Check(HelperErrorCodes.Sanitize(code) == code && !Said("ui.deleteChat", code, MessengerFailure.ExplainDelete).OutcomeUnknown);
        // The words the person reads for a refusal and for an unknown outcome.
        Check(MessengerFailure.ExplainDelete("delete_rejected") == "Facebook refused to delete this conversation.");
        Check(MessengerFailure.ExplainDelete("delete_failed") == "The delete outcome is unknown. Check Messenger before trying again.");
        Console.WriteLine("PASS Messenger marks an errored conversation delete as uncertain and a refusal as definite");

        // Archiving and bringing back: Messenger can acknowledge an unarchive and leave the conversation archived
        // while every Message Link client shows it in the inbox. A move Messenger did not state reaches the app as
        // update_unconfirmed, intact, and reads as uncertain like an errored request: it may yet happen, so it is never
        // repeated by itself. A refusal, an unloaded conversation and a helper not connected are definite.
        Check(HelperErrorCodes.Sanitize("update_unconfirmed") == "update_unconfirmed");
        Check(Said("ui.updateChat", "update_unconfirmed", MessengerFailure.ExplainUpdate).OutcomeUnknown && Said("ui.updateChat", "update_failed", MessengerFailure.ExplainUpdate).OutcomeUnknown);
        Check(Said("ui.updateChat", "upstream prose", MessengerFailure.ExplainUpdate).OutcomeUnknown
            && MessengerFailure.Failed(new IOException("synthetic"), MessengerFailure.ExplainUpdate, send: false).OutcomeUnknown);
        foreach (var code in new[] { "update_rejected", "chat_unavailable", "not_connected", "login_required", "invalid_input" })
            Check(HelperErrorCodes.Sanitize(code) == code && !Said("ui.updateChat", code, MessengerFailure.ExplainUpdate).OutcomeUnknown);
        Check(MessengerFailure.ExplainUpdate("update_unconfirmed")
            == "Messenger didn't confirm the move, so the conversation stays where it was here. Check Messenger before trying again.");
        Check(MessengerFailure.ExplainUpdate("update_rejected") == "Messenger would not change that conversation.");
        Check(MessengerFailure.ExplainUpdate("update_failed") == "The archive result is unknown. Refresh chats before trying again.");
        Check(MessengerFailure.ExplainUpdate("not_connected") == "Messenger is not connected. Reconnect it in Settings.");
        foreach (var code in new[] { "update_unconfirmed", "update_rejected", "update_failed", "chat_unavailable", "not_connected", "invalid_input", "" })
            Check(!MessengerFailure.ExplainUpdate(code).Text.Contains('_'));
        // The backend answers with the helper's verdict and moves nothing itself; the helper moves its own copy on
        // Messenger's bare acknowledgement, as Messenger states neither move to the device that asked, through the
        // same rows as Messenger's own move, and never sends remove type 2.
        var update = Source(@"helpers\Messenger\helper\updatechat.go");
        Check(update.Contains("return nil, \"update_unconfirmed\"", StringComparison.Ordinal) && !update.Contains("RemoveType: 2", StringComparison.Ordinal)
            && update.Contains("LSMoveThreadToInboxAndUpdateParent{{ThreadKey: key}}", StringComparison.Ordinal) && update.Contains("outcome=acknowledged", StringComparison.Ordinal)
            && !Source(@"helpers\Messenger\helper\store.go").Contains("func (s *store) setArchived", StringComparison.Ordinal));
        // Kept history reads a conversation as archived under every name the helper may have saved for it.
        foreach (var folder in new[] { "archive", "archived", "e2ee_cutover_archived", "Archived" })
            Check(MessengerKeptHistory.ArchivedFolder(folder));
        foreach (var folder in new[] { "inbox", "e2ee_cutover", "pending", "spam", "other", "" })
            Check(!MessengerKeptHistory.ArchivedFolder(folder));
        Console.WriteLine("PASS Messenger reports an archive move it did not see confirmed as uncertain, a refusal as definite, and reads every archived folder name");

        // Startup restore stops at Facebook's own refusal of the session, and keeps retrying what a moment may fix:
        // login_failed is also how a network that is not up yet at boot reads, so it must stay retryable.
        // Each code as Messenger's slot reads it: Facebook's checks in Settings' own sentence, its refusal of the session
        // as a sign-in, a saved sign-in that can't be read as one too, a helper missing or of another version as final.
        var refusals = MessengerFailure.Refusals;
        HelperVerdict Read(Exception failure) => refusals.Read(MessengerFailure.Code(failure));
        foreach (var code in new[] { "checkpoint_required", "challenge_required", "consent_required" })
            Check(HelperErrorCodes.Sanitize(code) == code && Read(new InvalidOperationException(code))
                == HelperVerdict.SignIn(AccountHealthReasons.AccountCheck, MessengerFailure.ExplainConnect(code, saved: true)));
        foreach (var code in new[] { "session_expired", "missing_cookies" })
            Check(HelperErrorCodes.Sanitize(code) == code && Read(new InvalidOperationException(code)) == HelperVerdict.SignIn(AccountHealthReasons.SignedOut));
        var unreadable = HelperVerdict.SignIn(AccountHealthReasons.SessionUnreadable, MessengerFailure.ExplainConnect(MessengerFailure.SessionUnusable, saved: true));
        Check(refusals.Read(MessengerFailure.SessionUnusable) == unreadable && refusals.Read("saved_session_unreadable") == unreadable);
        Check(Read(new InvalidOperationException("helper_missing")) == HelperVerdict.Stop);
        Check(Read(new InvalidOperationException("unsupported_protocol")) == HelperVerdict.Stop);
        foreach (var code in new[] { "login_failed", "connect_failed", "not_connected", "Helper request failed." })
            Check(Read(new InvalidOperationException(code)) == HelperVerdict.Retry);
        Check(Read(new IOException("session_expired")) == HelperVerdict.Retry);
        Check(Read(new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.Unavailable, $"session_expired")) == HelperVerdict.Retry);
        Console.WriteLine("PASS Messenger's startup restore gives up on a refused session and retries a failed login");

        // What a failed recovery may log: a fixed code as it is, anything else only by its type.
        Check(MessengerFailure.Code(new InvalidOperationException("session_expired")) == "session_expired");
        Check(MessengerFailure.Code(new InvalidOperationException("The requested operation requires an element of type 'Number'."))
            == nameof(InvalidOperationException));
        Check(MessengerFailure.Code(new InvalidOperationException("")) == nameof(InvalidOperationException));
        Check(MessengerFailure.Code(new IOException("session_expired")) == nameof(IOException));
        Console.WriteLine("PASS Messenger logs a failed recovery by its fixed code or its type, never by free text");

        // How a stop is written down: never a negative uptime, and a long one in whole seconds.
        var now = new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero);
        Check(MessengerFailure.StoppedLine(now - DateTimeOffset.MinValue, null).StartsWith("helper stopped after 6", StringComparison.Ordinal));
        Check(MessengerFailure.StoppedLine(TimeSpan.FromSeconds(-5), null).StartsWith("helper stopped after 0s", StringComparison.Ordinal));
        Console.WriteLine("PASS Messenger writes a stopped helper's uptime in whole seconds, never below zero");

        await RecoveryAfterReconnectAsync();
        await TypingWaitsForReadyAsync();
        await RestartFailureClosesSealedAsync();
        await SendOutcomesAsync();
        await RestartRefusesSendsAsync();
        await UnreadyHelperRefusesSendsAsync();
        await SavedListBesideConnectAsync();
    }

    // A conversation is asked for before Messenger has connected, so the list saved last time is read. The read is held
    // until a connect has read Messenger's own list, then let go: the saved list, which lacks that conversation, does not
    // replace it. The helper is a stand-in that answers every list read with the connection's list.
    private static async Task SavedListBesideConnectAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-messenger-list-" + Guid.NewGuid().ToString("N"));
        try
        {
            var protector = new HoldingProtector(new XorProtector());
            var helpers = new FakeHelper((method, _, _) => Task.FromResult<object?>(method switch
            {
                "hello" => new { protocol = 4 },
                "session" => new { cookies = new { c_user = "1" } },
                "ui.chats" => System.Text.Json.JsonDocument.Parse(Row("thread-fresh", "Fresh row")).RootElement,
                _ => new { },
            }));
            using var messenger = new MessengerBackend(protector, new MessageLink.App.Services.ProviderAccountSlot(null, root)) { Helper = { Launcher = helpers } };
            Directory.CreateDirectory(Path.GetDirectoryName(messenger.SessionFile)!);
            await File.WriteAllBytesAsync(messenger.SessionFile, await protector.ProtectAsync("{\"cookies\":{\"c_user\":\"1\"}}"u8.ToArray()));
            var saved = Path.Combine(Path.GetDirectoryName(messenger.SessionFile)!, "chats.protected");
            await File.WriteAllBytesAsync(saved, await protector.ProtectAsync(System.Text.Encoding.UTF8.GetBytes(Row("thread-saved", "Saved row"))));
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            protector.Hold = async plain =>
            {
                if (!System.Text.Encoding.UTF8.GetString(plain).Contains("Saved row", StringComparison.Ordinal)) return;
                held.TrySetResult();
                await release.Task;
            };
            var asking = messenger.GetChatAsync("messenger:thread-fresh");
            await Within(held.Task);
            Check(await Within(messenger.ConnectAsync(new() { ["c_user"] = "1" })) == 1 && messenger.IsConnected);
            release.SetResult();
            Check((await Within(asking)).Title == "Fresh row");
            Check((await Within(messenger.GetChatsAsync())).Items.Select(chat => chat.Title).SequenceEqual(["Fresh row"]));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        Console.WriteLine("PASS Messenger's saved list never replaces the list a connection read while it was being read");
    }

    private static string Row(string id, string title) =>
        $$"""[{"id":"{{id}}","title":"{{title}}","participants":[],"preview":"","at":"2026-01-01T00:00:00Z","unread":false,"group":false}]""";

    // Typing is not available as soon as a helper is put in place, before its login: like Instagram's, it waits for
    // the connection. The helper is a stand-in that never answers.
    private static async Task TypingWaitsForReadyAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-messenger-typing-" + Guid.NewGuid().ToString("N"));
        HelperConnection? adopted = null;
        try
        {
            using var messenger = new MessengerBackend(new XorProtector(), new MessageLink.App.Services.ProviderAccountSlot(null, root));
            adopted = Silent();
            messenger.Adopt(adopted);
            Check(!messenger.CanSend && !messenger.CanReceive);
            Check(messenger.Helper.MarkReady(adopted));
            Check(messenger.CanSend && messenger.CanReceive);
        }
        finally
        {
            if (adopted is not null) await adopted.DisposeAsync();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS Messenger's typing is available only once its helper is connected, not when it is put in place");
    }

    // A restart whose connect fails before it closed the old helper (here an account check that refuses) closes the
    // sealed helper rather than leaving it in place refusing every call, and the restart is over. The helpers are
    // stand-ins; none is started.
    private static async Task RestartFailureClosesSealedAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-messenger-restart-" + Guid.NewGuid().ToString("N"));
        HelperConnection? sealedHelper = null;
        try
        {
            var protector = new XorProtector();
            var helpers = new FakeHelper((method, _, _) => Task.FromResult<object?>(method == "hello" ? new { protocol = 4 } : new { }));
            using var messenger = new MessengerBackend(protector, new MessageLink.App.Services.ProviderAccountSlot(null, root))
            { Helper = { Launcher = helpers } };
            Directory.CreateDirectory(Path.GetDirectoryName(messenger.SessionFile)!);
            await File.WriteAllBytesAsync(messenger.SessionFile, await protector.ProtectAsync("{\"cookies\":{\"c_user\":\"1\"}}"u8.ToArray()));
            messenger.ValidateAccount = (_, _) => throw new InvalidOperationException("stop_here");
            var live = HelperConnection.LiveCount;
            sealedHelper = Silent();
            messenger.Adopt(sealedHelper);
            Check(messenger.Helper.MarkReady(sealedHelper));
            var code = await Within(messenger.Helper.RestartAsync(false));
            Check(code is not null && messenger.Helper.Current is null && messenger.Helper.State == HelperState.Down);
            Check(HelperConnection.LiveCount == live && helpers.Started.Count == 0 && messenger.Helper.RestartRefusal() is null);
        }
        finally
        {
            if (sealedHelper is not null) await sealedHelper.DisposeAsync();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS Messenger's restart closes its sealed helper when the connect fails before closing it, and the restart is over");
    }

    // A send: a code the helper does not list as a refusal leaves it unknown, and one that never reached the helper
    // (closed off by a restart, or stopped) was not sent, in the words a restart's refusal always used.
    private static async Task SendOutcomesAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-messenger-sends-" + Guid.NewGuid().ToString("N"));
        var connection = HelperConnection.Over(new FakeHelperProcess((method, parameters, _) => method == "ui.sendText"
            ? throw new InvalidOperationException(parameters.GetProperty("text").GetString())
            : Task.FromResult<object?>(Array.Empty<object>())), "messenger-helper");
        var messenger = new MessengerBackend(new XorProtector(), new MessageLink.App.Services.ProviderAccountSlot(null, root));
        try
        {
            messenger.Adopt(connection);
            messenger.Helper.MarkReady(connection);
            static async Task<MessageLink.Core.Services.SendException?> Sending(Task task)
            {
                try { await task.WaitAsync(TimeSpan.FromSeconds(5)); return null; }
                catch (MessageLink.Core.Services.SendException said) { return said; }
            }
            Check(await Sending(messenger.SendTextAsync("messenger:77", "send_rejected")) is { OutcomeUnknown: false });
            Check(await Sending(messenger.SendTextAsync("messenger:77", "send_failed")) is { OutcomeUnknown: true });
            Check(await Sending(messenger.SendTextAsync("messenger:77", "unlisted_code")) is { OutcomeUnknown: true });
            // Sealed, as a restart seals it: the helper is still running, and the backend still holds it. A failed send
            // stops counting as in flight just after its caller hears the failure, so the seal waits for that.
            await Until(() => connection.OwnMutationsInFlight == 0);
            Check(connection.SealIfIdle());
            Check(await Sending(messenger.SendTextAsync("messenger:77", "anything")) is { OutcomeUnknown: false } unwritten
                && unwritten.Message == "Not sent. Messenger is reconnecting; send it again in a moment.");
        }
        finally
        {
            messenger.Dispose();
            await connection.DisposeAsync();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS A Messenger send the transport cannot call refused is unknown, and one that never reached the helper was not sent");
    }

    // A helper is current before it has signed in, as during a slow launch restore. Until it is ready, the composer is
    // not allowed to send, and a text or file sent anyway is refused as not sent and never reaches it.
    private static async Task UnreadyHelperRefusesSendsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-messenger-unready-" + Guid.NewGuid().ToString("N"));
        var fake = new FakeHelperProcess((_, _, _) => Task.FromResult<object?>(Array.Empty<object>()));
        var connection = HelperConnection.Over(fake, "messenger-helper");
        var messenger = new MessengerBackend(new XorProtector(), new MessageLink.App.Services.ProviderAccountSlot(null, root));
        try
        {
            messenger.Adopt(connection);
            var file = new MessageLink.Core.Services.AttachmentFile("a.txt", "text/plain", 3, _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3])));
            Check(!(await messenger.GetSendPermissionAsync("messenger:77")).Allowed
                && !(await messenger.GetFilePermissionAsync("messenger:77", file)).Allowed);
            foreach (var sending in new Func<Task>[] { () => messenger.SendTextAsync("messenger:77", "synthetic"), () => messenger.SendAsync("messenger:77", file) })
                Check(await FailureOf(sending()) is MessageLink.Core.Services.SendException { OutcomeUnknown: false });
            Check(!fake.Asked.Any(method => method.StartsWith("ui.", StringComparison.Ordinal)));
        }
        finally
        {
            messenger.Dispose();
            await connection.DisposeAsync();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS A Messenger helper that is current but not yet ready takes no send, and the composer may not send");
    }

    // While a restart runs, a send is refused as not sent and reaches neither helper: the old one is closed off, where a
    // file's staging would stop as a cancellation, and the replacement is current before it has signed in.
    private static async Task RestartRefusesSendsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-messenger-restart-sends-" + Guid.NewGuid().ToString("N"));
        var old = new FakeHelperProcess((_, _, _) => Task.FromResult<object?>(Array.Empty<object>()));
        var replacement = new FakeHelperProcess((_, _, _) => Task.FromResult<object?>(new { next = 3 }));
        var oldConnection = HelperConnection.Over(old, "messenger-helper");
        var newConnection = HelperConnection.Over(replacement, "messenger-helper");
        var messenger = new MessengerBackend(new XorProtector(), new MessageLink.App.Services.ProviderAccountSlot(null, root));
        TaskCompletionSource closedOff = new(TaskCreationOptions.RunContinuationsAsynchronously), adopt = new(TaskCreationOptions.RunContinuationsAsynchronously),
            adopted = new(TaskCreationOptions.RunContinuationsAsynchronously), finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?>? restart = null;
        try
        {
            messenger.Adopt(oldConnection);
            messenger.Helper.MarkReady(oldConnection);
            restart = messenger.Helper.ReplaceAsync(false, null, async _ =>
            {
                closedOff.SetResult();
                await adopt.Task;
                messenger.Adopt(newConnection);
                adopted.SetResult();
                await finish.Task;
                return null;
            });
            await closedOff.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await RefusedAsync(messenger);
            adopt.SetResult();
            await adopted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await RefusedAsync(messenger);
            Check(!old.Asked.Any(method => method.StartsWith("ui.", StringComparison.Ordinal))
                && !replacement.Asked.Any(method => method.StartsWith("ui.", StringComparison.Ordinal)));
        }
        finally
        {
            adopt.TrySetResult();
            finish.TrySetResult();
            if (restart is not null) await restart.WaitAsync(TimeSpan.FromSeconds(5));
            messenger.Dispose();
            await oldConnection.DisposeAsync();
            await newConnection.DisposeAsync();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS A Messenger send during a restart is not sent and reaches neither the old helper nor its replacement");

        static async Task RefusedAsync(MessengerBackend messenger)
        {
            var file = new MessageLink.Core.Services.AttachmentFile("a.txt", "text/plain", 3, _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3])));
            foreach (var sending in new Func<Task>[] { () => messenger.SendTextAsync("messenger:77", "synthetic"), () => messenger.SendAsync("messenger:77", file) })
            {
                var said = await FailureOf(sending());
                Check(said is MessageLink.Core.Services.SendException { OutcomeUnknown: false } refused && refused.Message == MessengerFailure.Reconnecting);
            }
        }
    }

    private static async Task<Exception?> FailureOf(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); return null; }
        catch (Exception failure) { return failure; }
    }

    // A recovery waits a few seconds before reconnecting. A Connect that succeeds in that time would be closed again by
    // the recovery's own connect, and a send in flight on it would lose its answer: the recovery goes no further than
    // the gate when any helper was put in place after the one it recovers. When that helper stops too, its own recovery
    // goes through. ValidateAccount is the first step past that gate. The helpers are stand-ins that never answer.
    private static async Task RecoveryAfterReconnectAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-messenger-recovery-" + Guid.NewGuid().ToString("N"));
        HelperConnection? stopped = null, replacement = null;
        try
        {
            var protector = new XorProtector();
            using var messenger = new MessengerBackend(protector, new MessageLink.App.Services.ProviderAccountSlot(null, root));
            var clock = new ManualClock();
            messenger.Helper.Recovery.Clock = clock;
            Directory.CreateDirectory(Path.GetDirectoryName(messenger.SessionFile)!);
            await File.WriteAllBytesAsync(messenger.SessionFile, await protector.ProtectAsync("{\"cookies\":{\"c_user\":\"1\"}}"u8.ToArray()));
            var reached = 0;
            messenger.ValidateAccount = (_, _) => { Interlocked.Increment(ref reached); throw new InvalidOperationException("stop_here"); };
            stopped = Silent();
            messenger.Adopt(stopped);
            await stopped.DisposeAsync();
            await Until(() => clock.Pending == 1, "the stop's recovery");
            replacement = Silent();
            messenger.Adopt(replacement);
            clock.Advance(TimeSpan.FromSeconds(3));
            await Until(() => !messenger.Helper.Recovery.IsRunning);
            Check(Volatile.Read(ref reached) == 0 && messenger.Helper.IsCurrent(replacement));
            await replacement.DisposeAsync();
            await Until(() => clock.Pending == 1, "the replacement's recovery");
            clock.Advance(TimeSpan.FromSeconds(6));
            await Until(() => !messenger.Helper.Recovery.IsRunning);
            Check(Volatile.Read(ref reached) == 1);
        }
        finally
        {
            if (replacement is not null) await replacement.DisposeAsync();
            if (stopped is not null) await stopped.DisposeAsync();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS Messenger's recovery never replaces a helper connected after the one that stopped");
    }

    private static string Source(string relative) => File.ReadAllText(Path.Combine(RepositoryRoot(), relative.Replace('\\', Path.DirectorySeparatorChar)));

    // A Messenger helper with no process behind it that never answers what it is asked.
    private static HelperConnection Silent() =>
        HelperConnection.Over(new FakeHelperProcess((_, _, token) => new TaskCompletionSource<object?>().Task.WaitAsync(token)), "messenger-helper");

    // What Messenger says when its helper answers the method with the code, as the transport hands that answer over.
    private static MessageLink.Core.Services.SendException Said(string method, string code, Func<string, MessageLink.Core.Services.Sentence> explain) =>
        MessengerFailure.Failed(HelperConnection.Answered(method, HelperErrorCodes.Sanitize(code)), explain, send: false);

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Messenger fix assertion failed at line {line}");
    }
}
