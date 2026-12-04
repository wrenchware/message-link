using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using MessageLink.App.Services;
using MessageLink.App.Services.Move;
using MessageLink.App.Services.Tailnet;
using MessageLink.Core.Services;
using MessageLink.Protocol;

// How this PC stands with its server (ServerStanding), the decisions Settings → Server, the welcome's server steps and
// the Tailscale card draw: whether the server is offered, the view and settings read, the pasted route and who it
// reaches, the Tailscale card and Connections' state line, the Anywhere offer, the path asked of the node, the sign-in
// page opened once, following the node, and what each button does; against a stand-in place, this PC's own place
// (LiveServerPlace, over a temporary data root and a local socket that answers nothing) and the Debug preview's sample
// data. Every server, address and account is synthetic; nothing joins, pairs, signs in or opens a page.
internal static class ServerStandingChecks
{
    private static readonly TailnetRoute Route = new("messagelink-den", "node-1", 8787);
    private static readonly byte[] Pin = Enumerable.Range(0, 32).Select(index => (byte)index).ToArray();
    private static readonly ServerConnectionState Up = ServerConnectionState.ConnectedAt(ProtocolVersion.Current);

    public static async Task RunAsync()
    {
        Offered();
        await ReadingAsync();
        Pasted();
        TailnetCardAndRow();
        Anywhere();
        await PathAsync();
        SignInOnce();
        Following();
        await ButtonsAsync();
#if DEBUG
        await PreviewAsync();
#endif
        var root = Path.Combine(Path.GetTempPath(), "MessageLink-server-standing-" + Guid.NewGuid().ToString("N"));
        try { await LiveAsync(root); }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        Console.WriteLine("PASS Server standing: offered, read, pasted route, Tailscale card and row, Anywhere, path, sign-in page once, following, buttons, the preview and this PC's own place");
    }

    // ---- Whether Settings offers a server at all ----

    private static void Offered()
    {
        Check(ServerStanding.Offered(new ProtocolChoice(HostingMode.Local, [], OwnServer: true)), "own server");
        Check(ServerStanding.Offered(new ProtocolChoice(HostingMode.Local, [], Remote: true)), "server elsewhere");
        Check(ServerStanding.Offered(new ProtocolChoice(HostingMode.Sample, [])), "the sample and previews still draw the card");
        // A copy that is the client of a server on this PC (MESSAGELINK_PROTOCOL=local) has nothing to set.
        Check(!ServerStanding.Offered(new ProtocolChoice(HostingMode.Local, [])), "local client");
        var place = new FakePlace { Mode = new ProtocolChoice(HostingMode.Local, []) };
        Check(!new ServerStanding(place, _ => { }).IsOffered);
    }

    // ---- The view, and the settings kept from it ----

    private static async Task ReadingAsync()
    {
        var settings = new RemoteSettings(new Uri("wss://server.test:8787"), Pin, null, Route);
        var place = new FakePlace { Reading = new(new ServerView(ServerPage.Connected, "server.test:8787", false), settings) };
        var standing = new ServerStanding(place, _ => { });
        Check(standing.Settings is null);
        var view = await standing.ReadAsync();
        Check(view.Page == ServerPage.Connected && view.Server == "server.test:8787" && ReferenceEquals(standing.Settings, settings));
        // A reading without settings (the preview's) leaves none behind.
        place.Reading = new(new ServerView(ServerPage.NotSetUp, null, false), null);
        await standing.ReadAsync();
        Check(standing.Settings is null);
    }

    // ---- What was pasted into the address ----

    private static void Pasted()
    {
        var place = new FakePlace();
        var standing = new ServerStanding(place, _ => { });
        Check(standing.PastedRoute("server.test:8787") is null, "nothing pasted");
        standing.Pasted(new PastedServer("Server.Test:8787", "ab", "123", Route, "owner@example.test"));
        Check(standing.PastedRoute("  server.test:8787 ") == Route, "the pasted address, as typed again");
        Check(standing.PastedRoute("other.test:8787") is null, "an address typed over the pasted one");
        Check(place.ServerAccount == "owner@example.test", "the Tailscale account the link named");
        // A link with no Tailscale route or account leaves the account alone; clearing the paste ends its route.
        standing.Pasted(new PastedServer("server.test:8787", "ab", "123"));
        Check(standing.PastedRoute("server.test:8787") is null && place.ServerAccount == "owner@example.test");
        standing.Pasted(new PastedServer("server.test:8787", "ab", "123", Route));
        standing.Pasted(null);
        Check(standing.PastedRoute("server.test:8787") is null);
    }

