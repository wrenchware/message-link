using MessageLink.Client;
using MessageLink.App.Services.Helpers;
using MessageLink.Server;
using MessageLink.Protocol;

namespace MessageLink.App.Services;

/// <summary>What this process talks to ("There is always a server").</summary>
internal enum HostingMode
{
    /// <summary>
    /// No server and no provider: invented conversations only. The welcome's sample conversations, the development previews and the native probes; nothing here
    /// can reach a service or start a helper.
    /// </summary>
    Sample,
    /// <summary>
    /// A client of a Message Link Server: this PC's own <c>MessageLinkServer.exe</c> (<see cref="ProtocolChoice.OwnServer"/>, started headless and outliving the window),
    /// the server on this PC for a developer's <c>local</c>, or with <see cref="ProtocolChoice.Remote"/> one on the network, which is never started from here.
    /// </summary>
    Local,
}

/// <summary>
/// What <see cref="ProtocolMode.Choose"/> decided. <paramref name="Lines"/> are log lines to write once the log can be: this is chosen in <c>Program.Main</c>,
/// before the user's diagnostics choice is read, and nothing may be recorded ahead of it. <paramref name="Remote"/>: the server is on the network.
/// <paramref name="OwnServer"/>: this root runs its own Message Link Server (<see cref="MoveMarker.RunsOwnServer"/>): the tray's Quit closes Message Link only, and its
/// "Stop Message Link Server" stops both. <paramref name="ClaimOwnServer"/>: a root with no record yet of which server it uses (a first launch), which
/// <see cref="ProtocolMode.Settle"/> marks as running its own before anything can start it.
/// </summary>
internal sealed record ProtocolChoice(HostingMode Mode, IReadOnlyList<string> Lines, bool Refused = false, bool Remote = false, bool RealData = false,
    string? Said = null, bool OwnServer = false, bool ClaimOwnServer = false)
{
    /// <summary>What <c>Program.Main</c> tells the user when the run is <see cref="Refused"/>: Settings cannot be reached, so it names the way out.</summary>
    public string RefusalText => Said ?? (RealData
        // Reached only by a copy started with the developer's protocol switch set: the person who set it is the one reading this.
        ? "Message Link can't use a Message Link Server this way with this data. Turn off the server setting, then open Message Link again."
        : "Message Link couldn't write to its data folder, so it won't open. Restart Windows, or check that the folder isn't read-only.");
}

/// <summary>
/// The hidden <c>MESSAGELINK_PROTOCOL</c> setting and the record of which server a data root uses (<see cref="MoveMarker"/>). Unset, a root runs its own
/// Message Link Server: an installed copy, and a development copy too. <c>local</c> is the server on this PC without that record (a developer's), and
/// <c>remote</c> a server on the network (<see cref="RemoteServer"/>). Either way this process runs no backend and no helper.
/// </summary>
internal static class ProtocolMode
{
    public const string Variable = "MESSAGELINK_PROTOCOL";
    public const string RemoteSetting = "remote";
    public const string LocalSetting = "local";

    // Said at launch, where Message Link does not open and Settings cannot be reached. The way out is an uninstall, which removes the package's data folder.
    private const string StartOver = "To start over on this PC, uninstall Message Link and install it again. Uninstalling removes your sign-ins and saved conversations from this PC.";
    internal const string MovedNoServer = "Your choices are on a Message Link Server, but this PC no longer has that server's details, so Message Link won't open.\n\n" + StartOver;
    internal const string OtherServer = "Your choices were moved to a different Message Link Server than the one this PC is set to use, so Message Link won't open.\n\n" + StartOver;
    internal const string MoveUnfinished = "A move of your choices to a Message Link Server didn't finish, so Message Link won't open.\n\n" + StartOver;
    internal const string SwitchServerRunning = "Message Link couldn't finish switching to its built-in Message Link Server, and that server is still running, so Message Link won't open. "
        + "Wait a minute, then open Message Link again. If this keeps happening, restart Windows.";
    internal const string MarkerUnreadable = "Message Link can't read its record of which Message Link Server it uses, so it won't open.\n\n" + StartOver;

