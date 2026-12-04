using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.Server.Network;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

// The server's own page (ServerPage): on the host's HTTPS port beside the socket, only with a password, for its owner
// in a browser. Driven here as a browser drives it, over TLS to 127.0.0.1 with the pinned certificate, redirects and
// cookies handled by hand. Nothing here touches an account.
internal static partial class ServerPageChecks
{
    private const string Password = "correct horse battery";

    public static async Task RunAsync()
    {
        await OffAsync();
        await SignInAsync();
        await TogetherAsync();
        await PagesAsync();
        await AccountsAsync();
        await RenameAsync();
        await DeviceDetailsAsync();
        await FrameAsync();
        await JoinsAsync();
        await JoinReplacesAsync();
        await TailnetAsync();
        await PushAsync();
        await PushWizardAsync();
        await PushHealthAsync();
        await BackupsAsync();
        await BackupBrowseAsync();
        await DesktopAsync();
        PasswordAgainRule();
        await PasswordGraceAsync();
        await KeptAcrossRestartsAsync();
        await StartupInvalidationMustPersistAsync();
        await StorageCardAsync();
        await SectionLinksAsync();
        await HermesAsync();
        await RoutesAsync();
        Composition();
    }

    // Polls the page until `done` holds; a measurement runs on a background task, so a check waits for it, and never
    // longer than a few seconds.
    private static async Task<string> PageWhenAsync(Site site, string cookie, Func<string, bool> done)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(4);
        while (true)
        {
            var (_, body) = await site.GetAsync("/manage/storage", cookie);
            if (done(body)) return body;
            if (DateTime.UtcNow > until) throw new TimeoutException("The page never showed what the check waited for.");
            await Task.Delay(40);
        }
    }

    private static void Put(string path, int bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
    }

    // The Storage card: sizes of what the data and keys folders hold, by kind, measured on a background task and kept
    // for ten minutes; a kind of 0 bytes is not listed.
    private static async Task StorageCardAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-page-" + Guid.NewGuid().ToString("N"));
        try
        {
            var data = Path.Combine(root, "data");
            var keys = Path.Combine(root, "keys");
            Put(Path.Combine(data, "history.db"), 2 * 1024 * 1024);
            Put(Path.Combine(data, "history.db-wal"), 1024 * 1024);
            Put(Path.Combine(keys, "Messenger", "accounts", "a1", "messages.db"), 3072);
            Put(Path.Combine(keys, "Google", "p1", "Default", "Cookies"), 10240);
            Put(Path.Combine(keys, "Messenger", "helper.log"), 2048);
            await using var site = await Site.StartAsync(Password, root);
            var started = DateTime.UtcNow;
            site.Clock.Now += PairingCodes.LongestWait;
            var (signed, _) = await site.PostAsync("/login", new Dictionary<string, string> { ["password"] = Password });
            var cookie = CookieOf(signed)!;
            // The first look does not wait for the walk: it shows the card, with "Measuring…" or already a result.
            var (_, first) = await site.GetAsync("/manage/storage", cookie);
            Check(first.Contains("<section id=\"storage\"><h2>Storage</h2>", StringComparison.Ordinal) && (first.Contains("Measuring…", StringComparison.Ordinal) || first.Contains("Total", StringComparison.Ordinal)));
            var done = await PageWhenAsync(site, cookie, body => body.Contains("<strong>Total</strong>", StringComparison.Ordinal));
            Check(done.Contains("<div class=\"g\">Conversations</div><span class=\"v\">3.0 MB</span>", StringComparison.Ordinal), "Conversations");
            Check(done.Contains("<div class=\"g\">Messenger history</div><span class=\"v\">3 KB</span>", StringComparison.Ordinal), "Messenger history");
            Check(done.Contains("<div class=\"g\">Sign-in browser profiles</div><span class=\"v\">10 KB</span>", StringComparison.Ordinal), "profiles");
            Check(done.Contains("<div class=\"g\">Logs</div><span class=\"v\">2 KB</span>", StringComparison.Ordinal), "logs");
            // Nothing was put there for these, so they are not listed at 0.
            Check(!done.Contains("search archive", StringComparison.Ordinal) && !done.Contains("Saved photos", StringComparison.Ordinal) && !done.Contains("Pictures and videos", StringComparison.Ordinal), "a 0-byte kind is listed");
            Check(Regex.Match(done, "<strong>Total</strong></div><span class=\"v\"><strong>([0-9.]+) (KB|MB|GB)</strong>").Success, "Total");
            Check(site.Lines.All.Any(line => Regex.IsMatch(line, @"^server storage measured total_kb=\d+ ms=\d+$")), "the log line");
            // Kept: a change is not seen until ten minutes have passed, then the next look starts a walk and shows the
            // old sizes until it is done.
            Put(Path.Combine(data, "history.db"), 5 * 1024 * 1024);
            Check((await site.GetAsync("/manage/storage", cookie)).Body.Contains(">Conversations</div><span class=\"v\">3.0 MB<", StringComparison.Ordinal), "measured again too soon");
            site.Clock.Now += ServerStorage.Fresh + TimeSpan.FromSeconds(1);
            await site.GetAsync("/manage/storage", cookie);
            await PageWhenAsync(site, cookie, body => body.Contains(">Conversations</div><span class=\"v\">6.0 MB<", StringComparison.Ordinal));
            Check(DateTime.UtcNow - started < TimeSpan.FromSeconds(5), "slow");
        }
        finally { try { Directory.Delete(root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        // Kinds and sizes, by their rules alone.
        Check(ServerStorage.Classify(Path.Combine("Messenger", "accounts", "a", "messages.db-wal")) == "messenger" && ServerStorage.Classify("archive.db") == "archive"
            && ServerStorage.Classify(Path.Combine("GoogleMessages", "WebViewProfiles", "x", "debug.log")) == "profiles" && ServerStorage.Classify("server.log.previous") == "logs"
            && ServerStorage.Classify("media.db-shm") == "media" && ServerStorage.Classify("saved-photos.db") == "saved" && ServerStorage.Classify("state.db") == "state" && ServerStorage.Classify("devices.json") == "other");
        Check(ServerStorage.Size(1) == "1 KB" && ServerStorage.Size(1536) == "2 KB" && ServerStorage.Size(5L * 1024 * 1024 / 2) == "2.5 MB" && ServerStorage.Size(3L * 1024 * 1024 * 1024) == "3.0 GB");
        Console.WriteLine("PASS The server page's Storage card: the data and keys folders measured by kind on a background task (\"Measuring…\" until the first result, kept ten minutes), a kind of 0 bytes left out, sizes in KB, MB and GB, and one fixed log line");
    }

    // `/?section=` takes a place on the home page, once signed in and through the sign-in form; only the page's own
    // names, never an address.
    private static async Task SectionLinksAsync()
    {
        await using var site = await Site.StartAsync(Password);
        var started = DateTime.UtcNow;
        var (anonymous, _) = await site.GetAsync("/?section=storage");
        Check(anonymous.StatusCode == HttpStatusCode.SeeOther && anonymous.Headers.Location?.OriginalString == "/login?section=storage", "not signed in goes to the form");
        var (form, formBody) = await site.GetAsync("/login?section=storage");
        Check(form.StatusCode == HttpStatusCode.OK && formBody.Contains("<input type=\"hidden\" name=\"section\" value=\"storage\">", StringComparison.Ordinal), "the form drops the section");
        site.Clock.Now += PairingCodes.LongestWait;
        var (signed, _) = await site.PostAsync("/login", new Dictionary<string, string> { ["password"] = Password, ["section"] = "storage" });
        Check(signed.StatusCode == HttpStatusCode.SeeOther && signed.Headers.Location?.OriginalString == "/manage/storage" && CookieOf(signed) is not null, "signing in from there");
        var cookie = CookieOf(signed)!;
        foreach (var name in new[] { "storage", "accounts" })
        {
            var (here, _) = await site.GetAsync("/?section=" + name, cookie);
            Check(here.StatusCode == HttpStatusCode.SeeOther && here.Headers.Location?.OriginalString == (name == "storage" ? "/manage/storage" : "/#accounts"), name);
        }
        Check((await site.GetAsync("/login?section=accounts", cookie)).Response.Headers.Location?.OriginalString == "/#accounts");
        Check((await site.GetAsync("/?section=backups", cookie)).Response.Headers.Location?.OriginalString == "/manage/backups", "backups");
        // A service: its line on the front page, open, which is where a PC's account card goes.
        foreach (var provider in ServerAccountProviders.All)
        {
            var (here, _) = await site.GetAsync("/?section=" + provider, cookie);
            Check(here.StatusCode == HttpStatusCode.SeeOther && here.Headers.Location?.OriginalString == $"/?open={provider}#row-{provider}", provider);
        }
        // Anything else is ignored: the page, or the sign-in, as without it.
        foreach (var other in new[] { "//evil.example", "https://evil.example", "Storage", "storage ", "devices", "", "storage&section=x" })
        {
            var query = "/?section=" + Uri.EscapeDataString(other);
            var (signedIn, body) = await site.GetAsync(query, cookie);
            Check(signedIn.StatusCode == HttpStatusCode.OK && body.Contains("<h2>Accounts</h2>", StringComparison.Ordinal), "signed in: " + other);
            var (signedOut, _) = await site.GetAsync(query);
            Check(signedOut.StatusCode == HttpStatusCode.SeeOther && signedOut.Headers.Location?.OriginalString == "/login", "not signed in: " + other);
            var (login, loginBody) = await site.GetAsync("/login?section=" + Uri.EscapeDataString(other));
            Check(login.StatusCode == HttpStatusCode.OK && !loginBody.Contains("name=\"section\"", StringComparison.Ordinal), "the form carries: " + other);
        }
        site.Clock.Now += PairingCodes.LongestWait;
        var (evil, _) = await site.PostAsync("/login", new Dictionary<string, string> { ["password"] = Password, ["section"] = "//evil.example" });
        Check(evil.StatusCode == HttpStatusCode.SeeOther && evil.Headers.Location?.OriginalString == "/", "a sign-in went to " + evil.Headers.Location);
        // Only the home page takes one: another address answers as it did.
        Check((await site.GetAsync("/log?section=storage", cookie)).Response.StatusCode == HttpStatusCode.OK, "/log");
        Check(DateTime.UtcNow - started < TimeSpan.FromSeconds(5), "slow");
        Console.WriteLine("PASS A link to a place on the server's page (/?section=storage, accounts or a service): signed in it goes there, signed out it goes through the sign-in form and lands there, and any other value, an address included, is ignored");
    }

    // Hermes on the page (protocol 31): its line after Instagram, /?section=hermes, each profile's state in words, and
    // the form that sets the address and keys, which needs the page's token and the password itself, says the backend's
    // own sentence when it refuses, and never writes a key back anywhere.
    private static async Task HermesAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messages-page-hermes-" + Guid.NewGuid().ToString("N"));
        var fake = new HermesChecks.FakeHermes();
        var hermesLog = new StateImportChecks.Lines();
        var backend = new MessageLink.App.Services.Hermes.HermesBackend(new HermesChecks.Protector(), new MessageLink.App.Services.Hermes.HermesStore(folder, new HermesChecks.Protector()),
            new HttpClient(fake) { Timeout = Timeout.InfiniteTimeSpan }, log: hermesLog.Add) { RetrySteps = [TimeSpan.FromSeconds(1)] };
        using var stop = new CancellationTokenSource();
        var running = Task.Run(() => backend.RunAsync((_, _) => Task.CompletedTask, stop.Token));
        try
        {
            await using var site = await Site.StartAsync(Password, hermes: backend, admin: new Admin { Accounts = [] });
            var (cookie, token) = await SignedInAsync(site);
            var (_, home) = await site.GetAsync("/", cookie);
            Check(home.Contains("id=\"row-hermes\"", StringComparison.Ordinal) && home.IndexOf("id=\"row-instagram\"", StringComparison.Ordinal) < home.IndexOf("id=\"row-hermes\"", StringComparison.Ordinal)
                && Regex.IsMatch(home, "id=\"row-hermes\".*?Not set up", RegexOptions.Singleline), "Hermes's line after Instagram's, not set up");
            Check((await site.GetAsync("/?section=hermes", cookie)).Response.Headers.Location?.OriginalString == "/manage/hermes", "a link to Hermes");
            Check((await site.GetAsync("/?section=hermes")).Response.Headers.Location?.OriginalString == "/login?section=hermes", "a link to Hermes, signed out");
            var hermesCard = (await site.GetAsync("/manage/hermes", cookie)).Body;
            Check(hermesCard.Contains("Set up Hermes", StringComparison.Ordinal), "the card before Hermes is set up");
            // Both of Hermes's places are in the side list before it is set up, Files saying there are none yet.
            Check(Regex.IsMatch(hermesCard, "<p class=\"grp\">Hermes</p><a href=\"/manage/hermes\" class=\"here\" aria-current=\"page\">.*?<span>Assistants</span></a><a href=\"/manage/hermes/files\">.*?<span>Files</span></a>")
                && (await site.GetAsync("/manage/hermes/files", cookie)).Body.Contains("No files yet", StringComparison.Ordinal), "Hermes's places before it is set up");
            // A page outside the side list has a back arrow to where it belongs; a place in the list and the front page
            // have none.
            var (_, form) = await site.GetAsync("/hermes", cookie);
            Check(!hermesCard.Contains("class=\"back\"", StringComparison.Ordinal)
                && form.Contains("<a class=\"back\" href=\"/manage/hermes\" aria-label=\"Back to Hermes assistants\"", StringComparison.Ordinal)
                && !home.Contains("class=\"back\"", StringComparison.Ordinal) && !(await site.GetAsync("/log", cookie)).Body.Contains("class=\"back\"", StringComparison.Ordinal), "the back arrows");
            Check(form.Contains("API_SERVER_HOST=0.0.0.0", StringComparison.Ordinal) && form.Contains("8642", StringComparison.Ordinal) && form.Contains("name=\"name-0\" type=\"text\" value=\"default\"", StringComparison.Ordinal) && form.Contains("<details class=\"how\"><summary>Set up Hermes yourself", StringComparison.Ordinal)
                && form.Contains("name=\"key-0\" type=\"password\"", StringComparison.Ordinal) && form.Contains("<label for=\"password\">Server password</label>", StringComparison.Ordinal), "the form, with Hermes's default profile to start");

            Dictionary<string, string> Fields(string address, params (string Name, string Key, bool Remove)[] rows)
            {
                var fields = new Dictionary<string, string> { ["form"] = token, ["address"] = address, ["password"] = Password };
                for (var i = 0; i < rows.Length; i++)
                {
                    fields["name-" + i] = rows[i].Name;
                    fields["key-" + i] = rows[i].Key;
                    if (rows[i].Remove) fields["remove-" + i] = "yes";
                }
                return fields;
            }
            var first = Fields("http://hermes.test:8642", ("mltest", "key-one", false), ("", "", false));
            // No sign-in, no token, or a wrong password: nothing is saved.
            Check((await site.PostAsync("/hermes", first)).Response.StatusCode == HttpStatusCode.Forbidden, "without a sign-in");
            Check((await site.PostAsync("/hermes", new Dictionary<string, string>(first) { ["form"] = "forged" }, cookie)).Response.StatusCode == HttpStatusCode.Forbidden, "without the token");
            Check((await site.PostAsync("/hermes", first, cookie, origin: "https://elsewhere.example")).Response.StatusCode == HttpStatusCode.Forbidden, "from another website");
            site.Clock.Now += PairingCodes.LongestWait;
            var (wrong, wrongBody) = await site.PostAsync("/hermes", new Dictionary<string, string>(first) { ["password"] = "not the password" }, cookie);
            Check(wrong.StatusCode == HttpStatusCode.Unauthorized && wrongBody.Contains("That isn&#39;t the server password.", StringComparison.Ordinal) && !wrongBody.Contains("key-one", StringComparison.Ordinal), "a wrong password");
            Check(backend.State.Agents.Count == 0, "nothing saved without the password");
            site.Clock.Now += PairingCodes.LongestWait;
            var (saved, _) = await site.PostAsync("/hermes", first, cookie);
            Check(saved.StatusCode == HttpStatusCode.SeeOther && saved.Headers.Location?.OriginalString == "/manage/hermes?done=hermes_saved", "saved: " + saved.StatusCode);
            Check(backend.State is { Address: "http://hermes.test:8642/" } state && state.Agents.Single() is { Name: "mltest", HasKey: true }, "the address and the profile");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            string card;
            while (!(card = (await site.GetAsync("/manage/hermes", cookie)).Body).Contains("Ready", StringComparison.Ordinal))
            {
                Check(clock.Elapsed < TimeSpan.FromSeconds(4), "the profile checked");
                await Task.Delay(20);
            }
            Check(!card.Contains("http://hermes.test:8642/", StringComparison.Ordinal) && card.Contains(">Mltest<", StringComparison.Ordinal) && !card.Contains("Hermes profile mltest", StringComparison.Ordinal), "the card: the assistant by its name, the address only in the form");
            var (_, again) = await site.GetAsync("/hermes", cookie);
            Check(again.Contains("<div class=\"pn\">mltest</div><input type=\"hidden\" name=\"name-0\" value=\"mltest\">", StringComparison.Ordinal) && again.Contains("placeholder=\"Saved\"", StringComparison.Ordinal)
                && again.Contains("name=\"remove-0\"", StringComparison.Ordinal) && again.Contains("name=\"name-1\" type=\"text\" value=\"\"", StringComparison.Ordinal), "the form again: the saved profile by name, its key only as a placeholder, a blank row");
            Check(again.Contains("name=\"title-0\" type=\"text\" value=\"\"", StringComparison.Ordinal) && again.Contains("placeholder=\"Mltest\"", StringComparison.Ordinal),
                "a blank name, the profile's own as its placeholder");

            // A conversation name of the person's own names the thread; left blank, it goes back to the profile's.
            site.Clock.Now += PairingCodes.LongestWait;
            Check((await site.PostAsync("/hermes", new Dictionary<string, string>(Fields("http://hermes.test:8642", ("mltest", "", false))) { ["title-0"] = "Research & Notes" }, cookie)).Response.StatusCode == HttpStatusCode.SeeOther, "a name given");
            Check(backend.State.Agents.Single() is { Title: "Research & Notes", HasKey: true }, "the name saved, the key kept");
            Check((await site.GetAsync("/manage/hermes", cookie)).Body.Contains("Research &amp; Notes<small>Hermes profile mltest</small>", StringComparison.Ordinal)
                && (await site.GetAsync("/hermes", cookie)).Body.Contains("name=\"title-0\" type=\"text\" value=\"Research &amp; Notes\"", StringComparison.Ordinal), "the card and the form show it");
            site.Clock.Now += PairingCodes.LongestWait;
            Check((await site.PostAsync("/hermes", Fields("http://hermes.test:8642", ("mltest", "", false)), cookie)).Response.StatusCode == HttpStatusCode.SeeOther
                && backend.State.Agents.Single().Title == "Mltest", "a blank name goes back to the profile's");

            // The backend's own sentence comes back, with what was typed but never the key.
            site.Clock.Now += PairingCodes.LongestWait;
            var (refused, refusedBody) = await site.PostAsync("/hermes", Fields("ftp://hermes.test", ("mltest", "typed-secret-key", false)), cookie);
            Check(refused.StatusCode == HttpStatusCode.BadRequest && refusedBody.Contains("Enter the address of Hermes", StringComparison.Ordinal)
                && refusedBody.Contains("value=\"ftp://hermes.test\"", StringComparison.Ordinal) && !refusedBody.Contains("typed-secret-key", StringComparison.Ordinal), "a refused address");
            site.Clock.Now += PairingCodes.LongestWait;
            var (keyless, keylessBody) = await site.PostAsync("/hermes", Fields("http://hermes.test:8642", ("mltest", "", false), ("", "orphan-key", false)), cookie);
            Check(keyless.StatusCode == HttpStatusCode.BadRequest && keylessBody.Contains("Enter a profile name for each API key.", StringComparison.Ordinal) && !keylessBody.Contains("orphan-key", StringComparison.Ordinal), "a key without a name");

            // A blank key keeps the saved one; a second profile joins; a key Hermes refuses needs attention, said in
            // words and on the front page.
            site.Clock.Now += PairingCodes.LongestWait;
            Check((await site.PostAsync("/hermes", Fields("http://hermes.test:8642", ("mltest", "wrong-key", false), ("default", "key-default", false)), cookie)).Response.StatusCode == HttpStatusCode.SeeOther, "two profiles");
            clock.Restart();
            while (!(card = (await site.GetAsync("/manage/hermes", cookie)).Body).Contains("Wrong API key", StringComparison.Ordinal))
            {
                Check(clock.Elapsed < TimeSpan.FromSeconds(4), "the refused key seen");
                await Task.Delay(20);
            }
            (_, home) = await site.GetAsync("/", cookie);
            Check(home.Contains("Hermes rejected an API key", StringComparison.Ordinal) && Regex.IsMatch(home, "id=\"row-hermes\".*?2 assistants.*?Wrong API key", RegexOptions.Singleline), "the front page says so");
            // MESSAGELINK_PAGE_DUMP=<folder> keeps the front page, the card and the form, to look at.
            if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } dump)
            {
                Directory.CreateDirectory(dump);
                File.WriteAllText(Path.Combine(dump, "hermes-home.html"), home);
                File.WriteAllText(Path.Combine(dump, "hermes-card.html"), card);
                File.WriteAllText(Path.Combine(dump, "hermes-form.html"), (await site.GetAsync("/hermes", cookie)).Body);
            }
            site.Clock.Now += PairingCodes.LongestWait;
            Check((await site.PostAsync("/hermes", Fields("http://hermes.test:8642", ("mltest", "key-one", false), ("default", "", true)), cookie)).Response.StatusCode == HttpStatusCode.SeeOther, "removed a profile");
            Check(backend.State.Agents.Select(agent => agent.Name).SequenceEqual(["mltest"]), "the removed profile gone, the other kept");
            site.Clock.Now += PairingCodes.LongestWait;
            // Another address is checked again at once, with the key kept from before.
            var asked = fake.Requests.Count;
            Check((await site.PostAsync("/hermes", Fields("http://hermes.other:8642", ("mltest", "", false)), cookie)).Response.StatusCode == HttpStatusCode.SeeOther, "a blank key");
            clock.Restart();
            while (fake.Requests.Count == asked)
            {
                Check(clock.Elapsed < TimeSpan.FromSeconds(4), "checked again at the new address");
                await Task.Delay(20);
            }
            Check(fake.Requests.Skip(asked).All(seen => seen.Authorization == "Bearer key-one"), "a blank key kept the saved one");

            // No key anywhere: not on a page, not in the server's log, not in Hermes's.
            foreach (var path in new[] { "/", "/manage/hermes", "/hermes" })
            {
                var body = (await site.GetAsync(path, cookie)).Body;
                Check(!body.Contains("key-one", StringComparison.Ordinal) && !body.Contains("key-default", StringComparison.Ordinal) && !body.Contains("wrong-key", StringComparison.Ordinal), "a key on " + path);
            }
            Check(site.Lines.All.Concat(hermesLog.All).All(line => !line.Contains("key-", StringComparison.Ordinal) && !line.Contains("typed-secret", StringComparison.Ordinal)), "a key in a log");
            Check(site.Lines.All.Contains("server page hermes outcome=saved profiles=1") && site.Lines.All.Contains("server page hermes outcome=refused profiles=1"), "the page's own log words");
            // A server without Hermes has none of it.
            await using var plain = await Site.StartAsync(Password);
            var (plainCookie, _) = await SignedInAsync(plain);
            Check(!(await plain.GetAsync("/", plainCookie)).Body.Contains("row-hermes", StringComparison.Ordinal)
                && (await plain.GetAsync("/hermes", plainCookie)).Response.Headers.Location?.OriginalString == "/"
                && (await plain.GetAsync("/manage/hermes", plainCookie)).Response.Headers.Location?.OriginalString == "/", "no Hermes without one");
        }
        finally
        {
            await stop.CancelAsync();
            await backend.CloseAsync();
            try { await running; } catch (OperationCanceledException) { }
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS Hermes on the server's page: its line after Instagram, /?section=hermes, each profile's state in words, a form that needs the token and the password, the backend's own sentence on a refusal, a blank key kept, and no key on a page or in a log");
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerPageChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 10, 13, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // What the page reads of the server: a status, accounts (one named with markup, which must come out as text), and
    // nothing else.
    internal sealed class Admin : IServerAdmin
    {
        // A check's own accounts and what a removal does; without them, the one account below, and a removal is not
        // part of the check.
        public IReadOnlyList<ServerAccount>? Accounts;
        public Func<string, string?, AccountRemoved>? Removal;
        public List<(string Provider, string? Key)> Removed { get; } = [];

        public Task<ServerStatus> StatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ServerStatus("9.9.9", ProtocolVersion.Current, ProtocolVersion.Supported, DateTimeOffset.UnixEpoch, ChromeSandboxWords.Active, "ghcr:google", "0123456789ab"));
        public Task<IReadOnlyList<ServerAccount>> AccountsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Accounts ?? [new(ServerAccountProviders.Instagram, ServerAccountStates.Connected, true, Name: "<b>someone</b>")]);
        public Task<AccountRemoved> RemoveAccountAsync(string provider, string? key, CancellationToken cancellationToken = default)
        {
            Removed.Add((provider, key));
            return Task.FromResult((Removal ?? throw new InvalidOperationException("not_in_test"))(provider, key));
        }
    }

    // A host with the page, over a folder of its own, and a browser for it. StateImportChecks.Protector's sealing,
    // which throws as Windows' data protection can (COMException) while Fail is set.
    private sealed class FailingProtector : MessageLink.Core.Services.IStateProtector
    {
        public volatile bool Fail;
        public Task<byte[]> ProtectAsync(byte[] value) => Fail ? throw new System.Runtime.InteropServices.COMException() : Task.FromResult(value.Reverse().ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.Reverse().ToArray());
    }

    private sealed class Site : IAsyncDisposable
    {
        public string Root { get; }
        public string Keys => Path.Combine(Root, "keys");
        public StateImportChecks.Lines Lines { get; } = new();
        public Clock Clock { get; }
        public NetworkServer Host { get; private set; } = null!;
        public HttpClient Browser { get; private set; } = null!;
        public string Origin => $"https://127.0.0.1:{Host.Port}";
        private readonly bool keepRoot;

        private Site(string root, Clock clock, bool keepRoot) { Root = root; Clock = clock; this.keepRoot = keepRoot; }

        public static async Task<Site> StartAsync(string? password, string? root = null, Clock? clock = null, int perAddress = 2, TailnetBoard? tailnet = null,
            ProtocolServices? services = null, HttpMessageHandler? google = null, ServerPageBackups? backups = null, Func<string?, bool>? onceSignIn = null, bool desktopTrust = false,
            Func<string, bool>? desktopSignIn = null, Admin? admin = null, TimeSpan? passwordGrace = null, MessageLink.Core.Services.IHermesAccount? hermes = null,
            Func<string, string?, Func<bool>, Task<MessageLink.App.Services.NativeAuthenticationStart>>? desktopAccountSignIn = null,
            Func<ServerPageParts, ServerPageParts>? parts = null)
        {
            var site = new Site(root ?? Path.Combine(Path.GetTempPath(), "messages-page-" + Guid.NewGuid().ToString("N")), clock ?? new Clock(), root is not null);
            Directory.CreateDirectory(site.Root);
            var logs = new ServerLogFiles(new Dictionary<string, string> { [ServerLogNames.Server] = Path.Combine(site.Root, "server.log") });
            site.Host = await NetworkServer.StartAsync((services ?? new ProtocolServices()) with { Admin = admin ?? new Admin(), Logs = logs }, new OperationJournal(), "9.9.9",
                new NetworkServerOptions(Path.Combine(site.Root, "data"), new TestKit.XorProtector(), site.Lines.Add)
                {
                    BindAddress = "127.0.0.1", Port = 0, KeysFolder = site.Keys, PagePassword = password, PasswordGrace = passwordGrace ?? TimeSpan.Zero, Time = site.Clock, MaxPendingPerAddress = perAddress, Tailnet = tailnet,
                    // The notifications card only where a check asks for it, with Google stood in for.
                    PushFolder = google is null ? null : Path.Combine(site.Keys, "push"), PushHandler = google,
                    Backups = backups, OnceSignIn = onceSignIn, DesktopTrust = desktopTrust, DesktopSignIn = desktopSignIn, DesktopAccountSignIn = desktopAccountSignIn, Hermes = hermes, PageParts = parts,
                });
            var pin = site.Host.Fingerprint;
            site.Browser = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false,
                SslOptions = { RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null && NetworkEndpoint.Fingerprint(certificate) == pin },
            }) { BaseAddress = new Uri($"https://127.0.0.1:{site.Host.Port}") };
            return site;
        }

        // A second browser on another address of this machine (127.0.0.2), so a source of its own to the pacing.
        public HttpClient From(string local)
        {
            var pin = Host.Fingerprint;
            return new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false,
                SslOptions = { RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null && NetworkEndpoint.Fingerprint(certificate) == pin },
                ConnectCallback = async (context, cancellationToken) =>
                {
                    var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                    socket.Bind(new IPEndPoint(IPAddress.Parse(local), 0));
                    await socket.ConnectAsync(context.DnsEndPoint, cancellationToken);
                    return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                },
            }) { BaseAddress = Browser.BaseAddress };
        }

        public async Task<(HttpResponseMessage Response, string Body)> GetAsync(string path, string? cookie = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            var response = await Browser.SendAsync(request);
            return (response, await response.Content.ReadAsStringAsync());
        }

        public async Task<(HttpResponseMessage Response, string Body)> PostAsync(string path, IDictionary<string, string> fields, string? cookie = null, string? origin = "", string? body = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = body is null ? new FormUrlEncodedContent(fields) : new StringContent(body, Encoding.ASCII, "application/x-www-form-urlencoded"),
            };
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            if (origin is not null) request.Headers.Add("Origin", origin.Length == 0 ? Origin : origin);
            var response = await Browser.SendAsync(request);
            return (response, await response.Content.ReadAsStringAsync());
        }

        // A form with files, as the notifications form sends it.
        public async Task<(HttpResponseMessage Response, string Body)> PostFilesAsync(string path, IDictionary<string, string> fields, IDictionary<string, string> files, string cookie)
        {
            using var content = new MultipartFormDataContent();
            foreach (var (name, value) in fields) content.Add(new StringContent(value), name);
            foreach (var (name, text) in files) content.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(text)) { Headers = { ContentType = new("application/json") } }, name, name + ".json");
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
            request.Headers.Add("Cookie", cookie);
            request.Headers.Add("Origin", Origin);
            var response = await Browser.SendAsync(request);
            return (response, await response.Content.ReadAsStringAsync());
        }

        public async ValueTask DisposeAsync()
        {
            Browser.Dispose();
            await Host.DisposeAsync();
            if (!keepRoot) try { Directory.Delete(Root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<bool> Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); return false; }
        catch (T) { return true; }
    }

    private static string? CookieOf(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) && values.FirstOrDefault(value => value.StartsWith(ServerPage.CookieName + "=", StringComparison.Ordinal)) is { } set
            ? set[..set.IndexOf(';')] : null;

    private static string TokenOf(string html) => Regex.Match(html, "name=\"form\" value=\"([^\"]+)\"").Groups[1].Value;

    // Signed in as the server's owner: the cookie and the form token the page carries.
    private static async Task<(string Cookie, string Token)> SignedInAsync(Site site)
    {
        site.Clock.Now += PairingCodes.LongestWait;
        var (response, _) = await site.PostAsync("/login", new Dictionary<string, string> { ["password"] = Password });
        var cookie = CookieOf(response) ?? throw new Exception("No cookie: " + response.StatusCode);
        var (_, home) = await site.GetAsync("/", cookie);
        return (cookie, TokenOf(home));
    }

    // Each path of the page: what the door serves, the methods each takes, how large a signed-in browser's form may be,
    // whether the part it needs can be absent, and the entry it lights. A path added, dropped or changed fails here
    // first.
    private static readonly (string Path, ServerPage.Verbs Verbs, ServerPage.Stage Stage, int Body, bool Optional, string Place)[] RoutesBefore = BuildRoutesBefore();

    private static (string, ServerPage.Verbs, ServerPage.Stage, int, bool, string)[] BuildRoutesBefore()
    {
        const ServerPage.Verbs G = ServerPage.Verbs.Get, P = ServerPage.Verbs.Post, B = ServerPage.Verbs.Both;
        const ServerPage.Stage In = ServerPage.Stage.SignedIn, Open = ServerPage.Stage.Open, Asset = ServerPage.Stage.Asset;
        const int Form = ServerPage.MaxBody, Backup = 8 * 1024, Hermes = 32 * 1024;
        const string H = "/manage/hermes", F = "/manage/hermes/files";
        return
        [
            ("/", G, In, Form, false, "/"), ("/login", B, Open, Form, false, "/"), ("/logout", P, In, Form, false, "/"), ("/pair", B, In, Form, false, "/"),
            ("/devices/details", G, In, Form, false, "/"), ("/devices/remove", B, In, Form, false, "/"), ("/devices/rename", B, In, Form, false, "/"),
            ("/accounts/remove", B, In, Form, false, "/"), ("/mirror", P, In, Form, false, "/manage/sync"), ("/theme", P, In, Form, false, "/"),
            ("/logo.png", G, Asset, Form, false, "/"), ("/page-pictures.png", G, Asset, Form, false, "/"), ("/page-font.woff2", G, Asset, Form, false, "/"),
            ("/log", G, In, Form, false, "/log"), ("/log/tail", G, In, Form, false, "/"),
            ("/joins/watch", G, In, Form, false, "/"), ("/joins/review", G, In, Form, false, "/"), ("/joins/approve", B, In, Form, false, "/"),
            ("/joins/deny", P, In, Form, false, "/"), ("/joins/pause", P, In, Form, false, "/"),
            ("/push", B, In, ServerPage.MaxUpload, true, "/manage/notifications"), ("/push/test", P, In, Form, true, "/manage/notifications"),
            ("/manage/notifications", G, In, Form, false, "/manage/notifications"), ("/manage/tailscale", G, In, Form, false, "/manage/tailscale"),
            ("/manage/tailscale/about", G, In, Form, false, "/manage/tailscale"), ("/manage/backups", G, In, Form, false, "/manage/backups"),
            ("/manage/storage", G, In, Form, false, "/manage/storage"), ("/manage/sync", G, In, Form, false, "/manage/sync"), ("/manage/hermes", G, In, Form, false, "/manage/hermes"),
            ("/manage/hermes/files", G, In, Form, false, "/manage/hermes/files"),
            ("/backups", B, In, Backup, true, "/manage/backups"), ("/backups/password", B, In, Backup, true, "/manage/backups"),
            ("/backups/location", G, In, Form, true, "/manage/backups"), ("/backups/connect", B, In, Backup, true, "/manage/backups"),
            ("/backups/browse", B, In, Backup, true, "/manage/backups"), ("/backups/share", B, In, Backup, true, "/manage/backups"), ("/restore", B, In, Backup, true, "/manage/backups"),
            ("/restore/review", B, In, Backup, true, "/manage/backups"), ("/reset", B, In, Backup, true, "/"),
            ("/setup", B, Open, Form, false, "/"), ("/setup/password", B, Open, Form, false, "/"), ("/welcome", B, In, Form, false, "/"), ("/welcome/no-phone", B, In, Form, false, "/"), ("/phone", B, In, Form, false, "/"),
            ("/checklist/hide", B, In, Form, false, "/"), ("/checklist/show", B, In, Form, false, "/"),
            ("/tailnet/signout", B, In, Form, false, "/manage/tailscale"), ("/tailnet/oauth", B, In, Form, false, "/manage/tailscale"),
            ("/tailnet/oauth/remove", B, In, Form, false, "/manage/tailscale"), ("/tailnet/fix", B, In, Form, false, "/manage/tailscale"), ("/tailnet/turn", B, In, Form, false, "/manage/tailscale"),
            ("/signin/desktop", B, In, Form, false, "/"), ("/sign-in", B, In, Form, false, "/"),
            // Hermes's steps and forms light Assistants, and its files' pages Files; a delete of several carries an id
            // each.
            ("/hermes", B, In, Hermes, true, H), ("/hermes/reports", B, In, Hermes, true, H), ("/hermes/reports/off", P, In, Hermes, true, H),
            ("/hermes/reports/code", B, In, Hermes, true, H), ("/hermes/reports/setup", G, In, Hermes, true, H), ("/hermes/ml-report.zip", G, In, Hermes, true, H),
            ("/hermes/plugin.zip", G, In, Hermes, true, H), ("/hermes/add", B, In, Hermes, true, H), ("/hermes/add/setup", B, In, Hermes, true, H),
            ("/hermes/stop", P, In, Form, true, H), ("/hermes/connect", G, In, Form, true, H),
            ("/hermes/files/download", G, In, Form, true, F), ("/hermes/files/delete", B, In, 1024 * 1024, true, F), ("/hermes/files/limit", B, In, Form, true, F),
        ];
    }

    // The sections' routes: their facts are the ones above, the door serves those paths and nothing else, every method
    // a route takes reaches that route, and every other is answered 405 without reaching it.
    private static async Task RoutesAsync()
    {
        var declared = ServerPage.RouteFacts.OrderBy(route => route.Path, StringComparer.Ordinal).ToArray();
        var before = RoutesBefore.OrderBy(route => route.Path, StringComparer.Ordinal).ToArray();
        var differ = declared.Select(r => r.ToString()).Except(before.Select(r => r.ToString())).Concat(before.Select(r => r.ToString()).Except(declared.Select(r => r.ToString())));
        Check(declared.SequenceEqual(before), "routes changed: " + string.Join("; ", differ));
        foreach (var route in before) Check(ServerPage.Serves(route.Path), route.Path + " is not served");
        foreach (var other in new[] { null, "", "/x", "/manage", "/manage/", "/hermes/", "/Login", "/setup/", "/log/", "/page/sign-in", "/v1/reports", "/v1/socket", "/joins" })
            Check(!ServerPage.Serves(other), (other ?? "null") + " is served");

        var reached = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var site = await Site.StartAsync(Password, parts: parts => parts with { Answering = reached.Enqueue });
        Check((await site.GetAsync("/x")).Response.StatusCode == HttpStatusCode.NotFound, "a path no section declares is the door's 404");
        var (cookie, token) = await SignedInAsync(site);
        async Task<HttpStatusCode> Send(string path, bool get)
        {
            reached.Clear();
            var (response, _) = get ? await site.GetAsync(path, cookie) : await site.PostAsync(path, new Dictionary<string, string> { ["form"] = token }, cookie);
            return response.StatusCode;
        }
        // Signing out ends the sign-in the rest use, so it goes last.
        foreach (var route in before.OrderBy(route => route.Path == "/logout"))
            foreach (var get in new[] { true, false })
            {
                var takes = (route.Verbs & (get ? ServerPage.Verbs.Get : ServerPage.Verbs.Post)) != 0;
                var status = await Send(route.Path, get);
                var what = $"{(get ? "GET" : "POST")} {route.Path}";
                if (takes) Check(reached.SequenceEqual([route.Path]), what + " reached " + string.Join(",", reached) + " " + status);
                else Check(status == HttpStatusCode.MethodNotAllowed && reached.IsEmpty, what + " was taken: " + status);
            }
        Console.WriteLine($"PASS The server page's {before.Length} paths are declared once by their sections, with the methods, form sizes and entries they had; the door serves those and nothing else, each method a path takes reaches it and any other is 405");
    }

    // Without a password, or with one too short, there is no page: the door is as it was, 404 for everything but the
    // socket, said once in the log.
    private static async Task OffAsync()
    {
        await using (var off = await Site.StartAsync(null))
        {
            Check((await off.GetAsync("/")).Response.StatusCode == HttpStatusCode.NotFound && (await off.GetAsync("/login")).Response.StatusCode == HttpStatusCode.NotFound);
            Check(off.Lines.All.Contains("server page off reason=no_password"));
        }
        await using (var shortOne = await Site.StartAsync("too-short"))
        {
            Check((await shortOne.GetAsync("/login")).Response.StatusCode == HttpStatusCode.NotFound && shortOne.Lines.All.Contains($"server page off reason=short_password minimum={ServerPage.MinimumPassword}"));
            Check(!File.Exists(Path.Combine(shortOne.Keys, ServerPage.KeyFile)), "a page that is off made a key");
        }
        // Too long for a form, or a password Unraid would change between its editor and the container (it collapses
        // runs of white space, decodes &-codes and may trim the ends): the page is off and says why, rather than on
        // with a password nobody can type.
        await using (var longOne = await Site.StartAsync(new string('x', ServerPage.MaximumPasswordBytes + 1)))
            Check((await longOne.GetAsync("/login")).Response.StatusCode == HttpStatusCode.NotFound && longOne.Lines.All.Contains($"server page off reason=long_password maximum={ServerPage.MaximumPasswordBytes}"));
        await using (var changing = await Site.StartAsync("correct  horse battery"))
            Check((await changing.GetAsync("/login")).Response.StatusCode == HttpStatusCode.NotFound && changing.Lines.All.Contains("server page off reason=changed_by_unraid"));
        foreach (var unstable in new[] { " leading space password", "trailing space password ", "tab\tin the password", "ampersand &amp; code here", "numeric &#233; code here", "hex &#x41; code here" })
            Check(ServerPage.UnraidWouldChange(unstable), $"\"{unstable}\" was taken");
        foreach (var stable in new[] { "correct horse battery", "a & b & c are fine", "semicolons; & ampersands", "café with accents ok" })
            Check(!ServerPage.UnraidWouldChange(stable), $"\"{stable}\" was refused");
        Console.WriteLine("PASS The server's page is off without a password or with one under 12 characters: every path but the socket stays 404, and the log says why");
    }

    private static async Task SignInAsync()
    {
        await using var site = await Site.StartAsync(Password);
        Check(site.Lines.All.Contains("server page on") && new FileInfo(Path.Combine(site.Keys, ServerPage.KeyFile)).Length == 32);
        // Not signed in: the page asks for it, and every answer is uncached, unframed, script-free and closes its
        // connection.
        var (home, _) = await site.GetAsync("/");
        Check(home.StatusCode == HttpStatusCode.SeeOther && home.Headers.Location?.OriginalString == "/login", home.StatusCode.ToString());
        Check(home.Headers.ConnectionClose == true && home.Headers.CacheControl?.NoStore == true && home.Headers.GetValues("X-Frame-Options").Single() == "DENY"
            && home.Headers.GetValues("Content-Security-Policy").Single().Contains("default-src 'none'", StringComparison.Ordinal), "an answer is cached, framed, scripted or keeps its connection");
        // same-origin, never no-referrer: under no-referrer a browser posts the page's forms with Origin: null, which
        // the page then refuses as another site's.
        Check(home.Headers.GetValues("Referrer-Policy").Single() == "same-origin", "the page's own forms would come with Origin: null");
        var (login, loginBody) = await site.GetAsync("/login");
        Check(login.StatusCode == HttpStatusCode.OK && loginBody.Contains("type=\"password\"", StringComparison.Ordinal) && !loginBody.Contains("<script", StringComparison.OrdinalIgnoreCase));
        // A form from another page, or with no origin, is refused before it is looked at; so is one larger than a form.
        Check((await site.PostAsync("/login", new Dictionary<string, string> { ["password"] = Password }, origin: "https://evil.example")).Response.StatusCode == HttpStatusCode.Forbidden);
        Check((await site.PostAsync("/login", new Dictionary<string, string> { ["password"] = Password }, origin: null)).Response.StatusCode == HttpStatusCode.Forbidden);
        Check((await site.PostAsync("/login", new Dictionary<string, string>(), body: "password=" + new string('x', ServerPage.MaxBody))).Response.StatusCode == HttpStatusCode.BadRequest);
        // A wrong password says so; a try straight after it is not looked at, even with the right one; after the wait
        // the right one signs in.
        var (wrong, wrongBody) = await site.PostAsync("/login", new Dictionary<string, string> { ["password"] = "not the password" });
        Check(wrong.StatusCode == HttpStatusCode.Unauthorized && wrongBody.Contains("the server password.", StringComparison.Ordinal) && CookieOf(wrong) is null);
        var (paced, _) = await site.PostAsync("/login", new Dictionary<string, string> { ["password"] = Password });
        Check(paced.StatusCode == HttpStatusCode.TooManyRequests && CookieOf(paced) is null, "a try during the wait was looked at: " + paced.StatusCode);
        // A source that keeps guessing waits longer each time, as a pairing code's does.
        for (var i = 0; i < PairingCodes.FreeWrong + 2; i++)
        {
            site.Clock.Now += PairingCodes.LongestWait;
            await site.PostAsync("/login", new Dictionary<string, string> { ["password"] = "guess " + i });
        }
        site.Clock.Now += TimeSpan.FromSeconds(2);
        Check((await site.PostAsync("/login", new Dictionary<string, string> { ["password"] = Password })).Response.StatusCode == HttpStatusCode.TooManyRequests, "repeated guesses were not slowed");
        site.Clock.Now += PairingCodes.LongestWait;
        var (signed, _) = await site.PostAsync("/login", new Dictionary<string, string> { ["password"] = Password });
        var setCookie = signed.Headers.GetValues("Set-Cookie").Single();
        Check(signed.StatusCode == HttpStatusCode.SeeOther && signed.Headers.Location?.OriginalString == "/" && setCookie.Contains("httponly", StringComparison.OrdinalIgnoreCase)
            && setCookie.Contains("secure", StringComparison.OrdinalIgnoreCase) && setCookie.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase), setCookie);
        var cookie = CookieOf(signed)!;
        Check((await site.GetAsync("/", cookie)).Response.StatusCode == HttpStatusCode.OK && (await site.GetAsync("/login", cookie)).Response.StatusCode == HttpStatusCode.SeeOther);
        // A cookie that ends further off than a sign-in lasts (the clock stepped back since, or a longer lifetime then)
        // is no sign-in.
        site.Clock.Now -= TimeSpan.FromDays(1);
        Check((await site.GetAsync("/", cookie)).Response.StatusCode == HttpStatusCode.SeeOther, "a cookie ending beyond its lifetime was taken");
        site.Clock.Now += TimeSpan.FromDays(1);
        // A cookie that was changed, or one past its lifetime, is no sign-in.
        var changed = cookie[..^2] + (cookie[^2] == 'A' ? "B" : "A") + cookie[^1];
        Check((await site.GetAsync("/", changed)).Response.StatusCode == HttpStatusCode.SeeOther, "a changed cookie was taken");
        site.Clock.Now += ServerPage.SessionLifetime + TimeSpan.FromMinutes(1);
        Check((await site.GetAsync("/", cookie)).Response.StatusCode == HttpStatusCode.SeeOther, "a sign-in outlived its lifetime");
        // Nothing logged holds the password or a cookie; what is logged is fixed words.
        Check(!site.Lines.All.Any(line => line.Contains(Password, StringComparison.Ordinal) || line.Contains(cookie[(ServerPage.CookieName.Length + 1)..], StringComparison.Ordinal)), "a secret reached the log");
        Check(site.Lines.All.Contains("server page password outcome=wrong purpose=sign_in") && site.Lines.All.Contains("server page password outcome=paced purpose=sign_in")
            && site.Lines.All.Contains("server page sign_in outcome=signed_in"));
        Console.WriteLine("PASS Signing in to the server's page: only from its own origin, a wrong password said and paced (a try during the wait is not looked at, and guesses wait longer each time), a cookie that is HttpOnly, Secure and SameSite=Strict, refused when changed or past its lifetime, and nothing secret logged");
    }

    // Tries sent together are one try (the rest are told to wait, whatever they hold), and guessing cannot fill the
    // log: wrong and paced tries are logged the first time and then one in a hundred. Room for them all in the door
    // here, which the real server's two per address would not give.
    private static async Task TogetherAsync()
    {
        await using var site = await Site.StartAsync(Password, perAddress: 8);
        site.Clock.Now += PairingCodes.LongestWait;
        var together = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => site.PostAsync("/login", new Dictionary<string, string> { ["password"] = "sent together" })));
        Check(together.Count(answer => answer.Response.StatusCode == HttpStatusCode.Unauthorized) == 1 && together.Count(answer => answer.Response.StatusCode == HttpStatusCode.TooManyRequests) == 5,
            "tries sent together were looked at: " + string.Join(",", together.Select(answer => (int)answer.Response.StatusCode)));
        // Every source waits a moment after any try: a second address cannot try straight after the first, even with
        // the right password.
        site.Clock.Now += PairingCodes.LongestWait;
        await site.PostAsync("/login", new Dictionary<string, string> { ["password"] = "from the first address" });
        using (var second = site.From("127.0.0.2"))
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/login") { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["password"] = Password }) })
        {
            request.Headers.Add("Origin", site.Origin);
            var straightAfter = await second.SendAsync(request);
            Check(straightAfter.StatusCode == HttpStatusCode.TooManyRequests, "another address tried straight after a wrong try: " + straightAfter.StatusCode);
        }
        for (var i = 0; i < 120; i++) await site.PostAsync("/login", new Dictionary<string, string> { ["password"] = "guess" });
        Check(site.Lines.Count("^server page password outcome=paced purpose=sign_in") == 2 && site.Lines.All.Contains("server page password outcome=paced purpose=sign_in count=100"),
            "paced tries were not sampled: " + site.Lines.Count("^server page password outcome=paced"));
        // The page is for the home network: an address anywhere else is never served it, should the port ever be
        // reachable from outside.
        foreach (var (address, home) in new (string, bool)[] { ("127.0.0.1", true), ("192.168.1.20", true), ("10.0.0.5", true), ("172.20.1.1", true), ("172.32.0.1", false),
            ("169.254.3.4", true), ("100.101.102.103", false), ("100.128.0.1", false), ("8.8.8.8", false), ("::1", true), ("fd12:3456::1", true), ("fe80::1", true),
            ("2001:db8::1", false), ("::ffff:192.168.1.20", true), ("::ffff:8.8.8.8", false) })
            Check(ServerPage.FromHome(IPAddress.Parse(address)) == home, $"{address} was {(home ? "refused" : "served")}");
        Console.WriteLine("PASS Password tries sent together are one try and the rest wait; wrong and paced tries are logged the first time and then one in a hundred; and the page is served to home and private-network addresses only");
        Check(!ServerPage.FromHome(IPAddress.Parse("172.17.0.1"), [IPAddress.Parse("172.17.0.1")])
            && !ServerPage.FromHome(IPAddress.Parse("::ffff:172.17.0.1"), [IPAddress.Parse("172.17.0.1")])
            && ServerPage.FromHome(IPAddress.Parse("192.168.1.20"), [IPAddress.Parse("172.17.0.1")]));
    }

    // Accounts leave on the page: only what the server lists, asked about first, with the password itself, one of two
    // Voice accounts by name, and each refusal in words.
    private static async Task AccountsAsync()
    {
        var admin = new Admin
        {
            Accounts =
            [
                new(ServerAccountProviders.GoogleMessages, ServerAccountStates.Connected, false),
                new(ServerAccountProviders.Messenger, ServerAccountStates.Connected, true),
                new(ServerAccountProviders.Instagram, ServerAccountStates.Saved, true, Name: "<b>held</b>"),
                new(ServerAccountProviders.GoogleVoice, ServerAccountStates.Connected, true, "key/one", "First & number"),
                new(ServerAccountProviders.GoogleVoice, ServerAccountStates.Saved, true, "key-two", "Second number"),
            ],
        };
        admin.Removal = (_, _) => new AccountRemoved(true);
        await using var site = await Site.StartAsync(Password, admin: admin);
        var (cookie, token) = await SignedInAsync(site);
        // A line's menu is in the line, closed; a link naming the line opens it; only a name the server lists opens
        // anything.
        async Task<string> Opened(string id) => (await site.GetAsync("/?open=" + Uri.EscapeDataString(id), cookie)).Body;
        var (_, home) = await site.GetAsync("/", cookie);
        Check(!home.Contains("<details class=\"menu\" open>", StringComparison.Ordinal) && home.Contains("<summary aria-label=\"Manage Messenger", StringComparison.Ordinal) && !home.Contains("?open=", StringComparison.Ordinal)
            && (await Opened("messenger")).Contains("<details class=\"menu\" open>", StringComparison.Ordinal), "a line's menu starts open, is missing, or a link names the line");
        Check((await Opened("messenger")).Contains("href=\"/accounts/remove?id=messenger\"", StringComparison.Ordinal) && (await Opened("instagram")).Contains("href=\"/accounts/remove?id=instagram\"", StringComparison.Ordinal)
            && (await Opened("google-voice:key/one")).Contains("href=\"/accounts/remove?id=google-voice%3Akey%2Fone\"", StringComparison.Ordinal) && (await Opened("google-voice:key-two")).Contains("href=\"/accounts/remove?id=google-voice%3Akey-two\"", StringComparison.Ordinal),
            "an account that can go has no Remove");
        var googleLine = await Opened("google-messages");
        Check(!googleLine.Contains("/accounts/remove?id=google-messages", StringComparison.Ordinal) && googleLine.Contains("unpair the server on your phone", StringComparison.Ordinal) && !home.Contains("Manage server", StringComparison.Ordinal),
            "Google Messages is offered a Remove, or the page still sends a person to the PC");
        Check((await Opened("google-voice:key/one")).Contains("aria-label=\"Remove Google Voice (First &amp; number)\"", StringComparison.Ordinal), "a Voice account's Remove doesn't say which");
        Check(!(await Opened("<script>")).Contains("&lt;script", StringComparison.Ordinal) && (await Opened("nothing")).Contains("content=\"30;url=/\"", StringComparison.Ordinal), "a name the server doesn't list was taken");
        Check((await Opened("messenger")).Contains("content=\"30;url=/?open=messenger\"", StringComparison.Ordinal), "the reload closes an open line");
        // A link to a service with two accounts lands on the first of them, and opens neither: which one is the
        // person's to say.
        var toVoice = await Opened(ServerAccountProviders.GoogleVoice);
        Check(toVoice.Contains("id=\"row-google-voice\"", StringComparison.Ordinal) && toVoice.IndexOf("id=\"row-google-voice\"", StringComparison.Ordinal) < toVoice.IndexOf("First &amp; number", StringComparison.Ordinal) && !toVoice.Contains("<details class=\"menu\" open>", StringComparison.Ordinal), "a link to Voice lands nowhere, or opens one of two");

        // Until a conversation has loaded, the line under a name says what kind of account it is.
        Check(home.Contains("Messenger<small>Facebook account</small>", StringComparison.Ordinal), "an account with no name has no line under it");

        // Google Messages says why its link to the phone is down, amber, in the words Settings and the phone link status
        // use; connected, it says so plainly.
        var listed = admin.Accounts;
        foreach (var (link, word) in new[] { (MessageLink.Core.Services.GoogleLink.PhoneUnavailable, "Phone unavailable"), (MessageLink.Core.Services.GoogleLink.Renewing, "Renewing Google sign-in…"),
            (MessageLink.Core.Services.GoogleLink.SignInNeedsRenewing, "Google sign-in needs renewing"), (MessageLink.Core.Services.GoogleLink.NotPaired, "Not paired") })
        {
            admin.Accounts = [ServerAccount.Of(ServerAccountProviders.GoogleMessages, MessageLink.Core.Services.AccountHealth.OfGoogle(link), false)];
            var page = (await site.GetAsync("/", cookie)).Body;
            Check(page.Contains("<span class=\"v warn\"><i class=\"dot wait\"></i>" + WebUtility.HtmlEncode(word) + "</span>", StringComparison.Ordinal),
                $"Google Messages' row did not say {word}, amber");
            // A pairing the phone removed is not called a paired phone.
            Check(page.Contains(link == MessageLink.Core.Services.GoogleLink.NotPaired ? "Google Messages<small>Phone</small>" : "Google Messages<small>Paired phone</small>", StringComparison.Ordinal),
                $"Google Messages' unnamed row was misnamed beside {word}");
        }
        admin.Accounts = [ServerAccount.Of(ServerAccountProviders.GoogleMessages, MessageLink.Core.Services.AccountHealth.Connected, false)];
        Check((await site.GetAsync("/", cookie)).Body.Contains("<span class=\"v\">Connected</span>", StringComparison.Ordinal), "a connected Google Messages was not said plainly");
        admin.Accounts = listed;

        // Asked about first, naming which of the two; nothing goes without the password.
        var (ask, askBody) = await site.GetAsync("/accounts/remove?id=google-voice%3Akey%2Fone", cookie);
        Check(ask.StatusCode == HttpStatusCode.OK && askBody.Contains("Remove Google Voice (First &amp; number) from the server?", StringComparison.Ordinal) && askBody.Contains("type=\"password\"", StringComparison.Ordinal) && admin.Removed.Count == 0,
            "the removal did not ask first, by name");
        Check((await site.PostAsync("/accounts/remove", new Dictionary<string, string> { ["id"] = "messenger", ["password"] = Password }, cookie)).Response.StatusCode == HttpStatusCode.Forbidden && admin.Removed.Count == 0, "a form without its token removed an account");
        var (noPassword, _) = await site.PostAsync("/accounts/remove", new Dictionary<string, string> { ["form"] = token, ["id"] = "messenger" }, cookie);
        Check(noPassword.StatusCode == HttpStatusCode.Unauthorized && admin.Removed.Count == 0, "an account was removed without the password");
        site.Clock.Now += PairingCodes.LongestWait;
        var (wrong, _) = await site.PostAsync("/accounts/remove", new Dictionary<string, string> { ["form"] = token, ["id"] = "messenger", ["password"] = "not the password" }, cookie);
        Check(wrong.StatusCode == HttpStatusCode.Unauthorized && admin.Removed.Count == 0, "an account was removed with a wrong password");
        site.Clock.Now += PairingCodes.LongestWait;

        // Done with the password: the one named, with its key, once.
        var (gone, _) = await site.PostAsync("/accounts/remove", new Dictionary<string, string> { ["form"] = token, ["id"] = "google-voice:key/one", ["password"] = Password }, cookie);
        Check(gone.StatusCode == HttpStatusCode.SeeOther && gone.Headers.Location?.OriginalString == "/?done=account_removed" && admin.Removed.Single() == (ServerAccountProviders.GoogleVoice, "key/one"), "the named account did not go");
        Check((await site.GetAsync("/?done=account_removed", cookie)).Body.Contains("The account was removed from the server.", StringComparison.Ordinal));

        // Messenger's new device is said; on a Windows server, which keeps the device, it isn't (below).
        Check((await site.GetAsync("/accounts/remove?id=messenger", cookie)).Body.Contains("the server would join as a new device", StringComparison.Ordinal), "Messenger's new device was not said");

        // Only what the server lists, whatever the link says; Google Messages never reaches the port.
        var count = admin.Removed.Count;
        var (unknown, _) = await site.GetAsync("/accounts/remove?id=nothing", cookie);
        Check(unknown.StatusCode == HttpStatusCode.SeeOther && unknown.Headers.Location?.OriginalString == "/?done=account_gone", "an account the server doesn't list was asked about");
        var (google, _) = await site.GetAsync("/accounts/remove?id=google-messages", cookie);
        Check(google.StatusCode == HttpStatusCode.SeeOther && google.Headers.Location?.OriginalString == "/?done=account_unpair", "Google Messages was offered a removal");
        var (googlePost, _) = await site.PostAsync("/accounts/remove", new Dictionary<string, string> { ["form"] = token, ["id"] = "google-messages", ["password"] = Password }, cookie);
        Check(googlePost.StatusCode == HttpStatusCode.SeeOther && googlePost.Headers.Location?.OriginalString == "/?done=account_unpair" && admin.Removed.Count == count, "Google Messages reached the port");

        // The refusals a server can give: nothing there any more, and a failure that leaves it unknown, never tried
        // again.
        async Task<HttpResponseMessage> RemoveMessenger()
        {
            site.Clock.Now += PairingCodes.LongestWait;
            return (await site.PostAsync("/accounts/remove", new Dictionary<string, string> { ["form"] = token, ["id"] = "messenger", ["password"] = Password }, cookie)).Response;
        }
        admin.Removal = (_, _) => new AccountRemoved(false);
        Check((await RemoveMessenger()).Headers.Location?.OriginalString == "/?done=account_gone", "nothing removed was said as removed");
        count = admin.Removed.Count;
        admin.Removal = (_, _) => throw new IOException("private detail");
        var failed = await RemoveMessenger();
        Check(failed.StatusCode == HttpStatusCode.InternalServerError && !(await failed.Content.ReadAsStringAsync()).Contains("private detail", StringComparison.Ordinal) && admin.Removed.Count == count + 1
            && site.Lines.All.Contains("server page account remove failed provider=messenger type=IOException"), "a failed removal was not said, or was tried again");

        // The Windows server keeps Messenger's device, so a new sign-in there is no new device.
        var windowsAdmin = new Admin { Accounts = [new(ServerAccountProviders.Messenger, ServerAccountStates.Connected, true)] };
        await using var windows = await Site.StartAsync(Password, desktopSignIn: _ => true, admin: windowsAdmin);
        var (windowsCookie, _) = await SignedInAsync(windows);
        var windowsAsk = (await windows.GetAsync("/accounts/remove?id=messenger", windowsCookie)).Body;
        Check(windowsAsk.Contains("Remove Messenger from the server?", StringComparison.Ordinal) && !windowsAsk.Contains("new device", StringComparison.Ordinal), "the Windows server was said to join as a new device");
        Console.WriteLine("PASS The server's page removes an account: only one the server lists, asked about first by name, with the password itself, Google Messages refused in words, and a failure said and never tried again");
    }

    private static async Task RenameAsync()
    {
        await using var site = await Site.StartAsync(Password);
        var (cookie, token) = await SignedInAsync(site);
        var (id, _) = (await site.Host.Devices.AddAsync("Office PC"))!.Value;
        Check((await site.GetAsync("/?open=" + id, cookie)).Body.Contains($"href=\"/devices/rename?id={id}\"", StringComparison.Ordinal), "a device has no Rename");
        var (ask, askBody) = await site.GetAsync("/devices/rename?id=" + id, cookie);
        Check(ask.StatusCode == HttpStatusCode.OK && askBody.Contains("value=\"Office PC\"", StringComparison.Ordinal), "the form doesn't start from the device's name");
        Check((await site.PostAsync("/devices/rename", new Dictionary<string, string> { ["id"] = id, ["name"] = "Taken" }, cookie)).Response.StatusCode == HttpStatusCode.Forbidden, "a form without its token renamed a device");
        var (empty, _) = await site.PostAsync("/devices/rename", new Dictionary<string, string> { ["form"] = token, ["id"] = id, ["name"] = "  " }, cookie);
        Check(empty.StatusCode == HttpStatusCode.BadRequest && site.Host.Devices.List(null).Single().Name == "Office PC", "an empty name was taken");
        var (renamed, _) = await site.PostAsync("/devices/rename", new Dictionary<string, string> { ["form"] = token, ["id"] = id, ["name"] = "<i>Study</i>" }, cookie);
        Check(renamed.StatusCode == HttpStatusCode.SeeOther && renamed.Headers.Location?.OriginalString == "/?done=renamed" && site.Host.Devices.List(null).Single().Name == "<i>Study</i>", "the device was not renamed");
        var home = (await site.GetAsync("/?done=renamed", cookie)).Body;
        Check(home.Contains("The device was renamed.", StringComparison.Ordinal) && home.Contains("&lt;i&gt;Study&lt;/i&gt;", StringComparison.Ordinal) && !home.Contains("<i>Study", StringComparison.Ordinal), "a new name was not shown as text");
        var (unknown, _) = await site.GetAsync("/devices/rename?id=nothing", cookie);
        Check(unknown.Headers.Location?.OriginalString == "/?done=gone", "a device the server doesn't list was asked about");
        Console.WriteLine("PASS The server's page renames a device with its form's token, refuses an empty name, and shows the new name as text");
    }

    // What a device runs, as its hello said, under its name and on its own screen with where it last connected from;
    // the device's words shown as text.
    private static async Task DeviceDetailsAsync()
    {
        await using var site = await Site.StartAsync(Password);
        var (cookie, _) = await SignedInAsync(site);
        var (pc, _) = (await site.Host.Devices.AddAsync("Office PC"))!.Value;
        var (phone, _) = (await site.Host.Devices.AddAsync("Phone"))!.Value;
        var (quiet, _) = (await site.Host.Devices.AddAsync("Old PC"))!.Value;
        site.Host.Devices.Describe(pc, new DeviceSystem("windows", "0.1.400", "Windows 11 Pro", "25H2, build 26300.1000", "<b>Framework</b> Laptop‮", "192.168.1.20", false));
        site.Host.Devices.Describe(phone, new DeviceSystem("android", "0.1.400", null, null, null, null, true));
        var home = (await site.GetAsync("/", cookie)).Body;
        Check(home.Contains("Office PC<small>Windows 11 Pro</small>", StringComparison.Ordinal) && home.Contains("Phone<small>Android</small>", StringComparison.Ordinal)
            && home.Contains("Old PC</div>", StringComparison.Ordinal) && !home.Contains("Added ", StringComparison.Ordinal), "the list doesn't say what each device runs");
        Check(home.Contains($"href=\"/devices/details?id={pc}\"", StringComparison.Ordinal), "a device has no Details");
        var (shown, body) = await site.GetAsync("/devices/details?id=" + pc, cookie);
        Check(shown.StatusCode == HttpStatusCode.OK && body.Contains("25H2, build 26300.1000", StringComparison.Ordinal) && body.Contains("Version 0.1.400", StringComparison.Ordinal)
            && body.Contains("192.168.1.20", StringComparison.Ordinal) && body.Contains("&lt;b&gt;Framework&lt;/b&gt; Laptop<", StringComparison.Ordinal) && !body.Contains("<b>Framework", StringComparison.Ordinal),
            "a device's details are missing, or its words weren't shown as text");
        if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } dump)
        {
            Directory.CreateDirectory(dump);
            File.WriteAllText(Path.Combine(dump, "devices.html"), home);
            File.WriteAllText(Path.Combine(dump, "device-details.html"), body);
        }
        Check((await site.GetAsync("/devices/details?id=" + phone, cookie)).Body.Contains("<span class=\"v\">Tailscale</span>", StringComparison.Ordinal), "a device through the tailnet wasn't said to be");
        Check((await site.GetAsync("/devices/details?id=" + quiet, cookie)).Body.Contains("Not known yet", StringComparison.Ordinal), "a device that hasn't said what it runs was guessed at");
        Check((await site.GetAsync("/devices/details?id=nothing", cookie)).Response.Headers.Location?.OriginalString == "/?done=gone", "a device the server doesn't list was shown");
        Console.WriteLine("PASS The server's page says what each device runs under its name, and its details (version, model, last address or Tailscale) on its own screen, as text");
    }

    // One look, and once signed in a side list of the places on every page: the place a page belongs to lit, signing
    // out there with the form's token, and nothing of it before a sign-in.
    private static async Task FrameAsync()
    {
        await using var site = await Site.StartAsync(Password);
        var (cookie, token) = await SignedInAsync(site);
        var home = (await site.GetAsync("/", cookie)).Body;
        Check(home.Contains("<body class=\"framed\"><aside class=\"side\">", StringComparison.Ordinal) && home.Contains("<a href=\"/\" class=\"here\" aria-current=\"page\">", StringComparison.Ordinal)
            && home.Contains("<span class=\"here\">Overview</span>", StringComparison.Ordinal), "the front page's frame");
        Check(home.Contains("action=\"/logout\"><input type=\"hidden\" name=\"form\" value=\"" + token + "\">", StringComparison.Ordinal), "signing out isn't in the list");
        var log = (await site.GetAsync("/log", cookie)).Body;
        Check(log.Contains("<a href=\"/log\" class=\"here\" aria-current=\"page\">", StringComparison.Ordinal) && !log.Contains("<a href=\"/\" class=\"here\"", StringComparison.Ordinal), "the log's place isn't lit");
        var login = (await site.GetAsync("/login")).Body;
        Check(login.Contains("<body class=\"solo\">", StringComparison.Ordinal) && !login.Contains("class=\"side\"", StringComparison.Ordinal) && login.Contains("<span class=\"ic logo\"", StringComparison.Ordinal), "the list shows before a sign-in");
        // Signed in the list names the site, so the bar names only the page; signed out the bar starts with the site,
        // the way back.
        Check(home.Contains("<h1><span class=\"here\">Overview</span></h1>", StringComparison.Ordinal) && log.Contains("<h1><span class=\"here\">Log</span></h1>", StringComparison.Ordinal)
            && login.Contains("<h1><a href=\"/\">Message Link Server</a>", StringComparison.Ordinal), "the bar's words");
        // The typeface comes from the server itself, before a sign-in too, and nothing else may load one.
        var (font, _) = await site.GetAsync(ServerPage.FontPath);
        Check(font.StatusCode == HttpStatusCode.OK && font.Content.Headers.ContentType?.MediaType == "font/woff2" && (await font.Content.ReadAsByteArrayAsync()).Length > 10000, "no typeface");
        // Light and dark follow the browser (ServerPageThemeChecks): the page carries no picker's looks, and /theme
        // only takes a choice.
        Check(!home.Contains("t-night", StringComparison.Ordinal) && (await site.GetAsync("/theme", cookie)).Response.StatusCode == HttpStatusCode.MethodNotAllowed, "the old themes are still there");
        Console.WriteLine("PASS The server's page: a side list of its places once signed in (the page's own lit, sign out with the token), none before");
    }

    private static async Task PagesAsync()
    {
        await using var site = await Site.StartAsync(Password);
        File.WriteAllText(Path.Combine(site.Root, "server.log"), "first line, cut off\n" + new string('x', ServerPage.LogTail) + "\n12:00:00.000 a line with <script>alert(1)</script>\n12:00:01.000 the last line\n");
        var (cookie, token) = await SignedInAsync(site);
        var (home, body) = await site.GetAsync("/", cookie);
        Check(home.StatusCode == HttpStatusCode.OK && !body.Contains("every night", StringComparison.Ordinal) && !body.Contains("Protocol ", StringComparison.Ordinal) && body.Contains("<div class=\"g\">Version</div><span class=\"v\">9.9.9</span>", StringComparison.Ordinal) && body.Contains("<div class=\"g\">Uptime<small>", StringComparison.Ordinal),
            "the status is not on the page");
        // A sandbox that works is nothing to read about: only one that is off, or not working, is said.
        Check(!body.Contains("sandbox", StringComparison.OrdinalIgnoreCase), "the page talks about a sandbox that works");
        Check(body.Contains("Instagram<small>&lt;b&gt;someone&lt;/b&gt;</small>", StringComparison.Ordinal) && !body.Contains("<b>someone", StringComparison.Ordinal), "a name was not shown as text");
        // The logo is the app's own, served before a sign-in too, and the page may load nothing else from anywhere.
        Check(body.Contains("<span class=\"ic logo\"", StringComparison.Ordinal) && home.Content.Headers.ContentType?.MediaType == "text/html"
            && home.Headers.GetValues("Content-Security-Policy").Single() == $"default-src 'none'; img-src 'self'; font-src 'self'; style-src 'unsafe-inline'; script-src '{ServerPage.PushScriptHash}' '{ServerPage.PageScriptHash}' '{ServerPage.JoinScriptHash}' '{ServerPage.SetupScriptHash}' '{ServerPage.FilesScriptHash}'; connect-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'"
            && Regex.Matches(body, "<script").Count == 2 && body.Contains("<script>" + ServerPage.PageScript + "</script>", StringComparison.Ordinal) && body.Contains("<script>" + ServerPage.JoinScript + "</script>", StringComparison.Ordinal), "the page's policy, or a script on the front page other than the one that keeps its place and the one that watches for a device asking to join");
        // One picture for the whole page, parts of it drawn beside each account in the services' order: the door takes
        // two connections from an address at a time, and drops the rest.
        var (pictures, _) = await site.GetAsync(ServerPage.PicturesPath);
        Check(pictures.StatusCode == HttpStatusCode.OK && pictures.Content.Headers.ContentType?.MediaType == "image/png" && (await pictures.Content.ReadAsByteArrayAsync()).Length > 1000, "no picture");
        Check((await site.GetAsync("/icons/instagram.png")).Response.StatusCode == HttpStatusCode.NotFound, "a name the page doesn't have was served");
        Check(!body.Contains("<img", StringComparison.Ordinal), "the page asks for more than one picture");
        var marks = Regex.Matches(body, "<span class=\"ic (gm|me|gv|ig)\"").Select(match => match.Groups[1].Value).Distinct().ToArray();
        Check(marks.SequenceEqual(marks.OrderBy(mark => Array.IndexOf<string>(["gm", "me", "gv", "ig"], mark))), "the services are out of order");
        var (logo, _) = await site.GetAsync("/logo.png");
        Check(logo.StatusCode == HttpStatusCode.OK && logo.Content.Headers.ContentType?.MediaType == "image/png" && (await logo.Content.ReadAsByteArrayAsync()).Length > 1000, "no logo");
        Check((await site.PostAsync("/logo.png", new Dictionary<string, string> { ["form"] = token }, cookie)).Response.StatusCode == HttpStatusCode.MethodNotAllowed);
        Check(body.Contains($"<span class=\"v copy\">127.0.0.1:{site.Host.Port}</span>", StringComparison.Ordinal) && !body.Contains("wss://", StringComparison.Ordinal) && body.Contains("<small class=\"copy\">" + site.Host.Fingerprint + "</small>", StringComparison.Ordinal)
            && token.Length > 0);
        Check(body.Contains("<div class=\"g\">No devices yet<small>", StringComparison.Ordinal));
        // A form needs this page's token for this sign-in, and this page's origin.
        Check((await site.PostAsync("/pair", new Dictionary<string, string> { ["password"] = Password }, cookie)).Response.StatusCode == HttpStatusCode.Forbidden, "a form without its token was done");
        Check((await site.PostAsync("/pair", new Dictionary<string, string> { ["form"] = token, ["password"] = Password }, cookie, origin: "https://evil.example")).Response.StatusCode == HttpStatusCode.Forbidden);
        Check((await site.PostAsync("/pair", new Dictionary<string, string> { ["form"] = token, ["password"] = Password })).Response.StatusCode == HttpStatusCode.Forbidden, "a form without a sign-in was done");
        // A pairing code needs the password itself, not only the sign-in a copied cookie would be: asked for, refused
        // when wrong, and paced as signing in is.
        var codes = site.Lines.Count("^server pairing code=");
        var (asked, askedBody) = await site.GetAsync("/pair", cookie);
        Check(asked.StatusCode == HttpStatusCode.OK && askedBody.Contains("type=\"password\"", StringComparison.Ordinal) && site.Lines.Count("^server pairing code=") == codes,
            "a code was made before the password was given");
        var (wrongPair, _) = await site.PostAsync("/pair", new Dictionary<string, string> { ["form"] = token, ["password"] = "not the password" }, cookie);
        Check(wrongPair.StatusCode == HttpStatusCode.Unauthorized && site.Lines.Count("^server pairing code=") == codes, "a code was made with a wrong password");
        Check((await site.PostAsync("/pair", new Dictionary<string, string> { ["form"] = token, ["password"] = Password }, cookie)).Response.StatusCode == HttpStatusCode.TooManyRequests,
            "the password asked again was not paced");
        site.Clock.Now += PairingCodes.LongestWait;
        // A new pairing code, with the address and fingerprint: a PC pairs with it, and is then listed.
        var (paired, pairBody) = await site.PostAsync("/pair", new Dictionary<string, string> { ["form"] = token, ["password"] = Password }, cookie);
        // MESSAGELINK_PAGE_DUMP=<folder> keeps the pages as a browser got them, to look at.
        if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } dump)
        {
            Directory.CreateDirectory(dump);
            File.WriteAllText(Path.Combine(dump, "home.html"), body);
            File.WriteAllText(Path.Combine(dump, "ask.html"), askedBody);
            File.WriteAllText(Path.Combine(dump, "pair.html"), pairBody);
            File.WriteAllText(Path.Combine(dump, "login.html"), (await site.GetAsync("/login")).Body);
        }
        var code = WebUtility.HtmlDecode(Regex.Match(pairBody, "<dd class=\"copy large\">([^<]+)</dd>").Groups[1].Value);
        Check(paired.StatusCode == HttpStatusCode.OK && code.Length >= PairingCodes.Length && pairBody.Contains(site.Host.Fingerprint, StringComparison.Ordinal), "no code was made");
        var socket = new Uri($"wss://127.0.0.1:{site.Host.Port}{NetworkEndpoint.Target}");
        var pin = Convert.FromHexString(site.Host.Fingerprint);
        var (deviceId, deviceToken) = await NetworkEndpoint.ClaimAsync(socket, pin, code, "Office PC", "0.0.0-test").WaitAsync(TimeSpan.FromSeconds(20));
        using (var client = new ProtocolClient(NetworkEndpoint.Connector(socket, pin, _ => Task.FromResult<byte[]?>(deviceToken)), "0.0.0-test"))
        {
            await client.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Check(client.Version == ProtocolVersion.Current, "the socket beside the page did not serve the paired PC");
        }
        (_, body) = await site.GetAsync("/", cookie);
        Check(body.Contains("Office PC", StringComparison.Ordinal) && !body.Contains("Manages the server", StringComparison.Ordinal), "the paired PC is not listed, or one device is marked above the rest");
        // Removing a device asks first, and is done only with the password: then it is gone, and its key no longer
        // opens the socket.
        var (ask, askBody) = await site.GetAsync("/devices/remove?id=" + Uri.EscapeDataString(deviceId), cookie);
        Check(ask.StatusCode == HttpStatusCode.OK && askBody.Contains("Remove Office PC?", StringComparison.Ordinal) && askBody.Contains("type=\"password\"", StringComparison.Ordinal)
            && site.Host.Devices.Has(deviceId), "the removal did not ask first");
        var (noPassword, _) = await site.PostAsync("/devices/remove", new Dictionary<string, string> { ["form"] = token, ["id"] = deviceId }, cookie);
        Check(noPassword.StatusCode == HttpStatusCode.Unauthorized && site.Host.Devices.Has(deviceId), "a device was removed without the password");
        site.Clock.Now += PairingCodes.LongestWait;
        var (removed, _) = await site.PostAsync("/devices/remove", new Dictionary<string, string> { ["form"] = token, ["id"] = deviceId, ["password"] = Password }, cookie);
        Check(removed.StatusCode == HttpStatusCode.SeeOther && removed.Headers.Location?.OriginalString == "/?done=removed" && !site.Host.Devices.Has(deviceId));
        var refused = false;
        using (var gone = new ProtocolClient(NetworkEndpoint.Connector(socket, pin, _ => Task.FromResult<byte[]?>(deviceToken)), "0.0.0-test"))
            try { await gone.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception) { refused = true; }
        Check(refused, "a removed device's key still opened the socket");
        Check((await site.GetAsync("/?done=removed", cookie)).Body.Contains("The device was removed.", StringComparison.Ordinal));
        // The log: its end, whole lines only, shown as text.
        var (logPage, logBody) = await site.GetAsync("/log", cookie);
        Check(logPage.StatusCode == HttpStatusCode.OK && logBody.Contains("the last line", StringComparison.Ordinal) && logBody.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", StringComparison.Ordinal)
            && !logBody.Contains("<script>alert", StringComparison.Ordinal) && !logBody.Contains("first line, cut off", StringComparison.Ordinal), "the log is not its end, shown as text");
        // Live: this page alone runs its script, allowed by its hash, and may ask its own server; it asks what was
        // written since, as text, and only with a sign-in.
        Check(logPage.Headers.GetValues("Content-Security-Policy").Single() == ServerPage.LogPolicy && ServerPage.LogPolicy.Contains(ServerPage.LogScriptHash, StringComparison.Ordinal) && ServerPage.LogPolicy.Contains("connect-src 'self';", StringComparison.Ordinal)
            && !ServerPage.LogPolicy.Contains(ServerPage.PushScriptHash, StringComparison.Ordinal) && logBody.Contains("<script>" + ServerPage.LogScript + "</script>", StringComparison.Ordinal), "the live log's policy");
        var place = Regex.Match(logBody, "data-from=\"(\\d+)\" data-head=\"([0-9a-f]*)\"");
        var (logFrom, logHead) = (place.Groups[1].Value, place.Groups[2].Value);
        File.AppendAllText(Path.Combine(site.Root, "server.log"), "12:00:02.000 a new line <b>\n");
        var (more, moreBody) = await site.GetAsync($"{ServerPage.LogTailPath}?from={logFrom}&head={logHead}", cookie);
        using (var said = System.Text.Json.JsonDocument.Parse(moreBody))
        {
            Check(more.StatusCode == HttpStatusCode.OK && more.Content.Headers.ContentType?.MediaType == "application/json" && !moreBody.Contains("<b>", StringComparison.Ordinal)
                && said.RootElement.GetProperty("text").GetString() == "12:00:02.000 a new line <b>\n" && !said.RootElement.GetProperty("reset").GetBoolean() && said.RootElement.GetProperty("next").GetInt64() > long.Parse(logFrom, System.Globalization.CultureInfo.InvariantCulture), "the new line: " + moreBody);
        }
        foreach (var lost in new[] { $"from={logFrom}&head=0000", "from=999999999", "from=nonsense", "" })
        {
            using var again = System.Text.Json.JsonDocument.Parse((await site.GetAsync($"{ServerPage.LogTailPath}?{lost}", cookie)).Body);
            Check(again.RootElement.GetProperty("reset").GetBoolean() && again.RootElement.GetProperty("text").GetString()!.Contains("the last line", StringComparison.Ordinal), "a new run of the log: " + lost);
        }
        Check((await site.GetAsync(ServerPage.LogTailPath)).Response.StatusCode == HttpStatusCode.SeeOther && (await site.PostAsync(ServerPage.LogTailPath, new Dictionary<string, string> { ["form"] = token }, cookie)).Response.StatusCode == HttpStatusCode.MethodNotAllowed, "the log without a sign-in, or by a form");
        // Anything else is still the door's 404.
        Check((await site.GetAsync("/favicon.ico", cookie)).Response.StatusCode == HttpStatusCode.NotFound);
        // Signing out ends every sign-in: this browser's, another's, and any copy of either cookie; a new sign-in after
        // it works.
        site.Clock.Now += TimeSpan.FromSeconds(2);
        var (otherCookie, _) = await SignedInAsync(site);
        site.Clock.Now += TimeSpan.FromSeconds(2);
        var (signedOut, _) = await site.PostAsync("/logout", new Dictionary<string, string> { ["form"] = token }, cookie);
        Check(signedOut.StatusCode == HttpStatusCode.SeeOther && signedOut.Headers.GetValues("Set-Cookie").Single().StartsWith(ServerPage.CookieName + "=;", StringComparison.Ordinal));
        Check((await site.GetAsync("/", cookie)).Response.StatusCode == HttpStatusCode.SeeOther && (await site.GetAsync("/", otherCookie)).Response.StatusCode == HttpStatusCode.SeeOther,
            "a sign-in outlived signing out");
        Check(File.Exists(Path.Combine(site.Keys, ServerPage.SignedOutFile)) && site.Lines.All.Contains("server page sign_out"));
        site.Clock.Now += TimeSpan.FromSeconds(2);
        var (fresh, _) = await SignedInAsync(site);
        Check((await site.GetAsync("/", fresh)).Response.StatusCode == HttpStatusCode.OK, "no one could sign in after signing out");
        // Each answer closed its connection, so the page holds none of the door's places (two per address here, as on
        // the real server).
        for (var waited = 0; site.Host.Pending > 0 && waited < 50; waited++) await Task.Delay(100);
        Check(site.Host.Pending == 0 && site.Host.Dropped == 0, $"the page kept places in the door: pending={site.Host.Pending} dropped={site.Host.Dropped}");
        Console.WriteLine("PASS The server's page shows the status, the accounts and devices as text, the address and fingerprint; makes a pairing code (with the password asked again) a PC pairs with; removes a device after asking and with the password (its key then refused); shows the log's end as text; needs its token and origin for every form; ends every sign-in when anyone signs out; and holds no place in the door");
    }

    // Asking to join, answered on the page: a server with its page and no device yet takes a request, the page shows
    // the code to match, approving asks for the password itself, and denying is a form of the page, never a link. The
    // "Your tailnet" card: the door set up from the page as its report says, from turning it on to every step done. The
    // sign-in link and the Tailscale login are on the page only, never in a log. Google as the server's pushes reach
    // it: an access token for a key it takes (or a refusal, or no answer at all), and a push taken. Cloud Messaging
    // answers a send (a validate_only check or a push) with SendAnswer and SendBody; each send's body is kept.
    internal sealed class GoogleStandIn : HttpMessageHandler
    {
        public HttpStatusCode TokenAnswer = HttpStatusCode.OK;
        public HttpStatusCode SendAnswer = HttpStatusCode.OK;
        public string SendBody = "{}";
        public bool Unreachable, Slow;
        public int TokenRequests;
        public readonly List<string> Sends = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Unreachable) throw new HttpRequestException("no network");
            if (Slow) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (request.RequestUri!.Host == "oauth2.googleapis.com")
            {
                Interlocked.Increment(ref TokenRequests);
                return TokenAnswer == HttpStatusCode.OK
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"made-up\",\"expires_in\":3600}") }
                    : new HttpResponseMessage(TokenAnswer) { Content = new StringContent("{\"error\":\"invalid_grant\"}") };
            }
            var sent = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Sends) Sends.Add(sent);
            return new HttpResponseMessage(SendAnswer) { Content = new StringContent(SendBody) };
        }
    }

    // Made-up Firebase files in the shapes Firebase writes them: the Android app's settings (with an app for Message
    // Link, or only another's) and a service account key.
    internal static string FirebaseSettings(string package = "com.wrenchware.messages.dev") =>
        "{\"project_info\":{\"project_number\":\"123456\",\"project_id\":\"test-project\"},\"client\":[{\"client_info\":{\"mobilesdk_app_id\":\"1:123456:android:abc\","
        + "\"android_client_info\":{\"package_name\":\"" + package + "\"}},\"api_key\":[{\"current_key\":\"test-key\"}]},{\"client_info\":{\"mobilesdk_app_id\":\"1:123456:android:def\","
        + "\"android_client_info\":{\"package_name\":\"com.example.other\"}},\"api_key\":[{\"current_key\":\"test-key\"}]}],\"configuration_version\":\"1\"}";

    internal static string FirebaseKey(System.Security.Cryptography.RSA rsa, string project = "test-project", string? pem = null, string tokenUri = "https://oauth2.googleapis.com/token") =>
        new System.Text.Json.Nodes.JsonObject
        {
            ["type"] = "service_account", ["project_id"] = project, ["client_email"] = $"messages@{project}.iam.gserviceaccount.com",
            ["private_key"] = pem ?? rsa.ExportPkcs8PrivateKeyPem(), ["token_uri"] = tokenUri,
        }.ToJsonString();

    // Notifications on phones: the server's owner gives the page the two Firebase files with the password, and pushes
    // are on at once: offered to phones, kept in the keys volume for the next start, and the notifier reading the
    // server's events without a restart. Every wrong pair changes nothing.
    private static async Task PushAsync()
    {
        var google = new GoogleStandIn();
        var world = new MessageLink.SampleServer.SampleWorld();
        var provider = new MessageLink.SampleServer.SampleProvider(world);
        using var events = new EventLog(provider);
        await using var site = await Site.StartAsync(Password, services: new ProtocolServices(Events: events, Chats: provider, Sender: provider), google: google);
        var folder = Path.Combine(site.Keys, "push");
        var switched = site.Host.Pushes!;
        var (cookie, token) = await SignedInAsync(site);
        var (_, home) = await site.GetAsync("/manage/notifications", cookie);
        Check(home.Contains("<section id=\"push\"><h2>Notifications on phones</h2>", StringComparison.Ordinal) && home.Contains("Set up notifications", StringComparison.Ordinal)
            && home.Contains("action=\"/push\"", StringComparison.Ordinal), "the card while pushes are off");
        Check(events.SubscriberCount == 0 && switched.Current is null, "a notifier with pushes off");
        // A phone needs notifications: they come first, no code shows without them, and skipping them says there is no
        // phone and passes its step.
        Check(Array.IndexOf(SetupProgress.Steps, "notifications") < Array.IndexOf(SetupProgress.Steps, "phone"), "the phone's step comes first");
        var (_, phoneGate) = await site.GetAsync("/phone", cookie);
        Check(phoneGate.Contains("Set up notifications first", StringComparison.Ordinal) && !phoneGate.Contains("Show the code", StringComparison.Ordinal), "a phone's code without notifications");
        var (_, phoneStep) = await site.GetAsync("/welcome?step=phone", cookie);
        Check(phoneStep.Contains("Set up notifications first", StringComparison.Ordinal) && !phoneStep.Contains("Show the code", StringComparison.Ordinal), "the phone's step without notifications");
        var (_, skipping) = await site.GetAsync("/welcome?step=notifications", cookie);
        Check(skipping.Contains("action=\"/welcome/no-phone\"", StringComparison.Ordinal) && skipping.Contains(">I don't use a phone</button>", StringComparison.Ordinal), "the way past notifications");
        // Said, it's kept and passes both phone steps until notifications are on; the checklist below has the phone
        // again once they are.
        var (noPhone, _) = await site.PostAsync("/welcome/no-phone", new Dictionary<string, string> { ["form"] = token }, cookie);
        Check(noPhone.Headers.Location?.OriginalString == "/welcome?step=pc", "I don't use a phone: " + noPhone.Headers.Location);
        var passed = Regex.Match((await site.GetAsync("/", cookie)).Body, "<section class=\"sec checklist\" id=\"checklist\">.*?</section>", RegexOptions.Singleline).Value;
        Check(!passed.Contains("step=phone", StringComparison.Ordinal) && !passed.Contains("step=notifications", StringComparison.Ordinal), passed);
        Check(skipping.Contains("href=\"/push?from=welcome\">Set up notifications…</a>", StringComparison.Ordinal), "the notifications step's way in");
        // MESSAGELINK_PAGE_DUMP=<folder> keeps the card and the form, to look at.
        var dump = Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP");
        var (form, formBody) = await site.GetAsync("/push", cookie);
        if (dump is { Length: > 0 }) { Directory.CreateDirectory(dump); File.WriteAllText(Path.Combine(dump, "push-off.html"), home); File.WriteAllText(Path.Combine(dump, "push-form.html"), formBody); }
        // Opened from setup, the form says so and its Cancel goes back there, so turning notifications on doesn't leave
        // setup.
        var (_, fromSetup) = await site.GetAsync("/push?from=welcome", cookie);
        Check(fromSetup.Contains("<input type=\"hidden\" name=\"from\" value=\"welcome\">", StringComparison.Ordinal) && fromSetup.Contains("href=\"/welcome?step=notifications\">Cancel</a>", StringComparison.Ordinal)
            && !formBody.Contains("name=\"from\"", StringComparison.Ordinal), "the Firebase form opened from setup must lead back to it");
        // The wizard: the package with a button to copy it and no test build's, the name to give the project,
        // Firebase's front page (no project known yet), one drop area for both files, the password, and its one script,
        // which the policy allows by its hash alone.
        Check(form.StatusCode == HttpStatusCode.OK && formBody.Contains("enctype=\"multipart/form-data\"", StringComparison.Ordinal) && formBody.Contains("name=\"files\" type=\"file\"", StringComparison.Ordinal)
            && formBody.Contains(" multiple>", StringComparison.Ordinal) && formBody.Contains("type=\"password\"", StringComparison.Ordinal)
            && formBody.Contains("data-copy=\"com.wrenchware.messages\"", StringComparison.Ordinal) && !formBody.Contains("com.wrenchware.messages.dev", StringComparison.Ordinal) && formBody.Contains("Message Link Notifications", StringComparison.Ordinal)
            && formBody.Contains("href=\"https://console.firebase.google.com/\"", StringComparison.Ordinal) && formBody.Contains("personal Google account", StringComparison.Ordinal)
            && formBody.Contains("accept Firebase's terms", StringComparison.Ordinal), "the wizard");
        var scripts = Regex.Matches(formBody, "<script>(.*?)</script>", RegexOptions.Singleline).Where(found => found.Groups[1].Value != ServerPage.JoinScript).ToList();
        Check(scripts.Count == 1 && "sha256-" + Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(scripts[0].Groups[1].Value))) == ServerPage.PushScriptHash
            && form.Headers.GetValues("Content-Security-Policy").Single().Contains($"script-src '{ServerPage.PushScriptHash}'", StringComparison.Ordinal)
            // It reads the dropped files in the browser and sends nothing itself.
            && !Regex.IsMatch(scripts[0].Groups[1].Value, "fetch\\(|XMLHttpRequest|sendBeacon|WebSocket|\\.src\\s*="), "the wizard's script is not the one its hash allows, or sends something");

        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var files = new Dictionary<string, string> { ["settings"] = FirebaseSettings(), ["account"] = FirebaseKey(rsa) };
        Dictionary<string, string> With(string? password) => password is null ? new() { ["form"] = token } : new() { ["form"] = token, ["password"] = password };
        bool NothingKept() => !Directory.Exists(folder) || Directory.GetFiles(folder).Length == 0;

        // Without a sign-in the form's own small limit holds: nobody else can send (or drip) a body the size of two
        // files.
        using (var content = new MultipartFormDataContent { { new ByteArrayContent(new byte[4096]), "settings", "settings.json" } })
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/push") { Content = content })
        {
            request.Headers.Add("Origin", site.Origin);
            var anonymous = await site.Browser.SendAsync(request);
            Check(anonymous.StatusCode == HttpStatusCode.BadRequest, "a large form taken without a sign-in: " + anonymous.StatusCode);
        }

        // The password itself, as for a code: a sign-in alone sets nothing up.
        var (noPassword, _) = await site.PostFilesAsync("/push", With(null), files, cookie);
        Check(noPassword.StatusCode == HttpStatusCode.Unauthorized && NothingKept() && switched.Current is null, "files taken without the password: " + noPassword.StatusCode);
        site.Clock.Now += PairingCodes.LongestWait;
        var (oneFile, oneBody) = await site.PostFilesAsync("/push", With(Password), new Dictionary<string, string> { ["settings"] = FirebaseSettings() }, cookie);
        Check(oneFile.StatusCode == HttpStatusCode.BadRequest && oneBody.Contains("Choose both files", StringComparison.Ordinal) && NothingKept(), "one file");
        var (big, bigBody) = await site.PostFilesAsync("/push", With(Password), new Dictionary<string, string> { ["settings"] = FirebaseSettings() + new string(' ', PushSwitch.MaxFile), ["account"] = FirebaseKey(rsa) }, cookie);
        Check(big.StatusCode == HttpStatusCode.BadRequest && bigBody.Contains("Choose both files", StringComparison.Ordinal) && NothingKept(), "a file over the limit");
        var (noApp, noAppBody) = await site.PostFilesAsync("/push", With(Password), new Dictionary<string, string> { ["settings"] = FirebaseSettings("com.example.mine"), ["account"] = FirebaseKey(rsa) }, cookie);
        Check(noApp.StatusCode == HttpStatusCode.BadRequest && noAppBody.Contains("no Android app for Message Link", StringComparison.Ordinal) && NothingKept(), "a project without Message Link");
        var (other, otherBody) = await site.PostFilesAsync("/push", With(Password), new Dictionary<string, string> { ["settings"] = FirebaseSettings(), ["account"] = FirebaseKey(rsa, "other-project") }, cookie);
        Check(other.StatusCode == HttpStatusCode.BadRequest && otherBody.Contains("different Firebase projects", StringComparison.Ordinal) && NothingKept(), "two projects");
        // A public key where the private one goes, or a token address that is not https: no key file of Firebase's,
        // said as such, nothing asked of Google.
        foreach (var odd in new[] { FirebaseKey(rsa, pem: rsa.ExportSubjectPublicKeyInfoPem()), FirebaseKey(rsa, tokenUri: "http://"), FirebaseKey(rsa, tokenUri: "token") })
        {
            var (oddAnswer, oddBody) = await site.PostFilesAsync("/push", With(Password), new Dictionary<string, string> { ["settings"] = FirebaseSettings(), ["account"] = odd }, cookie);
            Check(oddAnswer.StatusCode == HttpStatusCode.BadRequest && oddBody.Contains("isn&#39;t a private key", StringComparison.Ordinal) && NothingKept() && google.TokenRequests == 0, "an odd key file: " + oddAnswer.StatusCode);
        }
        google.TokenAnswer = HttpStatusCode.BadRequest;
        var (refused, refusedBody) = await site.PostFilesAsync("/push", With(Password), files, cookie);
        Check(refused.StatusCode == HttpStatusCode.BadRequest && refusedBody.Contains("accept the private key", StringComparison.Ordinal) && NothingKept() && google.TokenRequests == 1, "a key Google refused");
        Check(events.SubscriberCount == 0 && switched.Current is null, "a refused pair turned pushes on");

        google.TokenAnswer = HttpStatusCode.OK;
        // In either order and under either field's name: each file is told by what is in it.
        var (on, _) = await site.PostFilesAsync("/push", With(Password), new Dictionary<string, string> { ["settings"] = files["account"], ["account"] = files["settings"] }, cookie);
        Check(on.StatusCode == HttpStatusCode.SeeOther && on.Headers.Location?.OriginalString == "/manage/notifications?done=push_on", "turned on with the files the other way round: " + on.StatusCode);
        Check(File.ReadAllText(Path.Combine(folder, FirebaseTransport.AppSettingsFile)) == files["settings"] && File.ReadAllText(Path.Combine(folder, FirebaseTransport.ServiceAccountFile)) == files["account"]
            && Directory.GetFiles(folder).Length == 2, "the two files kept, and nothing half written beside them");
        Check(switched.Current is { Offer: { Available: true, ProjectId: "test-project", Apps.Count: 2 } }, "offered to phones from now on");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(4);
        while (events.SubscriberCount != 1 && DateTime.UtcNow < deadline) await Task.Delay(20);
        Check(events.SubscriberCount == 1, "the notifier did not start when pushes were turned on");
        Check(site.Lines.All.Contains("push setup outcome=on apps=2 replaced=no"), "logged");
        Check(FirebaseTransport.TryLoad(folder, _ => { }) is { Offer.ProjectId: "test-project" }, "the next start reads them");
        var (_, onHome) = await site.GetAsync("/manage/notifications?done=push_on", cookie);
        if (dump is { Length: > 0 }) File.WriteAllText(Path.Combine(dump, "push-on.html"), onHome);
        Check(onHome.Contains("Notifications are on.", StringComparison.Ordinal) && onHome.Contains("<div class=\"g\">Project</div><span class=\"v\">test-project</span>", StringComparison.Ordinal)
            && onHome.Contains("No phone yet", StringComparison.Ordinal) && onHome.Contains("Replace the files", StringComparison.Ordinal), "the card once on");
        // The front page's checklist: notifications are done once on, which is what lets a phone's code show; the phone
        // comes next.
        var checklist = Regex.Match((await site.GetAsync("/", cookie)).Body, "<section class=\"sec checklist\" id=\"checklist\">.*?</section>", RegexOptions.Singleline).Value;
        Check(!checklist.Contains("Turn on notifications", StringComparison.Ordinal) && !checklist.Contains("href=\"/welcome?step=notifications\"", StringComparison.Ordinal)
            && checklist.Contains("href=\"/welcome?step=phone\"", StringComparison.Ordinal), checklist);
        var (_, phoneReady) = await site.GetAsync("/phone", cookie);
        Check(phoneReady.Contains("Show the code", StringComparison.Ordinal), "a phone's code once notifications are on");

        // Replaced, and with Google out of reach: kept and said so, still one notifier.
        google.Unreachable = true;
        var (again, _) = await site.PostFilesAsync("/push", With(Password), files, cookie);
        Check(again.StatusCode == HttpStatusCode.SeeOther && again.Headers.Location?.OriginalString == "/manage/notifications?done=push_on_unchecked" && site.Lines.All.Contains("push setup outcome=on_unchecked apps=2 replaced=yes"),
            "replaced while Google was out of reach");
        await Task.Delay(100);
        Check(events.SubscriberCount == 1, "a second notifier");

        // Asked and given up on (the page closed while Google was slow): nothing kept on the strength of no answer.
        google.Unreachable = false;
        google.Slow = true;
        var setups = site.Lines.Count("^push setup outcome=");
        using (var given = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
            Check(await Throws<OperationCanceledException>(() => switched.InstallAsync(FirebaseSettings(), FirebaseKey(rsa, "other-project").Replace("other-project", "test-project"), given.Token)), "a cancelled check went on");
        google.Slow = false;
        Check(site.Lines.Count("^push setup outcome=") == setups, "kept after a cancelled check");

        // Another project's files: the addresses phones gave the old one are let go (each signs up again), once.
        var changes = new List<DateTimeOffset>();
        switched.ProjectChanged += changes.Add;
        var otherSettings = FirebaseSettings().Replace("test-project", "next-project");
        Check(await switched.InstallAsync(otherSettings, FirebaseKey(rsa, "next-project")) == PushInstall.On && changes.Count == 1 && site.Lines.All.Contains("push setup outcome=on apps=2 replaced=other_project"), "another project");
        Check(await switched.InstallAsync(otherSettings, FirebaseKey(rsa, "next-project")) == PushInstall.On && changes.Count == 1, "the same project again counted as another");
        Check(site.Lines.All.All(line => !line.Contains("PRIVATE KEY", StringComparison.Ordinal) && !line.Contains("test-key", StringComparison.Ordinal) && !line.Contains("test-project", StringComparison.Ordinal)
            && !line.Contains(Password, StringComparison.Ordinal)), "a key, a project or the password reached the log");
        Console.WriteLine("PASS The server's page takes the two Firebase files with the password and turns pushes on at once (kept for the next start, the notifier started); a wrong pair, a key Google refuses or a file too large changes nothing");
    }

    // The notifications wizard: one drop area for both files, which says which is which and what is missing with the
    // project's own pages once a file names it; Google's validate_only check naming the fix for an API turned off or a
    // key that may not send, nothing kept either way; and pushes on in either order.
    private static async Task PushWizardAsync()
    {
        var google = new GoogleStandIn();
        await using var site = await Site.StartAsync(Password, google: google);
        var (cookie, token) = await SignedInAsync(site);
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var (settings, key) = (FirebaseSettings(), FirebaseKey(rsa));
        var folder = Path.Combine(site.Keys, "push");
        bool NothingKept() => !Directory.Exists(folder) || Directory.GetFiles(folder).Length == 0;
        Task<(HttpResponseMessage Response, string Body)> Post(params (string Name, string Text)[] files)
        {
            // Every file under the one field the drop area sends, as a browser sends several.
            var form = new Dictionary<string, string> { ["form"] = token, ["password"] = Password };
            return site.PostFilesAsync("/push", form, files.ToDictionary(file => file.Name, file => file.Text), cookie);
        }
        const string ProjectKeys = "https://console.firebase.google.com/project/test-project/settings/serviceaccounts/adminsdk";
        const string ProjectGeneral = "https://console.firebase.google.com/project/test-project/settings/general";
        var dump = Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP");

        var (onlySettings, onlySettingsBody) = await Post(("a", settings));
        if (dump is { Length: > 0 }) { Directory.CreateDirectory(dump); File.WriteAllText(Path.Combine(dump, "push-wizard-missing.html"), onlySettingsBody); }
        Check(onlySettings.StatusCode == HttpStatusCode.BadRequest && onlySettingsBody.Contains("That&#39;s google-services.json. Now add the private key", StringComparison.Ordinal)
            && onlySettingsBody.Contains($"href=\"{ProjectKeys}\"", StringComparison.Ordinal) && onlySettingsBody.Contains($"data-firebase=\"settings/general\" href=\"{ProjectGeneral}\"", StringComparison.Ordinal)
            && NothingKept(), "google-services.json alone");
        var (onlyKey, onlyKeyBody) = await Post(("b", key));
        Check(onlyKey.StatusCode == HttpStatusCode.BadRequest && onlyKeyBody.Contains("That&#39;s the private key. Now add google-services.json", StringComparison.Ordinal)
            && onlyKeyBody.Contains($"href=\"{ProjectGeneral}\"", StringComparison.Ordinal) && NothingKept(), "the private key alone");
        var (twoSettings, twoSettingsBody) = await Post(("a", settings), ("b", settings));
        Check(twoSettings.StatusCode == HttpStatusCode.BadRequest && twoSettingsBody.Contains("Both files are google-services.json", StringComparison.Ordinal) && NothingKept(), "google-services.json twice");
        var (twoKeys, twoKeysBody) = await Post(("a", key), ("b", key));
        Check(twoKeys.StatusCode == HttpStatusCode.BadRequest && twoKeysBody.Contains("Both files are private keys", StringComparison.Ordinal) && NothingKept(), "the key twice");
        var (neither, neitherBody) = await Post(("a", "{\"hello\":1}"), ("b", "not json"));
        Check(neither.StatusCode == HttpStatusCode.BadRequest && neitherBody.Contains("Those aren&#39;t Firebase&#39;s files", StringComparison.Ordinal)
            && neitherBody.Contains("href=\"https://console.firebase.google.com/\"", StringComparison.Ordinal) && NothingKept(), "neither file is Firebase's");
        Check(google.TokenRequests == 0, "Google was asked before both files were in");

        // Cloud Messaging's API turned off for the project, then a key whose account may not send: each named with its
        // fix, and nothing kept.
        google.SendAnswer = HttpStatusCode.Forbidden;
        google.SendBody = "{\"error\":{\"code\":403,\"message\":\"Firebase Cloud Messaging API has not been used in project 123456 before or it is disabled.\",\"status\":\"PERMISSION_DENIED\",\"details\":[{\"@type\":\"type.googleapis.com/google.rpc.ErrorInfo\",\"reason\":\"SERVICE_DISABLED\"}]}}";
        var (disabled, disabledBody) = await Post(("b", key), ("a", settings));
        Check(disabled.StatusCode == HttpStatusCode.BadRequest && disabledBody.Contains("Cloud Messaging is turned off for this project", StringComparison.Ordinal)
            && disabledBody.Contains("href=\"https://console.cloud.google.com/apis/library/fcm.googleapis.com?project=test-project\"", StringComparison.Ordinal) && NothingKept()
            && site.Host.Pushes!.Current is null && site.Lines.All.Contains("push check outcome=api_disabled status=403") && site.Lines.All.Contains("push setup outcome=refused reason=api_disabled"), "the API turned off");
        Check(google.Sends.Count == 1 && System.Text.Json.Nodes.JsonNode.Parse(google.Sends[0]) is { } check && (bool?)check["validate_only"] == true
            && (string?)check["message"]!["topic"] == "messages-server-check" && check["message"]!["token"] is null, "the check is not a validate_only send to a topic: " + google.Sends[0]);
        google.SendBody = "{\"error\":{\"code\":403,\"message\":\"Permission 'cloudmessaging.messages.create' denied on resource.\",\"status\":\"PERMISSION_DENIED\",\"details\":[{\"@type\":\"type.googleapis.com/google.rpc.ErrorInfo\",\"reason\":\"IAM_PERMISSION_DENIED\"}]}}";
        var (notAllowed, notAllowedBody) = await Post(("a", settings), ("b", key));
        Check(notAllowed.StatusCode == HttpStatusCode.BadRequest && notAllowedBody.Contains("won&#39;t let it send notifications", StringComparison.Ordinal) && NothingKept()
            && site.Lines.All.Contains("push check outcome=not_allowed status=403"), "a key that may not send");

        google.SendAnswer = HttpStatusCode.OK;
        google.SendBody = "{\"name\":\"projects/test-project/messages/fake_message_id\"}";
        var (on, _) = await Post(("b", key), ("a", settings));
        Check(on.StatusCode == HttpStatusCode.SeeOther && on.Headers.Location?.OriginalString == "/manage/notifications?done=push_on" && site.Lines.All.Contains("push check outcome=accepted status=200"), "turned on: " + on.StatusCode);
        // Replacing: the wizard goes straight to the project the server has.
        var (_, replace) = await site.GetAsync("/push", cookie);
        Check(replace.Contains($"data-firebase=\"settings/serviceaccounts/adminsdk\" href=\"{ProjectKeys}\"", StringComparison.Ordinal) && replace.Contains("every phone signs up again", StringComparison.Ordinal), "replacing");
        Check(site.Lines.All.All(line => !line.Contains("test-project", StringComparison.Ordinal) && !line.Contains("PRIVATE KEY", StringComparison.Ordinal)), "a project or a key reached the log");
        Console.WriteLine("PASS The notifications wizard tells google-services.json from the private key in either order, says which is missing with the project's own pages, and tries the key with a validate_only send: an API turned off or a key that may not send is named with its fix and nothing kept");
    }

    // The card once pushes are on: the one line push.status carries too, each phone that matters (signed up, failing,
    // missing its app with the fix, asked and never signed up), and a test push to a phone the page follows until the
    // phone answers or 30 s pass; open phones are told pushes changed.
    private static async Task PushHealthAsync()
    {
        var google = new GoogleStandIn();
        var world = new MessageLink.SampleServer.SampleWorld();
        var provider = new MessageLink.SampleServer.SampleProvider(world);
        using var events = new EventLog(provider);
        await using var site = await Site.StartAsync(Password, services: new ProtocolServices(Events: events, Chats: provider, Sender: provider), google: google);
        var (cookie, token) = await SignedInAsync(site);
        using var feed = events.Subscribe();
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        Check(await site.Host.Pushes!.InstallAsync(FirebaseSettings(), FirebaseKey(rsa)) == PushInstall.On);
        EventItem? item;
        do item = await feed.ReadAsync().WaitAsync(TimeSpan.FromSeconds(4));
        while (item is not null && item.Signal is null);
        Check(item?.Signal?.Name == AccountSignals.Push && site.Lines.All.Contains("push announced"), "pushes turned on were not announced");

        var registry = site.Host.PushRegistrations!;
        var health = site.Host.PushHealth!;
        var (pixel, _) = (await site.Host.Devices.AddAsync("Pixel"))!.Value;
        var (tablet, _) = (await site.Host.Devices.AddAsync("Tablet"))!.Value;
        var (old, _) = (await site.Host.Devices.AddAsync("Old phone"))!.Value;
        await site.Host.Devices.AddAsync("Office PC");
        using var phone = System.Security.Cryptography.ECDiffieHellman.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var auth = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        var point = MessageLink.Server.WebPushEncryption.Point(phone);
        Check(await registry.SetAsync(new PushRegistry.Registration(pixel, "token-pixel", "com.wrenchware.messages.dev", point, auth, DateTimeOffset.UtcNow, true)));
        Check(await registry.SetMissingAsync(tablet, "com.wrenchware.messages", DateTimeOffset.UtcNow));
        health.Asked(old);
        string Card(string page) => Regex.Match(page, "<section id=\"push\">.*?</section>", RegexOptions.Singleline).Value;
        var (_, home) = await site.GetAsync("/manage/notifications", cookie);
        var card = Card(home);
        Check(card.Contains("<div class=\"g\">Last sent</div><span class=\"v\">Nothing yet</span>", StringComparison.Ordinal) && card.Contains("Not signed up", StringComparison.Ordinal) && card.Contains("No app in Firebase", StringComparison.Ordinal)
            && card.Contains("Add com.wrenchware.messages in Firebase", StringComparison.Ordinal) && card.Contains("href=\"https://console.firebase.google.com/project/test-project/settings/general\"", StringComparison.Ordinal)
            && card.Contains("Old phone", StringComparison.Ordinal) && !card.Contains("Office PC", StringComparison.Ordinal)
            && card.Contains("<input type=\"hidden\" name=\"id\" value=\"" + pixel + "\">", StringComparison.Ordinal) && card.Contains("Send a test to Pixel", StringComparison.Ordinal), "the card's phones: " + card);

        // The test: one urgent push of kind test to the chosen phone, the card waiting (and reloading every 2 s), then
        // saying when the phone answered.
        var sends = google.Sends.Count;
        var (sent, _) = await site.PostAsync("/push/test", new Dictionary<string, string> { ["form"] = token, ["id"] = pixel }, cookie);
        Check(sent.StatusCode == HttpStatusCode.SeeOther && google.Sends.Count == sends + 1, "the test was not sent");
        var message = System.Text.Json.Nodes.JsonNode.Parse(google.Sends[^1])!["message"]!;
        Check((string?)message["token"] == "token-pixel" && (string?)message["android"]!["priority"] == "HIGH", "the test is not urgent, or not to the phone");
        var opened = System.Text.Json.JsonSerializer.Deserialize<MessageLink.Server.Network.PushMessage>(PushCryptoChecks.Open(Convert.FromBase64String((string)message["data"]!["p"]!), phone, point, auth), ProtocolJson.Options)!;
        Check(opened is { Kind: "test", ChatId: "" } && opened.MessageId is { Length: > 0 } && health.Test?.Id == opened.MessageId, "what the test push says");
        var (_, waiting) = await site.GetAsync("/manage/notifications", cookie);
        if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } dump) { Directory.CreateDirectory(dump); File.WriteAllText(Path.Combine(dump, "push-health.html"), waiting); }
        Check(Card(waiting).Contains("Test sent to Pixel. Waiting for it to show…", StringComparison.Ordinal) && waiting.Contains("content=\"2;url=/manage/notifications\"", StringComparison.Ordinal), "the card while the test is waited on");
        Check(!health.Shown(tablet, opened.MessageId!) && !health.Shown(pixel, "another"), "another phone's answer, or another id, was taken");
        site.Clock.Now += TimeSpan.FromSeconds(2);
        Check(health.Shown(pixel, opened.MessageId!));
        var (_, arrived) = await site.GetAsync("/manage/notifications", cookie);
        Check(Card(arrived).Contains("Arrived on Pixel in 2 s.", StringComparison.Ordinal) && !arrived.Contains("content=\"2;url=/manage/notifications\"", StringComparison.Ordinal)
            && Card(arrived).Contains("<div class=\"g\">Last sent</div><span class=\"v\">just now</span>", StringComparison.Ordinal), "the answer: " + Card(arrived));
        // Not shown within 30 s, and refused by Google: each said, the refusal counted against the phone with its
        // status.
        await site.PostAsync("/push/test", new Dictionary<string, string> { ["form"] = token, ["id"] = pixel }, cookie);
        site.Clock.Now += PushHealth.TestWait + TimeSpan.FromSeconds(1);
        Check(Card((await site.GetAsync("/manage/notifications", cookie)).Body).Contains("Pixel didn&#39;t show the test within 30 s", StringComparison.Ordinal), "not shown in time");
        google.SendAnswer = HttpStatusCode.Forbidden;
        await site.PostAsync("/push/test", new Dictionary<string, string> { ["form"] = token, ["id"] = pixel }, cookie);
        var refusedCard = Card((await site.GetAsync("/manage/notifications", cookie)).Body);
        Check(refusedCard.Contains("Google refused the test to Pixel (status 403)", StringComparison.Ordinal) && refusedCard.Contains("1 failed: Google refused it, status 403", StringComparison.Ordinal), "refused: " + refusedCard);
        // A form from elsewhere, or without its token, sends nothing.
        var before = google.Sends.Count;
        Check((await site.PostAsync("/push/test", new Dictionary<string, string> { ["form"] = "wrong", ["id"] = pixel }, cookie)).Response.StatusCode == HttpStatusCode.Forbidden
            && (await site.PostAsync("/push/test", new Dictionary<string, string> { ["form"] = token, ["id"] = pixel }, cookie, origin: "https://elsewhere.example")).Response.StatusCode == HttpStatusCode.Forbidden
            && google.Sends.Count == before, "a test sent without the page's own form");
        Check(site.Lines.All.All(line => !line.Contains("token-pixel", StringComparison.Ordinal) && !line.Contains("Pixel", StringComparison.Ordinal) && !line.Contains("test-project", StringComparison.Ordinal)), "a token, a name or a project reached the log");
        Console.WriteLine("PASS Once on, the card shows each phone signed up, failing, missing its app (with the fix) or never signed up, and a test push to the chosen phone it follows to \"Arrived on Pixel in 2 s\", not shown in 30 s, or refused with Google's status; turning pushes on is announced to open phones");
    }

    // The same device asking again after a reinstall: its old entry is offered, goes only once the new one has joined,
    // and a device of that name that is connected is another device.
    private static async Task JoinReplacesAsync()
    {
        string? other = null;
        await using var site = await Site.StartAsync(Password, parts: parts => parts with { DeviceOnline = device => device == other });
        var (cookie, token) = await SignedInAsync(site);
        var socket = new Uri($"wss://127.0.0.1:{site.Host.Port}{NetworkEndpoint.Target}");
        var patience = TimeSpan.FromSeconds(20);
        var old = (await site.Host.Devices.AddAsync("Office PC"))!.Value.Id;
        other = (await site.Host.Devices.AddAsync("Office PC"))!.Value.Id;

        async Task<(Task<JoinedDevice> Asking, TaskCompletionSource<string?> Typed, string Id)> AskAsync()
        {
            var typed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var shown = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var asking = NetworkEndpoint.JoinAsync(socket, "office pc", "0.0.0-test", code => shown.TrySetResult(code), finishCode: (_, stop) => typed.Task.WaitAsync(stop));
            await shown.Task.WaitAsync(patience);
            for (var waited = 0; waited < 1000 && site.Host.Joins.Waiting().Count == 0; waited++) await Task.Delay(10);
            return (asking, typed, site.Host.Joins.Waiting().Single().Id);
        }
        async Task<string> ApproveAsync(string id, string replace)
        {
            site.Clock.Now += PairingCodes.LongestWait;
            var (approved, body) = await site.PostAsync("/joins/approve", new Dictionary<string, string> { ["form"] = token, ["id"] = id, ["password"] = Password, ["replace"] = replace }, cookie);
            Check(approved.StatusCode == HttpStatusCode.OK, "the approval was refused");
            return Regex.Match(body, "<p class=\"code\">([" + JoinMatch.Alphabet + "]{3}-[" + JoinMatch.Alphabet + "]{3})</p>").Groups[1].Value;
        }

        var first = await AskAsync();
        var (_, review) = await site.GetAsync("/joins/approve?id=" + Uri.EscapeDataString(first.Id), cookie);
        Check(review.Contains("value=\"" + old + "\" checked>", StringComparison.Ordinal) && !review.Contains(other, StringComparison.Ordinal), "the old entry is not offered, or a connected device of that name is");
        var finish = await ApproveAsync(first.Id, old);
        Check(site.Host.Devices.Has(old), "the old entry went before the new one had joined");
        first.Typed.SetResult(finish);
        var joined = await first.Asking.WaitAsync(patience);
        // Said only after the old entries have gone.
        for (var waited = 0; waited < 1000 && !site.Lines.All.Contains("server join replaced removed=1 failed=0"); waited++) await Task.Delay(10);
        Check(!site.Host.Devices.Has(old) && site.Host.Devices.Has(other) && site.Host.Devices.Has(joined.DeviceId) && site.Lines.All.Contains("server join replaced removed=1 failed=0"), "the old entry was not replaced");

        // A form naming what the page did not offer takes nothing with it.
        site.Clock.Now += JoinRequests.SourceSpacing;
        var second = await AskAsync();
        var again = await ApproveAsync(second.Id, other);
        second.Typed.SetResult(again);
        await second.Asking.WaitAsync(patience);
        Check(site.Host.Devices.Has(other), "a connected device was removed by a form naming it");
        Console.WriteLine("PASS A device asking again offers to remove its old entry, which goes only once the new one has joined, and never one that is connected");
    }

    private static async Task TailnetAsync()
    {
        string Card(string body) => Regex.Match(body, "<section[^>]*id=\"tailnet\".*?</section>", RegexOptions.Singleline).Value;
        string? Refresh(string body) => Regex.Match(body, "http-equiv=\"refresh\" content=\"(\\d+);").Groups[1].Value is { Length: > 0 } seconds ? seconds : null;
        var dump = Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP");

        await using (var none = await Site.StartAsync(Password))
        {
            var (cookie, _) = await SignedInAsync(none);
            Check(Card((await none.GetAsync("/manage/tailscale", cookie)).Body).Length == 0, "a host without a board showed a tailnet card");
        }

        var off = new TailnetBoard(false);
        await using (var site = await Site.StartAsync(Password, tailnet: off))
        {
            var (cookie, _) = await SignedInAsync(site);
            var card = Card((await site.GetAsync("/manage/tailscale", cookie)).Body);
            // Named for each way the server is installed: Unraid's field, compose's variable, and the Linux and Proxmox
            // settings file.
            Check(card.Contains("Away from home", StringComparison.Ordinal) && card.Contains("Reach from your tailnet", StringComparison.Ordinal)
                && card.Contains("MESSAGES_TAILNET=1", StringComparison.Ordinal) && card.Contains("/etc/messages-server/environment", StringComparison.Ordinal), card);
        }

        var board = new TailnetBoard(true);
        await using (var site = await Site.StartAsync(Password, tailnet: board))
        {
            var (cookie, _) = await SignedInAsync(site);
            var (_, starting) = await site.GetAsync("/manage/tailscale", cookie);
            Check(Card(starting).Contains("Starting Tailscale", StringComparison.Ordinal) && Refresh(starting) == "5", "a door not heard from yet");

            // Waiting to be signed in: the link, opened in a tab of its own, and the page looks again every 5 seconds.
            board.Set(new TailnetView("NeedsLogin", Login: "https://login.tailscale.com/a/0123abcd"));
            var (_, login) = await site.GetAsync("/manage/tailscale", cookie);
            var card = Card(login);
            Check(card.StartsWith("<section class=\"attention\"", StringComparison.Ordinal)
                && card.Contains("<a class=\"button\" href=\"https://login.tailscale.com/a/0123abcd\" target=\"_blank\" rel=\"noopener noreferrer\">Sign in to Tailscale</a>", StringComparison.Ordinal)
                && Refresh(login) == "5", card);
            if (dump is { Length: > 0 }) { Directory.CreateDirectory(dump); File.WriteAllText(Path.Combine(dump, "tailnet-login.html"), login); }

            // Signed in, with the rest to do: key expiry on, Tailnet Lock not signed, and access rules that let nothing
            // reach it. The Tailscale login is text.
            const string key = "nodekey:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            board.Set(new TailnetView("Running", Name: "messages-server", DnsName: "messages-server.tail1234.ts.net", Address: "100.64.0.10", Owner: "<b>owner</b>@example.com",
                Expiry: "2027-04-14T12:00:00Z", Lock: "unsigned", NodeKey: key, Rules: "none"));
            var (_, todo) = await site.GetAsync("/manage/tailscale", cookie);
            card = Card(todo);
            Check(card.StartsWith("<section class=\"attention\"", StringComparison.Ordinal) && Refresh(todo) == "30", "a card with things to do");
            Check(card.Contains("&lt;b&gt;owner&lt;/b&gt;@example.com", StringComparison.Ordinal) && !card.Contains("<b>owner", StringComparison.Ordinal), "the Tailscale login was not escaped");
            Check(card.Contains("Keep the server signed in", StringComparison.Ordinal) && card.Contains("href=\"https://login.tailscale.com/admin/machines/100.64.0.10\"", StringComparison.Ordinal)
                && card.Contains("choose Machine settings, then Disable key expiry", StringComparison.Ordinal), "the key expiry step");
            // The signing command behind Show the command, never on the card's face.
            Check(Regex.IsMatch(card, "<details><summary>Show the command</summary><span class=\"copy block\">tailscale lock sign " + key), "the Tailnet Lock command");
            Check(card.Contains("Let your devices reach it", StringComparison.Ordinal) && card.Contains("&quot;dst&quot;: [&quot;100.64.0.10&quot;], &quot;ip&quot;: [&quot;tcp:8787&quot;, &quot;tcp:443&quot;]", StringComparison.Ordinal)
                && card.Contains("href=\"https://login.tailscale.com/admin/acls/file\"", StringComparison.Ordinal), "the access rule to add");
            Check(Regex.Matches(card, ">To do</span>").Count == 3 && card.Contains("<span class=\"v copy\">messages-server</span>", StringComparison.Ordinal), card);
            if (dump is { Length: > 0 }) File.WriteAllText(Path.Combine(dump, "tailnet-todo.html"), todo);

            // Rules that let another person's device reach it too: a thing to do, with the rule to add (the server
            // turns them away all the same).
            board.Set(board.Latest! with { Expiry = "off", Lock = "signed", Rules = "open", Others = 1, Owner = "owner@example.com", Users = 2 });
            card = Card((await site.GetAsync("/manage/tailscale", cookie)).Body);
            Check(card.StartsWith("<section class=\"attention\"", StringComparison.Ordinal) && Regex.Matches(card, ">To do</span>").Count == 1
                && card.Contains("1 device that isn&#39;t yours", StringComparison.Ordinal) && card.Contains("<pre class=\"copy\">", StringComparison.Ordinal), card);
            // Tailscale's default policy, everyone to everything, in a network of two people: to do, said as that
            // rather than as a count of rules.
            board.Set(board.Latest! with { Others = 0, Everyone = true });
            card = Card((await site.GetAsync("/manage/tailscale", cookie)).Body);
            Check(card.Contains("every device on your Tailscale network", StringComparison.Ordinal) && Regex.Matches(card, ">To do</span>").Count == 1, card);
            // The same default in a network of one person's own devices alone: done, and the page says why.
            board.Set(board.Latest! with { Users = 1 });
            card = Card((await site.GetAsync("/manage/tailscale", cookie)).Body);
            Check(!card.StartsWith("<section class=\"attention\"", StringComparison.Ordinal) && !card.Contains(">To do<", StringComparison.Ordinal)
                && card.Contains("Only your own devices are on your Tailscale network", StringComparison.Ordinal), card);
            // A Message Link phone whose key still expires: its own line, by name, with its machine's page.
            board.Set(board.Latest! with { Phones = [new TailnetPhone("messages-pixel", "100.64.0.20", "2027-04-01T00:00:00Z"), new TailnetPhone("messages-galaxy", "100.64.0.21", "off")] });
            card = Card((await site.GetAsync("/manage/tailscale", cookie)).Body);
            Check(card.StartsWith("<section class=\"attention\"", StringComparison.Ordinal) && card.Contains("Keep messages-pixel signed in", StringComparison.Ordinal)
                && card.Contains("href=\"https://login.tailscale.com/admin/machines/100.64.0.20\"", StringComparison.Ordinal) && card.Contains("messages-galaxy stays signed in", StringComparison.Ordinal)
                && Regex.Matches(card, ">To do</span>").Count == 1, card);
            // A Windows PC running Message Link's own Tailscale is named like a phone; the door's system word makes its
            // line say PC, and the phone's keeps phone.
            var listed = TailnetView.Parse("{\"state\":\"Running\",\"phones\":[{\"name\":\"messagelink-desk\",\"address\":\"100.64.0.30\",\"expiry\":\"2027-04-01T00:00:00Z\",\"os\":\"windows\"},"
                + "{\"name\":\"messages-pixel\",\"address\":\"100.64.0.20\",\"expiry\":\"2027-04-01T00:00:00Z\",\"os\":\"android\"},{\"name\":\"messages-galaxy\",\"expiry\":\"off\"}]}");
            Check(listed?.Phones is [{ Pc: true, Os: "windows" }, { Pc: false }, { Pc: false, Os: null }] && listed.PhoneCount == 2, "the door's system word for each device");
            board.Set(board.Latest! with { Phones = listed!.Phones });
            card = Card((await site.GetAsync("/manage/tailscale", cookie)).Body);
            Check(card.Contains("Keep messagelink-desk signed in", StringComparison.Ordinal) && card.Contains("Tailscale signs this PC out on 1 Apr 2027", StringComparison.Ordinal)
                && card.Contains("Tailscale signs this phone out on 1 Apr 2027", StringComparison.Ordinal) && card.Contains("href=\"https://login.tailscale.com/admin/machines/100.64.0.30\"", StringComparison.Ordinal)
                && Regex.Matches(card, ">To do</span>").Count == 2, card);

            // Every step done: no attention, no rule to paste, and no Tailnet Lock line for a network that doesn't use
            // it.
            board.Set(board.Latest! with { Lock = "off", Rules = "yours", Others = 0, Everyone = false, Phones = [new TailnetPhone("messages-galaxy", "100.64.0.21", "off")] });
            var (_, done) = await site.GetAsync("/manage/tailscale", cookie);
            card = Card(done);
            Check(!card.StartsWith("<section class=\"attention\"", StringComparison.Ordinal) && !card.Contains(">To do<", StringComparison.Ordinal)
                && !card.Contains("<pre", StringComparison.Ordinal) && card.Contains("Server stays signed in", StringComparison.Ordinal) && !card.Contains("Tailnet Lock", StringComparison.Ordinal)
                && card.Contains("Use another Tailscale account", StringComparison.Ordinal), card);

            // Signed out by Tailscale while it ran: the page says so and offers to sign in again, with the link as a QR
            // code too.
            board.Set(new TailnetView("NeedsLogin", Login: "https://login.tailscale.com/a/4567efgh", SignedOut: true));
            var (_, again) = await site.GetAsync("/manage/tailscale", cookie);
            card = Card(again);
            Check(card.Contains("Tailscale signed the server out", StringComparison.Ordinal) && card.Contains(">Sign in again</a>", StringComparison.Ordinal)
                && card.Contains("<svg", StringComparison.Ordinal) && Refresh(again) == "5", card);
            // Waiting for its new link, and waiting to be approved.
            board.Set(new TailnetView("NeedsLogin", SignedOut: true));
            Check(Card((await site.GetAsync("/manage/tailscale", cookie)).Body).Contains("Asking Tailscale for a new sign-in link", StringComparison.Ordinal));
            board.Set(new TailnetView("NeedsMachineAuth", Name: "messages-server", Address: "100.64.0.10"));
            card = Card((await site.GetAsync("/manage/tailscale", cookie)).Body);
            Check(card.Contains("Approve the server", StringComparison.Ordinal) && card.Contains("href=\"https://login.tailscale.com/admin/machines/100.64.0.10\"", StringComparison.Ordinal), card);
            board.Set(board.Latest! with { State = "Running", Expiry = "off", Lock = "off", Rules = "yours", Owner = "owner@example.com" });
            var (_, finished) = await site.GetAsync("/manage/tailscale", cookie);
            done = finished;
            if (dump is { Length: > 0 }) File.WriteAllText(Path.Combine(dump, "tailnet-done.html"), done);
            Check(!site.Lines.All.Any(line => line.Contains("owner@example.com", StringComparison.Ordinal) || line.Contains("login.tailscale.com", StringComparison.Ordinal)), "the card's words reached the log");
        }
        Console.WriteLine("PASS The server's page walks the server's owner through the tailnet door: how to turn it on, the sign-in link while one is needed (looking again every 5 s), then key expiry, Tailnet Lock and the access rules, each done or with what to do, and nothing of it in a log");
    }

    private static async Task JoinsAsync()
    {
        await using var site = await Site.StartAsync(Password);
        var (cookie, token) = await SignedInAsync(site);
        var socket = new Uri($"wss://127.0.0.1:{site.Host.Port}{NetworkEndpoint.Target}");
        var patience = TimeSpan.FromSeconds(20);
        // The finish code typed on the device: whatever the page showed, once it showed one.
        var typedOnDevice = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        (Task<JoinedDevice> Asking, Task<string> Shown) Ask(string name)
        {
            var shown = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            return (NetworkEndpoint.JoinAsync(socket, name, "0.0.0-test", code => shown.TrySetResult(code), finishCode: (_, token) => typedOnDevice.Task.WaitAsync(token)), shown.Task);
        }
        async Task<Exception?> Failure(Task task)
        {
            try { await task.WaitAsync(patience); return null; }
            catch (Exception ex) { return ex; }
        }

        var (_, quiet) = await site.GetAsync("/", cookie);
        Check(quiet.Contains("<meta http-equiv=\"refresh\" content=\"30;url=/\">", StringComparison.Ordinal) && !quiet.Replace(ServerPage.JoinScript, "", StringComparison.Ordinal).Contains("wants to join", StringComparison.Ordinal), "the quiet page reloads too often or shows a request");
        var (asking, shown) = Ask("<i>Laptop</i>");
        var code = await shown.WaitAsync(patience);
        await WaitForRequestAsync();
        var (_, body) = await site.GetAsync("/", cookie);
        Check(body.Contains("wants to join", StringComparison.Ordinal) && body.Contains("&lt;i&gt;Laptop&lt;/i&gt;", StringComparison.Ordinal) && !body.Contains("<i>Laptop", StringComparison.Ordinal)
            && body.Contains(code, StringComparison.Ordinal) && body.Contains("<meta http-equiv=\"refresh\" content=\"10;url=/\">", StringComparison.Ordinal),
            "the request is not on the page as text");
        var id = site.Host.Joins.Waiting().Single().Id;
        // Wherever the server's owner is on the page: the request as text for the page's own script, and only for a
        // signed-in browser.
        var (watch, watchBody) = await site.GetAsync(ServerPage.JoinWatchPath, cookie);
        using (var watched = JsonDocument.Parse(watchBody))
        {
            var entry = watched.RootElement.GetProperty("asking").EnumerateArray().Single();
            Check(watch.StatusCode == HttpStatusCode.OK && entry.GetProperty("id").GetString() == id && entry.GetProperty("code").GetString() == code && entry.GetProperty("name").GetString() == "<i>Laptop</i>", "the page's watch did not say who asks");
        }
        Check((await site.GetAsync(ServerPage.JoinWatchPath)).Response.StatusCode == HttpStatusCode.Redirect || (await site.GetAsync(ServerPage.JoinWatchPath)).Response.StatusCode == HttpStatusCode.SeeOther, "the watch answered without a sign-in");
        Check((await site.PostAsync(ServerPage.JoinWatchPath, new Dictionary<string, string> { ["form"] = token }, cookie)).Response.StatusCode == HttpStatusCode.MethodNotAllowed, "the watch took a form");
        var (_, elsewhere) = await site.GetAsync("/log", cookie);
        Check(elsewhere.Contains("id=\"join-ask\"", StringComparison.Ordinal) && elsewhere.Contains("<script>" + ServerPage.JoinScript + "</script>", StringComparison.Ordinal), "a request is not watched for away from the front page");
        // The PC's browser, sent to the request; it goes through the sign-in as any link to a place does.
        var (toReview, _) = await site.GetAsync("/?section=join", cookie);
        Check(toReview.StatusCode == HttpStatusCode.SeeOther && toReview.Headers.Location?.OriginalString == ServerPage.JoinReviewPath, "a link to the request went elsewhere");
        var (toOne, _) = await site.GetAsync(ServerPage.JoinReviewPath, cookie);
        Check(toOne.StatusCode == HttpStatusCode.SeeOther && toOne.Headers.Location?.OriginalString == "/joins/approve?id=" + Uri.EscapeDataString(id), "the one request waiting was not opened");
        // Approving shows the code to match and asks for the password; none lets nobody in.
        var (ask, askBody) = await site.GetAsync("/joins/approve?id=" + Uri.EscapeDataString(id), cookie);
        Check(ask.StatusCode == HttpStatusCode.OK && askBody.Contains(code, StringComparison.Ordinal) && askBody.Contains("type=\"password\"", StringComparison.Ordinal)
            && askBody.Contains("Let &lt;i&gt;Laptop&lt;/i&gt; join?", StringComparison.Ordinal) && site.Host.Devices.Count == 0, "approving did not ask first");
        // MESSAGELINK_PAGE_DUMP=<folder> keeps these as a browser got them too, with the logo, to look at.
        if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } dump)
        {
            Directory.CreateDirectory(dump);
            File.WriteAllText(Path.Combine(dump, "joining.html"), body);
            File.WriteAllText(Path.Combine(dump, "approve.html"), askBody);
            var (logo, _) = await site.GetAsync("/logo.png");
            File.WriteAllBytes(Path.Combine(dump, "logo.png"), await logo.Content.ReadAsByteArrayAsync());
        }
        var (noPassword, _) = await site.PostAsync("/joins/approve", new Dictionary<string, string> { ["form"] = token, ["id"] = id }, cookie);
        Check(noPassword.StatusCode == HttpStatusCode.Unauthorized && site.Host.Devices.Count == 0 && !asking.IsCompleted, "a device was let in without the password");
        site.Clock.Now += PairingCodes.LongestWait;
        var (approved, approvedBody) = await site.PostAsync("/joins/approve", new Dictionary<string, string> { ["form"] = token, ["id"] = id, ["password"] = Password }, cookie);
        // The finish code is on the answer itself (no address carries it), and the device joins once it is typed there.
        var finishShown = Regex.Match(approvedBody, "<p class=\"code\">([" + JoinMatch.Alphabet + "]{3}-[" + JoinMatch.Alphabet + "]{3})</p>");
        Check(approved.StatusCode == HttpStatusCode.OK && finishShown.Success && approved.Headers.Location is null && approvedBody.Contains("type this finish code", StringComparison.Ordinal)
            && site.Host.Devices.Count == 0 && !asking.IsCompleted, "the page's approval did not show a finish code first");
        Check(approvedBody.Contains("data-copy-code=\"" + finishShown.Groups[1].Value + "\">Copy</button>", StringComparison.Ordinal), "the finish code has no Copy button");
        if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } dumped) File.WriteAllText(Path.Combine(dumped, "approved.html"), approvedBody);
        typedOnDevice.SetResult(finishShown.Groups[1].Value);
        var joined = await asking.WaitAsync(patience);
        Check(site.Host.Devices.Authenticate(joined.Token) == joined.DeviceId, "the page's approval did not pair the device");
        Check((await site.GetAsync("/?done=joined", cookie)).Body.Contains("The device joined.", StringComparison.Ordinal));
        var (again, _) = await site.GetAsync("/joins/approve?id=" + Uri.EscapeDataString(id), cookie);
        Check(again.StatusCode == HttpStatusCode.SeeOther && again.Headers.Location?.OriginalString == "/?done=join_gone", "an answered request could be approved again");

        // Denying is the page's form: not a link, not a form without its token.
        site.Clock.Now += JoinRequests.SourceSpacing;
        var (declined, declinedShown) = Ask("Stranger");
        var strangerCode = await declinedShown.WaitAsync(patience);
        await WaitForRequestAsync();
        var strangerId = site.Host.Joins.Waiting().Single().Id;
        Check((await site.GetAsync("/joins/deny?id=" + Uri.EscapeDataString(strangerId), cookie)).Response.StatusCode == HttpStatusCode.MethodNotAllowed, "a link denied a request");
        Check((await site.PostAsync("/joins/deny", new Dictionary<string, string> { ["id"] = strangerId }, cookie)).Response.StatusCode == HttpStatusCode.Forbidden && !declined.IsCompleted,
            "a form without its token denied a request");
        var (denied, _) = await site.PostAsync("/joins/deny", new Dictionary<string, string> { ["form"] = token, ["id"] = strangerId }, cookie);
        Check(denied.StatusCode == HttpStatusCode.SeeOther && denied.Headers.Location?.OriginalString == "/?done=declined" && await Failure(declined) is JoinDeclinedException && site.Host.Devices.Count == 1,
            "the page's denial did not turn the device away");
        Check(site.Lines.All.Contains("server join approved via=page") && site.Lines.All.Contains("server join declined via=page")
            && !site.Lines.All.Any(line => line.Contains("Laptop", StringComparison.Ordinal) || line.Contains("Stranger", StringComparison.Ordinal) || line.Contains(code, StringComparison.Ordinal)
                || line.Contains(strangerCode, StringComparison.Ordinal) || line.Contains(finishShown.Groups[1].Value, StringComparison.Ordinal)),
            "the page's answers were not logged as words alone");
        Check((await site.GetAsync("/joins/pause", cookie)).Response.StatusCode == HttpStatusCode.MethodNotAllowed);
        Check((await site.PostAsync("/joins/pause", new Dictionary<string, string> { ["paused"] = "yes" }, cookie)).Response.StatusCode == HttpStatusCode.Forbidden);
        Check((await site.PostAsync("/joins/pause", new Dictionary<string, string> { ["form"] = token, ["paused"] = "yes" }, cookie)).Response.StatusCode == HttpStatusCode.SeeOther);
        Check(site.Host.Joins.Paused && File.Exists(Path.Combine(site.Keys, "join-requests-paused")));
        Check(new JoinRequests(site.Clock, _ => { }, Path.Combine(site.Keys, "join-requests-paused")).Paused, "a restart lost the server's owner's pause");
        site.Clock.Now += JoinRequests.UnansweredSpacing;
        Check(site.Host.Joins.Admit(IPAddress.Loopback, out _) == JoinRequests.Admission.Paced);
        var (_, pausedPage) = await site.GetAsync("/", cookie);
        Check(pausedPage.Contains("name=\"paused\" value=\"no\"><button type=\"submit\" class=\"switch\" role=\"switch\" aria-checked=\"false\" aria-label=\"Requests to join\">", StringComparison.Ordinal), "the switch doesn't show the pause");
        await site.PostAsync("/joins/pause", new Dictionary<string, string> { ["form"] = token, ["paused"] = "no" }, cookie);
        Check(!site.Host.Joins.Paused && !File.Exists(Path.Combine(site.Keys, "join-requests-paused")));
        Console.WriteLine("PASS The server's page answers requests to join: shown as text with their code and address (the page reloading every 10 s while one waits), approved only after the code is shown and with the password itself denied only by the page's own form");
        async Task WaitForRequestAsync()
        {
            using var timeout = new CancellationTokenSource(patience);
            while (site.Host.Joins.Waiting().Count == 0) await Task.Delay(10, timeout.Token);
        }
    }

    // The Backups card: the folder and how the backup stands, the backup's password set only with the page's own and
    // twice the same, Back up now; then Restore from a backup, offered only with no account signed in, asking that the
    // old server is off, refusing a wrong password with nothing kept, showing the review and starting the server again
    // with a plan; and Reset server only with RESET typed and the page's password. The password typed once (to sign in,
    // or on a step) stands for the steps that ask for it again for PasswordGrace, so adding a device asks for it once;
    // after that the field is back, a form sent without it is asked again rather than counted as a wrong try, and a
    // wrong password starts nothing. The rule itself (PasswordAgain), on a clock of its own: when a
    // step asks, and what an empty field sent to it comes to.
    private static void PasswordAgainRule()
    {
        var clock = new Clock();
        var rule = new PasswordAgain(clock) { Grace = TimeSpan.FromMinutes(10) };
        const string step = "remove";
        PasswordAgain.Answer Judge(string? session, string presented = "", bool onThisPc = false) => rule.Judge(session, onThisPc, step, presented);

        // Not signed in, or signed in without typing it: asked, and an empty field is asked for rather than tried.
        Check(rule.Asks(null, false, step) && rule.Asks("a", false, step) && Judge("a") == PasswordAgain.Answer.Asked && Judge("a", "typed") == PasswordAgain.Answer.Check, "a session that never typed it");
        // Typed (a sign-in, or a right password on a step): given for the grace, to that session only, and never for
        // signing in.
        rule.Typed("a");
        Check(!rule.Asks("a", false, step) && Judge("a") == PasswordAgain.Answer.Given && Judge("a", "anything") == PasswordAgain.Answer.Given, "the grace did not start");
        Check(rule.Asks("b", false, step) && rule.Asks(null, false, step), "the grace reached another session");
        Check(rule.Asks("a", false, PasswordAgain.SignIn) && rule.Judge("a", true, PasswordAgain.SignIn, "") != PasswordAgain.Answer.Given, "a sign-in was taken as given");
        // A step that hands over the server (a device, a restore, a reset, push, Tailscale) asks every time: the
        // session cookie is sent to every port on the server's host, so a copied one must not be enough for these
        // inside the grace, or inside setup's window.
        rule.Typed("setup-everytime", TimeSpan.FromHours(1));
        foreach (var everyTime in PasswordAgain.EveryTime)
            Check(rule.Asks("a", false, everyTime) && rule.Judge("a", false, everyTime, "") == PasswordAgain.Answer.Asked && rule.Asks("setup-everytime", false, everyTime),
                everyTime + " was taken as given inside the grace");
        Check(PasswordAgain.EveryTime.SetEquals([PasswordAgain.Pair, PasswordAgain.Phone, PasswordAgain.Join, PasswordAgain.Restore, PasswordAgain.Reset, PasswordAgain.Push, PasswordAgain.TailnetOAuth]),
            "the steps asked every time changed");
        clock.Now += TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1);
        Check(!rule.Asks("a", false, step), "the grace ended early");
        // Past it: asked again, and the form drawn without the field and sent now is asked for, not a wrong try.
        clock.Now += TimeSpan.FromSeconds(1);
        Check(rule.Asks("a", false, step) && Judge("a") == PasswordAgain.Answer.Asked && Judge("a", "typed") == PasswordAgain.Answer.Check, "the grace outlived itself");
        // Typing it again starts it again.
        rule.Typed("a");
        clock.Now += TimeSpan.FromMinutes(9);
        Check(!rule.Asks("a", false, step), "a right password on a step did not start the grace again");

        // Setup's longer window: kept past the grace, and a step inside it never shortens it to the grace.
        rule.Typed("setup", TimeSpan.FromHours(1));
        clock.Now += TimeSpan.FromMinutes(30);
        rule.Typed("setup");
        clock.Now += TimeSpan.FromMinutes(29);
        Check(!rule.Asks("setup", false, step), "a step shortened setup's window");
        clock.Now += TimeSpan.FromMinutes(1);
        Check(rule.Asks("setup", false, step), "setup's window outlived itself");

        // The PC's own browser (DesktopTrust): only on this PC, only signed in, never for signing in.
        rule.DesktopTrust = true;
        Check(!rule.Asks("c", true, step) && Judge("c", onThisPc: true) == PasswordAgain.Answer.Given && !rule.Asks("c", true, PasswordAgain.Pair), "this PC's signed-in browser was asked");
        Check(rule.Asks("c", false, step) && rule.Asks(null, true, step) && rule.Asks("c", true, PasswordAgain.SignIn), "desktop trust reached past this PC's signed-in browser");
        rule.DesktopTrust = false;
        Check(rule.Asks("c", true, step), "this PC was trusted on a server that isn't the PC's own");

        // A grace of zero asks every time; the remembered sessions stay bounded.
        var none = new PasswordAgain(clock) { Grace = TimeSpan.Zero };
        none.Typed("a");
        Check(none.Asks("a", false, step), "a zero grace gave the password");
        for (var index = 0; index <= PasswordAgain.MaxSessions; index++)
        {
            clock.Now += TimeSpan.FromTicks(1);
            rule.Typed("s" + index);
        }
        Check(!rule.Asks("s" + PasswordAgain.MaxSessions, false, step) && rule.Asks("s0", false, step), "the newest session was dropped, or the oldest kept past the bound");
        // Full, a session already there typing again drops nobody.
        rule.Typed("s" + PasswordAgain.MaxSessions);
        Check(!rule.Asks("s1", false, step), "a session typing again pushed out another");
        Console.WriteLine("PASS Password again: given for the grace after a sign-in or a right password, to that session only; setup's longer window never shortened; this PC's signed-in browser only with DesktopTrust; signing in always asked; an empty field past the grace is asked, not tried");
    }

    private static async Task PasswordGraceAsync()
    {
        var grace = TimeSpan.FromMinutes(10);
        await using var site = await Site.StartAsync(Password, passwordGrace: grace);
        var (cookie, token) = await SignedInAsync(site);
        static bool Asks(string html) => html.Contains("type=\"password\"", StringComparison.Ordinal);

        // Just signed in, inside the grace: Add a PC still asks (PasswordAgain.EveryTime), and an empty form sent to it
        // is asked for, not counted as a wrong try. The grace itself is PasswordAgainRule's.
        var (_, ask) = await site.GetAsync("/pair", cookie);
        Check(Asks(ask) && ask.Contains("asked for again", StringComparison.Ordinal), "a fresh sign-in was not asked for the password to add a PC");
        var codes = site.Lines.Count("^server pairing code=");
        var (empty, emptyBody) = await site.PostAsync("/pair", new Dictionary<string, string> { ["form"] = token, ["password"] = "" }, cookie);
        Check(empty.StatusCode == HttpStatusCode.Unauthorized && emptyBody.Contains("Enter the server password.", StringComparison.Ordinal) && site.Lines.Count("^server pairing code=") == codes
            && !site.Lines.All.Any(line => line.StartsWith("server page password outcome=wrong", StringComparison.Ordinal)), "an empty form inside the grace made a code or counted as a wrong try");

        // A wrong password makes nothing; the right one makes the code, and the next asks again.
        var (wrong, _) = await site.PostAsync("/pair", new Dictionary<string, string> { ["form"] = token, ["password"] = "not it at all" }, cookie);
        site.Clock.Now += PairingCodes.LongestWait;
        Check(wrong.StatusCode == HttpStatusCode.Unauthorized && site.Lines.Count("^server pairing code=") == codes, "a wrong password made a code");
        var (right, _) = await site.PostAsync("/pair", new Dictionary<string, string> { ["form"] = token, ["password"] = Password }, cookie);
        Check(right.StatusCode == HttpStatusCode.OK && site.Lines.Count("^server pairing code=") == codes + 1 && Asks((await site.GetAsync("/pair", cookie)).Body),
            "the password typed for a code stood for the next");
        Console.WriteLine("PASS Add a PC asks for the password every time, inside the grace too; an empty form is asked again uncounted, and a wrong password makes nothing");
    }

    // The Windows server's page on its own PC: Message Link's one-time code signs a browser on this PC in, the password
    // is not asked again there, and the backups go to a folder the person types.
    private static async Task DesktopAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-page-desktop-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "chosen");
        Directory.CreateDirectory(folder);
        var paths = new MessageLink.Server.Backup.ServerBackupPaths(Path.Combine(root, "data"), Path.Combine(root, "keys")) { HistoryFile = Path.Combine(root, "data", "Server", "history.db") };
        Check(paths.History == Path.Combine(root, "data", "Server", "history.db") && new MessageLink.Server.Backup.ServerBackupPaths("/data", "/keys").History == Path.Combine("/data", "history.db"),
            "the whole history's place");
        Directory.CreateDirectory(paths.Data);
        var service = new MessageLink.Server.Backup.ServerBackupService(paths, new StateImportChecks.Protector(), null, null, "9.9.9", _ => { });
        var backups = new ServerPageBackups(service, _ => Task.FromResult(0), _ => Task.FromResult((0, 0, false)), _ => false);
        try
        {
            var offered = new List<string?>();
            await using var site = await Site.StartAsync(Password, backups: backups, desktopTrust: true, onceSignIn: code => { offered.Add(code); return code == "the-code"; });
            // A wrong code is the sign-in form; the right one signs this browser in.
            var wrong = await site.GetAsync("/login?once=guess");
            Check(wrong.Response.StatusCode == HttpStatusCode.OK && CookieOf(wrong.Response) is null && site.Lines.All.Contains("server page sign_in outcome=once_refused"));
            var signedIn = await site.GetAsync("/login?once=the-code");
            Check(signedIn.Response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.SeeOther or HttpStatusCode.Found && CookieOf(signedIn.Response) is { } cookie
                && site.Lines.All.Contains("server page sign_in outcome=signed_in via=once"), "the one-time code did not sign in");
            var session = CookieOf(signedIn.Response)!;
            // A code that reaches a browser already signed in is spent all the same, so one left in its history is
            // never good.
            var again = await site.GetAsync("/login?once=spare", session);
            Check(again.Response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.SeeOther or HttpStatusCode.Found && offered.Contains("spare"), "a signed-in browser left its code unspent");
            var (_, home) = await site.GetAsync("/", session);
            var token = TokenOf(home);
            // No folder yet: the card's Location line says so, in the warning style, and opens the Backup location
            // screen: a folder on this server, a network share (its sign-in on Connect), or a path typed.
            var (_, backupsPage) = await site.GetAsync("/manage/backups", session);
            Check(backupsPage.Contains("Choose a folder on this server or a network share", StringComparison.Ordinal) && service.Folder is null && !backupsPage.Contains("http-equiv=\"refresh\"", StringComparison.Ordinal)
                && Regex.IsMatch(backupsPage, "<a class=\"row go need\" href=\"/backups/location\"[^>]*>.*?Location</div><span class=\"v warn\"><i class=\"dot wait\"></i>Not set</span>")
                && !backupsPage.Contains("name=\"folder\"", StringComparison.Ordinal) && !backupsPage.Contains("share_password", StringComparison.Ordinal), "the card's Location line");
            var (_, locationPage) = await site.GetAsync("/backups/location", session);
            Check(locationPage.Contains(">Folder on this server<", StringComparison.Ordinal) && locationPage.Contains("href=\"/backups/browse\"", StringComparison.Ordinal)
                && locationPage.Contains("href=\"/backups/connect\"", StringComparison.Ordinal) && locationPage.Contains("<summary>Enter a path instead</summary>", StringComparison.Ordinal)
                && locationPage.Contains("name=\"folder\"", StringComparison.Ordinal) && !locationPage.Contains(">In use<", StringComparison.Ordinal)
                && locationPage.Contains("aria-label=\"Back to Backups\"", StringComparison.Ordinal) && !locationPage.Contains("Docker", StringComparison.Ordinal), "the location screen");
            var (_, connectPage) = await site.GetAsync("/backups/connect", session);
            Check(connectPage.Contains("name=\"share_password\" type=\"password\"", StringComparison.Ordinal) && connectPage.Contains("<summary>Domain</summary>", StringComparison.Ordinal)
                && !connectPage.Contains("name=\"share\"", StringComparison.Ordinal) && !connectPage.Contains("Check and use share", StringComparison.Ordinal) && connectPage.Contains(">Connect<", StringComparison.Ordinal)
                && connectPage.Contains("aria-label=\"Back to Backup location\"", StringComparison.Ordinal), "Connect asks only for the sign-in");
            // A server name that isn't one is said on Connect, with what was typed kept but never the password.
            var invalidShare = await site.PostAsync("/backups/connect", new Dictionary<string, string> { ["form"] = token, ["server"] = "smb://invalid", ["user"] = "fixture-user", ["domain"] = "",
                ["share_password"] = "fixture-secret-not-for-response" }, session);
            Check(invalidShare.Response.StatusCode == HttpStatusCode.BadRequest && invalidShare.Body.Contains("Enter the file server&#39;s name or address", StringComparison.Ordinal)
                && invalidShare.Body.Contains("value=\"fixture-user\"", StringComparison.Ordinal) && !invalidShare.Body.Contains("fixture-secret", StringComparison.Ordinal), "an invalid file server");
            // A drive that isn't there is refused, and said on the location screen with what was typed still in the
            // box, open.
            var absent = "ZYXWVUTSRQPONMLKJIHGFED".First(letter => !Directory.Exists(letter + ":\\")) + ":\\Backups";
            var missing = await site.PostAsync("/backups", new Dictionary<string, string> { ["form"] = token, ["do"] = "folder", ["folder"] = absent }, session);
            var said = missing.Response.Headers.Location?.OriginalString ?? "";
            Check(said.StartsWith("/backups/location?done=missing&tried=", StringComparison.Ordinal) && service.Folder is null, "a drive that is not there was taken: " + said);
            var (_, answered) = await site.GetAsync(said, session);
            Check(answered.Contains("share isn&#39;t available", StringComparison.Ordinal) && answered.Contains("value=\"" + absent + "\"", StringComparison.Ordinal)
                && answered.Contains("<details class=\"fold\" open>", StringComparison.Ordinal), "the refusal is not on the location screen, with the path kept");
            // From the walkthrough it stays in the walkthrough: no back arrow out of it, and its forms carry its place.
            var inSteps = await site.PostAsync("/backups", new Dictionary<string, string> { ["form"] = token, ["do"] = "folder", ["folder"] = absent, ["from"] = "steps" }, session);
            Check(inSteps.Response.Headers.Location?.OriginalString.StartsWith("/backups/location?done=missing&tried=", StringComparison.Ordinal) == true
                && inSteps.Response.Headers.Location.OriginalString.EndsWith("&from=steps", StringComparison.Ordinal), "the walkthrough lost its place");
            var (_, stepAnswer) = await site.GetAsync(inSteps.Response.Headers.Location!.OriginalString, session);
            Check(stepAnswer.Contains("name=\"from\" value=\"steps\"", StringComparison.Ordinal) && stepAnswer.Contains("share isn&#39;t available", StringComparison.Ordinal)
                && !stepAnswer.Contains("aria-label=\"Back to", StringComparison.Ordinal) && stepAnswer.Contains("href=\"/welcome?step=backups#backups\"", StringComparison.Ordinal), "the walkthrough's location screen");
            // A folder not made yet, on a drive that is there, is made.
            var made = Path.Combine(root, "made", "for backups");
            Check((await site.PostAsync("/backups", new Dictionary<string, string> { ["form"] = token, ["do"] = "folder", ["folder"] = made }, session)).Response.Headers.Location?.OriginalString.Contains("done=backup_folder#", StringComparison.Ordinal) == true
                && Directory.Exists(made) && service.Folder == made && Directory.GetFiles(made).Length == 0, "a new folder was not made, or its write check was left in it");
            var chosen =await site.PostAsync("/backups", new Dictionary<string, string> { ["form"] = token, ["do"] = "folder", ["folder"] = folder }, session);
            Check(chosen.Response.Headers.Location?.OriginalString.Contains("done=backup_folder#", StringComparison.Ordinal) == true && service.Folder == folder
                && new MessageLink.Server.Backup.ServerBackupService(paths, new StateImportChecks.Protector(), null, null, "9.9.9", _ => { }).Folder == folder, "the chosen folder was not taken and kept");
            // Back on Backups the notice names the place, and the Location line shows it, as a folder on this server.
            var (_, chosenCard) = await site.GetAsync(chosen.Response.Headers.Location!.OriginalString, session);
            Check(chosenCard.Contains("Backups go to " + WebUtility.HtmlEncode(folder) + " now.", StringComparison.Ordinal)
                && chosenCard.Contains("<small class=\"mono\">" + WebUtility.HtmlEncode(folder) + "</small></div><span class=\"v\">Folder on this server</span>", StringComparison.Ordinal), "the chosen place on the card");
            var (_, inUse) = await site.GetAsync("/backups/location", session);
            Check(inUse.Contains(">In use<", StringComparison.Ordinal) && inUse.Contains("No backups yet", StringComparison.Ordinal) && inUse.Contains(">Choose a new location<", StringComparison.Ordinal)
                && inUse.Contains("href=\"/backups/browse?path=" + WebUtility.HtmlEncode(Uri.EscapeDataString(folder)) + "\"", StringComparison.Ordinal), "the location screen with a folder in use");
            // Test: the folder in use gets a new choice's check, leaves nothing behind, and says so on the location
            // screen; one gone since says that.
            Check(inUse.Contains("name=\"do\" value=\"test\" class=\"quiet\" aria-label=\"Test the backup folder\">Test</button>", StringComparison.Ordinal), "no Test on the folder in use");
            var tested = await site.PostAsync("/backups", new Dictionary<string, string> { ["form"] = token, ["do"] = "test" }, session);
            Check(tested.Response.Headers.Location?.OriginalString == "/backups/location?tested=ok" && Directory.GetFiles(folder).Length == 0, "test: " + tested.Response.Headers.Location);
            var (_, testedPage) = await site.GetAsync("/backups/location?tested=ok", session);
            Check(testedPage.Contains("<p class=\"notice good\" role=\"status\">", StringComparison.Ordinal) && testedPage.Contains("The folder works.", StringComparison.Ordinal), "the test's success isn't shown");
            Directory.Delete(folder);
            var testedGone = await site.PostAsync("/backups", new Dictionary<string, string> { ["form"] = token, ["do"] = "test" }, session);
            Check(testedGone.Response.Headers.Location?.OriginalString == "/backups/location?tested=missing" && !Directory.Exists(folder), "a test of a folder gone: " + testedGone.Response.Headers.Location);
            var (_, goneTestPage) = await site.GetAsync("/backups/location?tested=missing", session);
            Check(goneTestPage.Contains("<p class=\"notice bad\" role=\"status\">", StringComparison.Ordinal) && goneTestPage.Contains("isn&#39;t there anymore", StringComparison.Ordinal), "the test's failure isn't shown");
            Directory.CreateDirectory(folder);
            // The password asked again is taken as given on this PC: the form leaves it out, and the step goes ahead
            // with none.
            var (_, ask) = await site.GetAsync("/backups/password", session);
            Check(!ask.Contains("Server password", StringComparison.Ordinal) && !ask.Contains("type=\"password\" autocomplete=\"current-password\"", StringComparison.Ordinal)
                && ask.Contains("name=\"backup\"", StringComparison.Ordinal), "the form still asks for the page's password");
            var set = await site.PostAsync("/backups/password", new Dictionary<string, string> { ["form"] = token, ["backup"] = "backup password", ["again"] = "backup password", ["password"] = "" }, session);
            Check(set.Response.StatusCode == HttpStatusCode.SeeOther && service.HasPassword, "the backup's password was not set on this PC without the page's");
            // Linux and Docker can also keep an explicit destination; no host configuration is needed for SMB.
            Check(new MessageLink.Server.Backup.ServerBackupService(paths, new StateImportChecks.Protector(), folder, null, "9.9.9", _ => { }).ChooseFolder(folder) == "chosen");
        }
        finally { try { Directory.Delete(root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

        // The Windows server's Tailscale card is a switch, in Windows words: no install setting to edit, and turning it
        // on or off is the host's.
        var turned = new List<bool>();
        var board = new TailnetBoard(false);
        board.Turn = on => { turned.Add(on); board.SetEnabled(on); return true; };
        var asked = new List<string>();
        await using (var windows = await Site.StartAsync(Password, tailnet: board, desktopTrust: true, onceSignIn: code => code == "the-code", desktopSignIn: service => { asked.Add(service); return true; }))
        {
            var cookie = CookieOf((await windows.GetAsync("/login?once=the-code")).Response)!;
            var (_, front) = await windows.GetAsync("/manage/tailscale", cookie);
            Check(front.Contains("Turn on Tailscale", StringComparison.Ordinal) && !front.Contains("MESSAGES_TAILNET", StringComparison.Ordinal) && front.Contains("nothing else to install", StringComparison.Ordinal),
                "the Windows card is not a switch in Windows words");
            var on = await windows.PostAsync("/tailnet/turn", new Dictionary<string, string> { ["form"] = TokenOf(front), ["do"] = "on" }, cookie);
            Check(on.Response.StatusCode == HttpStatusCode.SeeOther && turned.SequenceEqual([true]) && board.Enabled);
            var (_, after) = await windows.GetAsync("/manage/tailscale", cookie);
            Check(after.Contains("Turn off Tailscale", StringComparison.Ordinal) && after.Contains("Starting Tailscale", StringComparison.Ordinal));
            var off = await windows.PostAsync("/tailnet/turn", new Dictionary<string, string> { ["form"] = TokenOf(after), ["do"] = "off" }, cookie);
            Check(off.Response.StatusCode == HttpStatusCode.SeeOther && turned.SequenceEqual([true, false]) && !board.Enabled);
            // Connect on the Accounts card opens the native sign-in on this desktop, for the four services and nothing
            // else.
            (_, after) = await windows.GetAsync("/", cookie);
            Check(after.Contains("aria-label=\"Connect: Messenger\">Connect</button>", StringComparison.Ordinal) && after.Contains("aria-label=\"Connect: Google Voice\">Connect</button>", StringComparison.Ordinal),
                "no Connect buttons in the lines of this PC's page");
            // A connected service has no Connect: its sign-in is in its own menu, and nothing waits below the lines.
            Check(!after.Contains("Connect: Instagram", StringComparison.Ordinal) && after.Contains("class=\"item\" aria-label=\"Sign in again: ", StringComparison.Ordinal)
                && !after.Contains("Connect another service", StringComparison.Ordinal) && !after.Contains("opens the service", StringComparison.Ordinal), "the Connect buttons with an account connected");
            var connect = await windows.PostAsync("/signin/desktop", new Dictionary<string, string> { ["form"] = TokenOf(after), ["service"] = "messenger" }, cookie);
            Check(connect.Response.Headers.Location?.OriginalString.Contains("done=desktop_sign_in#", StringComparison.Ordinal) == true && asked.SequenceEqual(["messenger"]));
            await windows.PostAsync("/signin/desktop", new Dictionary<string, string> { ["form"] = TokenOf(after), ["service"] = "--quit" }, cookie);
            Check(asked.Count == 1 && windows.Lines.All.Contains("server page desktop sign_in service=messenger outcome=opened"), "an unknown service was asked for");
            Check(LaunchCommand.Parse(["--sign-in=messenger"]) is { Action: LaunchAction.SignIn, Service: "messenger" } && LaunchCommand.Parse(["--sign-in=cmd"]) is null
                && LaunchCommand.SignInArgument("google-voice") == "--sign-in=google-voice", "the sign-in argument");
            Check(!MessageLink.Server.Windows.ServerNetwork.AskMessagesToSignIn("messenger", _ => { }), "a sign-in was asked of a Message Link that is not beside the program");
        }
        // The account-aware sign-in (the shipping Windows server): each form in the lines posts the slot the host takes
        // for it, Google Voice's first number ("new") included.
        var slots = new List<(string Service, string? Slot)>();
        await using (var chooser = await Site.StartAsync(Password, desktopTrust: true, onceSignIn: code => code == "the-code", desktopSignIn: _ => false,
            desktopAccountSignIn: (service, slot, _) => { slots.Add((service, slot)); return Task.FromResult(MessageLink.App.Services.NativeAuthenticationStart.Started); },
            admin: new Admin { Accounts = [new(ServerAccountProviders.Messenger, ServerAccountStates.Connected, true)] }))
        {
            var cookie = CookieOf((await chooser.GetAsync("/login?once=the-code")).Response)!;
            var (_, page) = await chooser.GetAsync("/", cookie);
            // MESSAGELINK_PAGE_DUMP=<folder> keeps this PC's Accounts card, to look at.
            if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } dump) { Directory.CreateDirectory(dump); File.WriteAllText(Path.Combine(dump, "windows-accounts.html"), page); }
            var forms =Regex.Matches(page, "<form method=\"post\" action=\"/signin/desktop\"><input type=\"hidden\" name=\"form\" value=\"([^\"]*)\"><input type=\"hidden\" name=\"account\" value=\"([^\"]*)\">"
                + "<button type=\"submit\" name=\"service\" value=\"([^\"]*)\" class=\"(?:item|quiet)\" aria-label=\"([^\":]*):")
                .Select(m => (Action: m.Groups[4].Value + " " + m.Groups[3].Value, Token: WebUtility.HtmlDecode(m.Groups[1].Value), Slot: m.Groups[2].Value, Service: m.Groups[3].Value)).ToArray();
            (string, string)[] expected = [("Connect google-messages", "legacy"), ("Sign in again messenger", "legacy"), ("Add account messenger", "new"), ("Connect google-voice", "new"), ("Connect instagram", "legacy")];
            Check(forms.Select(form => (form.Action, form.Slot)).SequenceEqual(expected), "the lines' sign-in forms: " + string.Join(", ", forms.Select(form => form.Action + "=" + form.Slot)));
            foreach (var form in forms)
                await chooser.PostAsync("/signin/desktop", new Dictionary<string, string> { ["form"] = form.Token, ["service"] = form.Service, ["account"] = form.Slot }, cookie);
            Check(slots.SequenceEqual(forms.Select(form => (form.Service, (string?)form.Slot))), "a rendered form's slot did not reach the host");
        }
        // A click while a sign-in window is open says so, apart from one that couldn't open; and the Windows page's
        // sign-in asks for no password, which nobody chose there, only where to open it from.
        var answer = MessageLink.App.Services.NativeAuthenticationStart.Busy;
        MessageLink.App.Services.AccountRefusedException? refusing = null;
        await using (var busy = await Site.StartAsync(Password, desktopTrust: true, onceSignIn: code => code == "the-code", desktopSignIn: _ => false,
            desktopAccountSignIn: (_, _, _) => refusing is { } refused ? Task.FromException<MessageLink.App.Services.NativeAuthenticationStart>(refused) : Task.FromResult(answer)))
        {
            var cookie = CookieOf((await busy.GetAsync("/login?once=the-code")).Response)!;
            var (_, page) = await busy.GetAsync("/", cookie);
            var form = Regex.Match(page, "<form method=\"post\" action=\"/signin/desktop\"><input type=\"hidden\" name=\"form\" value=\"([^\"]*)\"><input type=\"hidden\" name=\"account\" value=\"([^\"]*)\"><button type=\"submit\" name=\"service\" value=\"messenger\"");
            Check(form.Success, "no Messenger Connect on this PC's page");
            var fields = new Dictionary<string, string> { ["form"] = WebUtility.HtmlDecode(form.Groups[1].Value), ["service"] = "messenger", ["account"] = form.Groups[2].Value };
            var clicked = await busy.PostAsync("/signin/desktop", fields, cookie);
            var location = clicked.Response.Headers.Location?.OriginalString ?? "";
            Check(location.Contains("done=desktop_sign_in_busy#", StringComparison.Ordinal) && busy.Lines.All.Contains("server page desktop sign_in service=messenger outcome=busy"), "a busy click: " + location);
            var (_, told) = await busy.GetAsync(location, cookie);
            Check(told.Contains("A sign-in is already in progress on this PC. Finish it, or try again in a minute.", StringComparison.Ordinal), "the busy click was not said");
            answer = MessageLink.App.Services.NativeAuthenticationStart.Refused;
            (_, page) = await busy.GetAsync("/", cookie);
            fields["form"] = WebUtility.HtmlDecode(Regex.Match(page, "name=\"form\" value=\"([^\"]*)\"").Groups[1].Value);
            location = (await busy.PostAsync("/signin/desktop", fields, cookie)).Response.Headers.Location?.OriginalString ?? "";
            Check(location.Contains("done=desktop_sign_in_failed#", StringComparison.Ordinal) && busy.Lines.All.Contains("server page desktop sign_in service=messenger outcome=failed"), "a refused click: " + location);
            // The account chosen refusing the sign-in (an older Google pairing with no identity, on Add account): its
            // own sentence, not "open it from Start".
            refusing = new MessageLink.App.Services.AccountRefusedException(MessageLink.App.Services.AccountRefusal.GoogleNoIdentity);
            (_, page) = await busy.GetAsync("/", cookie);
            fields["form"] = WebUtility.HtmlDecode(Regex.Match(page, "name=\"form\" value=\"([^\"]*)\"").Groups[1].Value);
            location = (await busy.PostAsync("/signin/desktop", fields, cookie)).Response.Headers.Location?.OriginalString ?? "";
            Check(location.Contains("done=account_refused_google_no_identity#", StringComparison.Ordinal)
                && busy.Lines.All.Contains("server page desktop sign_in service=messenger outcome=account_refused reason=google_no_identity"), "an account refusal's click: " + location);
            (_, told) = await busy.GetAsync(location, cookie);
            Check(told.Contains("The existing Google Messages pairing has no stable account identity. Adding another account is unavailable with this pairing.", StringComparison.Ordinal)
                && !told.Contains("couldn't be opened on this PC", StringComparison.Ordinal), "the account refusal was not said");
            Check(!(await busy.GetAsync("/?done=account_refused_not-a-word", cookie)).Body.Contains("account_refused", StringComparison.Ordinal), "an unknown refusal word was shown");
            var (_, login) = await busy.GetAsync("/login");
            Check(login.Contains("Sign in to Message Link Server", StringComparison.Ordinal) && login.Contains("Open this page from Message Link on this PC.", StringComparison.Ordinal)
                && !login.Contains("type=\"password\"", StringComparison.Ordinal) && !login.Contains("chosen when this server was installed", StringComparison.Ordinal), "the Windows sign-in still asks for a password");
        }
        await using (var linux = await Site.StartAsync(Password))
        {
            var (_, login) = await linux.GetAsync("/login");
            Check(login.Contains("Enter the password chosen when this server was installed.", StringComparison.Ordinal) && login.Contains("type=\"password\" autocomplete=\"current-password\"", StringComparison.Ordinal)
                && !login.Contains("from Message Link on this PC", StringComparison.Ordinal), "the Linux sign-in changed");
        }
        // Where the door is an install setting (Docker, Linux), the card explains it and no switch exists.
        await using (var docker = await Site.StartAsync(Password, tailnet: new TailnetBoard(false)))
        {
            var (cookie, token) = await SignedInAsync(docker);
            var (_, front) = await docker.GetAsync("/manage/tailscale", cookie);
            Check(front.Contains("MESSAGES_TAILNET=1", StringComparison.Ordinal) && !front.Contains("Turn on Tailscale", StringComparison.Ordinal) && !(await docker.GetAsync("/", cookie)).Body.Contains("Connect Messenger", StringComparison.Ordinal));
            Check((await docker.PostAsync("/tailnet/turn", new Dictionary<string, string> { ["form"] = token, ["do"] = "on" }, cookie)).Response.StatusCode == HttpStatusCode.SeeOther);
        }

        // Without the desktop trust (every other host), the password is still asked again, and a code is not a sign-in.
        await using (var plain = await Site.StartAsync(Password))
        {
            Check(CookieOf((await plain.GetAsync("/login?once=the-code")).Response) is null);
            var (cookie, token) = await SignedInAsync(plain);
            plain.Clock.Now += PairingCodes.LongestWait;
            var refused = await plain.PostAsync("/pair", new Dictionary<string, string> { ["form"] = token, ["password"] = "" }, cookie);
            Check(refused.Response.StatusCode == HttpStatusCode.Unauthorized, "an empty password passed on a host without the desktop trust");
        }
        Console.WriteLine("PASS The Windows server's page signs a browser on this PC in with Message Link's one-time code, asks no password again there, and takes and persists a typed backup folder; other hosts also offer destinations");
    }

    private static async Task BackupsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-page-backups-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "backups");
        Directory.CreateDirectory(folder);
        var paths = new MessageLink.Server.Backup.ServerBackupPaths(Path.Combine(root, "server-data"), Path.Combine(root, "server-keys"));
        Directory.CreateDirectory(paths.Data);
        var protector = new FailingProtector();
        var service = new MessageLink.Server.Backup.ServerBackupService(paths, protector, folder, null, "9.9.9", _ => { });
        var signedIn = 0;
        var signedOut = 0;
        string? restarted = null;
        // When set, the next look at the accounts says it has begun and waits to be let go: a submission held past its
        // checks.
        Tuple<TaskCompletionSource, TaskCompletionSource>? holdSignedIn = null;
        async Task<int> SignedIn()
        {
            if (Interlocked.Exchange(ref holdSignedIn, null) is { } hold) { hold.Item1.SetResult(); await hold.Item2.Task; }
            return signedIn;
        }
        var backups = new ServerPageBackups(service, _ => SignedIn(), _ => { signedOut++; return Task.FromResult((1, 0, false)); },
            why => { restarted = why; return true; });
        try
        {
            await using var site = await Site.StartAsync(Password, backups: backups);
            var (cookie, token) = await SignedInAsync(site);
            var (_, home) = await site.GetAsync("/manage/backups", cookie);
            Check(home.Contains("<h2>Backups</h2>", StringComparison.Ordinal) && home.Contains(WebUtility.HtmlEncode(folder), StringComparison.Ordinal)
                && home.Contains("Set a password to start", StringComparison.Ordinal) && home.Contains("Restore from a backup", StringComparison.Ordinal) && (await site.GetAsync("/", cookie)).Body.Contains("href=\"/reset\"", StringComparison.Ordinal));
            Check(home.Contains("<div class=\"row need\" id=\"password\">", StringComparison.Ordinal) && home.Contains(">Set password</a>", StringComparison.Ordinal), "the missing password does not stand out");
            var noPassword = home;
            // The password: twice the same, and the page's own.
            var differ = await site.PostAsync("/backups/password", new Dictionary<string, string> { ["form"] = token, ["backup"] = "backup password", ["again"] = "another one", ["password"] = Password }, cookie);
            Check(differ.Response.StatusCode == HttpStatusCode.BadRequest && differ.Body.Contains("aren&#39;t the same", StringComparison.Ordinal) && !service.HasPassword);
            Check(differ.Body.Contains("class=\"notice error\" role=\"alert\"", StringComparison.Ordinal) && differ.Body.Contains("id=\"again\" name=\"again\" type=\"password\" autocomplete=\"new-password\" required minlength=\"12\" aria-invalid=\"true\" autofocus>", StringComparison.Ordinal),
                "the refused field is not marked");
            site.Clock.Now += PairingCodes.LongestWait;
            var wrong = await site.PostAsync("/backups/password", new Dictionary<string, string> { ["form"] = token, ["backup"] = "backup password", ["again"] = "backup password", ["password"] = "not it at all" }, cookie);
            Check(wrong.Response.StatusCode == HttpStatusCode.Unauthorized && !service.HasPassword);
            site.Clock.Now += PairingCodes.LongestWait;
            var set = await site.PostAsync("/backups/password", new Dictionary<string, string> { ["form"] = token, ["backup"] = "backup password", ["again"] = "backup password", ["password"] = Password }, cookie);
            Check(set.Response.StatusCode == HttpStatusCode.SeeOther && service.HasPassword);
            Check((await service.BackUpNowAsync()).Succeeded);
            var name = service.Settings.LastName!;
            (_, home) = await site.GetAsync("/manage/backups", cookie);
            Check(home.Contains("Back up now", StringComparison.Ordinal) && home.Contains("Backup check", StringComparison.Ordinal) && home.Contains("Last backup", StringComparison.Ordinal));
            // Back up now: the page after the click shows the bar and reloads itself until the backup ends, then says
            // so once and stops.
            var (_, started) = await site.GetAsync("/manage/backups?done=backup_started", cookie);
            Check(started.Contains("<progress class=\"bar\"", StringComparison.Ordinal) && started.Contains("content=\"2;url=/manage/backups?done=backup_watch\"", StringComparison.Ordinal)
                && !started.Contains(">Back up now<", StringComparison.Ordinal), "a started backup shows no progress");
            var (_, ended) = await site.GetAsync("/manage/backups?done=backup_watch", cookie);
            Check(ended.Contains("Backup finished.", StringComparison.Ordinal) && !ended.Contains("http-equiv=\"refresh\"", StringComparison.Ordinal) && !ended.Contains("<progress", StringComparison.Ordinal), "the finished backup");
            var plan = new MessageLink.Server.Backup.ServerBackupProgress(1000, 500, 500, messenger: false, copy: true);
            var seen = new List<double>();
            foreach (var step in new[] { "preparing", "history", "archive", "photos", "messenger", "finishing", "copying" })
            {
                plan.Enter(step);
                seen.Add(plan.Done);
                if (step != "history") continue;
                plan.Moved(600);
                seen.Add(plan.Done);
                plan.Moved(5000);
                seen.Add(plan.Done);
            }
            Check(seen.Zip(seen.Skip(1)).All(pair => pair.Second >= pair.First) && seen[0] == 0 && seen[^1] < 1 && plan.Step == "copying", "the progress went back or reached the end early");
            // MESSAGELINK_PAGE_DUMP=<folder> keeps the Backups screen before a password, a refused password, a backup
            // running and one finished, to look at.
            if (Environment.GetEnvironmentVariable("MESSAGELINK_PAGE_DUMP") is { Length: > 0 } backupDump)
                foreach (var (file, html) in new[] { ("backups-no-password.html", noPassword), ("backups-password-refused.html", differ.Body), ("backups-running.html", started), ("backups-finished.html", ended) })
                    File.WriteAllText(Path.Combine(backupDump, file), html);
            Check(!site.Lines.All.Any(line => line.Contains("backup password", StringComparison.Ordinal)), "a backup password was logged");

            // Restore: the file, its password, and the old server off.
            var (_, ask) = await site.GetAsync("/restore", cookie);
            Check(ask.Contains(WebUtility.HtmlEncode(name), StringComparison.Ordinal) && ask.Contains("is turned off", StringComparison.Ordinal));
            var notOff = await site.PostAsync("/restore", new Dictionary<string, string> { ["form"] = token, ["file"] = name, ["backup"] = "backup password" }, cookie);
            Check(notOff.Response.StatusCode == HttpStatusCode.BadRequest && notOff.Body.Contains("Confirm the old server is turned off", StringComparison.Ordinal));
            var badPassword = await site.PostAsync("/restore", new Dictionary<string, string> { ["form"] = token, ["file"] = name, ["backup"] = "not the password", ["off"] = "yes" }, cookie);
            Check(badPassword.Response.StatusCode == HttpStatusCode.BadRequest && badPassword.Body.Contains("couldn&#39;t be opened", StringComparison.Ordinal) && MessageLink.Server.Backup.ServerRestore.Pending(paths) == MessageLink.Server.Backup.PendingRestore.None);
            Check(Directory.GetFiles(Path.Combine(paths.Restore, "downloads")).Length == 0, "wrong-password review left an encrypted snapshot behind");
            var other = await site.PostAsync("/restore", new Dictionary<string, string> { ["form"] = token, ["file"] = "../" + name, ["backup"] = "backup password", ["off"] = "yes" }, cookie);
            Check(other.Response.StatusCode == HttpStatusCode.BadRequest);
            var review = await site.PostAsync("/restore", new Dictionary<string, string> { ["form"] = token, ["file"] = name, ["backup"] = "backup password", ["off"] = "yes" }, cookie);
            var choice = Regex.Match(review.Body, "name=\"choice\" value=\"([0-9a-f]{64})\"").Groups[1].Value;
            Check(review.Response.StatusCode == HttpStatusCode.OK && choice.Length == 64 && review.Body.Contains("Restore and start again", StringComparison.Ordinal)
                && review.Body.Contains("saved password returns", StringComparison.Ordinal));
            site.Clock.Now += PairingCodes.LongestWait;
            // A staging that fails with something other than a disk error keeps nothing, and the choice still waits for
            // the try the page offers.
            protector.Fail = true;
            var broken = await site.PostAsync("/restore/review", new Dictionary<string, string> { ["form"] = token, ["choice"] = choice, ["password"] = Password }, cookie);
            protector.Fail = false;
            Check(broken.Response.StatusCode == HttpStatusCode.InternalServerError && restarted is null && MessageLink.Server.Backup.ServerRestore.Pending(paths) == MessageLink.Server.Backup.PendingRestore.None, "a staging that threw");
            // Two submissions of the one choice: the first held past its checks while the second is sent. One stages
            // the restore; the other finds the choice gone and stages nothing.
            var hold = Tuple.Create(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            holdSignedIn = hold;
            var first = site.PostAsync("/restore/review", new Dictionary<string, string> { ["form"] = token, ["choice"] = choice, ["password"] = Password }, cookie);
            await hold.Item1.Task.WaitAsync(TimeSpan.FromSeconds(4));
            var applied = await site.PostAsync("/restore/review", new Dictionary<string, string> { ["form"] = token, ["choice"] = choice, ["password"] = Password }, cookie);
            Check(applied.Response.StatusCode == HttpStatusCode.OK && applied.Body.Contains("Restoring", StringComparison.Ordinal) && restarted == "restore" && MessageLink.Server.Backup.ServerRestore.Pending(paths) == MessageLink.Server.Backup.PendingRestore.PlanWaiting);
            restarted = null;
            hold.Item2.SetResult();
            var again = await first;
            Check(again.Response.StatusCode == HttpStatusCode.SeeOther && restarted is null, "a second submission of one choice staged it again");
            // Another choice, read and confirmed while that restart is underway, stages nothing: the server starts
            // again for the plan it was asked to.
            var later = await site.PostAsync("/restore", new Dictionary<string, string> { ["form"] = token, ["file"] = name, ["backup"] = "backup password", ["off"] = "yes" }, cookie);
            var laterChoice = Regex.Match(later.Body, "name=\"choice\" value=\"([0-9a-f]{64})\"").Groups[1].Value;
            var replaced = await site.PostAsync("/restore/review", new Dictionary<string, string> { ["form"] = token, ["choice"] = laterChoice, ["password"] = Password }, cookie);
            Check(laterChoice.Length == 64 && replaced.Response.StatusCode == HttpStatusCode.SeeOther && restarted is null, "a choice confirmed while a restore restarts the server was staged");
            // With an account signed in there is no restore, only Reset server.
            signedIn = 1;
            (_, home) = await site.GetAsync("/manage/backups", cookie);
            Check(!home.Contains("Restore from a backup", StringComparison.Ordinal) && (await site.GetAsync("/restore", cookie)).Response.StatusCode == HttpStatusCode.Conflict);
            restarted = null;
            var notTyped = await site.PostAsync("/reset", new Dictionary<string, string> { ["form"] = token, ["word"] = "reset", ["password"] = Password }, cookie);
            Check(notTyped.Response.StatusCode == HttpStatusCode.BadRequest && signedOut == 0 && restarted is null);
            site.Clock.Now += PairingCodes.LongestWait;
            var reset = await site.PostAsync("/reset", new Dictionary<string, string> { ["form"] = token, ["word"] = "RESET", ["password"] = Password }, cookie);
            Check(reset.Response.StatusCode == HttpStatusCode.OK && signedOut == 1 && restarted == "reset" && File.Exists(Path.Combine(paths.Restore, "reset.plan")));
            // Until the next start, the card says a reset waits, and it can be called off.
            (_, home) = await site.GetAsync("/manage/backups", cookie);
            Check(home.Contains("A reset waits for the server to start again.", StringComparison.Ordinal) && home.Contains("Cancel it", StringComparison.Ordinal));
            var cancelled = await site.PostAsync("/backups", new Dictionary<string, string> { ["form"] = token, ["do"] = "cancel" }, cookie);
            Check(cancelled.Response.StatusCode == HttpStatusCode.SeeOther && MessageLink.Server.Backup.ServerRestore.Pending(paths) == MessageLink.Server.Backup.PendingRestore.None);
            Check(!site.Lines.All.Any(line => line.Contains(name, StringComparison.Ordinal) || line.Contains("backup password", StringComparison.Ordinal)), "a file name or a password was logged");
        }
        finally { try { Directory.Delete(root, true); } catch (Exception) { } }
        Console.WriteLine("PASS The server's page has a Backups card: the backup's password set only twice the same and with the page's own, Back up now, Restore from a backup only with no account signed in, the old server confirmed off, a wrong password keeping nothing, the device review and a start again; and Reset server only with RESET typed");
    }

    // The sign-in survives the server starting again (the nightly update), and a new password ends it; a key file that
    // is not the page's leaves the page off.
    private static async Task KeptAcrossRestartsAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-page-" + Guid.NewGuid().ToString("N"));
        var clock = new Clock();
        try
        {
            string cookie, token;
            await using (var first = await Site.StartAsync(Password, root, clock)) (cookie, token) = await SignedInAsync(first);
            await using (var again = await Site.StartAsync(Password, root, clock))
                Check((await again.GetAsync("/", cookie)).Response.StatusCode == HttpStatusCode.OK, "a restart signed the server's owner out");
            await using (var changed = await Site.StartAsync(Password + " and more", root, clock))
                Check((await changed.GetAsync("/", cookie)).Response.StatusCode == HttpStatusCode.SeeOther, "a new password left an old sign-in working");
            // Going back to the earlier password brings none of its sign-ins back; nor does turning the page off and on
            // again with the same one.
            await using (var back = await Site.StartAsync(Password, root, clock))
            {
                Check((await back.GetAsync("/", cookie)).Response.StatusCode == HttpStatusCode.SeeOther, "an earlier password brought its old sign-in back");
                (cookie, _) = await SignedInAsync(back);
            }
            await using (var off = await Site.StartAsync(null, root, clock)) { }
            await using (var onAgain = await Site.StartAsync(Password, root, clock))
                Check((await onAgain.GetAsync("/", cookie)).Response.StatusCode == HttpStatusCode.SeeOther, "turning the page off and on again brought a sign-in back");
            // The state's first form (the count alone) still reads, as a page last on with another password.
            File.WriteAllText(Path.Combine(root, "keys", ServerPage.SignedOutFile), "5");
            await using (var older = await Site.StartAsync(Password, root, clock))
            {
                var (fresh, _) = await SignedInAsync(older);
                Check((await older.GetAsync("/", fresh)).Response.StatusCode == HttpStatusCode.OK && File.ReadAllText(Path.Combine(root, "keys", ServerPage.SignedOutFile)).StartsWith("6 ", StringComparison.Ordinal),
                    "the state's first form was not read");
            }
            // A sign-out is kept across a restart: the cookie it ended stays ended.
            await using (var signingOut = await Site.StartAsync(Password, root, clock))
            {
                (cookie, token) = await SignedInAsync(signingOut);
                clock.Now += TimeSpan.FromSeconds(2);
                await signingOut.PostAsync("/logout", new Dictionary<string, string> { ["form"] = token }, cookie);
            }
            await using (var afterSignOut = await Site.StartAsync(Password, root, clock))
                Check((await afterSignOut.GetAsync("/", cookie)).Response.StatusCode == HttpStatusCode.SeeOther, "a restart brought back a sign-in that was signed out");
            // A sign-out file that cannot be read counts as a sign-out at the start: what came before is void, and
            // signing in again works.
            File.WriteAllText(Path.Combine(root, "keys", ServerPage.SignedOutFile), "not a time");
            clock.Now += TimeSpan.FromSeconds(2);
            await using (var unreadable = await Site.StartAsync(Password, root, clock))
            {
                var (fresh, _) = await SignedInAsync(unreadable);
                Check((await unreadable.GetAsync("/", fresh)).Response.StatusCode == HttpStatusCode.OK, "an unreadable sign-out file locked the server's owner out");
            }
            // A sign-out that cannot be kept (here its file's place is taken by a folder) still holds now, and the page
            // says a restart would undo it.
            await using (var unsaved = await Site.StartAsync(Password, root, clock))
            {
                (cookie, token) = await SignedInAsync(unsaved);
                File.Delete(Path.Combine(root, "keys", ServerPage.SignedOutFile));
                Directory.CreateDirectory(Path.Combine(root, "keys", ServerPage.SignedOutFile));
                var (outAnswer, _) = await unsaved.PostAsync("/logout", new Dictionary<string, string> { ["form"] = token }, cookie);
                Check(outAnswer.Headers.Location?.OriginalString == "/login?signed_out=unsaved" && unsaved.Lines.All.Any(line => line.StartsWith("server page sign_out kept=false", StringComparison.Ordinal)),
                    "a sign-out that was not kept was not said");
                Check((await unsaved.GetAsync("/login?signed_out=unsaved")).Body.Contains("starting the server again would undo it", StringComparison.Ordinal));
                Check((await unsaved.GetAsync("/", cookie)).Response.StatusCode == HttpStatusCode.SeeOther, "a sign-out that was not kept did not hold until the restart");
            }
            Directory.Delete(Path.Combine(root, "keys", ServerPage.SignedOutFile));
            File.WriteAllBytes(Path.Combine(root, "keys", ServerPage.KeyFile), new byte[7]);
            await using (var broken = await Site.StartAsync(Password, root, clock))
                Check((await broken.GetAsync("/login")).Response.StatusCode == HttpStatusCode.NotFound && broken.Lines.All.Contains("server page off reason=key type=InvalidDataException"));
        }
        finally { try { Directory.Delete(root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        Console.WriteLine("PASS A sign-in to the server's page survives the server starting again, a new password or a sign-out (kept across restarts) ends it, an unreadable sign-out file locks no one out, and a key file that is not the page's leaves the page off");
    }

    private static async Task StartupInvalidationMustPersistAsync()
    {
        foreach (var nextPassword in new string?[] { Password + " and more", null })
        {
            var root = Path.Combine(Path.GetTempPath(), "messages-page-" + Guid.NewGuid().ToString("N"));
            var clock = new Clock();
            try
            {
                string cookie;
                await using (var first = await Site.StartAsync(Password, root, clock)) (cookie, _) = await SignedInAsync(first);
                // Windows allows the old generation to be read but refuses its atomic replacement while this reader
                // keeps the file open.
                using (var held = new FileStream(Path.Combine(root, "keys", ServerPage.SignedOutFile), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    try
                    {
                        await using var refused = await Site.StartAsync(nextPassword, root, clock);
                        Check(false, "a password/off transition started without keeping its invalidation");
                    }
                    catch (InvalidOperationException failure) when (failure.Message == "server_page_state_not_saved") { }
                }
                // Once the file can be replaced, retrying the transition works and returning to the earlier password
                // cannot revive its cookie.
                await using (var retried = await Site.StartAsync(nextPassword, root, clock)) { }
                await using (var returned = await Site.StartAsync(Password, root, clock))
                    Check((await returned.GetAsync("/", cookie)).Response.StatusCode == HttpStatusCode.SeeOther,
                        "a completed password/off transition revived an earlier sign-in");
            }
            finally { try { Directory.Delete(root, true); } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { } }
        }
        Console.WriteLine("PASS Server page password changes and disabling refuse startup when their sign-in invalidation cannot be kept; a completed retry never revives earlier cookies");
    }

    // The Linux server hands the page its password from MESSAGES_ADMIN_PASSWORD, and no text of the options ever holds
    // it; the image and the Unraid template carry it, masked.
    private static void Composition()
    {
        Check(!new NetworkServerOptions("/data", new TestKit.XorProtector(), _ => { }) { PagePassword = Password }.ToString().Contains(Password, StringComparison.Ordinal), "the options' text holds the password");
        string Source(params string[] parts) => File.ReadAllText(Path.Combine([TestKit.AppSourceRoot(), .. parts]));
        Check(Source("src", "MessageLink.Server.Linux", "LinuxServerRun.cs").Contains("PagePassword = (environment ?? Environment.GetEnvironmentVariable)(\"MESSAGES_ADMIN_PASSWORD\"),", StringComparison.Ordinal));
        Check(!Source("src", "MessageLink.Server.Linux", "LinuxServerOptions.cs").Contains("MESSAGES_ADMIN_PASSWORD", StringComparison.Ordinal), "the password is kept in the options");
        // The door gives the page only to the home network (FromHome, checked above), and never to a request a reverse
        // proxy forwarded: behind one, every visitor would arrive from the proxy's private address. DoorAdmissionChecks
        // holds the decision to its trusted network; this holds the server to giving it the real one.
        var door = Source("src", "MessageLink.Server.Network", "NetworkServer.cs");
        Check(Source("src", "MessageLink.Server.Network", "DoorAdmission.cs").Contains("request.HasPage && ServerPage.Serves(request.Path) && request.Trusted()", StringComparison.Ordinal)
            && door.Contains("Trusted = () => FromTrustedNetwork(context),", StringComparison.Ordinal)
            && door.Contains("FromTrustedNetwork(HttpContext context) => Relayed(context) ? options.Tailnet?.Latest is { Tagged: false } : FromHome(context);", StringComparison.Ordinal)
            && door.Contains("if (ServerPage.Proxied(context.Request))", StringComparison.Ordinal)
            && door.Contains("return (options.HomeCheck ?? ServerPage.FromHome)(context.Connection.RemoteIpAddress);", StringComparison.Ordinal)
            && !Source("src", "MessageLink.Server.Network", "NetworkServer.Reports.cs").Contains("ServerPage.FromHome)(", StringComparison.Ordinal)
            && !Source("src", "MessageLink.Server.Network", "NetworkServer.ReportSetup.cs").Contains("ServerPage.FromHome)(", StringComparison.Ordinal)
            // The harness's stand-in for the home network is never set by the server.
            && !Source("src", "MessageLink.Server.Linux", "LinuxServerRun.cs").Contains("HomeCheck", StringComparison.Ordinal),
            "the door gives the page to any address");
        // A pairing code lets a device read everything, so codes come from these places alone: the page's two steps
        // behind the password (PasswordAgain.Pair and Phone), the first start with no device, and the Windows host's
        // own call. A new issuer, or a dead one left lying about, fails here.
        var issuers = Directory.EnumerateFiles(Path.Combine(TestKit.AppSourceRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .SelectMany(file => File.ReadAllLines(file).Where(line => line.Contains("pairing.Issue()", StringComparison.Ordinal)).Select(line => Path.GetFileName(file) + ": " + line.Trim()))
            .Order(StringComparer.Ordinal).ToArray();
        Check(issuers.SequenceEqual([
            "NetworkServer.cs: if (devices.Count == 0 && !pairing.Open) pairing.Issue();",
            "NetworkServer.cs: public string IssuePairingCode() => pairing.Issue();",
            "ServerPage.Routes.cs: var code = pairing.Issue();",
            "ServerPage.Setup.cs: var code = pairing.Issue();",
        ]), "pairing codes are issued somewhere else: " + string.Join(" | ", issuers));
        foreach (var header in new[] { "Forwarded", "X-Forwarded-For", "X-Real-IP", "Via", "CF-Connecting-IP" })
        {
            var proxied = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            proxied.Request.Headers[header] = "192.0.2.1";
            Check(ServerPage.Proxied(proxied.Request), header + " is not taken as a proxied request");
        }
        Check(!ServerPage.Proxied(new Microsoft.AspNetCore.Http.DefaultHttpContext().Request), "a plain request is taken as proxied");
        // The first run is the Linux server's: without the password, its page sets itself up.
        Check(Source("src", "MessageLink.Server.Linux", "LinuxServerRun.cs").Contains("FirstRun = true,", StringComparison.Ordinal), "the server has no first run");
        // Taken out of the environment at the very start, before anything can start a helper or a browser that would
        // inherit it, and handed to the page alone.
        var program = Source("src", "MessageLink.Server.Linux", "Program.cs");
        Check(program.IndexOf("Environment.SetEnvironmentVariable(PagePasswordVariable, null);", StringComparison.Ordinal) is var cleared and > 0
            && cleared < program.IndexOf("LinuxServerOptions.Parse(args", StringComparison.Ordinal)
            && program.Contains("name => name == PagePasswordVariable ? pagePassword : Environment.GetEnvironmentVariable(name)", StringComparison.Ordinal), "helpers could inherit the password");
        var template = System.Xml.Linq.XDocument.Load(Path.Combine(TestKit.AppSourceRoot(), "docker", "messages-server", "unraid", "messages-server.xml"));
        Check(template.Descendants("Config").SingleOrDefault(config => (string?)config.Attribute("Target") == "MESSAGES_ADMIN_PASSWORD") is { } field
            && (string?)field.Attribute("Mask") == "true" && field.Value.Length == 0, "the Unraid template has no masked, empty password field");
        var install = Source("docker", "messages-server", "install-unraid.sh");
        var configs = Regex.Matches(install, @"<Config [^>]*>").Select(match => match.Value).ToArray();
        Check(configs.SingleOrDefault(config => config.Contains("Target=\"MESSAGES_ADMIN_PASSWORD\"", StringComparison.Ordinal)) is { } passwordField
            && passwordField.Contains(" Type=\"Variable\"", StringComparison.Ordinal) && passwordField.Contains(" Display=\"always\"", StringComparison.Ordinal)
            && passwordField.Contains(" Mask=\"true\"", StringComparison.Ordinal)
            && Regex.IsMatch(install, @"^    -e MESSAGES_ADMIN_PASSWORD \\$", RegexOptions.Multiline) && !install.Contains("-e MESSAGES_ADMIN_PASSWORD=", StringComparison.Ordinal),
            "the install script does not carry the password into the container and its template by name only");
        // Unraid's editor stops drawing fields at the first Variable without a Default, and its Apply then drops every
        // variable it did not draw, so each field the script writes names all five.
        Check(configs.Length >= 7 && configs.All(config => new[] { " Default=\"", " Mode=\"", " Description=\"", " Required=\"", " Mask=\"" }
            .All(attribute => config.Contains(attribute, StringComparison.Ordinal))), "an Unraid template field lacks an attribute the editor needs");
        Check(Source("docker", "messages-server", "compose.yaml").Contains("MESSAGES_ADMIN_PASSWORD:", StringComparison.Ordinal));
        Console.WriteLine("PASS The Linux server hands its page the password from MESSAGES_ADMIN_PASSWORD and keeps it out of the options' text; the Unraid template, the install script and compose carry it, masked in the template");
    }
}
