using MessageLink.Protocol;

namespace MessageLink.App.Services.Move;

/// <summary>Which of the Message Link Server screen's states Settings shows.</summary>
internal enum ServerPage
{
    /// <summary>No server is named: the address, the fingerprint and the pairing code are asked for.</summary>
    NotSetUp,
    /// <summary>A server is named that this root is not yet the client of (a development copy's): its address, or Forget it.</summary>
    Connected,
    /// <summary>This PC uses a server elsewhere: it joined it, or its choices were moved there. It keeps that server, so there is no Forget.</summary>
    Joined,
    /// <summary>This PC runs its own Message Link Server: its address on this PC and its page.</summary>
    OwnServer,
}

/// <summary>What the screen is built from: its state, the server as a person reads it (<c>host:port</c>, or null when none is named), and whether the environment names it
/// (a development copy), in which case Settings cannot forget it.</summary>
internal sealed record ServerView(ServerPage Page, string? Server, bool FromEnvironment);

/// <summary>What a pasted line or join link filled in (<see cref="ServerSetup.Pasted"/>): the address, fingerprint and code, and from a link where the server answers on
/// Tailscale and whose Tailscale account it is. Never logged.</summary>
internal sealed record PastedServer(string Address, string Fingerprint, string Code, TailnetRoute? Tailnet = null, string? TailscaleUser = null);

internal enum ConnectOutcome
{
    Connected, BadAddress, BadFingerprint, NeedsCode, CodeRefused, Paced, WrongCertificate, NotReached, TooOld, NotSaved,
}

/// <summary>What <see cref="ServerSetup.ConnectAsync"/> found, and the sentence a person is told.</summary>
internal sealed record ConnectResult(ConnectOutcome Outcome, SavedServer? Server = null)
{
    public bool Connected => Outcome == ConnectOutcome.Connected;

    public string Sentence => Outcome switch
    {
        ConnectOutcome.Connected => "Connected.",
        ConnectOutcome.BadAddress => ServerSetup.BadAddressSentence,
        ConnectOutcome.BadFingerprint => "That fingerprint doesn't look right. It's 64 letters and numbers, shown with the pairing code.",
        ConnectOutcome.NeedsCode => "Enter a pairing code from the server's page.",
        ConnectOutcome.CodeRefused => "The server didn't accept that pairing code. Make a new one and try again.",
        ConnectOutcome.Paced => "The server asked to wait before another try. Try again in a minute.",
        ConnectOutcome.WrongCertificate => "That isn't the server with this fingerprint. Check the address and the fingerprint.",
        ConnectOutcome.NotReached => "Message Link couldn't reach the server. Check the address, and that the server is running.",
        ConnectOutcome.TooOld => "This version of Message Link can't talk to that server. Update the server, then try again.",
        _ => "Connected, but this PC couldn't save the server's details. Try again.",
    };
}

/// <summary>What a saved server's change of address found (<see cref="ServerSetup.ChangeAddressAsync"/>).</summary>
internal enum AddressOutcome { Changed, BadAddress, Same, OtherServer, Restored, KeyRefused, NotReached, NotPaired, NotSaved, NotKept }

internal enum JoinOutcome
{
    Connected, BadAddress, Declined, Expired, NotOffered, NoApprover, NotHome, Untrusted, Busy, Failed, WrongCertificate, NotReached, TooOld, NotSaved, Cancelled, FinishMismatch,
}

/// <summary>What <see cref="ServerSetup.JoinAsync"/> found, and the sentence a person is told.</summary>
internal sealed record JoinResult(JoinOutcome Outcome, SavedServer? Server = null)
{
    public bool Connected => Outcome == JoinOutcome.Connected;

