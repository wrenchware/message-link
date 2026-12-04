using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MessageLink.App;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Instagram.Spike;
using MessageLink.Protocol;
using MessageLink.Server.Linux;
using static RemoteSignInChecks;

// Every sign-in on the server (protocol 27): Messenger and Instagram signed in by hand in the server's own Chrome on a
// throwaway profile, read when the person chooses Done and Chrome has closed, by the same cookie rules as the PC's own
// windows, then connected as their own connect does. One method for any service, refused on a server's door (the page
// does it) and below 27; the PC's buttons choose the server's window only when the server offers it. Everything runs
// against fakes (an X display that records, a Chrome that is not started, a cookie store that answers what it is told,
// SQLite fixtures with known plaintext, accounts that record what they are handed); every cookie is synthetic and
// nothing reaches Facebook or Instagram.
internal static class MetaServerSignInChecks
{
    public static async Task RunAsync()
    {
        await CookieRulesAsync();
        await MetaSignInAsync();
        await EndingsAsync();
        await OneAtATimeAsync();
        await SweepAsync();
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"at MetaServerSignInChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([RepositoryRoot(), .. parts])).ReplaceLineEndings("\n");

    // Synthetic jars, as the store would answer them for each service.
    private static ChromeCookieRead MessengerJar(bool complete = true)
    {
        var cookies = new Dictionary<string, string>(StringComparer.Ordinal) { ["c_user"] = "100000000000001", ["datr"] = "datr-synthetic", ["fr"] = "fr-synthetic" };
        if (complete) cookies["xs"] = "xs-synthetic";
        return new ChromeCookieRead(cookies, "none", MetaSignInTarget.Messenger.Cookies);
    }

    private static ChromeCookieRead InstagramJar() => new(new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["sessionid"] = "sessionid-synthetic", ["csrftoken"] = "csrftoken-synthetic", ["ds_user_id"] = "1", ["mid"] = "mid-synthetic", ["ig_did"] = "ig-did-synthetic", ["rur"] = "rur-synthetic",
    }, "none", MetaSignInTarget.Instagram.Cookies);

    // ---- Chrome's cookie file, read by the PC window's rules ----

