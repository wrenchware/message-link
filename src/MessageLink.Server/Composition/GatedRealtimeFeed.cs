namespace MessageLink.Server;

/// <summary>
/// Holds a feed back until the server is allowed to connect. The event log runs its feed the moment a client
/// subscribes, and Google's feed connects the saved pairing by itself, so without <c>--restore</c> a client attached to
/// a server on a real data root would have started the very connection the flag keeps off. Opened by the restore, after
/// it has started the other providers.
/// <para>
/// Google's own feed, the only one that connects anything by being run, can be held by a gate of its own within this
/// one (<c>connecting</c>). A start whose restore is skipped or held then lets the others go
/// (<see cref="OpenPassive"/>): they only pass on what their accounts already do, so Hermes and an account a client
/// connects are heard meanwhile.
/// </para>
/// <para>
/// <c>runs</c>, when given, is asked once the gate opens whether the feed runs yet (Google's: only with a saved
/// pairing), and again until it does. Asked there rather than by the composite when it starts, which a passive opening
/// makes early: a composite started during a hold, before the pairing was there, would leave Google out for the whole
/// run.
/// </para>
/// <para>
/// Each account's feed is held by one of these gates beside the feed that owns it (<see cref="Holding"/>): every
/// Google Messages account's by Google's, every Messenger and Instagram account's by the providers' own.
/// </para>
/// </summary>
internal sealed class GatedRealtimeFeed : MessageLink.Core.Services.IRealtimeFeed
{
    // Null for a gate alone (Shut), which only lets go the feeds it is holding.
    private readonly MessageLink.Core.Services.IRealtimeFeed? inner;
    private readonly GatedRealtimeFeed? connecting;
    private readonly Func<bool>? runs;
    private readonly TaskCompletionSource open;

    public GatedRealtimeFeed(MessageLink.Core.Services.IRealtimeFeed inner, GatedRealtimeFeed? connecting = null, Func<bool>? runs = null)
        : this(inner, connecting, runs, new(TaskCreationOptions.RunContinuationsAsynchronously)) { }

    /// <summary>A gate with no feed of its own (Google's, which holds every Google Messages account's feed alike): run
    /// what it is <see cref="Holding"/>, never the gate itself.</summary>
    public static GatedRealtimeFeed Shut() => new(null, null, null, new(TaskCreationOptions.RunContinuationsAsynchronously));

    private GatedRealtimeFeed(MessageLink.Core.Services.IRealtimeFeed? inner, GatedRealtimeFeed? connecting, Func<bool>? runs, TaskCompletionSource open)
    {
        this.inner = inner;
        this.connecting = connecting;
        this.runs = runs;
        this.open = open;
    }

    /// <summary>How often a feed that does not run yet asks <c>runs</c> again. Set short by the checks.</summary>
    internal TimeSpan RunsRecheck { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary><paramref name="other"/> behind this same gate: let go when this one is, and then run once its own
    /// <paramref name="runs"/> says so.</summary>
    public GatedRealtimeFeed Holding(MessageLink.Core.Services.IRealtimeFeed other, Func<bool>? runs = null) => new(other, null, runs, open) { RunsRecheck = RunsRecheck };

    public void Open()
    {
        connecting?.Open();
        open.TrySetResult();
    }

    /// <summary>Lets every feed go but the one held within that connects by itself.</summary>
    public void OpenPassive() => open.TrySetResult();

    public async Task RunAsync(Func<MessageLink.Core.Services.RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
    {
        await open.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        // Not run yet: asked again until it does, without ending (an ended feed is said as a disconnect). Held until
        // the end instead, a first pairing made after the gate opened would be saved and never connected for the rest
        // of the run. The question is a file on disk or the restore's own state, so asking it again touches no service.
        while (runs is not null && !runs()) await Task.Delay(RunsRecheck, cancellationToken).ConfigureAwait(false);
        await (inner ?? throw new InvalidOperationException("A gate alone has no feed of its own.")).RunAsync(receive, cancellationToken).ConfigureAwait(false);
    }
}
