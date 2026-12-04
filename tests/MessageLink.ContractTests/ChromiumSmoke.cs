using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MessageLink.App;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Server.Linux;

/// <summary> The Linux renewal browser against a real Chromium and a page served by this process on 127.0.0.1, never a
/// Google address. Run by hand, never by the harness's own run:
/// <code>
///   Linux:   harness --chromium-smoke /usr/bin/chromium [--no-sandbox] [--headed]
///   Windows: harness --chromium-smoke "C:\...\chrome.exe" --bridge node ChromiumSmoke\pipe-bridge.js [--headed]
/// </code> Windows hands a child only its standard streams too, and .NET no others, so there a small Node script moves
/// them onto the browser's descriptors 3 and 4, as the Linux launcher's shell does. The profiles are this run's own, in
/// a scratch data root, and the cookies synthetic. It prints fixed words, and a few facts about the browser as the page
/// saw it (whether it said it was headless, whether it said it was automated): what Google's pages will see.
/// </summary>
internal static class ChromiumSmoke
{
    public static bool Asked(string[] args) => args.Length > 1 && args[0] == "--chromium-smoke";

    public static async Task<int> RunAsync(string[] args)
    {
        var browserPath = args[1];
        var noSandbox = args.Contains("--no-sandbox");
        // A window instead of headless: on Linux under the launcher's Xvfb, on Windows the real Chrome, kept off every
        // screen (BridgeLauncher).
        var headed = args.Contains("--headed");
        var bridge = Array.IndexOf(args, "--bridge") is var at and >= 0 && at + 2 < args.Length ? (args[at + 1], Path.GetFullPath(args[at + 2])) : default((string, string)?);
        IChromiumLauncher launcher = bridge is { } node ? new BridgeLauncher(node.Item1, node.Item2, browserPath, noSandbox, headed) : new ChromiumLauncher(browserPath, noSandbox, headed);
        using var site = new FixtureSite();
        var failures = 0;
        void Say(string line) => Console.Out.WriteLine(line);
        void Expect(bool ok, string what) { if (!ok) failures++; Say($"{(ok ? "SMOKE ok" : "SMOKE FAIL")} {what}"); }

        ChromiumRenewalTarget Target(string path) => ChromiumRenewalTarget.Messages with
        {
            Url = site.Base + path,
            AllowNavigation = url => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host == "127.0.0.1" && uri.AbsolutePath.StartsWith("/web/", StringComparison.Ordinal),
            IsDone = url => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host == "127.0.0.1" && uri.AbsolutePath == "/web/config",
            // The fixture stands in for Google's hosts; the frame it embeds from localhost stands in for anywhere else.
            AllowLoad = url => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host == "127.0.0.1",
        };
        var path = "/web/config";
        var browser = new ChromiumGoogleBrowser(launcher, line => Say("  log " + line), _ => Target(path)) { PageBudget = TimeSpan.FromSeconds(30), Headed = headed };
        var seed = new Dictionary<string, string>
        {
            ["SID"] = "sid-synthetic", ["HSID"] = "hsid-synthetic", ["SSID"] = "ssid-synthetic", ["OSID"] = "osid-synthetic",
            ["APISID"] = "apisid-synthetic", ["SAPISID"] = "sapisid-synthetic", ["__Secure-1PSIDTS"] = "sidts-synthetic",
        };
        var clock = Stopwatch.StartNew();
        var (made, reason) = await browser.CreateProfileWithReasonAsync(GoogleSignInProfile.MessagesService, seed, CancellationToken.None);
        Expect(made is not null && made.Cookies.Count == 7 && made.Cookies["SID"] == "sid-synthetic", $"seeded profile signs in reason={(reason == "" ? "none" : reason)} cookies={made?.Cookies.Count ?? 0} ms={clock.ElapsedMilliseconds}");
        if (made is null) return 1;
        made.TransferProfileOwnership();
        var profile = made.ProfileId;
        await made.DisposeAsync();
        Say($"SMOKE page user_agent_headless={(site.UserAgent?.Contains("Headless", StringComparison.Ordinal) == true ? "yes" : site.UserAgent is null ? "unknown" : "no")} webdriver={site.WebDriver ?? "unknown"}");

        clock.Restart();
        var renewed = await browser.RefreshAsync(GoogleSignInProfile.MessagesService, profile, CancellationToken.None);
        Expect(renewed.Cookies is { Count: 7 } kept && kept["SAPISID"] == "sapisid-synthetic", $"kept profile still holds the seeded sign-in after a restart reason={(renewed.Reason == "" ? "none" : renewed.Reason)} sidts={renewed.SidtsLifetime} ms={clock.ElapsedMilliseconds}");
        renewed.Cookies?.Clear();

        path = "/web/redirect";
        var refused = await browser.RefreshAsync(GoogleSignInProfile.MessagesService, profile, CancellationToken.None);
        Expect(refused.Reason == "sign_in_needed", $"a redirect off the allowed pages is refused reason={refused.Reason}");

        path = "/web/framed";
        var framed = await browser.RefreshAsync(GoogleSignInProfile.MessagesService, profile, CancellationToken.None);
        Expect(framed.Cookies is not null, $"a frame from elsewhere inside the done page is refused and the page still ends reason={(framed.Reason == "" ? "none" : framed.Reason)}");
        framed.Cookies?.Clear();

        path = "/web/wait";
        var waiting = new ChromiumGoogleBrowser(launcher, line => Say("  log " + line), _ => Target(path)) { PageBudget = TimeSpan.FromSeconds(4), Headed = headed };
        var stalled = await waiting.RefreshAsync(GoogleSignInProfile.MessagesService, profile, CancellationToken.None);
        Expect(stalled.Reason == "incomplete", $"an allowed page that never finishes is incomplete reason={stalled.Reason}");

        var nowhere = new ChromiumGoogleBrowser(launcher, line => Say("  log " + line), _ => Target("/web/config") with { Url = "http://127.0.0.1:9/web/config" }) { Headed = headed };
        var failed = await nowhere.RefreshAsync(GoogleSignInProfile.MessagesService, profile, CancellationToken.None);
        Expect(failed.Reason == "load_failed", $"an address that cannot be reached is load_failed reason={failed.Reason}");

        // The browser follows its pipe: closed without being asked to close, it ends by itself (the server dying ends
        // its browser).
        if (GoogleSignInProfile.TryOpen(profile, out var opened, GoogleSignInProfile.MessagesService) && opened is not null)
        {
            var running = launcher.Launch(opened.Path);
            // Fixed: the real browser has to finish starting before its pipe is closed, and nothing signals that it has.
            await Task.Delay(1500);
            clock.Restart();
            running.ToBrowser.Dispose();
            var ended = await Task.WhenAny(running.Exited, Task.Delay(Waits.Patience)) == running.Exited;
            Expect(ended, $"the browser ends when its pipe closes ms={clock.ElapsedMilliseconds}");
            await running.DisposeAsync();
        }
        await GoogleSignInProfile.DeleteAsync(profile, GoogleSignInProfile.MessagesService);
        Say(failures == 0 ? "SMOKE ALL ok" : $"SMOKE {failures} failed");
        return failures == 0 ? 0 : 1;
    }

