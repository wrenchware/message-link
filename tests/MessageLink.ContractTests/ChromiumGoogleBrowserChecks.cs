using System.Text.Json.Nodes;
using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using MessageLink.Server.Linux;

// Google's renewal on Linux: ChromiumGoogleBrowser against FakeChromium, a scripted stand-in for Chromium's DevTools
// pipe. No browser runs and nothing reaches a network; every cookie is synthetic. What is checked is what the Windows
// renewal promises (GoogleBrowserRecovery): the same words for the same endings, one browser at a time, only the
// target's cookies read back, a new profile deleted when it did not sign in, and nothing about a cookie in a log line.
// Plus the Linux host's opt-in: off unless MESSAGES_GOOGLE=1, and refused without a browser.
internal static class ChromiumGoogleBrowserChecks
{
    private const string Config = "https://messages.google.com/web/config";
    private const string Voice = "https://voice.google.com/";

    public static async Task RunAsync()
    {
        Arguments();
        await SeedAndRenewAsync();
        await EndingsAsync();
        await OneAtATimeAsync();
        await KeepingAccountAsync();
        await HostOptInAsync();
        await SignInQueueAsync();
        await GuardsAsync();
        await HeadedLogAndKeeperLinesAsync();
        await SweepAsync();
    }

    // Loads from outside Google's hosts are refused and counted; a new profile counts only when the browser closed by
    // itself after being asked.
    private static async Task GuardsAsync()
    {
        var lines = new List<string>();
        var fake = new FakeChromium(url => url == Config ? Signed(url)! with
        {
            FrameTo = "https://ads.example/frame",
            Loads = ["https://www.gstatic.com/a.js", "https://evil.example/b.js", "http://www.google.com/c.js", "https://accounts.google.com:8443/d.js", "https://apis.googleapis.com/e.js"],
        } : null);
        var browser = new ChromiumGoogleBrowser(fake, lines.Add);
        var (made, reason) = await browser.CreateProfileWithReasonAsync(GoogleSignInProfile.MessagesService, Seed(), CancellationToken.None);
        Check(made is not null, reason);
        var refused = fake.Sent.Where(item => item.Method == "fake.refused").Select(item => item.Params!.GetValue<string>()).ToList();
        Check(refused.Count == 4 && refused.Contains("https://ads.example/frame") && refused.Contains("https://evil.example/b.js") && refused.Contains("http://www.google.com/c.js")
            && refused.Contains("https://accounts.google.com:8443/d.js"), string.Join(" ", refused));
        Check(lines.Single().EndsWith(" blocked=4 headed=no", StringComparison.Ordinal) && !lines.Single().Contains("example", StringComparison.Ordinal), lines.Single());
        made!.TransferProfileOwnership();
        await made.DisposeAsync();
        await browser.DeleteProfileAsync(made.ProfileId, GoogleSignInProfile.MessagesService);

        // Asked to close, it neither answers nor exits: it is ended at the budget with its store unwritten, so the
        // seeded profile is not kept, and a renewal hands its cookies on but says the profile did not keep them.
        lines.Clear();
        var busy = new FakeChromium(Signed) { IgnoresClose = true };
        var stubborn = new ChromiumGoogleBrowser(busy, lines.Add) { CloseBudget = TimeSpan.FromMilliseconds(200) };
        var before = Profiles(GoogleSignInProfile.MessagesService);
        var (unsaved, why) = await stubborn.CreateProfileWithReasonAsync(GoogleSignInProfile.MessagesService, Seed(), CancellationToken.None);
        Check(unsaved is null && why == "browser_slow" && Profiles(GoogleSignInProfile.MessagesService).SetEquals(before) && busy.Running == 0, why);
        Check(lines.Single().Contains(" outcome=browser_slow ", StringComparison.Ordinal) && lines.Single().Contains(" saved=no ", StringComparison.Ordinal), lines.Single());
        var kept = await new ChromiumGoogleBrowser(new FakeChromium(Signed), _ => { }).CreateProfileWithReasonAsync(GoogleSignInProfile.MessagesService, Seed(), CancellationToken.None);
        try
        {
            lines.Clear();
            var renewed = await stubborn.RefreshAsync(GoogleSignInProfile.MessagesService, kept.Result!.ProfileId, CancellationToken.None);
            Check(renewed.Cookies is not null && lines.Single().Contains(" outcome=ok ", StringComparison.Ordinal) && lines.Single().Contains(" saved=no ", StringComparison.Ordinal), lines.Single());
            renewed.Cookies!.Clear();
        }
        finally
        {
            kept.Result!.TransferProfileOwnership();
            await kept.Result.DisposeAsync();
            await GoogleSignInProfile.DeleteAsync(kept.Result.ProfileId, GoogleSignInProfile.MessagesService);
        }
        Console.WriteLine("PASS The Linux Google browser refuses and counts every load but the page's own from outside Google's HTTPS hosts, and keeps a new profile only when the browser closed by itself after being asked");
    }

