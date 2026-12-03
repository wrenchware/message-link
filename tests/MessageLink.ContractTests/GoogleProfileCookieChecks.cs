using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Server.Linux;

// The Linux server's Chromium profile is seeded with every Google cookie the sign-in browser held, as it held them, not
// only the helper's named ones. Three places: what the client takes from its browser (and only for a server), what the
// server seeds, and that no value is ever printed. The wire and the journal are checked in ProtocolAccountChecks (the
// member round trip; no value in any log, frame, answer or journal entry). Every cookie here is synthetic.
internal static class GoogleProfileCookieChecks
{
    private const string Config = "https://messages.google.com/web/config";

    public static async Task RunAsync()
    {
        ClientTakesOnlyGoogle();
        ClientCaps();
        ClientSourceRules();
        SignInIsNeverBoundOff();
        await ServerSeedsAsync();
        await ServerWithoutThemSeedsAsIfNothingChangedAsync();
        await AccountPassesThemAsync();
    }

    private static GoogleProfileCookie? Browser(string name, string domain, string value = "v-synthetic", string path = "/", bool secure = true, bool httpOnly = false, string? sameSite = null,
        long? expires = null) => GoogleProfileCookieRules.FromBrowser(name, value, domain, path, secure, httpOnly, sameSite, expires);

    // What WebView2's cookie jar reports for a signed-in Google profile: accounts.google.com's own cookies without a
    // dot (that host alone), the account's on ".google.com".
    private static GoogleProfileCookie?[] Jar() =>
    [
        Browser("LSID", "accounts.google.com", httpOnly: true, sameSite: "None", expires: 1_900_000_000),
        Browser("__Host-1PLSID", "accounts.google.com", httpOnly: true, sameSite: "None"),
        Browser("__Host-GAPS", ".accounts.google.com", httpOnly: true, sameSite: "Lax"),
        Browser("ACCOUNT_CHOOSER", "accounts.google.com"),
        Browser("SID", ".google.com", sameSite: "None"),
        Browser("HSID", ".google.com", httpOnly: true),
        Browser("__Secure-1PSIDTS", ".google.com", httpOnly: true, sameSite: "None"),
        Browser("OSID", "messages.google.com"),
        // Not Google's: the browser's profile can hold other sites' cookies, and none of them travels.
        Browser("NID_YT", ".youtube.com"),
        Browser("tracker", ".evil.example"),
        Browser("lookalike", ".notgoogle.com"),
        Browser("lookalike2", "google.com.evil.example"),
        Browser("lookalike3", "evilgoogle.com"),
        Browser("scheme", "https://google.com"),
        Browser("empty", ".google.com", value: ""),
    ];

