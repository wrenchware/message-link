using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.App.Services.Helpers;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

// Google Messages and Google Voice fixes: pairing codes that cross the pipe, the avatar failure marker read only
// when it can matter, archive flushes that cannot miss a wake-up, a silent sign-in refresh that is put off rather than
// dropped and cannot loop, a Voice helper started again after it stops, and Voice list reads that are shared and never
// cache a summary a change made stale.
internal static class GoogleFixChecks
{
    private static readonly DateTimeOffset At = new(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        PairingCodes();
        PixelPlaceholder();
        PreviewSender();
        AvatarFailureMarker();
        await ArchiveFlushAsync();
        RecoveryGate();
        VoiceRestart();
        await VoiceChatReadsAsync();
        VoiceChangesInvalidateFirst();
        await IndexRestartAsync();
        Console.WriteLine("10 Google fix checks passed.");
    }

    // What the helper refuses with reaches the log and the lost-pairing handling as its own code, and nothing else
    // does.
    private static void PairingCodes()
    {
        static string Crossed(string code) => GoogleMessagesLog.Reason(new InvalidOperationException(HelperErrorCodes.Sanitize(code)));
        foreach (var code in new[] { "pairing_lost", "read_failed", "contacts_failed", "typing_failed", "delete_everyone_unsupported",
                     "pair_refused_3_32", "pair_no_devices", "pair_start_google_5" })
            Check(Crossed(code) == code);
        Check(Crossed("pair_x; private 12345678") == nameof(InvalidOperationException));
        // Why a read of one conversation failed (read_errors.go) reaches the log as its own word, and the read fails
        // exactly as history_failed does: same failure, same sentence, so naming the reason changes nothing a person
        // sees and no retry.
        var unnamed = GoogleReadFailure.Map(HelperErrorCodes.Sanitize("history_failed"));
        foreach (var code in new[] { "chat_not_returned", "chat_id_mismatch", "history_http_401", "history_http_403", "history_http_429",
                     "history_unexpected_type", "remote_unavailable", "phone_unavailable", "connection_closed", "network_unavailable",
                     "request_cancelled", "no_server_response", "history_failed" })
        {
            var named = GoogleReadFailure.Map(HelperErrorCodes.Sanitize(code));
            Check(Crossed(code) == code && named.Failure == unnamed.Failure && named.Message == unnamed.Message &&
                named.GetType() == unnamed.GetType() && named.Transient == unnamed.Transient);
        }
        // Which description of the conversation a send or a reaction was checked against reaches the log as one of two
        // words (conversation_cache.go), and nothing else the answer holds does.
        static string Source(string json) => GoogleMessagesLog.Conversation(System.Text.Json.JsonDocument.Parse(json).RootElement);
        Check(Source("""{"outcome":"pending","conversation":"cached"}""") == " conversation=cached" &&
            Source("""{"outcome":"accepted","conversation":"fetched"}""") == " conversation=fetched" &&
            Source("""{"outcome":"pending","conversation":"chat 12345678"}""") == "" && Source("""{"conversation":7}""") == "" &&
            Source("""{"outcome":"pending"}""") == "" && Source("""["cached"]""") == "" && Source("null") == "");
        // A send's error after the request reaches the log as its class only (send.go), and free text does not.
        static string Class(string json) => GoogleMessagesBackend.SendErrorClass(System.Text.Json.JsonDocument.Parse(json).RootElement);
        Check(Class("""{"outcome":"unknown","error":"connection_closed"}""") == " reason=connection_closed" &&
            Class("""{"outcome":"pending","error":"phone_unavailable"}""") == " reason=phone_unavailable" &&
            Class("""{"outcome":"unknown","error":"chat 12345678"}""") == " reason=" + nameof(InvalidOperationException) &&
            Class("""{"outcome":"pending"}""") == "" && Class("""{"error":7}""") == "");
        Check(GoogleReadFailure.Map(HelperErrorCodes.Sanitize("pairing_lost")).Failure == BackendFailure.AuthenticationRequired);
        // An attestation refusal crosses too, and says it cannot be retried rather than blaming a beta.
        Check(GooglePairingFailure.Message(HelperErrorCodes.Sanitize("pair_attestation_32"))?.Text.Contains("can't pass", StringComparison.Ordinal) == true);
        Console.WriteLine("PASS Google pairing codes, pairing_lost and why a conversation read failed cross the pipe into the log and their paths; free text does not");
    }

