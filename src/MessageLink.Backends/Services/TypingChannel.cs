using System.Runtime.CompilerServices;
using MessageLink.App.Services.Helpers;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services;

/// <summary>
/// One account's typing on one service. Others' typing: who is typing in which conversation as the helper reports it,
/// until each report runs out (<see cref="DirectTypingState"/>), told to every watching window over the one shared set
/// (<see cref="TypingWatch"/>). This account's typing: a start as the person types, and the stop once they have paused
/// (<see cref="OutgoingTyping{TOwner}"/>), on a timer the composer's edits put off and not tied to the window, so one
/// closed mid-sentence still says the typing stopped. A stop belongs to the helper its start went to: it is never sent
/// on another, a start on another arms a stop of its own, and only the helper in place sends typing or is heard.
/// </summary>
/// <remarks>
/// The backend supplies what only it knows: reading its helper's reports, whether it hears typing now, the names its
/// list gives the people typing, its ui.typing call, and where the services kept to different rules before they shared
/// this (<see cref="TypingHeardEnds"/>, <c>clockPerConversation</c>). Starts are spaced where the keys are pressed
/// (OutgoingTypingThrottle in the window, its twin on Android), not here: the server hears a client's edits a round
/// trip late, and spacing them again here would move when a start goes out.
/// </remarks>
internal sealed class TypingChannel
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(300);
    private readonly object sync = new();
    private readonly DirectTypingState heard = new();
    // The conversations a watcher looks at: each one reported since the last tick that found nobody typing there.
    private readonly HashSet<string> chats = new(StringComparer.Ordinal);
    private readonly HelperSlot slot;
    private readonly Func<bool> hearing;
    private readonly Func<string, string, string?> nameOf;
    private readonly Func<string, string, bool> self;
    private readonly TypingHeardEnds heardEnds;
    private readonly bool clockPerConversation;
    private readonly Outgoing? outgoing;
    // The helper whose reports the shared set holds, where others' typing ends with its helper: what that helper going
    // takes with it. Every report in the set is this helper's (Apply).
    private HelperConnection? heardFrom;

    /// <param name="slot">The account's helper: where its typing is reported from and goes out on.</param>
    /// <param name="hearing">Whether others' typing shows now: nobody is typing on a connection that is down.</param>
    /// <param name="name">The name the backend's list gives a person in a conversation, or null when it has none.</param>
    /// <param name="heardEnds">How others' typing ends when the helper that reported it goes.</param>
    /// <param name="self">This account itself, which some services report typing for and nobody is shown.</param>
    /// <param name="sends">How this account's typing goes out, with a stop after a pause; none when the service's own
    /// typing has no stop to time.</param>
    /// <param name="clockPerConversation">A watcher's tick reads the time for each conversation it looks at, rather
    /// than once (Google Messages' rule).</param>
    public TypingChannel(HelperSlot slot, Func<bool> hearing, Func<string, string, string?> name, TypingHeardEnds heardEnds,
        Func<string, string, bool>? self = null, TypingSends? sends = null, bool clockPerConversation = false)
    {
        this.slot = slot;
        this.hearing = hearing;
        nameOf = name;
        this.self = self ?? ((_, _) => false);
        this.heardEnds = heardEnds;
        this.clockPerConversation = clockPerConversation;
        if (heardEnds == TypingHeardEnds.WithItsHelper) slot.Changed += HelperWent;
        if (sends is not null) outgoing = new(sends, new(sends.Idle));
    }

    /// <summary>The checks' clock; the system's otherwise.</summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    // ---- Others' typing ----

    /// <summary><paramref name="from"/> said a person started or stopped typing; a start lasts <paramref name="lasts"/>
    /// from when this takes the report in, unless said again.</summary>
    public void Heard(HelperConnection from, string chatId, string personId, bool typing, TimeSpan lasts)
    {
        lock (sync)
        {
            var now = Clock.GetUtcNow();
            Apply(from, chatId, personId, typing, now + lasts, now);
        }
    }

    /// <summary><paramref name="from"/> said a person started or stopped typing, with when the start runs
    /// out.</summary>
    public void Heard(HelperConnection from, string chatId, string personId, bool typing, DateTimeOffset until)
    {
        lock (sync) Apply(from, chatId, personId, typing, until, Clock.GetUtcNow());
    }

    /// <summary>As <see cref="Heard(HelperConnection, string, string, bool, DateTimeOffset)"/>, with the time the
    /// backend read when the report came.</summary>
    public void Heard(HelperConnection from, string chatId, string personId, bool typing, DateTimeOffset until, DateTimeOffset now)
    {
        lock (sync) Apply(from, chatId, personId, typing, until, now);
    }

    private void Apply(HelperConnection from, string chatId, string personId, bool typing, DateTimeOffset until, DateTimeOffset now)
    {
        // A report the helper made just before it was let go can reach here after the news of it, which forgot what
        // that helper had reported: only the helper in place is heard.
        if (!slot.IsCurrent(from)) return;
        if (heardEnds == TypingHeardEnds.WithItsHelper)
        {
            // The set holds one helper's reports. A report from another means that one is no longer current, though the
            // slot's news of it can still be on its way (a helper put in place over it is told of after), so what it
            // reported goes now rather than staying beside this one's.
            if (heardFrom is not null && !ReferenceEquals(heardFrom, from)) heard.Clear();
            heardFrom = from;
        }
        chats.Add(chatId);
        heard.Apply(chatId, personId, typing, until, now);
    }

    /// <summary>Their message arrived: whatever they were typing has gone. Nobody named ends everyone there.</summary>
    public void Ended(string chatId, string? personId)
    {
        lock (sync) heard.Ended(chatId, personId);
    }

    /// <summary>The account's connection went, whichever helper it was on: nobody is typing on it. The watchers then say
    /// so for every conversation that had somebody. For a service that keeps a stopped helper in place until a connect
    /// replaces it (Google Messages).</summary>
    public void Forget()
    {
        lock (sync) heard.Clear();
    }

    /// <summary>The connection <paramref name="went"/> served went: what it reported is forgotten. News of it can come
    /// after a later helper was put in place and reported (the slot raises a change outside its lock, and a backend can
    /// handle a failure late), by when that helper's report has already forgotten this one's, so typing reported on
    /// another helper is kept.</summary>
    public void Forget(HelperConnection went)
    {
        lock (sync)
        {
            if (heardFrom is not null && !ReferenceEquals(heardFrom, went)) return;
            heard.Clear();
            heardFrom = null;
        }
    }

    // The slot's news that a helper stopped being current.
    private void HelperWent(HelperConnection? departed)
    {
        if (departed is not null) Forget(departed);
    }

    /// <summary>One per open conversation window, all over the one shared set.</summary>
    public async IAsyncEnumerable<TypingUpdate> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var watch = new TypingWatch();
        using var timer = new PeriodicTimer(Tick, Clock);
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            List<TypingUpdate> updates;
            lock (sync)
            {
                var now = clockPerConversation ? default : Clock.GetUtcNow();
                List<TypingUpdate> current = [];
                foreach (var chatId in chats.ToArray())
                {
                    IReadOnlyList<string> people;
                    if (hearing()) people = heard.Active(chatId, clockPerConversation ? Clock.GetUtcNow() : now);
                    else
                    {
                        people = [];
                        if (heardEnds == TypingHeardEnds.AtTickWithoutHelper) heard.Ended(chatId, null);
                    }
                    current.Add(new(chatId, people.Where(person => !self(chatId, person))
                        .Select(person => new TypingParticipant(person, nameOf(chatId, person) ?? "Someone", heard.ExpiresAt(chatId, person))).ToArray()));
                    if (people.Count == 0) chats.Remove(chatId);
                }
                updates = watch.Next(current);
            }
            foreach (var update in updates) yield return update;
        }
    }

    // ---- This account's typing ----

    // How it goes out, and the stop pending in each conversation it went to, each owed on the helper its start went to.
    private sealed class Outgoing(TypingSends how, OutgoingTyping<HelperConnection> stops)
    {
        public TypingSends How { get; } = how;
        public OutgoingTyping<HelperConnection> Stops { get; } = stops;
    }

    private Outgoing Out => outgoing ?? throw new InvalidOperationException("This service's typing has no stop to time.");

    /// <summary>
    /// A start or a stop on <paramref name="helper"/>, returning once it is sent. A start leaves a stop pending, or puts
    /// off the one already pending; a stop sent now is the pending one. The start returns as soon as it is sent: the
    /// window waits on it and drops every edit meanwhile, so waiting out the pause here too would make the stop go out
    /// five seconds into every burst however long it lasted. A helper no longer in place sends nothing.
    /// </summary>
    public async Task SetAsync(HelperConnection helper, string chatId, string native, bool typing)
    {
        var sending = Out;
        var timer = false;
        lock (sync)
        {
            // A start reads the time before asking whether its helper is still in place, where it read it before that
            // question was asked, so the checks' clock reads come in the order they were recorded in; a helper the
            // checks replace inside that read ("replaced inside a start") is then seen as gone.
            var now = typing ? Clock.GetUtcNow() : default;
            if (!InPlace(sending, helper, chatId)) return;
            if (typing) timer = sending.Stops.Started(chatId, helper, now);
            else sending.Stops.Take(chatId, helper);
        }
        await sending.How.Send(helper, native, typing);
        if (timer) _ = StopWhenIdleAsync(sending, helper, chatId, native);
    }

    /// <summary>An edit in the composer, which puts off the stop for a conversation typing was sent to.</summary>
    public void Activity(string chatId)
    {
        var sending = Out;
        lock (sync) sending.Stops.Activity(chatId, Clock.GetUtcNow());
    }

    /// <summary>A message that went ends the typing that led to it, so the other person is not left watching dots
    /// under it.</summary>
    public void EndedBySend(HelperConnection helper, string chatId, string native)
    {
        var sending = Out;
        bool pending;
        lock (sync) pending = InPlace(sending, helper, chatId) && sending.Stops.Take(chatId, helper);
        if (pending) _ = sending.How.Send(helper, native, false);
    }

    // Only the helper in place sends typing. One that went (a request or a timer that read it before it went) takes the
    // stop it owes and sends nothing: it can neither put its stop in place of the one the helper in place owes, nor
    // write to a helper that is being closed.
    private bool InPlace(Outgoing sending, HelperConnection helper, string chatId)
    {
        if (slot.IsCurrent(helper)) return true;
        sending.Stops.Take(chatId, helper);
        return false;
    }

    // The timer of the stop owed on helper, which only ever sends or drops that one: a stop another helper's start put
    // in its place has that start's own timer.
    private async Task StopWhenIdleAsync(Outgoing sending, HelperConnection helper, string chatId, string native)
    {
        while (true)
        {
            TimeSpan? wait;
            lock (sync)
            {
                if (!InPlace(sending, helper, chatId)) return;
                var now = Clock.GetUtcNow();
                if (sending.Stops.TakeDue(chatId, helper, now)) break;
                wait = sending.Stops.Remaining(chatId, helper, now);
            }
            if (wait is not { } delay) return;
            await Task.Delay(delay, Clock);
        }
        await sending.How.Send(helper, native, false);
    }
}

/// <summary>
/// How a service's own typing goes out: its ui.typing call on the helper it names (best effort, never throwing), and the
/// pause in editing after which the stop goes.
/// </summary>
internal sealed record TypingSends(TimeSpan Idle, Func<HelperConnection, string, bool, Task> Send);

/// <summary>How others' typing ends when the helper that reported it goes.</summary>
internal enum TypingHeardEnds
{
    /// <summary>Forgotten as the helper that reported it goes (Instagram, Google Messages). Google Messages also forgets
    /// it where it marks its connection down, since a stopped helper of its stays in place until a connect replaces
    /// it.</summary>
    WithItsHelper,
    /// <summary>Dropped by the first watcher's tick that finds the service not hearing; a helper replaced between two
    /// ticks, or while nobody watched, leaves it to run out (Messenger).</summary>
    AtTickWithoutHelper,
}
