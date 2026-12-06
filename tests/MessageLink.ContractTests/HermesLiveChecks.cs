using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using MessageLink.App.Services.Hermes;
using MessageLink.Core.Services;

// The real Hermes, on a throwaway test profile only, and only when asked: MESSAGES_HERMES_LIVE_ADDRESS (the
// base address), MESSAGES_HERMES_LIVE_PROFILE (the test profile) and MESSAGES_HERMES_LIVE_KEY_FILE (a file holding its
// key, read here and never printed). Hermes is not a contact, and the test profile exists for this. Never run against
// another profile.
[NotASuite("Run by hand only (--hermes-live), against a real test profile.")]
internal static class HermesLiveChecks
{

    public static async Task RunAsync()
    {
        var address = Environment.GetEnvironmentVariable("MESSAGES_HERMES_LIVE_ADDRESS")!;
        var profile = Environment.GetEnvironmentVariable("MESSAGES_HERMES_LIVE_PROFILE") ?? throw new InvalidOperationException("MESSAGES_HERMES_LIVE_PROFILE is not set.");
        var key = File.ReadAllText(Environment.GetEnvironmentVariable("MESSAGES_HERMES_LIVE_KEY_FILE")!).Trim();
        var chat = HermesIds.Chat(profile);
        var root = Path.Combine(Path.GetTempPath(), "messages-hermes-live-" + Guid.NewGuid().ToString("N"));
        var events = new ConcurrentQueue<RealtimeEvent>();
        var typing = new ConcurrentQueue<TypingUpdate>();
        var log = new ConcurrentQueue<string>();
        HermesBackend backend = null!;
        var stop = new CancellationTokenSource();
        Task feed = Task.CompletedTask, watch = Task.CompletedTask;
        // A backend over the one folder, as a server start makes it: a second one follows what the first left open.
        void Start()
        {
            backend = new HermesBackend(new HermesChecks.Protector(), new HermesStore(root, new HermesChecks.Protector()), log: log.Enqueue) { AcceptWait = TimeSpan.FromSeconds(30) };
            var token = stop.Token;
            feed = Task.Run(() => backend.RunAsync((change, _) => { events.Enqueue(change); return Task.CompletedTask; }, token));
            watch = Task.Run(async () => { try { await foreach (var update in backend.WatchAsync(token)) typing.Enqueue(update); } catch (OperationCanceledException) { } });
        }
        Start();
        try
        {
            await backend.ConfigureAsync(address, [new(profile, key)]);
            await Until(() => backend.State.Agents.Single().Status != "unchecked", TimeSpan.FromSeconds(30), "the first check");
            Check(backend.State.Agents.Single() is { Status: "connected", Title: { Length: > 0 } }, "the profile answers and names itself: " + backend.State.Agents.Single().Status);
            Console.WriteLine($"PASS Hermes live: {profile} connected, titled from /v1/models");

            await backend.SendTextAsync(chat, "Automated test from Message Link. Remember the code word HERON. Reply with just: ok");
            await Until(() => events.Count(e => e.IsNewMessage == true) >= 1, TimeSpan.FromMinutes(3), "the first reply");
            await backend.SendTextAsync(chat, "Automated test. Run a terminal command that prints the UTC date, then reply with only the code word I gave you.");
            await Until(() => events.Count(e => e.IsNewMessage == true) >= 2, TimeSpan.FromMinutes(3), "the second reply");
            var messages = (await backend.GetMessagesAsync(chat)).Items;
            Check(messages.Last().Text?.Contains("HERON", StringComparison.OrdinalIgnoreCase) == true, "the session remembered the first turn with only the new one sent");
            Check(events.Count(e => e.ChatId == chat && e.IsNewMessage == false) > 2, "replies filled in as they streamed");
            Console.WriteLine($"PASS Hermes live: continuity over one session; tool line seen={(typing.Any(t => t.Participants.Any(p => p.Status is not null)) ? 1 : 0)}");

            // Runs: the server stops mid-reply, and the next start follows the run from its cursor, sending nothing,
            // until the whole reply.
            await backend.SendTextAsync(chat, "Automated test. Write the numbers from 1 to 80, one per line, then the word done.");
            await Until(() => backend.RepliesAsync().GetAwaiter().GetResult().Count == 1 && events.Any(e => e.ChatId == chat && e.IsNewMessage == false), TimeSpan.FromMinutes(2), "the reply begun");
            stop.Cancel();
            await backend.CloseAsync();
            try { await Task.WhenAll(feed, watch); } catch (OperationCanceledException) { }
            stop = new CancellationTokenSource();
            Start();
            await Until(() => log.Any(l => l.StartsWith("hermes run resumed", StringComparison.Ordinal)), TimeSpan.FromSeconds(30), "the run followed again");
            await Until(() => log.Any(l => l.StartsWith("hermes reply outcome=", StringComparison.Ordinal) && l.Contains(" resumed=1", StringComparison.Ordinal)), TimeSpan.FromMinutes(3), "the resumed reply's end");
            var whole = (await backend.GetMessagesAsync(chat)).Items.Last(m => !m.IsOutgoing && m.Type is null);
            Check(log.Any(l => l.StartsWith("hermes reply outcome=stop", StringComparison.Ordinal) && l.Contains(" resumed=1", StringComparison.Ordinal)) && whole.Text?.Contains("done", StringComparison.OrdinalIgnoreCase) == true,
                "the whole reply after the restart");
            Console.WriteLine("PASS Hermes live: a reply outlived a restart of the server and arrived whole, nothing sent again");

            // Stop: exactly the open run, and the conversation says the person stopped it.
            await backend.SendTextAsync(chat, "Automated test. Write the numbers from 1 to 300, one per line, slowly, then the word done.");
            await Until(() => backend.RepliesAsync().GetAwaiter().GetResult().Count == 1, TimeSpan.FromMinutes(2), "the run open");
            var open = (await backend.RepliesAsync()).Single();
            Check(await backend.StopReplyAsync(profile, open.RunId), "Hermes asked to stop the run");
            await Until(() => backend.GetMessagesAsync(chat).GetAwaiter().GetResult().Items.Last().Text is "You stopped this reply." or "Hermes stopped this reply.", TimeSpan.FromMinutes(2), "the stop's line");
            Check((await backend.GetMessagesAsync(chat)).Items.Last().Text == "You stopped this reply." && (await backend.RepliesAsync()).Count == 0, "said as the person's stop");
            Console.WriteLine("PASS Hermes live: Stop ended the reply Hermes was working on");

            var baseline = events.Count(e => e.IsNewMessage == true);
            await backend.NewConversationAsync(chat);
            await backend.SendTextAsync(chat, "Automated test. What code word did I give you earlier? If you do not know, reply with just: none");
            await Until(() => events.Count(e => e.IsNewMessage == true) >= baseline + 1, TimeSpan.FromMinutes(3), "the reply after a new conversation");
            var fresh = (await backend.GetMessagesAsync(chat)).Items.Last();
            Console.WriteLine($"PASS Hermes live: new conversation; the old word {(fresh.Text?.Contains("HERON", StringComparison.OrdinalIgnoreCase) == true ? "was still known (Hermes memory, not the session)" : "was gone")}");

            // A 1x1 PNG.
            var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8/5+hHgAHggJ/PchI7wAAAABJRU5ErkJggg==");
            await backend.SendAsync(chat, new AttachmentFile("dot.png", "image/png", png.Length, _ => Task.FromResult<Stream>(new MemoryStream(png))), caption: "Automated test. Reply with just: seen");
            await Until(() => events.Count(e => e.IsNewMessage == true) >= baseline + 2, TimeSpan.FromMinutes(3), "the reply to a picture");
            var notes = (await backend.GetMessagesAsync(chat)).Items.Where(m => m.Type == "system" && m.Text is not ("New conversation" or HermesBackend.Greeting or "You stopped this reply.")).Select(m => m.Text).ToArray();
            Check(notes.Length == 0, "no note: every turn went through: " + string.Join(" | ", notes));
            Console.WriteLine("PASS Hermes live: a picture as an image_url part");

            // Approvals (protocol 32): a recursive delete of a folder under /tmp that doesn't exist, which Hermes's
            // dangerous-command check holds. Denied the first time, approved the second (deleting nothing). Hermes's
            // smart mode may let it through unasked; then there is nothing to answer, and it says so.
            async Task<bool> HeldAsync(bool approve)
            {
                var known = (await backend.GetMessagesAsync(chat)).Items.Select(m => m.Id).ToHashSet();
                await backend.SendTextAsync(chat, "Automated test from Message Link. Use the terminal tool to run exactly this command and nothing else: " +
                    "rm -rf /tmp/messagelink-approval-check . Then reply with one word: ran or refused.");
                // Hermes's own new messages since the send: the request, and the reply (done once it is no longer
                // filling in).
                async Task<MessageLink.Core.Messaging.ChatMessage[]> NewAsync() => [.. (await backend.GetMessagesAsync(chat)).Items.Where(m => !known.Contains(m.Id) && !m.IsOutgoing)];
                bool Replied(IEnumerable<MessageLink.Core.Messaging.ChatMessage> fresh) =>
                    fresh.Any(m => m.Type is null && events.Any(e => e.IsNewMessage == true && e.Ids?.Contains(m.Id) == true));
                MessageLink.Core.Messaging.ChatMessage? held = null;
                await Until(() =>
                {
                    var fresh = NewAsync().GetAwaiter().GetResult();
                    held = fresh.LastOrDefault(m => m.Type == "approval");
                    return held is not null || Replied(fresh);
                }, TimeSpan.FromMinutes(3), "a held command or the reply");
                if (held is null) return false;
                // Only exactly the command asked for is ever approved: anything else the model wrote is denied, and the
                // check fails.
                if (held.Approval!.Command.Trim() != "rm -rf /tmp/messagelink-approval-check")
                {
                    await backend.AnswerApprovalAsync(chat, held.Id, approve: false);
                    Check(false, "Hermes asked to run something other than the command given; denied");
                }
                var state = await backend.AnswerApprovalAsync(chat, held.Id, approve);
                Check(state == (approve ? MessageLink.Core.Messaging.AgentApprovalStates.Approved : MessageLink.Core.Messaging.AgentApprovalStates.Denied), "answered: " + state);
                await Until(() => Replied(NewAsync().GetAwaiter().GetResult()), TimeSpan.FromMinutes(3), "the reply after the answer");
                return true;
            }
            if (!await HeldAsync(approve: false)) Console.WriteLine("INFO Hermes live: the command wasn't held for approval (Hermes's smart approvals let it through); nothing to answer");
            else
            {
                var heldAgain = await HeldAsync(approve: true);
                Check(!string.Join("\n", log).Contains("messagelink-approval-check", StringComparison.Ordinal), "the command is never logged");
                Console.WriteLine($"PASS Hermes live: a held command shown and denied, and Hermes answered after it; {(heldAgain ? "held again and approved" : "not held the second time")}");
            }

            // Phase 2: a report reaches the next turn. Delivered straight into this backend (no network door); only the
            // turn is live.
            var word = new string([.. System.Security.Cryptography.RandomNumberGenerator.GetBytes(8).Select(b => (char)('A' + b % 26))]);
            var reportHash = AgentReportRules.Hash(await backend.IssueReportTokenAsync(profile));
            // Every event from here: the report's own arrival is one too, and it holds the word, so only a new message
            // that isn't the report counts as the answer.
            var before = events.Count;
            var delivered = await backend.DeliverReportAsync(reportHash, AgentReportRules.Clean($"Automated test report. The code word is {word}."), null);
            Check(delivered.Outcome == AgentReportOutcome.Delivered, "the report delivered: " + delivered.Outcome);
            await backend.SendTextAsync(chat, "What did the report say? Answer with the word it contained.");
            bool IsReply(RealtimeEvent e) => e.IsNewMessage == true && e.Ids is { Count: > 0 } ids && !ids.Contains(delivered.MessageId!);
            await Until(() => events.Skip(before).Any(IsReply), TimeSpan.FromMinutes(3), "the reply about the report");
            var replyId = events.Skip(before).First(IsReply).Ids![0];
            var answer = (await backend.GetMessagesAsync(chat)).Items.Single(m => m.Id == replyId);
            Check(!answer.IsOutgoing && answer.Id != delivered.MessageId, "the answer is Hermes's reply, not the report");
            Check(answer.Text?.Contains(word, StringComparison.OrdinalIgnoreCase) == true, "Hermes answered with the report's word");
            Check(!string.Join("\n", log).Contains(word, StringComparison.Ordinal), "the report's word is never logged");
            await backend.TurnOffReportsAsync(profile);
            Console.WriteLine("PASS Hermes live: a report went with the next message and Hermes answered about it");

            await backend.ConfigureAsync(address, [new(profile, "not-the-key")]);
            await Until(() => backend.State.Agents.Single().Status == "key_rejected", TimeSpan.FromSeconds(30), "the wrong key refused");
            Check(!string.Join("\n", log).Contains(key, StringComparison.Ordinal), "the key is never logged");
            Console.WriteLine("PASS Hermes live: a wrong key is refused and named so");
        }
        finally
        {
            stop.Cancel();
            await backend.CloseAsync();
            try { await Task.WhenAll(feed, watch); } catch (OperationCanceledException) { }
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HermesLiveChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static async Task Until(Func<bool> condition, TimeSpan patience, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > patience) throw new TimeoutException("Waited too long for " + what);
            await Task.Delay(50);
        }
    }
}
