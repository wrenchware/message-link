using MessageLink.Server.Network;

namespace MessageLink.Server.Linux;

/// <summary>
/// The page's Tailscale switch, the same on every server (<see cref="TailnetBoard.Turn"/>): the choice kept first, so a
/// door that fails to start is still the person's choice at the next start, then the door started or stopped at once.
/// One change at a time. Each server supplies only how it starts its door and where it keeps the choice: the Windows
/// server in <c>Server\network.json</c>, the Linux server in its data folder (<see cref="TailnetChoice"/>). Lives
/// beside <see cref="TailnetDoor"/>, which both servers run.
/// </summary>
internal sealed class TailnetSwitch
{
    private readonly TailnetBoard board;
    private readonly Func<TailnetDoor?> start;
    private readonly Action<bool> keep;
    private readonly Action<string> log;
    private readonly object gate = new();
    private TailnetDoor? running;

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
            if (running is null) running = start();
            board.SetEnabled(running is not null);
        }
    }

    /// <summary>The page's switch. False when the choice could not be kept or the door could not start.</summary>
    public bool Turn(bool on)
    {
        TailnetDoor? stopping = null;
        lock (gate)
        {
            try { keep(on); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                log($"server tailnet turn failed type={failure.GetType().Name}");
                return false;
            }
            if (on && running is null)
            {
                running = start();
                if (running is null) { board.SetEnabled(false); return false; }
            }
            else if (!on && running is not null) (stopping, running) = (running, null);
            board.SetEnabled(on);
        }
        // Its node closed outside the lock, within the door's own bound.
        stopping?.StopAsync().GetAwaiter().GetResult();
        log($"server tailnet turned on={(on ? "yes" : "no")}");
        return true;
    }

    /// <summary>The server's stop: the door, if it runs, closes its node.</summary>
    public async Task StopAsync()
    {
        TailnetDoor? door;
        lock (gate) (door, running) = (running, null);
        if (door is not null) await door.StopAsync().ConfigureAwait(false);
    }
}
