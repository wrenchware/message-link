using System.Text.Json.Serialization;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

// Waiting: its time has not come. Sending: handed to the outbox; if Message Link ends now it is an interrupted send, never
// sent again. NotSent: its time came and it was not sent, for Reason; it waits for Send now, Edit or Cancel.
public enum ScheduledSendState { Waiting, Sending, NotSent }
// Reasons are only ever added at the end.
// Account: it was scheduled while a different account of its service was signed in.
// Scheduling: a client's own, never stored or sent to a server: a message drawn as waiting while the server that keeps the schedule has not answered yet.
// Moved: once a PC row kept for a server older than protocol 9. Nothing makes one now; kept so the reasons after it keep their numbers in rows saved before protocol 38.
// Unconfirmed: a client asked its server to keep it and never learned whether it did; Send now asks again under the same operation id, so the server makes it once.
public enum ScheduledSendReason { None, Closed, Offline, Refused, Late, Account, Scheduling, Moved, Unconfirmed }

/// <summary>Where a scheduled message is, as its row is drawn (ScheduledSendRows.StatusOf) and worded (ScheduledSendRows.Describe).</summary>
public readonly record struct ScheduledStatus(ScheduledSendState State, ScheduledSendReason Reason);

// One message the user asked Message Link to send later: the words, the conversation and the message it replies to. Kept in
// the protected local store (PrivateState), as drafts are; never written to a log.
public sealed record ScheduledSend(string Id, string ChatId, string Text, DateTimeOffset Due, DateTimeOffset CreatedAt,
    string? ReplyToId = null, string? ReplyPreview = null, ScheduledSendState State = ScheduledSendState.Waiting,
    ScheduledSendReason Reason = ScheduledSendReason.None, DateTimeOffset? SendingAt = null,
    // Which signed-in account it was scheduled from (App.SavedMessageScopeAsync), so it never goes from another one: a
    // Messenger conversation id names no account, and a one-to-one thread with the same person has the same id under
    // each. Null when that could not be told. Kept after the older fields, since rows are built positionally.
    string? Scope = null,
    // Which hand-over this is: a server that fires for its clients writes n here, in the same save that marks the row Sending, and
    // sends under the fixed id sched:<id>:<n>; a Send now of a not-sent row is attempt n + 1, a different id. 0 where nothing counts (a PC without a server), and
    // then not written at all, so a row there carries no such field.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Attempt = 0,
    // The photos and files it carries (protocol 37), kept sealed on the server that keeps the schedule (ScheduledFileStore), read by ScheduledFiles.IdOf. Only a server's
    // schedule carries any; a row without carries no such field, nor the two below while nothing has gone.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ScheduledFile>? Files = null,
    // How far a message with files has gone (Send now sends only what did not go): the first SentFiles of Files, in order, and whether the words went.
    // Written in the save that holds a partly sent message as not sent; a file whose send's outcome is unknown counts as gone, since it is never sent again.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int SentFiles = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool TextSent = false,
    // The piece of a message with files being asked of its service now: already counted in SentFiles and TextSent, saved with them before it is asked, so a server
    // that stops finds it never sent again; and named here, so that one which never reached the service (its journal says so) is taken back as still to go. Only while
    // the message is sending.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ScheduledPieceAsked? Asking = null)
{
    /// <summary>The files still to go, each with its place in <see cref="Files"/> (which names it to the server).</summary>
    [JsonIgnore] public IEnumerable<(int Place, ScheduledFile File)> FilesLeft =>
        (Files ?? []).Select((file, place) => (place, file)).Skip(SentFiles);

    /// <summary>The words still to go: none once they went, or when there were none.</summary>
    [JsonIgnore] public string TextLeft => TextSent ? "" : Text;

    /// <summary>The files left, as a conversation draws them (read from the server by id).</summary>
    [JsonIgnore] public IReadOnlyList<MessageAttachment> Attachments => [.. FilesLeft.Select(left => ScheduledFiles.Attachment(Id, left.Place, left.File))];
}

/// <summary>
/// One piece of a message with files, as its row names it while it is asked (<see cref="ScheduledSend.Asking"/>): its number in the send (its operation id), the files
/// and whether the words go with it, and when its progress was saved, after which its service can have been asked.
/// </summary>
public sealed record ScheduledPieceAsked(int Number, int Files, bool Words, DateTimeOffset At);

/// <summary>What a scheduled row offers: Send now, Edit and Cancel.</summary>
public enum ScheduledRowAction { SendNow, Edit, Cancel }

/// <summary>
/// What a row's command asks of the schedule whose row it is, the PC's or the server's (<see cref="ScheduledSends"/>' Owner), under the profile epoch the command
/// started under. No caller sees either.
/// </summary>
internal interface IScheduledSchedule
{
    Task<bool> CancelAsync(ProfileEpoch at, string id);
    Task<ScheduledSend?> TakeForEditAsync(ProfileEpoch at, string id);
    Task<bool> SendNowAsync(ProfileEpoch at, string id);
}

/// <summary>
/// Send later, as the window and the held notices use it. A client of a server schedules through the server's schedule (drawn from the replica, every change a
/// command), which keeps and fires every message. With no server (the welcome's samples, the layout probe) this PC's own engine (<see cref="ScheduledSendEngine"/>, over
/// the one <see cref="Outbox"/>, the interrupted-send record and the backends' send check) keeps and fires them for the run.
/// </summary>
/// <remarks>
/// <para><b>One profile at a time</b> (the hash of this device's credential to its server, which changes when it joins again), held by one <see cref="ProfileEpochs"/> of its own:
/// read at start, at each refresh and command. Each operation runs under the epoch it read and asks it whether it is still current. When it changed, nothing of the
/// earlier one is drawn or commanded: the server's schedule draws the new profile's rows and stand-ins. With none, nothing is drawn and nothing can be scheduled.</para>
/// <para><b>The PC's own list</b>, which a client kept for a server older than protocol 9, is never read for sending: every server it can reach fires its own schedule, so
/// what is left of that list under a profile is dropped as the profile is first read, and counted in the log.</para>
/// <para><b><see cref="Idle"/></b> completes when nothing this module started is running or queued: no read of the replica or its stand-ins and no engine pass. A future timer
/// is not running work; a check moves the clock and then awaits it.</para>
/// </remarks>
public sealed class ScheduledSends : IDisposable
{
    internal const string NotConnectedSentence = "Message Link isn't connected to its server yet. Try again in a moment.";
    // The words ScheduledProxy answers for a server below protocol 37, which this library cannot name.
    public const string FilesNeedServerSentence = "Update the server to schedule photos and files.";
    // This PC's own schedule without a server: the whole-list row the catalogue leaves out of the shared category (SharedCategory.LegacyRow).
    private static readonly string Category = MessageLink.Protocol.SharedCategories.Scheduled.Category, Key = MessageLink.Protocol.SharedCategories.Scheduled.LegacyRow!;
    // Without a server: this PC's schedule. Null for a client of a server.
    private readonly ScheduledSendEngine? engine;
    private readonly PcSchedule? pc;
    // A client of a server: the server's schedule. Null in the sample and the layout probe.
    private readonly HostedScheduledSends? server;
    private readonly PrivateState? state;
    private readonly Action<string>? log;
    // Where the engine runs and the window draws; null in checks with no interface thread.
    private readonly IUiDispatcher? dispatcher;
    // Edits under way, by id: one per message at a time, whichever window asks. A conversation in a window of its own still shows its history in the main window, so
    // Edit can be pressed on one row in both; a stand-in's discard is one journaled operation, and an Edit asked while another waited got the same success and brought the
    // words and files back twice.
    private readonly HashSet<string> taking = new(StringComparer.Ordinal);

    private const string SignInSentence = "Sign in to a service before scheduling a message.";
    // The profile the server's schedule is drawn for: the store's (the hash of this device's credential to its server). Without a server there is one, always.
    private readonly ProfileEpochs profile;
    // The profiles whose old PC list has been looked at this run.
    private readonly HashSet<string> dropped = new(StringComparer.Ordinal);

    private readonly Lock workGate = new();
    private int working;
    private TaskCompletionSource quiet = Done();
    // Completed by Stop, so an Idle already awaited ends too.
    private readonly TaskCompletionSource stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool stopped;

    public event EventHandler<string>? Changed;

    /// <param name="hostLink">Given by a client of a server (<c>local</c> and <c>remote</c>): the server keeps and fires the schedule. Null otherwise: this PC's engine does,
    /// for the run.</param>
    public ScheduledSends(Outbox outbox, IMessageSender sender, IMessageActions? actions = null, PrivateState? state = null,
        InterruptedSends? interrupted = null, TimeProvider? clock = null, IUiDispatcher? dispatcher = null, Action<string>? log = null,
        Func<string, Task<string?>>? scopeOf = null, IScheduledSendServerLink? hostLink = null)
    {
        // A server's schedule is drawn for this device's profile, which only the protected store can say: never one with no profile to follow.
        if (hostLink is not null && state is null) throw new ArgumentNullException(nameof(state), "A client of a server keeps its schedule under its profile.");
        this.state = state;
        this.log = log;
        this.dispatcher = dispatcher;
        profile = new ProfileEpochs(hostLink is null ? _ => Task.FromResult<string?>("") : _ => state!.ProfileAsync(), Followed);
        if (hostLink is null)
        {
            engine = new ScheduledSendEngine(state is null ? null : new Store(state), new Outlet(outbox, sender, actions, interrupted), new Conditions(sender, scopeOf),
                clock, dispatcher, log);
            pc = new PcSchedule(engine);
            // Raised as this object, not as the engine.
            engine.Changed += (_, chatId) => Raise(chatId);
        }
        else
        {
            server = new HostedScheduledSends(hostLink, profile, work => Track(work), clock, log);
            server.Changed += (_, chatId) => RaiseFromServer(chatId);
        }
    }

    // ---- The profile ----

    /// <summary>Reads the profile and returns the epoch there is now: from a change on, the server's schedule draws the new profile's rows and stand-ins.</summary>
    private Task<ProfileEpoch> FollowAsync() => profile.FollowAsync();

    // Every read of the profile: the PC's old list under the profile there is now is dropped once; and a change is told, and the server's rows and this
    // device's stand-ins are read for the new profile (a rows event alone reads no stand-ins).
    private void Followed(ProfileEpoch at, bool changed)
    {
        if (server is null || stopped) return;
        _ = Track(() => DropPcListAsync(at));
        if (!changed) return;
        log?.Invoke("scheduled-send profile changed");
        _ = Track(server.LoadAsync);
        RaiseFromServer("");
    }

    // A client of a server kept its own list (scheduled:all) only for a server below protocol 9, which no build now reaches: whatever is left of it, moved sends no
    // one fires and sends an old run left sending, is removed and counted, never sent. Looked at once per profile per run; one that could not be removed is tried again
    // at the next start.
    private async Task DropPcListAsync(ProfileEpoch at)
    {
        if (at.Profile is not { Length: > 0 } key) return;
        lock (dropped) if (!dropped.Add(key)) return;
        try
        {
            if (await state!.ReadAsync<ScheduledSend[]>(key, Category, Key).ConfigureAwait(false) is not { } old) return;
            await state.RemoveAsync(key, Category, Key).ConfigureAwait(false);
            log?.Invoke($"scheduled moved dropped n={old.Length}");
        }
        catch (Exception failure) { log?.Invoke($"scheduled moved drop failed error={failure.GetType().Name}"); }
    }

    // ---- The settled signal ----

    // Counted before it starts, so an Idle awaited once the caller returns includes it. A failure is logged and still ends the work.
    private Task Track(Func<Task> work)
    {
        lock (workGate) { if (working++ == 0) quiet = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        return RunTrackedAsync(work);
    }

    private async Task RunTrackedAsync(Func<Task> work)
    {
        try { await work().ConfigureAwait(false); }
        catch (Exception failure) { log?.Invoke($"scheduled-send work failed error={failure.GetType().Name}"); }
        finally
        {
            TaskCompletionSource? ended = null;
            lock (workGate) { if (--working == 0) ended = quiet; }
            ended?.TrySetResult();
        }
    }

    /// <summary>
    /// Completes when no read of the replica or its stand-ins and no engine pass is running or queued. Commands are not part of it. <see cref="Stop"/> completes it.
    /// </summary>
    public Task Idle => IdleAsync();

    private async Task IdleAsync()
    {
        while (!stopped)
        {
            Task tracked;
            lock (workGate) tracked = quiet.Task;
            await Task.WhenAny(tracked, stopping.Task).ConfigureAwait(false);
            if (stopped) return;
            var pass = engine?.Idle ?? Task.CompletedTask;
            await Task.WhenAny(pass, stopping.Task).ConfigureAwait(false);
            // A pass that failed is over; the alarm tries again at its next wake.
            _ = pass.Exception;
            lock (workGate) if (working == 0 && (engine?.Idle.IsCompleted ?? true)) return;
        }
    }

    private static TaskCompletionSource Done() { var done = new TaskCompletionSource(); done.SetResult(); return done; }

    // ---- The rows ----

    public IReadOnlyList<ScheduledSend> ForChat(string chatId) => engine?.ForChat(chatId) ?? [.. server!.All.Where(item => item.ChatId == chatId)];
    public IReadOnlyList<ScheduledSend> All => engine?.All ?? server!.All;
    public ScheduledSend? Find(string id) => engine is not null ? engine.Find(id) : server!.Find(id);

    /// <summary>The photos and files a stand-in (a create whose outcome is unknown) was scheduled with, as this run staged them: its Edit brings them back from here, as a
    /// server that never made the message has none to read. Null for any other row.</summary>
    public IReadOnlyList<ScheduledAttachment>? HeldFilesOf(string id) => server?.HeldFiles(id);
    public bool IsSendingIn(Func<string, bool> chat) => engine?.IsSendingIn(chat) ?? server!.IsSendingIn(chat);

    private void Raise(string chatId)
    {
        try { Changed?.Invoke(this, chatId); }
        catch (Exception) { /* a listener that fails must not stop the schedule */ }
    }

    // The server's changes arrive on any thread (the replica's events, a deadline's timer, a command's continuation); the window draws on its own, so they are
    // raised there, and Idle waits for the delivery. The engine's are raised where it runs.
    private void RaiseFromServer(string chatId)
    {
        if (dispatcher is null) { Raise(chatId); return; }
        Track(() => dispatcher.InvokeAsync(() => { Raise(chatId); return Task.CompletedTask; }));
    }

    // ---- Start and stop ----

    /// <summary>Loads the schedule: this PC's engine's, or the server's rows and this device's stand-ins, and from then on follows the link.</summary>
    public Task StartAsync() => engine?.StartAsync() ?? StartWithServerAsync();

    private async Task StartWithServerAsync()
    {
        await FollowAsync();
        await Track(server!.LoadAsync).ConfigureAwait(false);
    }

    /// <summary>No scheduled message starts sending after this: quitting leaves waiting ones for the next run.</summary>
    public void Stop() { stopped = true; engine?.Stop(); stopping.TrySetResult(); }

    // ---- Commands ----

    /// <summary>
    /// Keeps this text for <paramref name="due"/>: in the server's schedule, or without a server in this PC's. Throws, with words safe to show, when it was not kept.
    /// </summary>
    public async Task<ScheduledSend> ScheduleAsync(string chatId, string text, DateTimeOffset due, string? replyToId = null, string? replyPreview = null,
        IReadOnlyList<ScheduledAttachment>? files = null)
    {
        // With no profile there is nowhere to keep it.
        var at = await FollowAsync();
        if (at.Profile is null) throw new InvalidOperationException(SignInSentence);
        if (server is not null) return await server.ScheduleAsync(at, chatId, text, due, replyToId, replyPreview, files);
        // Photos and files are kept only by a server (protocol 37): this PC's own schedule has nowhere to keep their bytes.
        if (files is { Count: > 0 }) throw new InvalidOperationException(FilesNeedServerSentence);
        return await engine!.ScheduleAsync(chatId, text, due, replyToId, replyPreview);
    }

    /// <summary>
    /// What a row says when its Send now, Cancel or Edit did nothing (false, or nothing taken back): the message is already sending, changed on another device
    /// meanwhile, or gone.
    /// </summary>
    public static string NotDoneSentence(ScheduledRowAction action) => action switch
    {
        ScheduledRowAction.SendNow => "Couldn't send the scheduled message now. It may already be sending, or it changed on another device.",
        ScheduledRowAction.Edit => "Couldn't edit the scheduled message. It may already be sending, or it changed on another device.",
        _ => "Couldn't cancel the scheduled message. It may already be sending, or it changed on another device.",
    };

    /// <summary>
    /// What a row says when its Send now, Cancel or Edit threw: the module's own sentence where the failure carries one (a refusal in words, an
    /// <see cref="InvalidOperationException"/> itself: not connected, refused; <see cref="ScheduledOfflineException"/>; a lost answer,
    /// <see cref="ScheduledAnswerLostException"/>; or the engine's own store failure, <see cref="ScheduledStoreException"/>), otherwise a fixed one, since
    /// anything else (a store's own exception, a disposed object) has words not written for a person.
    /// </summary>
    public static string FailedSentence(ScheduledRowAction action, Exception failure) =>
        (failure.GetType() == typeof(InvalidOperationException) || failure is ScheduledOfflineException or ScheduledAnswerLostException or ScheduledStoreException) &&
        failure.Message is { Length: > 0 } words ? words : action switch
    {
        ScheduledRowAction.SendNow => "Couldn't send the scheduled message now. Try again.",
        ScheduledRowAction.Edit => "Couldn't edit the scheduled message. Try again.",
        _ => "Couldn't cancel the scheduled message. Try again.",
    };

    /// <summary>Removes a message that has not started sending, in the schedule that holds it. False once it has, or when it is not here.</summary>
    public async Task<bool> CancelAsync(string id)
    {
        var at = await FollowAsync();
        return await (Owner(id)?.CancelAsync(at, id) ?? Task.FromResult(false));
    }

    /// <summary>
    /// Takes a message that has not started sending back for the composer, from the schedule that holds it. Null when it cannot be taken, or another Edit of it is under
    /// way. <paramref name="ready"/> runs first, inside this Edit (the window reads the row's files, which the server keeps nothing of once it is taken); false takes nothing.
    /// </summary>
    public async Task<ScheduledSend?> TakeForEditAsync(string id, Func<Task<bool>>? ready = null)
    {
        lock (taking) if (!taking.Add(id)) return null;
        try
        {
            if (ready is not null && !await ready()) return null;
            var at = await FollowAsync();
            return await (Owner(id)?.TakeForEditAsync(at, id) ?? Task.FromResult<ScheduledSend?>(null));
        }
        finally { lock (taking) taking.Remove(id); }
    }

    /// <summary>Sends a waiting or not-sent message now, through the schedule that holds it.</summary>
    public async Task<bool> SendNowAsync(string id)
    {
        var at = await FollowAsync();
        return await (Owner(id)?.SendNowAsync(at, id) ?? Task.FromResult(false));
    }

    /// <summary>Removes every scheduled message this predicate names that is not already sending (a Google reset).</summary>
    public async Task<int> ForgetAsync(Func<string, bool> chat)
    {
        if (engine is not null) return await engine.ForgetAsync(chat);
        // With no profile the server's schedule holds nothing of this device's.
        var at = await FollowAsync();
        return at.Profile is null ? 0 : await server!.ForgetAsync(at, chat);
    }

    // Whose row this is: the engine's without a server, otherwise the server's when it draws one. Null when none is drawn.
    private IScheduledSchedule? Owner(string id) => pc is not null ? pc : server!.Find(id) is not null ? server : null;

    // A one-way tag of the message and of its conversation, so a live run can be followed without naming anything.
    public static string Tag(string value) => ScheduledSendEngine.Tag(value);

    public void Dispose()
    {
        stopped = true;
        stopping.TrySetResult();
        server?.Dispose();
        engine?.Dispose();
    }

    // The PC's schedule's row commands, without a server: the engine's. There is one profile, so the epoch has nothing to say here.
    private sealed class PcSchedule(ScheduledSendEngine engine) : IScheduledSchedule
    {
        public Task<bool> CancelAsync(ProfileEpoch at, string id) => engine.CancelAsync(id);
        public Task<ScheduledSend?> TakeForEditAsync(ProfileEpoch at, string id) => engine.TakeForEditAsync(id);
        public Task<bool> SendNowAsync(ProfileEpoch at, string id) => engine.SendNowAsync(id);
    }

    // This PC's protected store: one list per profile under scheduled:all, removed when empty. A change is laid over the list as this store last read or wrote it
    // (the engine reads before it changes anything, and is its only writer), and the whole list is written.
    private sealed class Store(PrivateState state) : IScheduledSendStore
    {
        private (string Profile, ScheduledSend[] Items)? kept;
        public Task<string?> ProfileAsync() => state.ProfileAsync();
        public async Task<ScheduledSend[]?> ReadAsync(string profile)
        {
            var items = await state.ReadAsync<ScheduledSend[]>(profile, Category, Key);
            kept = (profile, items ?? []);
            return items;
        }
        public async Task ApplyAsync(string profile, IReadOnlyList<ScheduledRowChange> changes)
        {
            var was = kept is { } copy && copy.Profile == profile ? copy.Items : await state.ReadAsync<ScheduledSend[]>(profile, Category, Key) ?? [];
            ScheduledSend[] items = [.. ScheduledRowChange.Apply(was, changes)];
            await (items.Length == 0 ? state.RemoveAsync(profile, Category, Key) : state.WriteAsync(profile, Category, Key, items));
            kept = (profile, items);
        }
    }

    // The outbox every composer uses, under the scheduled message's own id, so its row stays the same row as it starts
    // sending and a send begun before a crash is known by that id.
    private sealed class Outlet(Outbox outbox, IMessageSender sender, IMessageActions? actions, InterruptedSends? interrupted) : IScheduledSendOutlet
    {
        public Task SendAsync(ScheduledSend item)
        {
            var chatId = item.ChatId; var text = item.Text;
            // No Undo send wait: the time was chosen, and the message has waited already.
            return item.ReplyToId is { } replyTo && actions is not null
                ? outbox.SendOperationAsync(chatId, text, ct => actions.ReplyAsync(chatId, replyTo, text, ct), true, replyTo, localId: item.Id, retryable: false)
                : outbox.SendOperationAsync(chatId, text, ct => sender.SendTextAsync(chatId, text, ct), true, localId: item.Id, retryable: false);
        }
        public OutgoingState? StateOf(string id) => outbox.Find(id)?.State;
        // Added and removed on the outbox itself, so the engine is called in the order it subscribed.
        public event EventHandler<string>? Changed { add => outbox.ItemChanged += value; remove => outbox.ItemChanged -= value; }
        public Task CarryInterruptedAsync(InterruptedSend send) => interrupted is null ? Task.CompletedTask : interrupted.CarryAsync(send);
    }

    // What the composer asks before sending. scopeOf is null where no conversation needs its account checked.
    private sealed class Conditions(IMessageSender sender, Func<string, Task<string?>>? scopeOf) : IScheduledSendConditions
    {
        public bool TracksAccounts => scopeOf is not null;
        public Task<string?> AccountOfAsync(string chatId) => scopeOf!(chatId);
        public bool IsConnected(string chatId) => sender is not IProviderConnectionState connections || connections.IsConnected(chatId);
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken) =>
            sender.GetSendPermissionAsync(chatId, cancellationToken);
    }
}
