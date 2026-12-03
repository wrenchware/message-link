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
/// mid-sentence still says the typing stopped. A new helper, or none, takes both with it: nobody is typing on a
/// connection that has gone, and a stop the last helper owed cannot be sent on another.
/// </summary>
/// <remarks>
/// The backend supplies what only it knows: reading its helper's reports, whether it hears typing now, the names its
/// list gives the people typing, and its ui.typing call. Starts are spaced where the keys are pressed
/// (OutgoingTypingThrottle in the window, its twin on Android), not here: the server hears a client's edits a round trip
/// late, and spacing them again here would move when a start goes out.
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
    private readonly Outgoing? outgoing;

    /// <param name="hearing">Whether others' typing shows now: nobody is typing on a connection that is down.</param>
    /// <param name="name">The name the backend's list gives a person in a conversation, or null when it has none.</param>
    /// <param name="self">This account itself, which some services report typing for and nobody is shown.</param>
    /// <param name="sends">How this account's typing goes out, with a stop after a pause; none when the service's own
    /// typing has no stop to time.</param>
    public TypingChannel(Func<bool> hearing, Func<string, string, string?> name, Func<string, string, bool>? self = null, TypingSends? sends = null)
    {
        this.hearing = hearing;
        nameOf = name;
        this.self = self ?? ((_, _) => false);
        if (sends is null) return;
        outgoing = new(sends, new(sends.Idle));
        sends.Slot.Changed += Forget;
    }

    /// <summary>The checks' clock; the system's otherwise.</summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    // ---- Others' typing ----

    /// <summary>The helper said a person started or stopped typing; a start lasts <paramref name="lasts"/> unless said
    /// again.</summary>
    public void Heard(string chatId, string personId, bool typing, TimeSpan lasts)
    {
        var now = Clock.GetUtcNow();
        lock (sync) Apply(chatId, personId, typing, now + lasts, now);
    }

    /// <summary>The helper said a person started or stopped typing, with when the start runs out.</summary>
    public void Heard(string chatId, string personId, bool typing, DateTimeOffset until)
    {
        var now = Clock.GetUtcNow();
        lock (sync) Apply(chatId, personId, typing, until, now);
    }

    private void Apply(string chatId, string personId, bool typing, DateTimeOffset until, DateTimeOffset now)
    {
        chats.Add(chatId);
        heard.Apply(chatId, personId, typing, until, now);
    }

    /// <summary>Their message arrived: whatever they were typing has gone. Nobody named ends everyone there.</summary>
    public void Ended(string chatId, string? personId)
    {
        lock (sync) heard.Ended(chatId, personId);
    }

    /// <summary>The connection went: nobody is typing on it, and no stop is owed on it. The watchers then say so for
    /// every conversation that had somebody.</summary>
    public void Forget()
    {
        lock (sync)
        {
            heard.Clear();
            outgoing?.Stops.Clear();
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
                var now = Clock.GetUtcNow();
                var live = hearing();
                List<TypingUpdate> current = [];
                foreach (var chatId in chats.ToArray())
                {
                    var people = live ? heard.Active(chatId, now) : [];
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

    // How it goes out, and the stop pending in each conversation it went to.
    private sealed record Outgoing(TypingSends How, OutgoingTyping Stops);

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
internal sealed record TypingSends(HelperSlot Slot, TimeSpan Idle, Func<HelperConnection, string, bool, Task> Send);
