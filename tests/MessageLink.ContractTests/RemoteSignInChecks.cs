using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using MessageLink.Server.Linux;

// A Google sign-in made in the server's own browser, the server's half: the browser's start (a loopback DevTools port,
// no pipe, nothing added that hides or changes what it is), the port file, DevTools over a WebSocket, the translation
// of a person's input, and the whole sign-in as a state machine against FakeChromium (frames, input, completion,
// cookies read, profile kept and nothing seeded, pairing, cancel, timeouts, one at a time, owners, crashes). Every
// page, cookie and keystroke is synthetic and nothing reaches a network or a real browser. The protocol and privacy
// halves are in RemoteSignInProtocolChecks.
internal static class RemoteSignInChecks
{
    internal const string Config = "https://messages.google.com/web/config";
    private const string Signin = "https://accounts.google.com/signin/v2/identifier";

    public static async Task RunAsync()
    {
        Arguments();
        await DevToolsPortAsync();
        Exposure();
        await WebSocketAsync();
        Translation();
        await HappyPathAsync();
        await PageRulesAsync();
        await AttachedTargetsAsync();
        await EndingsAsync();
        await TimeoutsAsync();
        await OneAtATimeAsync();
    }

    internal static IEnumerable<(Type Type, object Value)> Samples()
    {
        yield return (typeof(RemoteSignInInputParams), new RemoteSignInInputParams([
            new RemoteSignInInput(RemoteSignIn.Mouse, "mouseWheel", 12.5, 30.25, "left", 1, 2, 4, -120, 8, "Enter", "é 😀 x", 640, 480),
            new RemoteSignInInput(RemoteSignIn.Text, Text: "sample") ]));
        yield return (typeof(RemoteSignInInput), new RemoteSignInInput(RemoteSignIn.Key, "keyDown", 1, 2, "none", 0, 0, 0, 0, 2, "a", "t", 0, 0));
        yield return (typeof(RemoteSignInFrame), new RemoteSignInFrame("QUJD", 1280, 700));
        yield return (typeof(RemoteSignInResult), new RemoteSignInResult(12, RemoteSignInEncryption.On));
    }

    // ---- Helpers ----

    internal static async Task<Exception?> Catch(Func<Task> call)
    {
        try { await call(); return null; }
        catch (Exception failure) { return failure; }
    }

