using System.Text.Json;
using Microsoft.Data.Sqlite;
using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.Core.Services;
using MessageLink.App.Services.Helpers;
using MessageLink.Server;
using MessageLink.Protocol;
using MessageLink.Server.Linux;
using static RemoteSignInChecks;

// Google Voice on the Linux server: signed in by hand in the server's own Chrome, on a Chrome profile of that Voice
// account's own, shown in the same window as Google Messages' sign-in; renewed through that profile; its saved
// accounts' profiles kept by the start's sweep. Everything runs against fakes (an X display that records, a Chrome that
// is not started, a cookie store that says what it is told, SQLite fixtures with known plaintext, accounts that record
// what they are handed); every cookie is synthetic and nothing reaches Google. What only a live server can show is
// checked there. The host's half (the flag in its state, the refusal of the cookie hand-over) is WiringAsync
// below.
internal static class VoiceServerChecks
{
    public static async Task RunAsync()
    {
        await CookieStoreAsync();
        await SignInAsync();
        await RenewalAsync();
        await SweepAsync();
        await WiringAsync();
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"at VoiceServerChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([RepositoryRoot(), .. parts])).ReplaceLineEndings("\n");

    private static async Task CleanUpAsync()
    {
        await RemoteSignInChecks.CleanUpAsync();
        foreach (var name in GoogleSignInProfile.Names(GoogleSignInProfile.VoiceService)) await GoogleSignInProfile.DeleteAsync(name, GoogleSignInProfile.VoiceService);
        // What a Chrome that would not start leaves beside the profiles (PersistentChrome.KeepLastErrors).
        var probe = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.VoiceService);
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(probe.Path)!)) File.Delete(file);
        await probe.DeleteAsync();
    }

    private static bool IsVoiceProfile(string path) => path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(GoogleSignInProfile.VoiceService);

    // A Messages profile that is the kept one, with a cookie store stand-in in it.
    private static async Task<GoogleSignInProfile> KeptMessagesAsync()
    {
        var kept = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.MessagesService);
        Directory.CreateDirectory(Path.Combine(kept.Path, "Default", "Network"));
        File.WriteAllText(Path.Combine(kept.Path, "Default", "Network", "Cookies"), "messages-cookie-store-stand-in");
        await GoogleMessagesBrowserProfile.KeepAsync(new GoogleSignInResult(new Dictionary<string, string>(), kept));
        return kept;
    }

    // ---- Chrome's cookie database, read for Voice ----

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

    private static async Task CookieStoreAsync()
    {
        var profile = Path.Combine(Path.GetTempPath(), "voice-cookies-" + Guid.NewGuid().ToString("N"));
        try
        {
            string[] five = ["SID", "HSID", "SSID", "APISID", "SAPISID"];
            var jar = five.Select(name => (".google.com", name, name.ToLowerInvariant() + "-KNOWN")).Concat([
                (".google.com", "__Secure-1PSIDTS", "sidts-KNOWN"),
                // Voice's own two: OSID on the Voice page's server, COMPASS on the API server.
                ("voice.google.com", "OSID", "voice-osid-KNOWN"), ("clients6.google.com", "COMPASS", "compass-KNOWN"),
                // Messages' OSID, another host's, a name Voice does not use, and cookies from hosts or under names that
                // neither service accepts.
                ("messages.google.com", "OSID", "messages-osid-KNOWN"), (".google.com", "OSID", "wrong-host-osid"), (".google.com", "COMPASS", "wrong-host-compass"),
                (".google.com", "NID", "not-used"), (".example.com", "SID", "other-site"), ("www.google.com", "SID", "other-google-host"), ("voice.google.com", "SID", "sid-on-the-wrong-host"),
            ]).ToArray();
            MakeStore(profile, jar);
            var store = new ChromeCookieStore { RetryGap = TimeSpan.FromMilliseconds(10) };

            // Voice: the five account cookies from google.com, OSID from the Voice page's host and COMPASS from the API
            // host, the timestamp cookie; nothing else, and nothing of Messages'.
            var voice = await store.ReadAsync(profile, ChromiumRenewalTarget.Voice, CancellationToken.None);
            Check(voice is not null && ReferenceEquals(voice.Target, ChromiumRenewalTarget.Voice) && voice.Complete, "the Voice store was not read or is not complete");
            Check(voice!.Cookies.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value).SequenceEqual([
                "APISID=apisid-KNOWN", "COMPASS=compass-KNOWN", "HSID=hsid-KNOWN", "OSID=voice-osid-KNOWN", "SAPISID=sapisid-KNOWN", "SID=sid-KNOWN", "SSID=ssid-KNOWN", "__Secure-1PSIDTS=sidts-KNOWN"]),
                string.Join(",", voice.Cookies.Keys));
            Check(voice.Sidts == "sidts-KNOWN" && int.TryParse(voice.SidtsLifetime, out var minutes) && minutes > 300 * 24 * 60 - 5 && voice.ToString() == nameof(ChromeCookieRead));

            // Messages, from the same file and unchanged: its OSID from messages.google.com, no COMPASS, and a read
            // that names no service is Messages'.
            foreach (var read in new[] { await store.ReadAsync(profile, CancellationToken.None), await store.ReadAsync(profile, ChromiumRenewalTarget.Messages, CancellationToken.None) })
                Check(read is { Complete: true, Target: null } && read.Cookies.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value).SequenceEqual([
                    "APISID=apisid-KNOWN", "HSID=hsid-KNOWN", "OSID=messages-osid-KNOWN", "SAPISID=sapisid-KNOWN", "SID=sid-KNOWN", "SSID=ssid-KNOWN", "__Secure-1PSIDTS=sidts-KNOWN"]), "Messages' read changed");

            // Completeness: the five suffice for Voice (OSID and COMPASS come only after its page loaded); fewer do
            // not, and Voice's own cookies do not make up for the account's.
            MakeStore(profile, jar.Where(cookie => cookie.Item2 is not ("OSID" or "COMPASS")));
            var five_ = await store.ReadAsync(profile, ChromiumRenewalTarget.Voice, CancellationToken.None);
            Check(five_ is { Complete: true } && !five_.Cookies.ContainsKey("OSID") && five_.Cookies.Count == 6, "the five did not make a Voice jar complete");
            MakeStore(profile, jar.Where(cookie => cookie.Item2 != "SAPISID"));
            var four = await store.ReadAsync(profile, ChromiumRenewalTarget.Voice, CancellationToken.None);
            Check(four is { Complete: false } && four.Cookies.ContainsKey("OSID") && four.Cookies.ContainsKey("COMPASS"), "four of the five made a Voice jar complete");
            // The same four are not Messages' either, which needs its own five (and the same names).
            Check((await store.ReadAsync(profile, CancellationToken.None)) is { Complete: false });
            // The server list is Voice's alone for Voice: Messages' page server is not asked for, and Voice's two are.
            var hosts = ChromeCookieStore.HostList(ChromiumRenewalTarget.Voice);
            Check(hosts.Contains("'voice.google.com'", StringComparison.Ordinal) && hosts.Contains("'.clients6.google.com'", StringComparison.Ordinal) && !hosts.Contains("messages.google.com", StringComparison.Ordinal)
                && ChromeCookieStore.HostList(ChromiumRenewalTarget.Messages).Contains("'messages.google.com'", StringComparison.Ordinal) && !ChromeCookieStore.HostList(ChromiumRenewalTarget.Messages).Contains("voice.google.com", StringComparison.Ordinal));
        }
        finally { SqliteConnection.ClearAllPools(); if (Directory.Exists(profile)) Directory.Delete(profile, true); }
        Console.WriteLine("PASS Chrome's cookie store is read for Google Voice by Voice's rules from known plaintext: the five account cookies from google.com, OSID only from the Voice page's host and COMPASS only from the API host, nothing of Messages' or of another host's, five are a complete jar (OSID and COMPASS come only after Voice loaded), four are not, and the same file read for Messages gives exactly what it gave before");
    }

    // ---- The sign-in, by hand, on a profile of the account's own ----

    private sealed class Rig : IAsyncDisposable
    {
        public List<string> Lines { get; } = [];
        public FakeXServer X { get; } = new();
        public FakeChromeLauncher Launcher { get; } = new();
        public ScriptedCookies Cookies { get; } = new();
        public FakeEncoder Encoder { get; } = new();
        public PersistentChrome Chrome { get; }
        public PairingAccount Messages { get; } = new();
        public FakeVoiceAccounts Voice { get; } = new();
        public ChromeRemoteSignIn Core { get; }
        public IRemoteSignInHost Host { get; }
        public RecordingOutput Output { get; } = new();
        public Emoji Emoji { get; } = new();
        public object Owner { get; } = new();

        public Rig(TimeSpan? idle = null, TimeSpan? total = null)
        {
            Chrome = new PersistentChrome(Launcher, new FakeXConnector(X), Write) { CloseBudget = TimeSpan.FromSeconds(2), StartBudget = TimeSpan.FromSeconds(2), RestartDelay = TimeSpan.FromMilliseconds(10) };
            Core = new ChromeRemoteSignIn(Chrome, Cookies, Encoder, Messages, Write)
            {
                PollGap = TimeSpan.FromMilliseconds(10), FrameInterval = TimeSpan.FromMilliseconds(5), KeyGap = TimeSpan.Zero, RemapGap = TimeSpan.Zero,
                GateWait = TimeSpan.FromMilliseconds(300), IdleLimit = idle ?? TimeSpan.FromMinutes(10), TotalLimit = total ?? TimeSpan.FromMinutes(20),
            };
            Host = Core.ForVoice(Voice);
        }

        public void Write(string line) { lock (Lines) Lines.Add(line); }
        public string[] AllLines { get { lock (Lines) return [.. Lines]; } }
        public Task Start(out Task run, CancellationToken cancellationToken = default, object? owner = null)
        {
            run = Host.SignInAsync(new RemoteSignInRequest(owner ?? Owner, "op-voice", false, 0, 0), Output, Emoji, cancellationToken);
            return Task.CompletedTask;
        }
        public Task Ready() => Until(() => X.Ops.Contains("focus") && Output.FrameCount > 0, "the browser to be shown");
        public string VoiceProfile => Launcher.Starts.Last(IsVoiceProfile);
        public async ValueTask DisposeAsync() { await Chrome.DisposeAsync(); await CleanUpAsync(); }
    }

    private static async Task SignInAsync()
    {
        await CleanUpAsync();
        // The whole sign-in: Chrome (running on the Messages profile) is closed and started on a NEW Voice profile at
        // Voice's sign-up page, the person drives it through the shared window, the store fills in, and when it holds a
        // complete Voice jar WITH Voice's own OSID the account is added with those cookies and that profile; Chrome
        // then runs on the Messages profile again, which was never touched.
        var kept = await KeptMessagesAsync();
        await using (var rig = new Rig())
        {
            await rig.Chrome.EnsureAsync(kept.Path, CancellationToken.None);
            await rig.Start(out var run);
            await rig.Ready();
            var profile = rig.VoiceProfile;
            Check(rig.Launcher.Starts.SequenceEqual([kept.Path, profile]) && rig.Launcher.Closed == 1, "Chrome was closed and started on the new profile");
            Check(GoogleSignInProfile.TryOpen(Path.GetFileName(profile), out _, GoogleSignInProfile.VoiceService) && !GoogleSignInProfile.TryOpen(Path.GetFileName(profile), out _, GoogleSignInProfile.MessagesService), "the profile is not a Voice one");
            Check(rig.Launcher.Pages[^1] == GoogleVoiceSignInRules.LoginUrl && GoogleVoiceSignInRules.LoginUrl == "https://voice.google.com/signup" && rig.Launcher.Pages[0] is null, "Chrome did not open Voice's sign-up page");
            Check(GoogleMessagesBrowserProfile.Id == kept.Id && File.ReadAllText(Path.Combine(kept.Path, "Default", "Network", "Cookies")) == "messages-cookie-store-stand-in", "the Messages profile was touched");
            // The person's input arrives through the Voice port (and the core's shared input) as real X input.
            await rig.Host.InputAsync(rig.Owner, [new RemoteSignInInput(RemoteSignIn.Text, Text: "a"), new RemoteSignInInput(RemoteSignIn.Mouse, "mousePressed", 10, 10, "left", 1, 1)], CancellationToken.None);
            Check(rig.X.Ops.Any(op => op == $"key {FakeXServer.KeycodeOf('a')} down") && rig.X.Ops.Any(op => op == "button 1 down"), string.Join(",", rig.X.Ops));
            // Not signed in yet: nothing; half a sign-in; the whole account but not Voice's own cookie (Voice has not
            // loaded: still not done); then the whole.
            rig.Cookies.Set(null);
            // Fixed: nothing signals that the sign-in saw the empty jar and did not take it.
            await Task.Delay(50);
            rig.Cookies.Set(ScriptedCookies.VoiceJar(complete: false, osid: false));
            // Fixed: nothing signals that the sign-in saw the incomplete jar and did not take it.
            await Task.Delay(50);
            Check(!run.IsCompleted && rig.Voice.Adds.Count == 0, "an incomplete sign-in was taken");
            rig.Cookies.Set(ScriptedCookies.VoiceJar("voice-sidts-seen", osid: false));
            // Fixed: nothing signals that the sign-in saw the jar without Voice's cookie and did not take it.
            await Task.Delay(80);
            Check(!run.IsCompleted && rig.Voice.Adds.Count == 0 && rig.Output.SignedInCount == 0, "a jar without Voice's OSID was taken");
            rig.Cookies.Set(ScriptedCookies.VoiceJar("voice-sidts-done"));
            await Within(run);
            Check(rig.Output.SignedInCount == 1 && rig.Output.Order.EndsWith("signedIn", StringComparison.Ordinal) && rig.Output.FrameCount > 0);
            var added = rig.Voice.Adds.Single();
            Check(added.ProfileId == Path.GetFileName(profile) && added.ProfileExisted && added.Cookies["__Secure-1PSIDTS"] == "voice-sidts-done" && added.Cookies["OSID"] == "voice-osid-synthetic" && added.Cookies.Count == 7,
                "the add was not given Chrome's cookies and the new profile");
            Check(Directory.Exists(profile) && GoogleSignInProfile.TryOpen(added.ProfileId, out _, GoogleSignInProfile.VoiceService), "the account's profile was deleted");
            Check(rig.Messages.SignIns.Count == 0 && rig.Emoji.Reports.Count == 0, "a Messages pairing was started");
            // Chrome is back on the Messages profile, closed once more for the swap; the Messages pointer is as it was.
            Check(rig.Chrome.Running && rig.Chrome.Profile == kept.Path && rig.Launcher.Starts.SequenceEqual([kept.Path, profile, kept.Path]) && rig.Launcher.Killed == 0 && GoogleMessagesBrowserProfile.Id == kept.Id, "Chrome is not back on the Messages profile");
            Check(rig.Cookies.Folders.All(folder => folder == profile) && rig.Cookies.Services.All(service => service == GoogleSignInProfile.VoiceService), "the store was read for another service or another profile");
            Check(rig.X.Disposed == rig.X.Opened, "the displays were let go");
            Check(rig.AllLines.Any(line => line.StartsWith("google voice remote_signin completed kept=yes shown=yes frames=", StringComparison.Ordinal)) && !rig.AllLines.Any(line => line.StartsWith("google remote_signin", StringComparison.Ordinal)), string.Join("|", rig.AllLines));
            Check(await Catch(() => rig.Host.InputAsync(rig.Owner, [new RemoteSignInInput(RemoteSignIn.Text, Text: "x")], CancellationToken.None)) is InvalidOperationException { Message: "no_sign_in" });
        }

        // The add is refused (Google did not accept the sign-in, or the account has no number): the word reaches the
        // caller, the new profile is deleted, Chrome is back on the Messages profile.
        foreach (var word in new[] { "auth_required", "no_voice_number" })
        {
            await CleanUpAsync();
            kept = await KeptMessagesAsync();
            await using var rig = new Rig();
            rig.Voice.Fail = new InvalidOperationException(word);
            await rig.Chrome.EnsureAsync(kept.Path, CancellationToken.None);
            await rig.Start(out var run);
            await rig.Ready();
            var profile = rig.VoiceProfile;
            rig.Cookies.Set(ScriptedCookies.VoiceJar());
            var failure = await Catch(() => Within(run));
            Check(failure is InvalidOperationException { Message: var said } && said == word && rig.Voice.Adds.Single().ProfileExisted, word + ": " + failure?.GetType().Name);
            Check(!Directory.Exists(profile) && rig.Chrome.Running && rig.Chrome.Profile == kept.Path && rig.Launcher.Starts[^1] == kept.Path && GoogleMessagesBrowserProfile.Id == kept.Id, word + ": the profile stayed or Chrome is not on the Messages profile");
            Check(rig.AllLines.Any(line => line.StartsWith($"google voice remote_signin failed reason=add code={word} ", StringComparison.Ordinal)), string.Join("|", rig.AllLines));
            Check(rig.Output.SignedInCount == 1 && rig.Messages.SignIns.Count == 0);
        }

        // Google sends the sign-in to its identity check, which the policy does not open: once Chrome's session file
        // names that page, the sign-in ends with its word, nothing is added, the profile goes. A session file naming
        // only other pages (Voice's sign-up, Google's account chooser) does not end it.
        await CleanUpAsync();
        kept = await KeptMessagesAsync();
        await using (var rig = new Rig())
        {
            await rig.Chrome.EnsureAsync(kept.Path, CancellationToken.None);
            await rig.Start(out var run);
            await rig.Ready();
            var profile = rig.VoiceProfile;
            var sessions = Path.Combine(profile, "Default", "Sessions");
            Directory.CreateDirectory(sessions);
            byte[] Record(string address) => [0x10, 0, 0, 0, .. System.Text.Encoding.ASCII.GetBytes(address), 0, 0];
            File.WriteAllBytes(Path.Combine(sessions, "Session_13400000000000001"), [.. Record("https://voice.google.com/signup"), .. Record("https://accounts.google.com/v3/signin/identifier?service=grandcentral"),
                .. Record("https://myaccount.google.com/security")]);
            rig.Cookies.Set(ScriptedCookies.VoiceJar(complete: false, osid: false));
            // Fixed: nothing signals that the sign-in looked at the session file and did not end.
            await Task.Delay(80);
            Check(!run.IsCompleted, "a session file without the check page ended the sign-in");
            File.WriteAllBytes(Path.Combine(sessions, "Session_13400000000000002"), Record("https://myaccount.google.com/verification/selfie/precollection?ef=2&service=grandcentral"));
            var failure = await Catch(() => Within(run));
            Check(failure is InvalidOperationException { Message: ChromeVisitedPages.GoogleVerificationWord }, "verification: " + failure?.GetType().Name + " " + failure?.Message);
            Check(rig.Voice.Adds.Count == 0 && rig.Output.SignedInCount == 0 && !Directory.Exists(profile) && rig.Chrome.Profile == kept.Path, "verification: an account was added, the profile stayed or Chrome is not on the Messages profile");
            Check(rig.AllLines.Any(line => line.StartsWith("google voice remote_signin refused reason=google_verification ", StringComparison.Ordinal)) && !rig.AllLines.Any(line => line.Contains("myaccount", StringComparison.Ordinal)), string.Join("|", rig.AllLines));
        }

        // Cancelled while the add is under way (the helper logging in): the same as any other end, the profile the
        // account did not keep is deleted.
        await CleanUpAsync();
        kept = await KeptMessagesAsync();
        await using (var rig = new Rig())
        {
            rig.Voice.Hold = new TaskCompletionSource();
            using var cancel = new CancellationTokenSource();
            await rig.Chrome.EnsureAsync(kept.Path, CancellationToken.None);
            await rig.Start(out var run, cancel.Token);
            await rig.Ready();
            var profile = rig.VoiceProfile;
            rig.Cookies.Set(ScriptedCookies.VoiceJar());
            await Until(() => rig.Voice.Adds.Count == 1, "the add to begin");
            cancel.Cancel();
            Check(await Catch(() => Within(run)) is OperationCanceledException && !Directory.Exists(profile) && rig.Chrome.Profile == kept.Path, "a cancelled add left its profile");
            Check(rig.AllLines.Any(line => line.StartsWith("google voice remote_signin cancelled reason=client", StringComparison.Ordinal)), string.Join("|", rig.AllLines));
        }

        // Cancelled by the caller, idle past the limit, a Chrome that will not come up, a display that goes away:
        // nothing is added, the profile is deleted, Chrome goes back to the Messages profile.
        foreach (var how in new[] { "cancel", "idle", "never_up", "display_gone" })
        {
            await CleanUpAsync();
            kept = await KeptMessagesAsync();
            await using var rig = new Rig(idle: how == "idle" ? TimeSpan.FromMilliseconds(250) : null);
            using var cancel = new CancellationTokenSource();
            await rig.Chrome.EnsureAsync(kept.Path, CancellationToken.None);
            if (how == "never_up") rig.Launcher.NeverUp = true;
            await rig.Start(out var run, cancel.Token);
            if (how is "cancel" or "display_gone") await rig.Ready();
            if (how == "cancel") cancel.Cancel();
            if (how == "display_gone") rig.X.Gone = true;
            var failure = await Catch(() => Within(run));
            Check(how switch
            {
                "cancel" => failure is OperationCanceledException,
                "idle" => failure is InvalidOperationException { Message: "sign_in_timeout" },
                _ => failure is InvalidOperationException { Message: "sign_in_browser" },
            }, how + ": " + failure?.GetType().Name + " " + failure?.Message);
            rig.X.Gone = false; rig.Launcher.NeverUp = false;
            var made = rig.Launcher.Starts.Where(IsVoiceProfile).ToArray();
            Check(rig.Voice.Adds.Count == 0 && made.All(path => !Directory.Exists(path)) && GoogleSignInProfile.Names(GoogleSignInProfile.VoiceService).All(name => !GoogleSignInProfile.TryOpen(name, out _, GoogleSignInProfile.VoiceService)), how + ": a profile stayed or an account was added");
            // (A Chrome that will not start at all is given up on for the hour: the sign-in's own tries use the
            // allowance.)
            if (how != "never_up") await Until(() => rig.Chrome.Running && rig.Chrome.Profile == kept.Path, how + ": Chrome to be back on the Messages profile");
            Check(GoogleMessagesBrowserProfile.Id == kept.Id && File.Exists(Path.Combine(kept.Path, "Default", "Network", "Cookies")), how + ": the Messages profile changed");
            if (how is "cancel" or "idle") Check(rig.AllLines.Any(line => line.StartsWith(how == "cancel" ? "google voice remote_signin cancelled reason=client" : "google voice remote_signin timeout", StringComparison.Ordinal)), string.Join("|", rig.AllLines));
            if (how is "never_up" or "display_gone") Check(rig.AllLines.Any(line => line.StartsWith("google voice remote_signin failed type=", StringComparison.Ordinal)));
        }

        // With no Messages profile kept there is nothing to go back to: Chrome is left closed, and the account's
        // profile is kept.
        await CleanUpAsync();
        await using (var rig = new Rig())
        {
            await rig.Start(out var run);
            await rig.Ready();
            var profile = rig.VoiceProfile;
            rig.Cookies.Set(ScriptedCookies.VoiceJar());
            await Within(run);
            Check(!rig.Chrome.Running && rig.Launcher.Starts.SequenceEqual([profile]) && Directory.Exists(profile) && rig.Voice.Adds.Count == 1 && GoogleMessagesBrowserProfile.Id is null, "Chrome was left running, or the profile went");
        }

        // One at a time, across both services: the window is the Messages sign-in's or Voice's, never both; only the
        // connection that owns the sign-in can send input.
        await CleanUpAsync();
        kept = await KeptMessagesAsync();
        await using (var rig = new Rig())
        {
            await rig.Start(out var run);
            await rig.Ready();
            var busyMessages = await Catch(() => rig.Core.SignInAsync(new RemoteSignInRequest(new object(), "op-m", true, 0, 0), new RecordingOutput(), new Emoji(), CancellationToken.None));
            var busyVoice = await Catch(() => rig.Host.SignInAsync(new RemoteSignInRequest(new object(), "op-v2", false, 0, 0), new RecordingOutput(), new Emoji(), CancellationToken.None));
            Check(busyMessages is InvalidOperationException { Message: "sign_in_busy" } && busyVoice is InvalidOperationException { Message: "sign_in_busy" }, "a second sign-in was let in beside the Voice one");
            Check(await Catch(() => rig.Host.InputAsync(new object(), [new RemoteSignInInput(RemoteSignIn.Text, Text: "a")], CancellationToken.None)) is InvalidOperationException { Message: "no_sign_in" }
                && await Catch(() => rig.Core.InputAsync(new object(), [new RemoteSignInInput(RemoteSignIn.Text, Text: "a")], CancellationToken.None)) is InvalidOperationException { Message: "no_sign_in" });
            Check(rig.AllLines.Contains("google remote_signin busy") && rig.AllLines.Contains("google voice remote_signin busy"));
            rig.Cookies.Set(ScriptedCookies.VoiceJar());
            await Within(run);
        }
        // And the other way: a Messages sign-in under way keeps a Voice one out, and the Messages one is not disturbed.
        await using (var rig = new Rig())
        {
            await rig.Chrome.EnsureAsync(kept.Path, CancellationToken.None);
            var messages = rig.Core.SignInAsync(new RemoteSignInRequest(rig.Owner, "op-m2", true, 0, 0), rig.Output, rig.Emoji, CancellationToken.None);
            await rig.Ready();
            var starts = rig.Launcher.StartCount;
            Check(await Catch(() => rig.Host.SignInAsync(new RemoteSignInRequest(new object(), "op-v3", false, 0, 0), new RecordingOutput(), new Emoji(), CancellationToken.None)) is InvalidOperationException { Message: "sign_in_busy" }
                && rig.Launcher.StartCount == starts && rig.Voice.Adds.Count == 0, "a Voice sign-in disturbed the Messages one");
            rig.Cookies.Set(ScriptedCookies.Jar("sidts-messages", sid: "sid-new-messages-session"));
            await Within(messages);
            Check(rig.Messages.SignIns.Count == 1 && rig.Voice.Adds.Count == 0);
        }
        await CleanUpAsync();
        Console.WriteLine("PASS A Google Voice sign-in by hand runs in the server's Chrome on a NEW profile of the account's own at Voice's sign-up page, never the Messages profile; it is done only when the store holds a complete Voice jar with Voice's own OSID, then the account is added with those cookies and that profile and Chrome returns to the Messages profile; a refused add, a sign-in Google sent to its identity check (google_verification, seen in Chrome's session file), a cancel, a limit, a Chrome that will not start and a display that goes away delete the new profile and put Chrome back, one sign-in at a time across both services");
    }

    // ---- The renewal, through the account's own profile ----

    private sealed class Keeper : IAsyncDisposable
    {
        public List<string> Lines { get; } = [];
        public FakeXServer X { get; } = new();
        public FakeChromeLauncher Launcher { get; } = new();
        public ScriptedCookies Cookies { get; } = new();
        public PersistentChrome Chrome { get; }
        public ChromeKeptBrowser Browser { get; }
        public GoogleSignInProfile Voice { get; }

        public Keeper()
        {
            Chrome = new PersistentChrome(Launcher, new FakeXConnector(X), Write) { CloseBudget = TimeSpan.FromSeconds(1), StartBudget = TimeSpan.FromSeconds(1), RestartDelay = TimeSpan.FromMilliseconds(10) };
            Browser = new ChromeKeptBrowser(Chrome, Cookies, Write) { FirstLook = TimeSpan.FromMilliseconds(20), PollGap = TimeSpan.FromMilliseconds(10), PollBudget = TimeSpan.FromMilliseconds(120), QueueBudget = TimeSpan.FromMilliseconds(200) };
            Voice = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.VoiceService);
        }

        public void Write(string line) { lock (Lines) Lines.Add(line); }
        public string[] AllLines { get { lock (Lines) return [.. Lines]; } }
        // The account's profile goes; the Messages profile is the test's, and stays for the next keeper.
        public async ValueTask DisposeAsync() { await Chrome.DisposeAsync(); await Voice.DeleteAsync(); }
    }

    private static async Task RenewalAsync()
    {
        await CleanUpAsync();
        var kept = await KeptMessagesAsync();
        // The renewal (and the recovery after a refusal, the same call): under the hold Chrome is closed and started on
        // the account's profile at voice.google.com, the store is read as Voice's until the timestamp cookie has
        // changed, the cookies are handed on, and Chrome goes back to the Messages profile.
        await using (var keeper = new Keeper())
        {
            await keeper.Chrome.EnsureAsync(kept.Path, CancellationToken.None);
            keeper.Cookies.Set(ScriptedCookies.VoiceJar("voice-old"));
            keeper.Cookies.Then(ScriptedCookies.VoiceJar("voice-old"), ScriptedCookies.VoiceJar("voice-old"), ScriptedCookies.VoiceJar("voice-new"));
            var result = await keeper.Browser.RefreshAsync(GoogleSignInProfile.VoiceService, keeper.Voice.Id, CancellationToken.None);
            Check(result.Cookies is { } cookies && cookies["__Secure-1PSIDTS"] == "voice-new" && cookies["OSID"] == "voice-osid-synthetic" && result.SidtsLifetime == "525599", result.Reason);
            Check(keeper.Launcher.Starts.SequenceEqual([kept.Path, keeper.Voice.Path, kept.Path]) && keeper.Launcher.Pages[1] == GoogleVoiceSignInRules.VoiceUrl && keeper.Launcher.Pages[2] is null, "Chrome did not go to Voice's page and back");
            Check(keeper.Cookies.Services.All(service => service == GoogleSignInProfile.VoiceService) && keeper.Cookies.Folders.All(folder => folder == keeper.Voice.Path), "the store was read for another service or profile");
            Check(keeper.AllLines.Any(line => line.StartsWith("google chrome renewed service=voice rotated=yes sidts=525599 complete=yes ms=", StringComparison.Ordinal)), string.Join("|", keeper.AllLines));
            Check(keeper.Browser.LastRotated == "none" && keeper.Chrome.Running && keeper.Chrome.Profile == kept.Path, "Voice's renewal moved Messages' state");
            Check(!keeper.X.Ops.Any(op => op.StartsWith("key", StringComparison.Ordinal)) && !keeper.X.Ops.Contains("focus"), "a key was pressed or the page was touched");
        }
        // A Chrome jar with no timestamp cookie at all (Google can give the server's Chrome none): a
        // complete Voice jar is the answer at the first look, not after the whole wait.
        await using (var keeper = new Keeper())
        {
            keeper.Cookies.Set(ScriptedCookies.VoiceJar(sidts: null));
            var result = await keeper.Browser.RefreshAsync(GoogleSignInProfile.VoiceService, keeper.Voice.Id, CancellationToken.None);
            Check(result.Cookies is { } jar && !jar.ContainsKey("__Secure-1PSIDTS") && keeper.Cookies.Reads <= 3, "the wait ran its whole length for a jar with nothing to wait for: reads " + keeper.Cookies.Reads);
            Check(keeper.AllLines.Any(line => line.StartsWith("google chrome renewed service=voice rotated=none sidts=none complete=yes ms=", StringComparison.Ordinal)), string.Join("|", keeper.AllLines));
            Check(keeper.Chrome.Running && keeper.Chrome.Profile == kept.Path, "Chrome is not back on the Messages profile");
        }
        // A timestamp cookie that does not change is waited on to the end and the jar is still handed on (the keeper's
        // own checks decide what a renewal that rotated nothing means).
        await using (var keeper = new Keeper())
        {
            keeper.Cookies.Set(ScriptedCookies.VoiceJar("voice-flat"));
            var result = await keeper.Browser.RefreshAsync(GoogleSignInProfile.VoiceService, keeper.Voice.Id, CancellationToken.None);
            Check(result.Cookies is not null && keeper.Cookies.Reads >= 3 && keeper.AllLines.Any(line => line.StartsWith("google chrome renewed service=voice rotated=no ", StringComparison.Ordinal)));
        }
        // A thin store, an empty one, one that cannot be read, a profile that is not a Voice one: the words the
        // account's recovery already knows, and Chrome is back on the Messages profile each time.
        await using (var keeper = new Keeper())
        {
            await keeper.Chrome.EnsureAsync(kept.Path, CancellationToken.None);
            keeper.Cookies.Set(ScriptedCookies.VoiceJar(complete: false));
            var thin = await keeper.Browser.RefreshAsync(GoogleSignInProfile.VoiceService, keeper.Voice.Id, CancellationToken.None);
            Check(thin.Cookies is null && thin.Reason == "missing_cookies" && thin.SignInNeeded && keeper.Chrome.Profile == kept.Path);
            keeper.Cookies.Set(new ChromeCookieRead([], "none", ChromiumRenewalTarget.Voice));
            Check((await keeper.Browser.RefreshAsync(GoogleSignInProfile.VoiceService, keeper.Voice.Id, CancellationToken.None)) is { Cookies: null, Reason: "sign_in_needed" } && keeper.Chrome.Profile == kept.Path);
            keeper.Cookies.Set(null);
            Check((await keeper.Browser.RefreshAsync(GoogleSignInProfile.VoiceService, keeper.Voice.Id, CancellationToken.None)) is { Cookies: null, Reason: "browser_slow" } && keeper.Chrome.Profile == kept.Path);
            // No such Voice profile: the Messages profile's id is not one, and nothing is started.
            var starts = keeper.Launcher.StartCount;
            Check((await keeper.Browser.RefreshAsync(GoogleSignInProfile.VoiceService, kept.Id, CancellationToken.None)).Reason == "no_profile"
                && (await keeper.Browser.RefreshAsync(GoogleSignInProfile.VoiceService, Guid.NewGuid().ToString("N"), CancellationToken.None)).Reason == "no_profile" && (await keeper.Browser.RefreshAsync(GoogleSignInProfile.VoiceService, "../x", CancellationToken.None)).Reason == "no_profile"
                && keeper.Launcher.StartCount == starts, "a missing Voice profile started Chrome");
            // A sign-in under way holds the display: the renewal gives up with the gate's word and starts nothing.
            keeper.Cookies.Set(ScriptedCookies.VoiceJar());
            using (await keeper.Chrome.HoldAsync(TimeSpan.FromSeconds(1), CancellationToken.None))
                Check((await keeper.Browser.RefreshAsync(GoogleSignInProfile.VoiceService, keeper.Voice.Id, CancellationToken.None)).Reason == "gate_timeout" && keeper.Launcher.StartCount == starts);
            // A Chrome that will not come up: the word.
            keeper.Launcher.NeverUp = true;
            Check((await keeper.Browser.RefreshAsync(GoogleSignInProfile.VoiceService, keeper.Voice.Id, CancellationToken.None)).Reason == "browser_slow");
        }
        // Messages' own renewal keeps its profile, its page, its reads, its line.
        await using (var keeper = new Keeper())
        {
            keeper.Cookies.Set(ScriptedCookies.Jar("sidts-old"));
            keeper.Cookies.Then(ScriptedCookies.Jar("sidts-old"), ScriptedCookies.Jar("sidts-old"), ScriptedCookies.Jar("sidts-new"));
            var result = await keeper.Browser.RefreshAsync(GoogleSignInProfile.MessagesService, kept.Id, CancellationToken.None);
            Check(result.Cookies is { } cookies && cookies["__Secure-1PSIDTS"] == "sidts-new" && keeper.Browser.LastRotated == "yes" && keeper.Launcher.Starts.SequenceEqual([kept.Path]) && keeper.Launcher.Pages.SequenceEqual([null]), result.Reason);
            Check(keeper.Cookies.Services.All(service => service == GoogleSignInProfile.MessagesService) && keeper.AllLines.Any(line => line.StartsWith("google chrome renewed rotated=yes sidts=525599 complete=yes ms=", StringComparison.Ordinal)));
        }
        // With no Messages profile kept there is nothing to go back to: Chrome is left closed.
        await RemoteSignInChecks.CleanUpAsync();
        await using (var keeper = new Keeper())
        {
            keeper.Cookies.Set(ScriptedCookies.VoiceJar());
            Check((await keeper.Browser.RefreshAsync(GoogleSignInProfile.VoiceService, keeper.Voice.Id, CancellationToken.None)).Cookies is not null && !keeper.Chrome.Running && keeper.Launcher.Starts.SequenceEqual([keeper.Voice.Path]),
                "Chrome was left running with no Messages profile");
        }
        await CleanUpAsync();
        Console.WriteLine("PASS A Google Voice account's renewal and recovery (its browser port's refresh) close Chrome, start it on that account's own profile at voice.google.com, read the store as Voice's until the timestamp cookie changed (a complete jar with none is the answer at the first look), hand the cookies on, and put Chrome back on the Messages profile whatever happened; a thin, empty or unreadable store, a profile that is not a Voice one, a busy display and a Chrome that will not start are the words the account already knows, and Messages' renewal is unchanged");
    }

    // ---- The start's sweep ----

    private static async Task SweepAsync()
    {
        await CleanUpAsync();
        var service = GoogleSignInProfile.VoiceService;
        var saved = new[] { GoogleSignInProfile.CreateAttempt(service), GoogleSignInProfile.CreateAttempt(service) };
        var orphan = GoogleSignInProfile.CreateAttempt(service);
        var stray = Path.Combine(AppPaths.Combine(service, "WebViewProfiles"), "not-a-profile.txt");
        bool Alive(GoogleSignInProfile profile) => GoogleSignInProfile.TryOpen(profile.Id, out _, service);
        try
        {
            // Voice's profiles are in the Voice folder of the profiles root, beside Messages' and not in them.
            Check(GoogleSignInProfile.Names(service).Count == 3 && IsVoiceProfile(saved[0].Path) && !IsVoiceProfile(Path.Combine(Path.GetTempPath(), "x")));
            var lines = new List<string>();
            // A list that cannot be read deletes nothing.
            GoogleProfileSweep.SweepVoice(null, lines.Add);
            Check(saved.All(Alive) && Alive(orphan) && lines.SequenceEqual([$"browser sweep skipped reason=sessions_unreadable service={service}"]), string.Join(" | ", lines));
            // Read: the profiles the saved sessions name stay, only the others go.
            lines.Clear();
            File.WriteAllText(stray, "synthetic");
            GoogleProfileSweep.SweepVoice(new HashSet<string>(saved.Select(profile => profile.Id), StringComparer.Ordinal), lines.Add);
            Check(saved.All(Alive) && !Alive(orphan) && File.Exists(stray) && lines.SequenceEqual([$"server google profiles service={service} kept=2 removed=1 left=0 other=1"]), string.Join(" | ", lines));
            // Through the start's own call: the server that runs Voice names its sessions' profiles; a server that does
            // not (Voice is unavailable there) keeps none.
            orphan = GoogleSignInProfile.CreateAttempt(service);
            lines.Clear();
            LinuxGoogle.SweepProfiles(lines.Add, () => new HashSet<string>(saved.Select(profile => profile.Id), StringComparer.Ordinal));
            Check(saved.All(Alive) && !Alive(orphan), string.Join(" | ", lines));
            LinuxGoogle.SweepProfiles(lines.Add, () => null);
            Check(saved.All(Alive), "a list that could not be read deleted a profile");
            LinuxGoogle.SweepProfiles(lines.Add);
            Check(saved.All(profile => !Alive(profile)), "a host that does not run Voice kept its profiles");
        }
        finally { File.Delete(stray); await CleanUpAsync(); }

        // The saved sessions' profile ids, read with the server's key: the session files are sealed, an id is all that
        // is read, and one that cannot be read makes the whole list unknown.
        var keyFile = Path.Combine(Path.GetTempPath(), "voice-sweep-key-" + Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(keyFile, new byte[32].Select((_, i) => (byte)(i + 1)).ToArray());
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var folders = new List<string>();
        try
        {
            var protector = new FileKeyStateProtector(keyFile);
            async Task<string> SaveAsync(string profileId, string? number = "n")
            {
                var folder = AppPaths.Combine("GoogleVoice", "sweep" + Guid.NewGuid().ToString("N")[..11]);
                Directory.CreateDirectory(folder);
                folders.Add(folder);
                var plain = JsonSerializer.SerializeToUtf8Bytes(new GoogleVoiceAccounts.SavedSession(number!, new Dictionary<string, string> { ["SID"] = "synthetic-sid" }, profileId));
                await File.WriteAllBytesAsync(Path.Combine(folder, "session.protected"), await protector.ProtectAsync(plain));
                return folder;
            }
            var first = Guid.NewGuid().ToString("N");
            var second = Guid.NewGuid().ToString("N");
            await SaveAsync(first);
            await SaveAsync(second);
            await SaveAsync("");
            var ids = await GoogleVoiceAccounts.SavedProfileIdsAsync(protector);
            Check(ids is not null && ids.Contains(first) && ids.Contains(second) && !ids.Contains(""), "the saved sessions' profiles were not read");
            // Sealed by another key, or not a session at all: unknown, so nothing is deleted on a guess.
            var broken = await SaveAsync(Guid.NewGuid().ToString("N"));
            await File.WriteAllBytesAsync(Path.Combine(broken, "session.protected"), [1, 2, 3, 4]);
            Check(await GoogleVoiceAccounts.SavedProfileIdsAsync(protector) is null, "an unreadable session still gave a list");
            File.WriteAllBytes(Path.Combine(broken, "session.protected"), await new FileKeyStateProtector(keyFile).ProtectAsync("not json"u8.ToArray()));
            Check(await GoogleVoiceAccounts.SavedProfileIdsAsync(protector) is null, "a session that is not one still gave a list");
        }
        finally
        {
            foreach (var folder in folders) if (Directory.Exists(folder)) Directory.Delete(folder, true);
            File.Delete(keyFile);
        }
        Console.WriteLine("PASS The start's sweep keeps the profiles the saved Voice sessions name (their ids read with the host's key from the sealed sessions) and deletes only the others, deletes nothing when a session cannot be read, and a host that does not run Voice keeps none");
    }

    // ---- The server's wiring ----

    private sealed class CountingRestarts : IHelperRestarter
    {
        public List<string> Scopes { get; } = [];
        public Task<HelperRestartResult> RestartAsync(string scope, bool signingIn, bool force, string? token = null, bool settle = false)
        {
            Scopes.Add(scope);
            return Task.FromResult(new HelperRestartResult("inner", null, 0));
        }
    }

    private static async Task WiringAsync()
    {
        // The ports: with Voice running, the real accounts behind a port that refuses the cookie hand-over, the Voice
        // helper's restart is the real one's, and the state does not call Voice absent; without, the refusal.
        var inner = new CountingRestarts();
        var accounts = new FakeVoiceAccounts();
        var with = UnavailableProviders.PortsWithGoogle(inner, new UnavailableGoogleAccount(), accounts);
        var without = UnavailableProviders.PortsWithGoogle(inner, new UnavailableGoogleAccount());
        Check(with.Voice is ServerSignInVoiceAccounts && with is { VoiceRuns: true, VoiceAbsent: false, GoogleRuns: true } && without.Voice is UnavailableVoiceAccounts && without is { VoiceRuns: false, VoiceAbsent: true }
            && UnavailableProviders.Ports(inner) is { VoiceAbsent: true });
        var scope = ProviderScopes.Voice("0123456789abcdef");
        Check((await with.HelperRestarts!.RestartAsync(scope, false, false)).Outcome == "inner" && (await without.HelperRestarts!.RestartAsync(scope, false, false)).Outcome == "refused"
            && (await with.HelperRestarts.RestartAsync("gvoice:", false, false)).Outcome == "inner", "Voice's restart is not the real one's only when Voice runs");
        Check((await with.Voice!.RestoreAsync()).Count == 0 && accounts.Restores == 1, "the restore is not the real accounts'");

        // The host composed with the server's own Chrome: Voice's accounts are the guarded real ones, its sign-in is
        // offered beside Messages', its restore is the host's own, and the state says so. Without the Chrome (the
        // QR-only Google) Voice stays refused.
        var root = Path.Combine(Path.GetTempPath(), "voice-wiring-" + Guid.NewGuid().ToString("N"));
        var keysRoot = Path.Combine(Path.GetTempPath(), "voice-wiring-keys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(keysRoot);
        var composed = new List<ComposedServer>();
        try
        {
            var (hostKeys, _) = LinuxServerKeys.Prepare(root, keysRoot, _ => { });
            var launcher = new FakeChromeLauncher();
            var persistent = new PersistentChrome(launcher, new FakeXConnector(new FakeXServer()), _ => { });
            var store = new ScriptedCookies();
            var chrome = new ChromeGoogle(persistent, new ChromeKeptBrowser(persistent, store, _ => { }), store, new FakeEncoder(), new ChromeBuild("154.0.8037.99", DateTimeOffset.UtcNow.AddDays(-3), "image"), true);
            var browser = new ChromiumGoogleBrowser(new ChromiumLauncher("/nonexistent/unused-browser", true, headed: true), _ => { });
            var withChrome = new LinuxGoogle(browser, Path.Combine(keysRoot, LinuxGoogle.ProfilesFolder), null, chrome);
            var qrOnly = new LinuxGoogle(browser, Path.Combine(keysRoot, LinuxGoogle.ProfilesFolder));
            Check(withChrome.VoiceRuns && !qrOnly.VoiceRuns && withChrome.VoiceKept(hostKeys!) is not null && qrOnly.VoiceKept(hostKeys!) is null && LinuxGoogle.VoiceHelper == "gvoice-helper");

            var hostLines = new List<string>();
            var host = LinuxServerStartup.Compose(root, hostKeys!, line => { lock (hostLines) hostLines.Add(line); }, restore: true, withChrome);
            composed.Add(host);
            var services = host.Host.Services;
            // Voice's photos are re-encoded by the Linux encoder.
            Check(host.Services.GetService(typeof(IPhotoReencoder)) is SkiaPhotoReencoder);
            Check(services.VoiceAccounts is ServerSignInVoiceAccounts && services.VoiceRemoteSignIn is not null && services.RemoteSignIn is not null && services.Restores is { } owned && owned.Owns(RestoreOnce.Voice) && owned.Owns(RestoreOnce.Google),
                "the composed host does not run Voice");
            Check(host.Restoring.SequenceEqual(["messenger", "instagram", "google", ComposedServer.VoiceProvider]), string.Join(",", host.Restoring));
            // Its feed carries Voice's beside the others (left out, no Voice arrival reaches a client, a push or the
            // whole history), the Meta sign-in is the same window's on the throwaway profiles beside Google's, the
            // Chrome's age is asked each time, and the Google port refuses a client's hand-over.
            Check(ServerCompositionChecks.FeedsAre(host, ProviderScopes.Google, ProviderScopes.Messenger, ProviderScopes.VoicePrefix, ProviderScopes.Instagram, ProviderScopes.Hermes),
                string.Join(",", host.FeedScopes));
            // One owner for the three sign-ins, so a Meta, a Voice and a Google sign-in never overlap.
            Check(services.MetaRemoteSignIn is { } meta && ServerCompositionChecks.Holds(meta, withChrome.SignInProfilesRoot) && services.RemoteSignIn is { } owner
                && ServerCompositionChecks.Holds(meta, owner) && ServerCompositionChecks.Holds(services.VoiceRemoteSignIn!, owner), "the Meta or Voice sign-in is not the Google sign-in's own");
            Check(ServerCompositionChecks.Typed<ServerPlatform>(host)!.BrowserOutOfDate is { } outOfDate && outOfDate() == chrome.Build.OutOfDate(DateTimeOffset.UtcNow), "the Chrome's age is not asked");
            Check(await Catch(() => services.GoogleAccount!.SignInAsync(new Dictionary<string, string> { ["SID"] = "synthetic" }, new Progress<string>(), CancellationToken.None))
                is InvalidOperationException { Message: "sign_in_use_server" }, "the composed Google port takes a client's hand-over beside the server's Chrome");
            // The real restarter answers for an account that is not listed in its own words; "not on this server" is
            // the refusal of a server that does not run Voice.
            Check((await services.HelperRestarts!.RestartAsync(scope, false, false)).Code != AccountFailureWords.NotOnThisServer, "the host refuses Voice's restart");
            var limits = host.Host.StatePublisher.Latest!.Value.State.Limits;
            Check(limits is { VoiceAbsent: false } && services.VoiceRemoteSignIn is not null, "the host does not offer Voice's sign-in");
            // The hand-over from a client is refused through the host's own port.
            Check(await Catch(() => services.VoiceAccounts!.AddAsync(new Dictionary<string, string> { ["SID"] = "synthetic" }, Guid.NewGuid().ToString("N"))) is InvalidOperationException { Message: "sign_in_use_server" });
            // The server's own restore reaches Voice's saved accounts (none here, so nothing connects), once, in the
            // Windows server's words; a client's restore of it then joins that one.
            using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                await host.StartRunAsync(restore: true, backups: false, "clean", stop.Token);
            // Messenger's and Instagram's restore runs beside Google's, as without it (nothing saved here, so nothing
            // logs in).
            lock (hostLines) Check(hostLines.Contains("server restore provider=gvoice outcome=failed=0") && hostLines.Any(line => line.StartsWith("server restore provider=google outcome=", StringComparison.Ordinal))
                && hostLines.Contains("server restore provider=messenger outcome=not_saved") && hostLines.Contains("server restore provider=instagram outcome=not_saved"), string.Join("|", hostLines));
            Check(await services.Restores!.Joined<IReadOnlyList<string>>(RestoreOnce.Voice, ["skipped"])! is { Count: 0 }, "a client's restore of Voice is not the host's");
            // The stop closes the server's Chrome and its reload with the providers.
            // The stop refuses helper starts for the whole process, as a server's does; the harness's later suites
            // start helpers, so the refusal ends with this check.
            composed.Remove(host);
            var refused = HelperConnection.RefuseStarts;
            try { await host.StopAsync(ShutdownBudget.Normal, TimeSpan.Zero, TimeSpan.Zero); }
            finally { HelperConnection.RefuseStarts = refused; }

            var plain =LinuxServerStartup.Compose(root, hostKeys!, _ => { }, restore: true, qrOnly);
            composed.Add(plain);
            var plainServices = plain.Host.Services;
            Check(ServerCompositionChecks.FeedsAre(plain, ProviderScopes.Google, ProviderScopes.Messenger, ProviderScopes.Instagram, ProviderScopes.Hermes) && plainServices.MetaRemoteSignIn is null
                && ServerCompositionChecks.Typed<ServerPlatform>(plain)!.BrowserOutOfDate is null, "the QR-only Google host: " + string.Join(",", plain.FeedScopes));
            Check(plainServices.VoiceAccounts is UnavailableVoiceAccounts && plainServices.VoiceRemoteSignIn is null && plainServices.Restores is { } plainOwned && !plainOwned.Owns(RestoreOnce.Voice)
                && plain.Host.StatePublisher.Latest!.Value.State.Limits is { VoiceAbsent: true } && plain.Restoring.SequenceEqual(["messenger", "instagram", "google"]), "Voice runs without the server's Chrome");
            plain.EndRestores();
        }
        finally
        {
            foreach (var one in composed) { one.Host.Dispose(); await one.Services.DisposeAsync(); }
            Directory.Delete(root, true);
            Directory.Delete(keysRoot, true);
        }

        // In the start itself: the Voice helper is allowed only beside the Chrome, the sweep names the saved sessions'
        // profiles, and the image builds, ships and is allowed to send what Voice's build needs.
        var program = Read("src", "MessageLink.Server.Linux", "Program.cs");
        Check(program.Contains("LinuxGoogle.SweepProfiles(AppLog.Write, google.VoiceKept(keys));", StringComparison.Ordinal)
            && program.Contains("if (google.VoiceRuns) { var allowed = HelperConnection.Allowed; HelperConnection.Allowed = name => allowed(name) || name == LinuxGoogle.VoiceHelper; }", StringComparison.Ordinal)
            && !program.Contains("UnavailableProviders.Runs(name) || name == LinuxGoogle.VoiceHelper", StringComparison.Ordinal), "the Voice helper is allowed without the Chrome");
        Check(UnavailableProviders.Runs(LinuxGoogle.Helper) == false && UnavailableProviders.Runs(LinuxGoogle.VoiceHelper) == false && UnavailableProviders.Runs(UnavailableProviders.MessengerHelper), "the plain image may start a Google helper");
        var image = Read("docker", "messages-server", "Dockerfile");
        Check(image.Contains("AS gvoice-helper", StringComparison.Ordinal) && image.Contains("WORKDIR /source/helpers/GoogleVoice/helper", StringComparison.Ordinal) && image.Contains("go build -trimpath -o /out/gvoice-helper .", StringComparison.Ordinal)
            && image.Contains("COPY --from=gvoice-helper /out/gvoice-helper /app/gvoice-helper", StringComparison.Ordinal) && image.Contains("helpers/GoogleVoice/helper/UPSTREAM_LICENSE.txt", StringComparison.Ordinal), "the Google image does not build the Voice helper");
        // Every file the Voice stage copies is in the build context (a file the context leaves out breaks the
        // build).
        var ignore = Read(".dockerignore").Split('\n').Select(line => line.Trim()).ToArray();
        Check(ignore.Contains("!helpers") && ignore.Contains("!docker/messages-server/chrome-policy.json") && !ignore.Contains("**/go.sum") && !ignore.Contains("**/*.go") && !ignore.Contains("**/*.txt") && !ignore.Contains("**/*.json"), "the build context leaves out what the Voice helper needs");
        foreach (var path in new[] { "go.mod", "go.sum", "UPSTREAM_LICENSE.txt", "UPSTREAM_LICENSE_EXCEPTIONS.txt", "main.go", "parentwatch_linux.go" })
            Check(File.Exists(Path.Combine(RepositoryRoot(), "helpers", "GoogleVoice", "helper", path)), path + " is missing");
        // The helper ends with the server on Linux, as the others do.
        var watch = Read("helpers", "GoogleVoice", "helper", "parentwatch_linux.go");
        Check(watch.StartsWith("//go:build linux", StringComparison.Ordinal) && watch.Contains("PR_SET_PDEATHSIG", StringComparison.Ordinal) && watch.Contains("MESSAGES_HELPER_PARENT_PID", StringComparison.Ordinal), "the Voice helper does not follow the server's death");
        Check(Read("src", "MessageLink.App", "MainWindow.ServerServices.cs").Contains("var voiceAbsent = ServerLimits?.VoiceAbsent == true;", StringComparison.Ordinal));
        Console.WriteLine("PASS The host with the server's own Chrome runs Google Voice: its accounts are the real ones behind a port that refuses the cookie hand-over with sign_in_use_server, the sign-in is offered beside Messages', its restore is the host's own, its helper restart is the real one's and the state says so; without that Chrome Voice stays refused; the Voice helper is allowed only beside the Chrome, built into the Google image only, and ends with the server");
    }
}