    private static void ClientTakesOnlyGoogle()
    {
        var taken = GoogleProfileCookieRules.Select(Jar());
        var names = taken.Select(cookie => cookie.Name).ToArray();
        Check(names.Length == 8 && names.SequenceEqual(["SID", "HSID", "__Secure-1PSIDTS", "OSID", "LSID", "__Host-1PLSID", "__Host-GAPS", "ACCOUNT_CHOOSER"]), string.Join(",", names));
        // Host-only exactly where the browser said so: no leading dot, and every __Host- cookie whatever it said.
        var lsid = taken.Single(cookie => cookie.Name == "LSID");
        Check(lsid is { Domain: "accounts.google.com", HostOnly: true, Path: "/", Secure: true, HttpOnly: true, SameSite: "None", Expires: 1_900_000_000 }, "LSID is not as the browser had it");
        Check(taken.Single(cookie => cookie.Name == "__Host-GAPS") is { Domain: "accounts.google.com", HostOnly: true, Secure: true, Path: "/" }, "a __Host- cookie reported with a dot is not host-only");
        Check(taken.Single(cookie => cookie.Name == "SID") is { Domain: "google.com", HostOnly: false, HttpOnly: false, SameSite: "None" });
        Check(taken.Single(cookie => cookie.Name == "OSID") is { Domain: "messages.google.com", HostOnly: true });
        Check(taken.Count(cookie => cookie.HostOnly) == 5);
        // Nothing outside Google's domains, and nothing empty.
        Check(!taken.Any(cookie => cookie.Domain.Contains("youtube", StringComparison.Ordinal) || cookie.Domain.Contains("evil", StringComparison.Ordinal) || cookie.Name is "empty" or "scheme"));
        Check(!GoogleProfileCookieRules.IsGoogleHost("notgoogle.com") && !GoogleProfileCookieRules.IsGoogleHost("google.com.evil.example") && !GoogleProfileCookieRules.IsGoogleHost("google.com/x")
            && GoogleProfileCookieRules.IsGoogleHost("accounts.google.com") && GoogleProfileCookieRules.IsGoogleHost("google.com"));
        // The rules mend what a browser would refuse, never widen: a __Secure- cookie is secure, a bad path or a name
        // that cannot be a cookie's is dropped.
        Check(Browser("__Secure-3PSID", ".google.com", secure: false)!.Secure && Browser("__Host-x", ".google.com", path: "/a")!.Path == "/");
        Check(Browser("SID", ".google.com", path: "relative") is null && Browser("a b", ".google.com") is null && Browser("a=b", ".google.com") is null && Browser("x", ".google.com", value: "a;b") is null
            && Browser("x", ".google.com", value: "a\nb") is null && Browser("x", ".google.com", value: new string('v', 5000)) is null);
        Check(Browser("SID", ".google.com", sameSite: "lax")!.SameSite == "Lax" && Browser("SID", ".google.com", sameSite: "Unspecified")!.SameSite is null);
        // The server takes the same list through the same rules: a peer that sends more than it should gets no further.
        Check(GoogleProfileCookieRules.Select([new GoogleProfileCookie("tracker", "v", "evil.example", false, "/", true, false), new GoogleProfileCookie("SID", "v", ".GOOGLE.com", false, "/", true, false), null]) is [{ Name: "SID", Domain: "google.com" }]);
        Console.WriteLine("PASS The client takes the sign-in browser's Google cookies as it holds them (accounts.google.com's own and every __Host- cookie host-only, the account's on the domain, flags and expiry kept) and drops every other domain and every cookie a browser would refuse");
    }

    private static void ClientCaps()
    {
        // 300 cookies, the helper's SID last: a cap costs the sign-in nothing it needs.
        var many = Enumerable.Range(0, 300).Select(i => Browser("junk" + i, ".google.com", value: "x")).Append(Browser("SID", ".google.com", value: "keep")).ToArray();
        var capped = GoogleProfileCookieRules.Select(many);
        Check(capped.Count == GoogleProfileCookieRules.MaxCount && capped[0].Name == "SID", $"{capped.Count} cookies, first {capped[0].Name}");
        // 30 cookies of 4000 bytes: no more than 64 KiB goes, and the one that no longer fits is skipped, not the rest.
        var heavy = Enumerable.Range(0, 30).Select(i => Browser("heavy" + i, ".google.com", value: new string('h', 4000))).Append(Browser("SID", ".google.com", value: "keep")).ToArray();
        var weighed = GoogleProfileCookieRules.Select(heavy);
        Check(weighed.Sum(cookie => cookie.Name.Length + cookie.Value.Length + cookie.Domain.Length + cookie.Path.Length) <= GoogleProfileCookieRules.MaxBytes && weighed.Count is > 10 and < 30 && weighed[0].Name == "SID");
        // The same cookie twice is one, the later standing.
        Check(GoogleProfileCookieRules.Select([Browser("SID", ".google.com", value: "old"), Browser("SID", ".google.com", value: "new")]) is [{ Value: "new" }]);
        Check(GoogleProfileCookieRules.Select(null).Count == 0);
        Console.WriteLine("PASS The client sends at most 200 cookies and 64 KiB of them, the helper's own cookies first, each once");
    }

