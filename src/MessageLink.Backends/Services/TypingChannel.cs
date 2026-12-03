using System.Runtime.CompilerServices;
using MessageLink.App.Services.Helpers;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services;

/// <summary>
/// One account's typing on one service. Others' typing: who is typing in which conversation as the helper reports it,
/// until each report runs out (<see cref="DirectTypingState"/>), told to every watching window over the one shared set
/// (<see cref="TypingWatch"/>). This account's typing: a start as the person types, and the stop once they have paused
/// (<see cref="OutgoingTyping"/>), on a timer the composer's edits put off and not tied to the window, so one closed
/// mid-sentence still says the typing stopped. A stop the last helper owed is never sent on another.
/// </summary>
/// <remarks>
/// The backend supplies what only it knows: reading its helper's reports, whether it hears typing now, the names its
/// list gives the people typing, its ui.typing call, and where the services kept to different rules before they shared
/// this (<see cref="TypingHeardEnds"/>, <see cref="TypingSends.NewHelperResets"/>, <c>clockPerConversation</c>). Starts
/// are spaced where the keys are pressed (OutgoingTypingThrottle in the window, its twin on Android), not here: the
/// server hears a client's edits a round trip late, and spacing them again here would move when a start goes out.
/// </remarks>
internal sealed class TypingChannel
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(300);
    private readonly object sync = new();
    private readonly DirectTypingState heard = new();
    // The conversations a watcher looks at: each one reported since the last tick that found nobody typing there.
    private readonly HashSet<string> chats = new(StringComparer.Ordinal);
    private readonly Func<bool> hearing;
    private readonly Func<string, string, string?> nameOf;
    private readonly Func<string, string, bool> self;
    private readonly TypingHeardEnds heardEnds;
    private readonly bool clockPerConversation;
    private readonly Outgoing? outgoing;
    // The helper current when others' typing was last reported: what a helper going takes with it.
    private HelperConnection? heardFrom;

    /// <param name="hearing">Whether others' typing shows now: nobody is typing on a connection that is down.</param>
    /// <param name="name">The name the backend's list gives a person in a conversation, or null when it has none.</param>
    /// <param name="self">This account itself, which some services report typing for and nobody is shown.</param>
    /// <param name="sends">How this account's typing goes out, with a stop after a pause; none when the service's own
    /// typing has no stop to time.</param>
    /// <param name="heardEnds">How others' typing ends when the helper that reported it goes.</param>
    /// <param name="clockPerConversation">A watcher's tick reads the time for each conversation it looks at, rather
    /// than once (Google Messages' rule).</param>
    public TypingChannel(Func<bool> hearing, Func<string, string, string?> name, Func<string, string, bool>? self = null, TypingSends? sends = null,
        TypingHeardEnds heardEnds = TypingHeardEnds.Kept, bool clockPerConversation = false)
    {
        this.hearing = hearing;
        nameOf = name;
        this.self = self ?? ((_, _) => false);
        this.heardEnds = heardEnds;
        this.clockPerConversation = clockPerConversation;
        if (sends is null) return;
        outgoing = new(sends, new(sends.Idle));
        sends.Slot.Changed += HelperWent;
    }

    /// <summary>The checks' clock; the system's otherwise.</summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    // ---- Others' typing ----

    /// <summary>The helper said a person started or stopped typing; a start lasts <paramref name="lasts"/> from when
    /// this takes the report in, unless said again.</summary>
    public void Heard(string chatId, string personId, bool typing, TimeSpan lasts)
    {
        lock (sync)
        {
            var now = Clock.GetUtcNow();
            Apply(chatId, personId, typing, now + lasts, now);
        }
    }

    /// <summary>The helper said a person started or stopped typing, with when the start runs out.</summary>
    public void Heard(string chatId, string personId, bool typing, DateTimeOffset until)
    {
        lock (sync) Apply(chatId, personId, typing, until, Clock.GetUtcNow());
    }

    /// <summary>As <see cref="Heard(string, string, bool, DateTimeOffset)"/>, with the time the backend read when the
    /// report came.</summary>
    public void Heard(string chatId, string personId, bool typing, DateTimeOffset until, DateTimeOffset now)
    {
        lock (sync) Apply(chatId, personId, typing, until, now);
    }

    private void Apply(string chatId, string personId, bool typing, DateTimeOffset until, DateTimeOffset now)
    {
        chats.Add(chatId);
        heard.Apply(chatId, personId, typing, until, now);
        if (heardEnds == TypingHeardEnds.WithItsHelper) heardFrom = outgoing!.How.Slot.Current;
    }

    /// <summary>Their message arrived: whatever they were typing has gone. Nobody named ends everyone there.</summary>
    public void Ended(string chatId, string? personId)
    {
        lock (sync) heard.Ended(chatId, personId);
    }

    /// <summary>The connection went: nobody is typing on it. The watchers then say so for every conversation that had
    /// somebody. For a service whose own typing has no stop to time; one that has forgets with its helper.</summary>
    public void Forget()
    {
        lock (sync) heard.Clear();
    }

    // The slot's news that a helper stopped being current. It can come after a later change (the slot raises it
    // outside its lock), so it clears only stops owed on a helper that is no longer current, or on none: a start the
    // new helper has already made keeps its stop. A stop owed on an earlier helper that went before this news (a start
    // that read the helper just before it went) goes with this one, as Instagram's reset on every release cleared it.
    private void HelperWent(HelperConnection? departed)
    {
        if (departed is null) return;
        lock (sync)
        {
            if (outgoing!.Owner is not { } owner || !outgoing.How.Slot.IsCurrent(owner))
            {
                outgoing.Stops.Clear();
                outgoing.Owner = null;
            }
            if (heardEnds == TypingHeardEnds.WithItsHelper && (heardFrom is null || ReferenceEquals(heardFrom, departed)))
            {
                heard.Clear();
                heardFrom = null;
            }
        }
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

    // How it goes out, the stop pending in each conversation it went to, and the helper those stops are owed on: the
    // one the latest start or stop went to, or none once that helper has gone.
    private sealed class Outgoing(TypingSends how, OutgoingTyping stops)
    {
        public TypingSends How { get; } = how;
        public OutgoingTyping Stops { get; } = stops;
        public HelperConnection? Owner { get; set; }
    }

    private Outgoing Out => outgoing ?? throw new InvalidOperationException("This service's typing has no stop to time.");

    /// <summary>
    /// A start or a stop on <paramref name="helper"/>, returning once it is sent. A start leaves a stop pending, or puts
    /// off the one already pending; a stop sent now is the pending one. The start returns as soon as it is sent: the
    /// window waits on it and drops every edit meanwhile, so waiting out the pause here too would make the stop go out
    /// five seconds into every burst however long it lasted.
    /// </summary>
    public async Task SetAsync(HelperConnection helper, string chatId, string native, bool typing)
    {
        var sending = Out;
        var timer = false;
        lock (sync)
        {
            if (!ReferenceEquals(sending.Owner, helper))
            {
                // Stops still pending for another helper cannot be sent; left in place they would keep this start from
                // getting a timer of its own.
                if (sending.How.NewHelperResets) sending.Stops.Clear();
                sending.Owner = helper;
            }
            if (typing) timer = sending.Stops.Started(chatId, Clock.GetUtcNow());
            else sending.Stops.Take(chatId);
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
        lock (sync) pending = sending.Stops.Take(chatId);
        if (pending) _ = sending.How.Send(helper, native, false);
    }

    private async Task StopWhenIdleAsync(Outgoing sending, HelperConnection helper, string chatId, string native)
    {
        while (true)
        {
            TimeSpan? wait;
            lock (sync)
            {
                // A stop pending now belongs to the helper in place, whose own start timed it; this one has nothing to
                // send, and taking it here would drop it.
                if (!sending.How.Slot.IsCurrent(helper)) return;
                var now = Clock.GetUtcNow();
                if (sending.Stops.TakeDue(chatId, now)) break;
                wait = sending.Stops.Remaining(chatId, now);
            }
            if (wait is not { } delay) return;
            await Task.Delay(delay, Clock);
        }
        await sending.How.Send(helper, native, false);
    }
}

/// <summary>
/// How a service's own typing goes out: its ui.typing call on the helper it names (best effort, never throwing), the
/// slot whose current helper it must still be, and the pause in editing after which the stop goes.
/// </summary>
/// <param name="NewHelperResets">A start or stop on another helper than the one the pending stops are owed on drops
/// them first, so the start gets a timer of its own (Messenger's rule). Without it a start made as the helper was
/// replaced can leave a stop pending that no timer sends, and the next start on the new helper arms none (Instagram,
/// as it always has).</param>
internal sealed record TypingSends(HelperSlot Slot, TimeSpan Idle, Func<HelperConnection, string, bool, Task> Send, bool NewHelperResets = false);

/// <summary>How others' typing ends when the helper that reported it goes.</summary>
internal enum TypingHeardEnds
{
    /// <summary>Kept until it runs out, hidden while the service hears nothing; the backend forgets it where it marks
    /// its connection down (Google Messages).</summary>
    Kept,
    /// <summary>Forgotten as the helper that reported it goes (Instagram).</summary>
    WithItsHelper,
    /// <summary>Dropped by the first watcher's tick that finds the service not hearing; a helper replaced between two
    /// ticks, or while nobody watched, leaves it to run out (Messenger).</summary>
    AtTickWithoutHelper,
}