    public string Sentence => Outcome switch
    {
        JoinOutcome.Connected => "Joined.",
        JoinOutcome.BadAddress => ServerSetup.BadAddressSentence,
        JoinOutcome.Declined => "The server's owner turned the request away.",
        JoinOutcome.Expired => "Nobody approved the request within 10 minutes. Ask again when someone can approve it.",
        JoinOutcome.NotOffered => "This server can't take requests to join. Update the server, or use a pairing code instead.",
        JoinOutcome.NoApprover => "Nobody can approve a request on this server yet. Set a password for its page, or use the pairing code it showed when it was installed.",
        JoinOutcome.NotHome => "The server takes requests to join only from its home network or through Tailscale. Ask from there, or use a pairing code instead.",
        JoinOutcome.Untrusted => "The server answered in a way Message Link didn't expect, so it stopped and saved nothing. Check the address, then ask again or use a pairing code instead.",
        JoinOutcome.FinishMismatch => "The finish code didn't match the server's, so Message Link kept nothing. Connect again, and enter the code the server's page shows after approving.",
        JoinOutcome.Busy => "Too many devices are asking to join right now, or this PC just asked. Try again in a minute.",
        JoinOutcome.Failed => "The server approved this PC but couldn't add it. Ask again, or remove a device the server no longer needs.",
        JoinOutcome.WrongCertificate => "The server answered differently the second time, so Message Link stopped. Ask again.",
        JoinOutcome.NotReached => "Message Link couldn't reach the server. Check the address, and that the server is running.",
        JoinOutcome.TooOld => "This version of Message Link can't talk to that server. Update the server, then try again.",
        JoinOutcome.NotSaved => "Joined, but this PC couldn't save the server's details. Try again.",
        _ => "Stopped asking.",
    };
}

/// <summary>
/// The logic behind Settings' Message Link Server screen, with no window in it: which state to show, Ask to join (the server's owner approves this PC after matching a code),
/// and Connect with a pairing code (pair once with the code, then check the server answers and is new enough for this PC). The pairing code is used for the claim and
/// dropped; the address and fingerprint are saved only after the server has answered. Nothing here is logged but a word and a duration: never an address, a fingerprint, a
/// code or a name.
/// </summary>
internal static class ServerSetup
{
    public const string BadAddressSentence = "That address doesn't look right. It's the server's name or address and its port, like server.lan:8787.";

    /// <summary>
    /// What was pasted into the address, when it is the line from the server's Add a PC or a phone's join link (<see cref="JoinLink.Parse"/>): the address
    /// (the home network's, or the server's Tailscale name when a link holds no other), the fingerprint and the pairing code, for the screen to fill in; and, kept beside
    /// them, where the server answers on Tailscale and the Tailscale account it belongs to, when the link says. Null for anything else, a plain address included.
    /// </summary>
    public static PastedServer? Pasted(string? text) =>
        JoinLink.Parse(text) is { } parsed && (parsed.Address ?? parsed.TailnetAddress) is { } address
            ? new(address, parsed.Fingerprint, parsed.Code, parsed.TailnetName is { } name ? TailnetRoute.Of(name, null, parsed.TailnetPort) : null,
                string.IsNullOrWhiteSpace(parsed.TailscaleUser) ? null : parsed.TailscaleUser.Trim())
            : null;

