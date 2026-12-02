using MessageLink.App.Services;
using MessageLink.Client;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

/// <summary> The one rig for checks of <see cref="ScheduledSends"/> through the interface the window uses: the module
/// built as the window's composed client builds it (<see cref="SendLater"/>), over a <see
/// cref="FakeLink"/> that models a server (or none, as the in-process app and the sample have), a <see
/// cref="PrivateState"/> over an in-memory store that can fail a write and switch or clear the profile, a real <see
/// cref="Outbox"/> over a counting sender, a <see cref="ManualClock"/> and a real interrupted-send record. Nothing here
/// reaches a service, an account or Windows. Time moves only when a check moves it.
/// </summary>
internal sealed class ScheduledRig : IDisposable
{
    public static readonly DateTimeOffset Start = new(DateTimeOffset.UtcNow.Year, DateTimeOffset.UtcNow.Month, DateTimeOffset.UtcNow.Day, 10, 0, 0, TimeSpan.Zero);
    // How long SettleAsync waits for the module to go quiet before the check fails rather than hangs.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(4);

    public ManualClock Clock { get; }
    public MemoryStore Store { get; }
    public Credential Tokens { get; }
    public FakeSender Sender { get; }
    public Outbox Outbox { get; }
    public PrivateState State { get; }
    public InterruptedSends Interrupted => sendLater.Interrupted;
    private readonly SendLater sendLater;
    /// <summary>The server this PC is a client of; null for a PC with no link (the in-process app, the sample, the
    /// layout probe).</summary>
    public FakeLink? Link { get; }
    public ScheduledSends Scheduled => sendLater.Scheduled;
    /// <summary>The signed-in account the conversation belongs to now; null means no check, as for every service but
    /// Messenger.</summary>
    public string? Scope { get; set; }
    /// <summary>When set, the account lookup a PC Schedule makes waits here first (completing <see
    /// cref="ScopeReached"/>), as a slow one does.</summary>
    public Task? ScopeGate { get; set; }
    public TaskCompletionSource ScopeReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<string> log = [];
    private readonly List<string> changes = [];

    private ScheduledRig(MemoryStore store, ManualClock clock, FakeSender sender, Credential tokens, FakeLink? link)
    {
        Clock = clock; Store = store; Sender = sender; Tokens = tokens; Link = link;
        Outbox = new Outbox(Sender, []);
        State = new PrivateState(Store, Tokens);
        sendLater = new SendLater(Outbox, Sender, Sender, State, log: line => { lock (log) log.Add(line); }, clock: Clock,
            accountOf: async _ =>
            {
                if (ScopeGate is { } gate) { ScopeReached.TrySetResult(); await gate; }
                return Scope;
            }, server: link);
        Scheduled.Changed += (_, chatId) => { lock (changes) changes.Add(chatId); };
    }

    /// <summary>A PC with no link to a server, whose schedule is always its own. A later run passes the same store and
    /// clock, as the real ones share the disk and the time.</summary>
    public static Task<ScheduledRig> CreateAsync(MemoryStore? store = null, ManualClock? clock = null, FakeSender? sender = null) =>
        Task.FromResult(new ScheduledRig(store ?? new MemoryStore(), clock ?? new ManualClock(Start), sender ?? new FakeSender(), new Credential(), null));

    /// <summary>A PC that is a client of a server, with custody as given. Not started: a check calls <see
    /// cref="ScheduledSends.StartAsync"/>, as the app does.</summary>
    public static ScheduledRig Linked(Custody custody = Custody.Server, bool autoPublish = true)
    {
        var clock = new ManualClock(Start);
        var tokens = new Credential();
        var link = new FakeLink(clock, () => NotificationIdentity.ProfileOf(tokens.Key)) { AutoPublish = autoPublish };
        link.SetQuietly(custody);
        return new ScheduledRig(new MemoryStore(), clock, new FakeSender(), tokens, link);
    }

    /// <summary>The next run of the app: a new module, outbox, sender and interrupted-send record over the same store,
    /// profile, clock and server. This run is disposed.</summary>
    public ScheduledRig Again()
    {
        Dispose();
        Link?.Detach();
        return new ScheduledRig(Store, Clock, new FakeSender(), Tokens, Link);
    }

