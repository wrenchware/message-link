using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.Instagram;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.App.Services.Helpers;

// Launch-time handling: a service still connecting is waited for, never taken as a failure or an answer, and what was
// asked of it a few seconds too early is asked again once it has connected. Synthetic ids and bytes only.
internal static class LaunchWaitingChecks
{
    public static async Task RunAsync()
    {
        await SkippedCallsAsync();
        InstagramWaits();
        AvatarWaits();
        await AvatarReaderWaitsAsync();
        await GoogleWaitsAsync();
        Sources();
    }

    // Before Google connects, an avatar read and a link card request each fail as waiting (NotReady), never as failed,
    // so neither is remembered as a failure and a conversation opened at launch asks for its link cards again.
    private static async Task GoogleWaitsAsync()
    {
        using var backend = new GoogleMessagesBackend(null!, null!, null!, null!);
        Check(await WaitingFailure(() => backend.AvatarCallAsync("chat", default)));
        Check(await WaitingFailure(() => backend.LoadLinkPreviewsAsync("google-direct:chat", ["m1"])));
        Console.WriteLine("PASS Google's avatars and link cards say waiting, not failed, before Google connects");
    }

    private static async Task<bool> WaitingFailure(Func<Task> call)
    {
        try { await call(); return false; }
        catch (BackendException failure) { return failure.Failure == BackendFailure.NotReady && failure.Waits; }
    }

    // A call skipped because the pipe was busy comes back as {"skipped":true}, the shape its callers test for, instead
    // of throwing KeyNotFoundException out of HelperConnection; a real reply is never taken for one.
    private static async Task SkippedCallsAsync()
    {
        var frames = new List<JsonElement>();
        var requests = new HelperRequests((frame, _) => { lock (frames) frames.Add(JsonSerializer.Deserialize<JsonElement>(frame)); return Task.CompletedTask; }, () => { });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var backlog = Enumerable.Range(0, 64).Select(_ => requests.CallAsync("ui.mediaRead", null, deadline.Token)).ToArray();
        var skipped = await requests.CallAsync("ui.linkPreviews", null, deadline.Token, skipIfBusy: true);
        Check(HelperRequests.IsSkipped(skipped));
        var unwrapped = HelperConnection.Unwrap("ui.linkPreviews", skipped);
        // Exactly what GoogleMessagesBackend.HistoryIndex and .PriorityCatchUp look for.
        Check(unwrapped.ValueKind == JsonValueKind.Object && unwrapped.TryGetProperty("skipped", out var flag) && flag.ValueKind == JsonValueKind.True);
        // A reply carries its id; one whose result happens to say "skipped" (a backup's counts) is still a result.
        var counted = JsonSerializer.SerializeToElement(new { id = 7, result = new { skipped = true, added = 2 } });
        Check(!HelperRequests.IsSkipped(counted) && HelperConnection.Unwrap("backup.import", counted).GetProperty("added").GetInt32() == 2);
        Check(HelperConnection.Unwrap("ui.mediaRead", JsonSerializer.SerializeToElement(new { id = 8, result = "ok" })).GetString() == "ok");
        try { HelperConnection.Unwrap("ui.mediaRead", JsonSerializer.SerializeToElement(new { id = 9, error = "media_unavailable" })); Check(false); }
        catch (InvalidOperationException failure) { Check(failure.Message == "media_unavailable"); }
        requests.Close();
        foreach (var call in backlog) { try { await call; } catch (IOException) { } }

        // Asked again a moment later while busy, and given up after the last try for the caller to leave for later.
        var answers = new Queue<JsonElement>([HelperRequests.Skipped, HelperRequests.Skipped, JsonSerializer.SerializeToElement(new { queued = 3 })]);
        var asked = 0;
        Check(await GoogleSkippedCalls.TryAsync(_ => { asked++; return Task.FromResult(answers.Dequeue()); }, 3, deadline.Token, _ => TimeSpan.Zero) && asked == 3);
        asked = 0;
        Check(!await GoogleSkippedCalls.TryAsync(_ => { asked++; return Task.FromResult(HelperRequests.Skipped); }, 3, deadline.Token, _ => TimeSpan.Zero) && asked == 4);
        Console.WriteLine("PASS A helper call skipped while the pipe is busy reads as skipped, never as a failure, and link cards ask again before giving way");
    }