    /// <summary>
    /// A saved server's new address ("Restore: every case": new hardware, same devices, or another name for the same machine), keeping this PC's pairing:
    /// at any time, and kept only once the new one answers as the very server this PC pinned and accepts its key. The certificate is checked before the key is
    /// sent, so the key never reaches anything else. Then the key is bound to the new address and the address saved; nothing else changes.
    /// </summary>
    /// <param name="probe">How an address is tried with the pin and this PC's key; a connection opened and closed again unless a check gives its own.</param>
    /// <param name="dial">The routes for an address (<see cref="RemoteServer.DialerFor"/>); none gives a plain connection. Never given the saved Tailscale route: that
    /// would answer as the server whatever was typed, so only the typed address (through this PC's node when it is itself a Tailscale name) may vouch for itself.</param>
    public static async Task<AddressOutcome> ChangeAddressAsync(string? address, SavedServerStore store, ClientToken token, ServerBinding binding, Action<string> log,
        Func<Uri, byte[], byte[], CancellationToken, Task>? probe = null, TimeSpan? limit = null, CancellationToken cancellationToken = default,
        Func<Uri, TailnetRoute?, ServerDialer?>? dial = null)
    {
        if (await store.ReadAsync().ConfigureAwait(false) is not { } saved) return Said(AddressOutcome.NotSaved);
        if (SocketFor(address) is not { } socket) return Said(AddressOutcome.BadAddress);
        if (await token.ReadAsync().ConfigureAwait(false) is not { } key) return Said(AddressOutcome.NotPaired);
        probe ??= async (target, pin, bearer, ct) =>
        {
            var routes = dial?.Invoke(target, null);
            var channel = await NetworkEndpoint.Connector(target, pin, _ => Task.FromResult<byte[]?>(bearer), null, routes is null ? null : RemoteServer.RoutedConnectWait, routes)(ct)
                .ConfigureAwait(false);
            channel.Close();
        };
        async Task<Exception?> TryAsync(Uri target)
        {
            using var cap = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cap.CancelAfter(limit ?? TimeSpan.FromSeconds(10));
            try { await probe(target, saved.Fingerprint, key, cap.Token).ConfigureAwait(false); return null; }
            catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested) { return failure; }
        }
        if (socket == saved.Socket) return Said(AddressOutcome.Same);
        switch (await TryAsync(socket).ConfigureAwait(false))
        {
            case null: break;
            case CertificateMismatchException: return Said(AddressOutcome.OtherServer);
            case ServerRestoredException: return Said(AddressOutcome.Restored);
            case UnauthorizedAccessException: return Said(AddressOutcome.KeyRefused);
            default: return Said(AddressOutcome.NotReached);
        }
        try
        {
            // The binding first, then the address, as a pairing keeps them: a stop between leaves the key bound to the address it answers at.
            await binding.StoreAsync(saved.Fingerprint, socket.Host).ConfigureAwait(false);
            await store.StoreAsync(saved with { Socket = socket }).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { return Said(AddressOutcome.NotKept); }
        return Said(AddressOutcome.Changed);

        AddressOutcome Said(AddressOutcome outcome)
        {
            log($"server address change outcome={outcome.ToString().ToLowerInvariant()}");
            return outcome;
        }
    }

    /// <summary>The sentence a person is told after <see cref="ChangeAddressAsync"/>.</summary>
    public static string AddressSentence(AddressOutcome outcome) => outcome switch
    {
        AddressOutcome.Changed => "The address is changed. Message Link connects there from its next start.",
        AddressOutcome.BadAddress => BadAddressSentence,
        AddressOutcome.Same => "That's the address already saved.",
        AddressOutcome.OtherServer => "That address answers as a different server. Only the address of the same server can change; for another one, forget this server and join the new one.",
        AddressOutcome.Restored => "That server was restored from an earlier backup and doesn't know this PC. Forget this server, then ask to join again.",
        AddressOutcome.KeyRefused => "The server at that address doesn't know this PC any more. Forget this server, then ask to join again.",
        AddressOutcome.NotReached => "Message Link couldn't reach the server at that address. Check it, and that the server is running.",
        AddressOutcome.NotPaired => "This PC has no key for the server, so its address can't change. Forget the server and join it again.",
        AddressOutcome.NotSaved => "No server is saved here.",
        _ => "The new address couldn't be saved. Try again.",
    };

    /// <summary>The server's socket for an address as a person types it: <c>host</c>, <c>host:port</c> (8787 when none) or <c>wss://host:port</c>; null when it is not one.</summary>
    public static Uri? SocketFor(string? typed)
    {
        if (string.IsNullOrWhiteSpace(typed)) return null;
        var text = typed.Trim().TrimEnd('/');
        if (!text.Contains("://", StringComparison.Ordinal)) text = "wss://" + text;
        return NetworkEndpoint.SocketUri(text);
    }

