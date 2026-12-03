using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageLink.Server.Linux;

/// <summary>What a fake page does when the browser is sent to it. Nothing here reaches a network: the fake answers from
/// this script alone.</summary>
internal sealed record FakePage(string? RedirectTo = null, IReadOnlyList<FakeCookie>? Sets = null, bool Stall = false, bool Unreachable = false,
    bool OpensWindow = false, bool Crashes = false, string? FrameTo = null, IReadOnlyList<string>? Loads = null);

/// <summary>A cookie in the fake's jar, as DevTools reports one. Expires is seconds since 1970, or -1 for a session
/// cookie.</summary>
internal sealed record FakeCookie(string Name, string Value, string Domain, double Expires, bool HostOnly = false);

/// <summary> A stand-in for Chromium's DevTools pipe: the commands <see cref="ChromiumGoogleBrowser"/> sends, answered
/// from a script of pages, with a cookie jar that is written to the profile folder only when the browser is closed as a
/// browser closes (Browser.close), as Chromium flushes its cookie store. Runs in this process over real pipes (<see
/// cref="Launch"/>), or as a child process over descriptors 3 and 4 on Linux (<c>--fake-chromium</c>), which is how the
/// launcher's shell redirection is checked without a browser.
/// </summary>
internal sealed class FakeChromium(Func<string, FakePage?> pages) : IChromiumLauncher, IChromiumSignInLauncher
{
    public const string JarFile = "FakeCookies.json";
    private int running, mostRunning, launches, signInLaunches;
    private readonly List<string> commands = [];
    private Core? latest;
    public List<string> SignInProfiles { get; } = [];

    /// <summary>Answer nothing at all, as a browser that never came up.</summary>
    public bool Silent { get; set; }
    /// <summary>Never close when asked, as a browser too busy to: it is ended at the close budget, without writing its
    /// cookie store.</summary>
    public bool IgnoresClose { get; set; }
    /// <summary>Close the pipe at once, as a browser that died on start.</summary>
    public bool DiesAtStart { get; set; }

    public int Launches => Volatile.Read(ref launches);
    public int MostRunning => Volatile.Read(ref mostRunning);
    public int Running => Volatile.Read(ref running);
    public List<string> Commands { get { lock (commands) return [.. commands]; } }
    /// <summary>Every command's parameters as sent, for the checks that read what was seeded (synthetic values
    /// only).</summary>
    public List<(string Method, JsonNode? Params)> Sent { get; } = [];

    public IChromiumProcess Launch(string profileFolder)
    {
        Interlocked.Increment(ref launches);
        return Start(profileFolder);
    }

    /// <summary>How many sign-in browsers were started (<see cref="IChromiumSignInLauncher"/>); the profile each was
    /// started on is in <see cref="SignInProfiles"/>.</summary>
    public int SignInLaunches => Volatile.Read(ref signInLaunches);
    /// <summary>The last sign-in browser started, for the checks that need to know whether it was ended hard.</summary>
    public SignInHandle? LastSignIn { get; private set; }
    /// <summary>Fails the next sign-in browser's connection, as one whose DevTools port never came up.</summary>
    public bool SignInConnectFails { get; set; }

    public IChromiumSignInProcess LaunchSignIn(string profileFolder)
    {
        Interlocked.Increment(ref signInLaunches);
        lock (SignInProfiles) SignInProfiles.Add(profileFolder);
        var process = Start(profileFolder);
        return LastSignIn = new SignInHandle(this, process);
    }

    /// <summary>A sign-in browser as the service sees it: DevTools over the same scripted pipe, connected at once (or
    /// failing, <see cref="SignInConnectFails"/>).</summary>
    public sealed class SignInHandle(FakeChromium owner, IChromiumProcess process) : IChromiumSignInProcess
    {
        public Task Exited => process.Exited;
        public bool WasKilled => ((FakeProcess)process).WasKilled;
        public void Kill() => process.Kill();
        public ValueTask DisposeAsync() => process.DisposeAsync();