    /// <summary>What this run chose. Until <see cref="Settle"/> has run (a probe, the harness) it is the sample: no server, no provider.</summary>
    public static ProtocolChoice Current { get; private set; } = new(HostingMode.Sample, []);

    /// <summary>This process is a client of a Message Link Server and runs no backend and no helper.</summary>
    public static bool IsLocal => Current.Mode == HostingMode.Local;

    /// <summary>The choice, without taking effect (<see cref="Settle"/> does).</summary>
    /// <param name="sample">The run shows invented conversations only (<see cref="SampleMode"/>, the development previews and probes): no server is chosen at all.</param>
    /// <param name="isRealData">Whether the root is the installed app's real data (<see cref="AppPaths.IsRealData(string)"/>, unless a test gives its own).</param>
    /// <param name="marker">How the record of a data root is read (<see cref="MoveMarker.Read"/>); a test gives its own.</param>
    /// <param name="serverFingerprint">The pinned fingerprint of the server the settings name, lower-case hex, or null (the environment's, unless a test gives its own).</param>
    /// <param name="serverRunning">Whether a MessageLinkServer.exe runs for this root now; asked only for a switch an older version left half done.</param>
    public static ProtocolChoice Choose(string? setting, string dataRoot, bool sample = false, Func<string, bool>? isRealData = null,
        Func<string, MoveMark>? marker = null, Func<string?>? serverFingerprint = null, Func<bool>? serverRunning = null)
    {
        if (sample) return new(HostingMode.Sample, ["protocol sample"]);
        var mark = (marker ?? (root => MoveMarker.Read(root)))(dataRoot);
        var readFingerprint = serverFingerprint ?? EnvironmentFingerprint;
        var fingerprintRead = false;
        string? cachedFingerprint = null;
        string? Fingerprint()
        {
            if (!fingerprintRead) { fingerprintRead = true; cachedFingerprint = readFingerprint(); }
            return cachedFingerprint;
        }
        // A root that runs its own server is that server's client, unless the settings name a server on the network: that is a server other than the one the
        // choices went to. Its server is started headless, so the window's Quit leaves it running.
        if (MoveMarker.RunsOwnServer(mark))
        {
            if (setting == RemoteSetting)
                return new(HostingMode.Local, ["protocol refused reason=moved_elsewhere mode=remote"], Refused: true, Remote: true, Said: OtherServer);
            return new(HostingMode.Local, ["protocol local_server mode=local"], OwnServer: true);
        }
        // A root whose choices were moved to a server, or that joined one (OwnServerSwitch.LeaveFor), is that server's client once a server is named (by the
        // environment or saved from Settings), whatever else the setting says; `local` alone is left to say what it says, and is refused below.
        if (mark.State == MoveState.Moved && setting != LocalSetting && Fingerprint() is not null) setting = RemoteSetting;
        if (setting is LocalSetting or RemoteSetting)
        {
            IReadOnlyList<string> allowed = [];
            // The real data is a server's client only as this PC's own server's (above), or as the client of the very server its choices went to (the marker's
            // `moved`, with that server's fingerprint). Anything else, `local` included, is refused.
            if ((isRealData ?? AppPaths.IsRealData)(dataRoot))
            {
                var movedHere = setting == RemoteSetting && mark is { State: MoveState.Moved, Server: { } server }
                    && Fingerprint() is { } pinned && string.Equals(server, pinned, StringComparison.OrdinalIgnoreCase);
                if (!movedHere && setting == RemoteSetting && mark.State == MoveState.Moved)
                    return new(HostingMode.Local, ["protocol refused reason=moved_elsewhere mode=remote"], Refused: true, Remote: true, Said: OtherServer);
                if (!movedHere)
                    return new(HostingMode.Local, [$"protocol refused reason=real_data mode={setting}"], Refused: true, RealData: true, Remote: setting == RemoteSetting);
                allowed = ["protocol real_data allowed reason=moved"];
            }
            return new(HostingMode.Local, allowed, Remote: setting == RemoteSetting);
        }
        // No server named. A root with no record runs its own server from now on (a first launch, or a copy from before the built-in server that never
        // switched: its sign-ins are in the same folder, which the server opens). One whose choices went elsewhere, or whose record is damaged, has no
        // server this run could use.
        return mark.State switch
        {
            MoveState.Local => new(HostingMode.Local, ["protocol local_server mode=local first=yes"], OwnServer: true, ClaimOwnServer: true),
            // A switch to this PC's own server that a copy from before stopped half way: the server opens the same folder, so it is finished as a first launch,
            // unless the server that switch started for itself (which connects no account and serves no page) still runs: this run would attach to it and keep it.
            MoveState.Moving when MoveMarker.IsLocalServer(mark) && (serverRunning ?? ServerRunning)() => new(HostingMode.Local, ["protocol refused reason=switch_server_running"], Refused: true, Said: SwitchServerRunning),
            MoveState.Moving when MoveMarker.IsLocalServer(mark) => new(HostingMode.Local, ["protocol local_server mode=local first=unfinished"], OwnServer: true, ClaimOwnServer: true),
            MoveState.Moved => new(HostingMode.Local, ["protocol refused reason=moved"], Refused: true, Said: MovedNoServer),
            MoveState.Moving => new(HostingMode.Local, ["protocol refused reason=moving"], Refused: true, Said: MoveUnfinished),
            _ => new(HostingMode.Local, ["protocol refused reason=marker_unreadable"], Refused: true, Said: MarkerUnreadable),
        };
    }