    // ---- The Tailscale card and Connections' state line ----

    private static void TailnetCardAndRow()
    {
        var place = new FakePlace();
        var standing = new ServerStanding(place, _ => { });
        foreach (var page in new[] { ServerPage.NotSetUp, ServerPage.Connected, ServerPage.Joined })
            Check(standing.TailnetOffered(new ServerView(page, null, false)), page.ToString());
        Check(!standing.TailnetOffered(new ServerView(ServerPage.OwnServer, null, false)), "own server");
        Check(!standing.TailnetOffered(new ServerView(ServerPage.Connected, null, true)), "named by the environment");
        place.TailnetAllowed = false;
        Check(!standing.TailnetOffered(new ServerView(ServerPage.Connected, null, false)), "Tailscale not allowed here");

        // No node: the card is off, and says whether a server is saved (none read, or one that can't be read, is not).
        Check(standing.TailnetCardNow() == TailnetCard.Off(false));
        place.Reading = new(new ServerView(ServerPage.Connected, "s", false), new RemoteSettings(new Uri("wss://server.test:8787"), Pin, null));
        _ = standing.ReadAsync().Result;
        Check(standing.TailnetCardNow() == TailnetCard.Off(true));
        place.Reading = new(new ServerView(ServerPage.Connected, "s", false), new RemoteSettings(null, null, null));
        _ = standing.ReadAsync().Result;
        Check(standing.TailnetCardNow() == TailnetCard.Off(false), "a saved server with a problem");

        // A node: its phase and status, the finder, and the server's account (the finder's, else the pasted link's).
        place.Reading = new(new ServerView(ServerPage.Connected, "s", false), new RemoteSettings(new Uri("wss://server.test:8787"), Pin, null));
        _ = standing.ReadAsync().Result;
        var status = new TailnetStatus("Running", null, "me@example.test", "pc", "100.64.0.2", "off", null, null);
        place.Node = new NodeReading(TailnetPhase.Running, status, false, _ => Task.FromResult("direct"));
        place.Finding = TailnetFind.Found;
        place.FoundName = "messagelink-den";
        place.ConnectionNow = Up;
        place.RouteNow = RemoteServer.RouteTailnet;
        standing.Pasted(new PastedServer("server.test:8787", "ab", "1", Route, "pasted@example.test"));
        place.ServerAccount = null;
        var card = standing.TailnetCardNow();
        Check(card == new TailnetCard(TailnetPhase.Running, status, true, TailnetFind.Found, "messagelink-den", "pasted@example.test",
            TailnetCard.ConnectionWords(true, RemoteServer.RouteTailnet, null), false), card.ToString());
        place.ServerAccount = "finder@example.test";
        Check(standing.TailnetCardNow().ServerAccount == "finder@example.test");
        place.Node = place.Node with { Unreadable = true };
        Check(standing.TailnetCardNow().Unreadable);

        // The state line: the node's phase (off without one) and the finder.
        Check(standing.RowWords(Up) == TailnetCard.RowWords(Up, RemoteServer.RouteTailnet, null, TailnetPhase.Running, TailnetFind.Found));
        place.Node = null;
        place.RouteNow = RemoteServer.RouteHome;
        Check(standing.RowWords(ServerConnectionState.WaitingToRetry) == TailnetCard.RowWords(ServerConnectionState.WaitingToRetry, RemoteServer.RouteHome, null, TailnetPhase.Off, TailnetFind.Found));
    }

    // ---- "Reach your server from anywhere" ----