        public Task<CdpConnection> ConnectAsync(CancellationToken cancellationToken)
        {
            if (owner.SignInConnectFails) return Task.FromException<CdpConnection>(new IOException("browser_exited"));
            var connection = new CdpConnection(process.FromBrowser, process.ToBrowser);
            connection.Start();
            return Task.FromResult(connection);
        }
    }

    // ---- What the person's browser does by itself, for the sign-in checks (the pages and the screencast are the
    // fake's, never a network) ----

    /// <summary>The browser shows a picture: a screencast frame with this payload and page size.</summary>
    public Task PushFrameAsync(string jpegBase64, int width = 1280, int height = 700) => Running_().PushFrameAsync(jpegBase64, width, height);
    /// <summary>The browser goes to an address by itself (the person followed a link, a form posted): the same checks
    /// as any navigation.</summary>
    public Task NavigateAsync(string url) => Running_().NavigateAsync(url);
    /// <summary>The page opens a window: a new page target appears.</summary>
    public Task OpenPopupAsync() => Running_().PopupAsync();
    /// <summary>The browser attaches to a target it made (auto-attach), paused or not; <paramref name="parent"/> null
    /// reports it on the browser.</summary>
    public Task AttachAsync(string type, string targetId, string session, bool waiting = true, string? parent = null) => Running_().AttachAsync(type, targetId, session, waiting, parent);
    /// <summary>An attached target asks for an address.</summary>
    public Task RequestOnAsync(string url, string session, string kind = "Script") => Running_().RequestOnAsync(url, session, kind);
    /// <summary>The page crashes.</summary>
    public Task CrashAsync() => Running_().CrashAsync();
    /// <summary>The commands sent so far with this method name, parameters as sent (synthetic values only).</summary>
    public List<JsonNode?> SentOf(string method) { lock (commands) return [.. Sent.Where(item => item.Method == method).Select(item => item.Params)]; }

    private Core Running_() => latest ?? throw new InvalidOperationException("no browser has been started");

    private FakeProcess Start(string profileFolder)
    {
        var now = Interlocked.Increment(ref running);
        int seen;
        while ((seen = Volatile.Read(ref mostRunning)) < now && Interlocked.CompareExchange(ref mostRunning, now, seen) != seen) { }
        var toBrowser = new AnonymousPipeServerStream(PipeDirection.Out);
        var browserIn = new AnonymousPipeClientStream(PipeDirection.In, toBrowser.ClientSafePipeHandle);
        var fromBrowser = new AnonymousPipeServerStream(PipeDirection.In);
        var browserOut = new AnonymousPipeClientStream(PipeDirection.Out, fromBrowser.ClientSafePipeHandle);
        var process = new FakeProcess(this, toBrowser, fromBrowser, browserIn, browserOut);
        var core = new Core(pages, profileFolder, Silent, Record, IgnoresClose, RecordSession);
        latest = core;
        process.Exited = Task.Run(async () =>
        {
            try
            {
                if (DiesAtStart) return;
                await core.RunAsync(browserIn, browserOut, process.Killed.Token).ConfigureAwait(false);
            }
            catch (Exception) { }
            finally
            {
                try { browserOut.Dispose(); } catch (Exception) { }
                try { browserIn.Dispose(); } catch (Exception) { }
                Interlocked.Decrement(ref running);
            }
        });
        return process;
    }

    /// <summary>Every command with the session it was sent on (null: the browser itself), for the checks that need to
    /// know where a command went.</summary>
    public List<(string Method, string? Session)> Sessions { get; } = [];

    private void RecordSession(string method, string? session)
    {
        lock (commands) Sessions.Add((method, session));
    }

    public List<string?> SessionsOf(string method) { lock (commands) return [.. Sessions.Where(item => item.Method == method).Select(item => item.Session)]; }

