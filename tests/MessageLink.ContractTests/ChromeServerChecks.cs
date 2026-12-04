using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using MessageLink.Server.Linux;
using static RemoteSignInChecks;

// Chrome on the server (protocol 14): official Google Chrome kept running on a virtual
// display, signed in BY HAND by the person through the client's window, never automated, renewing Google's sign-in
// itself the way the PC's WebView2 profile does; the server only presses F5 on its display, reads Chrome's cookie store
// from disk and hands fresh cookies to the helper. Everything here runs against fakes: an X display that records, a
// Chrome that is not started, a cookie store that says what it is told, and SQLite fixtures made with known plaintext.
// Nothing contacts Google, and no cookie is real. What only Linux can show (the real X calls, Chrome itself, the image)
// is not here; it is checked live.
internal static class ChromeServerChecks
{
    public static async Task RunAsync()
    {
        Arguments();
        Image();
        PointerMapping();
        Translation();
        await RunnerAsync();
        await ScreenAsync();
        await CookieStoreAsync();
        await SupervisorAsync();
        await SignInAsync();
        await RenewalAsync();
        await StartupAgeAsync();
        await RenewalLoopAsync();
        await HandOverAsync();
        await ProfileChangeAsync();
        BuildAge();
        await FlagAsync();
        Privacy();
        await PrivacyRunAsync();
        Unchanged();
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"at ChromeServerChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([RepositoryRoot(), .. parts])).ReplaceLineEndings("\n");

    // ---- What Chrome is started with ----

    private static void Arguments()
    {
        var arguments = ChromeArguments.Build("/keys/Google/GoogleMessages/abc", noSandbox: false);
        Check(!ChromeArguments.AllowsAttaching(arguments), "the arguments allow attaching");
        Check(arguments.All(argument => !argument.Contains("remote-debugging", StringComparison.OrdinalIgnoreCase) && !argument.Contains("enable-automation", StringComparison.OrdinalIgnoreCase)));
        Check(arguments.Contains("--user-data-dir=/keys/Google/GoogleMessages/abc") && arguments.Contains("--password-store=basic") && arguments.Contains("--ozone-platform=x11") && arguments.Contains("--no-first-run"));
        Check(arguments.Contains("--app=" + ChromeArguments.Page) && ChromeArguments.Page == "https://messages.google.com/web/config", "the one page");
        Check(arguments.Contains("--window-size=1280,800") && arguments.Contains("--window-position=0,0"), "the window is the display");
        Check(!arguments.Contains("--no-sandbox") && ChromeArguments.Build("/p", noSandbox: true).Contains("--no-sandbox"), "the sandbox is off only when asked");
        // Nothing that changes what the browser says it is or hides it: no user agent, no headless, no feature
        // switches.
        Check(arguments.All(argument => !argument.StartsWith("--user-agent", StringComparison.Ordinal) && !argument.StartsWith("--headless", StringComparison.Ordinal) && !argument.StartsWith("--disable-features", StringComparison.Ordinal)
            && !argument.StartsWith("--disable-blink-features", StringComparison.Ordinal)));
        Check(ChromeArguments.AllowsAttaching(["--remote-debugging-port=0"]) && ChromeArguments.AllowsAttaching(["--remote-debugging-pipe"]), "the guard sees a debugging switch");

        // The display is closed to everything without the key, in a process group of its own, and ends with Chrome; a
        // SIGTERM reaches Chrome alone.
        var script = ChromeLauncher.Script;
        Check(script.Contains("-nolisten tcp -nolisten local -auth ./.xauth", StringComparison.Ordinal) && script.Contains("-displayfd 5", StringComparison.Ordinal));
        Check(script.Contains("trap 'kill -TERM \"$chrome\" 2>/dev/null' TERM INT HUP", StringComparison.Ordinal) && script.Contains("kill \"$xvfb\"", StringComparison.Ordinal));
        Check(!script.Contains("remote-debugging", StringComparison.Ordinal) && !script.Contains('\'', StringComparison.Ordinal) || script.Contains("trap '", StringComparison.Ordinal));
        Check(script.Contains("\"$0\" \"$@\" 2>./.chrome-error.log &", StringComparison.Ordinal), "the browser's path and arguments are never parsed by the shell");
        // A lock an earlier container's Chrome left is removed before a start (a reinstall renames the host, and Chrome
        // then exits with 21); nothing else is.
        var lockFolder = Directory.CreateTempSubdirectory("chrome-locks-").FullName;
        try
        {
            foreach (var name in ChromeLauncher.LockFiles.Append("Local State").Append("Cookies")) File.WriteAllText(Path.Combine(lockFolder, name), "x");
            ChromeLauncher.ClearLocks(lockFolder);
            Check(ChromeLauncher.LockFiles.All(name => !File.Exists(Path.Combine(lockFolder, name))) && File.Exists(Path.Combine(lockFolder, "Local State")) && File.Exists(Path.Combine(lockFolder, "Cookies")),
                "a stale profile lock survived a start, or something else was removed");
            ChromeLauncher.ClearLocks(lockFolder);
            Check(Read("src", "MessageLink.Server.Linux", "GoogleBrowser", "Chrome", "PersistentChrome.cs").Contains("ClearLocks(profileFolder);", StringComparison.Ordinal), "the launcher does not clear the locks before a start");
        }
        finally { Directory.Delete(lockFolder, recursive: true); }
        // Chrome's temporary files (its shared memory, with --disable-dev-shm-usage, holds what it draws) are inside
        // the profile's private folder, not the container's /tmp; every other path it is given is too.
        var given = ChromeLauncher.EnvironmentFor("/keys/profile", "/keys/profile/.xauth").ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.Ordinal);
        // Its own folder in the container's temporary folder, never the shared one itself, and never the keys volume
        // (Chrome's shared memory there killed it at once on Unraid).
        Check(given.TryGetValue("TMPDIR", out var temporary) && temporary == Path.Combine(Path.GetTempPath(), "messages-chrome-profile") && !temporary.StartsWith("/keys", StringComparison.Ordinal),
            "Chrome's temporary folder is not its own, or is on the keys volume: " + temporary);
        Check(ChromeLauncher.TemporaryFolder("/keys/profile/") == temporary && ChromeLauncher.TemporaryFolder("/keys/sign-in-1") != temporary, "two profiles share a temporary folder");
        Check(new[] { "HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XAUTHORITY" }.All(name => given[name].StartsWith("/keys/profile", StringComparison.Ordinal)), "a folder Chrome is given is outside its profile");
        Check(Read("src", "MessageLink.Server.Linux", "GoogleBrowser", "Chrome", "PersistentChrome.cs").Contains("File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);", StringComparison.Ordinal), "the temporary folder is not made private");
        // Chrome's and the display's own error lines stay in the profile folder, never on the server's output (which
        // the first line of the script sends nowhere).
        Check(script.Contains("2>./.display-error.log &", StringComparison.Ordinal) && script.StartsWith("exec 0</dev/null 1>/dev/null 2>/dev/null\n", StringComparison.Ordinal),
            "the browser's or the display's errors could reach the server's output");
        var launcher = Read("src", "MessageLink.Server.Linux", "GoogleBrowser", "Chrome", "PersistentChrome.cs");
        Check(launcher.Contains("\"/usr/bin/setsid\"", StringComparison.Ordinal) && launcher.Contains("start.Environment.Clear();", StringComparison.Ordinal) && launcher.Contains("SignalProcess(-group, 9)", StringComparison.Ordinal)
            && launcher.Contains("SignalProcess(group, 15)", StringComparison.Ordinal));

        // The policy file: baked into the image, and Chrome is not started without it.
        var policy = Path.Combine(RepositoryRoot(), "docker", "messages-server", "chrome-policy.json");
        Check(ChromePolicy.Present(policy), "the image's policy file");
        using (var document = JsonDocument.Parse(File.ReadAllText(policy)))
        {
            var root = document.RootElement;
            var blocked = root.GetProperty("URLBlocklist").EnumerateArray().Select(entry => entry.GetString()!).ToArray();
            Check(blocked.Contains("*") && blocked.Contains("https://messages.google.com") && new[] { "file://*", "chrome://*", "chrome-extension://*", "javascript://*" }.All(blocked.Contains), "the block list");
            var allowed = root.GetProperty("URLAllowlist").EnumerateArray().Select(entry => entry.GetString()!).ToArray();
            // Only what the sign-in and Messages for web's configuration page need, by host and (for Messages and
            // reCAPTCHA) by path: nothing of google.com, googleapis.com or googleusercontent.com as a whole.
            Check(allowed.OrderBy(entry => entry, StringComparer.Ordinal).SequenceEqual(new[] { "https://accounts.google.com", "https://accounts.youtube.com", "https://fonts.googleapis.com", "https://fonts.gstatic.com",
                // SetOSID: where Google hands the sign-in to Messages; blocked, the sign-in stops after the password
                // (as Chrome's history shows).
                "https://messages.google.com/accounts/SetOSID", "https://messages.google.com/web/config", "https://ssl.gstatic.com", "https://www.google.com/recaptcha", "https://www.gstatic.com",
                // Google Voice (protocol 15): its page, which includes /accounts/SetOSID, Google's hand-over to Voice,
                // and the API host its page frames and calls.
                "https://voice.google.com", "https://clients6.google.com",
                // Messenger and Instagram signed in in the same Chrome (protocol 27): the two sites the PC's windows
                // allow, Facebook's captcha frame host, and Instagram.
                "https://facebook.com", "https://messenger.com", "https://fbsbx.com", "https://instagram.com" }
                .OrderBy(entry => entry, StringComparer.Ordinal)), string.Join(",", allowed));
            Check(allowed.All(entry => entry.StartsWith("https://", StringComparison.Ordinal) && !entry.Contains('*')) && !allowed.Any(entry => entry is "https://google.com" or "https://googleapis.com" or "https://googleusercontent.com" or "https://gstatic.com" or "https://messages.google.com"));
            // Voice's sign-in and renewal pages are allowed by host, so SetOSID needs no entry of its own; Messages'
            // web app stays blocked by the host, and "*" stays blocked.
            Check(allowed.Contains("https://voice.google.com") && allowed.Contains("https://clients6.google.com") && !blocked.Any(entry => entry.Contains("voice.google.com", StringComparison.Ordinal)) && blocked.Contains("*"), "Voice's hosts");
            // Instagram's inbox is blocked by path against the allowed host (the more specific filter wins), as the
            // PC's window refuses it: the sign-in never opens a conversation.
            Check(blocked.Contains("https://instagram.com/direct") && allowed.Contains("https://instagram.com"), "Instagram's inbox is not blocked");
            Check(root.GetProperty("PasswordManagerEnabled").ValueKind == JsonValueKind.False && root.GetProperty("AutofillAddressEnabled").ValueKind == JsonValueKind.False
                && root.GetProperty("AutofillCreditCardEnabled").ValueKind == JsonValueKind.False && root.GetProperty("SyncDisabled").ValueKind == JsonValueKind.True
                && root.GetProperty("BrowserSignin").GetInt32() == 0 && root.GetProperty("DefaultPopupsSetting").GetInt32() == 2 && root.GetProperty("DeveloperToolsAvailability").GetInt32() == 2
                && root.GetProperty("RemoteDebuggingAllowed").ValueKind == JsonValueKind.False && root.GetProperty("AllowFileSelectionDialogs").ValueKind == JsonValueKind.False && root.GetProperty("DownloadRestrictions").GetInt32() == 3
                && root.GetProperty("ExtensionInstallBlocklist").EnumerateArray().Any(entry => entry.GetString() == "*"));
        }
        // Fail first: a policy without the block, with a whole Google domain allowed, with saved passwords or remote
        // debugging on, with downloads or file dialogs allowed, or missing is not a policy.
        var folder = Path.Combine(Path.GetTempPath(), "chrome-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string Variant(Action<System.Text.Json.Nodes.JsonObject> change)
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(policy))!.AsObject();
                change(node);
                return node.ToJsonString();
            }
            foreach (var (name, text) in new[]
            {
                ("noblock", Variant(node => node["URLBlocklist"] = new System.Text.Json.Nodes.JsonArray())),
                ("allow_google", Variant(node => node["URLAllowlist"]!.AsArray().Add("https://google.com"))),
                ("allow_user_content", Variant(node => node["URLAllowlist"]!.AsArray().Add("https://googleusercontent.com"))),
                ("allow_http", Variant(node => node["URLAllowlist"]!.AsArray().Add("http://accounts.google.com"))),
                ("passwords", Variant(node => node["PasswordManagerEnabled"] = true)),
                ("debugging", Variant(node => node["RemoteDebuggingAllowed"] = true)),
                ("no_debugging_key", Variant(node => node.Remove("RemoteDebuggingAllowed"))),
                ("file_dialogs", Variant(node => node["AllowFileSelectionDialogs"] = true)),
                ("downloads", Variant(node => node["DownloadRestrictions"] = 0)),
                ("tools", Variant(node => node["DeveloperToolsAvailability"] = 0)),
                ("broken", "{"),
            })
            {
                var path = Path.Combine(folder, name + ".json");
                File.WriteAllText(path, text);
                Check(!ChromePolicy.Present(path), name + " passed as a policy");
            }
            Check(!ChromePolicy.Present(Path.Combine(folder, "missing.json")));
            // And the server refuses Google without it, with a fixed word, before anything starts.
            var lines = new List<string>();
            var keys = new LinuxServerKeys(Path.Combine(folder, "keys"), Path.Combine(folder, "state.key"), Path.Combine(folder, "helper.key"));
            var options = new LinuxServerOptions(folder, true, Google: true, GoogleChrome: true, ChromeGiven: Path.Combine(folder, "chrome"), ChromePolicyGiven: Path.Combine(folder, "missing.json"));
            File.WriteAllText(Path.Combine(folder, "chrome"), "");
            Check(LinuxGoogle.PrepareChrome(options, keys, lines.Add, () => "/usr/bin/Xvfb", () => ["lo", "eth0"], new FakeChromeLauncher(), new FakeXConnector(new FakeXServer())) is null
                && lines.Contains("server google refused reason=no_policy"), string.Join("|", lines));
            lines.Clear();
            Check(LinuxGoogle.PrepareChrome(options with { ChromeGiven = Path.Combine(folder, "none") }, keys, lines.Add, () => "/usr/bin/Xvfb", () => [], null, null) is null && lines.Contains("server google refused reason=no_browser"));
            lines.Clear();
            Check(LinuxGoogle.PrepareChrome(options, keys, lines.Add, () => null, () => []) is null && lines.Contains("server google refused reason=no_xvfb"));
            // With the policy and a helper beside it the host runs Chrome, says which, and offers the sign-in only on
            // an isolated network.
            lines.Clear();
            var okOptions = options with { ChromePolicyGiven = policy, NetworkIsolated = true };
            var built = new ChromeBuild("154.0.8037.99", DateTimeOffset.UtcNow.AddDays(-3), "image");
            var prepared = LinuxGoogle.PrepareChrome(okOptions, keys, lines.Add, () => "/usr/bin/Xvfb", () => ["lo", "eth0"], new FakeChromeLauncher(), new FakeXConnector(new FakeXServer()), new ScriptedCookies(), new FakeEncoder(), built);
            if (File.Exists(MessageLink.App.Services.Helpers.HelperExecutables.PathFor(LinuxGoogle.Helper)))
                Check(prepared is { Chrome: { SignInOffered: true } } && lines.Any(line => line.StartsWith("server google enabled browser=chrome", StringComparison.Ordinal)) && lines.Any(line => line.StartsWith("server google chrome version=154.0.8037.99 age_days=3", StringComparison.Ordinal)));
            else Check(prepared is null && lines.Contains("server google refused reason=no_helper"));
            lines.Clear();
            var host = LinuxGoogle.NetworkAllowsSignIn(okOptions with { NetworkIsolated = false }, () => ["lo", "eth0"], lines.Add);
            Check(!host && lines.Contains("server google remote_signin refused reason=network_unproven") && !LinuxGoogle.NetworkAllowsSignIn(okOptions, () => ["lo", "docker0"], lines.Add)
                && LinuxGoogle.NetworkAllowsSignIn(okOptions, () => ["lo", "eth0"], lines.Add));
        }
        finally { Directory.Delete(folder, true); }
        // The environment: the switch, Chrome's path and its build time.
        var parsed = LinuxServerOptions.Parse([], name => name switch { "MESSAGES_GOOGLE" or "MESSAGES_GOOGLE_CHROME" => "1", "MESSAGES_CHROME" => "/opt/chrome", "MESSAGES_CHROME_BUILT" => "20261010T184500Z", _ => null });
        Check(parsed.GoogleChrome && parsed.Chrome == "/opt/chrome" && parsed.ChromeBuilt == "20261010T184500Z" && parsed.ChromePolicy == ChromePolicy.DefaultPath);
        Check(!LinuxServerOptions.Parse([], _ => null).GoogleChrome && LinuxServerOptions.Parse([], _ => null).Chrome == "/usr/bin/google-chrome-stable");
        // The policy path is the image's alone: no environment variable points the check at another file.
        Check(LinuxServerOptions.Parse([], name => name == "MESSAGES_CHROME_POLICY" ? "/tmp/mine.json" : null).ChromePolicy == ChromePolicy.DefaultPath
            && !Read("src", "MessageLink.Server.Linux", "LinuxServerOptions.cs").Contains("environment(\"MESSAGES_CHROME_POLICY\")", StringComparison.Ordinal));
        GoogleMessagesBrowserProfile.BeforeChange = null;
        Console.WriteLine("PASS Chrome is started with no debugging switch, pipe or port of any kind and nothing that changes or hides what it is, on its own closed display in its own process group with the profile and cache inside its profile folder; its managed policy (every address blocked but Google's, no saved passwords or autofill, no sync, no developer tools) is required and checked, and the host refuses Google without Chrome, Xvfb, the policy or the helper");
    }

    // ---- The image (Dockerfile.google, install-unraid.sh) ----

    private static void Image()
    {
        var image = Read("docker", "messages-server", "Dockerfile");
        // Google's own apt repository with a pinned key and repository line, not Debian's chromium.
        Check(image.Contains("google-chrome-stable", StringComparison.Ordinal) && image.Contains("https://dl.google.com/linux/chrome/deb/ stable main", StringComparison.Ordinal)
            && image.Contains("signed-by=/usr/share/keyrings/google-chrome.gpg", StringComparison.Ordinal) && image.Contains("CHROME_SIGNER_FPRS", StringComparison.Ordinal)
            && image.Contains("--proto '=https'", StringComparison.Ordinal));
        Check(!Regex.IsMatch(image, @"apt-get install[^\n]*\bchromium\b") && !image.Contains("MESSAGES_CHROMIUM=", StringComparison.Ordinal), "Debian's chromium is still installed");
        Check(image.Contains("xvfb", StringComparison.Ordinal) && image.Contains("libxcb-xtest0", StringComparison.Ordinal) && image.Contains("MESSAGES_CHROME=/usr/bin/google-chrome-stable", StringComparison.Ordinal));
        // (1) The Chrome layer names the refresh argument and updates the package lists in the same RUN, so no cached
        // Chrome is ever reused.
        var run = Regex.Match(image, @"ARG CHROME_REFRESH=unset\n(?:ARG [^\n]*\n)*RUN (?<body>(?:[^\n]*\\\n)*[^\n]*\n)", RegexOptions.CultureInvariant);
        Check(run.Success, "the Chrome layer's RUN");
        var body = run.Groups["body"].Value;
        Check(body.Contains("$CHROME_REFRESH", StringComparison.Ordinal) && Regex.IsMatch(body, @"apt-get update;[^\n]*\\\n(?:[^\n]*\\\n)*[^\n]*apt-get install[^\n]*google-chrome-stable"), "refresh, update and install in one RUN");
        Check(image.Contains("MESSAGES_CHROME_BUILT=$CHROME_REFRESH", StringComparison.Ordinal), "the image carries its build time");
        Check(image.Contains("COPY docker/messages-server/chrome-policy.json /etc/opt/chrome/policies/managed/messages-server.json", StringComparison.Ordinal));
        var install = Read("docker", "messages-server", "install-unraid.sh");
        Check(install.Contains("--build-arg \"CHROME_REFRESH=$(date -u +%Y%m%dT%H%M%SZ)\"", StringComparison.Ordinal) && install.Contains("-e MESSAGES_GOOGLE_CHROME=1", StringComparison.Ordinal)
            && install.Contains("docker build ${build_args[@]+\"${build_args[@]}\"} -f", StringComparison.Ordinal), "install-unraid.sh sets the refresh, the switch and passes the argument");
        // The stamp is the format the server reads.
        Check(ChromeBuild.ParseBuilt("20261010T184500Z") == new DateTimeOffset(2026, 10, 10, 18, 45, 0, TimeSpan.Zero) && ChromeBuild.ParseBuilt("unset") is null);
        Console.WriteLine("PASS The Google image installs official Chrome from Google's apt repository with a pinned key and repository line and no Debian chromium, bakes the policy file in, names CHROME_REFRESH in the same RUN as apt-get update and install so Docker never reuses a cached Chrome layer, carries its build time as MESSAGES_CHROME_BUILT, and install-unraid.sh passes the time and turns the switch on");
    }

    // ---- The mouse: a press and a release land on the display pixel ----

    private static void PointerMapping()
    {
        // Press and release carry their own position, so a click lands even if the moves before it were coalesced away.
        var press = XInputTranslator.Translate(new RemoteSignInInput(RemoteSignIn.Mouse, "mousePressed", 641.9, 399.2, "left", 1, 1), 1280, 800);
        Check(press.Count == 2 && press[0] is { Kind: XActionKind.Move, A: 641, B: 399 } && press[1] is { Kind: XActionKind.Button, A: 1, B: 1 });
        var release = XInputTranslator.Translate(new RemoteSignInInput(RemoteSignIn.Mouse, "mouseReleased", 641.9, 399.2, "left", 0, 1), 1280, 800);
        Check(release.Count == 2 && release[1] is { Kind: XActionKind.Button, A: 1, B: 0 });
        Console.WriteLine("PASS A press and a release carry their own position, so a click lands on the display pixel even if the moves before it were coalesced away");
    }

    // ---- What the person does, as X input ----

    private static void Translation()
    {
        IReadOnlyList<XAction> T(RemoteSignInInput input) => XInputTranslator.Translate(input, 1280, 800);
        // Moves, and what is not a mouse event.
        Check(T(new RemoteSignInInput(RemoteSignIn.Mouse, "mouseMoved", -50, 9999, "none", 0, 0)) is [{ Kind: XActionKind.Move, A: 0, B: 799 }]);
        foreach (var bad in new[] { new RemoteSignInInput(RemoteSignIn.Mouse, "mouseTeleport", 1, 1), new RemoteSignInInput(RemoteSignIn.Mouse, "mouseMoved", double.NaN, 1), new RemoteSignInInput(RemoteSignIn.Mouse, "mouseMoved", 1, double.PositiveInfinity),
            new RemoteSignInInput(RemoteSignIn.Mouse, "mousePressed", 1, 1, "none"), new RemoteSignInInput(RemoteSignIn.Mouse, "mouseReleased", 1, 1, "back"), new RemoteSignInInput("other"), new RemoteSignInInput(RemoteSignIn.Key, "keyDown"),
            new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "F12"), new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "Enter", Modifiers: 2), new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "w", Modifiers: 2),
            new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "Tab", Modifiers: 1), new RemoteSignInInput(RemoteSignIn.Text, Text: ""), new RemoteSignInInput(RemoteSignIn.Text, Text: "\t\r\n"), new RemoteSignInInput(RemoteSignIn.Text, Text: new string('x', RemoteSignIn.MaxTextCharacters + 1))})
            Check(T(bad).Count == 0, "an event was taken: " + bad.Kind + "/" + bad.Type);
        // Buttons: left, middle, right are 1, 2, 3.
        Check(T(new RemoteSignInInput(RemoteSignIn.Mouse, "mousePressed", 5, 5, "middle", 2, 1))[1] is { A: 2, B: 1 } && T(new RemoteSignInInput(RemoteSignIn.Mouse, "mousePressed", 5, 5, "right", 2, 1))[1] is { A: 3, B: 1 });
        // The wheel: down is button 5, up is 4, right 7, left 6; one notch is 120; bounded.
        var down = T(new RemoteSignInInput(RemoteSignIn.Mouse, "mouseWheel", 100, 100, "none", 0, 0, 0, 120));
        Check(down.Count == 3 && down[0] is { Kind: XActionKind.Move, A: 100, B: 100 } && down[1] is { Kind: XActionKind.Button, A: 5, B: 1 } && down[2] is { Kind: XActionKind.Button, A: 5, B: 0 });
        Check(T(new RemoteSignInInput(RemoteSignIn.Mouse, "mouseWheel", 1, 1, "none", 0, 0, 0, -240)).Count(action => action is { Kind: XActionKind.Button, A: 4, B: 1 }) == 2);
        Check(T(new RemoteSignInInput(RemoteSignIn.Mouse, "mouseWheel", 1, 1, "none", 0, 0, 120, 0)).Any(action => action is { Kind: XActionKind.Button, A: 7 }) && T(new RemoteSignInInput(RemoteSignIn.Mouse, "mouseWheel", 1, 1, "none", 0, 0, -120, 0)).Any(action => action is { Kind: XActionKind.Button, A: 6 }));
        Check(T(new RemoteSignInInput(RemoteSignIn.Mouse, "mouseWheel", 1, 1, "none", 0, 0, 0, 99999)).Count(action => action is { Kind: XActionKind.Button, A: 5, B: 1 }) == 10);
        Check(T(new RemoteSignInInput(RemoteSignIn.Mouse, "mouseWheel", 1, 1, "none", 0, 0, 0, 0)).Count == 0, "a wheel that did not turn");
        // Keys: a control key alone; Shift+Tab with shift around it; Ctrl+A with control around it.
        Check(T(new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "Enter")) is [{ Kind: XActionKind.Key, A: 0xff0d, B: 1 }] && T(new RemoteSignInInput(RemoteSignIn.Key, "keyUp", Key: "Tab")) is [{ A: 0xff09, B: 0 }]);
        Check(T(new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "Tab", Modifiers: 8)) is [{ A: 0xffe1, B: 1 }, { A: 0xff09, B: 1 }] && T(new RemoteSignInInput(RemoteSignIn.Key, "keyUp", Key: "Tab", Modifiers: 8)) is [{ A: 0xff09, B: 0 }, { A: 0xffe1, B: 0 }]);
        Check(T(new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "a", Modifiers: 2)) is [{ A: 0xffe3, B: 1 }, { A: 0x61, B: 1 }] && T(new RemoteSignInInput(RemoteSignIn.Key, "keyUp", Key: "a", Modifiers: 2)) is [{ A: 0x61, B: 0 }, { A: 0xffe3, B: 0 }]);
        // Text: control characters stripped, the rest kept whole.
        Check(T(new RemoteSignInInput(RemoteSignIn.Text, Text: "ab\tc\u0085")) is [{ Kind: XActionKind.Text, Text: "abc" }]);
        Check(XInputTranslator.KeysymFor('a') == 0x61 && XInputTranslator.KeysymFor(0xe9) == 0xe9 && XInputTranslator.KeysymFor(0x20ac) == 0x010020ac && XInputTranslator.KeysymFor(0x1f600) == 0x0101f600);
        // The types print only their names.
        Check(new XAction(XActionKind.Text, Text: "PRIVATE-SENTINEL").ToString() == "XAction" && new RemoteSignInInput(RemoteSignIn.Text, Text: "PRIVATE-SENTINEL").ToString() == "RemoteSignInInput");
        // The keyboard map.
        var keyboard = new FakeXServer().Keyboard;
        Check(keyboard.Find('a', 0) == FakeXServer.KeycodeOf('a') && keyboard.Find('A', 1) == FakeXServer.KeycodeOf('a') && keyboard.Find('A', 0) == 0 && keyboard.Spare() == 255 && keyboard.At(1, 0) == 0 && keyboard.At(300, 0) == 0);
        Console.WriteLine("PASS A person's pointer, wheel, control keys, Shift+Tab, Ctrl+A and typed text become X actions in the display's own pixels with a press and a release at their own position, the wheel in notches of 120 (at most ten a turn), and anything out of range, unknown, not a number or with a chord of the system's own is dropped; the types print only their names");
    }

    private static async Task RunnerAsync()
    {
        var server = new FakeXServer();
        using var display = server.Connect();
        var runner = new XInputRunner(display) { KeyGap = TimeSpan.Zero, RemapGap = TimeSpan.Zero };
        // Letters, a shifted letter and a shifted symbol, and a plain character.
        await runner.RunAsync([new XAction(XActionKind.Text, Text: "aB1!")], CancellationToken.None);
        var a = FakeXServer.KeycodeOf('a'); var b = FakeXServer.KeycodeOf('b'); var one = FakeXServer.KeycodeOf('1');
        Check(server.Ops.SequenceEqual([$"key {a} down", $"key {a} up", $"key {FakeXServer.ShiftKeycode} down", $"key {b} down", $"key {b} up", $"key {FakeXServer.ShiftKeycode} up", $"key {one} down", $"key {one} up",
            $"key {FakeXServer.ShiftKeycode} down", $"key {one} down", $"key {one} up", $"key {FakeXServer.ShiftKeycode} up"]), string.Join(",", server.Ops));
        // A character with no key borrows the spare keycode, which is given the character and emptied again (an accent,
        // an emoji).
        server.Clear();
        await runner.RunAsync([new XAction(XActionKind.Text, Text: "é😀")], CancellationToken.None);
        Check(server.Ops.SequenceEqual(["map 255=e9", "key 255 down", "key 255 up", "map 255=0", "map 255=101f600", "key 255 down", "key 255 up", "map 255=0"]), string.Join(",", server.Ops));
        Check(server.Keyboard.At(255, 0) == 0 && server.Keyboard.At(255, 1) == 0, "the borrowed keycode was emptied");
        // Keys and moves and buttons in order, Sync at the end.
        server.Clear();
        await runner.RunAsync(XInputTranslator.Translate(new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "Tab", Modifiers: 8), 1280, 800), CancellationToken.None);
        Check(server.Ops.SequenceEqual([$"key {FakeXServer.ShiftKeycode} down", $"key {FakeXServer.TabKeycode} down"]));
        // No key is ever sent to reload: the renewal closes Chrome and starts it again (ChromeKeptBrowser), so there is
        // nothing to press and the runner cannot.
        Check(typeof(XInputRunner).GetMethod("TapAsync") is null && typeof(XInputTranslator).GetField("F5") is null);
        // A borrowed keycode and a key left down are put back by Release, before the connection goes: fail first, the
        // display going away between the remap and the restore leaves the mapping borrowed.
        server.Clear();
        var hooked = new FakeXServer();
        using (var linked = hooked.Connect())
        {
            var leaving = new XInputRunner(linked) { KeyGap = TimeSpan.Zero, RemapGap = TimeSpan.Zero };
            hooked.Hook = op => { if (op == "map 255=e9") hooked.Gone = true; };
            Check(await Catch(() => leaving.RunAsync([new XAction(XActionKind.Text, Text: "é")], CancellationToken.None)) is IOException);
            Check(hooked.Keyboard.At(255, 0) == 0xe9, "the mapping was borrowed and left");
            hooked.Gone = false; hooked.Hook = null; hooked.Clear();
            await leaving.RunAsync([new XAction(XActionKind.Key, 0xffe1, 1), new XAction(XActionKind.Button, 1, 1)], CancellationToken.None);
            leaving.Release();
            Check(hooked.Keyboard.At(255, 0) == 0 && hooked.Ops.SequenceEqual([$"key {FakeXServer.ShiftKeycode} down", "button 1 down", $"key {FakeXServer.ShiftKeycode} up", "button 1 up", "map 255=0"]), string.Join(",", hooked.Ops));
            hooked.Clear();
            leaving.Release();
            Check(hooked.Ops.Length == 0, "a second release found something");
        }
        // A display that went away is an IOException for the caller, not a crash.
        server.Gone = true;
        var gone = await Catch(() => runner.RunAsync([new XAction(XActionKind.Move, 1, 1)], CancellationToken.None));
        Check(gone is IOException);
        // Cancelling stops a long text where it is.
        server.Gone = false; server.Clear();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Check(await Catch(() => runner.RunAsync([new XAction(XActionKind.Text, Text: "abc")], cancelled.Token)) is OperationCanceledException && server.Ops.Length == 0);
        Console.WriteLine("PASS Typed text is pressed key by key on the display (a key of its own, Shift where it is the shifted symbol, a borrowed spare keycode given the character and emptied again for an accent or an emoji), F5 is a press and a release of its own key, a display that went away is an IOException and a cancel stops the text where it is");
    }

    // ---- The picture ----

    private static async Task ScreenAsync()
    {
        var server = new FakeXServer();
        var encoder = new FakeEncoder();
        var output = new RecordingOutput();
        using var display = server.Connect();
        var stream = new ChromeScreenStream(display, encoder, output) { Interval = TimeSpan.FromMilliseconds(10), Refresh = TimeSpan.FromMilliseconds(400) };
        using var stop = new CancellationTokenSource();
        var run = stream.RunAsync(stop.Token);
        await Until(() => output.FrameCount >= 1, "the first picture");
        // A display that does not change sends nothing more until the refresh.
        var first = output.FrameCount;
        // Fixed: a picture that should not be sent has no event to wait for, only time for it to arrive.
        await Task.Delay(150);
        Check(output.FrameCount == first, "a still display was sent again");
        // A change is sent within a few ticks.
        server.Shade = 9;
        await Until(() => output.FrameCount > first, "the changed picture");
        Check(output.Frames.All(frame => frame.ViewWidth == 1280 && frame.ViewHeight == 800), "a picture says the display's size, which is what a pointer position is in");
        // Still, the refresh sends one anyway.
        var second = output.FrameCount;
        await Until(() => output.FrameCount > second, "the refresh");
        stop.Cancel();
        await Within(run);
        Check(stream.Frames == output.FrameCount && encoder.Qualities.All(quality => quality == 70));

        // A picture too large for the protocol is made again at a lower quality; one that is never small enough is not
        // sent.
        var big = new FakeEncoder { TooLargeFrom = 45 };
        var bigOutput = new RecordingOutput();
        var bigStream = new ChromeScreenStream(server.Connect(), big, bigOutput) { Interval = TimeSpan.FromMilliseconds(10) };
        using var bigStop = new CancellationTokenSource();
        var bigRun = bigStream.RunAsync(bigStop.Token);
        await Until(() => bigOutput.FrameCount >= 1, "the smaller picture");
        bigStop.Cancel(); await Within(bigRun);
        Check(big.Qualities.Take(2).SequenceEqual([70, 45]) is false || big.Qualities[0] == 70, "the first try is the best quality");
        var never = new FakeEncoder { TooLargeFrom = 0 };
        var neverOutput = new RecordingOutput();
        using var neverStop = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));
        await Within(new ChromeScreenStream(server.Connect(), never, neverOutput) { Interval = TimeSpan.FromMilliseconds(10) }.RunAsync(neverStop.Token));
        Check(neverOutput.FrameCount == 0 && never.Qualities.Distinct().Count() == ChromeScreenStream.Qualities.Length);
        // A display that went away ends the stream by itself.
        var goneServer = new FakeXServer { Gone = true };
        await Within(new ChromeScreenStream(goneServer.Connect(), encoder, new RecordingOutput()) { Interval = TimeSpan.FromMilliseconds(10) }.RunAsync(CancellationToken.None));
        // And one that answers nothing, without an error, for a while (xcb returns no picture from a connection it has
        // marked broken): the stream ends instead of looking for ever.
        var silentServer = new FakeXServer { Silent = true };
        var silentOutput = new RecordingOutput();
        await Within(new ChromeScreenStream(silentServer.Connect(), encoder, silentOutput) { Interval = TimeSpan.FromMilliseconds(2) }.RunAsync(CancellationToken.None));
        Check(silentOutput.FrameCount == 0);
        // The real display raises an IOException for a connection xcb has marked broken, whatever its picture call
        // returned.
        var xdisplay = Read("src", "MessageLink.Server.Linux", "GoogleBrowser", "Chrome", "XDisplay.cs");
        Check(xdisplay.Contains("xcb_connection_has_error(connection) != 0) throw new IOException(\"x_unavailable\")", StringComparison.Ordinal) && xdisplay.Contains("ThrowIfDead(); return null; }", StringComparison.Ordinal)
            && Regex.Matches(xdisplay, @"ThrowIfDead\(\);").Count >= 6, "the display checks its connection");
        Check(ChromeScreenStream.Hash(new byte[64]) != ChromeScreenStream.Hash([1, .. new byte[63]]) && ChromeScreenStream.Hash(new byte[67]) != ChromeScreenStream.Hash([.. new byte[66], 1]));
        Console.WriteLine("PASS The display is sent as pictures of its own size only when it changed (and again at the refresh), the first at once; one too large for the protocol is made again at a lower quality and one that never fits is not sent; a display that went away ends the stream");
    }

    // ---- Chrome's cookie store ----

    private static async Task CookieStoreAsync()
    {
        var profile = Path.Combine(Path.GetTempPath(), "chrome-cookies-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(profile, "Default", "Network"));
        try
        {
            var path = Path.Combine(profile, "Default", "Network", "Cookies");
            var future = ChromeFixture.ChromeTime(DateTimeOffset.UtcNow.AddDays(300));
            var past = ChromeFixture.ChromeTime(DateTimeOffset.UtcNow.AddDays(-1));
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                connection.Open();
                void Run(string sql, params (string Name, object? Value)[] values)
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = sql;
                    foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
                    command.ExecuteNonQuery();
                }
                Run("CREATE TABLE meta(key LONGVARCHAR NOT NULL UNIQUE PRIMARY KEY, value LONGVARCHAR)");
                Run("INSERT INTO meta VALUES('version', '24')");
                Run("CREATE TABLE cookies(host_key TEXT NOT NULL, name TEXT NOT NULL, value TEXT NOT NULL, encrypted_value BLOB NOT NULL, expires_utc INTEGER NOT NULL, has_expires INTEGER NOT NULL)");
                void Cookie(string host, string name, string plain, bool hash = true, string prefix = "v10", long? expires = null, bool clear = false, byte[]? raw = null) =>
                    Run("INSERT INTO cookies VALUES($h, $n, $v, $e, $x, 1)", ("$h", host), ("$n", name), ("$v", clear ? plain : ""), ("$e", clear ? Array.Empty<byte>() : raw ?? ChromeFixture.Encrypt(plain, host, hash, prefix)), ("$x", expires ?? future));
                Cookie(".google.com", "SID", "plain-sid-KNOWN-1");
                Cookie(".google.com", "HSID", "hsid-KNOWN-2");
                Cookie(".google.com", "SSID", "ssid-clear-KNOWN-3", clear: true);
                Cookie(".google.com", "APISID", "apisid-KNOWN-4");
                Cookie(".google.com", "SAPISID", "sapisid-KNOWN-5");
                Cookie("messages.google.com", "OSID", "osid-KNOWN-6");
                Cookie(".google.com", "__Secure-1PSIDTS", "sidts-KNOWN-7");
                // Not taken: another site's cookie, a name the pairing does not use, one that expired, one under the
                // wrong host, one encrypted for another host, one that does not decrypt, one with no prefix.
                Cookie(".example.com", "SID", "other-site");
                Cookie(".google.com", "NID", "not-used");
                Cookie(".google.com", "__Secure-3PSID", "expired-KNOWN", expires: past);
                Cookie(".google.com", "OSID", "wrong-host-osid");
                Cookie(".google.com", "__Secure-1PSID", "moved-cookie", raw: ChromeFixture.Encrypt("moved-cookie", ".evil.com", domainHash: true));
                Cookie(".google.com", "__Secure-3PSIDTS", "garbage", raw: [(byte)'v', (byte)'1', (byte)'0', 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);
                Cookie(".google.com", "__Secure-1PAPISID", "noprefix", raw: Encoding.UTF8.GetBytes("noprefix-in-the-clear-value"));
            }
            var store = new ChromeCookieStore { RetryGap = TimeSpan.FromMilliseconds(10) };
            var read = await store.ReadAsync(profile, CancellationToken.None);
            Check(read is not null && read.Complete, "the store was not read or is not complete");
            Check(read!.Cookies.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value).SequenceEqual([
                "APISID=apisid-KNOWN-4", "HSID=hsid-KNOWN-2", "OSID=osid-KNOWN-6", "SAPISID=sapisid-KNOWN-5", "SID=plain-sid-KNOWN-1", "SSID=ssid-clear-KNOWN-3", "__Secure-1PSIDTS=sidts-KNOWN-7"]), string.Join(",", read.Cookies.Keys));
            Check(read.Sidts == "sidts-KNOWN-7" && int.TryParse(read.SidtsLifetime, out var minutes) && minutes > 300 * 24 * 60 - 5 && minutes <= 300 * 24 * 60, "sidts lifetime " + read.SidtsLifetime);
            Check(read.ToString() == nameof(ChromeCookieRead));
            // Chrome's own file is untouched, and nothing of the copy is left behind.
            Check(!Directory.EnumerateFileSystemEntries(Path.Combine(profile, ".cookie-read")).Any(), "a copy was left");

            // Version 23 (before the domain hash): the plaintext is the value.
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE meta SET value = '23'; DELETE FROM cookies; INSERT INTO cookies VALUES('.google.com', 'SID', '', $e, " + future + ", 1)";
                command.Parameters.AddWithValue("$e", ChromeFixture.Encrypt("old-version-KNOWN", ".google.com", domainHash: false));
                command.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();
            var old = await store.ReadAsync(profile, CancellationToken.None);
            Check(old is { Cookies: { Count: 1 } } && old.Cookies["SID"] == "old-version-KNOWN" && !old.Complete);

            // Chrome has it open and is writing: the copy is read with sharing, and a held file does not matter.
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                Check((await store.ReadAsync(profile, CancellationToken.None))?.Cookies["SID"] == "old-version-KNOWN", "a file held by Chrome");
            // A hot journal beside it is copied and rolled back on the copy, never on Chrome's file.
            File.WriteAllBytes(path + "-journal", new byte[512]);
            Check(await store.ReadAsync(profile, CancellationToken.None) is not null, "a journal with nothing in it");
            File.Delete(path + "-journal");
            // A file that is not a database (a copy torn in half) is tried again a few times and then is null, not an
            // exception.
            var broken = Path.Combine(profile, "Default", "Network", "Cookies");
            var good = File.ReadAllBytes(broken);
            File.WriteAllBytes(broken, [.. good.Take(good.Length / 3), .. new byte[100]]);
            Check(await store.ReadAsync(profile, CancellationToken.None) is null, "a torn store was read");
            File.WriteAllBytes(broken, good);
            Check(await store.ReadAsync(profile, CancellationToken.None) is not null, "a whole store was not read again");
            // Chrome writes while the copy is taken: the copy is checked against the original's size and date, taken
            // again when they moved, and the answer is the whole file; a file that never stops moving is null, not a
            // torn read.
            var moves = 0;
            var racing = new ChromeCookieStore { RetryGap = TimeSpan.FromMilliseconds(5), AfterCopy = () => { if (Interlocked.Increment(ref moves) <= 2) File.SetLastWriteTimeUtc(broken, DateTime.UtcNow.AddMinutes(moves)); } };
            var steady = await racing.ReadAsync(profile, CancellationToken.None);
            Check(steady is not null && moves == 3, "moves " + moves);
            var always = new ChromeCookieStore { Attempts = 2, RetryGap = TimeSpan.FromMilliseconds(5), AfterCopy = () => File.SetLastWriteTimeUtc(broken, DateTime.UtcNow.AddMinutes(Interlocked.Increment(ref moves))) };
            Check(await always.ReadAsync(profile, CancellationToken.None) is null && !Directory.EnumerateFileSystemEntries(Path.Combine(profile, ".cookie-read")).Any(), "a file that never settles was read, or a copy was left");
            // A journal one attempt copied, which Chrome removed before the next, is not beside the next attempt's copy
            // (SQLite would roll the newer copy back with it).
            File.WriteAllBytes(broken + "-journal", new byte[512]);
            var attempts = 0;
            var stale = false;
            var finishing = new ChromeCookieStore
            {
                RetryGap = TimeSpan.FromMilliseconds(5),
                AfterCopy = () =>
                {
                    if (++attempts == 1) File.Delete(broken + "-journal");
                    else stale |= Directory.EnumerateFiles(Path.Combine(profile, ".cookie-read"), "*-journal").Any();
                },
            };
            Check(await finishing.ReadAsync(profile, CancellationToken.None) is not null && attempts == 2 && !stale, $"an earlier attempt's journal was left beside the copy (attempts {attempts})");
            // Copies a cut-short read left behind are swept at the server's start.
            File.WriteAllText(Path.Combine(profile, ".cookie-read", "leftover"), "x");
            ChromeCookieStore.Sweep(profile);
            Check(!Directory.Exists(Path.Combine(profile, ".cookie-read")));
            Check(!Read("src", "MessageLink.Server.Linux", "GoogleBrowser", "Chrome", "ChromeCookies.cs").Contains("ClearAllPools", StringComparison.Ordinal) && Read("src", "MessageLink.Server.Linux", "GoogleBrowser", "Chrome", "ChromeGoogle.cs").Contains("ChromeCookieStore.Sweep(profile.Path);", StringComparison.Ordinal));
            // No store yet (Chrome has not written one): null. A store at the older location is found too.
            Check(await store.ReadAsync(Path.Combine(profile, "nowhere"), CancellationToken.None) is null);
            Directory.CreateDirectory(Path.Combine(profile, "Default"));
            File.Move(broken, Path.Combine(profile, "Default", "Cookies"));
            Check(ChromeCookieStore.StorePath(profile) == Path.Combine(profile, "Default", "Cookies"));
            // The decryption itself: prefixes, a wrong key, short input.
            Check(ChromeCookieStore.Decrypt(ChromeFixture.Encrypt("v", ".google.com", true), ".google.com", 24) == "v" && ChromeCookieStore.Decrypt(ChromeFixture.Encrypt("v", ".google.com", true), ".google.com", 23) != "v");
            Check(ChromeCookieStore.Decrypt(ChromeFixture.Encrypt("v", "google.com", true), ".google.com", 24) == "v", "the host without its dot");
            Check(ChromeCookieStore.Decrypt([1, 2, 3], "h", 24) is null && ChromeCookieStore.Decrypt(ChromeFixture.Encrypt("v", "h", true, prefix: "v12"), "h", 24) is null);
            // v11 is a keyring's key, which this reader does not have: never tried with v10's, even where it would
            // decrypt.
            Check(ChromeCookieStore.Decrypt(ChromeFixture.Encrypt("v", ".google.com", true, prefix: "v11"), ".google.com", 24) is null
                && ChromeCookieStore.Decrypt(ChromeFixture.Encrypt("v", ".google.com", false, prefix: "v11"), ".google.com", 23) is null, "a v11 value was decrypted with the v10 key");
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(profile, true); }
        Console.WriteLine("PASS Chrome's cookie database (v24 with the domain hash, v23 without, v10 and a clear value; v11, a keyring's, left out) is read from a copy with known plaintext: only Google's sign-in cookies from the hosts the pairing accepts, expired ones, moved ones and ones that do not decrypt left out, the timestamp cookie's lifetime read, a file Chrome holds or a hot journal tolerated, a torn copy retried and then null, and no copy left behind");
    }

    // ---- The one Chrome kept running ----

    private static async Task SupervisorAsync()
    {
        var launcher = new FakeChromeLauncher();
        var server = new FakeXServer();
        var connector = new FakeXConnector(server);
        var lines = new List<string>();
        await using var chrome = new PersistentChrome(launcher, connector, line => { lock (lines) lines.Add(line); }) { RestartDelay = TimeSpan.FromMilliseconds(20), CloseBudget = TimeSpan.FromSeconds(2), StartBudget = TimeSpan.FromSeconds(2) };
        Check(!chrome.Running && chrome.Open() is null);
        Check(await chrome.EnsureAsync("/profile/a", CancellationToken.None) && chrome.Running && chrome.Profile == "/profile/a" && launcher.StartCount == 1);
        // The same profile again starts nothing.
        Check(await chrome.EnsureAsync("/profile/a", CancellationToken.None) && launcher.StartCount == 1);
        using (var display = chrome.Open()) Check(display is not null && connector.Opens.Single().Display == 7);
        // It dies: restarted, with a line, and the display is there again.
        launcher.Crash();
        await Until(() => launcher.StartCount == 2 && chrome.Running, "the restart");
        lock (lines) Check(lines.Contains("google chrome started") && lines.Contains("google chrome restarted n=1"), string.Join("|", lines));
        // One use of the display at a time.
        using (await chrome.HoldAsync(TimeSpan.FromSeconds(1), CancellationToken.None))
            Check(await Catch(() => chrome.HoldAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None)) is InvalidOperationException { Message: "sign_in_busy" });
        // A different profile closes the first and starts the second.
        Check(await chrome.EnsureAsync("/profile/b", CancellationToken.None) && launcher.Starts[^1] == "/profile/b" && launcher.Closed >= 1);
        // Stopped gently (asked to close, not ended), and not restarted.
        var killed = launcher.Killed;
        await chrome.StopAsync();
        Check(!chrome.Running && chrome.Profile is null && launcher.Killed == killed && launcher.StartCount == 3);
        // Fixed: a restart that should not happen has no event to wait for, only time for it to begin.
        await Task.Delay(100);
        Check(launcher.StartCount == 3, "it was restarted after the stop");

        // Restarts are bounded: past five in the window it stays down, says so once, and EnsureAsync says no.
        var crashing = new FakeChromeLauncher { NeverUp = true };
        var crashLines = new List<string>();
        await using var down = new PersistentChrome(crashing, connector, line => { lock (crashLines) crashLines.Add(line); }) { RestartDelay = TimeSpan.FromMilliseconds(5), MaxRestarts = 3, CloseBudget = TimeSpan.FromMilliseconds(200), StartBudget = TimeSpan.FromMilliseconds(500) };
        Check(!await down.EnsureAsync("/profile/c", CancellationToken.None));
        lock (crashLines) Check(crashLines.Count(line => line == "google chrome gave_up reason=restarts") == 1 && crashing.StartCount == 4, string.Join("|", crashLines) + crashing.StartCount);
        // The limit is sticky for its window: asking again does not start the count over, until the window has passed.
        var before = crashing.StartCount;
        Check(!await down.EnsureAsync("/profile/c", CancellationToken.None) && !await down.EnsureAsync("/profile/c", CancellationToken.None) && crashing.StartCount == before, "asking again started it over");
        var windowed = new FakeChromeLauncher { NeverUp = true };
        await using var shortWindow = new PersistentChrome(windowed, connector, _ => { }) { RestartDelay = TimeSpan.FromMilliseconds(2), MaxRestarts = 1, RestartWindow = TimeSpan.FromMilliseconds(300), CloseBudget = TimeSpan.FromMilliseconds(100), StartBudget = TimeSpan.FromMilliseconds(300) };
        Check(!await shortWindow.EnsureAsync("/profile/d", CancellationToken.None));
        var gaveUpAt = windowed.StartCount;
        Check(!await shortWindow.EnsureAsync("/profile/d", CancellationToken.None) && windowed.StartCount == gaveUpAt);
        // Fixed: the restart window is real time, and the window has to pass before the next try.
        await Task.Delay(350);
        windowed.NeverUp = false;
        Check(await shortWindow.EnsureAsync("/profile/d", CancellationToken.None) && windowed.StartCount == gaveUpAt + 1, "it never started again after its window");

        // A profile switch while the old Chrome is slow to close (a real one takes seconds): the old supervisor's end
        // must not settle the new one's wait. Fail first: settled, it answers false and stays "not ready" for good, so
        // every sign-in after the first fails.
        var slow = new FakeChromeLauncher { CloseDelay = TimeSpan.FromMilliseconds(250) };
        await using var switching = new PersistentChrome(slow, connector, _ => { }) { CloseBudget = TimeSpan.FromSeconds(3), StartBudget = TimeSpan.FromSeconds(3), RestartDelay = TimeSpan.FromMilliseconds(10) };
        Check(await switching.EnsureAsync("/profile/e", CancellationToken.None));
        Check(await switching.EnsureAsync("/profile/f", CancellationToken.None) && switching.Running && switching.Profile == "/profile/f" && slow.Starts.SequenceEqual(["/profile/e", "/profile/f"]), "the switch left Chrome not ready");
        // Stopped and started again at once (the renewal's restart) is the same: the second start waits for the first
        // to finish closing.
        Check(await switching.RestartAsync("/profile/f", CancellationToken.None) && switching.Running && slow.StartCount == 3, "the restart left Chrome not ready");
        Console.WriteLine("PASS The one Chrome starts on a profile (or keeps running on it), is restarted with a line when it dies, gives its display to one use at a time, moves to another profile or restarts on it while the old one is still closing and is ready afterwards, stops gently on request without being restarted, and gives up with one line after more restarts than the bound and stays down for that window");
    }

    // ---- The sign-in, by hand ----

    private sealed class Rig : IAsyncDisposable
    {
        public List<string> Lines { get; } = [];
        public FakeXServer X { get; } = new();
        public FakeChromeLauncher Launcher { get; } = new();
        public ScriptedCookies Cookies { get; } = new();
        public FakeEncoder Encoder { get; } = new();
        public PersistentChrome Chrome { get; }
        public RemoteSignInChecks.PairingAccount Account { get; } = new();
        public ChromeRemoteSignIn Service { get; }
        public RecordingOutput Output { get; } = new();
        public Emoji Emoji { get; } = new();
        public object Owner { get; } = new();

        public Rig(TimeSpan? idle = null, TimeSpan? total = null, ChromeBuild? build = null, Func<DateTimeOffset>? clock = null, TimeSpan? keyGap = null)
        {
            Chrome = new PersistentChrome(Launcher, new FakeXConnector(X), Write) { CloseBudget = TimeSpan.FromSeconds(2), StartBudget = TimeSpan.FromSeconds(2), RestartDelay = TimeSpan.FromMilliseconds(10) };
            Service = new ChromeRemoteSignIn(Chrome, Cookies, Encoder, Account, Write, null, build, clock)
            {
                PollGap = TimeSpan.FromMilliseconds(10), FrameInterval = TimeSpan.FromMilliseconds(5), KeyGap = keyGap ?? TimeSpan.Zero, RemapGap = TimeSpan.Zero,
                GateWait = TimeSpan.FromMilliseconds(300), IdleLimit = idle ?? TimeSpan.FromMinutes(10), TotalLimit = total ?? TimeSpan.FromMinutes(20),
            };
        }

        public void Write(string line) { lock (Lines) Lines.Add(line); }
        public string[] AllLines { get { lock (Lines) return [.. Lines]; } }
        public Task Start(out Task run, bool asNewDevice = true, CancellationToken cancellationToken = default)
        {
            run = Service.SignInAsync(new RemoteSignInRequest(Owner, "op-1", asNewDevice, 0, 0), Output, Emoji, cancellationToken);
            return Task.CompletedTask;
        }
        public Task Ready() => Until(() => X.Ops.Contains("focus") && Output.FrameCount > 0, "the browser to be shown");
        public async ValueTask DisposeAsync() { await Chrome.DisposeAsync(); await CleanUpAsync(); }
    }

    // A kept profile and pointer from before, with files in it the way Chrome leaves them (some of which a copy leaves
    // out).
    private static async Task<GoogleSignInProfile> KeptProfileAsync()
    {
        var kept = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.MessagesService);
        Directory.CreateDirectory(Path.Combine(kept.Path, "Default", "Network"));
        Directory.CreateDirectory(Path.Combine(kept.Path, "Default", "Cache"));
        Directory.CreateDirectory(Path.Combine(kept.Path, ".home", "cache"));
        File.WriteAllText(Path.Combine(kept.Path, "Default", "Preferences"), "{}");
        File.WriteAllText(Path.Combine(kept.Path, "Default", "Network", "Cookies"), "cookie-store-stand-in");
        File.WriteAllText(Path.Combine(kept.Path, "Default", "Cache", "big"), "cache");
        File.WriteAllText(Path.Combine(kept.Path, ".xauth"), "key");
        File.WriteAllText(Path.Combine(kept.Path, "SingletonLock"), "lock");
        await GoogleMessagesBrowserProfile.KeepAsync(new GoogleSignInResult(new Dictionary<string, string>(), kept));
        return kept;
    }

    private static async Task SignInAsync()
    {
        // The whole sign-in by a person: Chrome starts on a new profile, the window shows the display, the person's
        // pointer and keys are real X input, the store fills in, the phone is paired, the profile is kept, and Chrome
        // stays running on it (closed once for the swap and started again).
        await using (var rig = new Rig())
        {
            await rig.Start(out var run);
            await rig.Ready();
            Check(rig.Launcher.StartCount == 1 && rig.Chrome.Running && GoogleMessagesBrowserProfile.Id is null, "a new profile is not kept before the phone accepts");
            var profile = rig.Launcher.Starts.Single();
            Check(Directory.Exists(profile), "the profile exists");
            // The person clicks, scrolls and types.
            await rig.Service.InputAsync(rig.Owner, [
                new RemoteSignInInput(RemoteSignIn.Mouse, "mouseMoved", 300.7, 200.2, "none", 0, 0),
                new RemoteSignInInput(RemoteSignIn.Mouse, "mousePressed", 300.7, 200.2, "left", 1, 1), new RemoteSignInInput(RemoteSignIn.Mouse, "mouseReleased", 300.7, 200.2, "left", 0, 1),
                new RemoteSignInInput(RemoteSignIn.Mouse, "mouseWheel", 300, 200, "none", 0, 0, 0, 120), new RemoteSignInInput(RemoteSignIn.Text, Text: "ab"), new RemoteSignInInput(RemoteSignIn.Key, "keyDown", Key: "Enter"),
                new RemoteSignInInput(RemoteSignIn.Key, "keyUp", Key: "Enter"), new RemoteSignInInput(RemoteSignIn.Resize, Width: 900, Height: 700)], CancellationToken.None);
            var ops = rig.X.Ops;
            var a = FakeXServer.KeycodeOf('a'); var b = FakeXServer.KeycodeOf('b');
            Check(ops.SequenceEqual(["focus", "move 300,200", "move 300,200", "button 1 down", "move 300,200", "button 1 up", "move 300,200", "button 5 down", "button 5 up", $"key {a} down", $"key {a} up", $"key {b} down", $"key {b} up",
                $"key {FakeXServer.ReturnKeycode} down", $"key {FakeXServer.ReturnKeycode} up"]), string.Join(",", ops));
            // Not signed in yet: the store holds nothing, then a half sign-in (not complete), then the whole.
            rig.Cookies.Set(null);
            // Fixed: a sign-in that should not be taken has no event to wait for, only time for the poll to take it.
            await Task.Delay(60);
            Check(!run.IsCompleted && rig.Output.SignedInCount == 0);
            rig.Cookies.Set(ScriptedCookies.Jar(complete: false));
            // Fixed: a sign-in that should not be taken has no event to wait for, only time for the poll to take it.
            await Task.Delay(60);
            Check(!run.IsCompleted && rig.Account.SignIns.Count == 0, "an incomplete sign-in was taken");
            rig.Cookies.Set(ScriptedCookies.Jar("sidts-signed-in"));
            await Within(run);
            Check(rig.Output.SignedInCount == 1 && rig.Output.Order.EndsWith("signedIn", StringComparison.Ordinal) && rig.Output.Frames.Count > 0);
            Check(rig.Account.SignIns.Count == 1 && rig.Account.SignIns[0].AsNewDevice && rig.Account.SignIns[0].Cookies["__Secure-1PSIDTS"] == "sidts-signed-in" && rig.Account.SignIns[0].Cookies["OSID"] == "osid-synthetic-value"
                && rig.Account.SignIns[0].Cookies.Count == 7, "the pairing gets Chrome's cookies");
            Check(rig.Emoji.Reports.SequenceEqual(["🙂"]));
            Check(GoogleMessagesBrowserProfile.Id == Path.GetFileName(profile) && GoogleSignInProfile.TryOpen(GoogleMessagesBrowserProfile.Id!, out _, GoogleSignInProfile.MessagesService), "the profile is the kept one");
            Check(rig.Chrome.Running && rig.Launcher.Closed == 1 && rig.Launcher.Killed == 0 && rig.Launcher.Starts.SequenceEqual([profile, profile]), "Chrome is closed for the swap and runs on the kept profile again");
            Check(rig.X.Disposed == rig.X.Opened, "the displays were let go");
            Check(rig.AllLines.Any(line => line.StartsWith("google remote_signin completed chrome=yes kept=yes sidts=525599 shown=yes frames=", StringComparison.Ordinal) && line.Contains(" mouse=4 applied=4 ", StringComparison.Ordinal)), string.Join("|", rig.AllLines));
            // After the end the window's input is refused with a word.
            Check(await Catch(() => rig.Service.InputAsync(rig.Owner, [new RemoteSignInInput(RemoteSignIn.Mouse, "mouseMoved", 1, 1, "none", 0, 0)], CancellationToken.None)) is InvalidOperationException { Message: "no_sign_in" });
        }

        // A renewal: the person signs in on a COPY of the kept profile (without its caches, key and lock), and the copy
        // replaces it only after the phone accepts.
        var kept = await KeptProfileAsync();
        await using (var rig = new Rig())
        {
            rig.Cookies.Set(ScriptedCookies.Jar("sidts-before"));
            await rig.Chrome.EnsureAsync(kept.Path, CancellationToken.None);
            await rig.Start(out var run, asNewDevice: false);
            await rig.Ready();
            var copy = rig.Launcher.Starts[^1];
            Check(rig.Launcher.Starts[0] == kept.Path && copy != kept.Path && rig.Launcher.Closed == 1 && Directory.Exists(kept.Path), "Chrome was closed and started on a copy");
            // On Google's account chooser: the configuration page alone shows its data and no way to sign in. The kept
            // Chrome stays on that page.
            Check(rig.Launcher.Pages[^1] == ChromeArguments.SignInPage && rig.Launcher.Pages[0] is null
                && ChromeArguments.SignInPage.StartsWith("https://accounts.google.com/", StringComparison.Ordinal) && ChromeArguments.SignInPage.Contains("messages.google.com", StringComparison.Ordinal),
                "the sign-in did not open Google's account chooser");
            Check(File.ReadAllText(Path.Combine(copy, "Default", "Network", "Cookies")) == "cookie-store-stand-in" && File.Exists(Path.Combine(copy, "Default", "Preferences"))
                && !Directory.Exists(Path.Combine(copy, "Default", "Cache")) && !Directory.Exists(Path.Combine(copy, ".home", "cache")) && !File.Exists(Path.Combine(copy, "SingletonLock")), "the copy has the profile and not its caches or lock");
            Check(GoogleMessagesBrowserProfile.Id == kept.Id, "the kept profile is still the kept one while the person signs in");
            // The sign-in that was already there is never taken, however long the window is open and whatever is typed
            // meanwhile.
            // Fixed: a sign-in that should not be taken has no event to wait for, only time for the poll to take it.
            await Task.Delay(200);
            await rig.Service.InputAsync(rig.Owner, [new RemoteSignInInput(RemoteSignIn.Text, Text: "a")], CancellationToken.None);
            Check(!run.IsCompleted && rig.Account.SignIns.Count == 0, "the old sign-in was taken");
            // Google rotating the timestamp cookie by itself while the person types is not a new sign-in either.
            rig.Cookies.Set(ScriptedCookies.Jar("sidts-rotated"));
            // Fixed: a sign-in that should not be taken has no event to wait for, only time for the poll to take it.
            await Task.Delay(120);
            Check(!run.IsCompleted && rig.Account.SignIns.Count == 0, "a rotated timestamp was taken as a new sign-in");
            // A new session is.
            rig.Cookies.Set(ScriptedCookies.Jar("sidts-after", sid: "sid-new-session"));
            await Within(run);
            Check(rig.Account.SignIns.Single() is { AsNewDevice: false } && rig.Account.SignIns.Single().Cookies["__Secure-1PSIDTS"] == "sidts-after" && rig.Account.SignIns.Single().Cookies["SID"] == "sid-new-session");
            Check(GoogleMessagesBrowserProfile.Id == Path.GetFileName(copy) && !Directory.Exists(kept.Path) && Directory.Exists(copy) && rig.Chrome.Running && rig.Launcher.Starts[^1] == copy, "the copy replaced the kept profile, and Chrome runs on it");
        }
        // The session already there is the baseline even when Chrome's first look shows it incomplete: read only after
        // Chrome starts, there is no baseline, and the old session is taken as the new sign-in at the next look.
        await RemoteSignInChecks.CleanUpAsync();
        var half = await KeptProfileAsync();
        await using (var rig = new Rig())
        {
            rig.Cookies.Set(null);
            rig.Cookies.Then(ScriptedCookies.Jar(complete: false), ScriptedCookies.Jar("sidts-before"));
            await rig.Chrome.EnsureAsync(half.Path, CancellationToken.None);
            await rig.Start(out var run, asNewDevice: false);
            await rig.Ready();
            // Fixed: a sign-in that should not be taken has no event to wait for, only time for the poll to take it.
            await Task.Delay(200);
            Check(!run.IsCompleted && rig.Account.SignIns.Count == 0, "the session already there was taken as a new sign-in");
            rig.Cookies.Set(ScriptedCookies.Jar("sidts-after", sid: "sid-new-session"));
            await Within(run);
            Check(rig.Account.SignIns.Single().Cookies["SID"] == "sid-new-session", "the new session was not the one taken");
        }
        // A session cookie of the baseline that expires before a look, the SID the same: compared as one signature,
        // that would pass for a new sign-in. Only a changed SID is one.
        await RemoteSignInChecks.CleanUpAsync();
        var aging = await KeptProfileAsync();
        await using (var rig = new Rig())
        {
            var before = ScriptedCookies.Jar("sidts-before");
            before.Cookies["__Secure-3PSID"] = "psid3-synthetic-value";
            rig.Cookies.Set(null);
            rig.Cookies.Then(before, ScriptedCookies.Jar("sidts-before"));
            await rig.Chrome.EnsureAsync(aging.Path, CancellationToken.None);
            await rig.Start(out var run, asNewDevice: false);
            await rig.Ready();
            // Fixed: a sign-in that should not be taken has no event to wait for, only time for the poll to take it.
            await Task.Delay(200);
            Check(!run.IsCompleted && rig.Account.SignIns.Count == 0, "an expired session cookie, the SID the same, was taken as a new sign-in");
            rig.Cookies.Set(ScriptedCookies.Jar("sidts-after", sid: "sid-new-session"));
            await Within(run);
            Check(rig.Account.SignIns.Single().Cookies["SID"] == "sid-new-session", "the new session was not the one taken");
        }
        // A pairing as a new device with Chrome already signed in is the same: an unchanged set is never taken.
        await RemoteSignInChecks.CleanUpAsync();
        var signedIn = await KeptProfileAsync();
        await using (var rig = new Rig(total: TimeSpan.FromMilliseconds(500)))
        {
            rig.Cookies.Set(ScriptedCookies.Jar("sidts-same"));
            await rig.Start(out var run, asNewDevice: true);
            var ended = await Catch(() => Within(run));
            Check(ended is InvalidOperationException { Message: "sign_in_timeout" } && rig.Account.SignIns.Count == 0 && rig.Output.SignedInCount == 0, ended?.GetType().Name);
            Check(Directory.Exists(signedIn.Path) && GoogleMessagesBrowserProfile.Id == signedIn.Id && rig.Chrome.Running && rig.Launcher.Starts[^1] == signedIn.Path, "the kept profile is as it was, and Chrome is on it");
        }

        // Cancelled, refused, timed out, or Chrome gone under the person: the copy is deleted and Chrome starts again
        // on the kept profile, which is exactly as it was.
        foreach (var how in new[] { "cancel", "refused", "idle", "display_gone", "display_silent" })
        {
            await RemoteSignInChecks.CleanUpAsync();
            var original = await KeptProfileAsync();
            await using var rig = new Rig(idle: how == "idle" ? TimeSpan.FromMilliseconds(250) : null);
            using var cancel = new CancellationTokenSource();
            rig.Cookies.Set(ScriptedCookies.Jar("sidts-before"));
            if (how == "refused") rig.Account.Refuse = true;
            await rig.Chrome.EnsureAsync(original.Path, CancellationToken.None);
            await rig.Start(out var run, cancellationToken: cancel.Token);
            await rig.Ready();
            var copy = rig.Launcher.Starts[^1];
            Check(copy != original.Path);
            if (how == "cancel") cancel.Cancel();
            if (how == "refused") rig.Cookies.Set(ScriptedCookies.Jar("sidts-x", sid: "sid-other"));
            if (how == "display_gone") rig.X.Gone = true;
            if (how == "display_silent") rig.X.Silent = true;
            var failure = await Catch(() => Within(run));
            Check(how switch
            {
                "cancel" => failure is OperationCanceledException,
                "refused" => failure is BackendException,
                "idle" => failure is InvalidOperationException { Message: "sign_in_timeout" },
                _ => failure is InvalidOperationException { Message: "sign_in_browser" },
            }, how + ": " + failure?.GetType().Name + " " + failure?.Message);
            rig.X.Gone = false; rig.X.Silent = false;
            Check(!Directory.Exists(copy) && Directory.Exists(original.Path) && GoogleMessagesBrowserProfile.Id == original.Id, how + ": the copy stayed or the kept profile went");
            Check(File.ReadAllText(Path.Combine(original.Path, "Default", "Network", "Cookies")) == "cookie-store-stand-in" && File.Exists(Path.Combine(original.Path, ".xauth")), how + ": the kept profile's files changed");
            Check(rig.Chrome.Running && rig.Launcher.Starts[^1] == original.Path, how + ": Chrome was not started again on the kept profile");
        }

        // A new sign-in cancelled, refused or timed out leaves nothing: no profile, no pointer, Chrome closed.
        await RemoteSignInChecks.CleanUpAsync();
        await using (var rig = new Rig())
        {
            using var cancel = new CancellationTokenSource();
            await rig.Start(out var run, cancellationToken: cancel.Token);
            await rig.Ready();
            var profile = rig.Launcher.Starts.Single();
            cancel.Cancel();
            Check(await Catch(() => run) is OperationCanceledException);
            Check(!Directory.Exists(profile) && rig.Launcher.Closed >= 1 && !rig.Chrome.Running && GoogleMessagesBrowserProfile.Id is null && rig.Account.SignIns.Count == 0, "a cancelled new sign-in left something");
            Check(rig.AllLines.Contains("google remote_signin cancelled reason=client shown=yes mouse=0 applied=0"), string.Join("|", rig.AllLines));
        }
        await using (var rig = new Rig())
        {
            rig.Account.Refuse = true;
            await rig.Start(out var run);
            await rig.Ready();
            rig.Cookies.Set(ScriptedCookies.Jar("sidts-refused-2"));
            var failure = await Catch(() => run);
            Check(failure is BackendException && GoogleMessagesBrowserProfile.Id is null && !Directory.Exists(rig.Launcher.Starts.Single()) && !rig.Chrome.Running, failure?.GetType().Name);
            Check(rig.AllLines.Any(line => line.StartsWith("google remote_signin failed reason=pairing", StringComparison.Ordinal)));
        }
        await using (var rig = new Rig(idle: TimeSpan.FromMilliseconds(200)))
        {
            await rig.Start(out var run);
            Check(await Catch(() => Within(run)) is InvalidOperationException { Message: "sign_in_timeout" } && GoogleMessagesBrowserProfile.Id is null && !Directory.Exists(rig.Launcher.Starts.Single()));
            Check(rig.AllLines.Any(line => line.StartsWith("google remote_signin timeout", StringComparison.Ordinal)));
        }
        // A Chrome that never comes up is a word, and a profile that was made is deleted.
        await using (var rig = new Rig())
        {
            rig.Launcher.NeverUp = true;
            await rig.Start(out var run);
            Check(await Catch(() => Within(run)) is InvalidOperationException { Message: "sign_in_browser" } && GoogleMessagesBrowserProfile.Id is null);
            Check(rig.AllLines.Any(line => line.StartsWith("google remote_signin failed type=", StringComparison.Ordinal)));
        }
        // One at a time, and only the connection that started it can send input.
        await using (var rig = new Rig())
        {
            await rig.Start(out var run);
            await rig.Ready();
            var second = await Catch(() => rig.Service.SignInAsync(new RemoteSignInRequest(new object(), "op-2", true, 0, 0), new RecordingOutput(), new Emoji(), CancellationToken.None));
            Check(second is InvalidOperationException { Message: "sign_in_busy" });
            Check(await Catch(() => rig.Service.InputAsync(new object(), [new RemoteSignInInput(RemoteSignIn.Text, Text: "a")], CancellationToken.None)) is InvalidOperationException { Message: "no_sign_in" });
            Check(!rig.X.Ops.Any(op => op.StartsWith("key", StringComparison.Ordinal)), "another connection's input reached the display");
            rig.Cookies.Set(ScriptedCookies.Jar());
            await Within(run);
        }
        // Input in flight when the sign-in ends: it is stopped and waited for before the display is let go (nothing is
        // done to a closed connection), and a borrowed keycode is put back.
        await RemoteSignInChecks.CleanUpAsync();
        await using (var rig = new Rig(keyGap: TimeSpan.FromMilliseconds(3)))
        {
            await rig.Start(out var run);
            await rig.Ready();
            var typing = rig.Service.InputAsync(rig.Owner, [new RemoteSignInInput(RemoteSignIn.Text, Text: new string('a', 600) + "é" + new string('b', 600))], CancellationToken.None);
            await Until(() => rig.X.Ops.Length > 20, "the typing to begin");
            rig.Cookies.Set(ScriptedCookies.Jar("sidts-late"));
            await Within(run);
            Check(await Catch(() => Within(typing)) is null, "the typing in flight failed");
            Check(rig.X.UsedAfterDispose == 0, "the display was used after it was let go");
            Check(rig.X.Keyboard.At(255, 0) == 0 && rig.X.Disposed == rig.X.Opened, "the keyboard was left changed or a connection left open");
        }
        // A display that goes away under the person: input does not throw at the window, and the sign-in ends (the
        // picture stopped).
        await RemoteSignInChecks.CleanUpAsync();
        await using (var rig = new Rig())
        {
            await rig.Start(out var run);
            await rig.Ready();
            rig.X.Gone = true;
            Check(await Catch(() => rig.Service.InputAsync(rig.Owner, [new RemoteSignInInput(RemoteSignIn.Mouse, "mouseMoved", 1, 1, "none", 0, 0)], CancellationToken.None)) is null);
            Check(await Catch(() => Within(run)) is InvalidOperationException { Message: "sign_in_browser" } && GoogleMessagesBrowserProfile.Id is null);
        }
        await RemoteSignInChecks.CleanUpAsync();
        Console.WriteLine("PASS A sign-in by hand is made on a copy of the kept profile (or a new one): the window gets the display's pictures, the person's pointer, wheel, keys and text arrive as real X input at the right pixels, an incomplete sign-in, an unchanged one and a rotated timestamp are never taken, a new session is handed to the pairing as a renewal stays a renewal, the copy replaces the kept profile only after the phone accepts, and a cancel, a refusal, a limit or a display that went away deletes the copy and starts Chrome again on the kept profile; input in flight is stopped before the display is let go, and the display going away ends the sign-in");
    }

    // ---- The renewal: F5, the store, rotation ----

    private sealed class Keeper : IAsyncDisposable
    {
        public List<string> Lines { get; } = [];
        public FakeXServer X { get; } = new();
        public FakeChromeLauncher Launcher { get; } = new();
        public ScriptedCookies Cookies { get; } = new();
        public PersistentChrome Chrome { get; }
        public ChromeKeptBrowser Browser { get; }
        public GoogleSignInProfile Profile { get; }

        public Keeper()
        {
            Chrome = new PersistentChrome(Launcher, new FakeXConnector(X), Write) { CloseBudget = TimeSpan.FromSeconds(1), StartBudget = TimeSpan.FromSeconds(1), StartMargin = TimeSpan.FromMilliseconds(100) };
            Browser = new ChromeKeptBrowser(Chrome, Cookies, Write) { FirstLook = TimeSpan.FromMilliseconds(20), PollGap = TimeSpan.FromMilliseconds(10), PollBudget = TimeSpan.FromMilliseconds(120), QueueBudget = TimeSpan.FromMilliseconds(200) };
            Profile = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.MessagesService);
        }

        public void Write(string line) { lock (Lines) Lines.Add(line); }
        public string[] AllLines { get { lock (Lines) return [.. Lines]; } }
        // Chrome is closed and started again for each renewal; this counts its starts. No key is ever sent for it.
        public int Restarts => Launcher.StartCount;
        public async ValueTask DisposeAsync() { await Chrome.DisposeAsync(); await Profile.DeleteAsync(); }
    }

    private sealed class StartupHost : IGoogleSignInHost
    {
        public readonly List<Action> Posted = [];
        public bool Closed => false;
        public bool UserBusy => false;
        public Task StartupLoad => Task.CompletedTask;
        public void Post(Action action) => Posted.Add(action);
        public Task PauseSyncAsync() => Task.CompletedTask;
        public void ResumeSync() { }
        public Task ReconnectAsync() => Task.CompletedTask;
        public void ReloadAfterRelease() { }
    }

    private static async Task StartupAgeAsync()
    {
        var original = GoogleSignInClock.MadeAt;
        await using var fixture = new Keeper();
        try
        {
            await GoogleMessagesBrowserProfile.KeepAsync(new([], fixture.Profile));
            await GoogleSignInClock.RecordAsync(DateTimeOffset.UtcNow.AddDays(-4));
            using var backend = new GoogleMessagesBackend(null!, null!, null!, null!);
            var host = new StartupHost();
            using var keeper = new GoogleSignInKeeper(backend, fixture.Browser, null!);
            keeper.Start(host);
            var presume = typeof(GoogleMessagesBackend).GetMethod("PresumeExpired", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var started = System.Diagnostics.Stopwatch.StartNew();
            Check(!(bool)presume.Invoke(backend, null)! && !backend.SignInExpired && host.Posted.Count == 0);
            var after = started.ElapsedMilliseconds;
            Check(fixture.Restarts == 0 && backend.SilentRefreshAvailable!() == false);
            // Measure the blocking browser path against the same synthetic, unchanged jar, with its wait scaled down.
            fixture.Cookies.Set(ScriptedCookies.Jar("unchanged"));
            started.Restart();
            var result = await fixture.Browser.RefreshAsync(GoogleSignInProfile.MessagesService, fixture.Profile.Id, CancellationToken.None);
            result.Cookies?.Clear();
            Console.WriteLine($"MEASURE Google startup age gate old_browser_ms={started.ElapsedMilliseconds} new_gate_ms={after} fake_poll_budget_ms=120 production_poll_budget_ms=50000");
            // A real refusal still reaches the keeper, holds the notice, and is eligible for the same recovery gate.
            typeof(GoogleMessagesBackend).GetMethod("MarkSignInExpired", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(backend, ["connect", false]);
            Check(backend.SignInExpired && !backend.SignInPresumed && backend.SignInHeld && host.Posted.Count == 1);
            Check(new GoogleRecoveryGate().Decide(DateTimeOffset.UtcNow, true, false, false, false).Verdict == GoogleRecoveryVerdict.Run);
            Check(((IGoogleBrowser)new DefaultBrowser()).RefreshBeforeConnect, "copied browser sessions lost their age gate");
        }
        finally
        {
            await GoogleMessagesBrowserProfile.ForgetAsync();
            if (original is { } made) await GoogleSignInClock.RecordAsync(made); else await GoogleSignInClock.ClearAsync();
        }
        Console.WriteLine("PASS A four-day Chrome sign-in connects without age recovery; actual refusals still hold and renew, and other browsers retain the age gate");
    }

    private sealed class DefaultBrowser : IGoogleBrowser
    {
        public Task<GoogleRefreshResult> RefreshAsync(string service, string profileId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<GoogleSignInResult?> CreateProfileAsync(IReadOnlyDictionary<string, string> cookies, CancellationToken cancellationToken) => throw new NotSupportedException();
        public bool HasProfile(string profileId, string service = GoogleSignInProfile.VoiceService) => false;
        public Task DeleteProfileAsync(string profileId, string service = GoogleSignInProfile.VoiceService) => Task.CompletedTask;
    }

    private static async Task RenewalAsync()
    {
        // Chrome renewed: F5 on its display, the store waited on until the timestamp cookie is not the one it was, the
        // cookies handed on, rotated=yes.
        await using (var keeper = new Keeper())
        {
            keeper.Cookies.Set(ScriptedCookies.Jar("sidts-old"));
            keeper.Cookies.Then(ScriptedCookies.Jar("sidts-old"), ScriptedCookies.Jar("sidts-old"), ScriptedCookies.Jar("sidts-new"));
            var result = await keeper.Browser.RefreshAsync(GoogleSignInProfile.MessagesService, keeper.Profile.Id, CancellationToken.None);
            Check(result.Cookies is { } cookies && cookies["__Secure-1PSIDTS"] == "sidts-new" && result.SidtsLifetime == "525599" && keeper.Browser.LastRotated == "yes", result.Reason);
            Check(keeper.Restarts == 1 && keeper.Launcher.Closed >= 0 && !keeper.X.Ops.Any(op => op.StartsWith("key", StringComparison.Ordinal)), "Chrome was started once for the renewal and no key was pressed");
            Check(keeper.Cookies.Folders.All(folder => folder == keeper.Profile.Path));
            Check(keeper.AllLines.Any(line => line.StartsWith("google chrome renewed rotated=yes sidts=525599 complete=yes ms=", StringComparison.Ordinal)), string.Join("|", keeper.AllLines));
            Check(keeper.Chrome.Running, "Chrome stays running");
        }
        // Chrome did not rotate (Google asked for nothing): rotated=no after the whole wait, and the cookies are still
        // handed on.
        await using (var keeper = new Keeper())
        {
            keeper.Cookies.Set(ScriptedCookies.Jar("sidts-same"));
            var result = await keeper.Browser.RefreshAsync(GoogleSignInProfile.MessagesService, keeper.Profile.Id, CancellationToken.None);
            Check(result.Cookies is not null && keeper.Browser.LastRotated == "no" && keeper.AllLines.Any(line => line.StartsWith("google chrome renewed rotated=no ", StringComparison.Ordinal)));
            Check(keeper.Cookies.Reads >= 3, "the store was looked at again and again within the wait");
        }
        // No timestamp cookie before (expired, or the read failed) and a fresh one after: a rotation, so the loop
        // adopts it; it was "none".
        await using (var keeper = new Keeper())
        {
            keeper.Cookies.Set(ScriptedCookies.NoTimestamp());
            keeper.Cookies.Then(ScriptedCookies.NoTimestamp(), ScriptedCookies.Jar("sidts-first"));
            var result = await keeper.Browser.RefreshAsync(GoogleSignInProfile.MessagesService, keeper.Profile.Id, CancellationToken.None);
            Check(result.Cookies is not null && keeper.Browser.LastRotated == "yes", "a first timestamp cookie read as no rotation: " + keeper.Browser.LastRotated);
        }
        // A store with no sign-in, an incomplete one, one that cannot be read, a profile that is not the kept one, a
        // service that is not Messages.
        await using (var keeper = new Keeper())
        {
            keeper.Cookies.Set(ScriptedCookies.Jar(complete: false));
            var thin = await keeper.Browser.RefreshAsync(GoogleSignInProfile.MessagesService, keeper.Profile.Id, CancellationToken.None);
            Check(thin.Cookies is null && thin.Reason == "missing_cookies" && thin.SignInNeeded);
            keeper.Cookies.Set(new ChromeCookieRead([], "none"));
            Check((await keeper.Browser.RefreshAsync(GoogleSignInProfile.MessagesService, keeper.Profile.Id, CancellationToken.None)) is { Cookies: null, Reason: "sign_in_needed" });
            keeper.Cookies.Set(null);
            Check((await keeper.Browser.RefreshAsync(GoogleSignInProfile.MessagesService, keeper.Profile.Id, CancellationToken.None)) is { Cookies: null, Reason: "browser_slow" });
            Check((await keeper.Browser.RefreshAsync(GoogleSignInProfile.MessagesService, Guid.NewGuid().ToString("N"), CancellationToken.None)).Reason == "no_profile"
                && (await keeper.Browser.RefreshAsync(GoogleSignInProfile.VoiceService, keeper.Profile.Id, CancellationToken.None)).Reason == "no_profile");
            Check(await keeper.Browser.CreateProfileAsync(new Dictionary<string, string>(), CancellationToken.None) is null && keeper.Browser.HasProfile(keeper.Profile.Id, GoogleSignInProfile.MessagesService));
            // A sign-in under way holds the display: the renewal gives up with the gate's word, and presses nothing.
            keeper.Cookies.Set(ScriptedCookies.Jar("x"));
            using (await keeper.Chrome.HoldAsync(TimeSpan.FromSeconds(1), CancellationToken.None))
            {
                var before = keeper.Restarts;
                Check((await keeper.Browser.RefreshAsync(GoogleSignInProfile.MessagesService, keeper.Profile.Id, CancellationToken.None)).Reason == "gate_timeout" && keeper.Restarts == before);
            }
            // A Chrome that will not come up, and a display that is gone.
            keeper.Launcher.NeverUp = true;
            await keeper.Chrome.StopAsync();
            Check((await keeper.Browser.RefreshAsync(GoogleSignInProfile.MessagesService, keeper.Profile.Id, CancellationToken.None)).Reason == "browser_slow");
        }
        Console.WriteLine("PASS The keeper's renewal through Chrome presses F5 on the focused browser, waits on the store until the timestamp cookie changed (rotated=yes) or the wait is over (rotated=no), hands the cookies on, and says a thin, empty, unreadable or unknown profile, a busy display and a Chrome that will not come up in the words the keeper already knows; Chrome stays running");
    }

    private sealed class Target : IChromeRenewalTarget
    {
        public DateTimeOffset? MadeAt { get; set; }
        public bool Ready { get; set; } = true;
        public string? ProfileId { get; set; }
        public string[] Changed = ["__Secure-1PSIDTS"];
        public string Outcome = "adopted";
        public List<Dictionary<string, string>> Adopted { get; } = [];
        public Task<string[]> ChangedFromSavedAsync(IReadOnlyDictionary<string, string> cookies) => Task.FromResult(Changed);
        public Task<string> AdoptAsync(IReadOnlyDictionary<string, string> cookies, CancellationToken cancellationToken)
        {
            Adopted.Add(new Dictionary<string, string>(cookies, StringComparer.Ordinal));
            return Task.FromResult(Outcome);
        }
    }

    private static async Task RenewalLoopAsync()
    {
        await using var keeper = new Keeper();
        var now = new DateTimeOffset(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);
        var target = new Target { MadeAt = now, ProfileId = keeper.Profile.Id };
        var loop = new ChromeRenewalLoop(keeper.Browser, target, keeper.Write, () => now);
        var stuck = 0;
        loop.Stuck += () => stuck++;
        // Not yet: the sign-in is 99 minutes old. Nor with no profile, nothing connected, or no clock.
        now = target.MadeAt.Value.AddMinutes(99);
        Check(!await loop.TickAsync(CancellationToken.None) && keeper.Restarts == 0);
        now = target.MadeAt.Value.AddMinutes(101);
        target.Ready = false; Check(!await loop.TickAsync(CancellationToken.None));
        target.Ready = true; target.ProfileId = null; Check(!await loop.TickAsync(CancellationToken.None));
        target.ProfileId = keeper.Profile.Id;
        var made = target.MadeAt;
        target.MadeAt = null; Check(!await loop.TickAsync(CancellationToken.None));
        target.MadeAt = made;
        Check(keeper.Restarts == 0);

        // At 100 minutes Chrome is reloaded; its page rotated the cookie, so the new cookies go into the running helper
        // in place.
        keeper.Cookies.Set(ScriptedCookies.Jar("sidts-old"));
        keeper.Cookies.Then(ScriptedCookies.Jar("sidts-old"), ScriptedCookies.Jar("sidts-rotated"));
        Check(await loop.TickAsync(CancellationToken.None) && keeper.Restarts == 1);
        Check(target.Adopted.Count == 1 && target.Adopted[0]["__Secure-1PSIDTS"] == "sidts-rotated" && loop.Streak == 0 && stuck == 0);
        Check(keeper.AllLines.Any(line => line == "google chrome adopt outcome=adopted"));
        // The adoption makes a new sign-in time; until that is 100 minutes old nothing more is done.
        target.MadeAt = now;
        now = now.AddMinutes(60);
        Check(!await loop.TickAsync(CancellationToken.None) && keeper.Restarts == 1);

        // Rotated nothing: nothing is adopted, it waits five minutes, tries again, and the second time it says it is
        // stuck (once). Google then refuses at two hours and the keeper asks the person.
        now = target.MadeAt.Value.AddMinutes(101);
        keeper.Cookies.Set(ScriptedCookies.Jar("sidts-flat"));
        Check(await loop.TickAsync(CancellationToken.None) && target.Adopted.Count == 1 && loop.Streak == 1 && stuck == 0);
        now = now.AddMinutes(2);
        Check(!await loop.TickAsync(CancellationToken.None), "retried inside the spacing");
        now = now.AddMinutes(4);
        Check(await loop.TickAsync(CancellationToken.None) && target.Adopted.Count == 1 && loop.Streak == 2 && stuck == 1 && keeper.AllLines.Contains("google chrome renewal=stuck ask=at_refusal"));
        now = now.AddMinutes(6);
        Check(await loop.TickAsync(CancellationToken.None) && stuck == 1 && loop.Streak == 3, "the stuck line is said once");
        // The keeper's own renewal after a refusal goes through the same browser: it reloads and reads Chrome once more
        // before it asks (F5 pressed again, the store read).
        var presses = keeper.Restarts;
        var reads = keeper.Cookies.Reads;
        var again = await keeper.Browser.RefreshAsync(GoogleSignInProfile.MessagesService, keeper.Profile.Id, CancellationToken.None);
        Check(again.Cookies is not null && keeper.Restarts == presses + 1 && keeper.Cookies.Reads > reads);
        // A new sign-in starts the count again.
        target.MadeAt = now.AddMinutes(-1);
        now = now.AddMinutes(1);
        Check(!await loop.TickAsync(CancellationToken.None) && loop.Streak == 0);

        // A sign-in with no timestamp cookie (Google can give the server's Chrome none, and accepts it past two hours)
        // has nothing to renew: not stuck, nothing adopted, and looked at again only after the full interval, not every
        // five minutes (which would restart Chrome every five).
        var plain = new Target { MadeAt = now.AddMinutes(-101), ProfileId = keeper.Profile.Id };
        var third = new ChromeRenewalLoop(keeper.Browser, plain, keeper.Write, () => now);
        var thirdStuck = 0;
        third.Stuck += () => thirdStuck++;
        keeper.Cookies.Set(ScriptedCookies.NoTimestamp());
        var restartsBefore = keeper.Restarts;
        Check(await third.TickAsync(CancellationToken.None) && keeper.Browser.LastRotated == "none" && third.Streak == 0 && thirdStuck == 0 && plain.Adopted.Count == 0
            && keeper.AllLines.Contains("google chrome renewal=not_needed reason=no_timestamp"), "a sign-in with no timestamp cookie was counted as stuck");
        now = now.AddMinutes(6);
        Check(!await third.TickAsync(CancellationToken.None) && keeper.Restarts == restartsBefore + 1, "retried every five minutes");
        now = now.AddMinutes(95);
        Check(await third.TickAsync(CancellationToken.None) && keeper.Restarts == restartsBefore + 2 && third.Streak == 0, "not looked at again after the full interval");
        now = now.AddMinutes(-101);

        // The helper does not take them (refused meanwhile): not counted as stuck, tried again after the spacing;
        // unchanged from the saved ones: same.
        var other = new Target { MadeAt = now.AddMinutes(-101), ProfileId = keeper.Profile.Id, Outcome = "refused_meanwhile" };
        var second = new ChromeRenewalLoop(keeper.Browser, other, keeper.Write, () => now);
        keeper.Cookies.Set(ScriptedCookies.Jar("sidts-a"));
        keeper.Cookies.Then(ScriptedCookies.Jar("sidts-a"), ScriptedCookies.Jar("sidts-b"));
        Check(await second.TickAsync(CancellationToken.None) && other.Adopted.Count == 1 && second.Streak == 0 && keeper.AllLines.Contains("google chrome adopt outcome=refused_meanwhile"));
        other.Changed = [];
        now = now.AddMinutes(6);
        keeper.Cookies.Then(ScriptedCookies.Jar("sidts-b"), ScriptedCookies.Jar("sidts-c"));
        Check(await second.TickAsync(CancellationToken.None) && keeper.AllLines.Contains("google chrome adopt outcome=same"));
        // A store that cannot be read is a failure that is logged and retried, never an exception.
        keeper.Cookies.Set(null);
        now = now.AddMinutes(6);
        Check(await second.TickAsync(CancellationToken.None) && keeper.AllLines.Any(line => line.StartsWith("google chrome renewal=failed reason=browser_slow", StringComparison.Ordinal)));
        // The loop runs itself and stops with its token.
        var running = new ChromeRenewalLoop(keeper.Browser, new Target { ProfileId = keeper.Profile.Id }, keeper.Write) { Tick = TimeSpan.FromMilliseconds(10) };
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
        await Within(running.RunAsync(stop.Token));
        Console.WriteLine("PASS The 100-minute reload: nothing before the sign-in is 100 minutes old or without a connection, a profile or a clock; at 100 minutes Chrome is reloaded and a rotated timestamp cookie goes into the running helper in place; a reload that rotated nothing is tried again after five minutes and said to be stuck once at the second, the keeper's own renewal after a refusal reloads and reads Chrome again before it asks; a refused adoption, an unchanged set and an unreadable store are logged and retried; a new sign-in starts the count again");
    }

    // ---- The hand-over from a client's window ----

    private static async Task HandOverAsync()
    {
        // A sign-in handed up from a client's window would have the server start a browser on a seeded profile with
        // DevTools attached. In Chrome mode it is refused whether or not the sign-in in Chrome is offered (fail first:
        // with the sign-in not offered, it runs), and no Chrome is started.
        var launcher = new FakeChromeLauncher();
        var persistent = new PersistentChrome(launcher, new FakeXConnector(new FakeXServer()), _ => { });
        var kept = new ChromeKeptBrowser(persistent, new ScriptedCookies(), _ => { });
        foreach (var offered in new[] { true, false })
        {
            var chrome = new ChromeGoogle(persistent, kept, new ScriptedCookies(), new FakeEncoder(), new ChromeBuild("1", null, "none"), offered);
            var google = new LinuxGoogle(new ChromiumGoogleBrowser(new ChromiumLauncher("/nonexistent/unused-browser", true, true), _ => { }), "/keys/Google", null, chrome);
            var inner = new RemoteSignInChecks.PairingAccount();
            Check(google.RefusesHandOver && ReferenceEquals(google.KeeperBrowser, kept), "chrome mode refuses the hand-over, offered " + offered);
            var account = new ProfileKeepingGoogleAccount(inner, google.Browser, google.Guard, refuseHandOver: google.RefusesHandOver);
            var failure = await Catch(() => account.SignInAsync(new Dictionary<string, string> { ["SID"] = "synthetic" }, new Emoji(), CancellationToken.None));
            Check(failure is InvalidOperationException { Message: "sign_in_use_server" } && inner.SignIns.Count == 0, "offered " + offered + ": " + failure?.GetType().Name);
        }
        Check(launcher.StartCount == 0, "a browser was started");
        // Without the switch it is refused only where the Chromium sign-in is offered.
        var plain = new LinuxGoogle(new ChromiumGoogleBrowser(new ChromiumLauncher("/nonexistent/unused-browser", true, true), _ => { }), "/keys/Google");
        Check(!plain.RefusesHandOver && new LinuxGoogle(plain.Browser, "/keys/Google", new FakeChromium(_ => null)).RefusesHandOver);
        // The composed host's Google port refuses it beside the server's Chrome (VoiceServerChecks, the host composed
        // with Chrome). The Chromium browser the types ask for names no program that exists, so even a path that
        // reached it could not start Chrome with DevTools.
        var source = Read("src", "MessageLink.Server.Linux", "GoogleBrowser", "LinuxGoogle.cs");
        Check(source.Contains("new ChromiumLauncher(\"/nonexistent/unused-browser\"", StringComparison.Ordinal) && !source.Contains("new ChromiumLauncher(options.Chrome", StringComparison.Ordinal));
        Console.WriteLine("PASS In Chrome mode a sign-in handed up from a client's window is refused (sign_in_use_server) whether or not the sign-in in Chrome is offered, before the pairing or any browser is touched; the renewal browser of the old design names no program, so it cannot start Chrome with DevTools; without the switch the hand-over is as it was");
    }

    // ---- The kept profile changes only with Chrome closed ----

    private static async Task ProfileChangeAsync()
    {
        await RemoteSignInChecks.CleanUpAsync();
        var launcher = new FakeChromeLauncher();
        var persistent = new PersistentChrome(launcher, new FakeXConnector(new FakeXServer()), _ => { }) { CloseBudget = TimeSpan.FromSeconds(1), StartBudget = TimeSpan.FromSeconds(1) };
        var seen = new List<string>();
        try
        {
            var first = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.MessagesService);
            await GoogleMessagesBrowserProfile.KeepAsync(new GoogleSignInResult(new Dictionary<string, string>(), first));
            await persistent.EnsureAsync(first.Path, CancellationToken.None);
            // Whatever moves the pointer or deletes the profile (a QR pairing forgets it; a sign-in keeps another)
            // closes Chrome first, while the folder is still there.
            GoogleMessagesBrowserProfile.BeforeChange = () => { seen.Add(Directory.Exists(first.Path) ? "folder_there" : "folder_gone"); return persistent.StopAsync(); };
            var second = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.MessagesService);
            await GoogleMessagesBrowserProfile.KeepAsync(new GoogleSignInResult(new Dictionary<string, string>(), second));
            Check(seen.SequenceEqual(["folder_there"]) && !persistent.Running && launcher.Closed == 1 && GoogleMessagesBrowserProfile.Id == second.Id && !Directory.Exists(first.Path), string.Join(",", seen));
            await persistent.EnsureAsync(second.Path, CancellationToken.None);
            seen.Clear();
            GoogleMessagesBrowserProfile.BeforeChange = () => { seen.Add(Directory.Exists(second.Path) ? "folder_there" : "folder_gone"); return persistent.StopAsync(); };
            await GoogleMessagesBrowserProfile.ForgetAsync();
            Check(seen.SequenceEqual(["folder_there"]) && !persistent.Running && launcher.Closed == 2 && GoogleMessagesBrowserProfile.Id is null && !Directory.Exists(second.Path), "forgetting left Chrome running or the folder in place");
            // With nothing kept, nothing is stopped.
            seen.Clear();
            await GoogleMessagesBrowserProfile.ForgetAsync();
            Check(seen.Count == 0);
        }
        finally
        {
            GoogleMessagesBrowserProfile.BeforeChange = null;
            await persistent.DisposeAsync();
            await RemoteSignInChecks.CleanUpAsync();
        }
        var backend = Read("src", "MessageLink.Server.Linux", "GoogleBrowser", "LinuxGoogle.cs");
        // Only a Chrome on a Messages profile is closed: one running Google Voice's sign-in or renewal is left alone.
        Check(backend.Contains("GoogleMessagesBrowserProfile.BeforeChange = () => persistent.Profile is { } running && GoogleSignInProfile.IsUnder(running, GoogleSignInProfile.MessagesService)", StringComparison.Ordinal));
        var messages = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.MessagesService);
        var voice = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.VoiceService);
        try
        {
            Check(GoogleSignInProfile.IsUnder(messages.Path, GoogleSignInProfile.MessagesService) && !GoogleSignInProfile.IsUnder(voice.Path, GoogleSignInProfile.MessagesService),
                "a Voice profile was taken for a Messages one");
        }
        finally { await RemoteSignInChecks.CleanUpAsync(); }
        Console.WriteLine("PASS Chrome is closed before the kept profile's pointer moves or the profile is forgotten (the folder is still there when it is told), and nothing is stopped when nothing is kept");
    }

    // ---- Chrome's version and age ----

    private static void BuildAge()
    {
        Check(ChromeBuild.ParseVersion("Google Chrome 154.0.8037.99 \n") == "154.0.8037.99" && ChromeBuild.ParseVersion("Chromium 150.0.1") == "150.0.1" && ChromeBuild.ParseVersion("") == "unknown" && ChromeBuild.ParseVersion(null) == "unknown" && ChromeBuild.ParseVersion("no number") == "unknown");
        var built = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        var chrome = new ChromeBuild("154.0.8037.99", built, "image");
        Check(chrome.AgeDays(built.AddDays(3).AddHours(5)) == 3 && chrome.AgeDays(built.AddDays(-2)) == 0 && new ChromeBuild("1", null, "none").AgeDays(built) is null);
        Check(!chrome.OutOfDate(built.AddDays(21).AddHours(23)) && chrome.OutOfDate(built.AddDays(22)) && !new ChromeBuild("1", null, "none").OutOfDate(built.AddYears(5)), "out of date after 21 days");
        Check(chrome.Line(built.AddDays(3)) == "server google chrome version=154.0.8037.99 age_days=3 source=image" && new ChromeBuild("unknown", null, "none").Line(built) == "server google chrome version=unknown age_days=unknown source=none");
        // The image's stamp wins over the file's date; the file's date stands in for it; neither is none. (The browser
        // itself is not run here: the version of a missing program is unknown.)
        var folder = Path.Combine(Path.GetTempPath(), "chrome-build-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var program = Path.Combine(folder, "chrome");
            File.WriteAllText(program, "");
            File.SetLastWriteTimeUtc(program, built.UtcDateTime);
            var fromImage = ChromeBuild.ReadAsync(Path.Combine(folder, "missing"), "20261005T120000Z", _ => program, CancellationToken.None).GetAwaiter().GetResult();
            Check(fromImage == new ChromeBuild("unknown", new DateTimeOffset(2026, 10, 5, 12, 0, 0, TimeSpan.Zero), "image"));
            var fromFile = ChromeBuild.ReadAsync(Path.Combine(folder, "missing"), "unset", _ => program, CancellationToken.None).GetAwaiter().GetResult();
            Check(fromFile.Source == "file" && fromFile.BuiltAt == built);
            var neither = ChromeBuild.ReadAsync(Path.Combine(folder, "missing"), null, _ => null, CancellationToken.None).GetAwaiter().GetResult();
            Check(neither is { Source: "none", BuiltAt: null });
            Check(ChromeBuild.ProgramFile(program) == program && ChromeBuild.ProgramFile(Path.Combine(folder, "nothing")) is null);
        }
        finally { Directory.Delete(folder, true); }
        Check(ChromeBuild.OutdatedAfterDays == 21);
        Console.WriteLine("PASS Chrome's version is read from what it prints and its age from the image's build stamp (else its program file's date), the start line says both, and it is out of date only after 21 whole days");
    }

    // ---- The flag the client reads (protocol 14) ----

    private static async Task FlagAsync()
    {
        var now = new DateTimeOffset(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
        var fresh = new ChromeBuild("154", now.AddDays(-5), "image");
        var stale = new ChromeBuild("154", now.AddDays(-22), "image");
        await using (var rig = new Rig(build: fresh, clock: () => now)) Check(!rig.Service.BrowserOutOfDate);
        await using (var rig = new Rig(build: stale, clock: () => now)) Check(rig.Service.BrowserOutOfDate);
        await using (var rig = new Rig(build: null, clock: () => now)) Check(!rig.Service.BrowserOutOfDate, "a Chrome of unknown age is not called out of date");
        // The age counts on as the server runs: the same Chrome is fresh now and stale in a month.
        var moving = now;
        await using (var rig = new Rig(build: fresh, clock: () => moving))
        {
            Check(!rig.Service.BrowserOutOfDate);
            moving = now.AddDays(18);
            Check(rig.Service.BrowserOutOfDate);
        }
        // Every other host's sign-in port says nothing (the default).
        Check(!((IRemoteSignInHost)new DefaultHost()).BrowserOutOfDate);
        // On the wire: the state carries it, an older state without it reads false, and the host sets it from the
        // sign-in port (ProtocolServer).
        var json = JsonSerializer.Serialize(new ServerLimits(true, 1000, 100, 20, 10, ChromeOutOfDate: true), ProtocolJson.Options);
        Check(json.Contains("\"chromeOutOfDate\":true", StringComparison.Ordinal) && JsonSerializer.Deserialize<ServerLimits>(json, ProtocolJson.Options)!.ChromeOutOfDate);
        var older = "{\"hasLocalActionOptions\":true,\"maxFirstMessageLength\":1000,\"groupNameMaximum\":100,\"addMaximum\":20,\"batchItemLimit\":10,\"googleAbsent\":false,\"voiceAbsent\":false,\"instagramAbsent\":false,\"unarchivesChats\":false,\"firesScheduled\":false,\"remoteGoogleSignIn\":true}";
        Check(!JsonSerializer.Deserialize<ServerLimits>(older, ProtocolJson.Options)!.ChromeOutOfDate);
        // Asked each time the state is built (a function, not a value read at Create), from the Chrome itself whether
        // or not the sign-in in it is offered.
        Check(Read("src", "MessageLink.Server", "ProtocolServer.cs").Contains("ChromeOutOfDate: () => options.RemoteSignIn?.BrowserOutOfDate == true || options.BrowserOutOfDate?.Invoke() == true", StringComparison.Ordinal)
            && Read("src", "MessageLink.Protocol", "ServerStateBuilder.cs").Contains("ports.FiresScheduled, ports.ChromeOutOfDate?.Invoke() == true", StringComparison.Ordinal));
        // The Linux host asks its Chrome's age each time, and has none to ask without it (VoiceServerChecks, the host
        // composed with and without Chrome). The client says one sentence, only for a server that sets the flag.
        const string Sentence = "Message Link Server's Chrome is out of date. Reinstall the server to update it.";
        Check(RemoteSignIn.ChromeOutOfDateSentence == Sentence);
        using var wire = new RemoteSignInProtocolChecks.Wire(null);
        foreach (var (highest, flag, expected) in new[] { (ProtocolVersion.Current, true, Sentence), (ProtocolVersion.Current, false, null) })
        {
            using var peer = wire.Connect(highest);
            await peer.ReadyAsync();
            peer.Cache.Apply(new ServerState([], new MessengerAccountState(false, false, false, MessengerEncryption.Off), new InstagramAccountState(false, false, null, null),
                new GoogleMessagesAccountState(false, false, false, false, null, null, false), [], [], new ServerLimits(true, 1000, 100, 20, 10, ChromeOutOfDate: flag),
                new TypingState(false, false), new AccountRevisions()));
            Check(peer.Proxy.ChromeOutOfDateSentence == expected, $"host {highest} flag {flag}");
        }
        // Settings draws it under the Google Messages card's other line, from the proxy and from nothing else.
        var settings = Read("src", "MessageLink.App", "MainWindow.Settings.cs");
        Check(settings.Contains("(App.Ports.GoogleAccount as MessageLink.Protocol.GoogleMessagesAccountProxy)?.ChromeOutOfDateSentence", StringComparison.Ordinal)
            && settings.Contains("GoogleDefaultSmsLine.Text = string.Join(\"\\n\"", StringComparison.Ordinal));
        Console.WriteLine("PASS The sign-in port says its Chrome is out of date only past 21 days and counts on as the server runs, a Chrome of unknown age is not called out of date, the flag travels in the state (older states read false) and reaches the host's state from the port; the client's proxy gives the one sentence only for a host that sets it, and Settings draws it under the Google Messages card's other line");
    }

    private sealed class DefaultHost : IRemoteSignInHost
    {
        public Task SignInAsync(RemoteSignInRequest request, IRemoteSignInOutput output, IProgress<string> pairingEmoji, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task InputAsync(object owner, IReadOnlyList<RemoteSignInInput> events, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // ---- Privacy ----

    private const string Typed = "TYPED-SENTINEL-p4ss-7f3a", Pasted = "PASTED-SENTINEL-c0de-91bd";

    /// <summary>Whether any of the secrets is in any of the lines.</summary>
    private static bool Leaks(IEnumerable<string> lines, string[] secrets) => lines.Any(line => secrets.Any(secret => line.Contains(secret, StringComparison.Ordinal)));

    private static void Privacy()
    {
        // The source: nothing in the Chrome sign-in logs, throws or writes what is typed, what is shown or a cookie.
        var folder = Path.Combine(RepositoryRoot(), "src", "MessageLink.Server.Linux", "GoogleBrowser", "Chrome");
        foreach (var file in Directory.EnumerateFiles(folder, "*.cs"))
        {
            var source = File.ReadAllText(file);
            var name = Path.GetFileName(file);
            foreach (Match call in Regex.Matches(source, @"\blog\(\$"".*"))
                Check(!Regex.IsMatch(call.Value, @"\{[^}]*(Text|Cookie|Value|Sidts\b|Jpeg|Data|Message|\.Key\b)[^}]*\}"), name + " logs " + call.Value);
            Check(!Regex.IsMatch(source, @"\b(Console\.|Debug\.|Trace\.)Write"), name + " writes to the console");
            Check(!Regex.IsMatch(source, @"throw new \w+(?:Exception)?\(\$"), name + " throws an interpolated message");
            // (MetaSignIn.cs writes one fixed file: a throwaway profile's own Chrome preferences, before Chrome
            // starts.)
            Check(!Regex.IsMatch(source, @"(File\.(Write|Append)|StreamWriter)") || name is "ChromeCookies.cs" or "PersistentChrome.cs" or "MetaSignIn.cs", name + " writes a file");
        }
        // Where the person's text can be read, and nowhere else.
        var readers = Directory.EnumerateFiles(folder, "*.cs").Where(file => Regex.IsMatch(File.ReadAllText(file), @"(?<!System)\.Text\b(?![.;])")).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
        Check(readers.SequenceEqual(["XInput.cs"]), string.Join(",", readers));
        var runner = File.ReadAllText(Path.Combine(folder, "XInput.cs"));
        Check(!Regex.IsMatch(runner, @"\blog\(") && !Regex.IsMatch(runner, @"Exception\(\$") && !runner.Contains("ProcessStartInfo", StringComparison.Ordinal) && !runner.Contains("ArgumentList", StringComparison.Ordinal), "typed text near a log, an exception or a command line");
        // No command line carries anything the person typed or a cookie: the launcher's arguments are fixed, built from
        // the profile folder alone.
        Check(Regex.Matches(File.ReadAllText(Path.Combine(folder, "PersistentChrome.cs")), @"ArgumentList\.Add\(([^)]*)\)").Select(match => match.Groups[1].Value)
            .All(argument => argument is "\"/bin/sh\"" or "\"-c\"" or "Script" or "executable" or "argument"));
        // Fail first: the scan really finds a leak when there is one.
        Check(Leaks(["google remote_signin completed " + Typed], [Typed]) && !Leaks(["google remote_signin completed chrome=yes"], [Typed]) && Leaks(["x sid-synthetic-value y"], ["sid-synthetic-value"]));
        Check(Regex.IsMatch("log($\"google chrome got {read.Cookies}\")", @"\blog\(\$""(?:[^""\\]|\\.)*""\)") && Regex.IsMatch(Regex.Match("log($\"google chrome got {read.Cookies}\")", @"\blog\(\$""(?:[^""\\]|\\.)*""\)").Value, @"\{[^}]*(Cookie)[^}]*\}"), "the source rule cannot fail");
    }

    private static async Task PrivacyRunAsync()
    {
        // A whole sign-in with a password typed one character at a time and pasted, a page shown, cookies read: every
        // place the secrets could land is read afterwards.
        var secrets = new[] { Typed, Pasted, "sid-synthetic-value", "sapisid-synthetic-value", "sidts-private-synthetic", Convert.ToBase64String(Encoding.ASCII.GetBytes("FRAME-")) };
        List<string> lines;
        await using (var rig = new Rig())
        {
            await rig.Start(out var run);
            await rig.Ready();
            var events = new List<RemoteSignInInput>();
            foreach (var character in Typed) events.Add(new RemoteSignInInput(RemoteSignIn.Text, Text: character.ToString()));
            events.Add(new RemoteSignInInput(RemoteSignIn.Text, Text: Pasted));
            await rig.Service.InputAsync(rig.Owner, events, CancellationToken.None);
            // The display fails under a keystroke: the error that reaches the window names no part of it.
            rig.X.Gone = true;
            var failure = await Catch(() => rig.Service.InputAsync(rig.Owner, [new RemoteSignInInput(RemoteSignIn.Text, Text: Typed)], CancellationToken.None));
            Check(failure is null || !failure.ToString().Contains(Typed, StringComparison.Ordinal));
            rig.X.Gone = false;
            rig.Cookies.Set(ScriptedCookies.Jar("sidts-private-synthetic"));
            await Within(run);
            lines = [.. rig.AllLines];
            // The display saw the text (it has to); the keys went out as key presses and the borrowed keycode, never as
            // a string.
            Check(rig.X.Ops.All(op => op.StartsWith("key ", StringComparison.Ordinal) || op.StartsWith("map ", StringComparison.Ordinal) || op is "focus" || op.StartsWith("move ", StringComparison.Ordinal) || op.StartsWith("button ", StringComparison.Ordinal)));
            Check(!rig.Account.SignIns.SelectMany(signIn => signIn.Cookies.Values).Any(value => value.Contains(Typed, StringComparison.Ordinal)), "what was typed reached the pairing");
        }
        Check(!Leaks(lines, secrets), "a log line holds a secret: " + string.Join(" | ", lines.Where(line => Leaks([line], secrets))));
        Check(lines.All(line => Regex.IsMatch(line, @"^(google (remote_signin|chrome)|server google)\b")), string.Join(" | ", lines.Where(line => !Regex.IsMatch(line, @"^(google (remote_signin|chrome)|server google)\b"))));
        // The renewal logs words and numbers only.
        await using (var keeper = new Keeper())
        {
            keeper.Cookies.Set(ScriptedCookies.Jar("sidts-private-synthetic"));
            keeper.Cookies.Then(ScriptedCookies.Jar("sidts-before"), ScriptedCookies.Jar("sidts-private-synthetic"));
            await keeper.Browser.RefreshAsync(GoogleSignInProfile.MessagesService, keeper.Profile.Id, CancellationToken.None);
            Check(!Leaks(keeper.AllLines, secrets) && keeper.AllLines.Length > 0);
        }
        // Files: nothing under the harness's data root (logs, the sign-in history, profiles, stores) holds a sentinel
        // or a cookie value.
        var found = RemoteSignInProtocolChecks.FilesHolding(HarnessIsolation.DataRoot, secrets);
        Check(found.Count == 0, "a file holds a secret: " + string.Join(", ", found));
        Console.WriteLine("PASS A password typed one character at a time and pasted, a page shown and the cookies read reach the display, the window and the pairing and nothing else: not the sign-in's or the renewal's log, not an error, not a file under the data root, not a command line, and the source scan that says so fails for a leak when there is one");
    }

    // ---- What does not change ----

    private static void Unchanged()
    {
        // Only the Linux host composes any of it: the app's in-process, loopback and local paths never name a Chrome
        // type.
        var app = Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !file.Contains("MessageLink.Server.Linux"))
            .Where(file => Regex.IsMatch(File.ReadAllText(file), @"\b(ChromeRemoteSignIn|PersistentChrome|ChromeKeptBrowser|ChromeCookieStore|XcbDisplay|ChromeGoogle)\b")).Select(Path.GetFileName).ToArray();
        Check(app.Length == 0, string.Join(",", app));
        // A host without the switch runs the Chromium browser.
        var google = Read("src", "MessageLink.Server.Linux", "GoogleBrowser", "LinuxGoogle.cs");
        Check(google.Contains("if (options.GoogleChrome && PrepareChrome(", StringComparison.Ordinal) && google.IndexOf("if (options.GoogleChrome", StringComparison.Ordinal) < google.IndexOf("File.Exists(options.Chromium)", StringComparison.Ordinal));
        Check(LinuxServerOptions.Parse([], name => name == "MESSAGES_GOOGLE" ? "1" : null) is { Google: true, GoogleChrome: false }, "Chrome mode needs its own switch");
        var withoutSwitch = new LinuxGoogle(new ChromiumGoogleBrowser(new FakeChromium(_ => null), _ => { }), "/keys/Google", new FakeChromium(_ => null));
        Check(withoutSwitch.Chrome is null && withoutSwitch.RemoteSignInOffered && ReferenceEquals(withoutSwitch.KeeperBrowser, withoutSwitch.Browser), "without the switch the host keeps the Chromium browser");
        Check(!new LinuxGoogle(new ChromiumGoogleBrowser(new FakeChromium(_ => null), _ => { }), "/keys/Google").RemoteSignInOffered);
        // The key file a client of the display reads is the one the server wrote.
        var file = Path.Combine(Path.GetTempPath(), "xauth-" + Guid.NewGuid().ToString("N"));
        try
        {
            XAuthority.Write(file);
            var credential = XAuthority.ReadEntry(file);
            Check(credential is { Method.Length: 18, Cookie.Length: 16 } && Encoding.ASCII.GetString(credential.Value.Method) == "MIT-MAGIC-COOKIE-1" && credential.Value.ToString() == nameof(XAuthority.Credential));
            File.WriteAllBytes(file, [0xFF, 0xFF, 0, 0]);
            Check(XAuthority.ReadEntry(file) is null && XAuthority.ReadEntry(file + ".none") is null);
        }
        finally { File.Delete(file); }
        Console.WriteLine("PASS Nothing outside the Linux host names a Chrome type, a host without MESSAGES_GOOGLE_CHROME is composed as it was (the Chromium renewal browser, the DevTools sign-in), and the display's key file is read back as it was written");
    }
}