    /// <summary>
    /// Asks the server at <paramref name="address"/> to let this PC join: <paramref name="showCode"/> is given the code to show once the server answered (from whatever thread
    /// the answer came on), and the call then waits for the server's owner. Once approved, the server and this PC's new key are kept, the server is greeted as Connect does, and it is
    /// saved. Cancelling withdraws the request.
    /// </summary>
    /// <param name="finishCode">Asks this PC's person for the finish code the server's owner is shown once approved (whether the last one did not match; null gives up).</param>
    /// <param name="join">How the request is made, given the socket, where to show the code and how to keep the key before the server is told it was kept;
    /// <see cref="NetworkEndpoint.JoinAsync"/> unless a check gives its own.</param>
    public static async Task<JoinResult> JoinAsync(string? address, SavedServerStore store, ClientToken token, ServerBinding binding, string appVersion, string deviceName,
        Action<string> log, Action<string> showCode, Func<bool, CancellationToken, Task<string?>>? finishCode = null,
        Func<Uri, Action<string>, Func<JoinedDevice, Task>, CancellationToken, Task<JoinedDevice>>? join = null,
        TimeSpan? limit = null, CancellationToken cancellationToken = default, TailnetRoute? tailnet = null, Func<Uri, TailnetRoute?, ServerDialer?>? dial = null)
    {
        if (SocketFor(address) is not { } socket) return Done(JoinOutcome.BadAddress);
        join ??= (target, show, kept, ct) =>
        {
            var routes = dial?.Invoke(target, tailnet);
            return NetworkEndpoint.JoinAsync(target, deviceName, appVersion, show, ct, routes is null ? null : RemoteServer.RoutedConnectWait, keep: kept, finishCode: finishCode,
                dialer: routes);
        };
        var notSaved = false;
        // The server first, then the key, as Connect keeps them; the server counts this PC as joined only after both are kept, and removes it again otherwise.
        async Task Keep(JoinedDevice joined)
        {
            try
            {
                await binding.StoreAsync(joined.Pin, socket.Host).ConfigureAwait(false);
                await token.StoreAsync(joined.Token).ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                notSaved = true;
                throw;
            }
        }
        JoinedDevice joined;
        try { joined = await join(socket, showCode, Keep, cancellationToken).ConfigureAwait(false); }
        catch (Exception) when (notSaved) { return Done(JoinOutcome.NotSaved); }
        catch (JoinDeclinedException) { return Done(JoinOutcome.Declined); }
        catch (JoinExpiredException) { return Done(JoinOutcome.Expired); }
        catch (Exception refused) when (TooOld(refused)) { return Done(JoinOutcome.TooOld); }
        catch (JoinNotOfferedException refused) { return Done(refused.NoApprover ? JoinOutcome.NoApprover : refused.NotHome ? JoinOutcome.NotHome : JoinOutcome.NotOffered); }
        catch (JoinUntrustedException) { return Done(JoinOutcome.Untrusted); }
        catch (JoinFinishMismatchException) { return Done(JoinOutcome.FinishMismatch); }
        catch (PairingPacedException) { return Done(JoinOutcome.Busy); }
        catch (InvalidOperationException failed) when (failed.Message == JoinWords.Failed) { return Done(JoinOutcome.Failed); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return Done(JoinOutcome.Cancelled); }
        catch (Exception) { return Done(JoinOutcome.NotReached); }
        var (outcome, saved) = await GreetAndSaveAsync(socket, joined.Pin, store, token, binding, appVersion, deviceName, log, limit, cancellationToken, tailnet, dial)
            .ConfigureAwait(false);
        return Done(outcome switch
        {
            ConnectOutcome.Connected => JoinOutcome.Connected,
            ConnectOutcome.TooOld => JoinOutcome.TooOld,
            ConnectOutcome.WrongCertificate => JoinOutcome.WrongCertificate,
            ConnectOutcome.NotSaved => JoinOutcome.NotSaved,
            _ => JoinOutcome.NotReached,
        }, saved);

        JoinResult Done(JoinOutcome outcome, SavedServer? server = null)
        {
            log($"server setup join outcome={outcome.ToString().ToLowerInvariant()}");
            return new(outcome, server);
        }
    }
    /// <summary>The server's page at the request this PC just made; it signs in first if it must. Null for an address that can't be one.</summary>
    public static Uri? JoinPageUri(string? address) => SocketFor(address) is { } socket ? new UriBuilder("https", socket.Host, socket.Port) { Query = "section=join" }.Uri : null;