    private void Record(string method, JsonNode? parameters)
    {
        lock (commands) { commands.Add(method); Sent.Add((method, parameters?.DeepClone())); }
    }

    private sealed class FakeProcess(FakeChromium owner, Stream toBrowser, Stream fromBrowser, Stream browserIn, Stream browserOut) : IChromiumProcess
    {
        public CancellationTokenSource Killed { get; } = new();
        public bool WasKilled { get; private set; }
        public Stream FromBrowser => fromBrowser;
        public Stream ToBrowser => toBrowser;
        public Task Exited { get; set; } = Task.CompletedTask;

        public void Kill()
        {
            if (Exited.IsCompleted) return;
            WasKilled = true;
            Killed.Cancel();
            try { browserIn.Dispose(); } catch (Exception) { }
            try { browserOut.Dispose(); } catch (Exception) { }
        }

        public async ValueTask DisposeAsync()
        {
            Kill();
            try { await Exited.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
            GC.KeepAlive(owner);
        }
    }

    /// <summary> Started by a wrapper script given to <see cref="ChromiumLauncher"/> as the browser, which runs <c>exec
    /// harness --fake-chromium "$@"</c> (with <c>DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1</c> exported where there is no
    /// libicu, since the launcher gives the browser none of the server's environment). Answers Google Messages'
    /// configuration page only (<see cref="DefaultPages"/>): it checks the descriptors, the environment and the profile
    /// folder on Linux, not the renewal's endings, which the harness checks in process.
    /// </summary>
    public static bool IsChild(string[] args) => args.Length > 0 && args[0] == "--fake-chromium";