    private static void Anywhere()
    {
        var logs = new List<string>();
        var place = new FakePlace { ConnectionNow = Up, RouteNow = RemoteServer.RouteHome };
        var standing = new ServerStanding(place, logs.Add);
        Check(standing.AnywhereOffered(remote: true, cardShown: true), "a server elsewhere, reached at home, no Tailscale yet");
        Check(!standing.AnywhereOffered(remote: false, cardShown: true) && !standing.AnywhereOffered(remote: true, cardShown: false));
        // Each input reaches TailnetCard.AnywhereOffered: not allowed, already has an identity, a node going, or
        // reached over Tailscale already.
        place.TailnetAllowed = false;
        Check(!standing.AnywhereOffered(true, true));
        place.TailnetAllowed = true;
        place.HasTailnetIdentity = true;
        Check(!standing.AnywhereOffered(true, true));
        place.HasTailnetIdentity = false;
        place.Node = new NodeReading(TailnetPhase.NeedsLogin, null, false, _ => Task.FromResult(""));
        Check(!standing.AnywhereOffered(true, true));
        place.Node = null;
        place.RouteNow = RemoteServer.RouteTailscaleApp;
        Check(!standing.AnywhereOffered(true, true));
        place.RouteNow = RemoteServer.RouteHome;
        // Not while the saved server can't be read.
        place.Reading = new(new ServerView(ServerPage.Connected, "s", false), new RemoteSettings(null, null, null));
        _ = standing.ReadAsync().Result;
        Check(!standing.AnywhereOffered(true, true), "a saved server with a problem");
        place.Reading = new(new ServerView(ServerPage.Connected, "s", false), new RemoteSettings(new Uri("wss://server.test:8787"), Pin, null));
        _ = standing.ReadAsync().Result;
        Check(standing.AnywhereOffered(true, true));
        // Hidden: by the person, said in the log.
        standing.HideAnywhere();
        Check(place.AnywhereHidden && !standing.AnywhereOffered(true, true) && logs.Contains("server anywhere row hidden"));
    }

    // ---- Direct or relayed ----

    private static async Task PathAsync()
    {
        var asked = new List<TailnetRoute>();
        var answer = "direct";
        var place = new FakePlace { RouteNow = RemoteServer.RouteTailnet };
        place.Node = new NodeReading(TailnetPhase.Running, null, false, route => { asked.Add(route); return Task.FromResult(answer); });
        var standing = new ServerStanding(place, _ => { });
        // No route known for the saved server: nothing asked.
        Check(!await standing.RefreshPathAsync() && asked.Count == 0);
        place.Reading = new(new ServerView(ServerPage.Connected, "s", false), new RemoteSettings(new Uri("wss://server.test:8787"), Pin, null, Route));
        await standing.ReadAsync();
        Check(await standing.RefreshPathAsync() && standing.Path == "direct" && asked.Single() == Route, "the saved route asked");
        Check(!await standing.RefreshPathAsync() && asked.Count == 2, "the same answer is no change");
        // Where the finder found the server this run comes before the saved route.
        var found = new TailnetRoute("found-den", "node-2", 8787);
        place.Found = found;
        answer = "relay \"nyc\"";
        Check(await standing.RefreshPathAsync() && standing.Path == answer && asked[^1] == found);
        // Not over the node, or the node not running: nothing asked.
        place.RouteNow = RemoteServer.RouteHome;
        Check(!await standing.RefreshPathAsync() && asked.Count == 3);
        place.RouteNow = RemoteServer.RouteTailnet;
        place.Node = place.Node with { Phase = TailnetPhase.NeedsLogin };
        Check(!await standing.RefreshPathAsync() && asked.Count == 3);
        // A node that doesn't answer leaves the path as it was.
        place.Node = new NodeReading(TailnetPhase.Running, null, false, _ => throw new TailnetCallException("timeout"));
        Check(!await standing.RefreshPathAsync() && standing.Path == answer);
        // One question at a time: a second while the first waits asks nothing.
        var waiting = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        place.Node = new NodeReading(TailnetPhase.Running, null, false, _ => { Interlocked.Increment(ref calls); return waiting.Task; });
        var first = standing.RefreshPathAsync();
        for (var spin = 0; Volatile.Read(ref calls) == 0 && spin < 200; spin++) await Task.Delay(5);
        Check(!await standing.RefreshPathAsync() && calls == 1, "a second question at once");
        waiting.SetResult("direct");
        Check(await first && standing.Path == "direct");
        Check(!await standing.RefreshPathAsync() && calls == 2, "asked again once the first answered");
    }

    // ---- The sign-in page Tailscale asks for opens once ----

