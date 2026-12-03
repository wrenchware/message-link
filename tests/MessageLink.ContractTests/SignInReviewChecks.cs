using System.Text.RegularExpressions;
using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Protocol;
using MessageLink.Server.Linux;
using static RemoteSignInChecks;

// The sign-in in the server's browser: a scrub that fails must not keep the profile; the remote sign-in is offered
// only on proof of an isolated network namespace; a headed renewal's display is closed like the sign-in's; the legacy
// hand-over cannot interleave with or overwrite a remote sign-in; a browser that did not close by itself does not
// replace the working profile; and the Windows fallback is not made with Device Bound Session Credentials off.
// Each item is its own check and all are run, so one run names every item that fails.
internal static class SignInReviewChecks
{
    public static async Task RunAsync()
    {
        var failed = new List<string>();
        async Task Item(string name, Func<Task> check)
        {
            try { await check(); }
            catch (Exception failure) { failed.Add($"{name}: {failure.GetType().Name} {failure.Message}"); Console.WriteLine($"ITEM FAIL {name}"); }
        }
        await Item("1 a failed scrub keeps no profile", ScrubFailureAsync);
        await Item("2 network proof fails closed", () => { NetworkProof(); return Task.CompletedTask; });
        await Item("3 renewals get the same display protection", () => { RenewalDisplay(); return Task.CompletedTask; });
        await Item("4 one guard, no legacy hand-over beside the remote sign-in", HandOverAsync);
        await Item("5 an unsaved browser's profile does not replace the working one", UnsavedAsync);
        await Item("6 the fallback is not made with binding off", BindingStaysOn);
        if (failed.Count > 0) throw new Exception(string.Join(" || ", failed));
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"at SignInReviewChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static bool Kept(string id) => GoogleSignInProfile.TryOpen(id, out _, GoogleSignInProfile.MessagesService);

    private static async Task<string> PreviousAsync()
    {
        var previous = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.MessagesService);
        await GoogleMessagesBrowserProfile.KeepAsync(new GoogleSignInResult(new Dictionary<string, string>(), previous));
        return previous.Id;
    }