    /// <summary> Until the module has finished what it was doing (<see cref="ScheduledSends.Idle"/>), delivering the
    /// replica's catching up on the way (<see cref="FakeLink.Deliver"/>), whose event starts more work the next
    /// <c>Idle</c> includes. A call the check holds is the check's to release. Fails, never hangs, past <see
    /// cref="Patience"/>.
    /// </summary>
    public async Task SettleAsync()
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            var left = Patience - waited.Elapsed;
            try { await Scheduled.Idle.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero); }
            catch (TimeoutException) { throw new TimeoutException("The scheduled sends never settled."); }
        }
        while (Link?.Deliver() == true);
    }

    public async Task MoveAsync(TimeSpan by) { Clock.Advance(by); await SettleAsync(); }

    /// <summary>The conversations <c>Changed</c> has named so far ("" for all), in order.</summary>
    public IReadOnlyList<string> Changes { get { lock (changes) return [.. changes]; } }
    public int ChangeCount { get { lock (changes) return changes.Count; } }
    public IReadOnlyList<string> ChangesSince(int mark) { lock (changes) return [.. changes.Skip(mark)]; }

    /// <summary>The PC's own saved list, as the next run would read it.</summary>
    public async Task<ScheduledSend[]> SavedAsync() =>
        await State.ProfileAsync() is { } profile ? await State.ReadAsync<ScheduledSend[]>(profile, "scheduled", "all") ?? [] : [];

    /// <summary>The module's log so far, for a check that prints it when it fails.</summary>
    public IReadOnlyList<string> Lines { get { lock (log) return [.. log]; } }

    public int Logged(params string[] parts) { lock (log) return log.Count(line => parts.All(part => line.Contains(part, StringComparison.Ordinal))); }

    /// <summary>Whether any log line names any of these words.</summary>
    public bool LogNames(params string[] words) { lock (log) return log.Any(line => words.Any(word => line.Contains(word, StringComparison.Ordinal))); }

    public void Dispose() { sendLater.Dispose(); Outbox.Dispose(); }

    // ---- The server ----

    /// <summary>Which schedule may fire: none known yet, the PC's own engine (a server below protocol 9), or the
    /// server's.</summary>
    public enum Custody { Unknown, Pc, Server }
    public enum Verb { Create, Edit, Cancel, SendNow, Discard, Read }
    /// <summary> How the server answers a command. <see cref="Lost"/>: carried out and the answer lost, with nothing in
    /// the journal to settle it; <see cref="LostUnreached"/>: lost before it reached the server. <see
    /// cref="Unsupported"/> is an older server's answer. An answer the journal could settle is no different from <see
    /// cref="Normal"/> here.
    /// </summary>
    public enum Answer { Normal, Lost, LostUnreached, Refused, Conflict, AlreadySending, Unsupported, Offline }

    /// <summary>A call stopped at the door until the check lets it through.</summary>
    public sealed class Hold
    {
        private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>A held call has arrived.</summary>
        public Task Reached => reached.Task;
        public void Release() => released.TrySetResult();
        internal Task PassAsync() { reached.TrySetResult(); return released.Task; }
    }

    /// <summary>A message the server holds, at its rev, filed under the profile of the device that made it.</summary>
    public sealed record ServerRow(ScheduledSend Item, long Rev, string Profile);

    /// <summary>
    /// A server as a client sees it through its link: the rows it holds, each at a rev of its own; the replica's copy of them (<see cref="Publish"/>; at once after each change
    /// while <see cref="AutoPublish"/>, at the next settle); the five commands, each of which can be held, lost, refused, conflicting or unsupported; the journal's first answer to a repeated
    /// operation id; ids retired once their message is gone; its own firing, recorded, the row deleted after it fires; custody, settable mid-run, with its answer able to be held;
    /// and the stand-ins the device keeps. Rows and stand-ins are read and kept under the profile the module names, as the App's link reads them.
    /// </summary>
    public sealed class FakeLink(TimeProvider clock, Func<string?> profile) : IScheduledServer
    {
        // The server's record of sends that may not have gone: none here (ServerScheduledChecks holds a server's own),
        // and one dismissed asks nothing.
        public event EventHandler? UnsettledChanged { add { } remove { } }
        public Task<IReadOnlyList<SharedUnsettledSend>> ReadUnsettledAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<SharedUnsettledSend>>([]);
        public Task DismissUnsettledAsync(string operationId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public const string RefusedSentence = "Synthetic: the server would not do that.";
        private readonly object gate = new();
        private long rev = 6;
        private readonly Dictionary<string, ServerRow> rows = new(StringComparer.Ordinal);
        private List<ServerRow> replica = [];
        private readonly Dictionary<string, Journaled> journal = new(StringComparer.Ordinal);
        private readonly HashSet<string> retired = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Profile, string Id), StandInRecord> standIns = [];
        private readonly Dictionary<Verb, Queue<Answer>> planned = [];
        private readonly Dictionary<Verb, Hold> holds = [];
        private readonly List<string> calls = [];
        private readonly List<ServerRow> fired = [];
        private Custody custody;
        private Hold? custodyHold;
        private int activity;

        /// <summary> The replica follows each change of the server, with its event, at the next <see cref="Deliver"/>
        /// (the rig's settle), as the real replica's event arrives just after the answer. False leaves it where it was
        /// until <see cref="Publish"/>: a replica that is behind.
        /// </summary>
        public bool AutoPublish { get; set; } = true;
        private bool behind;
        private void MarkBehind() { if (AutoPublish) lock (gate) behind = true; }
        /// <summary>Delivers the replica's catching up, when it is behind and follows the server. True when it
        /// did.</summary>
        public bool Deliver()
        {
            lock (gate) { if (!behind) return false; behind = false; }
            Publish();
            return true;
        }
        /// <summary> The replica applies a command's change before the command's answer reaches the device (the server
        /// publishes its commit, and the event can overtake the answer), instead of just after it.
        /// </summary>
        public bool PublishesBeforeAnswering { get; set; }
        /// <summary>A Send now done fires the message at once, as the server's engine does within moments.</summary>
        public bool FiresOnSendNow { get; set; } = true;
        /// <summary>A create done answers rev 0, as the server does when it kept the message and could not read its rev
        /// back; the replica has the real one.</summary>
        public bool CreateRevUnread { get; set; }
        /// <summary>Every command fails as not connected until cleared.</summary>
        public volatile bool Offline;
        public volatile bool FailKeep;
        public bool FailStandInRead { get; set; }

        /// <summary>How many calls have started and ended, so a waiter can tell the link has gone quiet.</summary>
        public int Activity => Volatile.Read(ref activity);
        /// <summary>The commands asked, by name (create, edit, cancel, sendNow, discard-edit, discard-cancel), in
        /// order.</summary>
        public IReadOnlyList<string> Calls { get { lock (calls) return [.. calls]; } }
        // The files each create was asked with, in order: what a Send later handed the server, or asked again with.
        public List<IReadOnlyList<ScheduledAttachment>?> CreateFiles { get; } = [];
        /// <summary>Every message the server handed to its provider, once each.</summary>
        public IReadOnlyList<ScheduledSend> Fired { get { lock (gate) return [.. fired.Select(row => row.Item)]; } }
        /// <summary>What the server fired, each filed under the profile of the device that made it.</summary>
        public IReadOnlyList<ServerRow> FiredRows { get { lock (gate) return [.. fired]; } }
        public IReadOnlyList<ServerRow> Rows { get { lock (gate) return [.. rows.Values.OrderBy(row => row.Item.Due)]; } }
        public ServerRow? Row(string id) { lock (gate) return rows.GetValueOrDefault(id); }
        public bool IsRetired(string id) { lock (gate) return retired.Contains(id); }
        /// <summary>The stand-ins the device keeps under its profile now.</summary>
        public IReadOnlyList<StandInRecord> StandIns => StandInsOf(profile());
        private IReadOnlyList<StandInRecord> StandInsOf(string? p) { lock (gate) return p is null ? [] : [.. standIns.Where(entry => entry.Key.Profile == p).Select(entry => entry.Value)]; }

        public event EventHandler? ServerChanged;
        public event EventHandler? RowsChanged;

        public Custody Custody
        {
            get { lock (gate) return custody; }
            set { SetQuietly(value); Raise(ServerChanged); }
        }
        internal void SetQuietly(Custody value) { lock (gate) custody = value; }
        // A run of the app that ended no longer hears the link: the next run's module is the only one following it, as
        // a restarted app's is.
        internal void Detach() { ServerChanged = null; RowsChanged = null; }
        /// <summary>Raises <see cref="ServerChanged"/> with custody as it is, as a reconnect to the same server
        /// does.</summary>
        public void RaiseServerChanged() => Raise(ServerChanged);

        /// <summary>Every custody answer asked from now on answers what custody was when it was asked, once released: a
        /// settle made stale by a later change.</summary>
        public Hold HoldCustody() { var hold = new Hold(); lock (gate) custodyHold = hold; return hold; }
        /// <summary>The next call of this verb waits at the door until released.</summary>
        public Hold HoldNext(Verb verb) { var hold = new Hold(); lock (gate) holds[verb] = hold; return hold; }
        /// <summary>A hold of this verb no call has reached is taken down, so it cannot stop a later one.</summary>
        public void Disarm(Verb verb) { lock (gate) holds.Remove(verb); }
        /// <summary>Answers planned and not yet taken are dropped: every call answers as the server is.</summary>
        public void ClearPlans() { lock (gate) planned.Clear(); }
        /// <summary>The next calls of this verb answer these, one each, taken as each is asked; then the server answers
        /// as it is. A read can be held, not planned.</summary>
        public void Plan(Verb verb, params Answer[] answers)
        {
            if (verb == Verb.Read) throw new ArgumentException("A read of the replica answers what it holds; hold it instead.", nameof(verb));
            lock (gate)
            {
                if (!planned.TryGetValue(verb, out var queue)) planned[verb] = queue = new();
                foreach (var answer in answers) queue.Enqueue(answer);
            }
        }

        /// <summary>The replica catches up with the server, and says so.</summary>
        public void Publish() { lock (gate) replica = [.. rows.Values]; Raise(RowsChanged); }
        /// <summary>The replica says its rows changed (another device's change, or nothing at all).</summary>
        public void RaiseRowsChanged() => Raise(RowsChanged);
        /// <summary>A row only the replica holds (a cached row from an earlier server, rev 0 for one not read back
        /// yet), under the device's profile now.</summary>
        public void PlantReplica(ScheduledSend item, long atRev) { lock (gate) replica = [.. replica.Where(row => row.Item.Id != item.Id), new ServerRow(item, atRev, profile() ?? "")]; }

        /// <summary>A message the server holds without this device having asked: another device's, or the server's own
        /// change of one. A new rev each time.</summary>
        public ServerRow Put(ScheduledSend item)
        {
            ServerRow row;
            lock (gate) rows[item.Id] = row = new ServerRow(item, ++rev, profile() ?? "");
            MarkBehind();
            return row;
        }

        /// <summary>The server lets go of a message without sending it (cancelled from another device): its id is
        /// retired.</summary>
        public void Remove(string id)
        {
            lock (gate) { rows.Remove(id); retired.Add(id); }
            MarkBehind();
        }

        /// <summary> The server fires every waiting message whose time has come, as its own engine does; each is
        /// recorded and its row deleted. One whose time went by more than the send window ago is held as not sent
        /// (late), never sent by itself. Returns how many it fired.
        /// </summary>
        public int FireDue()
        {
            int count, held;
            lock (gate)
            {
                var now = clock.GetUtcNow();
                var due = rows.Values.Where(row => row.Item.State == ScheduledSendState.Waiting && row.Item.Due <= now).ToArray();
                var late = due.Where(row => now - row.Item.Due > ScheduledSendEngine.SendWindow).ToArray();
                foreach (var row in late) rows[row.Item.Id] = row with { Item = row.Item with { State = ScheduledSendState.NotSent, Reason = ScheduledSendReason.Late }, Rev = ++rev };
                foreach (var row in due.Except(late)) FireLocked(row.Item.Id);
                count = due.Length - late.Length;
                held = late.Length;
            }
            if (count + held > 0) MarkBehind();
            return count;
        }

        private void FireLocked(string id)
        {
            if (!rows.Remove(id, out var row)) return;
            fired.Add(row);
            retired.Add(id);
        }

        public async ValueTask<bool?> ServerFiresAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref activity);
            try
            {
                Custody value; Hold? hold;
                lock (gate) { value = custody; hold = custodyHold; }
                if (hold is not null) await hold.PassAsync();
                return value switch { Custody.Unknown => null, Custody.Pc => false, _ => true };
            }
            finally { Interlocked.Increment(ref activity); }
        }

        public async Task<IReadOnlyList<HostedScheduledRow>> ReadRowsAsync(string? p, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref activity);
            try
            {
                // Under the profile the read was asked for: a read held across a change of profile answers the earlier
                // one's rows.
                await DoorAsync(Verb.Read);
                lock (gate) return p is null ? [] : [.. replica.Where(row => row.Profile == p).Select(row => new HostedScheduledRow(row.Item, row.Rev))];
            }
            finally { Interlocked.Increment(ref activity); }
        }

        public async Task<IReadOnlyList<StandInRecord>> ReadStandInsAsync(string? p, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref activity);
            try
            {
                await Task.CompletedTask;
                if (FailStandInRead) throw new IOException("Synthetic: the replica could not be read.");
                return StandInsOf(p);
            }
            finally { Interlocked.Increment(ref activity); }
        }

        public Task KeepStandInAsync(string? p, StandInRecord record, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref activity);
            try
            {
                if (FailKeep) throw new IOException("Synthetic: the replica could not be written.");
                if (p is null) throw new IOException("There is no key to keep the stand-in under.");
                lock (gate) standIns[(p, record.Item.Id)] = record;
                return Task.CompletedTask;
            }
            finally { Interlocked.Increment(ref activity); }
        }

        public Task ForgetStandInAsync(string? p, string itemId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref activity);
            try
            {
                if (p is not null) lock (gate) standIns.Remove((p, itemId));
                return Task.CompletedTask;
            }
            finally { Interlocked.Increment(ref activity); }
        }

        public Task<ScheduledCommandResult> CreateAsync(string chatId, string text, DateTimeOffset due, string? replyToId, string? replyPreview, string? operationId = null,
            IReadOnlyList<ScheduledAttachment>? files = null, CancellationToken cancellationToken = default)
        {
            var op = operationId ?? ProtocolClient.NewOperationId();
            lock (CreateFiles) CreateFiles.Add(files);
            var id = ScheduledIds.Of(op);
            return CommandAsync(Verb.Create, "create", op, () => new ScheduledOutcomeUnknownException(ScheduledServerLink.UnknownSentence, op, id), filing =>
            {
                // An id whose message has gone is never made again; a time already gone is refused in the engine's
                // words, as the server refuses it.
                if (retired.Contains(id)) return Answered(new(ScheduledCommandStatus.Retired));
                if (due <= clock.GetUtcNow()) return new(null, "Choose a time that hasn't passed yet.");
                var row = rows[id] = new ServerRow(new ScheduledSend(id, chatId, text, due, clock.GetUtcNow(), replyToId, replyPreview,
                    Files: files is { Count: > 0 } ? [.. files.Select(file => file.Described)] : null), ++rev, filing);
                return Answered(new(ScheduledCommandStatus.Done, new HostedScheduledRow(row.Item, CreateRevUnread ? 0 : row.Rev)));
            });
        }

        public Task<ScheduledCommandResult> EditAsync(string id, long ifRev, CancellationToken cancellationToken = default) =>
            // A rev of 0 is read by the server as "discard this id" (the stand-in's command): modelled as the server
            // does, so a check can see one made.
            CommandAsync(Verb.Edit, "edit", null, Unknown, _ => ifRev == 0 ? DiscardLocked(id, edit: true) : TakeLocked(id, ifRev, edit: true));

        public Task<ScheduledCommandResult> CancelAsync(string id, long ifRev, CancellationToken cancellationToken = default) =>
            CommandAsync(Verb.Cancel, "cancel", null, Unknown, _ => ifRev == 0 ? DiscardLocked(id, edit: false) : TakeLocked(id, ifRev, edit: false));

        public Task<ScheduledCommandResult> SendNowAsync(string id, long ifRev, CancellationToken cancellationToken = default) =>
            CommandAsync(Verb.SendNow, "sendNow", null, Unknown, _ =>
            {
                if (!rows.TryGetValue(id, out var row) || row.Rev != ifRev) return Answered(new(ScheduledCommandStatus.Conflict));
                if (row.Item.State == ScheduledSendState.Sending) return Answered(new(ScheduledCommandStatus.AlreadySending));
                if (FiresOnSendNow) FireLocked(id);
                else rows[id] = row with { Item = row.Item with { State = ScheduledSendState.Waiting, Reason = ScheduledSendReason.None, Due = clock.GetUtcNow() }, Rev = ++rev };
                return Answered(new(ScheduledCommandStatus.Done));
            });

        public Task<ScheduledCommandResult> DiscardUnseenAsync(string id, bool edit, string operationId, CancellationToken cancellationToken = default) =>
            CommandAsync(Verb.Discard, edit ? "discard-edit" : "discard-cancel", operationId, Unknown, _ => DiscardLocked(id, edit));

        private Journaled TakeLocked(string id, long ifRev, bool edit)
        {
            if (!rows.TryGetValue(id, out var row) || row.Rev != ifRev) return Answered(new(ScheduledCommandStatus.Conflict));
            if (row.Item.State == ScheduledSendState.Sending) return Answered(new(ScheduledCommandStatus.AlreadySending));
            rows.Remove(id);
            retired.Add(id);
            return Answered(new(ScheduledCommandStatus.Done, edit ? new HostedScheduledRow(row.Item, 0) : null));
        }

        // As the server answers a command that names no rev (ServerScheduledSends.DiscardAsync): a server id only; a
        // message already sending is left as it is; one there is taken away; an id never made is closed; one already
        // gone is answered retired.
        private Journaled DiscardLocked(string id, bool edit)
        {
            if (!id.StartsWith(ScheduledIds.Prefix, StringComparison.Ordinal)) return Answered(new(ScheduledCommandStatus.Conflict));
            if (rows.TryGetValue(id, out var found))
            {
                if (found.Item.State == ScheduledSendState.Sending) return Answered(new(ScheduledCommandStatus.AlreadySending));
                rows.Remove(id);
                retired.Add(id);
                return Answered(new(ScheduledCommandStatus.Done, edit ? new HostedScheduledRow(found.Item, 0) : null));
            }
            if (retired.Contains(id)) return Answered(new(ScheduledCommandStatus.Retired));
            retired.Add(id);
            return Answered(new(ScheduledCommandStatus.Done));
        }

        // The server's own answer to an operation, as its journal keeps it: a result, or a refusal in words. A failure
        // of the connection is not the server's and is never journaled.
        private sealed record Journaled(ScheduledCommandResult? Result, string? Refusal);
        private static Journaled Answered(ScheduledCommandResult result) => new(result, null);

        private static Exception Unknown() => new ScheduledAnswerLostException(ScheduledServerLink.UnknownSentence);

        // A command as the server and the link carry it out. Its planned answer and the profile it is made under are
        // taken as it is asked, before any hold: a second call cannot take the answer planned for a held first one, and
        // a credential changed while one is held does not change what it was asked under. An operation id the journal
        // has answered is answered the same again, a refusal included.
        private async Task<ScheduledCommandResult> CommandAsync(Verb verb, string name, string? operationId, Func<Exception> unknown, Func<string, Journaled> carryOut)
        {
            Interlocked.Increment(ref activity);
            try
            {
                var answer = Next(verb);
                var filing = profile() ?? "";
                lock (calls) calls.Add(name);
                await DoorAsync(verb);
                if (Offline || answer == Answer.Offline) throw new ScheduledOfflineException(ScheduledServerLink.OfflineSentence);
                if (answer == Answer.Unsupported)
                    throw new InvalidOperationException(verb == Verb.Discard ? ScheduledServerLink.DiscardUnsupportedSentence : ScheduledServerLink.UnsupportedSentence);
                if (answer == Answer.LostUnreached) throw unknown();
                Journaled outcome;
                lock (gate)
                {
                    if (operationId is not null && journal.TryGetValue(operationId, out var first)) outcome = first;
                    else
                    {
                        outcome = answer switch
                        {
                            Answer.Refused => new(null, RefusedSentence),
                            Answer.Conflict => Answered(new(ScheduledCommandStatus.Conflict)),
                            Answer.AlreadySending => Answered(new(ScheduledCommandStatus.AlreadySending)),
                            _ => carryOut(filing),
                        };
                        if (operationId is not null) journal[operationId] = outcome;
                    }
                }
                MarkBehind();
                if (PublishesBeforeAnswering) Deliver();
                if (answer == Answer.Lost) throw unknown();
                if (outcome.Refusal is { } words) throw new InvalidOperationException(words);
                return outcome.Result!;
            }
            finally { Interlocked.Increment(ref activity); }
        }

        private async Task DoorAsync(Verb verb)
        {
            Hold? hold;
            lock (gate) holds.Remove(verb, out hold);
            if (hold is not null) await hold.PassAsync();
        }

        private Answer Next(Verb verb)
        {
            lock (gate) return planned.TryGetValue(verb, out var queue) && queue.TryDequeue(out var answer) ? answer : Answer.Normal;
        }

        private void Raise(EventHandler? handler)
        {
            Interlocked.Increment(ref activity);
            try { handler?.Invoke(this, EventArgs.Empty); }
            finally { Interlocked.Increment(ref activity); }
        }
    }

    // ---- The PC ----

    /// <summary>The device's credential to its server, whose hash is the profile; set it to switch profile (a join
    /// again), null for none.</summary>
    public sealed class Credential : IAccessTokenStore
    {
        public volatile string? Key = "synthetic-scheduled-token";
        // Called as each read has taken the key, before it is answered: a check can change the credential right after
        // one read, before the next.
        public Action? Taken { get; set; }
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default)
        {
            var key = Key;
            Taken?.Invoke();
            return ValueTask.FromResult(key);
        }
    }

    public sealed class MemoryStore : IPrivateStateStore
    {
        private readonly Dictionary<string, byte[]> values = new(StringComparer.Ordinal);
        public volatile bool FailWrites, FailDeletes;
        // The next write to get past the gate fails, once.
        public volatile bool FailOnce;
        // A write or delete that waits here first, as a slow disk does; the check then lets it fail or finish.
        public volatile Task? Gate;
        // Completed when a write reaches the gate, so a check knows it is held there.
        public volatile TaskCompletionSource? GateReached;
        // When set, only writes to keys with this start wait at the gate.
        public volatile string? GateOnly;
        // When set, FailWrites, FailDeletes and FailOnce fail only keys with this start ("scheduled:" the PC's list,
        // "refused:" the interrupted-send record).
        public string? FailOnly { get; set; }
        // Called as each write or delete begins, with its key, before the gate: a check can act at the moment a save
        // starts.
        public Action<string>? Writing { get; set; }
        private bool Fails(string key) => FailOnly is not { } only || key.StartsWith(only, StringComparison.Ordinal);
        // Asked as each write or delete gets past the gate, with its key: true fails it. A check can fail the nth save
        // of one kind this way.
        public Func<string, bool>? FailWhen { get; set; }
        // A read that waits here first, as a slow disk does, for keys with GateOnly's start when it is set.
        public volatile Task? ReadGate;
        public async Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default)
        {
            if (ReadGate is { } gate && (GateOnly is not { } only || key.StartsWith(only, StringComparison.Ordinal))) await gate;
            lock (values) return values.TryGetValue(key, out var value) ? value.ToArray() : null;
        }
        public async Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default)
        {
            Writing?.Invoke(key);
            if (Gate is { } gate && (GateOnly is not { } only || key.StartsWith(only, StringComparison.Ordinal))) { GateReached?.TrySetResult(); await gate; }
            if (FailOnce && Fails(key)) { FailOnce = false; throw new IOException("synthetic write failure"); }
            if (FailWrites && Fails(key)) throw new IOException("synthetic write failure");
            if (FailWhen?.Invoke(key) == true) throw new IOException("synthetic write failure");
            lock (values) values[key] = value.ToArray();
        }
        public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            Writing?.Invoke(key);
            if (Gate is { } gate && (GateOnly is not { } only || key.StartsWith(only, StringComparison.Ordinal))) await gate;
            if (FailDeletes && Fails(key)) throw new IOException("synthetic delete failure");
            if (FailWhen?.Invoke(key) == true) throw new IOException("synthetic delete failure");
            lock (values) values.Remove(key);
        }
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default)
        { lock (values) return Task.FromResult<IReadOnlyList<string>>([.. values.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))]); }
    }

    // Counts every submission; a blocked one never returns, as a send still out when a run ends. Connection and
    // permission are set by each check. Also the conversation reader for the rendering check and the held notices.
    public sealed class FakeSender : IMessageSender, IMessageActions, IProviderConnectionState, IChatReader
    {
        public int Sends, Replies;
        public string? LastReplyTo;
        public readonly List<string> Texts = [];
        public volatile bool Connected = true;
        public SendPermission Permission = new(true, "");
        public TaskCompletionSource<SendReceipt>? Block;
        public ChatSummary Summary = null!;
        public ChatMessage[] Page = [];
        // Runs inside the permission check, as a slow service would take its time there.
        public Action? DuringPermission;
        // When set, a send check waits here (completing PermissionReached), as a slow one does.
        public volatile Task? PermissionGate;
        public TaskCompletionSource PermissionReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default)
        {
            DuringPermission?.Invoke();
            if (PermissionGate is { } gate) { PermissionReached.TrySetResult(); await gate; }
            return Permission;
        }
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        {
            var count = Interlocked.Increment(ref Sends);
            lock (Texts) Texts.Add(text);
            return Block?.Task ?? Task.FromResult(new SendReceipt(chatId, "pending-" + count));
        }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            throw new BackendException(BackendFailure.NotReady, "Synthetic send is not known yet.");
        public Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MessageActionOptions(true, [], []));
        public Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default)
        {
            var count = Interlocked.Increment(ref Replies);
            LastReplyTo = messageId;
            return Task.FromResult(new SendReceipt(chatId, "reply-" + count));
        }
        public Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public bool AnyConnected => Connected;
        public bool IsConnected(string chatId) => Connected;
        public bool IsScopeConnected(string scope) => Connected;
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([Summary], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Summary);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(Page, false, null, null));
    }

    // Time moves only when a check advances it; a timer fires when its moment is passed.
    public sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private readonly object gate = new();
        private DateTimeOffset now = start;
        private readonly List<Timer> timers = [];
        public override DateTimeOffset GetUtcNow() { lock (gate) return now; }
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public void Advance(TimeSpan by)
        {
            Timer[] due;
            lock (gate)
            {
                now += by;
                due = [.. timers.Where(t => t.Due <= now)];
                foreach (var timer in due) timers.Remove(timer);
            }
            foreach (var timer in due) timer.Fire();
        }
        // Time passing inside a step (a slow check), with no timer firing until the next Advance.
        public void Skip(TimeSpan by) { lock (gate) now += by; }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }
        private sealed class Timer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset Due { get; private set; }
            public void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock.gate)
                {
                    clock.timers.Remove(this);
                    if (dueTime == Timeout.InfiniteTimeSpan) return true;
                    Due = clock.now + dueTime;
                    clock.timers.Add(this);
                }
                return true;
            }
            public void Dispose() { lock (clock.gate) clock.timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    // ---- Notifications (held notices and reminders) ----

    public sealed class NotificationFixture
    {
        public readonly NotificationPreferences Preferences = new() { RequireUnreadSnapshot = false };
        public readonly Presenter Presenter = new();
        public readonly NotificationObserver Observer;
        // The conversation reader, sender and read writer are left out on purpose: a reminder is built from the saved
        // copy, and using any of them here would fail the check.
        public NotificationFixture() => Observer = new NotificationObserver(null!, null!, null!, new Credential(), new Records(), Presenter, Preferences);
    }

    public sealed class Presenter : INotificationPresenter
    {
        public readonly List<NotificationContent> Shown = [];
        public Task ShowMessageAsync(NotificationContent content) { lock (Shown) Shown.Add(content); return Task.CompletedTask; }
        public Task ShowResultAsync(NotificationRecord record, string status) => Task.CompletedTask;
        public Task RemoveAsync(string id) => Task.CompletedTask;
    }

    private sealed class Records : INotificationStore
    {
        private readonly Dictionary<string, NotificationRecord> records = [];
        public Task<T> UpdateAsync<T>(string id, Func<NotificationRecord?, (NotificationRecord? Record, T Result)> mutation, CancellationToken cancellationToken = default)
        {
            lock (records)
            {
                records.TryGetValue(id, out var prior);
                var (next, result) = mutation(prior);
                if (next is not null) records[id] = next;
                return Task.FromResult(result);
            }
        }
    }
}