    // The window collects only when it is asked, and only through this one call; the main window opens no Google
    // sign-in of its own (accounts sign in on the server's page), and Voice's window is untouched.
    private static void ClientSourceRules()
    {
        var root = RepositoryRoot();
        string Read(string path) => File.ReadAllText(Path.Combine(root, path));
        var window = Read("src/MessageLink.App/GoogleSignInWindow.cs");
        Check(!File.Exists(Path.Combine(root, "src/MessageLink.App/MainWindow.GoogleSignIn.cs")), "the main window opens a Google sign-in again");
        Check(window.Contains("collectProfileCookies ? await CollectProfileCookiesAsync(sender) : null", StringComparison.Ordinal)
            && window.Contains("bool collectProfileCookies = false", StringComparison.Ordinal) && Regex.Matches(window, "CookieManager\\.GetCookiesAsync\\(\"\"\\)").Count == 1
            && Regex.Matches(window, "CollectProfileCookiesAsync\\(").Count == 2, "the jar is read somewhere else, or without being asked");
        // Only counts and fixed words are logged from it.
        Check(Regex.Matches(window, "GoogleMessagesLog\\.Write\\(\\$?\"sign_in profile_cookies[^\"]*\"\\)").Count == 2 && !window.Contains("ProfileCookies.Value", StringComparison.Ordinal));
        Check(!Read("src/MessageLink.App/GoogleVoiceSignInWindow.cs").Contains("ProfileCookies", StringComparison.Ordinal));
        // ProtocolMode.IsLocal is every run with a server: only the invented conversations have none.
        Check(ProtocolMode.Choose(null, Path.GetTempPath(), sample: true).Mode != HostingMode.Local && ProtocolMode.Choose("local", Path.GetTempPath(), isRealData: _ => false).Mode == HostingMode.Local);
        Console.WriteLine("PASS The sign-in window collects the browser's other Google cookies only when it is asked, and the main window asks only as a client of a server, never for invented conversations");
    }

