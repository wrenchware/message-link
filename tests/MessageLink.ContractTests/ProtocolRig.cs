using MessageLink.Protocol;

// The connection the protocol suites run over: in this process, or a real one when the catalogue runs a suite over a
// pipe or TCP+TLS (ProtocolPipeChecks.OverPipeAsync, ProtocolNetworkChecks.OverNetworkAsync). Every client and
// dispatcher the suites make comes through here, so one suite is held to the same conformance over each transport.
//
// The wire is the process's while one catalogue entry runs. That holds because a process runs one entry at a time
// (SuiteCatalogue), and it keeps the product free of any test hook.
internal static class ProtocolRig
{
    private static Func<(IFrameChannel Client, IFrameChannel Server)>? wire;

    /// <summary>Two connected ends over the current wire.</summary>
    public static (IFrameChannel Client, IFrameChannel Server) CreatePair() => wire is { } real ? real() : LoopbackChannel.CreatePair();

    /// <summary>A client and a dispatcher joined over the current wire.</summary>
    public static LoopbackProtocol Start(ProtocolServices services, string appVersion, Action<string>? log = null, OperationJournal? journal = null,
        ServerStateCache? state = null) => LoopbackProtocol.Start(services, appVersion, log, journal, state, CreatePair());

    /// <summary>Runs <paramref name="suite"/> with every connection it makes from <paramref name="pairs"/>, its PASS
    /// lines marked with <paramref name="tag"/>. <paramref name="throughSeams"/> builds every fixture through the
    /// window's client half (<see cref="ProtocolTransportChecks.Wired"/>).</summary>
    public static async Task OverAsync(Func<(IFrameChannel Client, IFrameChannel Server)> pairs, string tag, Func<Task> suite, bool throughSeams = false)
    {
        if (wire is not null) throw new InvalidOperationException("A suite is already running over a real wire in this process.");
        wire = pairs;
        HarnessIsolation.Passes.Tag = tag;
        ProtocolTransportChecks.Wired.ThroughSeamsByDefault = throughSeams;
        try { await suite(); }
        finally
        {
            wire = null;
            HarnessIsolation.Passes.Tag = null;
            ProtocolTransportChecks.Wired.ThroughSeamsByDefault = false;
        }
    }
}
