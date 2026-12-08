using System.Text;
using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.Helpers;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Storage;

namespace MessageLink.App.Services.Instagram;

/// <summary>
/// Instagram Direct. Conversations, participants, history and media come through the instagram-helper process, and
/// so do sending, attachments, replying, reacting, editing, taking a message back, marking read, typing in both
/// directions, finding somebody to write to and opening the conversation with them. Changing a conversation's
/// settings and accepting a message request do not exist there.
/// </summary>
/// <remarks>
/// What is not implemented is absent rather than disabled: those methods do not exist on the other side of the pipe,
/// and the helper's <c>--read-only</c> mode cannot mutate at all, so any diagnostic run in it stays provably
/// incapable of changing the account even though the application can send.
///
/// Starting a conversation is a lookup rather than a creation, because that is all Instagram offers: see
/// <see cref="InstagramBackend"/>'s directory half for what that means for a pair who have never written to
/// each other.
/// </remarks>
internal sealed partial class InstagramBackend : IChatBackend, IChatReader, IRealtimeFeed, IMessageSender, IReadStateWriter, IMessageActions, IMessageMutations, IAttachmentBackend, IDisposable, IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan ListFreshness = TimeSpan.FromSeconds(3);

    private readonly InstagramSessionStore store;
    // Bounded and dropping the oldest; a drop reaches the reader as a resync.
    private readonly RealtimeBuffer realtime = new(256, line => InstagramLog.Write("instagram " + line));

    // The helper calls go to now, as the slot holds it.
    private HelperConnection? helper => Helper.Current;
    private InstagramIdentity? identity;
    private InstagramChat[] chats = [];
    private DateTimeOffset chatsReadAt;
    private bool restored;
    // A helper has connected in this run: the list the app last held is then this run's, not the saved one.
    private bool connectedOnce;
    // Whether something will reconnect Instagram without the user: the launch restore while it runs, or a recovery
    // scheduled after a helper stopped. True from the start when a session is saved, so a conversation opened at launch
    // says "reconnecting" from the first moment rather than "not connected" and then "reconnecting".
    private volatile bool reconnectComing;
    // The newest message the poll has already considered in each conversation. The poll's alone: the list's own reads
    // replace `chats`, and an arrival they absorbed was one the poll never saw move.
    private Dictionary<string, InstagramNewest> considered = new(StringComparer.Ordinal);
    // What this session knows of its conversations: messages read, glimpses of arrivals, held newest pages, read
    // positions, and the order reads began in. Every event is told to it once.
    private readonly InstagramSessionKnowledge knowledge = new();
    // The code Instagram refused the session with, which stopped the poll. Cleared by the next connection.
    private volatile string? refused;

    internal ProviderAccountSlot Slot { get; }
    private static string DefaultRoot => AppPaths.Combine("Instagram");
    private readonly IAppPresence presence;

    public InstagramBackend(IStateProtector protector, IAppPresence appPresence, InstagramSessionStore? sessions = null, ProviderAccountSlot? accountSlot = null)
    {
        Slot = accountSlot ?? ProviderAccountSlot.Legacy;
        newestReads = new(knowledge);
        ReadMarks = new(knowledge);
        presence = appPresence;
        store = sessions ?? new InstagramSessionStore(Slot.PathFor("Instagram"), protector);
        // Run in app mode (--app); its default mode contacts nothing.
        Helper = new("instagram", "instagram-helper", 2,
            () => new BackendException(BackendFailure.Unsupported, HelperStartFailure.OutOfDateSentence),
            (code, fields) =>
            {
                InstagramLog.Write($"instagram connect start_failed {fields}");
                return new HelperStartException(code);
            }, "--app");
        Helper.Recovery.Serve(HelperRecoveryPolicy.Instagram, new Recoverable(this));
        Typing = new(Helper, () => IsConnected, TypistName, TypingHeardEnds.WithItsHelper, sends: new(TypingIdle, SendTypingAsync));
        // The limits kept from earlier runs first: a session held after an account check is not reconnected by anything
        // but a new sign-in.
        LoadGuard();
        reconnectComing = store.HasSession && refused is null;
    }

    /// <summary>Whether Instagram is signed in, for the startup decisions made before a backend is built.</summary>
    public static bool AnySavedSession => InstagramSessionStore.Exists(DefaultRoot);

    public event EventHandler? ChatsChanged;

    /// <summary>
    /// Raised when nothing will reconnect Instagram any more without the user, so what an open conversation says about
    /// sending can change from "reconnecting" to "not connected". Raised on whichever thread decided it.
    /// </summary>
    internal event EventHandler? ReconnectAbandoned;

    // Who expects the automatic reconnect now: each expectation takes the next number, and only the newest may end it.
    // A recovery or a restore that stood aside, failed or gave up ends only its own, never the one a later stop's
    // recovery took over, which would say "not connected" while that recovery is still to come.
    private readonly object reconnectGate = new();
    private long reconnectOwner;

    /// <summary>
    /// An automatic reconnect is on its way: the launch restore's, a restart's, or the recovery of a helper that
    /// stopped by itself. What it returns is the only thing that ends this expectation (<see cref="ReconnectEnded"/>),
    /// unless a newer one has taken it over.
    /// </summary>
    internal ReconnectExpected ExpectReconnect()
    {
        lock (reconnectGate)
        {
            reconnectComing = true;
            return new(++reconnectOwner);
        }
    }

    /// <summary>The automatic reconnect <paramref name="expected"/> named is over: connected, or given up. Nothing
    /// changes when a newer expectation has taken over since.</summary>
    internal void ReconnectEnded(ReconnectExpected expected) => EndReconnect(expected.Owner);

    // Ends the expectation its owner holds, or whichever is held when owner is null (a stop that will not be recovered,
    // which is newer than any). Said as abandoned only when it was on its way and nothing is connected.
    private void EndReconnect(long? owner)
    {
        bool was;
        lock (reconnectGate)
        {
            if (owner is { } held && held != reconnectOwner) return;
            was = reconnectComing;
            reconnectComing = false;
        }
        if (was && !IsConnected)
        {
            WaitEnded("abandoned");
            ReconnectAbandoned?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Why the last resume found no session to use, as one fixed word from the store, or null when it found one. Only
    /// meaningful straight after <see cref="ResumeAsync"/> answered -1.
    /// </summary>
    internal string? SavedSessionProblem { get; private set; }

    public bool IsConnected => Helper.IsReady && identity is not null;

    /// The account this session is signed in as, named by <see cref="InstagramAccount"/>. Null until a session
    /// starts, and null rather than a guess where Instagram named neither.
    internal string? AccountName { get; private set; }
    public bool HasSavedSession => store.HasSession;


    public Task<BackendInfo> DiscoverAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new BackendInfo("Instagram", "instameow", true));

    internal Func<string?, CancellationToken, Task>? ValidateAccount { get; set; }
    // Whose the saved session is, for a sign-in into this slot (ProviderAccounts.BindAsync). The helper's account key
    // is the identity itself.
    internal Task<string?> SavedIdentityAsync() => store.SavedAccountAsync();
    public async Task<IReadOnlyList<ChatAccount>> GetAccountsAsync(CancellationToken cancellationToken = default)
    {
        var current = identity;
        if (current is null && await store.ActiveAccountAsync() is { } key) current = new(key, Slot.Ids);
        return current is null ? [] : [new(current.Account, InstagramIdentity.Network, AccountName ?? "Instagram", IsConnected ? "connected" : "disconnected", current.Account, "instagram")];
    }

    /// <summary>Signs in with cookies just captured, and remembers the session so the next launch does not ask
    /// again.</summary>
    public Task<int> ConnectAsync(Dictionary<string, string> cookies, CancellationToken cancellationToken = default) =>
        StartAsync(new { cookies }, false, cancellationToken);

    // A resume Instagram answers with a resnapshot is loaded again from its cookies alone, once per launch at most.
    private int reloadedFromCookies;

    /// <summary>Resumes the saved session. Returns -1 when there is none this Windows user can read.</summary>
    /// <param name="automatic">
    /// True for a resume that, as the slot's resume runs do (Recoverable), may not undo a close somebody asked for, nor
    /// replace a helper another start put in place: that one stays, and its conversations are the answer.
    /// </param>
    public Task<int> ResumeAsync(bool automatic = false, CancellationToken cancellationToken = default) =>
        ResumeAsync(StartLockedAsync, automatic, cancellationToken);

    // The login hook lets the offline contracts use a store-only login in place of a provider executable. Resumes under
    // the start lock; an automatic resume stands aside for another start's helper (HelperSlot.ConnectAsync), with nothing
    // signed in, closed or taken. A close somebody asked for wins over it, as a cancellation.
    internal async Task<int> ResumeAsync(Func<object, bool, CancellationToken, Task<int>> start, bool automatic, CancellationToken cancellationToken = default)
    {
        var resumed = await Helper.ConnectAsync(automatic, null, () => ResumeLockedAsync(start, automatic, cancellationToken), cancellationToken);
        if (resumed.Entry == HelperEntry.Closing) throw new OperationCanceledException("Instagram is closing.");
        if (resumed.Entry == HelperEntry.StoodAside)
        {
            InstagramLog.Write("instagram resume stood_aside");
            return Shown().Length;
        }
        ShownAfterResume(resumed.Value);
        return resumed.Value;
    }

    /// <summary>
    /// At launch, a saved session reconnects by itself, so Instagram conversations are in the list without a visit to
    /// Settings. Without this the app would come up reporting Instagram as disconnected every time. Run by the slot
    /// (HelperRecovery.RestoreAsync) so that every server reconnects to this real account the same way: at most three
    /// tries, 3 s then 6 s apart, none after an answer only the user can change. The reconnect is expected from before the
    /// first try until the restore ends, so a conversation opened meanwhile says "reconnecting" throughout rather than
    /// flickering to "not connected" between tries; ended, it leaves alone a reconnect that a helper's stop expects since.
    /// stopped: the server is closing, so no further try starts.
    /// </summary>
    internal async Task<HelperRestored> RestoreAsync(Func<bool> stopped)
    {
        var expected = ExpectReconnect();
        try { return await Helper.Recovery.RestoreAsync(stopped); }
        finally { ReconnectEnded(expected); }
    }

    // Says the list changed when a resume showed one (shown is what it answered, -1 for none), once the start lock is
    // let go: after, so a handler that reads the list is not held behind the lock.
    private void ShownAfterResume(int shown)
    {
        if (shown >= 0) ChatsChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task<int> ResumeLockedAsync(Func<object, bool, CancellationToken, Task<int>> start, bool automatic, CancellationToken cancellationToken)
    {
        // Recovery calls this backend directly. Read and use the session under the same lock as sign-out and fresh
        // sign-in, including the cookies-only fallback, so a resume waiting behind account removal/replacement cannot
        // bring the previous account back.
        var (saved, problem) = await store.ReadSessionAsync();
        SavedSessionProblem = problem;
        if (saved is null) return -1;
        try
        {
            RefuseResume(automatic);
            using var document = JsonDocument.Parse(saved);
            try { return await start(new { session = document.RootElement }, automatic, cancellationToken); }
            // The saved cursor is one Instagram will not continue from. Upstream answers this with a full
            // reconnect, and so does this: the cookies alone make the helper load the inbox afresh, which gives it a
            // new cursor, where resuming again would be refused the same way every time until the state aged out.
            catch (InvalidOperationException failure) when (failure.Message == "resnapshot_required" && startResumed
                && document.RootElement.TryGetProperty("cookies", out var cookies) && cookies.ValueKind == JsonValueKind.Object
                && Interlocked.Exchange(ref reloadedFromCookies, 1) == 0)
            {
                InstagramLog.Write("instagram connect resnapshot=reloading");
                try
                {
                    var shown = await start(new { cookies }, automatic, cancellationToken);
                    InstagramLog.Write("instagram connect resnapshot=reloaded");
                    return shown;
                }
                catch (Exception) { InstagramLog.Write("instagram connect resnapshot=reload_failed"); throw; }
            }
        }
        // Credential-bearing: it is never logged, printed or attached to an exception.
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(saved); }
    }

    // A resume logs the saved session in again, which is the traffic that gets an account checkpointed, so it answers
    // to the same rules whoever asks: the launch restore, a recovery, the Settings button, or a client of a server
    // (accounts.instagram.resume). Nothing resumes a session Instagram refused (an account check, a consent, a
    // suspension, an ended session) until the person signs in again, which is a new sign-in and releases the hold. A
    // resume somebody asked for also takes one attempt from the recovery budget (three, given back after two connected
    // minutes), as a restart from Connection health does; the launch restore and a recovery have their own pacing and
    // take theirs where they start.
    private void RefuseResume(bool automatic)
    {
        if (RefusedWith() is { } held && InstagramGuardFile.Persistable(held))
        {
            InstagramLog.Write($"instagram resume refused code={held} automatic={automatic}");
            throw new InvalidOperationException(held);
        }
        if (automatic) return;
        if (Helper.Recovery.TakeForRestart(out _) is { } spent)
        {
            InstagramLog.Write($"instagram resume refused code={spent} automatic=False");
            throw new BackendException(BackendFailure.RateLimited,
                $"Instagram was reconnected 3 times without staying connected for 2 minutes. To protect the account, it is not reconnected again until Message Link is restarted.");
        }
    }

    // Whether the start in progress resumed a saved session rather than loading the inbox, from the login answer.
    private bool startResumed;

    private async Task<int> StartAsync(object login, bool automatic, CancellationToken cancellationToken)
    {
        var shown = (await Helper.ConnectAsync(automatic: false, null, () => StartLockedAsync(login, automatic, cancellationToken), cancellationToken)).Value;
        ChatsChanged?.Invoke(this, EventArgs.Empty);
        return shown;
    }

    // One attempt under the start lock (HelperSlot.AttemptAsync), with Instagram's sign-in steps and what it keeps of a
    // start: the hold a refusal only the user can change leaves, and the wait it ends.
    private async Task<int> StartLockedAsync(object login, bool automatic, CancellationToken cancellationToken)
    {
        if (ValidateAccount is { } validate)
        {
            var input = JsonSerializer.SerializeToElement(login);
            string? key = null;
            if (input.TryGetProperty("cookies", out var cookies) && cookies.TryGetProperty("ds_user_id", out var id) && id.ValueKind == JsonValueKind.String
                && id.GetString() is { Length: > 0 } value && value.All(char.IsAsciiDigit)) key = ProviderAccounts.Identity("instagram", value);
            if (key is null && input.TryGetProperty("session", out var saved) && saved.TryGetProperty("accountKey", out var account)) key = account.GetString();
            await validate(key, cancellationToken);
        }
        var clock = new System.Diagnostics.Stopwatch();
        long helloMs = 0, loginMs = 0, connectMs = 0, chatsMs = 0;
        var previous = chats;
        string? previousAccount = null;
        HelperConnection connected;
        try
        {
            connected = await Helper.AttemptAsync(new HelperAttempt<HelperConnection>(async (started, token) =>
            {
                helloMs = clock.ElapsedMilliseconds;
                var signedIn = await started.CallAsync("login", login, token);
                startResumed = signedIn.ValueKind == JsonValueKind.Object && signedIn.TryGetProperty("resumed", out var resumed)
                    && resumed.ValueKind == JsonValueKind.True;
                loginMs = clock.ElapsedMilliseconds;
                // Who the session belongs to, for Settings to show. The helper reads it from the viewer record it has
                // just validated the account against, on a fresh login and on a resume alike, and it is deliberately
                // absent from the counts frame pushed on every event, so this answer is the only place it arrives.
                AccountName = InstagramAccount.Named(signedIn);
                var session = await started.CallAsync("session", null, token);
                if (ValidateAccount is { } verified) await verified(session.GetProperty("accountKey").GetString(), token);
                identity = new InstagramIdentity(session.GetProperty("accountKey").GetString()
                    ?? throw new BackendException(BackendFailure.InvalidResponse, $"Instagram did not say which account this is."), Slot.Ids);
                if (previousAccount != identity.AccountKey) previous = [];
                await SaveSessionAsync(started, session, "login");
                await started.CallAsync("connect", null, token);
                connectMs = clock.ElapsedMilliseconds;
                // Every page, as a launch, a resume and a recovery always have: the poll after it reads the first page
                // and counts its ten minutes to the next whole read from here.
                chats = await ReadChatsAsync(started, false, "all", token);
                chatsReadAt = DateTimeOffset.UtcNow;
                schedule.Swept();
                chatsMs = clock.ElapsedMilliseconds;
                AdoptReads(chats, announce: true);
                // What a new connection can already see is not news; only what arrives after it is.
                considered = InstagramArrivals.Seed(chats);
                await SaveChatsAsync();
                // The session was saved before connecting, with the cursor it was started from. Connecting has moved it,
                // and a resume from the old one replays everything since the last full sign-in or is refused outright.
                await ResaveSessionAsync(started, "connected", token);
                return started;
            })
            {
                Scope = Slot.Ids.Qualify("instagram:"),
                Environment = Slot.HelperEnvironment,
                Events = Events,
                Automatic = automatic,
                Close = CloseCoreAsync,
                BeforeLaunch = async () =>
                {
                    startResumed = false;
                    newestReads.Clear();
                    // The list as the app last held it: saved at the end of the last run, or this run's before a helper
                    // stopped. What came after it is what the catch-up reads (InstagramBackend.CatchUp), and only for
                    // the same account. The launch connects before anything has asked for the list (the app draws its
                    // own saved list), so the saved one is read here: assumed instead, a launch catches up on nothing
                    // (`outcome=no_baseline`).
                    if (!restored && !connectedOnce) await RestoreChatsAsync();
                    previous = chats;
                    previousAccount = identity?.AccountKey;
                    lock (realtimeGate) (realtimeState, realtimeFrames) = (null, 0);
                    clock.Restart();
                },
            }, cancellationToken);
        }
        catch (Exception failure)
        {
            // An answer only the user can change, kept so a restart from Connection health does not put the same
            // question to Instagram again. Only a connection that succeeds clears it.
            var code = InstagramConnectionFailure.Code(failure);
            if (InstagramConnectionFailure.NeedsUser(code)) { startRefused = code; Hold(code); }
            // A start somebody asked for, with nothing else to reconnect after it: whatever waited on it has its
            // answer. A restore or a recovery with tries left keeps waiting, and says how it ended when it gives up.
            if (!reconnectComing) WaitEnded("failed");
            throw;
        }
        refused = null;
        // A session that couldn't be read before this one is no longer the account's word (Health).
        SavedSessionProblem = null;
        startRefused = null;
        ReleaseHold();
        connectedOnce = true;
        // Connected, so nothing is waiting to reconnect; whether something will when this ends is the stop's to say.
        lock (reconnectGate) reconnectComing = false;
        WaitEnded("connected");
        realtime.Writer.TryWrite(new(RealtimeKind.Connected, ReceivedAt: DateTimeOffset.UtcNow));
        InstagramLog.Write($"instagram connect resumed={startResumed} hello_ms={helloMs} login_ms={loginMs - helloMs} " +
            $"connect_ms={connectMs - loginMs} chats_ms={chatsMs - connectMs} total_ms={clock.ElapsedMilliseconds}");
        _ = CountFirstMinuteAsync(connected);
        StartCatchUp(connected, previous, chats);
        return Shown().Length;
    }

    // One writer of the saved session at a time, and a sign-out waits for any in flight: two writers share one
    // temporary file, and a save landing after the sign-out removed the account would sign it back in.
    private readonly SemaphoreSlim sessionWrites = new(1, 1);
    private long savedCursor = -1;

    // Saves what this helper holds now, and only while it is the current one: a helper being put down must not write
    // its session back behind whoever put it down.
    private async Task SaveSessionAsync(HelperConnection started, JsonElement session, string after)
    {
        var cursor = session.ValueKind == JsonValueKind.Object && session.TryGetProperty("seqID", out var seq)
            && seq.TryGetInt64(out var value) ? value : 0;
        var plain = Encoding.UTF8.GetBytes(session.GetRawText());
        var saved = false;
        try
        {
            await sessionWrites.WaitAsync();
            try
            {
                if (!ReferenceEquals(helper, started)) return;
                await store.SaveSessionAsync(plain);
                saved = true;
            }
            finally { sessionWrites.Release(); }
        }
        // A session that cannot be saved still works for this run; the next launch signs in again.
        catch (Exception) { }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain); }
        if (!saved) return;
        // Whether the cursor the next launch resumes from moved: the whole point of saving again. Zero is the helper
        // having been told to start over, which makes the next launch load the inbox afresh.
        var before = Interlocked.Exchange(ref savedCursor, cursor);
        var moved = cursor <= 0 ? "reset" : before < 0 ? "first" : cursor == before ? "same" : "advanced";
        InstagramLog.Write($"instagram session saved after={after} cursor={moved}");
    }

    // Asks the helper for its session as it stands, which it answers from memory, and saves it. A helper with none to
    // give, or one still busy when the caller's patience runs out, leaves the last one saved in place.
    private async Task<bool> ResaveSessionAsync(HelperConnection started, string after, CancellationToken cancellationToken)
    {
        JsonElement session;
        try { session = await started.CallAsync("session", null, cancellationToken); }
        catch (Exception) { return false; }
        await SaveSessionAsync(started, session, after);
        return true;
    }

    // What the helper's per-event frames say about its realtime connection. Only the fixed state word is read, and it
    // is written down only when it changes: connected, or the code the connection ended with.
    private readonly object realtimeGate = new();
    private string? realtimeState;
    private int realtimeFrames;

    private void ObserveRealtime(JsonElement counts)
    {
        var state = counts.ValueKind == JsonValueKind.Object && counts.TryGetProperty("state", out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        string? changed = null;
        lock (realtimeGate)
        {
            realtimeFrames++;
            if (state is not null && state != realtimeState) changed = realtimeState = state;
        }
        // Instagram ended the session on the realtime connection: held like the poll's refusal, across restarts too.
        if (changed is not null && InstagramConnectionFailure.NeedsUser(changed)) Hold(changed);
        if (changed is not null) InstagramLog.Write($"instagram realtime state={InstagramConnectionFailure.RealtimeState(changed)}");
    }

    // How much a connection had to catch up on: every frame is one event, and a resume from a stale cursor replays
    // everything since it. Near zero once the saved cursor keeps up.
    private async Task CountFirstMinuteAsync(HelperConnection started)
    {
        await Task.Delay(TimeSpan.FromMinutes(1));
        if (!ReferenceEquals(helper, started)) return;
        int frames;
        lock (realtimeGate) frames = realtimeFrames;
        InstagramLog.Write($"instagram realtime frames_first_minute={frames}");
    }

    private async Task SaveChatsAsync()
    {
        if (identity is null) return;
        var plain = JsonSerializer.SerializeToUtf8Bytes(InstagramArrivals.ForStorage(chats), Json);
        try { await store.SaveChatsAsync(identity.AccountKey, plain); }
        catch (Exception) { /* The list still works from memory this session. */ }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(plain); }
    }

    // Until the first connection is ready, the conversations from last time keep the list steady rather than leaving
    // it empty. A connection that finishes while this is reading supplies a fresher list, which must not be replaced.
    private async Task RestoreChatsAsync()
    {
        restored = true;
        // Taken before the first read, so a list a connection sets during any of them is the one kept.
        var before = chats;
        var key = await store.ActiveAccountAsync();
        if (key is null) return;
        identity ??= new InstagramIdentity(key, Slot.Ids);
        var stored = await store.LoadChatsAsync(key);
        if (stored is null) return;
        try
        {
            // Swapped in only if the list is still the one noted, in one step, so a connection that sets it meanwhile
            // (even during the parse) keeps its own.
            if (JsonSerializer.Deserialize<InstagramChat[]>(stored, Json) is { } saved
                && ReferenceEquals(Interlocked.CompareExchange(ref chats, saved, before), before))
            {
                // Positions last time were true then, and positions only move forward.
                AdoptReads(saved, announce: false);
            }
        }
        catch (Exception) { /* A cache that cannot be read is simply not used. */ }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(stored); }
    }

    // pages: "all" reads every page of every folder shown, "first" the inbox's first page over the list already held,
    // and null leaves it to the helper, which reads the first page once it has read them all (InstagramPollSchedule).
    private static async Task<InstagramChat[]> ReadChatsAsync(HelperConnection connection, bool refresh, string? pages, CancellationToken cancellationToken)
    {
        var result = await connection.CallAsync("ui.chats", new { count = 300, refresh, pages }, cancellationToken);
        return result.Deserialize<InstagramChat[]>(Json) ?? [];
    }

    // A message request is read but not shown: how requests appear is a product decision still open, and putting one in
    // the inbox would say it is an ordinary conversation.
    private InstagramChat[] Shown() => [.. chats.Where(InstagramIdentity.IsShown)];
    /// <summary>How many conversations the list shows now.</summary>
    internal int ShownCount => Shown().Length;

    public async Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
    {
        // Instagram's folders are small — all three, read to the end, held 86 threads — so the list arrives whole.
        if (olderThan is not null) return new([], false, null, null);
        if (!restored && !IsConnected && HasSavedSession) await RestoreChatsAsync();
        if (IsConnected && helper is { } started)
        {
            try
            {
                if (DateTimeOffset.UtcNow - chatsReadAt > ListFreshness)
                {
                    chats = await ReadChatsAsync(started, false, null, cancellationToken);
                    chatsReadAt = DateTimeOffset.UtcNow;
                    AdoptReads(chats, announce: true);
                    await SaveChatsAsync();
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { /* Keep the conversations already known if the helper is momentarily unavailable. */ }
        }
        if (identity is not { } known) return new([], false, null, null);
        return new([.. Shown().Select(known.Map)], false, null, null);
    }

    public async Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
    {
        if (!restored && !IsConnected && HasSavedSession) await RestoreChatsAsync();
        if (identity is not { } known) throw NotConnected("read");
        var native = known.NativeChat(chatId);
        // The poll has just read every conversation, and the list asks for each one it was told about. Going back to
        // Instagram for each of those would be a round trip per changed row every cycle, for an answer already in
        // hand; the list is only ever told about a conversation because this read it a moment ago.
        if (DateTimeOffset.UtcNow - chatsReadAt <= ListFreshness
            && chats.FirstOrDefault(chat => chat.Id == native) is { } current) return known.Map(current);
        if (IsConnected && helper is { } started && askedReads.TryTake(DateTimeOffset.UtcNow, "chat"))
        {
            try
            {
                var result = await started.CallAsync("ui.chat", new { chatId = native }, cancellationToken);
                if (result.Deserialize<InstagramChat>(Json) is { } fresh)
                {
                    chats = [.. chats.Where(chat => chat.Id != fresh.Id), fresh];
                    AdoptReads([fresh], announce: true);
                    return known.Map(fresh);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { /* Fall back to the conversation already known. */ }
        }
        return known.Map(chats.FirstOrDefault(chat => chat.Id == native)
            ?? throw (IsConnected
                ? new BackendException(BackendFailure.Unavailable, $"That Instagram conversation is not loaded.")
                : NotConnected("read")));
    }

    public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
    {
        // Before anything can fail, and whether or not Instagram is connected yet: a conversation that asked is one
        // that may be showing, whatever it got back.
        knowledge.Opened(chatId);
        return ReadMessagesAsync(chatId, olderThan, cancellationToken);
    }

    private async Task<Page<ChatMessage>> ReadMessagesAsync(string chatId, string? olderThan, CancellationToken cancellationToken)
    {
        if (identity is not { } known) throw NotConnected("read");
        if (helper is not { } started || !IsConnected) throw NotConnected("read");
        async Task<InstagramMessagePage> AskAsync(CancellationToken token)
        {
            if (!askedReads.TryTake(DateTimeOffset.UtcNow, olderThan is null ? "newest" : "older"))
                throw new BackendException(BackendFailure.RateLimited, $"Instagram conversations were read too often. Try again in a minute.");
            var result = await started.CallAsync("ui.messages",
                new { chatId = known.NativeChat(chatId), olderThan = olderThan is null ? null : known.NativeChat(olderThan), count = 20 }, token);
            return result.Deserialize<InstagramMessagePage>(Json) ?? new([], false, null);
        }
        // The newest page is a GetThread on the real account each time: reads of it at the same moment share one, and
        // one asked again a moment later with nothing announced for the conversation since is answered with it
        // (InstagramNewestReads). An older page is always read, stamped as it begins in the same order, so the copies
        // each brings are judged by which read began later (InstagramSessionKnowledge).
        var (page, answer, begun) = olderThan is null
            ? await newestReads.ReadAsync(started, chatId, AskAsync, cancellationToken)
            : await AskOlderAsync(knowledge.BeginRead());
        async Task<(InstagramMessagePage, InstagramNewestAnswer, long)> AskOlderAsync(long stamp) =>
            (await AskAsync(cancellationToken), InstagramNewestAnswer.Asked, stamp);
        if (answer != InstagramNewestAnswer.Asked) Interlocked.Increment(ref threadsReused);
        // The newest page brings the freshest read positions. Whoever asked for it is about to draw it, so the page is
        // not announced as a change as well; asking again for it would be a second read of Instagram for nothing.
        var native = known.NativeChat(chatId);
        AdoptReads([(native, page.Reads)], announce: false);
        var positions = knowledge.ReadsOf(native);
        // The cursor is Instagram's own and is opaque, so it is qualified the same way a conversation is rather than
        // handed back raw where another provider's page could be mistaken for it.
        var read = page.Messages.Select(message => known.WithReaders(known.Map(message), positions)).ToArray();
        // What an unsend since the read began took back is left out of what this read answers and holds, not only out
        // of memory. A reused page (Held) was kept as it was answered, when first read.
        var mapped = knowledge.Answered(started, chatId, begun, read, page.HasMore, hold: olderThan is null && answer != InstagramNewestAnswer.Held);
        // One line per request Instagram saw; the answers shared or reused are counted in the ledger (threadsReused=).
        if (answer == InstagramNewestAnswer.Asked)
            InstagramLog.Write(InstagramLog.History(native, mapped.Length, olderThan is not null, positions?.Count ?? 0,
                mapped.Count(message => message.Delivery.SeenBy.Count > 0)));
        return new(mapped, page.HasMore, page.Cursor is null ? null : known.Chat(page.Cursor), null);
    }

    // Newest-page reads shared and reused, and how many were answered without asking Instagram since the last ledger
    // line.
    private readonly InstagramNewestReads newestReads;
    private readonly InstagramAskedReads askedReads = new();
    private long threadsReused;

    // Something about a conversation was announced or changed by this app: its next newest-page read asks Instagram
    // again.
    private void Announced(string chatId) => newestReads.Announced(chatId);

    public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
    {
        if (IsConnected) await receive(new(RealtimeKind.Connected), cancellationToken);
        // The helper reports that events arrived but not which conversations moved: the observed event windows were
        // quiet, so there is no verified delta shape to map. Polling is what stands in for that. Without it nothing
        // re-reads Instagram while the app sits idle, so a conversation read, edited or unsent on the phone stays
        // as it was here until something else forces a refresh.
        var polling = PollAsync(cancellationToken);
        try
        {
            await realtime.DrainAsync(receive, cancellationToken);
        }
        finally { try { await polling; } catch (Exception) { /* The feed's own end is what matters. */ } }
    }

    // When the poll asks and what (the first page every twenty seconds, every page every ten minutes, a minute apart
    // while nobody could be looking), and when the request ledger is written: every fifteen minutes, which is what
    // every change to how often this asks Instagram is judged against.
    private readonly InstagramPollSchedule schedule = new();
    private HelperConnection? ledgerHelper;
    private InstagramRequestCounts? ledgerCounts;
    private InstagramTypingCounts? ledgerTyping;
    private InstagramDeltaCounts? ledgerDeltas;

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        // Subscribed before reading, so a change in between is not lost; taken off when the poll ends.
        void Presence(bool present)
        {
            var was = schedule.Present;
            schedule.SetPresent(present);
            if (was != present) InstagramLog.Write($"instagram poll pace={(present ? "present" : "away")}");
        }
        presence.Changed += Presence;
        try
        {
            Presence(presence.Present);
            schedule.LedgerDue();
            await PollLoopAsync(cancellationToken);
        }
        finally { presence.Changed -= Presence; }
    }

    private async Task PollLoopAsync(CancellationToken cancellationToken)
    {
        var failures = 0;
        var tally = InstagramPollTally.None;
        while (!cancellationToken.IsCancellationRequested)
        {
            try { await schedule.WaitAsync(failures, cancellationToken); }
            catch (OperationCanceledException) { return; }
            // Written whether or not the poll could read, so a poll stopped by Instagram still shows it asked nothing.
            if (helper is { } current && schedule.LedgerDue())
            {
                // Reads are answered on other threads; what this line did not carry stays counted for the next.
                var reused = Interlocked.Exchange(ref threadsReused, 0);
                if (await WriteLedgerAsync(current, tally with { ThreadsReused = reused }, cancellationToken)) tally = InstagramPollTally.None;
                else Interlocked.Add(ref threadsReused, reused);
                // The cursor moves with every event, and the saved one is where the next launch resumes from. Saving
                // only at connect would leave a session that ran for days resuming from the moment it connected.
                if (IsConnected && ReferenceEquals(helper, current))
                {
                    using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    bound.CancelAfter(TimeSpan.FromSeconds(10));
                    await ResaveSessionAsync(current, "timer", bound.Token);
                }
            }
            if (!IsConnected || helper is not { } started || identity is not { } known) continue;
            var read = schedule.Next();
            try
            {
                var before = chats.ToDictionary(chat => chat.Id);
                tally = tally with
                {
                    Polls = tally.Polls + 1,
                    Sweeps = tally.Sweeps + (read == InstagramPollRead.Sweep ? 1 : 0),
                    Away = tally.Away + (schedule.Present ? 0 : 1),
                };
                // Asking for a refresh rather than accepting the helper's own cached list: the point of the poll is to
                // find out what changed elsewhere. A refresh that fails says so, where any other read of the list is
                // answered with the one already held. Most polls read the first page alone, which is where a
                // conversation with a new message rises to; a read or a change further down waits for the sweep.
                var began = ReadMarks.BeginList(read);
                var fresh = await ReadChatsAsync(started, true, read == InstagramPollRead.Sweep ? "all" : "first", cancellationToken);
                // Only the poll's own list reads judge a read Instagram took: any other may be the helper's copy from
                // before the read landed.
                ReadMarks.Listed(began, fresh);
                if (read == InstagramPollRead.Sweep) schedule.Swept();
                if (failures > 0) InstagramLog.Write($"instagram poll recovered after={failures}");
                failures = 0;
                if (fresh.Length == 0) continue;
                chats = fresh;
                chatsReadAt = DateTimeOffset.UtcNow;
                // Somebody reading a message moves neither the newest message nor the unread flag, so it is not a
                // changed conversation below. It redraws the messages it covers instead.
                AdoptReads(fresh, announce: true);
                var (arrived, partial) = Arrivals(started, known, fresh);
                tally = tally with { Arrivals = tally.Arrivals + arrived.Count };
                // Reporting a conversation as changed is not free: the list marks the row as updating and reads it
                // again, so saying so when nothing moved makes the inbox look like it is refreshing forever. Only the
                // newest message's time and the unread flag decide it — the preview is derived from the same message,
                // so it cannot move on its own, and comparing it only adds a way to be wrong.
                var changed = fresh.Where(chat => !before.TryGetValue(chat.Id, out var old)
                    || old.At != chat.At || old.Unread != chat.Unread).ToArray();
                // Before anything is announced or read whole below: a conversation that moved, or that an arrival came
                // in, is read from Instagram again, never from a page held from before it. A page read after this (an
                // arrival's whole read) already holds the arrival.
                foreach (var chat in changed) Announced(known.Chat(chat.Id));
                foreach (var native in partial) Announced(known.Chat(native));
                var moved = changed.Where(InstagramIdentity.IsShown).Select(chat => known.Chat(chat.Id)).ToArray();
                if (moved.Length > 0)
                {
                    await SaveChatsAsync();
                    realtime.Writer.TryWrite(new(RealtimeKind.ChatChanged, null, moved, null, DateTimeOffset.UtcNow));
                }
                // A photo, a video or a share is read whole before it is announced, so everyone who asks for it — the
                // conversation it lands in, a merge keeping its rows, the photos prepared ahead — gets its picture
                // rather than the list's words for it (InstagramBackend.CatchUp).
                if (partial.Length > 0) await ReadArrivalsAsync(started, known, partial, cancellationToken);
                foreach (var change in arrived) realtime.Writer.TryWrite(change);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception failure)
            {
                var code = InstagramPollFailure.Code(failure);
                if (InstagramPollFailure.StopsPolling(code))
                {
                    // Nothing but signing in again changes this answer, so the poll stops asking until a new connection
                    // starts, and the app is told the account needs the user rather than that it is reconnecting.
                    if (!ReferenceEquals(helper, started)) continue;
                    refused = code;
                    Hold(code);
                    Helper.MarkDown();
                    failures = 0;
                    InstagramLog.Write($"instagram poll stopped code={code}");
                    realtime.Writer.TryWrite(new(RealtimeKind.AuthenticationRequired, ReceivedAt: DateTimeOffset.UtcNow));
                    continue;
                }
                failures++;
                InstagramLog.Write($"instagram poll failing code={code} consecutive={failures} next={schedule.Interval(failures).TotalSeconds:0}s");
            }
        }
    }

    // Messages that arrived, as the list's newest message in each conversation shows them, announced as new messages so
    // they can notify. A text message is remembered, so answering "what arrived" reads nothing. Any other kind is kept
    // apart, since the list's copy of it has no pictures: it answers only while its conversation cannot be on screen.
    // Partial names the conversations those came in, for the poll to read whole before announcing them.
    private (List<RealtimeEvent> Events, string[] Partial) Arrivals(HelperConnection started, InstagramIdentity known, InstagramChat[] fresh)
    {
        var (arrived, newest) = InstagramArrivals.Find(considered, fresh);
        // A connection that started meanwhile has seeded its own; this answer belongs to the one before it.
        if (!ReferenceEquals(helper, started)) return ([], []);
        considered = newest;
        if (arrived.Length == 0) return ([], []);
        var mapped = arrived.Select(message => (Whole: InstagramArrivals.Complete(message),
            Message: known.WithReaders(known.Map(message), knowledge.ReadsOf(message.ChatId)))).ToArray();
        var complete = mapped.Where(item => item.Whole).Select(item => item.Message).ToArray();
        // Never over a copy a conversation read supplied, which is the whole message rather than the list's view of it.
        knowledge.Arrived(complete, mapped.Where(item => !item.Whole).Select(item => item.Message));
        InstagramLog.Write($"instagram arrivals announced={arrived.Length} complete={complete.Length}");
        var now = DateTimeOffset.UtcNow;
        return ([.. arrived.Select(message => new RealtimeEvent(RealtimeKind.MessageChanged, known.Chat(message.ChatId),
            [known.Message(message.Id)], true, now))],
            [.. arrived.Where(message => !InstagramArrivals.Complete(message)).Select(message => message.ChatId).Distinct(StringComparer.Ordinal)]);
    }

    // One line of the request ledger: what the helper asked of Instagram since the last line. The helper answers this
    // from memory, asking Instagram nothing. True when a line was written.
    private async Task<bool> WriteLedgerAsync(HelperConnection current, InstagramPollTally tally, CancellationToken cancellationToken)
    {
        try
        {
            var snapshot = await current.CallAsync("snapshot", null, cancellationToken);
            if (!snapshot.TryGetProperty("requests", out var raw) || raw.Deserialize<InstagramRequestCounts>(Json) is not { } counts) return false;
            // A different helper counts from zero; the reset rule in Since covers the same helper counting again.
            var same = ReferenceEquals(ledgerHelper, current);
            var since = counts.Since(same ? ledgerCounts : null);
            // Typing beside it, which uses the sockets rather than GraphQL: the line that shows typing added none of
            // the requests above.
            var typing = snapshot.TryGetProperty("typing", out var rawTyping) ? rawTyping.Deserialize<InstagramTypingCounts>(Json) : null;
            var typingSince = typing?.Since(same ? ledgerTyping : null);
            // The realtime deltas, counted and never applied, to set against the arrivals the poll announced.
            var deltas = snapshot.TryGetProperty("realtime", out var rawDeltas) ? rawDeltas.Deserialize<InstagramDeltaCounts>(Json) : null;
            var deltasSince = deltas?.Since(same ? ledgerDeltas : null);
            (ledgerHelper, ledgerCounts, ledgerTyping, ledgerDeltas) = (current, counts, typing, deltas);
            InstagramLog.Write(since.Describe(tally, deltasSince));
            if (typingSince is not null) InstagramLog.Write(typingSince.Describe());
            return true;
        }
        // Cancelled or not, a missing line is only a missing line; the poll's own wait notices the cancellation.
        catch (Exception) { return false; }
    }

    // What the current helper says that this backend hears: its realtime state, and typing.
    private HelperEvents Events => new(Received: (_, kind, data) => { if (kind == "counts") ObserveRealtime(data); }, Typing: ReceiveTyping);

    // Puts a started helper in place with its events. The checks put their stand-in helpers in place here too, so a
    // pipe that fails under them stops them as it stops a real one.
    internal void Adopt(HelperConnection started) => Helper.Adopt(started, Events);

    // A helper that stops by itself takes every call after it down with it. Without recovery (HelperSlot.Recovery)
    // Instagram stays down, silently, until the next launch or a Reconnect by hand. Recovery starts again from the
    // saved session, the same path the launch restore takes.
    private sealed class Recoverable(InstagramBackend backend) : IHelperRecoverable
    {
        // A session Instagram refused, by the poll or on the realtime connection, is the user's to sign in again.
        public string? NeedsUser()
        {
            string? state;
            lock (backend.realtimeGate) state = backend.realtimeState;
            return backend.refused ?? (InstagramConnectionFailure.NeedsUser(state) ? state : null);
        }

        public HelperRestartFacts RestartFacts() => backend.RestartFacts();
        public Task<string?> ProbeSessionAsync(HelperConnection? current) => backend.ProbeSessionAsync(current);

        // The one resume of every run: the launch restore, a restart, a recovery. Automatic, so a close somebody asked
        // for (signing out, quitting) still wins over it.
        public async Task<HelperResumed> ResumeAsync(HelperRecoveryAttempt attempt)
        {
            try
            {
                // A start that took the lock first (a Reconnect) is stood aside for, under the lock this resumes with.
                var resumed = await backend.Helper.ConnectAsync(automatic: true, attempt,
                    () => backend.ResumeLockedAsync(backend.StartLockedAsync, automatic: true, CancellationToken.None), CancellationToken.None);
                if (resumed.Entry == HelperEntry.Closing) return HelperResumed.Gone;
                if (resumed.Entry == HelperEntry.StoodAside) return HelperResumed.StoodAside;
                var shown = resumed.Value;
                // A restart still holds the start lock here, and says the list changed once it has let it go.
                if (attempt.Run.Kind != HelperResumeKind.Restart) backend.ShownAfterResume(shown);
                // A session this Windows user cannot read is not a failure to retry: it needs a fresh sign-in. Which step
                // found nothing tells a store that failed apart from a helper that refused.
                return shown < 0
                    ? new HelperResumed.Failed(InstagramConnectionFailure.SavedSession(backend.SavedSessionProblem), Final: true)
                    : new HelperResumed.Connected(shown.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            // The helper emits fixed codes; arbitrary exception text is never written, since it may carry session or
            // account data. Only what could turn out differently is asked again: an account check or an ended session
            // gives the same answer until the user acts, and every repeat is another connection to a flagged account.
            catch (Exception failure)
            {
                return new HelperResumed.Failed(InstagramConnectionFailure.Code(failure), InstagramConnectionFailure.Definitive(failure), Cause: failure);
            }
        }

        public void Heard(HelperRecoveryNote note)
        {
            switch (note)
            {
                case HelperRecoveryNote.Failed { Run.Kind: HelperResumeKind.Restore } failed:
                    InstagramLog.Write(InstagramLog.Connection("restore", failed.Code));
                    break;
                case HelperRecoveryNote.GaveUp { Run.Kind: HelperResumeKind.Restore } gaveUp:
                    InstagramLog.Write($"instagram restore gave_up attempts={gaveUp.Attempts}");
                    break;
                case HelperRecoveryNote.StoodAside { Run.Kind: HelperResumeKind.Restore }:
                    InstagramLog.Write("instagram resume stood_aside");
                    break;
                // The reconnect is expected from the seal on (Restarted ends it).
                case HelperRecoveryNote.Began { Run.Kind: HelperResumeKind.Restart } began:
                    began.Run.State = backend.ExpectReconnect();
                    InstagramLog.Write($"instagram helper restart by=user attempt={backend.Helper.Recovery.Used} forced={began.Run.Forced}");
                    break;
                case HelperRecoveryNote.Recovered { Run.Kind: HelperResumeKind.Restart } restarted:
                    InstagramLog.Write($"instagram helper restarted conversations={restarted.Detail}");
                    break;
                case HelperRecoveryNote.Failed { Run.Kind: HelperResumeKind.Restart } failed:
                    InstagramLog.Write($"instagram helper restart failed code={failed.Code}");
                    break;
                // A resume that failed before its start closed anything (the helper file gone, an account check, a held
                // refusal): the closed-off helper is closed rather than left refusing every call while Settings says
                // reconnecting.
                case HelperRecoveryNote.LetGo:
                    backend.realtime.Writer.TryWrite(new(RealtimeKind.Disconnected));
                    break;
                // Once the start lock is let go, so a handler that reads the list is not held behind it; and the reconnect
                // it expected ends unless it connected.
                case HelperRecoveryNote.Restarted restarted:
                    if (restarted.Code is null) backend.ShownAfterResume(backend.ShownCount);
                    if (restarted.Run.State is ReconnectExpected ours && !backend.IsConnected) backend.ReconnectEnded(ours);
                    break;
                case { Kind: not HelperResumeKind.Recovery }:
                    break;
                case HelperRecoveryNote.Stopped stopped:
                    backend.realtime.Writer.TryWrite(new(RealtimeKind.Disconnected, ReceivedAt: DateTimeOffset.UtcNow));
                    // How it ended in fixed words only: the helper's standard error is runtime output that can quote
                    // anything.
                    InstagramLog.Write(InstagramLog.HelperStopped(stopped.Uptime, stopped.Reached, stopped.Helper.LastError, stopped.Declined));
                    break;
                case HelperRecoveryNote.Began began:
                    began.Run.State = backend.ExpectReconnect();
                    break;
                // One that never connected belongs to whoever was starting it, and that caller says what happens next.
                case HelperRecoveryNote.NotBegun declined when declined.Word != HelperRecovery.NeverReady:
                    backend.EndReconnect(null);
                    break;
                case HelperRecoveryNote.Recovered recovered:
                    InstagramLog.Write($"instagram helper recovered attempt={recovered.Attempt} conversations={recovered.Detail}");
                    break;
                // The start recovery stood aside for decides it. The attempt recovery took stays taken although nothing
                // signed in: only a restart the user asked for that stopped nothing hands its attempt back
                // (HelperRecovery.Refund), and a budget that errs this way allows fewer sign-ins, never more. A helper
                // that then stays connected two minutes gives it back whole.
                case HelperRecoveryNote.StoodAside aside:
                    InstagramLog.Write($"instagram helper recovery stood_aside attempt={aside.Attempt}");
                    backend.ReconnectEnded((ReconnectExpected)aside.Run.State!);
                    break;
                case HelperRecoveryNote.GaveUp gaveUp:
                    InstagramLog.Write($"instagram helper recovery gave_up attempts={gaveUp.Attempts} code={gaveUp.Code}");
                    backend.ReconnectEnded((ReconnectExpected)gaveUp.Run.State!);
                    break;
            }
        }
    }

    // Pictures come through the helper, which holds the session Instagram's urls are fetched with. The app never
    // receives an Instagram address and never contacts Instagram itself.
    private const int MediaLimit = 25 << 20;
    private static readonly HelperMediaRules MediaRules = new(192 << 10, MediaLimit, MediaLimit, EmptyMedia.File);
    // The helper holds one file at a time, so every file, a voice note included, goes through the same turn.
    private readonly HelperMediaTransfer media = new(MediaRules);

    public bool CanSave(MessageAttachment attachment) => InstagramIdentity.OwnsMedia(attachment) && IsConnected;

    /// <summary>Whether a file can be sent to this conversation at all.</summary>
    public Task<SendPermission> GetPermissionAsync(string chatId, CancellationToken cancellationToken = default) =>
        GetSendPermissionAsync(chatId, cancellationToken);

    // What Instagram's own upload accepts, and what this build has a path for. A video from an account Instagram
    // refuses web video uploads for would need its Android fallback, which is not built; that shows as a failed
    // upload rather than a silent nothing.
    private const long MaxAttachmentBytes = 25L << 20;

    public async Task<SendPermission> GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default)
    {
        var permission = await GetSendPermissionAsync(chatId, cancellationToken);
        if (!permission.Allowed) return permission;
        if (file.Length <= 0) return new(false, $"That file is empty.");
        if (file.Length > MaxAttachmentBytes) return new(false, $"Instagram will not take a file that large.");
        return new(true, $"");
    }

    /// <summary>Instagram carries no caption with a file; a message alongside it is a separate message.</summary>
    public Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) =>
        Task.FromResult(new AttachmentCaptionSupport(false, null));

    /// <summary>
    /// Sends a file: its bytes go over in chunks, then one call uploads them to Instagram and sends a message naming
    /// what was uploaded. The pipe carries a line of JSON at a time, so a photograph in one piece would be a line of
    /// megabytes.
    /// </summary>
    public async Task<SendReceipt> SendAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default, string? caption = null)
    {
        if (identity is not { } known) throw NotConnected("send");
        if (helper is not { } started || !IsConnected) throw NotConnected("send");
        var permission = await GetFilePermissionAsync(chatId, file, cancellationToken);
        if (!permission.Allowed) throw Refused(permission.Reason);
        var native = known.NativeChat(chatId);
        try
        {
            var result = await media.SendAsync((method, parameters, token) => started.CallAsync(method, parameters, token), [HelperMediaFile.Of(file)],
                token => started.CallAsync("ui.sendMedia", new { chatId = native, name = file.Name, mime = file.MimeType, voice = file.IsVoiceNote }, token),
                cancellationToken);
            var id = result.TryGetProperty("id", out var sent) ? sent.GetString() : null;
            if (string.IsNullOrEmpty(id)) throw new SendException(true, $"Instagram did not confirm the file. Check the conversation before sending it again.");
            chatsReadAt = DateTimeOffset.MinValue;
            Typing.EndedBySend(started, chatId, native);
            return new(chatId, known.Message(id));
        }
        catch (OperationCanceledException) { throw; }
        catch (SendException) { throw; }
        catch (BackendException) { throw; }
        // The file may have reached Instagram even when the message did not, so this is never retried automatically;
        // only a file that never reached the helper whole, or a refusal the helper gave before sending anything, says
        // plainly that nothing went.
        catch (Exception failure) { throw InstagramRefusal.File(failure); }
        // Sent, refused or unknown, the conversation's newest page is read again rather than reused
        // (InstagramNewestReads).
        finally { Announced(chatId); }
    }

    /// <summary>The bytes of a picture, by the id the helper issued for it.</summary>
    public async Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
    {
        using var memory = new MemoryStream();
        await CopyToAsync(Source(attachment, inline), memory, cancellationToken);
        return memory.ToArray();
    }

    // A video always shows its still rather than the clip. A photo shows its smaller copy only while it is drawn in
    // the conversation: opening it is a request for the photograph, and answering that with the thumbnail is what
    // makes an opened picture look soft.
    private static MessageAttachment Source(MessageAttachment attachment, bool inline) =>
        (inline || attachment.Type == "video") && attachment.SourceUrl is { Length: > 0 } smaller
            ? attachment with { Id = smaller } : attachment;

    /// <summary>Where a picture may be kept on disk: the exact helper media id read.</summary>
    internal static string? ImageCacheKey(MessageAttachment attachment, bool inline)
    {
        if (attachment.Id is null) return null;
        var id = InstagramIdentity.NativeMedia(Source(attachment, inline));
        return id.Length == 0 ? null : "instagram-image:" + id;
    }

    public async Task CopyToAsync(MessageAttachment attachment, Stream destination, CancellationToken cancellationToken = default)
    {
        if (!IsConnected || helper is not { } started) throw NotConnected("media");
        var id = InstagramIdentity.NativeMedia(attachment with { Id = attachment.Id is null ? null : Slot.Ids.Native(attachment.Id), SourceUrl = Slot.Ids.NativeMediaValue(attachment.SourceUrl) });
        await HelperMediaTransfer.ReadAsync(MediaRules, (method, parameters, token) => started.CallAsync(method, parameters, token),
            offset => new { id, offset }, destination, cancellationToken);
    }

    /// <summary>Whether a message can be sent to this conversation.</summary>
    public async Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default)
    {
        if (identity is not { } known) return Reconnecting(out var pending) ? pending : new(false, $"Instagram is not connected. Sign in to Instagram in Settings.");
        // A session Instagram refused is not reconnecting, whatever is still running: only signing in again helps.
        if (!IsConnected) return refused is null && Reconnecting(out var resuming) ? resuming : new(false, $"Instagram is not connected. Sign in to Instagram in Settings.");
        var native = known.NativeChat(chatId);
        var chat = chats.FirstOrDefault(item => item.Id == native);
        // A message request or a spam thread is not somewhere to reply from: answering one accepts it, which is a
        // separate decision nobody has made. Nor is a thread whose folder Instagram has not named (the helper's ""),
        // since it may be a request. It is not called one: an inbox thread below the pages the list reads, opened from
        // New chat, comes back the same way.
        if (chat is not null && chat.Folder != "inbox")
            return new(false, chat.Folder switch
            {
                "spam" => Sentence.Of("This Instagram conversation is filed as spam."),
                "pending" => Sentence.Of("This is an Instagram message request."),
                _ => Sentence.Of("Instagram hasn't said whether this conversation is a message request, so it can't be answered here yet."),
            });
        if (chat?.ReadOnly == true) return new(false, $"Instagram does not allow replies in this conversation.");
        return new(true, $"", MaxTextLength);
    }

    // A helper still starting, or a saved session about to reconnect, is worth waiting for rather than telling the user
    // to act: its readiness refreshes the permission. Only while something will actually reconnect, though: a saved
    // session alone would say "reconnecting" forever after the launch restore gave up or a helper died, and hold a
    // message typed there until the user happened to press Reconnect.
    private bool Reconnecting(out SendPermission permission)
    {
        permission = new(false, $"Instagram is reconnecting.", null, Pending: true);
        return helper is not null || reconnectComing && !Helper.IsClosing;
    }

    // The helper's maxSendLength (send.go), which it holds a send, a reply, a first message and an edit to in UTF-8
    // bytes, counted the same way here (TextLimit) so an over-long one is refused in words that say so, whichever
    // client sent it.
    internal const int MaxTextLength = 8192;
    private static SendException TooLong() => new(false, $"That's longer than Instagram allows.");

    public async Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
    {
        if (!TextLimit.Fits(text, MaxTextLength)) throw TooLong();
        if (identity is not { } known) throw NotConnected("send");
        if (helper is not { } started || !IsConnected) throw NotConnected("send");
        InstagramLog.Write(InstagramLog.Send(known.NativeChat(chatId), text.Length, false, MessageLink.Presentation.Services.TypingPings.Shared.SinceMilliseconds(chatId)));
        JsonElement result;
        try { result = await started.CallAsync("ui.sendText", new { chatId = known.NativeChat(chatId), text }, cancellationToken); }
        catch (OperationCanceledException) { throw; }
        // A send whose outcome is unknown is never retried automatically: the message may already have arrived. A
        // refusal the helper gave before sending is not unknown, and calling it that would make "not loaded" read as a
        // risk.
        catch (Exception failure) { throw InstagramRefusal.Send(failure); }
        finally { Announced(chatId); }
        var id = result.TryGetProperty("id", out var sent) ? sent.GetString() : null;
        if (string.IsNullOrEmpty(id)) throw new SendException(true, $"Instagram did not confirm the message. Check the conversation before sending it again.");
        chatsReadAt = DateTimeOffset.MinValue;
        Typing.EndedBySend(started, chatId, known.NativeChat(chatId));
        return new(chatId, known.Message(id));
    }

    /// <summary>What can be done to one message.</summary>
    public async Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
    {
        if (identity is not { } known) return new(false, [], []);
        var permission = await GetSendPermissionAsync(chatId, cancellationToken);
        if (!permission.Allowed) return new(false, [], []);
        try
        {
            var message = await ResolveMessageAsync(chatId, messageId, cancellationToken);
            if (message.IsDeleted) return new(false, [], []);
            // Only the reactions this account actually placed can be taken away. Offering the whole list to remove
            // would show six removals on a message with no reactions at all.
            var chat = chats.FirstOrDefault(item => item.Id == known.NativeChat(chatId));
            var self = known.Person(chat?.Participants.FirstOrDefault(person => person.Self)?.Id ?? "");
            var mine = message.Reactions.Where(item => item.ParticipantId == self).Select(item => item.Key).Distinct().ToArray();
            var own = message.IsOutgoing;
            // Only your own words can be corrected, and only words: there is no way to change a picture already sent.
            var edit = own && message.Attachments.Count == 0 && !string.IsNullOrEmpty(message.Text);
            // Instagram takes a message back for everyone or not at all, so there is no hiding one from yourself.
            return new(true, CommonReactions, mine, edit, false, own, MaxTextLength, AnyReaction: true);
        }
        catch (OperationCanceledException) { throw; }
        // A message this build cannot find is one it should not offer to change.
        catch (Exception) { return new(false, [], []); }
    }

    // Instagram's own short list; its full picker takes any other emoji. A reaction it does not accept is refused by
    // Instagram rather than guessed at here.
    private static readonly string[] CommonReactions = ["❤️", "😂", "😮", "😢", "😡", "👍"];

    public async Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default)
    {
        if (!TextLimit.Fits(text, MaxTextLength)) throw TooLong();
        if (identity is not { } known) throw NotConnected("send");
        if (helper is not { } started || !IsConnected) throw NotConnected("send");
        InstagramLog.Write(InstagramLog.Send(known.NativeChat(chatId), text.Length, true, MessageLink.Presentation.Services.TypingPings.Shared.SinceMilliseconds(chatId)));
        JsonElement result;
        try
        {
            result = await started.CallAsync("ui.sendText",
                new { chatId = known.NativeChat(chatId), text, replyTo = known.NativeMessage(messageId) }, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception failure) { throw InstagramRefusal.Send(failure); }
        finally { Announced(chatId); }
        var id = result.TryGetProperty("id", out var sent) ? sent.GetString() : null;
        if (string.IsNullOrEmpty(id)) throw new SendException(true, $"Instagram did not confirm the reply. Check the conversation before sending it again.");
        chatsReadAt = DateTimeOffset.MinValue;
        Typing.EndedBySend(started, chatId, known.NativeChat(chatId));
        return new(chatId, known.Message(id));
    }

    public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default)
    {
        ReactionKey.EnsureAddable(reaction, remove);
        return MutateAsync(chatId, "ui.react", InstagramRefusal.MessageChange.Reaction, chat => new { chatId = chat, messageId = Native(chatId, messageId), emoji = reaction, remove }, cancellationToken);
    }

    public Task EditAsync(string chatId, string messageId, string? originalText, string text, CancellationToken cancellationToken = default) =>
        MutateAsync(chatId, "ui.editMessage", InstagramRefusal.MessageChange.Edit, chat => new { chatId = chat, messageId = Native(chatId, messageId), text }, cancellationToken);

    /// <summary>Takes back a message, which removes it for everyone. Instagram has no "delete for me".</summary>
    public async Task DeleteAsync(string chatId, string messageId, bool forEveryone, CancellationToken cancellationToken = default)
    {
        if (!forEveryone) throw Refused($"Instagram removes a message for everyone or not at all.");
        await MutateAsync(chatId, "ui.deleteMessage", InstagramRefusal.MessageChange.Unsend, chat => new { chatId = chat, messageId = Native(chatId, messageId) }, cancellationToken);
        // Instagram says nothing of an unsend but that the conversation moved, and that alone leaves the message drawn
        // until the conversation is opened again. It is gone, so it is said so, as Messenger's helper does, and
        // forgotten: a receipt, a lookup answered from memory or a page read before the unsend would otherwise draw it
        // back.
        knowledge.Unsent(messageId);
        realtime.Writer.TryWrite(new(RealtimeKind.MessageDeleted, chatId, [messageId], false, DateTimeOffset.UtcNow));
    }

    private string Native(string chatId, string messageId) => identity!.NativeMessage(messageId);

    // One shape for the mutations that either work or do not. None is retried: an uncertain change to someone else's
    // conversation is not something to repeat on a guess.
    private async Task MutateAsync(string chatId, string method, InstagramRefusal.MessageChange kind, Func<string, object> parameters, CancellationToken cancellationToken)
    {
        if (identity is not { } known) throw NotConnected("send");
        if (helper is not { } started || !IsConnected) throw NotConnected("send");
        try { await started.CallAsync(method, parameters(known.NativeChat(chatId)), cancellationToken); }
        catch (OperationCanceledException) { throw; }
        // A change whose outcome is unknown must say so, as a send does: the request may already have reached
        // Instagram, and reporting it as refused invites the person to submit it again.
        catch (Exception failure) { throw InstagramRefusal.Change(failure, kind); }
        finally { Announced(chatId); }
        chatsReadAt = DateTimeOffset.MinValue;
    }

    /// <summary>
    /// Finds a message the app has a receipt for. The conversation is the only place to look, because a sent message
    /// is not reported separately: the list going stale is what brings it back.
    /// </summary>
    public async Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
    {
        // Anything already read stays known, so acting on a message further up the conversation does not depend on it
        // still being on the newest page.
        // An arrival that is not text, asked about by the notifier or the unarchiver, costs no conversation read while
        // nothing has asked for that conversation's messages. Reading it here does not count as asking.
        var (copy, from) = knowledge.Answer(chatId, messageId);
        if (from is not null) InstagramLog.Write(InstagramLog.ArrivalResolved(chatId, from));
        if (copy is not null) return copy;
        var page = await ReadMessagesAsync(chatId, null, cancellationToken);
        return page.Items.FirstOrDefault(message => message.Id == messageId)
            ?? throw new BackendException(BackendFailure.Unavailable, $"That Instagram message is not loaded.");
    }

    // Memory only, for a display-only caller: what ResolveMessageAsync would answer without reading the conversation,
    // and the list's copy of an arrival even once its conversation has been opened, since a one-line mention of it does
    // not need the whole message. Never a request to Instagram, and no "arrival resolved" line.
    internal ChatMessage? PeekMessage(string messageId) => knowledge.Peek(messageId);

    // Memory only: whether ResolveMessageAsync would answer without reading the conversation. Narrower than
    // PeekMessage, whose list copy of an arrival stays usable once its conversation is opened while
    // ResolveMessageAsync's does not; Up-to-edit asks this before offering a message, because the options lookup it
    // leads to must never read Instagram on a key press.
    internal bool AnswersFromMemory(string chatId, string messageId) =>
        knowledge.Answer(chatId, messageId).Copy is { } copy && copy.ChatId == chatId;

    public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) =>
        Task.FromResult(IsConnected && identity is { } known && ReadMarks.Offered(known, chats, chatId));

    /// <summary>Tells Instagram this account has read the conversation as far as a message.</summary>
    /// <remarks>
    /// When, at which item, and whether at all are <see cref="InstagramReadMarker"/>'s: here the read is planned, sent
    /// and its outcome recorded. A spam conversation therefore stays unread here after it is opened, because whether it
    /// is unread is Instagram's answer and nothing here changes it.
    /// </remarks>
    public async Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
    {
        // A read not made is said so, never answered as done: the caller would then show the conversation read and
        // never tell Instagram again, so it would stay unread on Instagram's own apps. The view's own quiet catch keeps
        // the error from the person, and the conversation stays unread here, which is what Instagram says.
        if (identity is not { } known || helper is not { } started || !IsConnected) throw NotConnected("read");
        var plan = ReadMarks.Plan(started, known, chats, chatId, messageId, DateTimeOffset.UtcNow);
        if (plan is not InstagramReadPlan.Send read)
        {
            var refusal = (InstagramReadPlan.Refusal)plan;
            if (refusal.Line is { } line) InstagramLog.Write(line);
            throw Refused(refusal.Sentence);
        }
        JsonElement result;
        try { result = await started.CallAsync("ui.markRead", new { chatId = read.Thread, messageId = read.Item, at = read.At }, cancellationToken); }
        catch (OperationCanceledException) { throw; }
        // Read state is not worth an error in front of the user, and never worth an automatic retry.
        catch (Exception failure)
        {
            ReadMarks.Failed(read, DateTimeOffset.UtcNow);
            // The helper's failure code, which MarkReadFailed reduces to a fixed word; any other exception is only
            // "other".
            var code = failure is InvalidOperationException ? failure.Message : "other";
            InstagramLog.Write(InstagramLog.MarkReadFailed(read.Thread, code));
            throw Refused($"Instagram did not take this read.");
        }
        finally { Announced(chatId); }
        ReadMarks.Took(read);
        chatsReadAt = DateTimeOffset.MinValue;
        // Whether Instagram accepted the id and time it was given, and which time that was: the measurement that says
        // whether the conversation's latest activity was ever a good enough stand-in for the message's own time. Short
        // is how far the watermark Instagram recorded falls short of the conversation's activity time; lifted, how far
        // past the message asked for the read went.
        long? shortMs = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("watermarkShortMs", out var gap) && gap.TryGetInt64(out var ms) ? ms : null;
        InstagramLog.Write(InstagramLog.MarkRead(read.Thread, Flag(result, "validated"), Flag(result, "answered"), read.Source, shortMs, read.LiftedMs));
    }

    /// <summary>When this account's reads are sent, at which item, and whether Instagram kept them.</summary>
    internal InstagramReadMarker ReadMarks { get; }

    /// <summary>Whether Instagram kept the read it took of the conversation at the message
    /// (<see cref="InstagramReadMarker.Kept"/>), as this account's identity names it; null with none.</summary>
    internal bool? ReadKept(string chatId, string messageId) => identity is { } known ? ReadMarks.Kept(known, chatId, messageId) : null;

    private static bool Flag(JsonElement result, string name) =>
        result.ValueKind == JsonValueKind.Object && result.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>
    /// Says plainly that Instagram here can only read. Every mutation the app offers other providers comes through
    /// this, so a refusal is one sentence the user can act on rather than a failure that looks like a fault.
    /// </summary>
    public static BackendException Refused(Sentence message) => new(BackendFailure.Unsupported, message);

    // Asked before Instagram has connected. While a reconnect is coming (InstagramWaiting) that is NotReady, a waiting
    // failure: a conversation waits it out quietly and reads again on Connected, and a picture shows it is waiting and
    // tries again. Only a session Instagram refused, or nothing left to reconnect it, is the user's to act on.
    private BackendException NotConnected(string kind = "other")
    {
        if (!InstagramWaiting.Waits(helper is not null, reconnectComing, Helper.IsClosing, RefusedWith()))
            return new(BackendFailure.AuthenticationRequired, $"Instagram is not connected. Sign in to Instagram in Settings.");
        if (waits.Answered(kind) is { } first) InstagramLog.Write(first);
        return new(BackendFailure.NotReady, $"Instagram is reconnecting.");
    }
    private readonly InstagramWaitTally waits = new();
    private void WaitEnded(string then)
    {
        if (waits.Settle(then) is { } line) InstagramLog.Write(line);
    }

    /// <summary>Signs out and forgets this account entirely.</summary>
    public Task SignOutAsync() => SignOutCoreAsync(null);

    private async Task SignOutCoreAsync(string? recordedKey)
    {
        var key = recordedKey ?? identity?.AccountKey ?? await store.ActiveAccountAsync();
        await CloseAsync(keepSession: false);
        // Wait out any start that was already past its own check, and close what it opened, so nothing signs this
        // account back in after its session is gone.
        await Helper.EnterAsync();
        try
        {
            await CloseCoreAsync();
            await sessionWrites.WaitAsync();
            // With no account known (a saved pointer nobody can read), the store forgets whatever is saved, so the slot
            // doesn't stay held for it.
            try { await store.ForgetAsync(key); }
            finally { sessionWrites.Release(); }
            identity = null;
            AccountName = null;
            chats = [];
            ReadMarks.SignedOut();
            newestReads.Clear();
            knowledge.SignedOut();
            restored = false;
            // Signed out: there is no session left for a hold to be about, and the next sign-in starts clean. The read
            // budget is kept.
            refused = null;
            SavedSessionProblem = null;
            startRefused = null;
            ReleaseHold();
            directorySearch.ForgetAnswers();
            // The release on the disk before the sign-out is done: a restart or another backend after it reads no hold.
            await GuardWrittenAsync();
        }
        finally { Helper.Leave(); }
        ChatsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Closes Instagram for quitting, and returns within a few seconds whatever the helper is doing, so it can be
    /// awaited at shutdown.
    /// </summary>
    /// <remarks>
    /// The session is saved first, as the helper holds it now, so the next launch resumes from where this one got to;
    /// that is a question the helper answers from memory, but after whatever read it is already running (its calls are
    /// served in order), so it is given three seconds; a save that misses them is logged. The gate is not waited for: a
    /// start holds it through a connect of up to 45 seconds. Closing the helper under a start fails that start's next
    /// call, and the start cleans up behind itself; closing its standard input is what tells the helper to end, and the
    /// connection kills it three seconds later if it has not.
    /// </remarks>
    public Task CloseAsync() => CloseAsync(keepSession: true);

    private async Task CloseAsync(bool keepSession)
    {
        Helper.BeginClosing();
        lock (reconnectGate) reconnectComing = false;
        WaitEnded("closing");
        if (keepSession && IsConnected && helper is { } current)
        {
            using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            if (!await ResaveSessionAsync(current, "close", bound.Token)) InstagramLog.Write("instagram session not saved after=close");
        }
        await CloseCoreAsync();
    }

    private async Task CloseCoreAsync()
    {
        if (Helper.Release() is not { } running) return;
        realtime.Writer.TryWrite(new(RealtimeKind.Disconnected));
        try { await running.DisposeAsync(); } catch (Exception) { }
    }

    /// <summary>The service provider's asynchronous disposal: the same bounded close as quitting.</summary>
    public async ValueTask DisposeAsync()
    {
        Helper.CloseForGood();
        await CloseAsync(keepSession: true);
    }

    /// <summary>
    /// The service provider disposes synchronously at shutdown. Closing the helper's standard input happens before the
    /// first wait inside its disposal, so the helper learns of the exit now; the rest is not waited for.
    /// </summary>
    public void Dispose()
    {
        Helper.CloseForGood();
        if (Helper.Release() is { } started) _ = started.DisposeAsync().AsTask();
    }
}

/// <summary>An automatic reconnect expected by whoever took it (InstagramBackend.ExpectReconnect), which only it ends.</summary>
internal readonly record struct ReconnectExpected(long Owner);