    // Whether a MessageLinkServer.exe is running for this data root: it holds AppPaths.ServerLockName for its whole run.
    private static bool ServerRunning()
    {
        try
        {
            if (!Mutex.TryOpenExisting(AppPaths.ServerLockName, out var held)) return false;
            held.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; }
    }

    // The fingerprint the settings name (MESSAGELINK_SERVER_FINGERPRINT), as the server's replica folder and the marker spell it. Never logged.
    private static string? EnvironmentFingerprint() =>
        NetworkEndpoint.ParseFingerprint(Environment.GetEnvironmentVariable(RemoteSettings.FingerprintVariable)) is { } pin ? ReplicatedStateStore.ServerIdOf(pin) : null;

    /// <summary>
    /// <c>Program.Main</c>, with the data folder settled and before anything can start a helper or a server: chooses, and makes it so. A root claimed for its own
    /// server is marked so here (the marker is what lets <c>MessageLinkServer.exe</c> open the real data, MoveMarker.ServerMayOpen); a mark that can't be written
    /// refuses the run rather than start a server that would refuse the folder. This process refuses every helper start for its whole life either way.
    /// </summary>
    /// <param name="serverFingerprint">The pinned fingerprint of the server the settings name (<see cref="RemoteSettings.Resolve"/>: the environment's, else the one saved from Settings); asked only for a root that moved.</param>
    public static ProtocolChoice Settle(string dataRoot, bool sample, Func<string?>? serverFingerprint = null)
    {
        var choice = Choose(Environment.GetEnvironmentVariable(Variable), dataRoot, sample, serverFingerprint: serverFingerprint);
        if (choice is { ClaimOwnServer: true, Refused: false })
        {
            try { MoveMarker.Write(dataRoot, new MoveMark(MoveState.Moved, ProtocolClient.NewOperationId(), MoveMarker.LocalServer, At: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                choice = choice with { Refused = true, Lines = [.. choice.Lines, $"protocol refused reason=marker_write type={failure.GetType().Name}"] };
            }
        }
        Current = choice;
        HelperConnection.RefuseStarts = true;
        return Current;
    }
}