    // Something that makes deleting a saved-session file fail: an exclusive open on Windows, a read-only folder
    // elsewhere.
    private static IDisposable Block(string sessionsFolder, string file)
    {
        if (OperatingSystem.IsWindows()) return new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        File.SetUnixFileMode(sessionsFolder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return new Unblock(sessionsFolder);
    }

    private sealed class Unblock(string folder) : IDisposable
    {
        public void Dispose() { if (!OperatingSystem.IsWindows() && Directory.Exists(folder)) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    // ---- 1 ----

    private static async Task ScrubFailureAsync()
    {
        var previous = await PreviousAsync();
        var rig = new Rig();
        IDisposable? block = null;
        string? folder = null;
        try
        {
            await rig.StartAsync(out var run);
            await rig.BrowserReadyAsync();
            folder = rig.Fake.SignInProfiles.Last();
            var sessions = Path.Combine(folder, "Default", "Sessions");
            Directory.CreateDirectory(sessions);
            var session = Path.Combine(sessions, "Session_1");
            File.WriteAllText(session, "typed-synthetic");
            File.WriteAllText(Path.Combine(folder, "Default", "History"), "typed-synthetic");
            block = Block(sessions, session);
            await rig.Fake.NavigateAsync(Config);
            var failure = await Catch(() => Within(run, 40));
            // Each store is scrubbed on its own: the one that could not be deleted does not stop the others.
            Check(!File.Exists(Path.Combine(folder, "Default", "History")), "a store that could be deleted was left because another could not");
            // And the sign-in does not go on with a profile that still holds typed form state: not paired, not kept,
            // the working profile untouched.
            Check(failure is InvalidOperationException { Message: "sign_in_profile" }, failure?.GetType().Name + " " + failure?.Message);
            Check(rig.Account.SignIns.Count == 0 && rig.Output.SignedInCount == 0, "the phone was asked");
            Check(GoogleMessagesBrowserProfile.Id == previous && Kept(previous) && GoogleMessagesBrowserProfile.Id != rig.Profile, "the kept profile changed");
            Check(rig.AllLines[^1].StartsWith("google remote_signin failed reason=not_scrubbed", StringComparison.Ordinal), rig.AllLines[^1]);
        }
        finally
        {
            block?.Dispose();
            if (folder is not null && Directory.Exists(folder)) await GoogleSignInProfile.DeleteAsync(Path.GetFileName(folder), GoogleSignInProfile.MessagesService);
            await CleanUpAsync();
        }
    }

    // ---- 5 ----

    private static async Task UnsavedAsync()
    {
        var previous = await PreviousAsync();
        var rig = new Rig();
        try
        {
            rig.Fake.IgnoresClose = true;
            await rig.StartAsync(out var run);
            await rig.BrowserReadyAsync();
            await rig.Fake.NavigateAsync(Config);
            var failure = await Catch(() => Within(run, 30));
            Check(failure is InvalidOperationException { Message: "sign_in_unsaved" }, failure?.GetType().Name + " " + failure?.Message);
            Check(rig.Account.SignIns.Count == 0 && rig.Output.SignedInCount == 0, "the phone was asked with a profile that was not written");
            Check(GoogleMessagesBrowserProfile.Id == previous && Kept(previous) && !Kept(rig.Profile), "the working profile was replaced or the attempt kept");
            Check(rig.AllLines[^1].StartsWith("google remote_signin failed reason=not_saved", StringComparison.Ordinal), rig.AllLines[^1]);
            Check(rig.Fake.Running == 0);
        }
        finally { await CleanUpAsync(); }
    }

    // ---- 2 ----

    private static void NetworkProof()
    {
        LinuxServerOptions Options(params string[] set) => LinuxServerOptions.Parse([], name => name switch
        {
            "MESSAGES_GOOGLE" => "1", "MESSAGES_CHROMIUM_HEADED" => "1",
            _ => set.Contains(name) ? "1" : null,
        });
        var launcher = new FakeChromium(_ => null);
        var lines = new List<string>();
        IChromiumSignInLauncher? Offer(LinuxServerOptions options, params string[] interfaces) { lines.Clear(); return LinuxGoogle.OfferSignIn(options, launcher, () => interfaces, lines.Add); }

        // Positive evidence only: the install script says the network is isolated, and the interfaces in view agree.
        Check(Offer(Options("MESSAGES_NETWORK_ISOLATED"), "lo", "eth0") is not null && lines.Count == 0, "an isolated network with proof was refused");
        // lo and eth0 are what a bare server with one network card shows too: without the install script's word, that
        // proves nothing.
        Check(Offer(Options(), "lo", "eth0") is null && lines.SequenceEqual(["server google remote_signin refused reason=network_unproven"]), "unproven: " + string.Join("|", lines));
        // The proof alone is not enough against interfaces that show the host's namespace.
        Check(Offer(Options("MESSAGES_NETWORK_ISOLATED"), "lo", "eth0", "docker0") is null && lines.SequenceEqual(["server google remote_signin refused reason=host_network"]), string.Join("|", lines));
        Check(Offer(Options(), "lo", "br0") is null && lines.Count == 1 && lines[0].EndsWith("reason=host_network", StringComparison.Ordinal));
        // Interfaces that cannot be read prove nothing, even with the install script's word.
        Check(Offer(Options("MESSAGES_NETWORK_ISOLATED")) is null && lines.SequenceEqual(["server google remote_signin refused reason=network_unproven"]), string.Join("|", lines));
        // An explicit override by the server's owner offers it anyway.
        Check(Offer(Options("MESSAGES_REMOTE_SIGNIN_HOST_NETWORK"), "lo", "docker0") is not null && Offer(Options("MESSAGES_REMOTE_SIGNIN_HOST_NETWORK")) is not null && lines.Count == 0);
        // The install script says it, for the Google image only (it publishes with -p on the bridge).
        var script = File.ReadAllText(Path.Combine(RepositoryRoot(), "docker", "messages-server", "install-unraid.sh")).ReplaceLineEndings("\n");
        Check(Regex.IsMatch(script, @"extra_env=\([^)]*-e MESSAGES_GOOGLE=1[^)]*-e MESSAGES_NETWORK_ISOLATED=1[^)]*\)") && !Regex.IsMatch(script, @"extra_env=\(\)[^\n]*MESSAGES_NETWORK_ISOLATED") && script.Contains("-p \"$publish\"", StringComparison.Ordinal)
            && !script.Contains("--network host", StringComparison.Ordinal), "the install script does not say the network is isolated");
    }

    // ---- 3 ----

    private static void RenewalDisplay()
    {
        var lines = ChromiumLauncher.HeadedScript.TrimEnd('\n').Split('\n');
        var xvfb = lines.Single(line => line.StartsWith("Xvfb ", StringComparison.Ordinal));
        Check(lines[0] == "exec 3<&0 4>&1 0</dev/null 1>/dev/null 2>/dev/null" && xvfb.StartsWith("Xvfb -displayfd 5 -nolisten tcp -nolisten local -auth ./.xauth ", StringComparison.Ordinal), xvfb);
        Check(lines.Contains("[ -S \"/tmp/.X11-unix/X$number\" ] || { kill \"$xvfb\" 2>/dev/null; exit 72; }") && lines.Contains("rm -f ./.xauth"));
        var launcher = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.Server.Linux", "GoogleBrowser", "ChromiumLauncher.cs")).ReplaceLineEndings("\n");
        // The headed renewal's launch writes the key, names it to the browser alone, and the key goes with the run.
        var launch = launcher[launcher.IndexOf("public IChromiumProcess Launch(", StringComparison.Ordinal)..launcher.IndexOf("public IChromiumSignInProcess LaunchSignIn(", StringComparison.Ordinal)];
        Check(launch.Contains("XAuthority.Write(", StringComparison.Ordinal) && launch.Contains("headed", StringComparison.Ordinal), "a headed renewal's launch makes no key");
        Check(Regex.IsMatch(launcher, @"XAuthority\.Delete\([^)]*\)") && launcher.Contains("start.Environment[\"XAUTHORITY\"] = xauthority;", StringComparison.Ordinal));
    }

    // ---- 4 ----

    private static async Task HandOverAsync()
    {
        // A server that offers the remote sign-in refuses the legacy cookie hand-over with a fixed word before anything
        // is done with the cookies.
        var root = Path.Combine(Path.GetTempPath(), "messages-review-" + Guid.NewGuid().ToString("N"));
        var keysRoot = Path.Combine(Path.GetTempPath(), "messages-review-keys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(keysRoot);
        LinuxServerStartup? composed = null;
        try
        {
            var (hostKeys, _) = LinuxServerKeys.Prepare(root, keysRoot, _ => { });
            var withGoogle = new LinuxGoogle(new ChromiumGoogleBrowser(new FakeChromium(_ => null), _ => { }), Path.Combine(keysRoot, LinuxGoogle.ProfilesFolder), new FakeChromium(_ => null));
            composed = LinuxServerStartup.Compose(root, hostKeys!, _ => { }, restore: true, withGoogle);
            var account = composed.Host.Services.GoogleAccount!;
            var refusal = await Catch(() => account.SignInAsync(new Dictionary<string, string> { ["SID"] = "sid-synthetic" }, new Emoji(), CancellationToken.None));
            Check(refusal is InvalidOperationException { Message: "sign_in_use_server" }, refusal?.GetType().Name + " " + refusal?.Message);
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

        // Every Google sign-in, remote or legacy, runs under one guard: none interleaves with another.
        var guard = new SignInGuard();
        var previous = await PreviousAsync();
        try
        {
            var legacyFake = new FakeChromium(url => url == Config ? new FakePage(Sets: [new FakeCookie("__Secure-1PSIDTS", "renewed-synthetic", ".google.com", DateTimeOffset.UtcNow.AddDays(365).ToUnixTimeSeconds())]) : null);
            var browser = new ChromiumGoogleBrowser(legacyFake, _ => { });
            var inner = new PairingAccount { Hold = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            var legacy = new ProfileKeepingGoogleAccount(inner, browser, guard);
            var cookies = new Dictionary<string, string> { ["SID"] = "sid-synthetic", ["HSID"] = "x", ["SSID"] = "x", ["OSID"] = "x", ["APISID"] = "x", ["SAPISID"] = "x" };
            var first = legacy.SignInAsync(cookies, new Emoji(), CancellationToken.None);
            await Until(() => inner.SignIns.Count == 1, "the legacy sign-in to start");

            // A remote sign-in behind it is busy at once and starts no browser.
            var rig = new Rig();
            var remote = new RemoteGoogleSignIn(rig.Fake, rig.Browser, rig.Account, rig.Write, guard) { GateWait = TimeSpan.FromMilliseconds(300) };
            var behind = remote.SignInAsync(new RemoteSignInRequest(rig.Owner, "op-r", false, 0, 0), new RecordingOutput(), new Emoji(), CancellationToken.None);
            Check(await Catch(() => Within(behind)) is InvalidOperationException { Message: "sign_in_busy" } && rig.Fake.SignInLaunches == 0);
            inner.Hold.SetResult();
            await Within(first);

            // And a legacy sign-in behind a remote one is busy at once and hands its cookies to nobody.
            var holding = new PairingAccount { Hold = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            var remote2 = new RemoteGoogleSignIn(rig.Fake, rig.Browser, holding, rig.Write, guard);
            var running = remote2.SignInAsync(new RemoteSignInRequest(rig.Owner, "op-r2", false, 0, 0), rig.Output, rig.Emoji, CancellationToken.None);
            await rig.BrowserReadyAsync();
            var other = new PairingAccount();
            var legacy2 = new ProfileKeepingGoogleAccount(other, browser, guard);
            Check(await Catch(() => legacy2.SignInAsync(cookies, new Emoji(), CancellationToken.None)) is InvalidOperationException { Message: "sign_in_busy" } && other.SignIns.Count == 0, "a legacy sign-in ran beside the remote one");
            await rig.Fake.NavigateAsync(Config);
            await Until(() => holding.SignIns.Count == 1, "the pairing to begin");
            holding.Hold.SetResult();
            await Within(running);
            Check(GoogleMessagesBrowserProfile.Id == rig.Profile, "the profile kept is not the last sign-in's");
            // The guard is free again.
            using var free = guard.TryEnter();
            Check(free is not null);
        }
        finally { await CleanUpAsync(); _ = previous; }
    }

    // ---- 6 ----

    private static Task BindingStaysOn()
    {
        var root = RepositoryRoot();
        string Read(string path) => File.ReadAllText(Path.Combine(root, path));
        var window = Read("src/MessageLink.App/GoogleSignInWindow.cs");
        // No browser argument and no switching off of binding, for any sign-in: with binding off, Google issues no
        // timestamp cookie.
        Check(!window.Contains("AdditionalBrowserArguments", StringComparison.Ordinal) && !window.Contains("GoogleSignInBinding.Arguments", StringComparison.Ordinal) && !window.Contains("GoogleSignInBinding.LogLine", StringComparison.Ordinal), "the window still switches binding off");
        Check(Regex.Matches(window, Regex.Escape("CoreWebView2Environment.CreateWithOptionsAsync(null, profile.Path, new CoreWebView2EnvironmentOptions())")).Count == 1, "the environment is not created plainly, once");
        var binding = Read("src/MessageLink.Backends/Services/GoogleMessages/GoogleSignInBinding.cs");
        Check(!binding.Contains("disable-features", StringComparison.Ordinal) && !binding.Contains("DisabledFeatures", StringComparison.Ordinal) && !binding.Contains("binding=off", StringComparison.Ordinal), "the binding class still carries the switches");
        // What stays: the cookie collection as its own control, and the rts word in the log.
        Check(window.Contains("var extra = collectProfileCookies ? await CollectProfileCookiesAsync(sender) : null;", StringComparison.Ordinal) && window.Contains("GoogleSignInBinding.RtsWord(taken)", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    private static string RepositoryRoot() => RemoteSignInChecks.RepositoryRoot();
}
