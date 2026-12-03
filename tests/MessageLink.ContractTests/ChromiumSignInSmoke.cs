using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using MessageLink.App;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Protocol;
using MessageLink.Server.Linux;

/// <summary> The sign-in's browser against a real Chromium and pages served by this process on 127.0.0.1, never a
/// Google address, a real cookie or a real keystroke. Run by hand, never by the harness's own run:
/// <code>
///   harness --chromium-signin-smoke "C:\...\chrome.exe" [--headless]
/// </code> It starts the browser as the server does (DevTools on a loopback port it picks, no pipe, headed), reads
/// DevToolsActivePort, connects over a WebSocket, and drives <see cref="ChromiumSignInDriver"/> with a person's part
/// played by this run: it waits for the first screencast picture, clicks a field, types a synthetic string with
/// Input.insertText, presses Enter, and the page's form posts to a /web/config that sets synthetic cookies. It reports
/// what the page saw of the browser (<c>navigator.webdriver</c>, the user agent) and prints fixed words only. The
/// window is placed far off every screen (the last of a repeated switch wins) so it does not sit over anyone's work;
/// <c>--headless</c> is the fallback.
/// </summary>
internal static class ChromiumSignInSmoke
{
    public static bool Asked(string[] args) => args.Length > 1 && args[0] == "--chromium-signin-smoke";