    // The Windows stand-in for the Linux launcher's shell: node moves its standard streams onto the browser's
    // descriptors 3 and 4.
    private sealed class BridgeLauncher(string node, string script, string browser, bool noSandbox, bool headed) : IChromiumLauncher
    {
        public IChromiumProcess Launch(string profileFolder)
        {
            var start = new ProcessStartInfo(node) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
            start.ArgumentList.Add(script);
            start.ArgumentList.Add(browser);
            foreach (var argument in ChromiumLauncher.Arguments(profileFolder, noSandbox, headed)) start.ArgumentList.Add(argument);
            // A window on this PC would sit over the user's work: far off every screen instead (the last of a repeated
            // switch wins).
            if (headed) { start.ArgumentList.Add("--window-position=-32000,-32000"); start.ArgumentList.Add("--window-size=800,600"); }
            var process = Process.Start(start)!;
            return new Running(process);
        }

        private sealed class Running(Process process) : IChromiumProcess
        {
            public Stream FromBrowser { get; } = process.StandardOutput.BaseStream;
            public Stream ToBrowser { get; } = process.StandardInput.BaseStream;
            public Task Exited { get; } = process.WaitForExitAsync();
            public void Kill() { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception) { } }
            public async ValueTask DisposeAsync()
            {
                Kill();
                try { await Exited.WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
                process.Dispose();
            }
        }
    }

    // A few pages on 127.0.0.1, enough for the renewal's endings. It records what the browser said about itself and
    // nothing else.
    private sealed class FixtureSite : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();

        public FixtureSite()
        {
            listener.Start();
            _ = Task.Run(AcceptAsync);
        }

        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public string Base => $"http://127.0.0.1:{Port}";
        public string? UserAgent { get; private set; }
        public string? WebDriver { get; private set; }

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
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                        if (line.StartsWith("User-Agent:", StringComparison.OrdinalIgnoreCase) && first.Contains("/web/config", StringComparison.Ordinal)) UserAgent = line[11..].Trim();
                    var target = first.Split(' ')[1];
                    var (status, headers, body) = target switch
                    {
                        // Written into the page as an image, so the page's load waits for it and the answer is in
                        // before the renewal reads the cookies.
                        "/web/config" => ("200 OK", "", "<!doctype html><title>config</title><script>document.write('<img src=\"/probe?webdriver=' + navigator.webdriver + '\">')</script><p>done</p>"),
                        "/web/framed" => ("302 Found", "Location: /web/config-framed\r\n", ""),
                        "/web/config-framed" => ("302 Found", "Location: /web/config?framed\r\n", ""),
                        "/web/redirect" => ("302 Found", "Location: /signin\r\n", ""),
                        "/web/wait" => ("200 OK", "", "<!doctype html><title>wait</title><p>an allowed page that is not the end</p>"),
                        _ when target.StartsWith("/probe?webdriver=", StringComparison.Ordinal) => ("204 No Content", "", ""),
                        _ when target.StartsWith("/web/config?framed", StringComparison.Ordinal) => ("200 OK", "", $"<!doctype html><title>config</title><iframe src=\"http://localhost:{Port}/elsewhere\"></iframe>"),
                        _ => ("200 OK", "", "<!doctype html><title>elsewhere</title>"),
                    };
                    if (target.StartsWith("/probe?webdriver=", StringComparison.Ordinal)) WebDriver = target["/probe?webdriver=".Length..];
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