    // No sign-in browser is created with Device Bound Session Credentials off (Google then issues no timestamp
    // cookie); the rts word stays as a log aid.
    private static void SignInIsNeverBoundOff()
    {
        var withRts = GoogleProfileCookieRules.Select(Jar().Append(Browser("__Secure-1PSIDRTS", ".google.com", value: "rts-synthetic-secret")));
        var without = GoogleProfileCookieRules.Select(Jar());
        Check(GoogleSignInBinding.RtsWord(withRts) == "rts=yes" && GoogleSignInBinding.RtsWord(without) == "rts=no" && !GoogleSignInBinding.RtsWord(withRts).Contains("secret"), "the rts word");
        var root = RepositoryRoot();
        string Read(string path) => File.ReadAllText(Path.Combine(root, path));
        var window = Read("src/MessageLink.App/GoogleSignInWindow.cs");
        Check(!window.Contains("AdditionalBrowserArguments", StringComparison.Ordinal) && Regex.Matches(window, Regex.Escape("CoreWebView2Environment.CreateWithOptionsAsync(null, profile.Path, new CoreWebView2EnvironmentOptions())")).Count == 1,
            "the environment is not the plain one");
        Check(window.Contains("GoogleMessagesLog.Write(\"sign_in \" + GoogleSignInBinding.RtsWord(taken));", StringComparison.Ordinal), "the rts word is not logged");
        foreach (var other in new[] { "GoogleVoiceSignInWindow.cs", "MessengerSignInWindow.cs" })
            Check(!Read("src/MessageLink.App/" + other).Contains("AdditionalBrowserArguments", StringComparison.Ordinal), other);
        Console.WriteLine("PASS No sign-in browser is created with Device Bound Session Credentials off: every sign-in window, a hand-over to a server included, has the plain environment; the rts word is still logged");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static Dictionary<string, string> Helper() => new(StringComparer.Ordinal)
    {
        ["SID"] = "sid-helper", ["HSID"] = "hsid-helper", ["SSID"] = "ssid-helper", ["OSID"] = "osid-helper",
        ["APISID"] = "apisid-helper", ["SAPISID"] = "sapisid-helper", ["__Secure-1PSIDTS"] = "sidts-helper",
    };

    private static FakePage? Signed(string url) => url == Config
        ? new FakePage(Sets: [new FakeCookie("__Secure-1PSIDTS", "renewed-synthetic", ".google.com", DateTimeOffset.UtcNow.AddDays(365).ToUnixTimeSeconds())])
        : null;

    private static async Task ServerSeedsAsync()
    {
        var lines = new List<string>();
        var fake = new FakeChromium(Signed);
        var browser = new ChromiumGoogleBrowser(fake, line => { lock (lines) lines.Add(line); });
        // What a client could send, including what it must not: a foreign domain, a name that is no Google cookie's, a
        // cookie a browser would refuse.
        var sent = new List<GoogleProfileCookie?>(Jar())
        {
            new GoogleProfileCookie("SID", "sid-after", ".google.com", false, "/", true, false, "None"),
            new GoogleProfileCookie("tracker", "t-synthetic", "evil.example", false, "/", true, false),
            new GoogleProfileCookie("weird.name@x", "w-synthetic", ".google.com", false, "/", true, false),
        };
        var (made, reason) = await browser.CreateProfileWithReasonAsync(GoogleSignInProfile.MessagesService, Helper(), CancellationToken.None, sent.OfType<GoogleProfileCookie>().ToList());
        Check(made is not null, reason);
        try
        {
            var seeded = fake.Sent.Where(item => item.Method == "Network.setCookie").Select(item => item.Params!).ToDictionary(cookie => (string)cookie["name"]!, StringComparer.Ordinal);
            // Host-only: the host's address as the url and no domain, with its path, flags and SameSite, so the browser
            // holds it for that host alone.
            foreach (var name in new[] { "LSID", "__Host-1PLSID", "__Host-GAPS", "ACCOUNT_CHOOSER" })
            {
                var cookie = seeded[name];
                Check((string?)cookie["url"] == "https://accounts.google.com/" && cookie["domain"] is null && (string)cookie["path"]! == "/" && (bool)cookie["secure"]!, name + " is not seeded host-only");
            }
            Check((string?)seeded["OSID"]["url"] == "https://messages.google.com/" && seeded["OSID"]["domain"] is null);
            Check((bool)seeded["LSID"]["httpOnly"]! && (string)seeded["LSID"]["sameSite"]! == "None" && (string)seeded["__Host-GAPS"]["sameSite"]! == "Lax" && seeded["ACCOUNT_CHOOSER"]["sameSite"] is null);
            // A domain cookie: the domain with its dot and no url.
            foreach (var name in new[] { "SID", "HSID", "__Secure-1PSIDTS" })
                Check((string?)seeded[name]["domain"] == ".google.com" && seeded[name]["url"] is null, name + " is not seeded on the domain");
            // The browser's flags stand over the helper's: SID once, as the browser had it (SameSite=None, later copy),
            // and HSID keeps HttpOnly.
            Check(fake.Sent.Count(item => item.Method == "Network.setCookie" && (string)item.Params!["name"]! == "SID") == 1 && (string)seeded["SID"]["value"]! == "sid-after" && (bool)seeded["HSID"]["httpOnly"]!);
            // What the browser did not have is still seeded from the helper's.
            Check((string)seeded["APISID"]["value"]! == "apisid-helper" && (string?)seeded["SAPISID"]["domain"] == ".google.com" && seeded["SAPISID"]["httpOnly"] is null);
            // Every one is kept 400 days (a seeded session cookie would be dropped when the browser closes), whatever
            // expiry the browser had.
            var horizon = DateTimeOffset.UtcNow.AddDays(399).ToUnixTimeSeconds();
            Check(seeded.Values.All(cookie => (double)cookie["expires"]! > horizon), "a cookie is not kept 400 days");
            // Nothing outside Google, and nothing a browser would refuse, reaches the browser. A name that is no plain
            // Google one is still a cookie of the browser's, so it is seeded; the log only counts it.
            Check(!seeded.ContainsKey("tracker") && !seeded.ContainsKey("NID_YT") && !seeded.ContainsKey("lookalike") && seeded.ContainsKey("weird.name@x"));
            Check(seeded.Count == 12, seeded.Count.ToString());
            Check(made!.Cookies["SID"] == "sid-after", "the profile does not read back");
            // The log: counts and Google's fixed names, a name that is not a plain one only counted, and never a value.
            lock (lines)
            {
                var seededLine = lines.Single(line => line.StartsWith("google browser seeded_cookies ", StringComparison.Ordinal));
                Check(seededLine == "google browser seeded_cookies n=9 host_only=5 rejected=2 other=1 names=[ACCOUNT_CHOOSER,HSID,LSID,OSID,SID,__Host-1PLSID,__Host-GAPS,__Secure-1PSIDTS]", seededLine);
                Check(lines.Count == 2 && lines[1].StartsWith("google browser service=GoogleMessages seeded=yes outcome=ok ms=", StringComparison.Ordinal) && lines[1].EndsWith(" blocked=0 headed=no", StringComparison.Ordinal), string.Join(" | ", lines));
                Check(!lines.Any(line => line.Contains("synthetic", StringComparison.Ordinal) || line.Contains("sid-after", StringComparison.Ordinal) || line.Contains("tracker", StringComparison.Ordinal) || line.Contains("weird", StringComparison.Ordinal)));
            }
        }
        finally
        {
            made!.TransferProfileOwnership();
            await made.DisposeAsync();
            await GoogleSignInProfile.DeleteAsync(made.ProfileId, GoogleSignInProfile.MessagesService);
        }
        Console.WriteLine("PASS The Linux Google browser seeds every cookie the client sent as its browser held it (host-only on the host's own address with no domain, the rest on the domain, flags and path kept, 400 days each), refuses what is outside Google, and logs only counts and names");
    }

    // No profile cookies: the seeding is the helper's cookies alone, and no line says otherwise.
    private static async Task ServerWithoutThemSeedsAsIfNothingChangedAsync()
    {
        var lines = new List<string>();
        var fake = new FakeChromium(Signed);
        var browser = new ChromiumGoogleBrowser(fake, line => { lock (lines) lines.Add(line); });
        var (made, reason) = await browser.CreateProfileWithReasonAsync(GoogleSignInProfile.MessagesService, Helper(), CancellationToken.None);
        Check(made is not null, reason);
        try
        {
            var seeded = fake.Sent.Where(item => item.Method == "Network.setCookie").Select(item => item.Params!).ToList();
            Check(seeded.Count == 7 && seeded.Where(cookie => (string)cookie["name"]! != "OSID").All(cookie => (string?)cookie["domain"] == ".google.com" && cookie["url"] is null && cookie["httpOnly"] is null),
                "the seeding without the browser's cookies changed");
            Check(seeded.Single(cookie => (string)cookie["name"]! == "OSID") is var osid && (string?)osid["url"] == "https://messages.google.com/" && osid["domain"] is null);
            lock (lines) Check(lines.Count == 1 && lines[0].StartsWith("google browser service=GoogleMessages seeded=yes outcome=ok ms=", StringComparison.Ordinal), string.Join(" | ", lines));
        }
        finally
        {
            made!.TransferProfileOwnership();
            await made.DisposeAsync();
            await GoogleSignInProfile.DeleteAsync(made.ProfileId, GoogleSignInProfile.MessagesService);
        }
        // An empty list is none; one the rules empty seeds from the helper's alone and says what it refused.
        var emptied = new List<string>();
        var second = new FakeChromium(Signed);
        var (again, why) = await new ChromiumGoogleBrowser(second, emptied.Add).CreateProfileWithReasonAsync(GoogleSignInProfile.MessagesService, Helper(), CancellationToken.None,
            [new GoogleProfileCookie("tracker", "t-synthetic", "evil.example", false, "/", true, false)]);
        Check(again is not null, why);
        try
        {
            Check(second.Sent.Count(item => item.Method == "Network.setCookie") == 7 && emptied.First() == "google browser seeded_cookies n=0 host_only=0 rejected=1 other=0 names=[]", emptied.First());
        }
        finally
        {
            again!.TransferProfileOwnership();
            await again.DisposeAsync();
            await GoogleSignInProfile.DeleteAsync(again.ProfileId, GoogleSignInProfile.MessagesService);
        }
        Console.WriteLine("PASS Without the browser's cookies the Linux seeding is the helper's cookies alone, with no new line; a list the rules empty falls back to them and counts what it refused");
    }

    // The host's account takes them from the port call to the browser, and a port that keeps no profile still signs in
    // with the cookies it knows.
    private static async Task AccountPassesThemAsync()
    {
        if (GoogleMessagesBrowserProfile.Id is not null)
        {
            Console.WriteLine("PASS (skipped) Google Messages' kept profile is in use in this run; the keeping account was not checked");
            return;
        }
        try
        {
            var inner = new PlainAccount();
            var fake = new FakeChromium(Signed);
            IGoogleMessagesAccount account = new ProfileKeepingGoogleAccount(inner, new ChromiumGoogleBrowser(fake, _ => { }));
            IReadOnlyList<GoogleProfileCookie> jar = [new("LSID", "lsid-synthetic", "accounts.google.com", true, "/", true, true, "None")];
            await account.SignInAsync(Helper(), new Progress<string>(), CancellationToken.None, false, jar);
            Check(inner.SignIns == 1 && inner.Given is { } given && given.ContainsKey("SID") && given.Count == 7, "the backend was not signed in with the helper's cookies alone");
            Check(fake.Sent.Any(item => item.Method == "Network.setCookie" && (string)item.Params!["name"]! == "LSID" && (string?)item.Params["url"] == "https://accounts.google.com/"), "the browser did not get the cookies");
            // The older call is the same without them.
            var before = fake.Sent.Count(item => item.Method == "Network.setCookie");
            await account.SignInAsync(Helper(), new Progress<string>(), CancellationToken.None, false);
            Check(inner.SignIns == 2 && fake.Sent.Count(item => item.Method == "Network.setCookie") - before == 7 && fake.Sent.Count(item => item.Method == "Network.setCookie" && (string)item.Params!["name"]! == "LSID") == 1);
            // A port that keeps no profile takes the new call as the old one: the default member, which ignores them.
            IGoogleMessagesAccount plain = inner;
            await plain.SignInAsync(Helper(), new Progress<string>(), CancellationToken.None, false, jar);
            Check(inner.SignIns == 3);
        }
        finally
        {
            if (GoogleMessagesBrowserProfile.Id is { } left) await GoogleSignInProfile.DeleteAsync(left, GoogleSignInProfile.MessagesService);
            var pointer = AppPaths.Combine("GoogleMessages", "browser-profile");
            if (File.Exists(pointer)) File.Delete(pointer);
        }
        Console.WriteLine("PASS The Linux host's Google account hands the client's browser cookies to its seeding and not to the backend; the older call still seeds, and a port with no profile ignores them");
    }

    private sealed class PlainAccount : IGoogleMessagesAccount
    {
        public int SignIns;
        public IReadOnlyDictionary<string, string>? Given;
        public GoogleMessagesAccountState State { get; } = new(false, false, false, false, null, null, false);
        public event EventHandler? Changed { add { } remove { } }
        public event EventHandler? SimsChanged { add { } remove { } }
        public event EventHandler? DefaultSmsAppChanged { add { } remove { } }
        public event EventHandler<bool>? RenumberedChanged { add { } remove { } }
        public Task SignInAsync(IReadOnlyDictionary<string, string> cookies, IProgress<string> pairingEmoji, CancellationToken cancellationToken, bool asNewDevice = false)
        {
            SignIns++;
            Given = new Dictionary<string, string>(cookies);
            return Task.CompletedTask;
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

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at GoogleProfileCookieChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