    // Instagram before it connects: waiting while a helper runs or something will reconnect it, refused only once
    // Instagram refused the session or nothing will. The log says when a waiting spell began and how it ended, in
    // counts.
    private static void InstagramWaits()
    {
        Check(InstagramWaiting.Waits(helperRunning: true, reconnectComing: false, closing: false, refusedWith: null));
        Check(InstagramWaiting.Waits(helperRunning: false, reconnectComing: true, closing: false, refusedWith: null));
        Check(!InstagramWaiting.Waits(helperRunning: false, reconnectComing: true, closing: true, refusedWith: null));
        Check(!InstagramWaiting.Waits(helperRunning: true, reconnectComing: true, closing: false, refusedWith: "checkpoint_required"));
        Check(!InstagramWaiting.Waits(helperRunning: false, reconnectComing: false, closing: false, refusedWith: null));

        var tally = new InstagramWaitTally();
        Check(tally.Settle("connected") is null);
        Check(tally.Answered("media") == "instagram waiting first=media");
        Check(tally.Answered("media") is null && tally.Answered("read") is null && tally.Answered("anything else") is null);
        var waited = tally.Settle("connected")!;
        Check(waited.StartsWith("instagram waited answered=4 reads=1 media=2 sends=0 other=1 ms=", StringComparison.Ordinal) && waited.EndsWith(" then=connected", StringComparison.Ordinal));
        Check(Regex.IsMatch(waited, "^instagram waited( [a-z]+=[a-z0-9_]+)+$"));
        Check(tally.Settle("connected") is null);
        Check(tally.Answered("send") == "instagram waiting first=send");
        Check(tally.Settle("abandoned")!.EndsWith("then=abandoned", StringComparison.Ordinal));
        Console.WriteLine("PASS Instagram asked before it connects is waiting while a reconnect is coming, and refused only once nothing will reconnect it");
    }

