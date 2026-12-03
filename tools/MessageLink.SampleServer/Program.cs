using MessageLink.SampleServer;

// messages-sample-server: a Message Link Server over made-up people, for building the Android client without anybody's real
// conversations. Arguments: --port <n> (8790), --bind <address> (127.0.0.1; the emulator reaches it as 10.0.2.2), --data <folder> (kept between runs so a
// joined phone stays joined), --ask (approve each request to join on the server's page, https://<address>:<port>/, password "sample-server", instead of at once),
// --list-wait <ms> (each page of the conversation list waits so long first, as a real server waits on Google Messages: 3600 to time how the phone opens),
// --send-wait <ms> (each send waits so long before it is taken, as a Messenger helper's upload does: to time how a send feels on the phone),
// --refuse-sends (each text is refused as a service refuses one: to check how a client says so),
// --latency <ms> (every round trip to the server takes so much longer, as over a slow tailnet path: the phone's own waits on the server show),
// --album-missing <index> (withhold that zero-based photo's copy but name it in the receipt, to check a client whose album never arrives whole),
// --scale <conversations> and --history <messages> (made-up conversations up to that many in all, listed 50 a page, and one more, "Long thread", that long:
// 2000 and 1000 to measure a client as a large real list would load it), --sync-fails (every chats.sync is refused, as a list the server could not
// read whole is, while chats.list answers: how the phone falls back), --sync-transfers <n> (paged syncs held at once, 8; 0 holds none, so each page
// after a sync's first says restart), --list-previews (each Messenger row's preview is a message of its own, under another id and a moment after the
// newest, as the real Messenger backend makes it from the thread's snippet).
// --no-history (no whole history: every page read from the made-up people as a server before protocol 24 did).
// --no-hermes (no made-up Hermes, protocol 31: its two profiles, answered in this process with nothing reaching a network, and the repeat seeded in them).
// --page (the server's page drawn as one in use is, with four accounts, two devices, a tailnet and backups, none of them real; implies --ask).
// While it runs, a line "<who> <words>" makes the first conversation whose title starts with <who> send <words>, as a new message arriving;
// "<who> /missed" and "<who> /voicemail [transcript]" a missed call or a voicemail.

string Option(string name, string fallback)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
}

var data = Option("--data", Path.Combine(Path.GetTempPath(), "messages-sample-server"));
var scaled = int.Parse(Option("--scale", "0"));
var history = int.Parse(Option("--history", "0"));
var bind = Option("--bind", "127.0.0.1");
var port = int.Parse(Option("--port", SampleHostOptions.DefaultPort.ToString()));
// --latency: a slow network in front (SampleLatency) takes the address; the server takes any free loopback port (also when the requested port is 65535).
var latency = int.Parse(Option("--latency", "0"));
var options = new SampleHostOptions(data, latency > 0 ? "127.0.0.1" : bind, latency > 0 ? 0 : port,
    AutoApprove: !args.Contains("--ask") && !args.Contains("--page"), Page: args.Contains("--page"), SyncFails: args.Contains("--sync-fails"), ListPreviews: args.Contains("--list-previews"), MultipleAccounts: args.Contains("--multiple-accounts"), NoHistory: args.Contains("--no-history"), NoHermes: args.Contains("--no-hermes"),
    SyncTransfers: int.Parse(Option("--sync-transfers", MessageLink.Protocol.ConversationSync.MaxTransfers.ToString(System.Globalization.CultureInfo.InvariantCulture)), System.Globalization.CultureInfo.InvariantCulture),
    Pace: SampleProvider.Pace.Human with
    {
        List = TimeSpan.FromMilliseconds(int.Parse(Option("--list-wait", "0"))), Send = TimeSpan.FromMilliseconds(int.Parse(Option("--send-wait", "0"))),
        MissingAlbumCopy = int.Parse(Option("--album-missing", "-1")), RefuseSends = args.Contains("--refuse-sends"),
    },
    Log: line => Console.WriteLine($"{DateTimeOffset.Now:HH:mm:ss.fff} {line}"), Say: line => Console.WriteLine(">> " + line),
    Scale: scaled > 0 || history > 0 ? new SampleScale(scaled, history) : null);
await using var host = await SampleHost.StartAsync(options);
await using var slow = latency > 0
    ? SampleLatency.Start(new System.Net.IPEndPoint(System.Net.IPAddress.Parse(bind), port), new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, host.Port), TimeSpan.FromMilliseconds(latency))
    : null;
Console.WriteLine($">> Message Link sample server on wss://{bind}:{slow?.Port ?? host.Port} (data {data})" + (latency > 0 ? $", every round trip {latency} ms late" : ""));
Console.WriteLine($">> Certificate fingerprint {host.Fingerprint}");
if (options.Scale is { } scale) Console.WriteLine($">> Grown to {host.World.Count} conversations, a history of {scale.History}");
Console.WriteLine(">> Ask to join from the phone; type \"<name or conversation id> <words>\" here to make someone write. Ctrl+C stops.");

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
_ = Task.Run(() =>
{
    while (!stop.IsCancellationRequested && Console.ReadLine() is { } line)
    {
        // Add to contacts as a PC would ask it (protocol 29), for the phone's Save contacts from your PC: /contact <first> <last> <number>, /addnumber <contact> <number>,
        // /photo <number> (a small made-up picture), /nophoto <number>, /contactsearch <words>. Each prints where it stands, and /contactresults what became of them.
        if (line.StartsWith("/contact", StringComparison.Ordinal) || line.StartsWith("/addnumber", StringComparison.Ordinal) || line.StartsWith("/photo", StringComparison.Ordinal)
            || line.StartsWith("/nophoto", StringComparison.Ordinal))
        {
            var command = line;
            _ = Task.Run(() => SampleContacts.RunAsync(host, command, text => Console.WriteLine(">> " + text)));
            continue;
        }
        var space = line.IndexOf(' ');
        if (space <= 0) continue;
        var who = line[..space];
        // A conversation's id picks one of two that share a name, as a merge's members do (instagram:sample:chat:maya).
        var chat = host.World.Summaries().FirstOrDefault(c => c.Id == who) ??
            host.World.Summaries().FirstOrDefault(c => c.Title.StartsWith(who, StringComparison.OrdinalIgnoreCase));
        if (chat is null) { Console.WriteLine($">> Nobody called {who}."); continue; }
        // "<who> /missed" and "<who> /voicemail [transcript]" make a call record arrive instead (each has its own notification category on a phone).
        var words = line[(space + 1)..];
        var call = words.StartsWith("/missed", StringComparison.Ordinal) ? "missed" : words.StartsWith("/voicemail", StringComparison.Ordinal) ? "voicemail" : null;
        host.Provider.Arrive(chat.Id, call is null ? words : words[(call.Length + 1)..].Trim(), call);
    }
});
try { await Task.Delay(Timeout.Infinite, stop.Token); }
catch (OperationCanceledException) { }