    // The pages the fake browser knows. Everything else is unreachable, as an address the fake has no page for.
    internal static FakePage? Pages(string url)
    {
        if (url == Config) return new FakePage(Sets: Jar());
        if (url == GoogleSignInRules.LoginUrl || Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Host.EndsWith(".google.com", StringComparison.Ordinal) || uri.Host == "accounts.youtube.com")) return new FakePage();
        return null;
    }

    internal static FakeCookie[] Jar(bool complete = true)
    {
        var expires = DateTimeOffset.UtcNow.AddDays(365).ToUnixTimeSeconds();
        var jar = new List<FakeCookie>
        {
            new("SID", "sid-synthetic", ".google.com", expires), new("HSID", "hsid-synthetic", ".google.com", expires), new("SSID", "ssid-synthetic", ".google.com", expires),
            new("APISID", "apisid-synthetic", ".google.com", expires), new("SAPISID", "sapisid-synthetic", ".google.com", expires),
            new("OSID", "osid-synthetic", "messages.google.com", expires), new("__Secure-1PSIDTS", "ts-synthetic", ".google.com", expires),
            new("__Secure-1PSIDRTS", "rts-synthetic", ".google.com", expires), new("NID", "nid-synthetic", ".google.com", expires),
        };
        return complete ? [.. jar] : [jar[0]];
    }

    internal sealed class RecordingOutput : IRemoteSignInOutput
    {
        private readonly object gate = new();
        private readonly List<string> events = [];
        public List<RemoteSignInFrame> Frames { get; } = [];
        public int SignedInCount { get; private set; }
        public void Frame(RemoteSignInFrame frame) { lock (gate) { Frames.Add(frame); events.Add("frame"); } }
        public void SignedIn() { lock (gate) { SignedInCount++; events.Add("signedIn"); } }
        public string Order { get { lock (gate) return string.Join(",", events); } }
        public int FrameCount { get { lock (gate) return Frames.Count; } }
    }

    internal sealed class Emoji : IProgress<string>
    {
        public List<string> Reports { get; } = [];
        public void Report(string value) { lock (Reports) Reports.Add(value); }
    }

    // The backend's own account as the sign-in pairs through it: it records what it was handed and reports an emoji,
    // and can refuse or wait.
    internal sealed class PairingAccount : IGoogleMessagesAccount
    {
        public List<(Dictionary<string, string> Cookies, bool AsNewDevice)> SignIns { get; } = [];
        public bool Refuse;
        public TaskCompletionSource? Hold;
        public GoogleMessagesAccountState State { get; } = new(false, false, false, false, null, null, false);
        public event EventHandler? Changed { add { } remove { } }
        public event EventHandler? SimsChanged { add { } remove { } }
        public event EventHandler? DefaultSmsAppChanged { add { } remove { } }
        public event EventHandler<bool>? RenumberedChanged { add { } remove { } }
        public async Task SignInAsync(IReadOnlyDictionary<string, string> cookies, IProgress<string> pairingEmoji, CancellationToken cancellationToken, bool asNewDevice = false)
        {
            lock (SignIns) SignIns.Add((new Dictionary<string, string>(cookies, StringComparer.Ordinal), asNewDevice));
            pairingEmoji.Report("🙂");
            if (Hold is { } hold) await hold.Task.WaitAsync(cancellationToken);
            if (Refuse) throw new BackendException(BackendFailure.AuthenticationRequired, $"refused");
        }
        public GoogleSimChip? SimFor(string? chatId) => null;
        public Task SetHistoryIndexingAsync(bool enabled, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task LoadRenumberedAsync() => Task.CompletedTask;
        public void WarmArchive() { }
        public IReadOnlyList<ChatSummary> KnownConversations => [];
        public Task<IReadOnlyList<GoogleKnownChat>> KnownChatsForResetAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GoogleKnownChat>>([]);
        public Task<IReadOnlyList<string>> AvatarCacheKeysAsync(IReadOnlyList<string> nativeIds, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task ForgetAvatarsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ResetLocalAsync(string profile) => Task.CompletedTask;
    }

    internal sealed class Rig : IDisposable
    {
        public List<string> Lines { get; } = [];
        public FakeChromium Fake { get; }
        public ChromiumGoogleBrowser Browser { get; }
        public PairingAccount Account { get; } = new();
        public RemoteGoogleSignIn Service { get; }
        public RecordingOutput Output { get; } = new();
        public Emoji Emoji { get; } = new();
        public object Owner { get; } = new();

        public Rig(Func<string, FakePage?>? pages = null, TimeSpan? idle = null, TimeSpan? total = null, TimeSpan? close = null)
        {
            Fake = new FakeChromium(pages ?? Pages);
            Browser = new ChromiumGoogleBrowser(Fake, Write) { QueueBudget = TimeSpan.FromMilliseconds(400), CloseBudget = TimeSpan.FromMilliseconds(500) };
            Service = new RemoteGoogleSignIn(Fake, Browser, Account, Write)
            {
                FrameInterval = TimeSpan.FromMilliseconds(5), CloseBudget = close ?? TimeSpan.FromMilliseconds(500), RejectedGrace = TimeSpan.FromMilliseconds(250),
                GateWait = TimeSpan.FromMilliseconds(300), IdleLimit = idle ?? TimeSpan.FromMinutes(10), TotalLimit = total ?? TimeSpan.FromMinutes(20),
            };
        }

        public void Write(string line) { lock (Lines) Lines.Add(line); }
        public string[] AllLines { get { lock (Lines) return [.. Lines]; } }
        public string Profile => Path.GetFileName(Fake.SignInProfiles.Last());

        public Task StartAsync(out Task run, bool asNewDevice = true, CancellationToken cancellationToken = default)
        {
            run = Service.SignInAsync(new RemoteSignInRequest(Owner, "op-1", asNewDevice, 0, 0), Output, Emoji, cancellationToken);
            return Task.CompletedTask;
        }

        public Task BrowserReadyAsync() => Until(() => Fake.Commands.Contains("Page.startScreencast") && Fake.Commands.Contains("Page.navigate"), "the browser to open the sign-in");

        public void Dispose() { }
    }

    private static bool Kept(string id) => GoogleSignInProfile.TryOpen(id, out _, GoogleSignInProfile.MessagesService);

    // A kept profile and pointer from before, which a sign-in replaces; and the cleanup of whatever a check leaves.
    private static async Task<string> WithPreviousProfileAsync()
    {
        var previous = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.MessagesService);
        await GoogleMessagesBrowserProfile.KeepAsync(new GoogleSignInResult(new Dictionary<string, string>(), previous));
        return previous.Id;
    }

    internal static async Task CleanUpAsync()
    {
        if (GoogleMessagesBrowserProfile.Id is { } left) await GoogleSignInProfile.DeleteAsync(left, GoogleSignInProfile.MessagesService);
        var pointer = AppPaths.Combine("GoogleMessages", "browser-profile");
        if (File.Exists(pointer)) File.Delete(pointer);
    }

    // ---- The browser's start ----

    private static void Arguments()
    {
        var folder = Path.Combine(Path.GetTempPath(), "profile");
        var port = ChromiumLauncher.Arguments(folder, noSandbox: true, headed: true, devToolsPort: true);
        var pipe = ChromiumLauncher.Arguments(folder, noSandbox: true, headed: true);
        // DevTools on a loopback port the browser picks, and no pipe: only the pipe marks the page as driven.
        Check(port.Contains("--remote-debugging-port=0") && port.Contains("--remote-debugging-address=127.0.0.1") && !port.Contains("--remote-debugging-pipe"));
        Check(port.ToList().IndexOf("--remote-debugging-address=127.0.0.1") < port.ToList().IndexOf("--remote-debugging-port=0"));
        // Headed on the virtual display, the same profile, the sandbox as asked, X11 named.
        Check(port.Contains("--user-data-dir=" + folder) && port.Contains("--no-sandbox") && port.Contains("--ozone-platform=x11") && port[^1] == "about:blank"
            && !port.Any(argument => argument.StartsWith("--headless", StringComparison.Ordinal)));
        // Nothing is added that changes who the browser says it is or hides that it is driven; nothing else differs
        // from the headed renewal's list.
        foreach (var word in new[] { "--enable-automation", "--user-agent", "--disable-blink-features", "--headless", "--disable-features", "--display", "--remote-allow-origins", "--incognito", "--kiosk" })
            Check(!port.Any(argument => argument.StartsWith(word, StringComparison.Ordinal)), "the sign-in browser is started with " + word);
        Check(port.Where(argument => !argument.StartsWith("--remote-debugging", StringComparison.Ordinal)).SequenceEqual(pipe.Where(argument => !argument.StartsWith("--remote-debugging", StringComparison.Ordinal))),
            "the sign-in's list differs from the headed renewal's beyond DevTools");
        // The renewal's own list is unchanged: still the pipe, still no port.
        var renewal = ChromiumLauncher.Arguments(folder, noSandbox: false);
        Check(renewal.Contains("--remote-debugging-pipe") && !renewal.Any(argument => argument.StartsWith("--remote-debugging-port", StringComparison.Ordinal)
            || argument.StartsWith("--remote-debugging-address", StringComparison.Ordinal)));

        // The sign-in's shell: its own session and process group like the headed renewal's, the standard streams away,
        // no DevTools descriptors, the same Xvfb with no TCP listener.
        var shell = ChromiumLauncher.SignInShell;
        var script = ChromiumLauncher.SignInScript;
        Check(shell.StartsWith("exec setsid /bin/sh -c '", StringComparison.Ordinal) && shell.EndsWith("' \"$0\" \"$@\"", StringComparison.Ordinal) && !script.Contains('\''));
        var lines = script.TrimEnd('\n').Split('\n');
        Check(lines[0] == "exec 0</dev/null 1>/dev/null 2>/dev/null" && !script.Contains("3<&0", StringComparison.Ordinal) && !script.Contains("4>&1", StringComparison.Ordinal), lines[0]);
        var headedLines = ChromiumLauncher.HeadedScript.TrimEnd('\n').Split('\n');
        // The display is the headed renewal's with three differences: it is closed to every client without its key (no
        // TCP, no local/abstract socket, a cookie file), it must have its socket file, and the cookie file is removed
        // at the end.
        var xvfb = lines.Single(line => line.StartsWith("Xvfb ", StringComparison.Ordinal));
        Check(xvfb.StartsWith("Xvfb -displayfd 5 -nolisten tcp -nolisten local -auth ./.xauth -screen 0 1280x800x24 ", StringComparison.Ordinal) && xvfb.Contains(" 3<&- 4<&- 5>", StringComparison.Ordinal), xvfb);
        Check(lines.Contains("[ -S \"/tmp/.X11-unix/X$number\" ] || { kill \"$xvfb\" 2>/dev/null; exit 72; }") && lines.Contains("rm -f ./.xauth")
            && Array.IndexOf(lines, "[ -S \"/tmp/.X11-unix/X$number\" ] || { kill \"$xvfb\" 2>/dev/null; exit 72; }") < Array.IndexOf(lines, "DISPLAY=\":$number\" \"$0\" \"$@\""));
        Check(lines.Skip(1).SequenceEqual(headedLines.Skip(1)), "the display and the browser are not the headed renewal's");
        Check(!script.Contains("-listen", StringComparison.Ordinal) && !script.Contains(" -ac", StringComparison.Ordinal) && !script.Contains("xhost", StringComparison.Ordinal) && !script.Contains("DISPLAY=\":1", StringComparison.Ordinal));
        // The headed renewal's display is the same (only its first line, the pipe's descriptors, differs).
        Check(ChromiumLauncher.HeadedScript.Contains("-auth ./.xauth", StringComparison.Ordinal) && ChromiumLauncher.HeadedScript.Contains("-nolisten local", StringComparison.Ordinal));
        // The renewal's headed script still opens the pipe's descriptors.
        Check(ChromiumLauncher.HeadedScript.StartsWith("exec 3<&0 4>&1 0</dev/null 1>/dev/null 2>/dev/null\n", StringComparison.Ordinal));
        // The server's launcher is the one that starts both, and only the headed host offers the sign-in.
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.Server.Linux", "GoogleBrowser", "LinuxGoogle.cs"));
        Check(source.Contains("options.ChromiumHeaded && NetworkAllowsSignIn(options, interfaces, log) ? launcher : null;", StringComparison.Ordinal));
        Console.WriteLine("PASS The Linux sign-in browser is started headed on a display of its own with DevTools on a loopback port the browser picks and no pipe, with nothing added that hides or changes what it is, and the renewal's pipe form is unchanged");
    }

    private static async Task DevToolsPortAsync()
    {
        Check(DevToolsActivePort.Parse("9222\n/devtools/browser/0a1b2c3d-4e5f-6789-abcd-ef0123456789\n") is (9222, "/devtools/browser/0a1b2c3d-4e5f-6789-abcd-ef0123456789"));
        Check(DevToolsActivePort.Parse("9222\r\n/devtools/browser/abc\r\n") is (9222, "/devtools/browser/abc"));
        foreach (var bad in new[] { null, "", "9222", "9222\n", "9222\n/other/path", "0\n/devtools/browser/a", "65536\n/devtools/browser/a", "-1\n/devtools/browser/a", "abc\n/devtools/browser/a",
            "9222\n/devtools/browser/a/b", "9222\n/devtools/browser/../x", "9222\nhttp://evil/devtools/browser/a", "9222\n/devtools/browser/" + new string('a', 65), "1e3\n/devtools/browser/a" })
            Check(DevToolsActivePort.Parse(bad) is null, "accepted " + (bad ?? "null"));

        var folder = Path.Combine(Path.GetTempPath(), "devtools-port-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            // The file appears after the wait began, half-written first.
            var never = new TaskCompletionSource().Task;
            var waiting = DevToolsActivePort.WaitAsync(folder, never, TimeSpan.FromSeconds(10), CancellationToken.None);
            // Fixed: the wait polls the folder on its own and gives no signal that it has looked once.
            await Task.Delay(100);
            await File.WriteAllTextAsync(Path.Combine(folder, DevToolsActivePort.FileName), "4321\n");
            // Fixed: the same; a wait that read the half-written file would end, and only a pause shows it did not.
            await Task.Delay(150);
            Check(!waiting.IsCompleted, "read a file that was not all there");
            await File.WriteAllTextAsync(Path.Combine(folder, DevToolsActivePort.FileName), "4321\n/devtools/browser/abc-123\n");
            Check(await Within(waiting) is (4321, "/devtools/browser/abc-123"));
            // The browser exits first, the budget runs out, the caller cancels: each a failure.
            File.Delete(Path.Combine(folder, DevToolsActivePort.FileName));
            Check(await Catch(() => DevToolsActivePort.WaitAsync(folder, Task.CompletedTask, TimeSpan.FromSeconds(5), CancellationToken.None)) is IOException);
            Check(await Catch(() => DevToolsActivePort.WaitAsync(folder, never, TimeSpan.FromMilliseconds(150), CancellationToken.None)) is TimeoutException);
            using var cancel = new CancellationTokenSource(100);
            Check(await Catch(() => DevToolsActivePort.WaitAsync(folder, never, TimeSpan.FromSeconds(5), cancel.Token)) is OperationCanceledException);
        }
        finally { Directory.Delete(folder, true); }
        Console.WriteLine("PASS The browser's port file is read only when it holds a valid loopback port and a /devtools/browser/<id> path; waiting for it ends when the browser exits, at its budget, or when cancelled");
    }

    // The display's key, the server's own network, and what is scrubbed from a kept profile.
    private static void Exposure()
    {
        var cookie = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var entry = XAuthority.Entry(cookie);
        Check(entry.Length == 44 && entry[..8].SequenceEqual(new byte[] { 0xFF, 0xFF, 0, 0, 0, 0, 0, 18 }) && Encoding.ASCII.GetString(entry, 8, 18) == "MIT-MAGIC-COOKIE-1"
            && entry[26] == 0 && entry[27] == 16 && entry[28..].SequenceEqual(cookie), Convert.ToHexString(entry));
        var folder = Path.Combine(Path.GetTempPath(), "xauth-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var first = Path.Combine(folder, ".xauth");
            var second = Path.Combine(folder, ".xauth2");
            XAuthority.Write(first);
            XAuthority.Write(second);
            var one = File.ReadAllBytes(first);
            Check(one.Length == 44 && !one[28..].SequenceEqual(File.ReadAllBytes(second)[28..]) && !one[28..].All(value => value == 0), "the key is not new for each run");
            if (!OperatingSystem.IsWindows()) Check(File.GetUnixFileMode(first) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "the key file is readable by others");
            XAuthority.Delete(first);
            XAuthority.Delete(first);
            Check(!File.Exists(first));

            // A kept profile loses what the browser saved of the page (a saved session holds typed text) and keeps what
            // a renewal loads.
            var profile = Path.Combine(folder, "profile");
            Directory.CreateDirectory(Path.Combine(profile, "Default", "Sessions"));
            Directory.CreateDirectory(Path.Combine(profile, "Default", "Network"));
            foreach (var name in new[] { "Sessions/Session_1", "History", "History-journal", "Web Data", "Login Data", "Login Data For Account", "Top Sites", "Visited Links", "Favicons", "Network Action Predictor" })
                File.WriteAllText(Path.Combine(profile, "Default", name), "typed-synthetic");
            foreach (var name in new[] { "Network/Cookies", "Preferences", "Cookies" }) File.WriteAllText(Path.Combine(profile, "Default", name), "kept");
            File.WriteAllText(Path.Combine(profile, "Local State"), "kept");
            ProfileScrub.Run(profile);
            Check(Directory.EnumerateFiles(profile, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(profile, file).Replace('\\', '/')).Order(StringComparer.Ordinal)
                .SequenceEqual(new[] { "Default/Cookies", "Default/Network/Cookies", "Default/Preferences", "Local State" }), "the scrub removed or kept the wrong files");
            ProfileScrub.Run(Path.Combine(folder, "nothing"));
        }
        finally { Directory.Delete(folder, true); }

        // The host's own network namespace: the interfaces of a container on a bridge are lo and eth0; the host's have
        // the runtime's bridges and pairs.
        Check(!HostNetwork.Looks(["lo", "eth0"]) && !HostNetwork.Looks([]) && HostNetwork.Looks(["lo", "eth0", "docker0"]) && HostNetwork.Looks(["lo", "br0", "eth0"]) && HostNetwork.Looks(["lo", "veth1a2b"])
            && HostNetwork.Looks(["br-0123abcd"]) && HostNetwork.Looks(["virbr0"]));
        var lines = new List<string>();
        var headed = LinuxServerOptions.Parse([], name => name switch { "MESSAGES_GOOGLE" => "1", "MESSAGES_CHROMIUM_HEADED" => "1", "MESSAGES_NETWORK_ISOLATED" => "1", _ => null });
        var launcher = new FakeChromium(_ => null);
        Check(ReferenceEquals(LinuxGoogle.OfferSignIn(headed, launcher, () => ["lo", "eth0"], lines.Add), launcher) && lines.Count == 0, "a container on a bridge was refused");
        Check(LinuxGoogle.OfferSignIn(headed, launcher, () => ["lo", "eth0", "docker0", "br0"], lines.Add) is null && lines.SequenceEqual(["server google remote_signin refused reason=host_network"]), string.Join(" | ", lines));
        lines.Clear();
        var allowed = LinuxServerOptions.Parse([], name => name switch { "MESSAGES_GOOGLE" => "1", "MESSAGES_CHROMIUM_HEADED" => "1", "MESSAGES_REMOTE_SIGNIN_HOST_NETWORK" => "1", _ => null });
        Check(allowed.RemoteSignInOnHostNetwork && !headed.RemoteSignInOnHostNetwork && ReferenceEquals(LinuxGoogle.OfferSignIn(allowed, launcher, () => ["docker0"], lines.Add), launcher) && lines.Count == 0);
        Check(!LinuxServerOptions.Parse([], name => name == "MESSAGES_REMOTE_SIGNIN_HOST_NETWORK" ? "true" : null).RemoteSignInOnHostNetwork);
        // Not headed: no sign-in at all, and nothing said.
        Check(LinuxGoogle.OfferSignIn(headed with { ChromiumHeaded = false }, launcher, () => ["docker0"], lines.Add) is null && lines.Count == 0);
        // The path of the DevTools socket is no secret, and the launcher's comments don't say it is.
        var root = RepositoryRoot();
        var launcherSource = File.ReadAllText(Path.Combine(root, "src", "MessageLink.Server.Linux", "GoogleBrowser", "ChromiumLauncher.cs"));
        Check(launcherSource.Contains("no secret", StringComparison.Ordinal) && !launcherSource.Contains("names a random id. No Origin", StringComparison.Ordinal)
            && launcherSource.Contains("start.Environment[\"XAUTHORITY\"] = xauthority;", StringComparison.Ordinal));
        Console.WriteLine("PASS The sign-in's display is closed to clients without its key (no TCP or local socket, a fresh cookie file only this account can read, removed at the end, and the run ends if the socket file is missing), is refused on the host's own network namespace unless the owner opts in, and a kept profile loses the browser's saved session and history stores but keeps its cookies");
    }

    // DevTools over a real WebSocket on 127.0.0.1: the connection a sign-in browser is driven through, against a
    // stand-in DevTools server.
    private static async Task WebSocketAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            await using var stream = client.GetStream();
            var request = new MemoryStream();
            var single = new byte[1];
            string headers;
            do
            {
                if (await stream.ReadAsync(single, deadline.Token) != 1) throw new Exception("truncated handshake");
                request.WriteByte(single[0]);
                headers = Encoding.ASCII.GetString(request.ToArray());
            } while (!headers.EndsWith("\r\n\r\n", StringComparison.Ordinal));
            Check(headers.StartsWith("GET /devtools/browser/abc-123 HTTP/1.1", StringComparison.Ordinal), "the path");
            Check(!headers.Contains("Origin:", StringComparison.OrdinalIgnoreCase), "an Origin was sent");
            var key = headers.Split("\r\n").Single(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)).Split(':', 2)[1].Trim();
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), deadline.Token);
            using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
            var buffer = new byte[4096];
            while (true)
            {
                ValueWebSocketReceiveResult received;
                try { received = await socket.ReceiveAsync(buffer.AsMemory(), deadline.Token); }
                // The client drops the socket when it is disposed, with no close handshake.
                catch (WebSocketException) { break; }
                if (received.MessageType == WebSocketMessageType.Close) break;
                var command = JsonNode.Parse(buffer.AsMemory(0, received.Count).Span)!.AsObject();
                var id = (int)command["id"]!;
                var method = (string)command["method"]!;
                if (method == "test.big")
                {
                    // 300 KB in fragments, then an event.
                    var bytes = Encoding.UTF8.GetBytes(new JsonObject { ["id"] = id, ["result"] = new JsonObject { ["data"] = new string('x', 300_000) } }.ToJsonString());
                    for (var at = 0; at < bytes.Length; at += 50_000)
                    {
                        var count = Math.Min(50_000, bytes.Length - at);
                        await socket.SendAsync(bytes.AsMemory(at, count), WebSocketMessageType.Text, at + count >= bytes.Length, deadline.Token);
                    }
                    await socket.SendAsync(Encoding.UTF8.GetBytes("""{"method":"Test.event","params":{"n":1},"sessionId":"S1"}"""), WebSocketMessageType.Text, true, deadline.Token);
                }
                else await socket.SendAsync(Encoding.UTF8.GetBytes(new JsonObject { ["id"] = id, ["result"] = new JsonObject { ["echo"] = method, ["text"] = (string?)command["params"]?["text"] } }.ToJsonString()),
                    WebSocketMessageType.Text, true, deadline.Token);
            }
        });
        var socketOut = new ClientWebSocket();
        await socketOut.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/devtools/browser/abc-123"), deadline.Token);
        var cdp = CdpConnection.OverWebSocket(socketOut);
        cdp.Start();
        var echoed = await cdp.SendAsync("Input.insertText", new { text = "é😀 x" });
        Check(echoed.GetProperty("echo").GetString() == "Input.insertText" && echoed.GetProperty("text").GetString() == "é😀 x");
        var big = await cdp.SendAsync("test.big");
        Check(big.GetProperty("data").GetString()!.Length == 300_000);
        Check(await cdp.Events.WaitToReadAsync(deadline.Token) && cdp.Events.TryRead(out var evented) && evented.Method == "Test.event" && evented.SessionId == "S1");
        // Two commands at once on one socket are whole messages, answered each by its own id.
        var both = await Task.WhenAll(cdp.SendAsync("a.one"), cdp.SendAsync("a.two"));
        Check(both[0].GetProperty("echo").GetString() == "a.one" && both[1].GetProperty("echo").GetString() == "a.two");
        await cdp.DisposeAsync();
        Check(await Catch(() => cdp.SendAsync("late")) is IOException, "a closed connection did not say so");
        await Within(server);
        listener.Stop();
        Console.WriteLine("PASS DevTools over a loopback WebSocket sends and answers whole messages (fragments and 300 KB included), delivers events with their page session, sends no Origin, and fails further commands as a closed connection once disposed");
    }

    // ---- The person's input ----

    private static void Translation()
    {
        static RemoteSignInInput Mouse(string type, double x, double y, string button = "left", int clickCount = 1, double deltaY = 0, int modifiers = 0, int buttons = 1) =>
            new(RemoteSignIn.Mouse, type, x, y, button, buttons, clickCount, 0, deltaY, modifiers);
        static JsonObject Params(SignInInput.Command? command) => JsonSerializer.SerializeToNode(command!.Value.Parameters)!.AsObject();

        var press = SignInInput.Translate(Mouse("mousePressed", 100.5, 40), 1280, 700);
        Check(press is { Method: "Input.dispatchMouseEvent" } && Params(press) is var p && (string)p["type"]! == "mousePressed" && (double)p["x"]! == 100.5 && (string)p["button"]! == "left" && (int)p["clickCount"]! == 1 && (int)p["buttons"]! == 1);
        // Inside the page: a point past an edge is held to it.
        Check(Params(SignInInput.Translate(Mouse("mouseMoved", -50, 9999, "none", 0, buttons: 0), 1280, 700)).Let(q => (double)q["x"]! == 0 && (double)q["y"]! == 699 && (string)q["button"]! == "none"));
        // A wheel turn carries its deltas, bounded; clicks and modifiers bounded.
        Check(Params(SignInInput.Translate(Mouse("mouseWheel", 10, 10, "none", 0, deltaY: 99999, modifiers: 255), 1280, 700)).Let(q => (double)q["deltaY"]! == 2000 && (int)q["modifiers"]! == 15 && (int)q["clickCount"]! == 0));
        Check(Params(SignInInput.Translate(Mouse("mousePressed", 1, 1, clickCount: 9), 1280, 700)).Let(q => (int)q["clickCount"]! == 3));
        // Not a mouse event, not a number, a press with no button.
        foreach (var bad in new[] { Mouse("mouseTeleport", 1, 1), Mouse("mouseMoved", double.NaN, 1), Mouse("mouseMoved", 1, double.PositiveInfinity), Mouse("mousePressed", 1, 1, "none"), Mouse("mouseReleased", 1, 1, "back") })
            Check(SignInInput.Translate(bad, 1280, 700) is null, bad.Type!);

        // Text goes in as inserted text, whole, with control characters dropped; empty and over-long text is nothing.
        var text = SignInInput.Translate(new RemoteSignInInput(RemoteSignIn.Text, Text: "é😀 a\tb\n\u007f\u0085"), 1280, 700);
        Check(text is { Method: "Input.insertText" } && (string)Params(text)["text"]! == "é😀 ab");
        Check(SignInInput.Translate(new RemoteSignInInput(RemoteSignIn.Text, Text: ""), 1, 1) is null && SignInInput.Translate(new RemoteSignInInput(RemoteSignIn.Text, Text: "\t\n"), 1, 1) is null
            && SignInInput.Translate(new RemoteSignInInput(RemoteSignIn.Text), 1, 1) is null && SignInInput.Translate(new RemoteSignInInput(RemoteSignIn.Text, Text: new string('a', RemoteSignIn.MaxTextCharacters + 1)), 1, 1) is null
            && SignInInput.Translate(new RemoteSignInInput(RemoteSignIn.Text, Text: new string('a', RemoteSignIn.MaxTextCharacters)), 1, 1) is not null);

        // Keys: the control keys, with the virtual key codes the table owns (the client's are not believed); Enter also
        // carries its text; Ctrl+A is select-all; nothing else.
        var enter = SignInInput.Translate(new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "Enter", Modifiers: 8), 1, 1);
        Check(enter is { Method: "Input.dispatchKeyEvent" } && Params(enter) is var e && (string)e["type"]! == "keyDown" && (string)e["text"]! == "\r" && (int)e["windowsVirtualKeyCode"]! == 13 && (int)e["modifiers"]! == 8);
        var tab = Params(SignInInput.Translate(new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "Tab"), 1, 1));
        Check((string)tab["type"]! == "rawKeyDown" && !tab.ContainsKey("text") && (int)tab["windowsVirtualKeyCode"]! == 9);
        Check((string)Params(SignInInput.Translate(new RemoteSignInInput(RemoteSignIn.Key, "keyUp", Key: "Backspace"), 1, 1))["type"]! == "keyUp");
        var all = Params(SignInInput.Translate(new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "a", Modifiers: 2), 1, 1));
        Check((string)all["commands"]![0]! == "selectAll" && (int)all["windowsVirtualKeyCode"]! == 65 && (int)all["modifiers"]! == 2);
        foreach (var bad in new[] { new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "a"), new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "c", Modifiers: 2), new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "F5"),
            new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "w", Modifiers: 2), new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "Enter", Modifiers: 2), new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "ArrowLeft", Modifiers: 1),
            new RemoteSignInInput(RemoteSignIn.Key, "keyPress", Key: "Enter"), new RemoteSignInInput(RemoteSignIn.Key, "keyDown"), new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "x"), new RemoteSignInInput("sleep") })
            Check(SignInInput.Translate(bad, 1280, 700) is null, bad.Key ?? bad.Kind);
        Check(SignInInput.Size(0, 0) == (1280, 800) && SignInInput.Size(10, 10) == (RemoteSignIn.MinWidth, RemoteSignIn.MinHeight) && SignInInput.Size(99999, 99999) == (RemoteSignIn.MaxWidth, RemoteSignIn.MaxHeight)
            && SignInInput.Size(800, 600) == (800, 600));
        // What carries the person's input prints only its own name.
        var typed = new RemoteSignInInput(RemoteSignIn.Text, Text: "PRINT-SENTINEL-1");
        Check(typed.ToString() == "RemoteSignInInput" && new RemoteSignInInputParams([typed]).ToString() == "RemoteSignInInputParams" && new RemoteSignInFrame("PRINT-SENTINEL-2", 1, 1).ToString() == "RemoteSignInFrame"
            && SignInInput.Translate(typed, 1, 1)!.Value.ToString() == "Command");
        Console.WriteLine("PASS A person's input becomes DevTools commands from a short table only (pointer held inside the page, bounded wheel, clicks and modifiers; text inserted whole without control characters; control keys with the host's own key codes; Ctrl+A), anything else is dropped, and its records print only their names");
    }

    private static T Let<T>(this JsonObject value, Func<JsonObject, T> use) => use(value);

    // ---- The sign-in, end to end against the fake browser ----

    private static async Task HappyPathAsync()
    {
        var previous = await WithPreviousProfileAsync();
        var rig = new Rig();
        try
        {
            Check(GoogleMessagesBrowserProfile.Id == previous);
            await rig.StartAsync(out var run);
            await rig.BrowserReadyAsync();
            // The browser opens Google's real sign-in address, in the page it was started on; nothing was injected, and
            // no cookie was put into it.
            var navigated = rig.Fake.SentOf("Page.navigate");
            Check(navigated.Count == 1 && (string)navigated[0]!["url"]! == GoogleSignInRules.LoginUrl);
            var screencast = rig.Fake.SentOf("Page.startScreencast").Single()!;
            Check((string)screencast["format"]! == "jpeg" && (int)screencast["quality"]! == 70 && (int)screencast["maxWidth"]! == 1280 && (int)screencast["maxHeight"]! == 800 && (int)screencast["everyNthFrame"]! == 1);
            Check(rig.Fake.SignInLaunches == 1 && rig.Fake.Launches == 0 && rig.Fake.SignInProfiles.Count == 1);
            Check(!rig.Fake.Commands.Contains("Network.setCookie") && !rig.Fake.Commands.Contains("Runtime.evaluate") && !rig.Fake.Commands.Contains("Page.addScriptToEvaluateOnNewDocument")
                && !rig.Fake.Commands.Contains("Emulation.setUserAgentOverride") && !rig.Fake.Commands.Contains("Runtime.enable"), "something was put into the page");

            // Pictures: forwarded as the browser made them, each acknowledged (that is what lets the next come), the
            // page's size carried.
            await rig.Fake.PushFrameAsync("RlJBTUUx", 1280, 690);
            await Until(() => rig.Output.FrameCount == 1, "the first picture");
            Check(rig.Output.Frames[0] == new RemoteSignInFrame("RlJBTUUx", 1280, 690));
            await rig.Fake.PushFrameAsync("RlJBTUUy", 1024, 600);
            await Until(() => rig.Output.FrameCount == 2, "the second picture");
            await Until(() => rig.Fake.SentOf("Page.screencastFrameAck").Count == 2, "both acknowledged");
            Check(rig.Fake.SentOf("Page.screencastFrameAck").Select(item => (int)item!["sessionId"]!).SequenceEqual([1, 2]));
            Check(rig.Output.Frames[1].ViewWidth == 1024 && rig.Output.Frames[1].ViewHeight == 600);
            // A picture over the cap is not forwarded, and is still acknowledged.
            await rig.Fake.PushFrameAsync(new string('A', RemoteSignIn.MaxFrameCharacters + 1), 1024, 600);
            await Until(() => rig.Fake.SentOf("Page.screencastFrameAck").Count == 3, "the third acknowledged");
            Check(rig.Output.FrameCount == 2);

            // Input, in order, translated; the point is held in the picture's page (1024 by 600 now).
            await rig.Service.InputAsync(rig.Owner, [
                new RemoteSignInInput(RemoteSignIn.Mouse, "mouseMoved", 5000, 10, "none", 0, 0),
                new RemoteSignInInput(RemoteSignIn.Mouse, "mousePressed", 200, 300, "left", 1, 1),
                new RemoteSignInInput(RemoteSignIn.Mouse, "mouseReleased", 200, 300, "left", 0, 1),
                new RemoteSignInInput(RemoteSignIn.Text, Text: "typed-synthetic-1"),
                new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "Enter"),
                new RemoteSignInInput(RemoteSignIn.Key, "keyUp", Key: "Enter"),
                new RemoteSignInInput("unknown"),
                new RemoteSignInInput(RemoteSignIn.Resize, Width: 800, Height: 500),
            ], CancellationToken.None);
            var mouse = rig.Fake.SentOf("Input.dispatchMouseEvent");
            Check(mouse.Count == 3 && (double)mouse[0]!["x"]! == 1023 && (string)mouse[1]!["type"]! == "mousePressed" && (double)mouse[1]!["y"]! == 300);
            Check(rig.Fake.SentOf("Input.insertText").Single()!["text"]!.GetValue<string>() == "typed-synthetic-1");
            Check(rig.Fake.SentOf("Input.dispatchKeyEvent").Count == 2);
            // A resize restarts the screencast at the new size.
            var started = rig.Fake.SentOf("Page.startScreencast");
            Check(started.Count == 2 && (int)started[1]!["maxWidth"]! == 800 && (int)started[1]!["maxHeight"]! == 500 && rig.Fake.SentOf("Page.stopScreencast").Count == 1);

            // The browser writes a saved session as it runs (a real Chrome keeps the typed text in it): the kept
            // profile does not have it.
            var browserFolder = rig.Fake.SignInProfiles.Last();
            Directory.CreateDirectory(Path.Combine(browserFolder, "Default", "Sessions"));
            File.WriteAllText(Path.Combine(browserFolder, "Default", "Sessions", "Session_1"), "typed-synthetic-1");
            File.WriteAllText(Path.Combine(browserFolder, "Default", "History"), "typed-synthetic-1");
            // The person finishes: Google's page ends on the completion address.
            await rig.Fake.NavigateAsync(Config);
            await Within(run);
            Check(!Directory.Exists(Path.Combine(AppPaths.Combine(GoogleSignInProfile.MessagesService, "WebViewProfiles"), rig.Profile, "Default", "Sessions"))
                && !File.Exists(Path.Combine(AppPaths.Combine(GoogleSignInProfile.MessagesService, "WebViewProfiles"), rig.Profile, "Default", "History"))
                && !File.Exists(Path.Combine(AppPaths.Combine(GoogleSignInProfile.MessagesService, "WebViewProfiles"), rig.Profile, ".xauth")), "the kept profile still holds the browser's saved session");
            Check(rig.Output.SignedInCount == 1 && rig.Output.Order.EndsWith(",signedIn", StringComparison.Ordinal) && rig.Output.Order.Split(',').Count(word => word == "frame") == 2, rig.Output.Order);
            // The cookies were read from that browser, only the ones Google Messages reads, and handed to the phone's
            // pairing as a sign-in handed up would be.
            Check(rig.Account.SignIns.Count == 1 && rig.Account.SignIns[0].AsNewDevice);
            var handed = rig.Account.SignIns[0].Cookies;
            Check(handed.Count == 7 && handed["SID"] == "sid-synthetic" && handed["OSID"] == "osid-synthetic" && handed["__Secure-1PSIDTS"] == "ts-synthetic" && !handed.ContainsKey("NID") && !handed.ContainsKey("__Secure-1PSIDRTS"), string.Join(",", handed.Keys));
            Check(rig.Emoji.Reports.SequenceEqual(["🙂"]));
            // The browser was asked to close and wrote its cookie store; nothing was seeded; the profile it signed in
            // with is the one kept, and the one it replaced is gone.
            Check(rig.Fake.Commands.Contains("Browser.close") && rig.Fake.Running == 0 && !rig.Fake.Commands.Contains("Network.setCookie"));
            var profile = rig.Profile;
            Check(GoogleMessagesBrowserProfile.Id == profile && profile != previous && !Kept(previous), "the kept profile is not the sign-in's");
            Check(File.Exists(Path.Combine(AppPaths.Combine(GoogleSignInProfile.MessagesService, "WebViewProfiles"), profile, FakeChromium.JarFile)), "its cookie store was not written");
            Check(rig.Fake.LastSignIn is { WasKilled: false }, "the browser was ended hard though it closed by itself");
            var lines = rig.AllLines;
            Check(lines[0] == "google remote_signin started" && lines.Count(line => line.StartsWith("google remote_signin", StringComparison.Ordinal)) == 2, string.Join(" | ", lines));
            Check(System.Text.RegularExpressions.Regex.IsMatch(lines[^1], "^google remote_signin completed sidts_set=yes rts_set=yes sidts=\\d+ saved=yes shown=yes blocked=0 ms=\\d+$"), lines[^1]);
        }
        finally { await CleanUpAsync(); }
        Console.WriteLine("PASS A sign-in in the server's browser opens Google's sign-in, streams acknowledged pictures, routes the person's input, and on the completion page reads the cookies from that browser, closes it so its store is written, keeps that profile over the old one with nothing seeded, pairs through the backend's account with the emoji reported, and logs fixed words");
    }

    // Google's hosts only, as the window's rules say and stricter; new windows closed; Google's refusal page ends the
    // sign-in after a moment.
    private static async Task PageRulesAsync()
    {
        FakePage? Loaded(string url) => url == GoogleSignInRules.LoginUrl
            ? new FakePage(FrameTo: "https://ads.example/frame", Loads: ["https://www.gstatic.com/a.js", "https://evil.example/b.js", "http://www.google.com/c.js", "https://apis.googleapis.com/e.js"])
            : Pages(url);
        var rig = new Rig(Loaded);
        try
        {
            await rig.StartAsync(out var run);
            await rig.BrowserReadyAsync();
            await Until(() => rig.Fake.Commands.Count(command => command == "Fetch.failRequest") == 3, "the loads from outside Google to be refused");
            // Main-frame documents: Google's HTTPS only. Everything else is refused and the sign-in goes on.
            var refusedPages = new[]
            {
                "https://evil.example/", "https://example.com/", "http://accounts.google.com/", "https://accounts.google.com:8443/", "https://user@accounts.google.com/", "https://google.com.evil.example/",
                // Hosts that serve anyone's content are for scripts and pictures, never for the page a password is
                // typed into.
                "https://lh3.googleusercontent.com/", "https://www.gstatic.com/", "https://storage.googleapis.com/", "https://accounts.youtube.com/accounts/Other", "https://www.youtube.com/",
            };
            var failuresBefore = rig.Fake.SentOf("Fetch.failRequest").Count;
            for (var i = 0; i < refusedPages.Length; i++)
            {
                await rig.Fake.NavigateAsync(refusedPages[i]);
                var expectedFailures = failuresBefore + i + 1;
                await Until(() => rig.Fake.SentOf("Fetch.failRequest").Count == expectedFailures, "refused " + refusedPages[i]);
            }
            // Google's own pages, the sign-in's, recovery's and the one address on accounts.youtube.com, are let
            // through.
            var allowedPages = new[]
            {
                Signin, "https://accounts.youtube.com/accounts/SetSID", "https://myaccount.google.com/", "https://accounts.google.com/v3/signin/challenge/pwd", "https://accounts.google.com/signin/v2/challenge/totp",
                "https://accounts.google.com/v3/signin/challenge/pk/presend", "https://accounts.google.com/signin/recovery", "https://support.google.com/accounts", "https://google.com/", "https://messages.google.com/web/authentication",
            };
            var continuesBefore = rig.Fake.SentOf("Fetch.continueRequest").Count;
            for (var i = 0; i < allowedPages.Length; i++)
            {
                await rig.Fake.NavigateAsync(allowedPages[i]);
                var expectedContinues = continuesBefore + i + 1;
                await Until(() => rig.Fake.SentOf("Fetch.continueRequest").Count == expectedContinues, "allowed " + allowedPages[i]);
            }
            // A page the page opens is closed; one the sign-in opens is not.
            await rig.Fake.OpenPopupAsync();
            await Until(() => rig.Fake.SentOf("Target.closeTarget").Count == 1, "the new page to be closed");
            Check((string)rig.Fake.SentOf("Target.closeTarget")[0]!["targetId"]! == "FAKE-POPUP");
            await rig.Fake.NavigateAsync(Config);
            await Within(run);
            Check(rig.AllLines[^1].Contains(" blocked=14 ", StringComparison.Ordinal), rig.AllLines[^1]);
            Check(!rig.AllLines.Any(line => line.Contains("example", StringComparison.Ordinal) || line.Contains("evil", StringComparison.Ordinal) || line.Contains("http", StringComparison.Ordinal)), "an address reached the log");
        }
        finally { await CleanUpAsync(); }

        // Google's refusal page: the person is shown it for a moment, then the sign-in ends with a word, the browser is
        // ended and the profile deleted.
        var refusal = new Rig();
        try
        {
            await refusal.StartAsync(out var run);
            await refusal.BrowserReadyAsync();
            await refusal.Fake.NavigateAsync("https://accounts.google.com/v3/signin/rejected");
            var failure = await Catch(() => Within(run));
            Check(failure is InvalidOperationException { Message: "sign_in_rejected" }, failure?.GetType().Name);
            Check(refusal.Account.SignIns.Count == 0 && refusal.Fake.Running == 0 && !Kept(refusal.Profile) && GoogleMessagesBrowserProfile.Id is null);
            Check(refusal.AllLines[^1].StartsWith("google remote_signin rejected shown=no blocked=0", StringComparison.Ordinal), refusal.AllLines[^1]);
        }
        finally { await CleanUpAsync(); }
        Console.WriteLine("PASS The sign-in's browser may load a main-frame document only over HTTPS from Google's hosts and any other load only from them, counts what it refused and goes on, closes any other page the page opens, and ends after Google's refusal page with a word and nothing kept");
    }

    // Everything the browser starts is held at its first instruction and given the same rules: a window the page opens
    // is closed before it runs, a frame from another site and a worker get the request rules on their own session
    // before they are resumed, and the browser's own parts are let go.
    private static async Task AttachedTargetsAsync()
    {
        var rig = new Rig();
        try
        {
            await rig.StartAsync(out var run);
            await rig.BrowserReadyAsync();
            // Asked of the browser (windows, workers) and of the page (frames, its workers), paused at their start,
            // flat sessions.
            var auto = rig.Fake.SentOf("Target.setAutoAttach");
            Check(auto.Count == 2 && auto.All(item => (bool)item!["autoAttach"]! && (bool)item["waitForDebuggerOnStart"]! && (bool)item["flatten"]!));
            Check(rig.Fake.SessionsOf("Target.setAutoAttach").SequenceEqual([null, "FAKE-SESSION"]));
            // Ahead of the first navigation: the sign-in page is not requested before the rules are on.
            var order = rig.Fake.Sessions.Select(item => item.Method).ToList();
            Check(order.IndexOf("Target.setAutoAttach") < order.IndexOf("Page.navigate") && order.IndexOf("Fetch.enable") < order.IndexOf("Page.navigate"));

            // A window the page opened, held at its start: closed, and nothing is turned on in it or run.
            await rig.Fake.AttachAsync("page", "POPUP-A", "S-POPUP");
            await Until(() => rig.Fake.SentOf("Target.closeTarget").Any(item => (string)item!["targetId"]! == "POPUP-A"), "the window to be closed");
            Check(!rig.Fake.Sessions.Any(item => item.Session == "S-POPUP") && !rig.Fake.SentOf("Runtime.runIfWaitingForDebugger").Any(), "the window was set up or resumed");

            // A frame from another site, held: the request rules first, its own auto-attach for what it starts, then it
            // runs.
            await rig.Fake.AttachAsync("iframe", "FRAME-A", "S-FRAME", parent: "FAKE-SESSION");
            await Until(() => rig.Fake.SessionsOf("Runtime.runIfWaitingForDebugger").Contains("S-FRAME"), "the frame to be resumed");
            var onFrame = rig.Fake.Sessions.Where(item => item.Session == "S-FRAME").Select(item => item.Method).ToList();
            Check(onFrame.SequenceEqual(["Fetch.enable", "Target.setAutoAttach", "Runtime.runIfWaitingForDebugger"]), string.Join(",", onFrame));
            // A worker of the browser's, the same.
            await rig.Fake.AttachAsync("service_worker", "SW-A", "S-WORKER");
            await Until(() => rig.Fake.SessionsOf("Runtime.runIfWaitingForDebugger").Contains("S-WORKER"), "the worker to be resumed");
            Check(rig.Fake.Sessions.Where(item => item.Session == "S-WORKER").Select(item => item.Method).First() == "Fetch.enable");
            // Not waiting: nothing to resume, but the rules are on all the same.
            await rig.Fake.AttachAsync("worker", "W-A", "S-LATE", waiting: false, parent: "S-FRAME");
            await Until(() => rig.Fake.SessionsOf("Fetch.enable").Contains("S-LATE"), "the nested worker to get the rules");
            Check(!rig.Fake.SessionsOf("Runtime.runIfWaitingForDebugger").Contains("S-LATE"));

            // Their requests are judged on their own session by the same rules: a script from outside Google is
            // refused, Google's own server is let through.
            await rig.Fake.RequestOnAsync("https://evil.example/x.js", "S-FRAME");
            await rig.Fake.RequestOnAsync("https://www.gstatic.com/x.js", "S-WORKER");
            await rig.Fake.RequestOnAsync("https://accounts.google.com/frame", "S-FRAME", "Document");
            await rig.Fake.RequestOnAsync("https://lh3.googleusercontent.com/a", "S-LATE", "Image");
            await Until(() => rig.Fake.SessionsOf("Fetch.failRequest").Count == 1 && rig.Fake.SessionsOf("Fetch.continueRequest").Count(session => session is "S-WORKER" or "S-FRAME" or "S-LATE") == 3, "the requests to be judged");
            Check(rig.Fake.SessionsOf("Fetch.failRequest").Single() == "S-FRAME" && rig.Fake.SessionsOf("Fetch.continueRequest").Contains("S-WORKER"));

            // The browser's own parts are let go (which also lets them run); the page's own session, reported again by
            // the browser, stays, and a second session on the page is dropped.
            await rig.Fake.AttachAsync("browser_ui", "UI-A", "S-UI");
            await rig.Fake.AttachAsync("page", "FAKE-TARGET", "S-DUPLICATE", waiting: false);
            await rig.Fake.AttachAsync("page", "FAKE-TARGET", "FAKE-SESSION", waiting: false);
            await Until(() => rig.Fake.SentOf("Target.detachFromTarget").Count == 2, "the extra sessions to be let go");
            var detached = rig.Fake.SentOf("Target.detachFromTarget").Select(item => (string)item!["sessionId"]!).Order(StringComparer.Ordinal).ToList();
            Check(detached.SequenceEqual(["S-DUPLICATE", "S-UI"]), string.Join(",", detached));
            // Fixed: the service gives no signal that it has finished with a part; a stray set-up would show after a moment.
            await Task.Delay(100);
            Check(rig.Fake.SentOf("Target.detachFromTarget").Count == 2 && !rig.Fake.Sessions.Any(item => item.Session is "S-UI" or "S-DUPLICATE"), "something was set up on a part the browser keeps for itself");

            // The page goes on to the end as before, and what was refused is counted.
            await rig.Fake.NavigateAsync(Config);
            await Within(run);
            Check(rig.AllLines[^1].Contains(" blocked=1 ", StringComparison.Ordinal), rig.AllLines[^1]);
        }
        finally { await CleanUpAsync(); }
        Console.WriteLine("PASS Windows, frames and workers the browser starts are attached while paused: a window is closed before it runs, a frame or worker gets the request rules (and its own auto-attach) before it is resumed and is judged on its own session, and the browser's own parts and duplicate sessions are let go");
    }

    // A launcher that fails in a way the sign-in does not name.
    private sealed class FailingLauncher : IChromiumSignInLauncher
    {
        public IChromiumSignInProcess LaunchSignIn(string profileFolder) => throw new InvalidOperationException("Operation is not valid due to the current state of the object.");
    }

    // Every way a sign-in can end other than finishing: nothing is kept, the browser is gone, the gate is free, and the
    // log says one fixed thing.
    private static async Task EndingsAsync()
    {
        // The person cancels (or the connection drops: the dispatcher cancels the same token).
        var cancelled = new Rig();
        try
        {
            using var cancel = new CancellationTokenSource();
            await cancelled.StartAsync(out var run, cancellationToken: cancel.Token);
            await cancelled.BrowserReadyAsync();
            await cancelled.Fake.PushFrameAsync("QUJD");
            cancel.Cancel();
            Check(await Catch(() => Within(run)) is OperationCanceledException);
            Check(cancelled.Fake.Running == 0 && !Kept(cancelled.Profile) && cancelled.Account.SignIns.Count == 0 && GoogleMessagesBrowserProfile.Id is null && cancelled.Output.SignedInCount == 0);
            Check(cancelled.AllLines[^1].StartsWith("google remote_signin cancelled reason=client", StringComparison.Ordinal), cancelled.AllLines[^1]);
            // The browser's gate is free again: a renewal can run.
            Check(await cancelled.Browser.HoldAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None) is { } hold && Release(hold));
        }
        finally { await CleanUpAsync(); }

        // The phone's pairing fails (or the person cancels there): the browser is long gone, the profile is deleted,
        // the pointer is unchanged.
        var previous = await WithPreviousProfileAsync();
        var refused = new Rig();
        try
        {
            refused.Account.Refuse = true;
            await refused.StartAsync(out var run);
            await refused.BrowserReadyAsync();
            await refused.Fake.NavigateAsync(Config);
            Check(await Catch(() => Within(run)) is BackendException { Failure: BackendFailure.AuthenticationRequired });
            Check(refused.Output.SignedInCount == 1 && refused.Account.SignIns.Count == 1 && !Kept(refused.Profile) && GoogleMessagesBrowserProfile.Id == previous && Kept(previous));
            Check(refused.AllLines[^1].StartsWith("google remote_signin failed reason=pairing", StringComparison.Ordinal), refused.AllLines[^1]);

            var waiting = new Rig();
            waiting.Account.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancel = new CancellationTokenSource();
            await waiting.StartAsync(out var held, cancellationToken: cancel.Token);
            await waiting.BrowserReadyAsync();
            await waiting.Fake.NavigateAsync(Config);
            await Until(() => waiting.Account.SignIns.Count == 1, "the pairing to begin");
            cancel.Cancel();
            Check(await Catch(() => Within(held)) is OperationCanceledException);
            Check(!Kept(waiting.Profile) && GoogleMessagesBrowserProfile.Id == previous);
        }
        finally { await CleanUpAsync(); }

        // The sign-in ends on the completion page without the cookies: Google's own words, nothing kept.
        var thin = new Rig(url => url == Config ? new FakePage(Sets: Jar(complete: false)) : Pages(url));
        try
        {
            await thin.StartAsync(out var run);
            await thin.BrowserReadyAsync();
            await thin.Fake.NavigateAsync(Config);
            Check(await Catch(() => Within(run)) is BackendException { Failure: BackendFailure.AuthenticationRequired } missing && missing.Message.StartsWith("Google sign-in didn't finish", StringComparison.Ordinal));
            Check(thin.Account.SignIns.Count == 0 && !Kept(thin.Profile) && thin.Output.SignedInCount == 0);
            Check(thin.AllLines[^1].StartsWith("google remote_signin cancelled reason=missing_cookies", StringComparison.Ordinal), thin.AllLines[^1]);
        }
        finally { await CleanUpAsync(); }

        // The browser crashes under the page; or never offers DevTools. A word, the type in the log, nothing kept.
        var crash = new Rig();
        try
        {
            await crash.StartAsync(out var run);
            await crash.BrowserReadyAsync();
            await crash.Fake.CrashAsync();
            Check(await Catch(() => Within(run)) is InvalidOperationException { Message: "sign_in_browser" });
            Check(crash.Fake.Running == 0 && !Kept(crash.Profile) && crash.AllLines.Contains("google remote_signin failed type=IOException"), string.Join(" | ", crash.AllLines));
        }
        finally { await CleanUpAsync(); }
        // A browser that never came up is not waited for until the close budget: it was never asked to close, so it is
        // ended at once.
        var deaf = new Rig(close: TimeSpan.FromSeconds(20));
        try
        {
            deaf.Fake.SignInConnectFails = true;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            deaf.StartAsync(out var run).Wait();
            Check(await Catch(() => Within(run)) is InvalidOperationException { Message: "sign_in_browser" });
            Check(clock.Elapsed < TimeSpan.FromSeconds(5), $"it waited {clock.ElapsedMilliseconds} ms for a browser it had not asked to close");
            Check(deaf.Fake.Running == 0 && !Kept(deaf.Profile) && deaf.Account.SignIns.Count == 0 && deaf.Fake.LastSignIn is { WasKilled: true });
        }
        finally { await CleanUpAsync(); }

        // An exception of a kind the sign-in does not name (a framework one) is a word to the client and its type in
        // the log, and nothing is kept.
        var before = GoogleSignInProfile.Names(GoogleSignInProfile.MessagesService).ToHashSet();
        var lines = new List<string>();
        var odd = new RemoteGoogleSignIn(new FailingLauncher(), new ChromiumGoogleBrowser(new FakeChromium(Pages), lines.Add), new PairingAccount(), lines.Add);
        var oddFailure = await Catch(() => odd.SignInAsync(new RemoteSignInRequest(new object(), "op-9", false, 0, 0), new RecordingOutput(), new Emoji(), CancellationToken.None));
        Check(oddFailure is InvalidOperationException { Message: "sign_in_browser" } && lines.SequenceEqual(["google remote_signin started", "google remote_signin failed type=InvalidOperationException"]), string.Join(" | ", lines));
        Check(GoogleSignInProfile.Names(GoogleSignInProfile.MessagesService).ToHashSet().SetEquals(before), "a profile was left");

        // A browser too busy to close by itself is ended at the budget and its profile is not trusted: the sign-in
        // fails before the phone is asked (SignInReviewChecks holds the rest).
        var stubborn = new Rig();
        try
        {
            stubborn.Fake.IgnoresClose = true;
            await stubborn.StartAsync(out var run);
            await stubborn.BrowserReadyAsync();
            await stubborn.Fake.NavigateAsync(Config);
            Check(await Catch(() => Within(run)) is InvalidOperationException { Message: "sign_in_unsaved" });
            Check(stubborn.Fake.Running == 0 && stubborn.Account.SignIns.Count == 0 && !Kept(stubborn.Profile));
        }
        finally { await CleanUpAsync(); }
        Console.WriteLine("PASS A sign-in that is cancelled, whose pairing fails or is cancelled, that ends without the cookies, whose browser crashes or never offers DevTools leaves no profile, ends the browser, frees the gate and logs one fixed line; one whose browser will not close is ended at its budget and fails before the phone is asked");
    }

    private static bool Release(IDisposable hold)
    {
        hold.Dispose();
        return true;
    }

    private static async Task TimeoutsAsync()
    {
        var mouse = new RemoteSignInInput(RemoteSignIn.Mouse, "mouseMoved", 1, 1, "none", 0, 0);
        // Ten minutes without input (here 300 ms): a word, the browser ended, nothing kept.
        var idle = new Rig(idle: TimeSpan.FromMilliseconds(300));
        try
        {
            await idle.StartAsync(out var run);
            Check(await Catch(() => Within(run)) is InvalidOperationException { Message: "sign_in_timeout" });
            Check(idle.Fake.Running == 0 && !Kept(idle.Profile) && idle.Account.SignIns.Count == 0 && GoogleMessagesBrowserProfile.Id is null);
            Check(idle.AllLines[^1].StartsWith("google remote_signin timeout", StringComparison.Ordinal), idle.AllLines[^1]);
        }
        finally { await CleanUpAsync(); }

        // Input is what keeps it alive: well past the idle limit in all, and it still finishes.
        var typing = new Rig(idle: TimeSpan.FromMilliseconds(400));
        try
        {
            await typing.StartAsync(out var run);
            await typing.BrowserReadyAsync();
            for (var i = 0; i < 7; i++)
            {
                // Real time passes on purpose: the input comes within the idle limit (400 ms) each time.
                await Task.Delay(150);
                await typing.Service.InputAsync(typing.Owner, [mouse], CancellationToken.None);
            }
            Check(!run.IsCompleted, "it timed out while the person was using it");
            await typing.Fake.NavigateAsync(Config);
            await Within(run);
            Check(typing.Account.SignIns.Count == 1);
        }
        finally { await CleanUpAsync(); }

        // Twenty minutes in all (here 500 ms), however much input.
        var total = new Rig(total: TimeSpan.FromMilliseconds(500));
        try
        {
            await total.StartAsync(out var run);
            await total.BrowserReadyAsync();
            var busy = Task.Run(async () =>
            {
                while (!run.IsCompleted)
                {
                    try { await total.Service.InputAsync(total.Owner, [mouse], CancellationToken.None); }
                    catch (InvalidOperationException) { return; }
                    // Input at a steady pace, as a person gives it.
                    await Task.Delay(50);
                }
            });
            Check(await Catch(() => Within(run)) is InvalidOperationException { Message: "sign_in_timeout" });
            await Within(busy);
            Check(total.Fake.Running == 0 && !Kept(total.Profile));
        }
        finally { await CleanUpAsync(); }

        // The limits are the browser's: once the person is done, the phone's pairing is not cut short by them.
        var pairing = new Rig(idle: TimeSpan.FromMilliseconds(300), total: TimeSpan.FromMilliseconds(400));
        try
        {
            pairing.Account.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await pairing.StartAsync(out var run);
            await pairing.BrowserReadyAsync();
            await pairing.Fake.NavigateAsync(Config);
            await Until(() => pairing.Account.SignIns.Count == 1, "the pairing to begin");
            // Fixed: real time has to pass beyond both limits (300 and 400 ms) to show they do not cut the pairing short.
            await Task.Delay(700);
            Check(!run.IsCompleted, "the pairing was cut short");
            pairing.Account.Hold.SetResult();
            await Within(run);
            Check(GoogleMessagesBrowserProfile.Id == pairing.Profile);
        }
        finally { await CleanUpAsync(); }
        Console.WriteLine("PASS A sign-in with no input for the idle limit, or longer than the total limit, ends with sign_in_timeout and nothing kept; input keeps it alive; and neither limit cuts the phone's pairing short");
    }

    private static async Task OneAtATimeAsync()
    {
        var mouse = new RemoteSignInInput(RemoteSignIn.Mouse, "mouseMoved", 1, 1, "none", 0, 0);
        var rig = new Rig();
        try
        {
            // Input with no sign-in, or from a connection that has none: refused with a word, and nothing reaches the
            // browser.
            Check(await Catch(() => rig.Service.InputAsync(rig.Owner, [mouse], CancellationToken.None)) is InvalidOperationException { Message: "no_sign_in" });
            await rig.StartAsync(out var run);
            await rig.BrowserReadyAsync();
            var other = new object();
            Check(await Catch(() => rig.Service.InputAsync(other, [mouse], CancellationToken.None)) is InvalidOperationException { Message: "no_sign_in" });
            Check(rig.Fake.SentOf("Input.dispatchMouseEvent").Count == 0);
            // A second sign-in while one runs, from anywhere: busy at once, the first undisturbed.
            var second = rig.Service.SignInAsync(new RemoteSignInRequest(other, "op-2", false, 0, 0), new RecordingOutput(), new Emoji(), CancellationToken.None);
            Check(await Catch(() => Within(second)) is InvalidOperationException { Message: "sign_in_busy" } && rig.Fake.SignInLaunches == 1 && !run.IsCompleted);
            await rig.Service.InputAsync(rig.Owner, [mouse], CancellationToken.None);
            Check(rig.Fake.SentOf("Input.dispatchMouseEvent").Count == 1);
            // A renewal waits behind the sign-in for the one browser, and gives up as it would behind another renewal.
            var throwaway = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.MessagesService);
            try
            {
                var renewal = await rig.Browser.RefreshAsync(GoogleSignInProfile.MessagesService, throwaway.Id, CancellationToken.None);
                Check(renewal.Reason == "gate_timeout" && rig.Fake.Launches == 0, renewal.Reason);
            }
            finally { await throwaway.DeleteAsync(); }
            await rig.Fake.NavigateAsync(Config);
            await Within(run);
            // Over, it has no sign-in again.
            Check(await Catch(() => rig.Service.InputAsync(rig.Owner, [mouse], CancellationToken.None)) is InvalidOperationException { Message: "no_sign_in" });
        }
        finally { await CleanUpAsync(); }

        // A sign-in behind a renewal that holds the browser: busy after its wait, no browser started.
        var behind = new Rig();
        try
        {
            using (await behind.Browser.HoldAsync(TimeSpan.FromSeconds(1), CancellationToken.None))
            {
                await behind.StartAsync(out var run);
                Check(await Catch(() => Within(run)) is InvalidOperationException { Message: "sign_in_busy" } && behind.Fake.SignInLaunches == 0);
            }
            Check(behind.AllLines.SequenceEqual(["google remote_signin started", "google remote_signin busy"]), string.Join(" | ", behind.AllLines));
            // Free again: it runs.
            await behind.StartAsync(out var again);
            await behind.BrowserReadyAsync();
            await behind.Fake.NavigateAsync(Config);
            await Within(again);
        }
        finally { await CleanUpAsync(); }
        Console.WriteLine("PASS One sign-in runs at a time and shares the renewal's one browser; a second, or one behind a renewal, is sign_in_busy without starting a browser; input from another connection, before or after, is refused as no_sign_in");
    }

    // ---- Locations ----

    internal static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    internal static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at RemoteSignInChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
