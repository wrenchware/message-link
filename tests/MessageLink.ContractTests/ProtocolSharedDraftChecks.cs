using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.App.Services.Messenger;
using MessageLink.Client;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Protocol;
using MessageLink.Storage;
using static ProtocolSharedPreferenceChecks;
using static SharedRig;

// The shared state: the drafts and who owns them as rows, protocol version 6, last writer
// wins. A client of a server reads and saves drafts in its replica (the composer is unchanged but for what it must do when another device's draft arrives):
// a draft typed on one device reaches the conversations another holds, closed or open and untouched; words being typed, or under the caret, are never replaced;
// a chat's draft is put at most once in SharedPutInterval while it is being typed, and at once on leaving the conversation and on quit. In the in-process app
// and the loopback (state.db shares nothing) none of it runs. Two clients composed by the client composition on one test
// server (SharedRig). Nothing touches a provider, an account or the person's data.
internal static class ProtocolSharedDraftChecks
{
    public static async Task RunAsync()
    {
        Categories();
        await ClosedAndUntouchedAsync();
        await TypingWinsAsync();
        await CaretWinsAsync();
        await QuitAndSwitchFlushAsync();
        await FlushDuringRemoteApplyAsync();
        await PutsAreCoalescedAsync();
        await OldHostAsync();
        await OwnersAndUnfiledAsync();
        await InProcessAsync();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolSharedDraftChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // Where a composer goes to leave the conversation it was in.
    private const string OtherA = "google-direct:elsewhere";

    // The stored shape of the drafts' own (internal) record, SavedDraft.
    private sealed record Draft(string Text, string? ReplyId, string? ReplyPreview);

    private static string DraftKey(string chat) => PrivateState.KeyOf(Profile, "draft", chat);

    // ---- What is shared ----

    private static void Categories()
    {
        var added = SharedCategories.All.Where(category => category.Since == ProtocolVersion.SharedDrafts).ToList();
        Check(ProtocolVersion.SharedDrafts == 6 && added.Count == 2 && added.All(category => category is { Row: null, Policy: SharedConflictPolicy.LastWriterWins })
            && added.Any(category => category.Category == "draft") && added.Any(category => category.Category == "draft-owner"));
        // Filed exactly as the composer and DraftOwners file them: the allowlist computes the key PrivateState does.
        Check(SharedCategories.Draft.KeyOf(Profile, "google-direct:a") == DraftKey("google-direct:a")
            && SharedCategories.DraftOwner.KeyOf(Profile, DraftOwners.KnownScopesId) == SharedCategories.DraftOwner.KeyOf(Profile, DraftOwners.KnownScopesId));
        Check(SharedCategories.Match(DraftKey("google-direct:a"), Profile) is { Since: 6 }
            && SharedCategories.Match(SharedCategories.DraftOwner.KeyOf(Profile, "marker"), Profile) is { Since: 6 });
        // Never to a peer of version 5, which keeps its drafts on its own device.
        Check(SharedCategories.Match(DraftKey("google-direct:a"), Profile, protocol: 5) is null
            && SharedCategories.Match(SharedCategories.DraftOwner.KeyOf(Profile, "marker"), Profile, protocol: 5) is null);
        // The words kept for no account yet name one composer of one device and are no category: whatever their key, it
        // is never shared.
        var unfiled = PrivateState.KeyOf(Profile, "draft-unfiled", "messenger:x\nwriter");
        Check(unfiled.StartsWith("draft-unfiled:", StringComparison.Ordinal) && !SharedCategories.MayBeShared(unfiled) && SharedCategories.Match(unfiled, Profile) is null);
        Console.WriteLine("PASS The drafts and the rows noting who owns them are shared at version 6, last writer wins; the words kept for no account yet are not");
    }

    // ---- A client's composer ----

    private sealed class Identity : IServerIdentity
    {
        public string? Messenger;
        public bool GooglePaired => true;
        public event EventHandler? Changed { add { } remove { } }
        public Task<ServerIdentity> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ServerIdentity(true, "synthetic-profile", Messenger is null ? [] : [new(MessengerModels.Account, Messenger)]));
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    // Accepts the permission check; no send is ever expected.
    private sealed class Backend : IMessageSender, IMessageActions
    {
        public int Sends;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) { Sends++; throw new NotSupportedException(); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MessageActionOptions(true, [], []));
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default) { Sends++; throw new NotSupportedException(); }
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) { Sends++; throw new NotSupportedException(); }
    }

    // A device as the window composes it for a client of a server: the composed client, with the draft owners and the
    // list's draft index it made over its replica, and composers.
    private sealed class Rig : IDisposable
    {
        private readonly List<ComposerViewModel> made = [];
        public TestClient Device { get; }
        public Identity Identity { get; } = new();
        public DraftOwners Owners { get; }
        public ComposerDrafts Index { get; }
        public Backend Sender { get; } = new();
        public Outbox Outbox { get; }
        public Lines Lines => Device.Lines;
        public PrivateState State => Device.State;

        /// <param name="wrap">What the composed client reads its replica through (a check's hold on a read).</param>
        public Rig(TestServer host, string folder, string? messenger = null, Func<ReplicatedStateStore, IPrivateStateStore>? wrap = null)
        {
            Identity.Messenger = messenger;
            Device = new TestClient(host, folder, sender: Sender, identity: Identity, wrap: wrap);
            Owners = Device.Composed.DraftOwners;
            Index = Device.Composed.ComposerDrafts;
            Outbox = Device.Outbox;
        }

        public ComposerViewModel Composer(TimeSpan? interval = null)
        {
            var composer = new ComposerViewModel(Sender, Outbox, Sender, Device.State, null, Index, null, Owners) { IsLive = true };
            if (interval is { } wait) composer.SharedPutInterval = wait;
            made.Add(composer);
            return composer;
        }

        public Task ReadyAsync() => Device.SyncedAsync();

        // The draft this device's replica holds for a chat (null: none).
        public async Task<string?> ReplicaTextAsync(string chat) => (await State.ReadAsync<Draft>(Profile, "draft", chat))?.Text;

        public Task SettledAsync(string what) => Until(async () => await Device.Replica.PendingCountAsync() == 0, what);

        public void Dispose()
        {
            foreach (var composer in made) composer.Dispose();
            Device.Dispose();
        }
    }

    // The server's text for a chat's draft (null: none).
    private static async Task<string?> HostTextAsync(TestServer host, string chat) =>
        (await host.RowsAsync()).FirstOrDefault(row => row.Key == DraftKey(chat))?.Value is { } value ? value.GetProperty("Text").GetString() : null;

    private static Task HostHoldsAsync(TestServer host, string chat, string? text, string what) =>
        Until(async () => await HostTextAsync(host, chat) == text, what);

    private static Task SwitchAwayAsync(ComposerViewModel composer) => composer.SelectAsync(OtherA);

    // ---- A closed conversation, and an open one nobody has touched ----

    private static async Task ClosedAndUntouchedAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Rig(host, root.Sub("a"));
        using var b = new Rig(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        await b.Index.LoadAsync(b.State, Profile);
        const string closed = "google-direct:closed", open = "google-direct:open", fresh = "google-direct:fresh";
        var onA = a.Composer();
        var onB = b.Composer();

        // B has been in the conversation (nothing was there) and moved on: this composer holds its empty draft in
        // memory.
        await onB.SelectAsync(closed);
        await onB.SelectAsync(OtherA);
        // A types in it and leaves it.
        await onA.SelectAsync(closed);
        onA.Text = "typed on A";
        Check(onA.SelectReply(closed, "m1", "A's reply target"));
        await SwitchAwayAsync(onA);
        await HostHoldsAsync(host, closed, "typed on A", "A's draft on the host");
        await Until(() => b.Lines.Count("^drafts remote applied=1 kept=0$") >= 1, "B's composer told");
        // B's composer shows it when it opens the conversation again, from memory, with the reply it answers, and the
        // list's line follows too.
        await onB.SelectAsync(closed);
        Check(onB.Text == "typed on A" && onB.HasReply && onB.ReplyPreview == "A's reply target", onB.Text);
        await onB.SelectAsync(OtherA);
        await Until(() => b.Index.For(closed) == "typed on A", "B's list line");
        // B leaving it again writes nothing: it holds what is stored (a rewrite would reach every device, and after a
        // quit put stale words back).
        var puts = b.Lines.Count("^shared put ");
        await onB.SelectAsync(closed);
        await onB.SelectAsync(OtherA);
        // Fixed: the composer gives no signal that it has decided to write nothing; a stray put would arrive after a moment.
        await Task.Delay(100);
        Check(b.Lines.Count("^shared put ") == puts && await b.Device.Replica.PendingCountAsync() == 0, "B put what it only looked at");

        // A conversation this composer never held is read from the replica when it opens.
        await onA.SelectAsync(fresh);
        onA.Text = "never held on B";
        await SwitchAwayAsync(onA);
        await HostHoldsAsync(host, fresh, "never held on B", "A's second draft on the host");
        await Until(async () => await b.ReplicaTextAsync(fresh) == "never held on B", "B's replica");
        var later = b.Composer();
        await later.SelectAsync(fresh);
        Check(later.Text == "never held on B");

        // Open on B and untouched: another device's change is in the box with no action.
        await onB.SelectAsync(open);
        Check(onB.Text == "");
        await onA.SelectAsync(open);
        onA.Text = "A writes while B looks";
        await SwitchAwayAsync(onA);
        await Until(() => onB.Text == "A writes while B looks", "an untouched open box taking it");
        // And it follows a clearing: A sends (or deletes) it.
        await onA.SelectAsync(open);
        Check(onA.Text == "A writes while B looks");
        onA.Text = "";
        await SwitchAwayAsync(onA);
        await Until(() => onB.Text == "", "an untouched open box taking the clearing");
        await HostHoldsAsync(host, open, null, "the draft gone from the host");
        // Nothing of the words is in a log line.
        foreach (var line in a.Lines.All.Concat(b.Lines.All))
            Check(!line.Contains("typed on A", StringComparison.Ordinal) && !line.Contains("never held", StringComparison.Ordinal) && !Regex.IsMatch(line, "[0-9A-F]{40}"), line);
        Console.WriteLine("PASS A draft typed on A reaches B's closed conversation (held in memory or never opened), its list line, and an open box nobody has touched; B only looking at one puts nothing");
    }

    // ---- The person typing now wins ----

    private static async Task TypingWinsAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Rig(host, root.Sub("a"));
        using var b = new Rig(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        const string chat = "google-direct:typing";
        var onA = a.Composer();
        var onB = b.Composer();
        await onB.SelectAsync(chat);
        await onA.SelectAsync(chat);
        // B is typing; A's change arrives meanwhile (A saves at once; B's own save is 400 ms behind its typing).
        onB.Text = "B is typing this";
        onA.Text = "A's words";
        await onA.FlushDraftAsync(chat);
        await Until(() => b.Lines.Count("^drafts remote applied=0 kept=1$") >= 1, "B's composer told, and keeping its words");
        Check(onB.Text == "B is typing this", "A's draft replaced the words B is typing: " + onB.Text);
        // B's own next save simply overwrites it on the server.
        await HostHoldsAsync(host, chat, "B is typing this", "B's save over A's");
        // A's box was changed here as well, so it keeps A's words too: whoever typed last in a box has the box.
        await Until(() => a.Lines.Count("^drafts remote applied=0 kept=1$") >= 1, "A told");
        Check(onA.Text == "A's words");
        // B's words were kept in its box without being saved again; A writes once more, B keeps them still...
        onA.Text = "A again";
        await onA.FlushDraftAsync(chat);
        await HostHoldsAsync(host, chat, "A again", "A's second save");
        await Until(() => b.Lines.Count("^drafts remote applied=0 kept=1$") >= 2, "B told again");
        Check(onB.Text == "B is typing this");
        // ...and leaving the conversation saves them over it: the person who typed in this box last wrote last.
        await onB.SelectAsync(OtherA);
        await HostHoldsAsync(host, chat, "B is typing this", "B's save on leaving");
        foreach (var line in a.Lines.All.Concat(b.Lines.All))
            Check(!line.Contains("typing this", StringComparison.Ordinal) && !line.Contains("A again", StringComparison.Ordinal), line);
        Console.WriteLine("PASS Words being typed are never replaced by another device's draft (`drafts remote applied=0 kept=1`), and the typist's next save overwrites it");
    }

    private static async Task CaretWinsAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Rig(host, root.Sub("a"));
        using var b = new Rig(host, root.Sub("b"));
        await a.ReadyAsync();
        await b.ReadyAsync();
        const string chat = "google-direct:caret";
        var onA = a.Composer();
        var onB = b.Composer();
        await onB.SelectAsync(chat);
        onB.InputFocused = true;
        await onA.SelectAsync(chat);
        onA.Text = "from A";
        await SwitchAwayAsync(onA);
        await HostHoldsAsync(host, chat, "from A", "A's draft");
        await Until(() => b.Lines.Count("^drafts remote applied=0 kept=1$") >= 1, "B told");
        // The caret is in B's untouched box: the draft waits, and is taken once the caret is gone.
        Check(onB.Text == "");
        onB.InputFocused = false;
        await Until(() => onB.Text == "from A", "the draft taken when the caret left");
        // Focus lost with words typed keeps them.
        onB.InputFocused = true;
        onB.Text = "typed at the caret";
        onB.InputFocused = false;
        // Fixed: losing focus gives no signal when it decides to keep the words; a replaced text would show after a moment.
        await Task.Delay(50);
        Check(onB.Text == "typed at the caret");
        Console.WriteLine("PASS A draft that comes while the caret is in the box waits, and is taken when the caret leaves unless words were typed");
    }

    // ---- Leaving and quitting ----

    private static async Task QuitAndSwitchFlushAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Rig(host, root.Sub("a"));
        await a.ReadyAsync();
        const string quit = "google-direct:quit", leave = "google-direct:leave";
        // A long interval: whatever reaches the server here did not wait for it.
        var composer = a.Composer(TimeSpan.FromSeconds(30));
        await composer.SelectAsync(leave);
        composer.Text = "first";
        await HostHoldsAsync(host, leave, "first", "the debounced save");
        // Typed again at once: held back by the interval; leaving the conversation sends it now.
        composer.Text = "second, left at once";
        var clock = Stopwatch.StartNew();
        await composer.SelectAsync(OtherA);
        await HostHoldsAsync(host, leave, "second, left at once", "the switch");
        Check(clock.Elapsed < TimeSpan.FromSeconds(10), "the switch waited for the interval");
        await composer.SelectAsync(quit);
        composer.Text = "typed, then quit";
        Check(await composer.FlushDraftsAsync());
        await HostHoldsAsync(host, quit, "typed, then quit", "the quit");
        Console.WriteLine("PASS Leaving a conversation and quitting save at once, whatever the interval between puts of a draft being typed");
    }

    // The replica with the read of a draft row held back on demand, so another device's draft can be caught between the
    // composer taking its gate to read it and installing it in memory.
    private sealed class Stalling(ReplicatedStateStore inner) : IPrivateStateStore, IConditionalSharedRows
    {
        public volatile TaskCompletionSource? Stall;
        public readonly TaskCompletionSource Stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default)
        {
            var stall = Stall;
            if (stall is not null && key.StartsWith("draft:", StringComparison.Ordinal))
            {
                Stalled.TrySetResult();
                await stall.Task;
            }
            return await inner.ReadAsync(key, cancellationToken);
        }
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default) => inner.WriteAsync(key, value, cancellationToken);
        public Task WriteInPlaceAsync(string key, byte[] value, CancellationToken cancellationToken = default) => inner.WriteInPlaceAsync(key, value, cancellationToken);
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) => inner.DeleteAsync(key, cancellationToken);
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) => inner.KeysAsync(prefix, cancellationToken);
        public Task<FollowedRow> FollowAsync(string key, ISharedRowFollower follower, CancellationToken cancellationToken = default) => inner.FollowAsync(key, follower, cancellationToken);
        public bool Shares(string key, string profile) => ((ISharedRows)inner).Shares(key, profile);
        public Task WriteAsync(string key, byte[] value, long tag, CancellationToken cancellationToken = default) => inner.WriteAsync(key, value, tag, cancellationToken);
        public int SharedValueLimit => inner.SharedValueLimit;
        bool ISharedRows.Shares(string key) => ((ISharedRows)inner).Shares(key);
        public Task<bool> AddAsync(string key, byte[] value, CancellationToken cancellationToken = default) => inner.AddAsync(key, value, cancellationToken);
        // The replica's conditional writes, kept as the composed client's other stores (the saved messages' create-only
        // save) use them.
        public Task<(byte[]? Value, long Rev, string? Epoch)> ReadWithRevAsync(string key, CancellationToken cancellationToken = default) => inner.ReadWithRevAsync(key, cancellationToken);
        public Task WriteIfAsync(string key, byte[] value, long ifRev, string? epoch, CancellationToken cancellationToken = default) => inner.WriteIfAsync(key, value, ifRev, epoch, cancellationToken);
        public Task WriteAfterPendingAsync(string key, byte[] value, CancellationToken cancellationToken = default) => inner.WriteAfterPendingAsync(key, value, cancellationToken);
        public event EventHandler<IReadOnlyList<string>>? ServerChanged { add => inner.ServerChanged += value; remove => inner.ServerChanged -= value; }
    }

    // Quitting (or leaving a conversation) while another device's draft for a conversation visited earlier is being
    // taken: the composer's snapshot of that conversation was its old, empty draft, and writing it after the new words
    // are installed would delete A's draft without anyone editing it here.
    private static async Task FlushDuringRemoteApplyAsync()
    {
        foreach (var quit in new[] { true, false })
        {
            using var root = new Folder();
            using var host = new TestServer();
            using var a = new Rig(host, root.Sub("a"));
            // B's client reads its replica through a hold on its draft rows.
            Stalling? stalling = null;
            using var b = new Rig(host, root.Sub("b"), wrap: replica => stalling = new Stalling(replica));
            var held = stalling!;
            await a.ReadyAsync();
            await b.ReadyAsync();
            const string chat = "google-direct:flush-during-apply";
            var onA = a.Composer();
            var onB = b.Composer();
            // B visited the conversation (empty) and moved on.
            await onB.SelectAsync(chat);
            await onB.SelectAsync(OtherA);
            held.Stall = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await onA.SelectAsync(chat);
            onA.Text = "A's draft";
            await SwitchAwayAsync(onA);
            // B's composer is taking A's draft, holding its gate, when it quits.
            await Within(held.Stalled.Task);
            var flush = quit ? onB.FlushDraftsAsync() : onB.FlushDraftAsync(chat);
            // Fixed: the flush is parked behind the held read with no signal that it got there.
            await Task.Delay(100);
            held.Stall.SetResult();
            Check(await flush);
            await Until(() => b.Lines.Has("^drafts remote applied="), "B's composer to take it");
            // Fixed: the composer gives no signal that it has decided to write nothing; a stray delete would arrive after a moment.
            await Task.Delay(200);
            Check(await HostTextAsync(host, chat) == "A's draft", (quit ? "quit" : "leave") + " deleted the draft another device wrote");
            await Until(async () => await b.ReplicaTextAsync(chat) == "A's draft", "B's replica");
        }
        Console.WriteLine("PASS Quitting or leaving while another device's draft is being taken does not write the old empty draft over it");
    }

    private static async Task PutsAreCoalescedAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        using var a = new Rig(host, root.Sub("a"));
        await a.ReadyAsync();
        const string chat = "google-direct:coalesced";
        var interval = TimeSpan.FromMilliseconds(1500);
        var composer = a.Composer(interval);
        await composer.SelectAsync(chat);
        composer.Text = "a";
        await HostHoldsAsync(host, chat, "a", "the first put");
        var first = Stopwatch.StartNew();
        // The answer reaches A after the host holds the row, later over a real wire.
        await Until(() => a.Lines.Count("^shared put n=1") >= 1, "the first put's answer");
        Check(a.Lines.Count("^shared put n=1") == 1);
        // Typed again with pauses long enough to save each time (400 ms), three times in a second: one put more, and
        // not before the interval is out.
        composer.Text = "ab";
        await Task.Delay(450);
        composer.Text = "abc";
        await Task.Delay(450);
        composer.Text = "abcd";
        var early = (Puts: a.Lines.Count("^shared put n=1"), Elapsed: first.Elapsed);
        Check(early.Puts == 1 || early.Elapsed >= interval, "a second put inside the interval");
        await HostHoldsAsync(host, chat, "abcd", "the second put");
        Check(first.Elapsed >= interval - TimeSpan.FromMilliseconds(250), "the second put came after " + first.ElapsedMilliseconds + " ms");
        await a.SettledAsync("nothing left to send");
        // The writes the replica folded are not counted as puts: one, and the one before.
        Check(a.Lines.Count("^shared put n=1") == 2, string.Join(" | ", a.Lines.All.Where(line => line.StartsWith("shared put", StringComparison.Ordinal))));
        Console.WriteLine("PASS A draft being typed is put at most once in SharedPutInterval, the last words winning");
    }

    // ---- A server that does not keep them ----

    private static async Task OldHostAsync()
    {
        using var root = new Folder();
        using var host = new TestServer { Highest = 5 };
        using var a = new Rig(host, root.Sub("a"));
        await a.ReadyAsync();
        const string chat = "google-direct:old-host";
        // A long interval that must not apply: a server of 5 keeps no drafts, so they are saved at the usual pace and
        // stay on this device.
        var composer = a.Composer(TimeSpan.FromSeconds(30));
        await composer.SelectAsync(chat);
        composer.Text = "one";
        await Until(async () => await a.ReplicaTextAsync(chat) == "one", "the first save");
        composer.Text = "two";
        var clock = Stopwatch.StartNew();
        await Until(async () => await a.ReplicaTextAsync(chat) == "two", "the second save, not held back");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5));
        // Fixed: the host gives no signal that it did not receive a draft; a stray put would arrive after a moment.
        await Task.Delay(100);
        Check((await host.RowsAsync()).All(row => !row.Key.StartsWith("draft", StringComparison.Ordinal)) && !a.Lines.Has("^shared put "), "a draft reached a host of 5");
        // It is waiting for a server that keeps it, not lost: the server is upgraded and the draft goes.
        Check(await a.Device.Replica.PendingCountAsync() >= 1);
        host.Highest = ProtocolVersion.Current;
        host.Sever();
        await HostHoldsAsync(host, chat, "two", "the draft held for a host of 6");
        // Another device then sees it.
        using var b = new Rig(host, root.Sub("b"));
        await b.ReadyAsync();
        await Until(async () => await b.ReplicaTextAsync(chat) == "two", "B's replica");
        Console.WriteLine("PASS A host of 5 keeps no drafts: they stay on the device, at the usual pace, and go once the host keeps them");
    }

    // ---- Who owns a draft, and the words kept for no account ----

    private static async Task OwnersAndUnfiledAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        const string scopeS = "scope-account-s", scopeT = "scope-account-t", group = "messenger:group-both-are-in", legacy = "messenger:legacy-listed", noAccount = "messenger:written-with-no-account";
        using var a = new Rig(host, root.Sub("a"), scopeS);
        using var b = new Rig(host, root.Sub("b"), scopeS);
        using var c = new Rig(host, root.Sub("c"), scopeT);
        using var d = new Rig(host, root.Sub("d"));
        foreach (var rig in new[] { a, b, c, d }) await rig.ReadyAsync();
        await a.Owners.RefreshAsync();
        await b.Owners.RefreshAsync();
        await c.Owners.RefreshAsync();
        var onA = a.Composer();
        var onB = b.Composer();
        var onC = c.Composer();
        var onD = d.Composer();

        // A Messenger draft is filed under the account that wrote it, and the same account on another device finds it;
        // another account does not.
        await onA.SelectAsync(group);
        onA.Text = "words written as S";
        await SwitchAwayAsync(onA);
        var filedKey = PrivateState.KeyOf(DraftOwners.FileUnder(Profile, group, scopeS), "draft", group);
        await Until(async () => (await host.RowsAsync()).Any(row => row.Key == filedKey), "S's draft on the host");
        Check(!(await host.RowsAsync()).Any(row => row.Key == DraftKey(group)), "the draft was filed under the profile alone");
        await Until(async () => (await b.State.ReadAsync<Draft>(DraftOwners.FileUnder(Profile, group, scopeS), "draft", group))?.Text == "words written as S", "S's draft on B");
        await onB.SelectAsync(group);
        Check(onB.Text == "words written as S", onB.Text);
        await onC.SelectAsync(group);
        Check(onC.Text == "", "account T was handed S's draft");

        // The attribution of drafts saved before accounts owned them: its rows are shared, so a second device does not
        // attribute them again.
        await a.State.WriteAsync(Profile, "draft", legacy, new Draft("Old listed draft", null, null));
        Check(await a.Owners.ClaimAsync(Profile, [legacy]));
        var marker = SharedCategories.DraftOwner.KeyOf(Profile, "marker");
        await Until(async () => (await host.RowsAsync()).Any(row => row.Key == marker), "the attribution marker on the host");
        await Until(async () => await b.State.ReadAsync<JsonElement>(Profile, SharedCategories.DraftOwner.Category, "marker") is { ValueKind: JsonValueKind.Object }, "the marker on B");

        // Words kept for no account name a composer of this device and never leave it.
        await onD.SelectAsync(noAccount);
        onD.Text = "kept for no account";
        Check(await onD.FlushDraftsAsync());
        Check((await d.State.ReadCategoryAsync<JsonElement>("draft-unfiled")).Count == 1, "the words were not kept");
        await d.SettledAsync("nothing of D's to send");
        // Fixed: the replica has nothing to send, so no put gives a signal; a stray one would arrive after a moment.
        await Task.Delay(100);
        var rows = await host.RowsAsync();
        Check(rows.All(row => !row.Key.StartsWith("draft-unfiled:", StringComparison.Ordinal)), "unfiled words reached the host");
        Check(!rows.Any(row => row.Value is { } value && value.GetRawText().Contains("kept for no account", StringComparison.Ordinal)), "the words reached the host in another row");
        Console.WriteLine("PASS A Messenger draft is filed under the account and found by it on another device, the attribution rows are shared, and the words kept for no account stay on the device");
    }

    // ---- In process ----

    // A store that is only a dictionary, recording what it was asked to do.
    private sealed class Recording : IPrivateStateStore
    {
        public readonly Dictionary<string, byte[]> Values = [];
        public readonly List<string> Operations = [];
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default)
        {
            lock (Operations) Operations.Add("write " + key[..Math.Min(12, key.Length)] + " " + System.Text.Encoding.UTF8.GetString(value));
            Values[key] = value;
            return Task.CompletedTask;
        }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            lock (Operations) Operations.Add("delete " + key[..Math.Min(12, key.Length)]);
            Values.Remove(key);
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(Values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray());
        public string[] Seen { get { lock (Operations) return [.. Operations]; } }
    }

    private static async Task InProcessAsync()
    {
        // state.db shares nothing, so nothing here is subscribed, throttled, skipped or kept: the composer saves at the
        // same moments, the same bytes, as before.
        Check(!typeof(ISharedRows).IsAssignableFrom(typeof(SqlitePrivateStateStore)) && typeof(ISharedRows).IsAssignableFrom(typeof(ReplicatedStateStore)));
        var store = new Recording();
        var state = new PrivateState(store, new FakeTokens(LocalKey));
        Check(state.Shared is null);
        var owners = new DraftOwners(new Identity(), null, state);
        var index = new ComposerDrafts(owners);
        var backend = new Backend();
        using var composer = new ComposerViewModel(backend, new Outbox(backend, []), backend, state, null, index, null, owners) { IsLive = true };
        // An interval that would show if it applied, and a caret that would guard if it counted.
        composer.SharedPutInterval = TimeSpan.FromSeconds(60);
        composer.InputFocused = true;
        var hostRows = typeof(ComposerDrafts).GetField("hostRows", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Check(hostRows.GetValue(index) is null && typeof(ComposerDrafts).GetField("edited", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(index) is HashSet<string> { Count: 0 });
        await index.LoadAsync(state, Profile);
        Check(typeof(ComposerDrafts).GetField("following", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(index) is null, "the index follows a store that shares nothing");

        const string x = "google-direct:in-process-x", y = "google-direct:in-process-y";
        await composer.SelectAsync(x);
        composer.Text = "hello";
        // The first save after the pause in typing, and a second one straight after it: neither waits for an interval.
        var clock = Stopwatch.StartNew();
        await Until(() => Task.FromResult(store.Seen.Length == 1), "the first save");
        composer.Text = "hello there";
        await Until(() => Task.FromResult(store.Seen.Length == 2), "the second save");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5), "a save waited for an interval in process");
        // Leaving rewrites what is stored and an untouched empty conversation is removed; quitting
        // writes every conversation seen.
        await composer.SelectAsync(y);
        await composer.SelectAsync(null);
        Check(await composer.FlushDraftsAsync());
        var stored = "{\"Text\":\"hello there\",\"ReplyId\":null,\"ReplyPreview\":null}";
        var key = PrivateState.KeyOf(Profile, "draft", x)[..12];
        var expected = new[]
        {
            $"write {key} {{\"Text\":\"hello\",\"ReplyId\":null,\"ReplyPreview\":null}}",
            $"write {key} {stored}",
            $"write {key} {stored}",
            $"delete {PrivateState.KeyOf(Profile, "draft", y)[..12]}",
            $"write {key} {stored}",
            $"delete {PrivateState.KeyOf(Profile, "draft", y)[..12]}",
        };
        Check(store.Seen.SequenceEqual(expected), string.Join(" | ", store.Seen));
        Console.WriteLine("PASS In process the composer and the draft index subscribe to nothing and save the same bytes at the same moments as before (no interval, no skipped rewrite)");
    }
}