    public static async Task<int> RunAsync(string[] args)
    {
        var browserPath = args[1];
        var headless = args.Contains("--headless");
        var failures = 0;
        void Say(string line) => Console.Out.WriteLine(line);
        void Expect(bool ok, string what) { if (!ok) failures++; Say($"{(ok ? "SMOKE ok" : "SMOKE FAIL")} {what}"); }

        using var site = new Site();
        if (Environment.GetEnvironmentVariable("SMOKE_NOCDP") == "1")
        {
            // By hand: the page's view of the browser started as the server does, with nothing connected to its
            // DevTools port.
            StartUrl = site.Base + "/web/login";
            var bare = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.MessagesService);
            var alone = new DirectLauncher(browserPath, headless).LaunchSignIn(bare.Path);
            await Task.Delay(6000);
            var seen = site.WebDriver ?? "unknown";
            Say($"SMOKE page webdriver={seen} (no DevTools client)");
            await alone.DisposeAsync();
            await bare.DeleteAsync();
            return 0;
        }
        var profile = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.MessagesService);
        var launcher = new DirectLauncher(browserPath, headless);
        IChromiumSignInProcess? process = null;
        CdpConnection? cdp = null;
        try
        {
            RemoteGoogleSignIn.PreparePreferences(profile.Path);
            var clock = Stopwatch.StartNew();
            process = launcher.LaunchSignIn(profile.Path);
            cdp = await process.ConnectAsync(new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token);
            Expect(true, $"DevTools reached over a loopback WebSocket ms={clock.ElapsedMilliseconds}");
            var cookieTarget = ChromiumRenewalTarget.Messages with
            {
                Url = site.Base + "/web/config",
                CookieUrls = [site.Base + "/web/config"],
                ReadCookie = (name, domain, value) => GoogleSignInRules.CookieNames.Contains(name, StringComparer.Ordinal) && domain.TrimStart('.') == "127.0.0.1" && value.Length > 0 ? value : null,
            };
            var pages = new SignInPages(site.Base + "/web/login", url => Local(url, "/web/"), url => Local(url, "/"), url => Local(url, "/web/config"), _ => false, cookieTarget);
            var driver = new ChromiumSignInDriver(cdp, pages);
            var output = new Output();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            clock.Restart();
            var run = driver.RunAsync(output, 1280, 800, limit.Token);

            var first = await Task.WhenAny(Wait(() => output.Count > 0), run);
            Expect(output.Count > 0, $"the first screencast picture arrived frames={output.Count} view={output.ViewWidth}x{output.ViewHeight} jpeg_bytes={output.FirstBytes} ms={clock.ElapsedMilliseconds}");
            if (output.Count == 0) { limit.Cancel(); return 1; }
            // The picture is a JPEG (its first bytes), and the page's size is what pointer positions are in.
            Expect(output.FirstIsJpeg && output.ViewWidth > 300 && output.ViewHeight > 200, "the picture is a JPEG and the page has a size");

            // The person's part: click the field (the page puts it at 100,100 and 300 by 40), type into it, and press
            // Enter.
            await driver.InputAsync([
                new RemoteSignInInput(RemoteSignIn.Mouse, "mouseMoved", 250, 120, "none", 0, 0),
                new RemoteSignInInput(RemoteSignIn.Mouse, "mousePressed", 250, 120, "left", 1, 1),
                new RemoteSignInInput(RemoteSignIn.Mouse, "mouseReleased", 250, 120, "left", 0, 1),
                new RemoteSignInInput(RemoteSignIn.Text, Text: Typed),
                new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "Enter"),
                new RemoteSignInInput(RemoteSignIn.Key, "keyUp", Key: "Enter"),
            ], limit.Token);

            var result = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(40))) == run ? await run : null;
            Expect(result?.Cookies is { Count: >= 6 } found && found["SID"] == "sid-synthetic", $"the sign-in finished on the completion page and its cookies were read from that browser reason={result?.Reason ?? "timeout"} cookies={result?.Cookies?.Count ?? 0}");
            Expect(site.Submitted == Typed, "what was typed (clicked into the field, inserted as text, submitted with Enter) reached the page: " + (site.Submitted == Typed ? "yes" : "no"));
            Say($"SMOKE page webdriver={site.WebDriver ?? "unknown"} user_agent_headless={(site.UserAgent?.Contains("Headless", StringComparison.Ordinal) == true ? "yes" : site.UserAgent is null ? "unknown" : "no")}");
            Say($"SMOKE driver frames={driver.Frames} blocked={driver.Blocked} {driver.CookieWords}");
            result?.Cookies?.Clear();

            // Closed as the service closes it: asked to, and it exits by itself.
            clock.Restart();
            try { await cdp.SendAsync("Browser.close", cancellationToken: new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token); } catch (Exception) { }
            var exited = await Task.WhenAny(process.Exited, Task.Delay(TimeSpan.FromSeconds(15))) == process.Exited;
            Expect(exited, $"the browser closed by itself when asked ms={clock.ElapsedMilliseconds}");
            // What the typed text left in the profile (autofill history, form state in a saved session, history,
            // anything): every file read for it, bytes as UTF-8 and UTF-16.
            await Task.Delay(1500);
            var raw = RemoteSignInProtocolChecks.FilesHolding(profile.Path, [Typed]);
            Say($"SMOKE profile_scan before_scrub holding={raw.Count} files=[{string.Join(", ", raw)}]");
            // As the service does, once the browser has closed.
            ProfileScrub.Run(profile.Path);
            var holding = RemoteSignInProtocolChecks.FilesHolding(profile.Path, [Typed]);
            Say($"SMOKE profile_scan after_scrub holding={holding.Count} files=[{string.Join(", ", holding)}]");
            Expect(holding.Count == 0, "the typed text is in no file of the profile after the browser closed and the profile was scrubbed");
            Expect(File.Exists(Path.Combine(profile.Path, "Default", "Cookies")) || Directory.Exists(Path.Combine(profile.Path, "Default", "Network")), "its cookie store is in the profile");
        }
        finally
        {
            if (cdp is not null) await cdp.DisposeAsync();
            if (process is not null) await process.DisposeAsync();
            await profile.DeleteAsync();
        }
        Say(failures == 0 ? "SMOKE ALL ok" : $"SMOKE {failures} failed");
        return failures == 0 ? 0 : 1;
    }

    private const string Typed = "synthetic-typed-text";
    internal static string? StartUrl;

    private static bool Local(string? url, string path) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host == "127.0.0.1" && uri.AbsolutePath.StartsWith(path, StringComparison.Ordinal)
        && (path != "/web/config" || uri.AbsolutePath == "/web/config");

    private static async Task Wait(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition() && clock.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(20);
    }

    private sealed class Output : IRemoteSignInOutput
    {
        private int count;
        private volatile bool jpeg;
        private volatile int bytes, width, height;
        public int Count => Volatile.Read(ref count);
        public bool FirstIsJpeg => jpeg;
        public int FirstBytes => bytes;
        public int ViewWidth => width;
        public int ViewHeight => height;
        public void Frame(RemoteSignInFrame frame)
        {
            if (Interlocked.Increment(ref count) == 1)
            {
                var data = Convert.FromBase64String(frame.Jpeg);
                bytes = data.Length;
                jpeg = data.Length > 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;
            }
            width = frame.ViewWidth;
            height = frame.ViewHeight;
        }
        public void SignedIn() { }
    }

    // The server's launcher without its shell: DevTools on a loopback port, headed (or headless as a fallback), the
    // window far off every screen.
    private sealed class DirectLauncher(string browser, bool headless) : IChromiumSignInLauncher
    {
        public IChromiumSignInProcess LaunchSignIn(string profileFolder)
        {
            var start = new ProcessStartInfo(browser) { UseShellExecute = false };
            // SMOKE_ONLY (by hand): only these of the server's switches, to find which one a page notices. Unset: all
            // of them, as the server starts the browser.
            var only = Environment.GetEnvironmentVariable("SMOKE_ONLY")?.Split(',', StringSplitOptions.RemoveEmptyEntries);
            foreach (var argument in ChromiumLauncher.Arguments(profileFolder, noSandbox: false, headed: true, devToolsPort: true).Where(argument => !argument.StartsWith("--window-", StringComparison.Ordinal)
                && argument != "--ozone-platform=x11" && argument != "about:blank" && argument != "--password-store=basic"
                && (only is null || only.Any(word => argument.StartsWith(word, StringComparison.Ordinal))))) start.ArgumentList.Add(argument);
            if (headless) start.ArgumentList.Add("--headless=new");
            else
            {
                start.ArgumentList.Add("--window-position=-32000,-32000");
                start.ArgumentList.Add("--window-size=1280,800");
                // Windows decides a window far off every screen is hidden, and a hidden window makes no pictures; the
                // server's virtual display has no such rule.
                start.ArgumentList.Add("--disable-features=CalculateNativeWinOcclusion");
                start.ArgumentList.Add("--disable-backgrounding-occluded-windows");
                start.ArgumentList.Add("--disable-renderer-backgrounding");
            }
            start.ArgumentList.Add(StartUrl ?? "about:blank");
            return new Running(Process.Start(start)!, profileFolder);
        }

        private sealed class Running(Process process, string profileFolder) : IChromiumSignInProcess
        {
            public Task Exited { get; } = process.WaitForExitAsync();
            public void Kill() { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception) { } }
            public async ValueTask DisposeAsync()
            {
                Kill();
                try { await Exited.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
                process.Dispose();
            }

            public async Task<CdpConnection> ConnectAsync(CancellationToken cancellationToken)
            {
                var (port, path) = await DevToolsActivePort.WaitAsync(profileFolder, Exited, TimeSpan.FromSeconds(30), cancellationToken);
                var socket = new ClientWebSocket();
                await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}{path}"), cancellationToken);
                var connection = CdpConnection.OverWebSocket(socket);
                connection.Start();
                return connection;
            }
        }
    }

    // A login page with one field, a form that posts to a page that sets synthetic cookies and redirects to the
    // completion page. It records what the browser said about itself and what the form carried (synthetic text), and
    // nothing else.
    private sealed class Site : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();

        public Site()
        {
            listener.Start();
            _ = Task.Run(AcceptAsync);
        }

        public string Base => $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        public string? UserAgent { get; private set; }
        public string? WebDriver { get; private set; }
        public string? Submitted { get; private set; }

        private async Task AcceptAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(stop.Token); }
                catch (Exception) { return; }
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var reader = new StreamReader(stream, Encoding.ASCII);
                    var first = await reader.ReadLineAsync();
                    if (first is null) return;
                    string? line;
                    var length = 0;
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                    {
                        if (line.StartsWith("User-Agent:", StringComparison.OrdinalIgnoreCase)) UserAgent ??= line[11..].Trim();
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) int.TryParse(line[15..].Trim(), out length);
                    }
                    // A form posted, as Google's is: the text is in the body, not in an address the browser would keep
                    // in its history.
                    var posted = "";
                    if (length > 0)
                    {
                        var buffer = new char[length];
                        var got = 0;
                        while (got < length)
                        {
                            var read = await reader.ReadAsync(buffer, got, length - got);
                            if (read == 0) break;
                            got += read;
                        }
                        posted = new string(buffer, 0, got);
                    }
                    var target = first.Split(' ')[1];
                    string status = "200 OK", headers = "", body;
                    if (target.StartsWith("/web/login", StringComparison.Ordinal))
                        body = "<!doctype html><title>sign in</title><body style=\"margin:0\"><script>new Image().src='/probe?webdriver=' + navigator.webdriver</script>"
                            + "<form action=\"/web/submit\" method=\"post\"><input name=\"u\" type=\"text\" autocomplete=\"username\" style=\"position:absolute;left:100px;top:100px;width:300px;height:40px\"></form></body>";
                    else if (target.StartsWith("/web/submit", StringComparison.Ordinal))
                    {
                        var query = posted;
                        Submitted = Uri.UnescapeDataString(query.Split('&').FirstOrDefault(pair => pair.StartsWith("u=", StringComparison.Ordinal))?[2..] ?? "");
                        status = "302 Found";
                        headers = "Location: /web/config\r\n" + string.Concat(new[] { "SID", "HSID", "SSID", "OSID", "APISID", "SAPISID" }.Select(name => $"Set-Cookie: {name}={name.ToLowerInvariant()}-synthetic; Path=/; Max-Age=3600\r\n"));
                        body = "";
                    }
                    else if (target.StartsWith("/web/config", StringComparison.Ordinal)) body = "<!doctype html><title>config</title><p>done</p>";
                    else if (target.StartsWith("/probe?webdriver=", StringComparison.Ordinal)) { WebDriver ??= target["/probe?webdriver=".Length..]; status = "204 No Content"; body = ""; }
                    else body = "<!doctype html><title>elsewhere</title>";
                    var bytes = Encoding.UTF8.GetBytes(body);
                    var head = $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\nCache-Control: no-store\r\n{headers}\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
                    await stream.WriteAsync(bytes);
                }
                catch (Exception) { }
            }
        }

        public void Dispose()
        {
            stop.Cancel();
            listener.Stop();
        }
    }
}