    private static void SignInOnce()
    {
        var place = new FakePlace();
        var standing = new ServerStanding(place, _ => { });
        var page = new Uri("https://login.tailscale.com/a/one");
        var other = new Uri("https://login.tailscale.com/a/two");
        TailnetStatus Asking(Uri at) => new("NeedsLogin", at.ToString(), null, null, null, "off", null, null);

        // Nothing without a node, and nothing the person didn't ask for.
        standing.NoticeTailnet();
        place.Node = new NodeReading(TailnetPhase.NeedsLogin, Asking(page), false, _ => Task.FromResult(""));
        standing.NoticeTailnet();
        Check(place.Opened.Count == 0, "not asked");
        // Asked (Sign in): the page opens, once.
        standing.SignIn();
        Check(place.SignIns == 1 && place.SignInAsked);
        standing.NoticeTailnet();
        standing.NoticeTailnet();
        Check(place.Opened.SequenceEqual([page]), "the same page twice");
        // A new page opens; the same page after Sign in again opens again.
        place.Node = place.Node with { Status = Asking(other) };
        standing.NoticeTailnet();
        Check(place.Opened.SequenceEqual([page, other]));
        standing.SignIn();
        standing.NoticeTailnet();
        Check(place.Opened.SequenceEqual([page, other, other]), "Sign in again forgets the page opened");
        // A page that isn't Tailscale's is never opened.
        place.Node = place.Node with { Status = Asking(new Uri("https://example.test/login")) };
        standing.NoticeTailnet();
        Check(place.Opened.Count == 3);
        // Running ends the request: a later sign-in page isn't opened unasked.
        place.Node = new NodeReading(TailnetPhase.Running, null, false, _ => Task.FromResult(""));
        standing.NoticeTailnet();
        Check(!place.SignInAsked);
        place.Node = new NodeReading(TailnetPhase.NeedsLogin, Asking(page), false, _ => Task.FromResult(""));
        standing.NoticeTailnet();
        Check(place.Opened.Count == 3);
        // Use another account forgets the page too, and asks again (the node signs out with again=true).
        standing.UseAnother();
        Check(place.SignOuts.SequenceEqual([true]));
        place.SignInAsked = true;
        standing.NoticeTailnet();
        Check(place.Opened.Count == 4 && place.Opened[^1] == page);
    }

    // ---- Following the node ----

    private static void Following()
    {
        var place = new FakePlace();
        var standing = new ServerStanding(place, _ => { });
        var moved = 0;
        standing.TailnetMoved += () => moved++;
        place.RaiseTailnet();
        Check(moved == 0, "not followed yet");
        Check(standing.Follow() && !standing.Follow(), "followed once");
        place.RaiseTailnet();
        Check(moved == 1 && place.Followers == 1);
        standing.Dispose();
        place.RaiseTailnet();
        Check(moved == 1 && place.Followers == 0, "the window's close lets go of the node's event");
    }

    // ---- What the screen's buttons do ----

    private static async Task ButtonsAsync()
    {
        var logs = new List<string>();
        var place = new FakePlace();
        var standing = new ServerStanding(place, logs.Add);
        standing.Pasted(new PastedServer("server.test:8787", "ab", "1", Route));
        // Connect, join and pair again go with the pasted route while the address is the pasted one, and without it
        // otherwise.
        await standing.ConnectAsync("server.test:8787", "ab", "123", default);
        await standing.ConnectAsync("other.test:8787", "ab", "123", default);
        await standing.JoinAsync("server.test:8787", _ => { }, (_, _) => Task.FromResult<string?>(null), default);
        await standing.JoinAsync("other.test", _ => { }, (_, _) => Task.FromResult<string?>(null), default);
        place.SavedAddress = "server.test:8787";
        await standing.PairAgainAsync("654321", default);
        Check(place.Connects.SequenceEqual([("server.test:8787", "123", (TailnetRoute?)Route), ("other.test:8787", "123", null), ("server.test:8787", "654321", Route)]),
            string.Join(" ", place.Connects));
        Check(place.Joins.SequenceEqual([("server.test:8787", (TailnetRoute?)Route), ("other.test", null)]));
        Check(await standing.ChangeAddressAsync("new.test") == AddressOutcome.Same && place.Changes.SequenceEqual(["new.test"]));
        // The join page only for an address that can be one.
        standing.OpenJoinPage("server.test:9000");
        standing.OpenJoinPage("   ");
        Check(place.Opened.SequenceEqual([new Uri("https://server.test:9000/?section=join")]));
        standing.Forget();
        standing.OpenServerPage();
        standing.Restart();
        standing.FindAgain();
        Check(place.Forgets == 1 && place.ServerPages == 1 && place.Restarts == 1 && place.Finds == 1);

        // Sign out: only once the question says yes, and the path goes with it.
        place.RouteNow = RemoteServer.RouteTailnet;
        place.Node = new NodeReading(TailnetPhase.Running, null, false, _ => Task.FromResult("direct"));
        place.Reading = new(new ServerView(ServerPage.Connected, "s", false), new RemoteSettings(new Uri("wss://server.test:8787"), Pin, null, Route));
        await standing.ReadAsync();
        await standing.RefreshPathAsync();
        var asked = 0;
        await standing.SignOutAsync(() => { asked++; return Task.FromResult(false); });
        Check(asked == 1 && place.SignOuts.Count == 0 && standing.Path == "direct", "cancelled");
        await standing.SignOutAsync(() => Task.FromResult(true));
        Check(place.SignOuts.SequenceEqual([false]) && standing.Path is null);
        await standing.SignOutAsync(() => throw new InvalidOperationException());
        Check(logs.Contains("tailnet sign out error=InvalidOperationException"));
        // Use another account: signed out to sign in again, path gone.
        await standing.RefreshPathAsync();
        standing.UseAnother();
        Check(place.SignOuts.SequenceEqual([false, true]) && standing.Path is null);
        place.JoinedThroughTailscale = true;
        Check(standing.JoinedThroughTailscale);
    }

#if DEBUG
    // ---- The Debug preview's sample data ----

