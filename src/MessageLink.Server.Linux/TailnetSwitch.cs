using MessageLink.Server.Network;

namespace MessageLink.Server.Linux;

/// <summary>
/// The page's Tailscale switch, the same on every server (<see cref="TailnetBoard.Turn"/>): the door started or stopped
/// at once and the choice kept for later starts, so what the page says and what the next start does agree. One change
/// at a time. Each server supplies only how it starts its door and where it keeps the choice: the Windows server in
/// <c>Server\network.json</c>, the Linux server in its data folder (<see cref="TailnetChoice"/>). Lives beside
/// <see cref="TailnetDoor"/>, which both servers run.
/// </summary>
internal sealed class TailnetSwitch
{
    private readonly TailnetBoard board;
    private readonly Func<TailnetDoor?> start;
    private readonly Action<bool> keep;
    private readonly Action<string> log;
    private readonly object gate = new();
    private TailnetDoor? running;
    // A door turned off closes its node after the page has answered: the page may have been reached through that very
    // door. The next start waits for it, so two doors never share the node's state.
    private Task closing = Task.CompletedTask;

    /// <param name="start">Starts this server's door; null when it can't (the door logs why).</param>
    /// <param name="keep">Keeps the choice for the next start; an <see cref="IOException"/> or
    /// <see cref="UnauthorizedAccessException"/> leaves everything as it was.</param>
    public TailnetSwitch(TailnetBoard board, Func<TailnetDoor?> start, Action<bool> keep, Action<string> log)
    {
        this.board = board; this.start = start; this.keep = keep; this.log = log;
        board.Turn = Turn;
    }

    /// <summary>The door as the server starts: on when the kept choice (or, before the page was used, the install's
    /// setting) says so. Nothing is kept, so the install's setting still counts until the page is used.</summary>
    public void Begin(bool on)
    {
        if (!on) { board.SetEnabled(false); return; }
        lock (gate)
        {
            running ??= start();
            board.SetEnabled(running is not null);
        }
    }

    /// <summary>The page's switch. False when nothing changed: the door could not start, or the choice could not be
    /// kept.</summary>
    public bool Turn(bool on)
    {
        lock (gate)
        {
            if (on && running is null)
            {
                closing.GetAwaiter().GetResult();
                if (start() is not { } door) return false;
                if (!Keep(on))
                {
                    door.StopAsync().GetAwaiter().GetResult();
                    return false;
                }
                running = door;
            }
            else
            {
                if (!Keep(on)) return false;
                if (!on && running is { } door)
                {
                    running = null;
                    closing = Task.Run(async () => { await Task.Yield(); await door.StopAsync().ConfigureAwait(false); });
                }
            }
            board.SetEnabled(on);
        }
        log($"server tailnet turned on={(on ? "yes" : "no")}");
        return true;
    }

    private bool Keep(bool on)
    {
        try { keep(on); return true; }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            log($"server tailnet turn failed type={failure.GetType().Name}");
            return false;
        }
    }

    /// <summary>The server's stop: the door, if it runs or is still closing, closes its node.</summary>
    public async Task StopAsync()
    {
        TailnetDoor? door;
        Task wait;
        lock (gate) { (door, running) = (running, null); wait = closing; }
        await wait.ConfigureAwait(false);
        if (door is not null) await door.StopAsync().ConfigureAwait(false);
    }
}