    // A run says whether the browser was headed (the switch is the host's, the words are the run's), and the keeper's
    // renewal lines, which the sign-in history keeps in a file inside the container, also reach the server's standard
    // output, timed as the server's own lines are, with the same words.
    private static async Task HeadedLogAndKeeperLinesAsync()
    {
        var lines = new List<string>();
        var headed = new ChromiumGoogleBrowser(new FakeChromium(Signed), lines.Add) { Headed = true };
        var (made, reason) = await headed.CreateProfileWithReasonAsync(GoogleSignInProfile.MessagesService, Seed(), CancellationToken.None);
        Check(made is not null, reason);
        try
        {
            Check(lines.Single().StartsWith("google browser service=GoogleMessages seeded=yes outcome=ok ms=", StringComparison.Ordinal)
                && lines.Single().EndsWith(" rotated=yes saved=yes blocked=0 headed=yes", StringComparison.Ordinal), lines.Single());
        }
        finally
        {
            made!.TransferProfileOwnership();
            await made.DisposeAsync();
            await headed.DeleteProfileAsync(made.ProfileId, GoogleSignInProfile.MessagesService);
        }

        var mirrored = new List<string>();
        Check(GoogleMessagesLog.HistoryMirror is null, "the mirror is set outside the server");
        GoogleMessagesLog.HistoryMirror = line => { lock (mirrored) mirrored.Add(line); };
        try
        {
            const string renewed = "browser early=renewed changed=[__Secure-1PSIDTS,__Secure-3PSIDTS] sidts_lifetime_min=525599 mirror-check";
            GoogleMessagesLog.Write("browser early=starting age_min=110 mirror-check");
            GoogleMessagesLog.Write(renewed);
            GoogleMessagesLog.Write("sign_in saved minted=yes changed=[SID] mirror-check");
            // Not history: a conversation's own line stays out of the sign-in history, and so out of the mirror.
            GoogleMessagesLog.Write("history chat=abc returned=50 mirror-check");
            GoogleMessagesLog.Flush();
            string[] ours;
            lock (mirrored) ours = mirrored.Where(line => line.Contains("mirror-check", StringComparison.Ordinal)).ToArray();
            Check(ours.Length == 3 && ours.All(line => System.Text.RegularExpressions.Regex.IsMatch(line, "^\\d\\d:\\d\\d:\\d\\d\\.\\d{3} (browser early=|sign_in ).*\n$")), string.Join(" | ", ours));
            Check(ours[1][13..] == renewed + "\n" && !ours.Any(line => line.Contains("history chat", StringComparison.Ordinal)), string.Join(" | ", ours));
            // The file inside the container keeps them too.
            Check(File.ReadAllLines(GoogleMessagesLog.HistoryFile).Count(line => line.EndsWith(renewed, StringComparison.Ordinal)) == 1);
        }
        finally { GoogleMessagesLog.HistoryMirror = null; }
        // Only the Linux server sets it, and before its first line, beside the server log's own mirror; the window does
        // not.
        var program = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.Server.Linux", "Program.cs")).ReplaceLineEndings("\n");
        Check(program.IndexOf("GoogleMessagesLog.HistoryMirror = Console.Out.Write;", StringComparison.Ordinal) > program.IndexOf("AppLog.Mirror = Console.Out.Write;", StringComparison.Ordinal)
            && program.IndexOf("GoogleMessagesLog.HistoryMirror = Console.Out.Write;", StringComparison.Ordinal) < program.IndexOf("LinuxServerKeys.Prepare(", StringComparison.Ordinal));
        Check(!new[] { "MessageLink.App", "MessageLink.Client" }.SelectMany(project => Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", project), "*.cs", SearchOption.AllDirectories))
            .Any(file => File.ReadAllText(file).Contains("GoogleMessagesLog.HistoryMirror", StringComparison.Ordinal)), "the window sets the mirror");
        Console.WriteLine("PASS A Linux Google browser run says headed=yes or no, and the keeper's renewal and the other sign-in history lines are mirrored to the server's standard output with their time and the same words, only on the Linux server");
    }

    // At start, every profile nothing names is deleted, and only what is shaped as a profile; counts only.
    private static async Task SweepAsync()
    {
        var service = GoogleSignInProfile.VoiceService;
        var before = Profiles(service);
        var keep = GoogleSignInProfile.CreateAttempt(service);
        var stale = new[] { GoogleSignInProfile.CreateAttempt(service), GoogleSignInProfile.CreateAttempt(service) };
        var stray = Path.Combine(AppPaths.Combine(service, "WebViewProfiles"), "not-a-profile.txt");
        File.WriteAllText(stray, "synthetic");
        try
        {
            var lines = new List<string>();
            GoogleProfileSweep.Sweep(service, keep.Id, lines.Add);
            Check(GoogleSignInProfile.TryOpen(keep.Id, out _, service) && stale.All(profile => !GoogleSignInProfile.TryOpen(profile.Id, out _, service)) && File.Exists(stray));
            Check(lines.SequenceEqual([$"server google profiles service={service} kept=1 removed={2 + before.Count} left=0 other=1"]), string.Join(" | ", lines));
        }
        finally
        {
            await keep.DeleteAsync();
            File.Delete(stray);
        }
        Console.WriteLine("PASS At start the Linux host deletes every Google profile nothing names, leaves anything not shaped as a profile, and logs counts only");
        await SweepMessagesAsync();
    }

    // Google Messages' sweep deletes only what it positively knows nothing names: a pointer (or pairing) it cannot read
    // deletes nothing.
    private static async Task SweepMessagesAsync()
    {
        var service = GoogleSignInProfile.MessagesService;
        var folder = Temporary();
        var session = Path.Combine(folder, "session.protected");
        var pointer = Path.Combine(folder, "browser-profile");
        File.WriteAllText(session, "synthetic");
        var before = Profiles(service);
        var kept = GoogleSignInProfile.CreateAttempt(service);
        var other = GoogleSignInProfile.CreateAttempt(service);
        bool Alive(GoogleSignInProfile profile) => GoogleSignInProfile.TryOpen(profile.Id, out _, service);
        try
        {
            var lines = new List<string>();
            File.WriteAllText(pointer, kept.Id + "\n");
            // A pointer that is there but cannot be read (held open by another without sharing, as a permission or disk
            // fault would refuse it).
            using (new FileStream(pointer, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Check(!LinuxGoogle.ReadPointer(pointer, out _));
                LinuxGoogle.SweepMessages(session, pointer, lines.Add);
            }
            Check(Alive(kept) && Alive(other) && lines.SequenceEqual([$"browser sweep skipped reason=pointer_unreadable service={service}"]), string.Join(" | ", lines));
            // Off Windows, the fault as it is reported: a pointer its owner may not read.
            if (!OperatingSystem.IsWindows())
            {
                lines.Clear();
                File.SetUnixFileMode(pointer, UnixFileMode.None);
                try { LinuxGoogle.SweepMessages(session, pointer, lines.Add); }
                finally { File.SetUnixFileMode(pointer, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
                // Root reads it anyway; then the sweep may go on, and keeps the profile it names.
                Check(Alive(kept) && (Alive(other) || Environment.UserName == "root"), string.Join(" | ", lines));
                if (!Alive(other)) other = GoogleSignInProfile.CreateAttempt(service);
            }
            // A pointer that does not hold an id cannot say which profile it meant: nothing is deleted either.
            lines.Clear();
            File.WriteAllText(pointer, "not an id");
            LinuxGoogle.SweepMessages(session, pointer, lines.Add);
            Check(Alive(kept) && Alive(other) && lines.Single().StartsWith("browser sweep skipped reason=pointer_unreadable", StringComparison.Ordinal));
            // A pairing whose presence cannot be told (its folder stands where a file is expected to be listed from)
            // deletes nothing.
            lines.Clear();
            File.WriteAllText(pointer, kept.Id);
            Check(LinuxGoogle.Presence(Path.Combine(session, "inside")) is null);
            LinuxGoogle.SweepMessages(Path.Combine(session, "inside"), pointer, lines.Add);
            Check(Alive(kept) && Alive(other) && lines.SequenceEqual([$"browser sweep skipped reason=session_unreadable service={service}"]), string.Join(" | ", lines));
            // Read, with the pairing there: only what it does not name goes.
            lines.Clear();
            LinuxGoogle.SweepMessages(session, pointer, lines.Add);
            Check(Alive(kept) && !Alive(other) && lines.SequenceEqual([$"server google profiles service={service} kept=1 removed={1 + before.Count} left=0 other=0"]), string.Join(" | ", lines));
            // No pointer at all, or no pairing: positively nothing kept.
            File.Delete(pointer);
            Check(LinuxGoogle.ReadPointer(pointer, out var none) && none is null && LinuxGoogle.Presence(pointer) == false);
            lines.Clear();
            LinuxGoogle.SweepMessages(session, pointer, lines.Add);
            Check(!Alive(kept) && lines.SequenceEqual([$"server google profiles service={service} kept=0 removed=1 left=0 other=0"]), string.Join(" | ", lines));
        }
        finally
        {
            await kept.DeleteAsync();
            await other.DeleteAsync();
            Directory.Delete(folder, true);
        }
        Console.WriteLine("PASS Google Messages' start-time sweep deletes nothing when its pointer or pairing exists but cannot be read, and with them read deletes only the profiles the pointer does not name");
    }

    // The keeper's decisions are a single thread's: the queue runs work in order, and an await inside it comes back to
    // it.
    private static async Task SignInQueueAsync()
    {
        var lines = new List<string>();
        using var queue = new SerialQueue("sign-in check", lines.Add);
        var order = new List<int>();
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Check(queue.TryEnqueue(() => order.Add(1)) && queue.TryEnqueue(() => throw new InvalidOperationException("synthetic")));
        Check(queue.TryEnqueue(async () =>
        {
            order.Add(2);
            await Task.Delay(20);
            done.TrySetResult(queue.OnThread);
        }));
        Check(await Within(done.Task) && order.SequenceEqual([1, 2]) && !queue.OnThread, "an await left the queue's thread");
        Check(lines.SequenceEqual(["server sign-in queue failed type=InvalidOperationException"]), string.Join(" | ", lines));
        queue.Dispose();
        Check(!queue.TryEnqueue(() => { }), "a closed queue took work");
        // The Google helper follows the server's death on Linux, as Messenger's does.
        var watch = File.ReadAllText(Path.Combine(RepositoryRoot(), "helpers", "GoogleMessages", "helper", "parentwatch_linux.go"));
        Check(watch.StartsWith("//go:build linux", StringComparison.Ordinal) && watch.Contains("PR_SET_PDEATHSIG", StringComparison.Ordinal) && watch.Contains("MESSAGES_HELPER_PARENT_PID", StringComparison.Ordinal));
        Console.WriteLine("PASS The Linux sign-in keeper's queue runs work in order on one thread, brings awaits back to it, survives a failing item with its type logged, refuses work once closed; and the Google helper ends with the server");
    }

    private static void Arguments()
    {
        var folder = Path.Combine(Path.GetTempPath(), "profile");
        var plain = ChromiumLauncher.Arguments(folder, noSandbox: false);
        Check(plain.Contains("--remote-debugging-pipe") && plain.Contains("--user-data-dir=" + folder) && plain.Contains("--headless=new") && plain[^1] == "about:blank");
        // No port, no address, nothing that hides what the browser is or changes who it says it is.
        foreach (var word in new[] { "--remote-debugging-port", "--remote-debugging-address", "--enable-automation", "--user-agent", "--disable-blink-features" })
            Check(!plain.Any(argument => argument.StartsWith(word, StringComparison.Ordinal)), "the browser is started with " + word);
        Check(!plain.Contains("--no-sandbox") && ChromiumLauncher.Arguments(folder, noSandbox: true).Contains("--no-sandbox"));
        // The pipes become descriptors 3 and 4 before the standard ones are pointed away, and the arguments never pass
        // through the shell's parsing.
        Check(ChromiumLauncher.Shell == "exec setsid \"$0\" \"$@\" 3<&0 4>&1 0</dev/null 1>/dev/null 2>/dev/null");
        Console.WriteLine("PASS The Linux Google browser is started on a DevTools pipe with no debugging port or address, no automation or identity switches, and without its sandbox only when asked");
        Headed(folder, plain);
    }

    // The headed form: the same browser without --headless, on an Xvfb of its own that listens on no TCP port, shares
    // the browser's process group, and is named to the browser alone.
    private static void Headed(string folder, IReadOnlyList<string> headless)
    {
        var headed = ChromiumLauncher.Arguments(folder, noSandbox: true, headed: true);
        Check(!headed.Any(argument => argument.StartsWith("--headless", StringComparison.Ordinal)) && headless.Contains("--headless=new"), "the headed browser is headless, or the headless one is not");
        Check(headed.Contains("--remote-debugging-pipe") && headed.Contains("--user-data-dir=" + folder) && headed.Contains("--no-sandbox") && headed.Contains("--disable-gpu")
            && headed.Contains("--ozone-platform=x11") && headed[^1] == "about:blank");
        // Everything else is the headless list's: only the head differs, and it still has no port, no address, no
        // identity or automation switch.
        Check(headed.Where(argument => !argument.StartsWith("--window-", StringComparison.Ordinal) && argument != "--ozone-platform=x11" && argument != "--no-sandbox")
            .SequenceEqual(headless.Where(argument => !argument.StartsWith("--headless", StringComparison.Ordinal) && argument != "about:blank").Append("about:blank")));
        foreach (var word in new[] { "--remote-debugging-port", "--remote-debugging-address", "--enable-automation", "--user-agent", "--disable-blink-features", "--display" })
            Check(!headed.Any(argument => argument.StartsWith(word, StringComparison.Ordinal)), "the headed browser is started with " + word);
        // The display never travels as an argument or in the server's environment: only the one command line that
        // starts the browser sets it.
        Check(!headed.Any(argument => argument.Contains("DISPLAY", StringComparison.OrdinalIgnoreCase)));
        Check(ChromiumLauncher.Shell == "exec setsid \"$0\" \"$@\" 3<&0 4>&1 0</dev/null 1>/dev/null 2>/dev/null" && !ChromiumLauncher.Shell.Contains("DISPLAY", StringComparison.Ordinal)
            && !ChromiumLauncher.Shell.Contains("Xvfb", StringComparison.Ordinal), "the headless shell changed");

        var shell = ChromiumLauncher.HeadedShell;
        var script = ChromiumLauncher.HeadedScript;
        // Its own session first, like the headless one, so ending the group ends the display with the browser; the
        // script sits in single quotes whole.
        Check(shell.StartsWith("exec setsid /bin/sh -c '", StringComparison.Ordinal) && shell.EndsWith("' \"$0\" \"$@\"", StringComparison.Ordinal) && !script.Contains('\''), "the script is not quotable");
        var lines = script.TrimEnd('\n').Split('\n');
        // DevTools on 3 and 4 and the standard ones away before anything else starts, so nothing started after inherits
        // the server's pipes.
        Check(lines[0] == "exec 3<&0 4>&1 0</dev/null 1>/dev/null 2>/dev/null", lines[0]);
        var xvfb = lines.Single(line => line.StartsWith("Xvfb ", StringComparison.Ordinal));
        Check(xvfb.Contains(" -nolisten tcp ", StringComparison.Ordinal) && xvfb.Contains(" -displayfd 5 ", StringComparison.Ordinal) && xvfb.Contains("-screen 0 1280x800x24", StringComparison.Ordinal)
            && xvfb.Contains(" 3<&- 4<&- ", StringComparison.Ordinal) && xvfb.EndsWith(" &", StringComparison.Ordinal), xvfb);
        Check(!script.Contains(" -listen", StringComparison.Ordinal) && !script.Contains(" -ac", StringComparison.Ordinal) && !script.Contains("xhost", StringComparison.Ordinal) && !script.Contains(" -retro", StringComparison.Ordinal));
        // No fixed display number is guessed; Xvfb says which it took, and a run that gets none ends without starting
        // the browser anywhere.
        Check(!System.Text.RegularExpressions.Regex.IsMatch(script, "Xvfb :\\d") && !System.Text.RegularExpressions.Regex.IsMatch(script, "DISPLAY=\":?\\d"));
        Check(lines.Any(line => line.StartsWith("case \"$number\" in \"\"|*[!0-9]*)", StringComparison.Ordinal) && line.Contains("exit 71", StringComparison.Ordinal)));
        // DISPLAY exactly once, as a prefix of the one command that runs the browser; the end of the run ends the
        // display.
        Check(System.Text.RegularExpressions.Regex.Matches(script, "DISPLAY").Count == 1 && lines.Contains("DISPLAY=\":$number\" \"$0\" \"$@\""));
        Check(Array.IndexOf(lines, "DISPLAY=\":$number\" \"$0\" \"$@\"") > Array.IndexOf(lines, lines.Single(line => line.StartsWith("case ", StringComparison.Ordinal)))
            && lines.Contains("kill \"$xvfb\" 2>/dev/null") && lines.Contains("wait \"$xvfb\" 2>/dev/null") && lines[^1] == "exit \"$status\"");
        // The launcher's own environment names no display, and Xvfb is looked for only where the browser's PATH looks.
        Check(ChromiumLauncher.FindXvfb(path => path == "/usr/bin/Xvfb") == "/usr/bin/Xvfb" && ChromiumLauncher.FindXvfb(_ => false) is null
            && ChromiumLauncher.FindXvfb(path => path == "/opt/x/Xvfb") is null);
        var launcher = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.Server.Linux", "GoogleBrowser", "ChromiumLauncher.cs"));
        Check(!launcher.Contains("Environment[\"DISPLAY\"]", StringComparison.Ordinal) && launcher.Contains("Start(profileFolder, HeadedShell, Arguments(profileFolder, noSandbox, headed), cookie)", StringComparison.Ordinal) && launcher.Contains("Start(profileFolder, Shell, Arguments(profileFolder, noSandbox, headed))", StringComparison.Ordinal));
        Console.WriteLine("PASS The headed Linux browser has the headless list without --headless and with X11 named, starts one Xvfb of its own with no TCP listener on a display Xvfb picks, closes the server's pipes on it, names DISPLAY to the browser alone, and ends the display with the run");
    }

    private static Dictionary<string, string> Seed() => new(StringComparer.Ordinal)
    {
        ["SID"] = "sid-synthetic", ["HSID"] = "hsid-synthetic", ["SSID"] = "ssid-synthetic", ["OSID"] = "osid-synthetic",
        ["APISID"] = "apisid-synthetic", ["SAPISID"] = "sapisid-synthetic", ["__Secure-1PSIDTS"] = "sidts-synthetic",
        // Not Google Messages' to read back: never seeded.
        ["NID"] = "nid-synthetic", ["COMPASS"] = "compass-synthetic",
    };

    private static FakePage? Signed(string url) => url == Config
        ? new FakePage(Sets: [new FakeCookie("__Secure-1PSIDTS", "renewed-synthetic", ".google.com", DateTimeOffset.UtcNow.AddDays(365).ToUnixTimeSeconds())])
        : null;

    private static async Task SeedAndRenewAsync()
    {
        var lines = new List<string>();
        var fake = new FakeChromium(Signed);
        var browser = new ChromiumGoogleBrowser(fake, line => { lock (lines) lines.Add(line); });
        var (made, reason) = await browser.CreateProfileWithReasonAsync(GoogleSignInProfile.MessagesService, Seed(), CancellationToken.None);
        Check(made is not null && reason == "", "a seeded profile did not sign in: " + reason);
        var profileId = made!.ProfileId;
        try
        {
            Check(made.Cookies["SID"] == "sid-synthetic" && made.Cookies["OSID"] == "osid-synthetic" && made.Cookies["__Secure-1PSIDTS"] == "renewed-synthetic"
                && !made.Cookies.ContainsKey("NID") && !made.Cookies.ContainsKey("COMPASS"), "the cookies read back are not the target's");
            Check(browser.HasProfile(profileId, GoogleSignInProfile.MessagesService) && !browser.HasProfile(profileId));
            // Seeded where Google keeps them: the account's on the whole domain, the service's own on its host alone;
            // each kept a year, so a closing browser writes it to the profile; and only the cookies the target reads.
            var seeded = fake.Sent.Where(item => item.Method == "Network.setCookie").Select(item => item.Params!).ToList();
            Check(seeded.Count == 7 && seeded.All(cookie => (bool)cookie["secure"]! && (double)cookie["expires"]! > DateTimeOffset.UtcNow.AddDays(399).ToUnixTimeSeconds()));
            Check(seeded.Where(cookie => (string)cookie["name"]! != "OSID").All(cookie => (string?)cookie["domain"] == ".google.com" && cookie["url"] is null));
            Check(seeded.Single(cookie => (string)cookie["name"]! == "OSID") is var osid && (string?)osid["url"] == "https://messages.google.com/" && osid["domain"] is null);
            Check(!seeded.Any(cookie => (string)cookie["name"]! is "NID" or "COMPASS"));
            // The page is the fixed address; documents are held for checking; downloads refused; the browser asked to
            // close, so it wrote its store.
            Check(fake.Sent.Single(item => item.Method == "Page.navigate").Params!["url"]!.GetValue<string>() == Config);
            Check(fake.Sent.Single(item => item.Method == "Fetch.enable").Params!["patterns"]!.AsArray() is [{ } every] && every["resourceType"] is null
                && every["urlPattern"]!.GetValue<string>() == "*" && every["requestStage"]!.GetValue<string>() == "Request", "not every request is held for checking");
            Check(fake.Sent.Single(item => item.Method == "Browser.setDownloadBehavior").Params!["behavior"]!.GetValue<string>() == "deny");
            Check(fake.Commands.Count(method => method == "Browser.close") == 1 && fake.Running == 0);

            // Renewed from the kept profile, with nothing seeded: what the first browser wrote on closing is what the
            // second one has.
            var renewed = await browser.RefreshAsync(GoogleSignInProfile.MessagesService, profileId, CancellationToken.None);
            Check(renewed.Cookies is { } again && again["SID"] == "sid-synthetic" && again["__Secure-1PSIDTS"] == "renewed-synthetic" && renewed.Reason == "", "the kept profile lost its sign-in: " + renewed.Reason);
            Check(int.TryParse(renewed.SidtsLifetime, out var minutes) && minutes > 500_000, "the timestamp cookie's lifetime was not read: " + renewed.SidtsLifetime);
            renewed.Cookies!.Clear();
            Check(fake.Launches == 2 && fake.Commands.Count(method => method == "Network.setCookie") == 7);
            // Each run is one line of fixed words and numbers; no cookie, value or address.
            lock (lines)
            {
                Check(lines.Count == 2 && lines[0].StartsWith("google browser service=GoogleMessages seeded=yes outcome=ok ms=", StringComparison.Ordinal) && lines[0].EndsWith(" rotated=yes saved=yes blocked=0 headed=no", StringComparison.Ordinal)
                    && lines[1].StartsWith("google browser service=GoogleMessages seeded=no outcome=ok ms=", StringComparison.Ordinal) && lines[1].EndsWith(" rotated=no saved=yes blocked=0 headed=no", StringComparison.Ordinal), string.Join(" | ", lines));
                Check(!lines.Any(line => line.Contains("synthetic", StringComparison.Ordinal) || line.Contains("google.com", StringComparison.Ordinal)));
            }
            // A profile that is not there launches nothing.
            Check((await browser.RefreshAsync(GoogleSignInProfile.MessagesService, Guid.NewGuid().ToString("N"), CancellationToken.None)).Reason == "no_profile" && fake.Launches == 2);
            Check((await browser.RefreshAsync(GoogleSignInProfile.MessagesService, "../escape", CancellationToken.None)).Reason == "no_profile" && fake.Launches == 2);
            if (!OperatingSystem.IsWindows())
            {
                Check(GoogleSignInProfile.TryOpen(profileId, out var profile, GoogleSignInProfile.MessagesService) && profile is not null);
                Check((File.GetUnixFileMode(profile!.Path) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead
                    | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) == 0, "a profile folder is readable by others");
            }
        }
        finally
        {
            made.TransferProfileOwnership();
            await made.DisposeAsync();
            await browser.DeleteProfileAsync(profileId, GoogleSignInProfile.MessagesService);
        }
        Check(!browser.HasProfile(profileId, GoogleSignInProfile.MessagesService));
        Console.WriteLine("PASS The Linux Google browser seeds a new profile with only the target's cookies (account cookies domain-wide, the service's on its host, each kept 400 days), reads back only the target's, closes so the profile keeps them, renews from it unseeded, and logs fixed words only");
    }

    private static async Task EndingsAsync()
    {
        // A refresh's endings, each in the Windows renewal's word, on a kept profile that a failed refresh never
        // deletes.
        var kept = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.VoiceService);
        try
        {
            async Task<(GoogleRefreshResult Result, FakeChromium Fake)> Refresh(Func<string, FakePage?> pages, bool silent = false, bool dies = false, TimeSpan? budget = null)
            {
                var fake = new FakeChromium(pages) { Silent = silent, DiesAtStart = dies };
                var browser = new ChromiumGoogleBrowser(fake, _ => { }) { PageBudget = budget ?? TimeSpan.FromSeconds(10), CloseBudget = TimeSpan.FromMilliseconds(300) };
                return (await browser.RefreshAsync(GoogleSignInProfile.VoiceService, kept.Id, CancellationToken.None), fake);
            }

            // Voice allows only its own pages: Google sending it to the account chooser is a sign-in for someone to
            // make. The request is refused.
            var (chooser, refusing) = await Refresh(url => url == Voice ? new FakePage(RedirectTo: "https://accounts.google.com/ServiceLogin?continue=x") : null);
            Check(chooser is { Cookies: null, Reason: "sign_in_needed", SignInNeeded: true }, chooser.Reason);
            Check(refusing.Sent.Single(item => item.Method == "Fetch.failRequest").Params!["errorReason"]!.GetValue<string>() == "BlockedByClient"
                && refusing.Commands.Count(method => method == "Network.getCookies") == 1, "cookies were read after the refusal");
            // An account frame inside the page is not a navigation away from it; only the cookies Voice reads come
            // back, and only when all it needs are there.
            var (framed, framing) = await Refresh(url => url.StartsWith(Voice, StringComparison.Ordinal) ? new FakePage(FrameTo: "https://accounts.google.com/RotateCookiesPage") : null);
            Check(framed is { Cookies: null, Reason: "missing_cookies" } && framing.Commands.Count(method => method == "Fetch.continueRequest") == 2 && !framing.Commands.Contains("Fetch.failRequest"), framed.Reason);
            // A page that never finishes (still on an allowed page when the time runs out) is waiting for someone.
            var (stalled, _) = await Refresh(url => url == Voice ? new FakePage(Stall: true) : null, budget: TimeSpan.FromMilliseconds(400));
            Check(stalled.Reason == "incomplete" && stalled.SignInNeeded, stalled.Reason);
            var (unreachable, _) = await Refresh(_ => new FakePage(Unreachable: true));
            Check(unreachable.Reason == "load_failed" && !unreachable.SignInNeeded, unreachable.Reason);
            var (window, _) = await Refresh(url => url == Voice ? new FakePage(OpensWindow: true, Stall: true) : null);
            Check(window.Reason == "new_window", window.Reason);
            // A browser that never answers is a slow host, not a sign-in; one that dies or crashes is the service's
            // fixed sentence, never its own words.
            var (slow, _) = await Refresh(_ => null, silent: true, budget: TimeSpan.FromMilliseconds(400));
            Check(slow.Reason == "browser_slow" && !slow.SignInNeeded, slow.Reason);
            foreach (var (pages, dies) in new (Func<string, FakePage?>, bool)[] { (_ => null, true), (url => url == Voice ? new FakePage(Crashes: true) : null, false) })
            {
                var failure = await Catch(() => Refresh(pages, dies: dies));
                Check(failure is BackendException { Failure: BackendFailure.Unavailable } unavailable && unavailable.Message == ChromiumRenewalTarget.Voice.FailureMessage,
                    failure?.GetType().Name);
            }
            Check(GoogleSignInProfile.TryOpen(kept.Id, out _), "a failed refresh deleted the kept profile");

            // A new profile that did not sign in is deleted, once its browser has gone.
            var fake = new FakeChromium(url => url == Config ? new FakePage(RedirectTo: "https://example.invalid/signin") : null);
            var browser = new ChromiumGoogleBrowser(fake, _ => { });
            var before = Profiles(GoogleSignInProfile.MessagesService);
            var (none, why) = await browser.CreateProfileWithReasonAsync(GoogleSignInProfile.MessagesService, Seed(), CancellationToken.None);
            Check(none is null && why == "sign_in_needed" && Profiles(GoogleSignInProfile.MessagesService).SetEquals(before) && fake.Running == 0, why);

            // The caller giving up ends the browser and is told as a cancellation.
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            var waiting = new FakeChromium(url => url == Voice ? new FakePage(Stall: true) : null);
            var cancelled = await Catch(() => new ChromiumGoogleBrowser(waiting, _ => { }) { CloseBudget = TimeSpan.FromMilliseconds(200) }
                .RefreshAsync(GoogleSignInProfile.VoiceService, kept.Id, cancel.Token));
            Check(cancelled is OperationCanceledException && waiting.Running == 0, cancelled?.GetType().Name);
        }
        finally { await kept.DeleteAsync(); }
        Console.WriteLine("PASS The Linux Google browser ends as the Windows renewal does: a refused main-frame navigation is sign_in_needed, an account frame is let through, a stall incomplete, an unreachable page load_failed, a popup new_window, a silent browser browser_slow, a dead one the service's sentence; a failed new profile is deleted and a kept one never");
    }

    private static HashSet<string> Profiles(string service)
    {
        var root = AppPaths.Combine(service, "WebViewProfiles");
        return Directory.Exists(root) ? [.. Directory.EnumerateDirectories(root).Select(folder => Path.GetFileName(folder))] : [];
    }

    private static async Task OneAtATimeAsync()
    {
        var first = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.VoiceService);
        var second = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.VoiceService);
        try
        {
            var fake = new FakeChromium(url => url == Voice ? new FakePage(Stall: true) : null);
            var browser = new ChromiumGoogleBrowser(fake, _ => { }) { PageBudget = TimeSpan.FromMilliseconds(400), CloseBudget = TimeSpan.FromMilliseconds(200) };
            var results = await Task.WhenAll(browser.RefreshAsync(GoogleSignInProfile.VoiceService, first.Id, CancellationToken.None),
                browser.RefreshAsync(GoogleSignInProfile.VoiceService, second.Id, CancellationToken.None));
            Check(results.All(result => result.Reason == "incomplete") && fake.Launches == 2 && fake.MostRunning == 1, $"most running {fake.MostRunning}");
            // Waiting for the browser has its own budget: the run behind one that holds it past that is told so, and
            // starts nothing.
            var queued = new ChromiumGoogleBrowser(fake, _ => { }) { PageBudget = TimeSpan.FromMilliseconds(900), QueueBudget = TimeSpan.FromMilliseconds(250), CloseBudget = TimeSpan.FromMilliseconds(200) };
            var holding = queued.RefreshAsync(GoogleSignInProfile.VoiceService, first.Id, CancellationToken.None);
            // Fixed: the first run taking the browser gives no signal that it holds it; the second must be asked while it does.
            await Task.Delay(100);
            var behind = await queued.RefreshAsync(GoogleSignInProfile.VoiceService, second.Id, CancellationToken.None);
            Check(behind.Reason == "gate_timeout" && fake.Launches == 3, behind.Reason);
            await holding;
        }
        finally
        {
            await first.DeleteAsync();
            await second.DeleteAsync();
        }
        Console.WriteLine("PASS The Linux Google browser runs one browser at a time, each on its own profile, and a run that waits past its budget is gate_timeout without starting one");
    }

    // The host's Google account with a client's sign-in: the backend's sign-in first, then a profile of the host's own
    // seeded from the same cookies and kept as the one renewals load. The sign-in stands whatever the seeding does.
    private static async Task KeepingAccountAsync()
    {
        if (GoogleMessagesBrowserProfile.Id is not null)
        {
            Console.WriteLine("PASS (skipped) Google Messages' kept profile is in use in this run; the keeping account was not checked");
            return;
        }
        try
        {
            var inner = new SigningAccount();
            var fake = new FakeChromium(Signed);
            var account = new ProfileKeepingGoogleAccount(inner, new ChromiumGoogleBrowser(fake, _ => { }));
            var handed = Seed();
            await account.SignInAsync(handed, new Progress<string>(), CancellationToken.None);
            Check(inner.SignIns == 1 && GoogleMessagesBrowserProfile.Id is { } kept && GoogleSignInProfile.TryOpen(kept, out _, GoogleSignInProfile.MessagesService), "no profile was kept");
            Check(handed.Count == 9, "the caller's cookies were changed");
            var first = GoogleMessagesBrowserProfile.Id!;

            // A sign-in the backend refused seeds nothing.
            inner.Refuse = true;
            Check(await Catch(() => account.SignInAsync(Seed(), new Progress<string>(), CancellationToken.None)) is BackendException && fake.Launches == 1);
            inner.Refuse = false;
            // A seeding Google turns away leaves the sign-in standing and the profile kept before it in place.
            var refusing = new ProfileKeepingGoogleAccount(inner, new ChromiumGoogleBrowser(new FakeChromium(url => url == Config ? new FakePage(RedirectTo: "https://example.invalid/") : null), _ => { }));
            await refusing.SignInAsync(Seed(), new Progress<string>(), CancellationToken.None);
            Check(inner.SignIns == 3 && GoogleMessagesBrowserProfile.Id == first);
            // A new one replaces the old, which is deleted.
            await account.SignInAsync(Seed(), new Progress<string>(), CancellationToken.None);
            Check(GoogleMessagesBrowserProfile.Id is { } replaced && replaced != first && !GoogleSignInProfile.TryOpen(first, out _, GoogleSignInProfile.MessagesService));
        }
        finally
        {
            if (GoogleMessagesBrowserProfile.Id is { } left) await GoogleSignInProfile.DeleteAsync(left, GoogleSignInProfile.MessagesService);
            var pointer = AppPaths.Combine("GoogleMessages", "browser-profile");
            if (File.Exists(pointer)) File.Delete(pointer);
        }
        Console.WriteLine("PASS The Linux host keeps a Google Messages profile of its own after a client's sign-in, seeded from the same cookies; a refused sign-in seeds nothing, a refused seeding leaves the sign-in and the previous profile, and a new one replaces the old");
    }

    private sealed class SigningAccount : IGoogleMessagesAccount
    {
        public int SignIns;
        public bool Refuse;
        public GoogleMessagesAccountState State { get; } = new(false, false, false, false, null, null, false);
        public event EventHandler? Changed { add { } remove { } }
        public event EventHandler? SimsChanged { add { } remove { } }
        public event EventHandler? DefaultSmsAppChanged { add { } remove { } }
        public event EventHandler<bool>? RenumberedChanged { add { } remove { } }
        public Task SignInAsync(IReadOnlyDictionary<string, string> cookies, IProgress<string> pairingEmoji, CancellationToken cancellationToken, bool asNewDevice = false)
        {
            SignIns++;
            return Refuse ? Task.FromException(new BackendException(BackendFailure.AuthenticationRequired, $"refused")) : Task.CompletedTask;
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

    private static async Task HostOptInAsync()
    {
        static string? None(string _) => null;
        // Off unless asked for in exactly this way.
        Check(LinuxServerOptions.Parse([], None) is { Google: false, ChromiumNoSandbox: false, Chromium: "/usr/bin/chromium" });
        Check(!LinuxServerOptions.Parse([], name => name == "MESSAGES_GOOGLE" ? "true" : null).Google && !LinuxServerOptions.Parse(["--google"], None).Google);
        var on = LinuxServerOptions.Parse([], name => name switch { "MESSAGES_GOOGLE" => "1", "MESSAGES_CHROMIUM" => "/opt/chromium/chrome", "MESSAGES_CHROMIUM_NO_SANDBOX" => "1", _ => null });
        Check(on is { Google: true, Chromium: "/opt/chromium/chrome", ChromiumNoSandbox: true, ChromiumHeaded: false });
        // Headed (Xvfb) only with exactly MESSAGES_CHROMIUM_HEADED=1, as the sandbox switch is.
        Check(!LinuxServerOptions.Parse([], None).ChromiumHeaded && !LinuxServerOptions.Parse(["--headed"], None).ChromiumHeaded
            && !LinuxServerOptions.Parse([], name => name == "MESSAGES_CHROMIUM_HEADED" ? "true" : null).ChromiumHeaded
            && !LinuxServerOptions.Parse([], name => name == "MESSAGES_CHROMIUM_HEADED" ? "0" : null).ChromiumHeaded
            && !LinuxServerOptions.Parse([], name => name == "MESSAGES_CHROMIUM_HEADED" ? "" : null).ChromiumHeaded);
        var headed = LinuxServerOptions.Parse([], name => name switch { "MESSAGES_GOOGLE" => "1", "MESSAGES_CHROMIUM_HEADED" => "1", _ => null });
        Check(headed is { Google: true, ChromiumHeaded: true, ChromiumNoSandbox: false });
        Check(LinuxServerOptions.Problem(["--headed"]) is not null, "a typo for the headed switch is ignored");
        // The words the start says it with: both choices, in both states.
        Check(LinuxGoogle.EnabledLine(on) == "server google enabled sandbox=off headed=no" && LinuxGoogle.EnabledLine(headed) == "server google enabled sandbox=on headed=yes"
            && LinuxGoogle.EnabledLine(on with { ChromiumHeaded = true }) == "server google enabled sandbox=off headed=yes"
            && LinuxGoogle.EnabledLine(LinuxServerOptions.Parse([], None)) == "server google enabled sandbox=on headed=no");
        // Asked for, but with no browser (or no helper) beside it: said once and left refused.
        var keys = new LinuxServerKeys(Path.GetTempPath(), "state.key", "helper.key");
        var lines = new List<string>();
        Check(LinuxGoogle.Prepare(LinuxServerOptions.Parse([], None), keys, lines.Add) is null && lines.Count == 0);
        // Without the restore nothing would renew a sign-in it took, so it is refused first.
        Check(LinuxGoogle.Prepare(on, keys, lines.Add) is null && lines.SequenceEqual(["server google refused reason=no_restore"]));
        lines.Clear();
        // A missing browser does not refuse Google (a pairing by QR code needs none): it is said in a word and the
        // host goes on, down to the helper, which is beside the harness only when it was built.
        var absent = Path.Combine(Path.GetTempPath(), "no-browser-" + Guid.NewGuid().ToString("N"));
        var withoutBrowser = LinuxGoogle.Prepare(on with { Restore = true, ChromiumGiven = absent }, keys, lines.Add);
        Check(lines.Count == 2 && lines[0] == "server google browser=none reason=no_browser" && (withoutBrowser is null
            ? lines[1] == "server google refused reason=no_helper"
            : lines[1] == "server google enabled sandbox=off headed=no" && withoutBrowser.SignIn is null), string.Join(" | ", lines));
        // Even when headed was asked for: with no browser there is nothing to put on a display, and the line says what
        // runs.
        lines.Clear();
        var headedWithoutBrowser = LinuxGoogle.Prepare(headed with { Restore = true, ChromiumGiven = absent }, keys, lines.Add);
        Check(lines.Count == 2 && lines[0] == "server google browser=none reason=no_browser" && (headedWithoutBrowser is null || lines[1] == "server google enabled sandbox=on headed=no"), string.Join(" | ", lines));
        // Headed with no Xvfb beside it only leaves the display-based ways unavailable, in a word, before a browser
        // could fail every renewal as slow; with Xvfb present (or not asked for) it is not said.
        var browserFile = Path.Combine(Path.GetTempPath(), "fake-browser-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(browserFile, "synthetic");
        try
        {
            lines.Clear();
            var noDisplay = LinuxGoogle.Prepare(headed with { Restore = true, ChromiumGiven = browserFile }, keys, lines.Add, () => null);
            Check(lines.Count == 2 && lines[0] == "server google browser headed=no reason=no_xvfb" && (noDisplay is null
                ? lines[1] == "server google refused reason=no_helper"
                : lines[1] == "server google enabled sandbox=on headed=no" && noDisplay.SignIn is null), string.Join(" | ", lines));
            lines.Clear();
            var started = LinuxGoogle.Prepare(headed with { Restore = true, ChromiumGiven = browserFile }, keys, lines.Add, () => "/usr/bin/Xvfb");
            Check(!lines.Contains("server google browser headed=no reason=no_xvfb") && lines.Count >= 1 && (started is null
                ? lines[0] == "server google refused reason=no_helper"
                : lines[0] == "server google enabled sandbox=on headed=yes"), string.Join(" | ", lines));
            lines.Clear();
            // Not asked for: Xvfb is never looked for.
            var looked = false;
            LinuxGoogle.Prepare(on with { Restore = true, ChromiumGiven = browserFile }, keys, lines.Add, () => { looked = true; return null; });
            Check(!looked && !lines.Contains("server google browser headed=no reason=no_xvfb"));
        }
        finally { File.Delete(browserFile); }
        lines.Clear();

        // Restarts: Google's goes through only when Google Messages runs; Messenger's and Instagram's always; Voice's
        // is refused either way.
        var inner = new CountingRestarts();
        foreach (var google in new[] { false, true })
        {
            var restarts = new HostedRestarts(inner, google);
            Check((await restarts.RestartAsync(ProviderScopes.Google, false, false)).Outcome == (google ? "inner" : "refused"));
            Check((await restarts.RestartAsync(ProviderScopes.Instagram, false, false)).Outcome == "inner");
            Check((await restarts.RestartAsync(ProviderScopes.Voice("0123456789abcdef"), false, false)).Outcome == "refused");
            Check((await restarts.RestartAsync(ProviderScopes.Messenger, false, false)).Outcome == "inner");
        }

        // Composed with Google: its account keeps profiles, its connect is the backend's, Instagram runs as without it,
        // Voice stays refused, its restore is the server's own.
        var root = Temporary();
        var keysRoot = Temporary();
        LinuxServerStartup? composed = null;
        try
        {
            var (hostKeys, _) = LinuxServerKeys.Prepare(root, keysRoot, _ => { });
            var withGoogle = new LinuxGoogle(new ChromiumGoogleBrowser(new FakeChromium(_ => null), _ => { }), Path.Combine(keysRoot, LinuxGoogle.ProfilesFolder));
            composed = LinuxServerStartup.Compose(root, hostKeys!, _ => { }, restore: true, withGoogle);
            var services = composed.Host.Services;
            Check(services.GoogleAccount is ProfileKeepingGoogleAccount && services.Backend is not UnavailableGoogleBackend);
            Check((services.InstagramAccount as MessageLink.Server.LockedInstagramAccount)?.Inner is MessageLink.App.Services.Instagram.InstagramAccountLifecycle && services.VoiceAccounts is UnavailableVoiceAccounts);
            Check(ReferenceEquals(composed.Services.GetService(typeof(IGoogleBrowser)), withGoogle.Browser));
            Check(services.Restores is { } owned && owned.Owns(RestoreOnce.Google) && owned.Owns(RestoreOnce.Messenger) && owned.Owns(RestoreOnce.Instagram) && !owned.Owns(RestoreOnce.Voice));
            // The feed carries all three providers, Google's behind its own gate, and Hermes; Google Voice's joins them
            // only beside the server's Chrome (VoiceServerChecks).
            Check(ServerCompositionChecks.FeedsAre(composed.Composed, ProviderScopes.Google, ProviderScopes.Messenger, ProviderScopes.Instagram, ProviderScopes.Hermes), string.Join(",", composed.Composed.FeedScopes));
            composed.EndRestores();
        }
        finally
        {
            if (composed is not null)
            {
                composed.Host.Dispose();
                await composed.Services.DisposeAsync();
            }
            Directory.Delete(root, true);
            Directory.Delete(keysRoot, true);
        }
        // In the start itself: decided after the keys and before anything is composed; Google's helper allowed, and the
        // profiles moved to the keys volume, only when it was; the keeper started only by the restore, as on the
        // Windows server.
        var folder = Path.Combine(RepositoryRoot(), "src", "MessageLink.Server.Linux");
        var program = File.ReadAllText(Path.Combine(folder, "Program.cs")).ReplaceLineEndings("\n");
        var prepare = program.IndexOf("var google = LinuxGoogle.Prepare(options, keys, AppLog.Write);", StringComparison.Ordinal);
        var widened = program.IndexOf("if (google is not null)\n        {\n            google.UseProfilesFolder();\n            LinuxGoogle.SweepProfiles(AppLog.Write, google.VoiceKept(keys));\n            HelperConnection.Allowed = name => UnavailableProviders.Runs(name) || name == LinuxGoogle.Helper;", StringComparison.Ordinal);
        Check(prepare > program.IndexOf("LinuxServerKeys.Prepare(", StringComparison.Ordinal) && widened > prepare && program.IndexOf("new LinuxServerRun(", StringComparison.Ordinal) > widened
            // Named twice: in the widened helper rule above, and in the start's helpers line only when Google runs.
            && System.Text.RegularExpressions.Regex.Matches(program, "LinuxGoogle\\.Helper").Count == 2
            && program.Contains("var helpers = google is null ? new[] { UnavailableProviders.MessengerHelper, UnavailableProviders.InstagramHelper }", StringComparison.Ordinal),
            "Google's opt-in is not decided after the keys and before the composition");
        var startup = File.ReadAllText(Path.Combine(folder, "LinuxServerStartup.Google.cs"));
        // The feed is asked of the composed server above; Messenger's and Instagram's restore beside Google's is the
        // server's own (VoiceServerChecks restores one). The keeper is started by the restore alone.
        Check(System.Text.RegularExpressions.Regex.Matches(startup, "\\.Start\\(").Count == 1 && System.Text.RegularExpressions.Regex.Matches(startup, "StartSignInKeeper\\(").Count == 2
            && startup.IndexOf("StartSignInKeeper(stop)", StringComparison.Ordinal) > startup.IndexOf("private IStartupSignIn StartGoogle(", StringComparison.Ordinal)
            && startup.Contains("private IStartupSignIn StartGoogle(", StringComparison.Ordinal));
        Console.WriteLine("PASS The Linux host runs Google Messages only with MESSAGES_GOOGLE=1, its restore and a browser beside it; then its account keeps profiles, its connect, restore and restart are its own, Instagram runs as without it, Voice stays refused, and only its restore starts the sign-in keeper");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private sealed class CountingRestarts : IHelperRestarter
    {
        public Task<HelperRestartResult> RestartAsync(string scope, bool signingIn, bool force, string? token = null, bool settle = false) =>
            Task.FromResult(new HelperRestartResult("inner", null, 0));
    }

    private static string Temporary()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-linux-google-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static async Task<Exception?> Catch(Func<Task> call)
    {
        try { await call(); return null; }
        catch (Exception failure) { return failure; }
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ChromiumGoogleBrowserChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