    /// <summary>Whether this is a whole finish code, as the server's page shows and copies it.</summary>
    public static bool WholeFinishCode(string? text) => text?.Trim() is { Length: 7 } code && code[3] == '-' && code.Where((_, index) => index != 3).All(char.IsAsciiLetterOrDigit);

    /// <summary>
    /// The record of which server this root uses (MoveMarker), as the screen shows it. A record the app does not open on (a move left unfinished, or one
    /// that cannot be read: ProtocolMode refuses the run) is no state of its own here.
    /// </summary>
    /// <param name="hasServer">A server is named, by the environment or by what Settings saved.</param>
    public static ServerPage PageFor(MoveMark mark, bool hasServer) => mark.State switch
    {
        MoveState.Moved when MoveMarker.IsLocalServer(mark) => ServerPage.OwnServer,
        MoveState.Moved => ServerPage.Joined,
        _ => hasServer ? ServerPage.Connected : ServerPage.NotSetUp,
    };

    /// <summary>
    /// A new copy runs its own server from its first launch, whether or not its person has one elsewhere: while nothing is set up here it is asked for that server's address, as a
    /// PC with no server is. Once anything is set up, its own server holds it, and there is only that.
    /// </summary>
    public static ServerView ForNewCopy(ServerView view, bool nothingSetUp) => nothingSetUp && view.Page == ServerPage.OwnServer ? new(ServerPage.NotSetUp, null, false) : view;

    /// <param name="ownServerPort">The port the PC's own server's page listens on (LocalPageLink.ReadPort), for its address; null when not known.</param>
    public static ServerView ViewOf(MoveMark mark, RemoteSettings settings, bool fromEnvironment, int? ownServerPort = null)
    {
        var named = settings.Problem is null && settings.Socket is not null;
        var page = PageFor(mark, named);
        if (page == ServerPage.OwnServer)
            return new(page, ownServerPort is { } port ? $"127.0.0.1:{port.ToString(System.Globalization.CultureInfo.InvariantCulture)}" : null, false);
        return new(page, named ? $"{settings.Socket!.Host}:{settings.Socket.Port}" : null, fromEnvironment);
    }

    /// <summary>
    /// Pairs with <paramref name="code"/> (unless this PC already holds a token for exactly this server and none is given), checks that the server answers a greeting with
    /// a version this PC can use (<see cref="ProtocolVersion.OldestServer"/>), and only then saves it.
    /// </summary>
    /// <param name="claim">How the code is traded for a token; <see cref="NetworkEndpoint.ClaimAsync"/> unless a test gives its own.</param>
    public static async Task<ConnectResult> ConnectAsync(string? address, string? fingerprint, string? code, SavedServerStore store, ClientToken token, ServerBinding binding,
        string appVersion, string deviceName, Action<string> log, Func<string, CancellationToken, Task<byte[]>>? claim = null, TimeSpan? limit = null, CancellationToken cancellationToken = default, TailnetRoute? tailnet = null, Func<Uri, TailnetRoute?, ServerDialer?>? dial = null)
    {
        if (SocketFor(address) is not { } socket) return Done(ConnectOutcome.BadAddress);
        if (NetworkEndpoint.ParseFingerprint(fingerprint) is not { } pin) return Done(ConnectOutcome.BadFingerprint);
        // Pairing the saved server again (Pair this PC again) goes, and is saved, with where it answers on Tailscale.
        tailnet ??= await SavedRouteAsync(store, pin).ConfigureAwait(false);
        code = string.IsNullOrWhiteSpace(code) ? null : code.Trim();

        if (code is null)
        {
            // Not a second pairing: a try that got as far as the claim but not the check keeps its token, and the code was spent on it.
            if (await binding.MatchesAsync(pin, socket.Host).ConfigureAwait(false) != true || await token.ReadAsync().ConfigureAwait(false) is null) return Done(ConnectOutcome.NeedsCode);
        }
        else
        {
            claim ??= async (spent, ct) =>
            {
                var routes = dial?.Invoke(socket, tailnet);
                return (await NetworkEndpoint.ClaimAsync(socket, pin, spent, deviceName, appVersion, ct, routes is null ? null : RemoteServer.RoutedConnectWait, routes)
                    .ConfigureAwait(false)).Token;
            };
            byte[] claimed;
            try
            {
                using var cap = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cap.CancelAfter(limit ?? TimeSpan.FromSeconds(20));
                claimed = await claim(code, cap.Token).ConfigureAwait(false);
            }
            catch (PairingRefusedException) { return Done(ConnectOutcome.CodeRefused); }
            catch (PairingPacedException) { return Done(ConnectOutcome.Paced); }
            catch (CertificateMismatchException) { return Done(ConnectOutcome.WrongCertificate); }
            catch (Exception refused) when (TooOld(refused)) { return Done(ConnectOutcome.TooOld); }
            catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested) { return Done(ConnectOutcome.NotReached); }
            // The server first, then the token, as a run that pairs does (RemoteServer): a stop between them leaves a binding with no token, which asks for a code again.
            try
            {
                await binding.StoreAsync(pin, socket.Host).ConfigureAwait(false);
                await token.StoreAsync(claimed).ConfigureAwait(false);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { return Done(ConnectOutcome.NotSaved); }
        }

        var (greeted, server) = await GreetAndSaveAsync(socket, pin, store, token, binding, appVersion, deviceName, log, limit, cancellationToken, tailnet, dial)
            .ConfigureAwait(false);
        return Done(greeted, server);

        ConnectResult Done(ConnectOutcome outcome, SavedServer? saved = null)
        {
            log($"server setup connect outcome={outcome.ToString().ToLowerInvariant()}");
            return new(outcome, saved);
        }
    }