    private static async Task PreviewAsync()
    {
        var touched = new List<string>();
        var hooks = Untouchable(touched);
        var preview = new PreviewServerPlace(null, hooks) { ApprovalWait = TimeSpan.Zero };
        var standing = new ServerStanding(preview, _ => { });
        Check(await standing.ReadAsync() == new ServerView(ServerPage.NotSetUp, null, false) && standing.Settings is null);
        // Joined once a code that reads as the sample's finish code is typed; any other asks again, and giving up is a mismatch.
        var shown = new List<string>();
        var tries = new List<bool>();
        var typed = new Queue<string?>(["AAA-BBB", "m4r 9te"]);
        var joined = await standing.JoinAsync("anything", shown.Add, (again, _) => { tries.Add(again); return Task.FromResult(typed.Dequeue()); }, default);
        Check(joined.Outcome == JoinOutcome.Connected && shown.SequenceEqual([PreviewServerPlace.ShownCode]) && tries.SequenceEqual([false, true]));
        Check(await standing.ReadAsync() == new ServerView(ServerPage.Connected, PreviewServerPlace.Server, false));
        Check((await standing.JoinAsync("x", _ => { }, (_, _) => Task.FromResult<string?>(null), default)).Outcome == JoinOutcome.FinishMismatch);
        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel();
            var slow = new PreviewServerPlace(null, hooks);
            Check((await new ServerStanding(slow, _ => { }).JoinAsync("x", _ => { }, (_, _) => Task.FromResult<string?>(null), cancel.Token)).Outcome == JoinOutcome.Cancelled
                && slow.Page == ServerPage.NotSetUp);
        }
        // Changing the address and pairing again succeed without reaching anything; forgetting goes back to not set up.
        Check(await standing.ChangeAddressAsync("new.test") == AddressOutcome.Changed);
        Check((await standing.PairAgainAsync("123", default)).Outcome == ConnectOutcome.Connected);
        standing.Forget();
        Check(await standing.ReadAsync() == new ServerView(ServerPage.NotSetUp, null, false));
        // No route, no node, no identity; Tailscale offered and drawn signed out; the Anywhere row offered and hidden for the run only.
        Check(standing.Route is null && preview.Node is null && !preview.HasTailnetIdentity);
        Check(standing.TailnetOffered(new ServerView(ServerPage.NotSetUp, null, false)) && standing.TailnetCardNow() == TailnetCard.Off(false));
        Check(standing.AnywhereOffered(true, true));
        var hiddenBefore = AppPreferences.AnywhereRowHidden;
        standing.HideAnywhere();
        Check(!standing.AnywhereOffered(true, true) && AppPreferences.AnywhereRowHidden == hiddenBefore, "the preview wrote the real preference");
        // Connecting is refused as the sample is, and nothing opens, signs in, signs out, restarts or looks: Untouchable records anything that reaches this PC.
        Check((await standing.ConnectAsync("server.test", "ab", "1", default)).Outcome == ConnectOutcome.NotReached);
        standing.OpenJoinPage("server.test");
        standing.OpenTailnetPage(new Uri("https://login.tailscale.com/a/x"));
        standing.OpenServerPage();
        standing.Restart();
        standing.SignIn();
        standing.FindAgain();
        standing.UseAnother();
        var asked = false;
        await standing.SignOutAsync(() => { asked = true; return Task.FromResult(true); });
        Check(!asked, "the preview asked to sign out");
        Check(touched.SequenceEqual(["log server connect refused reason=sample"]), string.Join(" | ", touched));
        // -ServerState: a client of a server, connected or lost.
        var connected = new ServerStanding(new PreviewServerPlace("connected", hooks), _ => { });
        Check(await connected.ReadAsync() == new ServerView(ServerPage.Joined, PreviewServerPlace.Server, false) && connected.Connection == Up);
        Check(new ServerStanding(new PreviewServerPlace("lost", hooks), _ => { }).Connection == ServerConnectionState.WaitingToRetry);
        // Without one, it is whatever this PC's client says (none in a preview).
        Check(standing.Connection is null);
    }