    // A group's list line names who wrote it, as Google does beside its words; the account's own and a one-to-one's
    // name nobody. The helper's previewSender reaches the row as the preview's sender, so the phone's line reads the
    // same before and after the conversation is read.
    private static void PreviewSender()
    {
        var group = new GoogleChat("group-chat", "Synthetic group", [new("a", "Sample A", false, "a"), new("b", "Sample B", false, "b")],
            "See you at nine", At, false, true, PreviewSender: "Sample");
        Check(GoogleModels.Map(group).Preview is { SenderName: "Sample", SenderId: "" });
        Check(GoogleModels.Map(group with { PreviewOutgoing = true }).Preview?.SenderName is null);
        Check(GoogleModels.Map(group with { Group = false }).Preview?.SenderName is null);
        Check(GoogleModels.Map(group with { PreviewSender = " " }).Preview?.SenderName is null);
        var json = System.Text.Json.JsonSerializer.Deserialize<GoogleChat>("""{"id":"g","title":"T","participants":[],"preview":"p","at":"2026-09-24T12:00:00Z","group":true,"previewSender":"Sample"}""",
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Check(json?.PreviewSender == "Sample");
        // The writer matched to the one participant by that first name, as the conversation's own messages name them,
        // and the line carries the way the conversation travels: the phone draws the newest message from it as it will
        // draw it once read.
        var named = group with { Participants = [new("a", "Sample Person", false, "a", First: "Sample"), new("b", "Other Person", false, "b", First: "Other")], Transport = "RCS" };
        Check(GoogleModels.Map(named).Preview is { SenderId: "a", SenderName: "Sample Person", Transport: "RCS" });
        Check(GoogleModels.Map(named with { Participants = [.. named.Participants, new("c", "Sample Other", false, "c", First: "Sample")] }).Preview is { SenderId: "", SenderName: "Sample" });
        Check(GoogleModels.Map(named with { Transport = "UNKNOWN" }).Preview?.Transport is null);
        Console.WriteLine("PASS a Google group's list line carries its writer's name from the helper; own lines and one-to-ones name nobody");
    }

    private static void PixelPlaceholder()
    {
        var chat = new GoogleChat("pixel-chat", "Synthetic", [new("peer", "Synthetic peer", false, "peer")],
            "", At, false, false, Transport: "RCS");
        var pixel = new GoogleMedia("pixel", "Synthetic.png", "image/png", 112, 1, 1, Thumbnail: true);
        var message = new GoogleMessage("pixel-message", chat.Id, "peer", "", At, "INCOMING_COMPLETE",
            Media: [pixel], Transport: "RCS");
        var mapped = GoogleModels.Map(message, chat);
        Check(mapped.IsHidden && !mapped.IsDeleted && mapped.Attachments.Count == 1);
        var photo = GoogleModels.Map(message with { Id = "photo", At = At.AddSeconds(12),
            Media = [pixel with { Id = "photo-media", Size = 104456, Width = 600, Height = 286 }] }, chat);
        var visible = new[] { mapped, photo }.Where(row => !row.IsHidden).ToArray();
        var loaded = visible.ToDictionary(row => row.Id);
        var rows = visible.Select(row => MessageLink.Presentation.ViewModels.MessageRow.Derive(row, null, GoogleModels.Map(chat), loaded)).ToArray();
        PhotoGroups.Apply(rows, "Google Messages");
        Check(rows.Length == 1 && rows[0].PhotoGroupMessages.Count == 0 && rows[0].Message.Attachments.Single().Width == 600);
        Check(ThreadPhotos.Collect([mapped, photo]).Length == 1);
        Console.WriteLine("PASS Google 112-byte single-pixel RCS placeholder stays in provider history but creates no second photo, collage or gallery entry");
        foreach (var ordinary in new[] {
            message with { Text = "A deliberately sent tiny image" },
            message with { ReplyTo = "original" },
            message with { Reactions = [new("👍", "peer")] },
            message with { Status = "OUTGOING_COMPLETE" },
            message with { Status = "INCOMING_AUTO_DOWNLOADING" },
            message with { Transport = "MMS" },
            message with { Media = [pixel with { FullSize = false }] },
            message with { Media = [pixel with { Thumbnail = false }] },
            message with { Media = [pixel with { Width = 0, Height = 0 }] },
            message with { Media = [pixel with { Width = 2 }] },
            message with { Media = [pixel with { Size = 113 }] },
            message with { Media = [pixel with { Mime = "image/jpeg" }] },
            message with { Media = [pixel with { Caption = "Caption" }] },
            message with { Media = [pixel with { Link = "https://example.com/" }] },
            message with { Media = [pixel, pixel with { Id = "other", Width = 600, Height = 286 }] }
        }) Check(!GoogleModels.Map(ordinary, chat).IsHidden);
        Console.WriteLine("PASS Google pixel filter retains text, replies, reactions, outgoing/MMS/pending media, previews, unknown sizes, ordinary photos and albums");
    }

    // The failure marker is skipped only where Decide's answer is the same either way, and that includes the common
    // case.
    private static void AvatarFailureMarker()
    {
        var skipped = 0;
        foreach (var photo in new[] { false, true })
            foreach (var noPhoto in new[] { false, true })
                foreach (var recentlyChecked in new[] { false, true })
                {
                    if (photo && noPhoto || AvatarCachePolicy.FailureMatters(photo, noPhoto, recentlyChecked)) continue;
                    skipped++;
                    Check(AvatarCachePolicy.Decide(photo, noPhoto, recentlyChecked, false) == AvatarCachePolicy.Decide(photo, noPhoto, recentlyChecked, true));
                }
        Check(skipped == 2 && !AvatarCachePolicy.FailureMatters(true, false, true) && AvatarCachePolicy.FailureMatters(true, false, false) &&
            AvatarCachePolicy.FailureMatters(false, false, true));
        Console.WriteLine("PASS Google avatars: the failure marker is read only when it can change the answer, not for a photo checked today");
    }

    // A write after a flush found nothing left always queues another, and everything written reaches disk in the end.
    private static async Task ArchiveFlushAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "native-messages-google-flush-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            // A third of the app's 1.5 s: still far longer than the step from remembering to reading FlushState below.
            var archive = new GoogleArchive(new MessageArchive(path, new Protector())) { FlushDelay = TimeSpan.FromMilliseconds(500) };
            Check(await archive.LoadAsync("account"));
            GoogleMessage Message(int n) => new("m" + n, "5", "p", "synthetic", At.AddSeconds(n), "INCOMING_COMPLETE");
            archive.RememberMessages("account", [Message(0)]);
            Check(archive.FlushState == (true, 1));
            // An explicit flush writes it; the delayed one still comes, finds nothing and stands down.
            await archive.FlushAsync();
            Check(archive.FlushState == (true, 0));
            await Until(() => archive.FlushState == (false, 0), "the archive's flush going quiet");
            archive.RememberMessages("account", [Message(1)]);
            Check(archive.FlushState == (true, 1));
            // Writers and explicit flushes interleaved with the delayed ones.
            var writers = Enumerable.Range(0, 2).Select(w => Task.Run(async () =>
            {
                for (var n = 2 + w; n < 60; n += 2)
                {
                    archive.RememberMessages("account", [Message(n)]);
                    if (n % 10 == 0) await archive.FlushAsync();
                    await Task.Delay(40);
                }
            })).ToArray();
            await Task.WhenAll(writers);
            await Until(() => archive.FlushState == (false, 0), "the archive's flush going quiet");
            var reopened = new GoogleArchive(new MessageArchive(path, new Protector()));
            Check(await reopened.LoadAsync("account") && Enumerable.Range(0, 60).All(n => reopened.Contains("m" + n)));
        }
        finally { try { File.Delete(path); } catch { } }
        Console.WriteLine("PASS Google archive: a write after the last flush queues another, and every write reaches disk in order");
    }

    // A refusal is put off while a dialog is open, a refresh runs or the spacing lasts, and a refresh that fails or
    // does not hold gets one more try, then none.
    private static void RecoveryGate()
    {
        var gate = new GoogleRecoveryGate();
        gate.NoteRefused(At);
        Check(gate.Decide(At, true, false, true, false) == (GoogleRecoveryVerdict.Defer, "dialog", GoogleRecoveryGate.Recheck));
        Check(gate.Decide(At, true, true, false, false) == (GoogleRecoveryVerdict.Defer, "busy", GoogleRecoveryGate.Recheck));
        Check(gate.Decide(At, false, false, false, false).Verdict == GoogleRecoveryVerdict.Skip && gate.Decide(At, true, false, false, true).Verdict == GoogleRecoveryVerdict.Skip);
        Check(gate.Decide(At, true, false, false, false).Verdict == GoogleRecoveryVerdict.Run);
        // Failed attempt: one more after the spacing, then no endless retry.
        gate.NoteAttempt(At);
        gate.NoteFailed();
        Check(gate.Decide(At.AddMinutes(1), true, false, false, false) == (GoogleRecoveryVerdict.Defer, "spacing", TimeSpan.FromMinutes(9)));
        Check(gate.Decide(At.AddMinutes(10), true, false, false, false).Verdict == GoogleRecoveryVerdict.Run);
        gate.NoteAttempt(At.AddMinutes(10));
        gate.NoteFailed();
        Check(gate.Decide(At.AddMinutes(30), true, false, false, false) == (GoogleRecoveryVerdict.Stop, "failed_again", TimeSpan.Zero));
        Check(gate.Decide(At.AddHours(5), true, false, false, false).Verdict == GoogleRecoveryVerdict.Stop);
        // A new expiry long after the last refresh starts afresh.
        gate.NoteRefused(At.AddHours(5));
        Check(gate.Decide(At.AddHours(5), true, false, false, false).Verdict == GoogleRecoveryVerdict.Run);

        // Connected but refused again within the hour counts as failed; twice stops. Held for longer, it does not
        // count.
        var held = new GoogleRecoveryGate();
        held.NoteRefused(At);
        held.NoteAttempt(At);
        held.NoteConnected(At.AddMinutes(1));
        held.NoteRefused(At.AddMinutes(2));
        Check(held.Decide(At.AddMinutes(2), true, false, false, false).Reason == "spacing");
        held.NoteAttempt(At.AddMinutes(11));
        held.NoteConnected(At.AddMinutes(11));
        held.NoteRefused(At.AddMinutes(12));
        Check(held.Decide(At.AddMinutes(30), true, false, false, false).Verdict == GoogleRecoveryVerdict.Stop);
        var lasting = new GoogleRecoveryGate();
        lasting.NoteAttempt(At);
        lasting.NoteConnected(At);
        lasting.NoteRefused(At.AddHours(2));
        Check(lasting.Decide(At.AddHours(2), true, false, false, false).Verdict == GoogleRecoveryVerdict.Run);
        // A refresh whose cookies were never used is not an attempt and leaves no spacing behind.
        var unused = new GoogleRecoveryGate();
        unused.NoteAttempt(At);
        unused.Withdraw();
        Check(unused.Decide(At.AddSeconds(1), true, false, false, false).Verdict == GoogleRecoveryVerdict.Run);
        Console.WriteLine("PASS Google sign-in refresh: deferred for a dialog, a refresh or the spacing, and after a failed one tried once more, then stopped");
    }

    // Paced like a Google Messages reconnect; never for an account signed out, replaced, shut down or connected again;
    // and one recovery at a time, so an auth recovery blocks a restart and the other way round.
    private static void VoiceRestart()
    {
        Check(Enumerable.Range(1, 6).Select(GoogleVoiceRestart.Pause).SequenceEqual(new[] { 15, 30, 60, 120, 300, 300 }.Select(s => TimeSpan.FromSeconds(s))));
        Check(GoogleVoiceRestart.Refusal(listed: true, disposed: false, connected: false) is null);
        Check(GoogleVoiceRestart.Refusal(listed: false, disposed: false, connected: false) == "gone" && GoogleVoiceRestart.Refusal(true, true, false) == "gone" &&
            GoogleVoiceRestart.Refusal(false, true, true) == "gone");
        Check(GoogleVoiceRestart.Refusal(listed: true, disposed: false, connected: true) == "connected");
        var ownership = new RecoveryOwnership();
        Check(ownership.TryBegin() && !ownership.TryBegin());
        ownership.End();
        Check(ownership.TryBegin());
        Console.WriteLine("PASS Google Voice restart: 15 s to 5 min, never for an account that is gone or connected, one recovery at a time");
    }

    // Callers that miss at once share one read; a read that began before a change is neither shared with a caller
    // reacting to it nor allowed to put the changed summary back, while the rest of what it read is still cached.
    private static async Task VoiceChatReadsAsync()
    {
        var chats = new System.Collections.Concurrent.ConcurrentDictionary<string, ChatSummary>(StringComparer.Ordinal);
        var reads = new GoogleVoiceChatReads(chats);
        var started = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new System.Collections.Concurrent.ConcurrentDictionary<long, (int Stale, int Joined)>();
        Task<ChatSummary[]> Read() => reads.Share("a", async read =>
        {
            Interlocked.Increment(ref started);
            await release.Task;
            var found = new[] { Chat("gvoice:a:1"), Chat("gvoice:a:2") };
            var stale = reads.Remember(found, read.Since);
            ended[read.Since] = (stale, reads.End("a", read));
            return found;
        });
        var first = Read();
        var second = Read();
        // Fixed: a second read that should not start has no event to wait for, only time for it to start.
        await Task.Delay(50);
        Check(Volatile.Read(ref started) == 1);
        // A change lands while the read runs: the next caller starts its own read.
        chats["gvoice:a:1"] = Chat("gvoice:a:1");
        reads.Invalidate("a", ["gvoice:a:1"]);
        Check(!chats.ContainsKey("gvoice:a:1"));
        var third = Read();
        // Fixed: a read that should not start yet has no event to wait for, only time for it to start.
        await Task.Delay(50);
        Check(Volatile.Read(ref started) == 2);
        release.SetResult();
        var results = await Task.WhenAll(first, second, third);
        Check(results.All(found => found.Length == 2) && ReferenceEquals(results[0], results[1]));
        // The first read left out the changed conversation (one stale, one caller joined it); every caller still got
        // it.
        Check(ended[0] == (1, 1) && ended[1] == (0, 0));
        Check(chats.ContainsKey("gvoice:a:2"));
        // A read that began after the change caches it again.
        var since = reads.Begin();
        Check(reads.Remember([Chat("gvoice:a:1")], since) == 0 && chats.ContainsKey("gvoice:a:1"));
        Console.WriteLine("PASS Google Voice list reads: shared while nothing changed, never caching a summary a change made stale");
    }

    // Every event a helper change raises finds the conversations it names already gone from the cache, so whoever
    // reacts reads afresh; an arrival with no message ids announces nothing new.
    private static void VoiceChangesInvalidateFirst()
    {
        var chats = new System.Collections.Concurrent.ConcurrentDictionary<string, ChatSummary>(StringComparer.Ordinal);
        foreach (var id in new[] { "1", "2", "3", "4" }) chats[GoogleVoiceModels.Qualify("a", id)] = Chat(GoogleVoiceModels.Qualify("a", id));
        var written = new List<(RealtimeKind Kind, bool Cached)>();
        var writer = new Watching(change => written.Add((change.Kind, (change.ChatId is { } chat ? [chat] : change.Ids ?? []).Any(chats.ContainsKey))));
        using var changes = System.Text.Json.JsonDocument.Parse("""{"chats":["1","2"],"messages":{"3":["m1","m2"],"4":[]}}""");
        GoogleVoiceChanges.Publish("a", changes.RootElement, new GoogleVoiceChatReads(chats), writer, At);
        Check(written.SequenceEqual([(RealtimeKind.MessageChanged, false), (RealtimeKind.ChatChanged, false)]));
        Check(chats.Keys.Count == 0 && writer.Last?.Ids?.SequenceEqual([GoogleVoiceModels.Qualify("a", "1"), GoogleVoiceModels.Qualify("a", "2")]) == true);
        Console.WriteLine("PASS Google Voice changes: the summaries are dropped before the change is announced");
    }

    // Turned off and on while the stopped run is still inside a call it lets finish: a fresh run follows it with a live
    // token, while turning it on over a live run starts nothing, and a stop refuses.
    private static async Task IndexRestartAsync()
    {
        var run = new GoogleIndexRun();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokens = new System.Collections.Concurrent.ConcurrentQueue<CancellationToken>();
        async Task Crawl(CancellationToken token) { tokens.Enqueue(token); await release.Task; }
        Check(run.Start(() => true, Crawl) == GoogleIndexStart.Started);
        Check(run.Start(() => true, Crawl) == GoogleIndexStart.AlreadyRunning);
        var stopped = run.Cancel();
        Check(run.Start(() => false, Crawl) == GoogleIndexStart.Refused);
        Check(run.Start(() => true, Crawl) == GoogleIndexStart.Queued && run.Start(() => true, Crawl) == GoogleIndexStart.AlreadyRunning);
        release.SetResult();
        await stopped;
        await Until(() => tokens.Count >= 2, "the queued run starting");
        Check(tokens.Count == 2 && tokens.First().IsCancellationRequested && !tokens.Last().IsCancellationRequested);
        await Until(() => !run.IsRunning, "the queued run ending");
        Check(!run.IsRunning && run.Start(() => true, Crawl) == GoogleIndexStart.Started);
        await run.Cancel();
        Console.WriteLine("PASS Google search indexing: off and on during a stopping run queues a fresh one behind it");
    }

    private sealed class Watching(Action<RealtimeEvent> seen) : System.Threading.Channels.ChannelWriter<RealtimeEvent>
    {
        public RealtimeEvent? Last { get; private set; }
        public override bool TryWrite(RealtimeEvent item) { seen(item); Last = item; return true; }
        public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }

    private static ChatSummary Chat(string id) => new(id, "account", "Synthetic", "Google Voice", "single", At, 0, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [new(id + ":person", "Synthetic person")], 1);
    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Google fix assertion failed at line {line}");
    }

    private sealed class Protector : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.ToArray());
    }
}