    // The server's greeting was refused for its version: a server older than this PC accepts, or one that can't serve it.
    private static bool TooOld(Exception failure) => failure is MessageLink.Core.Backend.BackendException { Message: ProtocolClient.VersionSentence };

    // Where the saved server answers on Tailscale, when the server saved is the one with this pin.
    private static async Task<TailnetRoute?> SavedRouteAsync(SavedServerStore store, byte[] pin) =>
        await store.ReadAsync().ConfigureAwait(false) is { } saved && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(saved.Fingerprint, pin) ? saved.Tailnet : null;

    // The greeting, with the key just kept: the server answers, accepts this device, and speaks a version this PC can use. Then the server is saved, with where it
    // answers on Tailscale when a pasted link said.
    private static async Task<(ConnectOutcome, SavedServer?)> GreetAndSaveAsync(Uri socket, byte[] pin, SavedServerStore store, ClientToken token, ServerBinding binding, string appVersion,
        string deviceName, Action<string> log, TimeSpan? limit, CancellationToken cancellationToken, TailnetRoute? tailnet,
        Func<Uri, TailnetRoute?, ServerDialer?>? dial)
    {
        tailnet ??= await SavedRouteAsync(store, pin).ConfigureAwait(false);
        var connector = RemoteServer.Connector(new RemoteSettings(socket, pin, null, tailnet), token, binding, appVersion, deviceName, log,
            dialer: dial is null ? null : () => dial(socket, tailnet));
        using var client = new ProtocolClient(connector, appVersion, "windows", log: log);
        try
        {
            using var cap = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cap.CancelAfter(limit ?? TimeSpan.FromSeconds(20));
            await client.ConnectAsync(cap.Token).ConfigureAwait(false);
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (client.Refused) return (ConnectOutcome.TooOld, null);
            for (var inner = failure; inner is not null; inner = inner.InnerException)
            {
                if (inner is CertificateMismatchException) return (ConnectOutcome.WrongCertificate, null);
                if (inner is UnauthorizedAccessException) return (ConnectOutcome.NeedsCode, null);
            }
            return (ConnectOutcome.NotReached, null);
        }

        var server = new SavedServer(socket, pin, tailnet);
        try { await store.StoreAsync(server).ConfigureAwait(false); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { return (ConnectOutcome.NotSaved, null); }
        // This run's own connection may be waiting out the old key's refusal, minutes apart: it tries the new one now.
        ProtocolClient.RetryRefused();
        return (ConnectOutcome.Connected, server);
    }
}