    // An avatar asked of a service before it connected waits for that service's Connected and is asked once then.
    private static void AvatarWaits()
    {
        Check(AvatarConnectRetry.Service("messenger:thread", null) == AvatarConnectRetry.Messenger);
        Check(AvatarConnectRetry.Service(null, "messenger-media:avatar") == AvatarConnectRetry.Messenger);
        Check(AvatarConnectRetry.Service(null, "google-avatar:12|34") == AvatarConnectRetry.Google);
        Check(AvatarConnectRetry.Service("google-direct:12", "google-avatar:12") == AvatarConnectRetry.Google);
        Check(AvatarConnectRetry.Service(null, "instagram-media:abc") == AvatarConnectRetry.Instagram);
        Check(AvatarConnectRetry.Service("gvoice:0123456789abcdef:t.1", null) == AvatarConnectRetry.Voice);
        Check(AvatarConnectRetry.Service(null, "gvoice-media:0123456789abcdef:avatar:x") == AvatarConnectRetry.Voice);
        Check(AvatarConnectRetry.Service(null, "elsewhere:x") is null && AvatarConnectRetry.Service(null, null) is null);
        Check(AvatarConnectRetry.ServiceOf("gvoice:0123456789abcdef:") == AvatarConnectRetry.Voice && AvatarConnectRetry.ServiceOf("instagram:") == AvatarConnectRetry.Instagram);
        Check(AvatarConnectRetry.Diagnostic(AvatarConnectRetry.Voice) == "voice" && AvatarConnectRetry.Diagnostic("gvoice:0123456789abcdef:") == "other");

        var waits = new AvatarConnectWaits<object>();
        var row = new object();
        var asked = waits.Stamp;
        Check(!waits.Wait(row, AvatarConnectRetry.Messenger, asked, 1));
        // Waiting again replaces the token rather than asking twice.
        Check(!waits.Wait(row, AvatarConnectRetry.Messenger, asked, 2));
        // Another service connecting asks nothing of it.
        Check(waits.Connected("google-direct:").Count == 0 && waits.Waiting(AvatarConnectRetry.Messenger) == 1);
        var due = waits.Connected("messenger:");
        Check(due.Count == 1 && ReferenceEquals(due[0].Item, row) && due[0].Token == 2);
        // Once per connect: the next connect has nothing for it unless it waited again.
        Check(waits.Connected("messenger:").Count == 0);
        // A connect between the question and the waiting answer is not missed: ask now, keep nothing.
        var before = waits.Stamp;
        waits.Connected("instagram:");
        Check(waits.Wait(row, AvatarConnectRetry.Instagram, before, 3) && waits.Waiting(AvatarConnectRetry.Instagram) == 0);
        Check(!waits.Wait(row, AvatarConnectRetry.Instagram, waits.Stamp, 4) && waits.Connected("instagram:").Count == 1);
        // Every Google Voice account's connect is Voice's.
        Check(!waits.Wait(row, AvatarConnectRetry.Voice, waits.Stamp, 5) && waits.Connected("gvoice:0123456789abcdef:").Count == 1);
        // Bounded per connect; the rest are asked at the next.
        var many = Enumerable.Range(0, AvatarConnectWaits<object>.PerConnect + 5).Select(_ => new object()).ToArray();
        foreach (var item in many) waits.Wait(item, AvatarConnectRetry.Google, waits.Stamp, 0);
        Check(waits.Connected("google-direct:").Count == AvatarConnectWaits<object>.PerConnect && waits.Connected("google-direct:").Count == 5);
        GC.KeepAlive(many);
        // Held weakly: a row that is gone is not kept alive by waiting, and is not asked.
        WaitWithNothingHeld(waits);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Check(waits.Connected("instagram:").Count == 0);
        Console.WriteLine("PASS An avatar asked before its service connected waits for that service and is asked once when it connects");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void WaitWithNothingHeld(AvatarConnectWaits<object> waits) => waits.Wait(new object(), AvatarConnectRetry.Instagram, waits.Stamp, 0);

    // The avatar reader says which service it waited for, keeps nothing for it, and a kept picture whose check finds
    // the service still connecting is kept rather than dropped.
    private static async Task AvatarReaderWaitsAsync()
    {
        var cachePath = Path.Combine(HarnessIsolation.DataRoot, "native-messages-avatar-wait-" + Guid.NewGuid().ToString("N") + ".db");
        var disk = new MessageLink.Storage.MediaDiskCache(cachePath, new Protector(), 2 * 1024 * 1024);
        var chats = new Chats();
        var media = new Media();
        var tokens = new Tokens();
        using (var reader = new ProviderAvatarReader(chats, media, tokens, disk) { RefreshDelay = TimeSpan.FromHours(1) })
        {
            var read = await reader.ReadOrWaitAsync("messenger:thread-one", "messenger-media:avatar-one", default);
            Check(read.Bytes is null && read.WaitingFor == AvatarConnectRetry.Messenger);
            Check(await reader.ReadKeptAsync("messenger:thread-one", "messenger-media:avatar-one", default, check: false) is null);
            // The conversation itself cannot be read yet and nothing came with it: still the conversation's service.
            chats.Waiting = true;
            read = await reader.ReadOrWaitAsync("instagram:account:chat:thread", null, default);
            Check(read.Bytes is null && read.WaitingFor == AvatarConnectRetry.Instagram);
            chats.Waiting = false;
            // Connected: the same ask is answered and nothing says waiting.
            media.Connected = true;
            read = await reader.ReadOrWaitAsync("messenger:thread-one", "messenger-media:avatar-one", default);
            Check(read.Bytes is [1, 2, 3] && read.WaitingFor is null);
            // A service that answers "no picture" is an answer, not a wait.
            read = await reader.ReadOrWaitAsync("messenger:thread-two", "messenger-media:none", default);
            Check(read.Bytes is null && read.WaitingFor is null);
            // Kept under the conversation for the check below.
            Check(await reader.ReadAsync("google-direct:kept", "google-media:kept", default) is [1, 2, 3]);
        }
        media.Connected = false;
        media.Requests.Clear();
        var changed = false;
        using (var checking = new ProviderAvatarReader(chats, media, tokens, disk) { RefreshDelay = TimeSpan.Zero })
        {
            checking.Changed += (_, _) => changed = true;
            Check(await checking.ReadAsync("google-direct:kept", "google-media:renamed", default) is [1, 2, 3]);
            await Until(() => media.Requests.Contains("google-media:renamed"), "the renamed picture being asked for");
            // Fixed: the reader gives no signal that it has finished with the picture; a change it should not report would arrive after a moment.
            await Task.Delay(200);
        }
        using (var after = new ProviderAvatarReader(chats, media, tokens, disk) { RefreshDelay = TimeSpan.FromHours(1) })
            Check(!changed && await after.ReadKeptAsync("google-direct:kept", "google-media:renamed-again", default, check: false) is [1, 2, 3]);
        try { File.Delete(cachePath); } catch { }
        Console.WriteLine("PASS The avatar reader names the service it waited for, keeps nothing for it, and keeps a kept picture its service could not check yet");
    }

    // The paths that cannot run here without a helper, held to the rule in their source.
    private static void Sources()
    {
        var avatars = Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleMediaBackend.Avatars.cs");
        var waits = avatars.IndexOf("catch (BackendException ex) when (ex.Waits) { Interlocked.Increment(ref avatarNotReady); throw; }", StringComparison.Ordinal);
        Check(waits > 0 && waits < avatars.IndexOf("catch (BackendException ex) { bytes = null;", StringComparison.Ordinal));
        var instagram = Source("src/MessageLink.Backends/Services/Instagram/InstagramBackend.cs");
        Check(instagram.Contains("InstagramWaiting.Waits(helper is not null, reconnectComing, Helper.IsClosing, RefusedWith())", StringComparison.Ordinal)
            && !instagram.Contains("static BackendException NotConnected()", StringComparison.Ordinal));
        Console.WriteLine("PASS Google's avatar errors and Instagram's reads say waiting, not failed, before they connect");
    }

    private static string Source(string path) => File.ReadAllText(Path.Combine(RepositoryRoot(), path));
    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }
    private static void Check(bool condition, [CallerLineNumber] int line = 0)
    { if (!condition) throw new Exception($"Launch waiting regression at LaunchWaitingChecks.cs:{line}"); }

    private sealed class Chats : IChatReader
    {
        public bool Waiting;
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Waiting
            ? throw new BackendException(BackendFailure.NotReady, $"Synthetic service is connecting.")
            : Task.FromResult(new ChatSummary(chatId, "account", "Synthetic", "Synthetic", "single", null, 0, false, false, false, false,
                null, null, [], null, null, ChatCapabilities.Unknown, [], 0));
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
    private sealed class Media : IMediaReader
    {
        public volatile bool Connected;
        public readonly List<string> Requests = [];
        public Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
        {
            lock (Requests) Requests.Add(attachment.SourceUrl!);
            if (!Connected) throw new BackendException(BackendFailure.NotReady, $"Synthetic service is connecting.");
            return Task.FromResult<byte[]>(attachment.SourceUrl!.EndsWith("none", StringComparison.Ordinal) ? [] : [1, 2, 3]);
        }
    }
    private sealed class Tokens : IAccessTokenStore
    {
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<string?>("synthetic-account");
    }
    private sealed class Protector : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.ToArray());
    }
}