    private static void MakeStore(string profile, IEnumerable<(string Host, string Name, string Plain)> cookies)
    {
        Directory.CreateDirectory(Path.Combine(profile, "Default", "Network"));
        var path = Path.Combine(profile, "Default", "Network", "Cookies");
        if (File.Exists(path)) File.Delete(path);
        var future = ChromeFixture.ChromeTime(DateTimeOffset.UtcNow.AddDays(300));
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        void Run(string sql, params (string Name, object Value)[] values)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
            command.ExecuteNonQuery();
        }
        Run("CREATE TABLE meta(key LONGVARCHAR NOT NULL UNIQUE PRIMARY KEY, value LONGVARCHAR)");
        Run("INSERT INTO meta VALUES('version', '24')");
        Run("CREATE TABLE cookies(host_key TEXT NOT NULL, name TEXT NOT NULL, value TEXT NOT NULL, encrypted_value BLOB NOT NULL, expires_utc INTEGER NOT NULL, has_expires INTEGER NOT NULL)");
        foreach (var (host, name, plain) in cookies)
            Run("INSERT INTO cookies VALUES($h, $n, '', $e, $x, 1)", ("$h", host), ("$n", name), ("$e", ChromeFixture.Encrypt(plain, host, true)), ("$x", future));
    }

    private static async Task CookieRulesAsync()
    {
        var profile = Path.Combine(Path.GetTempPath(), "meta-cookies-" + Guid.NewGuid().ToString("N"));
        try
        {
            (string, string, string)[] jar =
            [
                (".facebook.com", "c_user", "c-user-KNOWN"), (".facebook.com", "xs", "xs-KNOWN"), (".facebook.com", "datr", "datr-KNOWN"), (".facebook.com", "fr", "fr-KNOWN"),
                // Not a name Messenger keeps; a host-only cookie of www (the PC's rules take only the domain's own);
                // messenger.com and another site, which the PC's window never asks for.
                (".facebook.com", "locale", "not-kept"), ("www.facebook.com", "sb", "host-only"), (".messenger.com", "xs", "messenger-host"), (".example.com", "c_user", "other-site"),
                (".instagram.com", "sessionid", "sessionid-KNOWN"), (".instagram.com", "csrftoken", "csrftoken-KNOWN"), (".instagram.com", "ds_user_id", "ds-KNOWN"),
                (".instagram.com", "mid", "mid-KNOWN"), ("www.instagram.com", "ig_did", "ig-did-KNOWN"), (".cdninstagram.com", "sessionid", "third-party"), ("i.instagram.com", "rur", "other-host"),
            ];
            MakeStore(profile, jar);
            var store = new ChromeCookieStore { RetryGap = TimeSpan.FromMilliseconds(10) };
            var messenger = await store.ReadAsync(profile, MetaSignInTarget.Messenger.Cookies, CancellationToken.None);
            Check(messenger is { Complete: true } && messenger.Cookies.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value)
                .SequenceEqual(["c_user=c-user-KNOWN", "datr=datr-KNOWN", "fr=fr-KNOWN", "xs=xs-KNOWN"]), string.Join(",", messenger?.Cookies.Keys.ToArray() ?? []));
            var instagram = await store.ReadAsync(profile, MetaSignInTarget.Instagram.Cookies, CancellationToken.None);
            Check(instagram is { Complete: true } && instagram.Cookies.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value)
                .SequenceEqual(["csrftoken=csrftoken-KNOWN", "ds_user_id=ds-KNOWN", "ig_did=ig-did-KNOWN", "mid=mid-KNOWN", "sessionid=sessionid-KNOWN"]), string.Join(",", instagram?.Cookies.Keys.ToArray() ?? []));
            // The servers read are the PC window's: facebook.com alone for Messenger, instagram.com and www for
            // Instagram.
            Check(ChromeCookieStore.HostList(MetaSignInTarget.Messenger.Cookies) == "'.facebook.com', 'facebook.com'"
                && ChromeCookieStore.HostList(MetaSignInTarget.Instagram.Cookies) == "'.instagram.com', 'instagram.com', '.www.instagram.com', 'www.instagram.com'");
            // One required cookie fewer is not a sign-in, for either.
            MakeStore(profile, jar.Where(cookie => cookie.Item2 is not ("xs" or "ig_did")));
            Check((await store.ReadAsync(profile, MetaSignInTarget.Messenger.Cookies, CancellationToken.None)) is { Complete: false }
                && (await store.ReadAsync(profile, MetaSignInTarget.Instagram.Cookies, CancellationToken.None)) is { Complete: false });
            Check(MetaSignInTarget.Messenger.Required.SequenceEqual(MessengerSignInRules.RequiredCookies) && MetaSignInTarget.Instagram.Required.SequenceEqual(InstagramSignInRules.RequiredCookies)
                && MetaSignInTarget.For("google") is null && MetaSignInTarget.For("voice") is null);
        }
        finally { SqliteConnection.ClearAllPools(); if (Directory.Exists(profile)) Directory.Delete(profile, true); }
        Console.WriteLine("PASS Messenger's and Instagram's cookies are read from Chrome's file by the PC window's own rules: facebook.com's four for Messenger (not www's host-only, messenger.com's or another site's), Instagram's first-party five, and one required cookie fewer is not a sign-in");
    }

    // ---- The sign-in in the server's Chrome ----

    // A cookie store that answers what it is told, and remembers each read: which profile, for which service, whether
    // Chrome was running then, and whether the profile was still there.
    private sealed class ClosedCookies : IChromeCookieSource
    {
        public Func<bool> Running = () => false;
        public ChromeCookieRead? Answer;
        public List<(string Folder, string Service, bool WhileRunning, bool FolderThere)> Reads { get; } = [];

        public Task<ChromeCookieRead?> ReadAsync(string profileFolder, ChromiumRenewalTarget target, CancellationToken cancellationToken)
        {
            lock (Reads) Reads.Add((profileFolder, target.Service, Running(), Directory.Exists(profileFolder)));
            var answer = Answer;
            return Task.FromResult(answer is null ? null : new ChromeCookieRead(new Dictionary<string, string>(answer.Cookies, StringComparer.Ordinal), answer.SidtsLifetime, answer.Target));
        }

        public int Count { get { lock (Reads) return Reads.Count; } }
    }

    private sealed class Rig : IAsyncDisposable
    {
        public List<string> Lines { get; } = [];
        public FakeXServer X { get; } = new();
        public FakeChromeLauncher Launcher { get; } = new();
        public ClosedCookies Cookies { get; } = new();
        public PersistentChrome Chrome { get; }
        public ChromeRemoteSignIn Core { get; }
        public IRemoteCookieSignInHost Meta { get; }
        public RecordingOutput Output { get; } = new();
        public object Owner { get; } = new();
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "meta-signin-" + Guid.NewGuid().ToString("N"), ThrowawayChromeProfile.FolderName);

        public Rig(TimeSpan? idle = null)
        {
            Chrome = new PersistentChrome(Launcher, new FakeXConnector(X), Write) { CloseBudget = TimeSpan.FromSeconds(2), StartBudget = TimeSpan.FromSeconds(2), RestartDelay = TimeSpan.FromMilliseconds(10) };
            Core = new ChromeRemoteSignIn(Chrome, Cookies, new FakeEncoder(), new PairingAccount(), Write)
            {
                PollGap = TimeSpan.FromMilliseconds(10), FrameInterval = TimeSpan.FromMilliseconds(5), KeyGap = TimeSpan.Zero, RemapGap = TimeSpan.Zero,
                GateWait = TimeSpan.FromMilliseconds(300), IdleLimit = idle ?? TimeSpan.FromMinutes(10),
            };
            Meta = Core.ForMeta(Root);
            Cookies.Running = () => Chrome.Running;
        }

        public void Write(string line) { lock (Lines) Lines.Add(line); }
        public string[] AllLines { get { lock (Lines) return [.. Lines]; } }
        public Task<Dictionary<string, string>> Start(string service, CancellationToken cancellationToken = default, object? owner = null) =>
            Meta.SignInAsync(service, new RemoteSignInRequest(owner ?? Owner, "op-" + service, false, 0, 0), Output, cancellationToken);
        public Task Ready() => Until(() => X.Ops.Contains("focus") && Output.FrameCount > 0, "the browser to be shown");
        public string Profile => Launcher.Starts.Last(start => start.StartsWith(Root, StringComparison.Ordinal));
        public Task Done(object? owner = null) => Meta.InputAsync(owner ?? Owner, [new RemoteSignInInput(RemoteSignIn.DoneKind)], CancellationToken.None);

        public async ValueTask DisposeAsync()
        {
            await Chrome.DisposeAsync();
            await RemoteSignInChecks.CleanUpAsync();
            var parent = Path.GetDirectoryName(Root)!;
            if (Directory.Exists(parent)) Directory.Delete(parent, true);
        }
    }

    // A Google Messages profile that is the kept one, which a Meta sign-in must leave exactly as it was.
    private static async Task<GoogleSignInProfile> KeptMessagesAsync()
    {
        await RemoteSignInChecks.CleanUpAsync();
        var kept = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.MessagesService);
        Directory.CreateDirectory(Path.Combine(kept.Path, "Default", "Network"));
        File.WriteAllText(Path.Combine(kept.Path, "Default", "Network", "Cookies"), "messages-cookie-store-stand-in");
        await GoogleMessagesBrowserProfile.KeepAsync(new GoogleSignInResult(new Dictionary<string, string>(), kept));
        return kept;
    }

    private static bool NoSecrets(IEnumerable<string> lines) => !lines.Any(line => line.Contains("synthetic", StringComparison.Ordinal) || line.Contains("100000000000001", StringComparison.Ordinal));

    private static async Task MetaSignInAsync()
    {
        // Messenger, the whole of it: Chrome (on the Google Messages profile) is closed and started on a NEW throwaway
        // profile at Facebook's login page; the person's input reaches it, another's does not; nothing is read until
        // Done; Chrome is closed before its file is read; the required cookies come back; the profile is deleted;
        // Chrome is back on the Google Messages profile.
        var kept = await KeptMessagesAsync();
        await using (var rig = new Rig())
        {
            await rig.Chrome.EnsureAsync(kept.Path, CancellationToken.None);
            rig.Cookies.Answer = MessengerJar();
            var run = rig.Start(RemoteSignInServices.Messenger);
            await rig.Ready();
            var profile = rig.Profile;
            Check(Path.GetDirectoryName(profile) == rig.Root && Guid.TryParseExact(Path.GetFileName(profile), "N", out _) && Directory.Exists(profile), "the profile is not a new one under the sign-in folder");
            Check(rig.Launcher.Starts.SequenceEqual([kept.Path, profile]) && rig.Launcher.Closed == 1 && rig.Launcher.Pages[^1] == MessengerSignInRules.LoginUrl, "Chrome was not moved to the new profile at Facebook's login page");
            var preferences = File.ReadAllText(Path.Combine(profile, "Default", "Preferences"));
            Check(preferences.Contains("\"restore_on_startup\":1", StringComparison.Ordinal) && preferences.Contains("\"credentials_enable_service\":false", StringComparison.Ordinal), "the profile's preferences");
            await rig.Meta.InputAsync(rig.Owner, [new RemoteSignInInput(RemoteSignIn.Text, Text: "a")], CancellationToken.None);
            Check(rig.X.Ops.Contains($"key {FakeXServer.KeycodeOf('a')} down"), string.Join(",", rig.X.Ops));
            // Another connection's input and Done are refused, and change nothing.
            Check(await Catch(() => rig.Done(new object())) is InvalidOperationException { Message: "no_sign_in" });
            // Fixed: nothing signals that the refused input and Done were ignored.
            await Task.Delay(60);
            Check(!run.IsCompleted && rig.Cookies.Count == 0, "the sign-in ended, or the cookies were read, before the person chose Done");
            // Done in the same batch as the last key: the key goes in first.
            await rig.Meta.InputAsync(rig.Owner, [new RemoteSignInInput(RemoteSignIn.Text, Text: "b"), new RemoteSignInInput(RemoteSignIn.DoneKind)], CancellationToken.None);
            var cookies = await Within(run);
            Check(rig.X.Ops.Contains($"key {FakeXServer.KeycodeOf('b')} down"), "the key before Done was dropped");
            Check(cookies.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key).SequenceEqual(["c_user", "datr", "fr", "xs"]) && cookies["xs"] == "xs-synthetic");
            var read = rig.Cookies.Reads.Single();
            Check(read.Folder == profile && read.Service == RemoteSignInServices.Messenger && !read.WhileRunning && read.FolderThere, "the cookie file was read while Chrome ran, from another profile, or after it was deleted");
            Check(rig.Output.SignedInCount == 1 && rig.Output.Order.EndsWith("signedIn", StringComparison.Ordinal));
            Check(!Directory.Exists(profile) && !Directory.Exists(ChromeLauncher.TemporaryFolder(profile)), "the throwaway profile stayed");
            await Until(() => rig.Chrome.Running && rig.Chrome.Profile == kept.Path, "Chrome to be back on the Messages profile");
            Check(GoogleMessagesBrowserProfile.Id == kept.Id && File.ReadAllText(Path.Combine(kept.Path, "Default", "Network", "Cookies")) == "messages-cookie-store-stand-in", "the Messages profile was touched");
            Check(rig.X.Disposed == rig.X.Opened, "the displays were not let go");
            var lines = rig.AllLines;
            Check(lines.Contains("remote sign-in service=messenger outcome=started reason=none") && lines.Contains("remote sign-in service=messenger outcome=signed_in reason=none")
                && NoSecrets(lines) && lines.Where(line => line.StartsWith("remote sign-in ", StringComparison.Ordinal)).All(line => Regex.IsMatch(line, "^remote sign-in service=[a-z]+ outcome=[a-z_]+ reason=[A-Za-z_]+$")),
                string.Join("|", lines));
            Check(await Catch(() => rig.Done()) is InvalidOperationException { Message: "no_sign_in" }, "input was taken after the sign-in ended");
        }

        // Instagram: its own login page, its own rules, the same ending. With no Google Messages profile kept, Chrome
        // is left closed.
        await RemoteSignInChecks.CleanUpAsync();
        await using (var rig = new Rig())
        {
            rig.Cookies.Answer = InstagramJar();
            var run = rig.Start(RemoteSignInServices.Instagram);
            await rig.Ready();
            var profile = rig.Profile;
            Check(rig.Launcher.Pages[^1] == InstagramSignInRules.LoginUrl && rig.Launcher.Starts.SequenceEqual([profile]), "Chrome did not open Instagram's login page on a new profile");
            await rig.Done();
            var cookies = await Within(run);
            Check(cookies.Count == 6 && InstagramSignInRules.RequiredCookies.All(cookies.ContainsKey) && rig.Cookies.Reads.Single() is { Service: RemoteSignInServices.Instagram, WhileRunning: false });
            Check(!Directory.Exists(profile) && !rig.Chrome.Running, "the profile stayed, or Chrome was started with nothing to go back to");
        }

        // Done before the service signed the person in: refused with missing_cookies, which the PC words as a sign-in
        // that did not finish. Nothing is returned and the profile goes.
        kept = await KeptMessagesAsync();
        await using (var rig = new Rig())
        {
            await rig.Chrome.EnsureAsync(kept.Path, CancellationToken.None);
            rig.Cookies.Answer = MessengerJar(complete: false);
            var run = rig.Start(RemoteSignInServices.Messenger);
            await rig.Ready();
            var profile = rig.Profile;
            await rig.Done();
            Check(await Catch(() => Within(run)) is InvalidOperationException { Message: "missing_cookies" } && rig.Output.SignedInCount == 0 && !Directory.Exists(profile));
            Check(rig.AllLines.Contains("remote sign-in service=messenger outcome=refused reason=missing_cookies") && NoSecrets(rig.AllLines), string.Join("|", rig.AllLines));
            await Until(() => rig.Chrome.Running && rig.Chrome.Profile == kept.Path, "Chrome to be back on the Messages profile");
            // No cookie file at all (Chrome never wrote one): the same refusal.
            rig.Cookies.Answer = null;
            run = rig.Start(RemoteSignInServices.Instagram);
            await rig.Ready();
            await rig.Done();
            Check(await Catch(() => Within(run)) is InvalidOperationException { Message: "missing_cookies" });
        }
        Check(MessengerFailure.ExplainConnect("missing_cookies", saved: false) == "The Facebook sign-in didn't finish. Choose Connect to try again."
            && MessageLink.App.Services.Instagram.InstagramConnectionFailure.Sentence("missing_cookies", firstSignIn: true) == "The Instagram sign-in didn't finish. Choose Connect to try again.");
        Console.WriteLine("PASS Messenger and Instagram sign in in the server's Chrome on a new throwaway profile at their own login page: only the starting connection's input and Done reach it, nothing is read before Done, Chrome is closed before its cookie file is read, the PC window's cookies come back, a missing required cookie is refused with missing_cookies (\"The Facebook sign-in didn't finish\"), the profile is deleted and Chrome returns to the Messages profile untouched; the log is fixed words");
    }

    private static async Task EndingsAsync()
    {
        // Cancelled, idle past the limit, a display that goes away: nothing is read, the profile is deleted, and each
        // ending is one fixed line.
        foreach (var how in new[] { "cancel", "idle", "display_gone" })
        {
            var kept = await KeptMessagesAsync();
            await using var rig = new Rig(idle: how == "idle" ? TimeSpan.FromMilliseconds(250) : null);
            using var cancel = new CancellationTokenSource();
            await rig.Chrome.EnsureAsync(kept.Path, CancellationToken.None);
            rig.Cookies.Answer = MessengerJar();
            var run = rig.Start(RemoteSignInServices.Messenger, cancel.Token);
            await rig.Ready();
            var profile = rig.Profile;
            if (how == "cancel") cancel.Cancel();
            if (how == "display_gone") rig.X.Gone = true;
            var failure = await Catch(() => Within(run));
            Check(how switch
            {
                "cancel" => failure is OperationCanceledException,
                "idle" => failure is InvalidOperationException { Message: "sign_in_timeout" },
                _ => failure is InvalidOperationException { Message: "sign_in_browser" },
            }, how + ": " + failure?.GetType().Name + " " + failure?.Message);
            rig.X.Gone = false;
            Check(rig.Cookies.Count == 0 && !Directory.Exists(profile) && rig.Output.SignedInCount == 0, how + ": cookies were read or the profile stayed");
            await Until(() => rig.Chrome.Running && rig.Chrome.Profile == kept.Path, how + ": Chrome to be back on the Messages profile");
            var expected = how switch
            {
                "cancel" => "remote sign-in service=messenger outcome=cancelled reason=client",
                "idle" => "remote sign-in service=messenger outcome=timeout reason=limit",
                _ => "remote sign-in service=messenger outcome=failed reason=browser_IOException",
            };
            Check(rig.AllLines.Contains(expected), how + ": " + string.Join("|", rig.AllLines));
        }
        Console.WriteLine("PASS A Messenger sign-in in the server's Chrome that is cancelled, left idle or loses its display reads nothing, deletes its profile, puts Chrome back on the Messages profile and says so in one fixed line");
    }

    private static async Task OneAtATimeAsync()
    {
        // One at a time across every service: a Meta sign-in keeps out Google's, Voice's and another Meta one; and a
        // Google one keeps out a Meta one.
        await RemoteSignInChecks.CleanUpAsync();
        await using (var rig = new Rig())
        {
            rig.Cookies.Answer = MessengerJar();
            var run = rig.Start(RemoteSignInServices.Messenger);
            await rig.Ready();
            var starts = rig.Launcher.StartCount;
            Check(await Catch(() => rig.Core.SignInAsync(new RemoteSignInRequest(new object(), "op-g", true, 0, 0), new RecordingOutput(), new Emoji(), CancellationToken.None)) is InvalidOperationException { Message: "sign_in_busy" }
                && await Catch(() => rig.Core.ForVoice(new FakeVoiceAccounts()).SignInAsync(new RemoteSignInRequest(new object(), "op-v", false, 0, 0), new RecordingOutput(), new Emoji(), CancellationToken.None)) is InvalidOperationException { Message: "sign_in_busy" }
                && await Catch(() => rig.Start(RemoteSignInServices.Instagram, owner: new object())) is InvalidOperationException { Message: "sign_in_busy" }, "a second sign-in was let in beside Messenger's");
            Check(rig.Launcher.StartCount == starts && rig.AllLines.Contains("remote sign-in service=instagram outcome=refused reason=busy"), string.Join("|", rig.AllLines));
            await rig.Done();
            await Within(run);
        }
        await using (var rig = new Rig())
        {
            var google = rig.Core.SignInAsync(new RemoteSignInRequest(rig.Owner, "op-g2", true, 0, 0), rig.Output, new Emoji(), CancellationToken.None);
            await rig.Ready();
            Check(await Catch(() => rig.Start(RemoteSignInServices.Messenger, owner: new object())) is InvalidOperationException { Message: "sign_in_busy" }, "a Meta sign-in was let in beside Google's");
            // Done means nothing to Google's sign-in, which ends only when Google's cookies are there.
            await rig.Done();
            // Fixed: nothing signals that Done was ignored by Google's sign-in.
            await Task.Delay(50);
            Check(!google.IsCompleted, "Done ended a Google sign-in");
            rig.Cookies.Answer = ScriptedCookies.Jar("sidts-meta-check", sid: "sid-meta-check");
            await Within(google);
        }
        Console.WriteLine("PASS One sign-in at a time on the server's Chrome across every service: Messenger's keeps out Google's, Voice's and Instagram's, Google's keeps out Messenger's, and Done does nothing to a Google sign-in");
    }

    private static async Task SweepAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "meta-sweep-" + Guid.NewGuid().ToString("N"));
        try
        {
            var left = ThrowawayChromeProfile.Create(root);
            File.WriteAllText(Path.Combine(left.Path, "stand-in"), "x");
            Directory.CreateDirectory(Path.Combine(root, "not-a-profile"));
            var lines = new List<string>();
            ThrowawayChromeProfile.Sweep(root, lines.Add);
            Check(!Directory.Exists(left.Path) && Directory.Exists(Path.Combine(root, "not-a-profile")) && lines.SequenceEqual(["server sign-in profiles removed=1 left=0"]), string.Join("|", lines));
            lines.Clear();
            ThrowawayChromeProfile.Sweep(Path.Combine(root, "missing"), lines.Add);
            Check(lines.Count == 0);
            var made = ThrowawayChromeProfile.Create(root);
            await made.DeleteAsync(lines.Add);
            Check(!Directory.Exists(made.Path) && lines.Count == 0);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        // The start sweeps the folder beside the Google profiles; the Linux host serves the sign-in from the same
        // Chrome as Google's, on these profiles (asked of the host composed with Chrome, VoiceServerChecks).
        Check(Read("src", "MessageLink.Server.Linux", "Program.cs").Contains("ThrowawayChromeProfile.Sweep(google.SignInProfilesRoot, AppLog.Write);", StringComparison.Ordinal));
        var withGoogle = new LinuxGoogle(new ChromiumGoogleBrowser(new FakeChromium(_ => null), _ => { }), Path.Combine("keys", "Google"));
        Check(withGoogle.SignInProfilesRoot == Path.Combine("keys", ThrowawayChromeProfile.FolderName));
        Console.WriteLine("PASS Throwaway sign-in profiles live beside the Google profiles on the keys volume, a stopped server's leftovers are swept at start (only profile-shaped folders), and the Linux host wires Messenger's and Instagram's sign-in from the same object as Google's");
    }
}