#endif

    // Everything of this PC's the preview could reach, recorded (a throw could be caught and logged on the way). Its
    // only log line is the sample's refusal.
    private static ServerPlaceHooks Untouchable(List<string> touched) => new()
    {
        Protector = () => { touched.Add("keys"); return new PlainProtector(); },
        Launch = page => { touched.Add("launch " + page); return Task.FromResult(false); },
        OpenServerPage = () => touched.Add("server page"),
        Restart = () => touched.Add("restart"),
        DataRoot = () => { touched.Add("data root"); return Path.GetTempPath(); },
        Dial = (socket, _) => { touched.Add("dial " + socket); return null; },
        DeviceName = () => { touched.Add("device name"); return "pc"; },
        Mode = () => new ProtocolChoice(HostingMode.Sample, []),
        Log = line => touched.Add("log " + line),
    };

    // ---- This PC's own place ----

    private static async Task LiveAsync(string root)
    {
        Directory.CreateDirectory(root);
        var logs = new List<string>();
        var launched = new List<Uri>();
        var launchAnswer = true;
        var dialed = new List<(Uri Socket, TailnetRoute? Route)>();
        var mode = new ProtocolChoice(HostingMode.Sample, []);
        var hooks = new ServerPlaceHooks
        {
            Protector = () => new PlainProtector(),
            DataRoot = () => root,
            Variable = _ => null,
            Mode = () => mode,
            Log = line => { lock (logs) logs.Add(line); },
            DeviceName = () => "Synthetic PC",
            Launch = page => { launched.Add(page); return launchAnswer ? Task.FromResult(true) : Task.FromResult(false); },
            Dial = (socket, route) => { lock (dialed) dialed.Add((socket, route)); return null; },
        };
        var live = new LiveServerPlace(hooks);
        var standing = new ServerStanding(live, hooks.Log);

        // Connect, join, change address, pair again and forget all keep under <root>\Server.
        var keys = live.Keys();
        Check(keys.Binding.Path == Path.Combine(root, "Server", RemoteServer.ServerFile));

        // Nothing saved: not set up, and the settings say so.
        var view = await standing.ReadAsync();
        Check(view.Page == ServerPage.NotSetUp && !view.FromEnvironment && standing.Settings is { Problem: "url" }, view.ToString());
        // A server the environment names is read from it, and the saved one isn't.
        var named = new LiveServerPlace(new ServerPlaceHooks
        {
            Protector = () => throw new InvalidOperationException("the saved server was read"),
            DataRoot = () => root,
            Variable = name => name == RemoteSettings.UrlVariable ? "wss://env.test:8787" : name == RemoteSettings.FingerprintVariable ? Convert.ToHexStringLower(Pin) : null,
        });
        var fromEnvironment = new ServerStanding(named, _ => { });
        var environmentView = await fromEnvironment.ReadAsync();
        Check(environmentView is { FromEnvironment: true, Page: ServerPage.Connected, Server: "env.test:8787" } && fromEnvironment.Settings?.Socket?.Host == "env.test", environmentView.ToString());

        // In the sample (or a preview), connecting and joining are refused before this PC's keys are read or anything
        // is dialed.
        var sampleLogs = new List<string>();
        var sample = new ServerStanding(new LiveServerPlace(new ServerPlaceHooks
        {
            Protector = () => throw new InvalidOperationException("the sample read this PC's keys"),
            DataRoot = () => throw new InvalidOperationException("the sample read this PC's data root"),
            Dial = (_, _) => throw new InvalidOperationException("the sample dialed a server"),
            DeviceName = () => throw new InvalidOperationException("the sample named this PC"),
            Mode = () => new ProtocolChoice(HostingMode.Sample, []),
            Log = sampleLogs.Add,
        }), sampleLogs.Add);
        Check((await sample.ConnectAsync("server.test", "ab", "1", default)).Outcome == ConnectOutcome.NotReached
            && (await sample.JoinAsync("server.test", _ => { }, (_, _) => Task.FromResult<string?>(null), default)).Outcome == JoinOutcome.NotReached);
        Check(sampleLogs.SequenceEqual(["server connect refused reason=sample", "server join refused reason=sample"]), string.Join(" | ", sampleLogs));
        Check((await standing.ConnectAsync("server.test", "ab", "1", default)).Outcome == ConnectOutcome.NotReached && dialed.Count == 0);

        // A copy with a server of its own: connect and join dial the server over its routes, the pasted Tailscale route
        // among them, against a socket that answers nothing (closed at once), so neither gets further.
        mode = new ProtocolChoice(HostingMode.Local, [], OwnServer: true);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop = new CancellationTokenSource();
        var answering = Task.Run(async () =>
        {
            try { while (true) (await listener.AcceptTcpClientAsync(stop.Token)).Dispose(); }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        });
        var address = $"127.0.0.1:{port}";
        standing.Pasted(new PastedServer(address, Convert.ToHexStringLower(Pin), "123456", Route));
        using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
        {
            var connected = await standing.ConnectAsync(address, Convert.ToHexStringLower(Pin), "123456", limit.Token);
            Check(connected.Outcome != ConnectOutcome.Connected, connected.Outcome.ToString());
            var joined = await standing.JoinAsync(address, _ => { }, (_, _) => Task.FromResult<string?>(null), limit.Token);
            Check(joined.Outcome == JoinOutcome.NotReached, joined.Outcome.ToString());
        }
        Check(dialed.Count >= 2 && dialed.All(call => call.Socket.Port == port && call.Route == Route), string.Join(" ", dialed));
        // The routes the join went over were none of Tailscale's.
        Check(!standing.JoinedThroughTailscale);
        // Changing the saved server's address tries the typed one over its routes too, but never with the saved
        // Tailscale route, which would answer as the server whatever was typed.
        await keys.Store.StoreAsync(new SavedServer(new Uri("wss://server.test:8787"), Pin, Route));
        await keys.Token.StoreAsync(Enumerable.Repeat((byte)7, ClientToken.Length).ToArray());
        dialed.Clear();
        Check(await standing.ChangeAddressAsync(address) == AddressOutcome.NotReached);
        Check(dialed.Count == 1 && dialed[0].Socket.Port == port && dialed[0].Route is null, string.Join(" ", dialed));
        standing.Forget();
        stop.Cancel();
        listener.Stop();
        await answering;

        // Nothing saved: changing the address says so, and pairing again connects to no address.
        Check(await standing.ChangeAddressAsync("server.test") == AddressOutcome.NotSaved);
        Check((await standing.PairAgainAsync("123456", default)).Outcome == ConnectOutcome.BadAddress);
        standing.Forget();
        Check(logs.Contains("server setup forgotten"));

        // Pages open in this PC's browser, said in the log, whether Windows took them or not.
        standing.OpenJoinPage("server.test:9000");
        standing.OpenTailnetPage(new Uri("https://login.tailscale.com/a/x"));
        launchAnswer = false;
        standing.OpenJoinPage("server.test:9000");
        hooks = new ServerPlaceHooks { Protector = () => new PlainProtector(), DataRoot = () => root, Log = line => { lock (logs) logs.Add(line); }, Launch = _ => throw new IOException() };
        new LiveServerPlace(hooks).OpenTailnetPage(new Uri("https://login.tailscale.com/a/x"));
        Check(launched.SequenceEqual([new Uri("https://server.test:9000/?section=join"), new Uri("https://login.tailscale.com/a/x"), new Uri("https://server.test:9000/?section=join")]));
        Check(logs.Contains("server page open outcome=join") && logs.Contains("tailnet page open outcome=opened") && logs.Contains("server page open outcome=join_refused")
            && logs.Contains("tailnet page open error=IOException"), string.Join(" | ", logs));
        // The server page and the restart are the window's.
        var opened = 0;
        var restarted = 0;
        var windowHooks = new LiveServerPlace(new ServerPlaceHooks { Protector = () => new PlainProtector(), OpenServerPage = () => opened++, Restart = () => restarted++ });
        windowHooks.OpenServerPage();
        windowHooks.Restart();
        Check(opened == 1 && restarted == 1);
        // Sign out asks the question.
        Check(await live.ConfirmSignOutAsync(() => Task.FromResult(true)) && !await live.ConfirmSignOutAsync(() => Task.FromResult(false)));
    }

    // ---- Stand-ins ----

    private sealed class FakePlace : IServerPlace
    {
        public ProtocolChoice Mode { get; set; } = new(HostingMode.Local, [], OwnServer: true);
        public ServerReading Reading { get; set; } = new(new ServerView(ServerPage.NotSetUp, null, false), null);
        public ServerConnectionState? ConnectionNow { get; set; }
        public string? RouteNow { get; set; }
        public bool JoinedThroughTailscale { get; set; }
        public bool TailnetAllowed { get; set; } = true;
        public NodeReading? Node { get; set; }
        public bool HasTailnetIdentity { get; set; }
        public TailnetFind Finding { get; set; }
        public string? FoundName { get; set; }
        public string? ServerAccount { get; set; }
        public bool SignInAsked { get; set; }
        public TailnetRoute? Found { get; set; }
        public bool AnywhereHidden { get; private set; }
        public string? SavedAddress { get; set; }
        public int Followers { get; private set; }
        public List<Uri> Opened { get; } = [];
        public List<(string Address, string Code, TailnetRoute? Route)> Connects { get; } = [];
        public List<(string Address, TailnetRoute? Route)> Joins { get; } = [];
        public List<string> Changes { get; } = [];
        public List<bool> SignOuts { get; } = [];
        public int SignIns, Forgets, ServerPages, Restarts, Finds;
        private Action? changed;

        public Task<ServerReading> ReadAsync() => Task.FromResult(Reading);
        public ServerConnectionState? Connection => ConnectionNow;
        public string? Route => RouteNow;
        public TailnetRoute? FoundRoute(byte[]? pin) => pin is null ? null : Found;
        public event Action? TailnetChanged { add { changed += value; Followers++; } remove { changed -= value; Followers--; } }
        public void RaiseTailnet() => changed?.Invoke();
        public void HideAnywhere() => AnywhereHidden = true;
        public Task<ConnectResult> ConnectAsync(string address, string fingerprint, string code, TailnetRoute? tailnet, CancellationToken cancellationToken)
        {
            Connects.Add((address, code, tailnet));
            return Task.FromResult(new ConnectResult(ConnectOutcome.NotReached));
        }
        public Task<JoinResult> JoinAsync(string address, Action<string> showCode, Func<bool, CancellationToken, Task<string?>> finishCode, TailnetRoute? tailnet,
            CancellationToken cancellationToken)
        {
            Joins.Add((address, tailnet));
            return Task.FromResult(new JoinResult(JoinOutcome.NotReached));
        }
        public Task<AddressOutcome> ChangeAddressAsync(string typed)
        {
            Changes.Add(typed);
            return Task.FromResult(AddressOutcome.Same);
        }
        public Task<ConnectResult> PairAgainAsync(string typed, CancellationToken cancellationToken, Func<string, string, string, CancellationToken, Task<ConnectResult>> connect) =>
            connect(SavedAddress ?? "", "ab", typed, cancellationToken);
        public void Forget() => Forgets++;
        public void OpenServerPage() => ServerPages++;
        public void Restart() => Restarts++;
        public void OpenJoinPage(Uri page) => Opened.Add(page);
        public void OpenTailnetPage(Uri page) => Opened.Add(page);
        public void SignInTailnet() { SignIns++; SignInAsked = true; }
        public Task<bool> ConfirmSignOutAsync(Func<Task<bool>> ask) => ask();
        public Task SignOutTailnetAsync(bool again) { SignOuts.Add(again); SignInAsked = again; return Task.CompletedTask; }
        public void FindAgain() => Finds++;
    }

    private sealed class PlainProtector : IStateProtector
    {
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value.ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.ToArray());
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerStandingChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