    /// <summary>The browser's side of the pipe, as a child process on Linux: commands on descriptor 3, answers on
    /// descriptor 4.</summary>
    public static async Task<int> RunChildAsync(string[] args)
    {
        var profile = args.FirstOrDefault(arg => arg.StartsWith("--user-data-dir=", StringComparison.Ordinal))?["--user-data-dir=".Length..];
        if (profile is null) return 2;
        using var input = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(3, ownsHandle: true), FileAccess.Read);
        using var output = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(4, ownsHandle: true), FileAccess.Write);
        // The script a child knows: Google Messages' configuration page signs in and sets a renewed timestamp cookie,
        // as the real page does.
        await new Core(DefaultPages, profile, false, (_, _) => { }).RunAsync(input, output, CancellationToken.None);
        return 0;
    }

    public static FakePage? DefaultPages(string url) => url == "https://messages.google.com/web/config"
        ? new FakePage(Sets: [new FakeCookie("__Secure-1PSIDTS", "renewed-synthetic", ".google.com", DateTimeOffset.UtcNow.AddDays(365).ToUnixTimeSeconds())])
        : null;

    private sealed class Core(Func<string, FakePage?> pages, string profileFolder, bool silent, Action<string, JsonNode?> record, bool ignoresClose = false, Action<string, string?>? recordSession = null)
    {
        private const string Target = "FAKE-TARGET", Session = "FAKE-SESSION";
        private readonly List<FakeCookie> jar = Load(profileFolder);
        private Stream output = Stream.Null;
        private int request;
        // The navigation under way: its command id, the request held, and where it is headed.
        private int? navigateId;
        private string? heldRequest, heldUrl;
        private readonly Dictionary<string, string> frames = [];
        private readonly SemaphoreSlim sending = new(1, 1);

        public async Task RunAsync(Stream input, Stream answers, CancellationToken killed)
        {
            output = answers;
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            while (true)
            {
                var read = await input.ReadAsync(buffer, killed).ConfigureAwait(false);
                if (read == 0) return;
                for (var index = 0; index < read; index++)
                {
                    if (buffer[index] != 0) { message.WriteByte(buffer[index]); continue; }
                    var command = JsonNode.Parse(Encoding.UTF8.GetString(message.ToArray()))!.AsObject();
                    message.SetLength(0);
                    if (silent) continue;
                    if (!await HandleAsync(command).ConfigureAwait(false)) return;
                }
            }
        }

        // False when the browser has closed.
        private async Task<bool> HandleAsync(JsonObject command)
        {
            var id = (int)command["id"]!;
            var method = (string)command["method"]!;
            var parameters = command["params"];
            record(method, parameters);
            recordSession?.Invoke(method, (string?)command["sessionId"]);
            switch (method)
            {
                case "Target.getTargets":
                    await AnswerAsync(id, new JsonObject { ["targetInfos"] = new JsonArray(new JsonObject { ["targetId"] = Target, ["type"] = "page", ["url"] = "about:blank" }) });
                    break;
                case "Target.attachToTarget":
                    await AnswerAsync(id, new JsonObject { ["sessionId"] = Session });
                    break;
                case "Page.getFrameTree":
                    await AnswerAsync(id, new JsonObject { ["frameTree"] = new JsonObject { ["frame"] = new JsonObject { ["id"] = Target, ["url"] = "about:blank" } } });
                    break;
                case "Network.setCookie":
                    var url = (string?)parameters!["url"];
                    var domain = (string?)parameters["domain"] ?? new Uri(url!).Host;
                    jar.RemoveAll(cookie => cookie.Name == (string)parameters["name"]! && cookie.Domain == domain);
                    jar.Add(new FakeCookie((string)parameters["name"]!, (string)parameters["value"]!, domain, (double?)parameters["expires"] ?? -1, url is not null));
                    await AnswerAsync(id, new JsonObject());
                    break;
                case "Network.getCookies":
                    var hosts = parameters!["urls"]!.AsArray().Select(item => new Uri((string)item!).Host).ToList();
                    var matching = new JsonArray();
                    foreach (var cookie in jar.Where(cookie => hosts.Any(host => Matches(cookie, host))))
                        matching.Add(new JsonObject { ["name"] = cookie.Name, ["value"] = cookie.Value, ["domain"] = cookie.Domain, ["expires"] = cookie.Expires, ["session"] = cookie.Expires < 0 });
                    await AnswerAsync(id, new JsonObject { ["cookies"] = matching });
                    break;
                case "Page.navigate":
                    navigateId = id;
                    await RequestAsync((string)parameters!["url"]!);
                    break;
                case "Fetch.continueRequest":
                    await AnswerAsync(id, new JsonObject());
                    var continued = (string)parameters!["requestId"]!;
                    if (frames.Remove(continued, out _)) break;
                    if (continued == heldRequest) await ArriveAsync(heldUrl!);
                    break;
                case "Fetch.failRequest":
                    await AnswerAsync(id, new JsonObject());
                    // A refused load is recorded by its address, synthetic like everything here, for the checks.
                    if (frames.Remove((string)parameters!["requestId"]!, out var refused)) { record("fake.refused", JsonValue.Create(refused)); break; }
                    if ((string)parameters["requestId"]! == heldRequest && navigateId is { } failed)
                    {
                        navigateId = null;
                        await AnswerAsync(failed, new JsonObject { ["frameId"] = Target, ["errorText"] = "net::ERR_BLOCKED_BY_CLIENT" });
                    }
                    break;
                case "Browser.close":
                    // A browser too busy to close: it neither answers nor writes its store, and runs on until it is
                    // ended.
                    if (ignoresClose) break;
                    // Written as Chromium writes its store on closing: lasting cookies only.
                    Save(profileFolder, jar.Where(cookie => cookie.Expires > 0));
                    await AnswerAsync(id, new JsonObject());
                    return false;
                case "Network.getAllCookies":
                    var every = new JsonArray();
                    foreach (var cookie in jar)
                        every.Add(new JsonObject { ["name"] = cookie.Name, ["value"] = cookie.Value, ["domain"] = cookie.Domain, ["expires"] = cookie.Expires, ["session"] = cookie.Expires < 0 });
                    await AnswerAsync(id, new JsonObject { ["cookies"] = every });
                    break;
                case "Target.closeTarget":
                    await AnswerAsync(id, new JsonObject { ["success"] = true });
                    break;
                case "Browser.setDownloadBehavior":
                case "Target.setDiscoverTargets":
                case "Target.setAutoAttach":
                case "Target.detachFromTarget":
                case "Runtime.runIfWaitingForDebugger":
                case "Page.enable":
                case "Fetch.enable":
                case "Page.startScreencast":
                case "Page.stopScreencast":
                case "Page.screencastFrameAck":
                case "Input.dispatchMouseEvent":
                case "Input.dispatchKeyEvent":
                case "Input.insertText":
                    await AnswerAsync(id, new JsonObject());
                    break;
                default:
                    await SendAsync(new JsonObject { ["id"] = id, ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "unknown" } });
                    break;
            }
            return true;
        }

        private static bool Matches(FakeCookie cookie, string host) => cookie.HostOnly
            ? cookie.Domain == host
            : host == cookie.Domain.TrimStart('.') || host.EndsWith(cookie.Domain.StartsWith('.') ? cookie.Domain : "." + cookie.Domain, StringComparison.Ordinal);

        private async Task RequestAsync(string url)
        {
            heldRequest = "R" + Interlocked.Increment(ref request);
            heldUrl = url;
            await EventAsync("Fetch.requestPaused", new JsonObject
            {
                ["requestId"] = heldRequest, ["frameId"] = Target, ["resourceType"] = "Document", ["request"] = new JsonObject { ["url"] = url, ["method"] = "GET" },
            });
        }

        // The held request went on: the page redirects, fails, or commits and loads.
        private async Task ArriveAsync(string url)
        {
            var page = pages(url) ?? new FakePage(Unreachable: true);
            if (page.RedirectTo is { } next) { await RequestAsync(next); return; }
            if (page.Unreachable)
            {
                await EventAsync("Page.frameNavigated", new JsonObject { ["frame"] = new JsonObject { ["id"] = Target, ["url"] = "chrome-error://chromewebdata/", ["unreachableUrl"] = url } });
                await NavigatedAsync("net::ERR_CONNECTION_REFUSED");
                await EventAsync("Page.loadEventFired", new JsonObject { ["timestamp"] = 1 });
                return;
            }
            if (page.Crashes) { await EventAsync("Inspector.targetCrashed", new JsonObject()); return; }
            foreach (var cookie in page.Sets ?? [])
            {
                jar.RemoveAll(kept => kept.Name == cookie.Name && kept.Domain == cookie.Domain);
                jar.Add(cookie);
            }
            await EventAsync("Page.frameNavigated", new JsonObject { ["frame"] = new JsonObject { ["id"] = Target, ["url"] = url } });
            await NavigatedAsync(null);
            if (page.FrameTo is { } frame) await SubrequestAsync(frame, "FAKE-CHILD-FRAME", "Document");
            // The page's own scripts and images: requests from the main frame that are not documents.
            foreach (var load in page.Loads ?? []) await SubrequestAsync(load, Target, "Script");
            if (page.OpensWindow) await EventAsync("Page.windowOpen", new JsonObject { ["url"] = url + "#popup", ["windowName"] = "", ["windowFeatures"] = new JsonArray(), ["userGesture"] = false });
            if (page.Stall) return;
            await EventAsync("Page.loadEventFired", new JsonObject { ["timestamp"] = 1 });
        }

        private async Task SubrequestAsync(string url, string frame, string kind)
        {
            var id = "F" + Interlocked.Increment(ref request);
            frames[id] = url;
            await EventAsync("Fetch.requestPaused", new JsonObject
            {
                ["requestId"] = id, ["frameId"] = frame, ["resourceType"] = kind, ["request"] = new JsonObject { ["url"] = url, ["method"] = "GET" },
            });
        }

        private async Task NavigatedAsync(string? error)
        {
            if (navigateId is not { } id) return;
            navigateId = null;
            var answer = new JsonObject { ["frameId"] = Target, ["loaderId"] = "L" };
            if (error is not null) answer["errorText"] = error;
            await AnswerAsync(id, answer);
        }

        // ---- The browser acting on its own (FakeChromium's controls) ----

        private int ackId;

        public Task PushFrameAsync(string jpegBase64, int width, int height) => EventAsync("Page.screencastFrame", new JsonObject
        {
            ["data"] = jpegBase64,
            ["metadata"] = new JsonObject { ["offsetTop"] = 0, ["pageScaleFactor"] = 1, ["deviceWidth"] = width, ["deviceHeight"] = height, ["scrollOffsetX"] = 0, ["scrollOffsetY"] = 0 },
            ["sessionId"] = Interlocked.Increment(ref ackId),
        });

        public Task NavigateAsync(string url) => RequestAsync(url);

        public Task PopupAsync() => SendAsync(new JsonObject
        {
            ["method"] = "Target.targetCreated",
            ["params"] = new JsonObject { ["targetInfo"] = new JsonObject { ["targetId"] = "FAKE-POPUP", ["type"] = "page", ["url"] = "about:blank" } },
        });

        // The browser attaches to a target it has just made (auto-attach): reported on the browser (parent null) or on
        // its parent's session.
        public Task AttachAsync(string type, string targetId, string session, bool waiting, string? parent) => SendAsync(new JsonObject
        {
            ["method"] = "Target.attachedToTarget",
            ["params"] = new JsonObject
            {
                ["sessionId"] = session, ["waitingForDebugger"] = waiting,
                ["targetInfo"] = new JsonObject { ["targetId"] = targetId, ["type"] = type, ["url"] = "about:blank" },
            },
            ["sessionId"] = parent,
        });

        // A request from an attached target, held until it is judged on that target's session.
        public Task RequestOnAsync(string url, string session, string kind)
        {
            var id = "F" + Interlocked.Increment(ref request);
            frames[id] = url;
            return SendAsync(new JsonObject
            {
                ["method"] = "Fetch.requestPaused",
                ["params"] = new JsonObject { ["requestId"] = id, ["frameId"] = "FAKE-CHILD-FRAME", ["resourceType"] = kind, ["request"] = new JsonObject { ["url"] = url, ["method"] = "GET" } },
                ["sessionId"] = session,
            });
        }

        public Task CrashAsync() => EventAsync("Inspector.targetCrashed", new JsonObject());

        private Task AnswerAsync(int id, JsonObject result) => SendAsync(new JsonObject { ["id"] = id, ["result"] = result, ["sessionId"] = Session });

        private Task EventAsync(string method, JsonObject parameters) => SendAsync(new JsonObject { ["method"] = method, ["params"] = parameters, ["sessionId"] = Session });

        private async Task SendAsync(JsonObject message)
        {
            var bytes = Encoding.UTF8.GetBytes(message.ToJsonString());
            // The controls write from the check's thread while the browser answers on its own: whole messages only.
            await sending.WaitAsync();
            try
            {
                await output.WriteAsync(bytes);
                await output.WriteAsync(new byte[] { 0 });
                await output.FlushAsync();
            }
            finally { sending.Release(); }
        }

        private static List<FakeCookie> Load(string folder)
        {
            var path = Path.Combine(folder, JarFile);
            return File.Exists(path) ? JsonSerializer.Deserialize<List<FakeCookie>>(File.ReadAllText(path)) ?? [] : [];
        }

        private static void Save(string folder, IEnumerable<FakeCookie> cookies) =>
            File.WriteAllText(Path.Combine(folder, JarFile), JsonSerializer.Serialize(cookies.ToList()));
    }
}
