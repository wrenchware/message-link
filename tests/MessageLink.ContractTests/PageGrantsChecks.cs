using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using MessageLink.Server.Network;

// The server page's short-lived grants (PageGrants) on their own, and the page's sign-in and grants driven with no
// listener at all: a ServerPage made from its parts (ServerPageParts) and handed one request at a time, as Kestrel
// would hand it. The page over TLS is ServerPageChecks and ServerFirstRunChecks.
internal static class PageGrantsChecks
{
    private const string Password = "correct horse battery";

    public static async Task RunAsync()
    {
        Lifetimes();
        SingleUse();
        Bindings();
        Capacity();
        PutBack();
        Sweep();
        await SignInAsync();
        await PhoneGrantAsync();
        await SetupGrantAsync();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at PageGrantsChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // A clock whose timers fire only when the check says.
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        public readonly List<Timer> Timers = [];
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(callback, state, this);
            Timers.Add(timer);
            return timer;
        }
        public int Live => Timers.Count(timer => !timer.Disposed);
        public void Fire() { foreach (var timer in Timers.Where(timer => !timer.Disposed).ToArray()) timer.Callback(timer.State); }

        public sealed class Timer(TimerCallback callback, object? state, Clock clock) : ITimer
        {
            public TimerCallback Callback => callback;
            public object? State => state;
            public bool Disposed;
            public bool Change(TimeSpan dueTime, TimeSpan period) => !Disposed;
            public void Dispose() { Disposed = true; _ = clock; }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private static readonly TimeSpan Life = TimeSpan.FromMinutes(10);

    // A grant lives for its lifetime from when it was given, and not a moment past it; a sliding one from its last use.
    private static void Lifetimes()
    {
        var clock = new Clock();
        using var fixedLife = new PageGrants<string>(clock, new GrantRules(Life, 4));
        var token = fixedLife.Issue("v", "s");
        Check(Regex.IsMatch(token, "^[0-9a-f]{64}$"), "a token is 32 random bytes as hex: " + token);
        clock.Now += Life - TimeSpan.FromSeconds(1);
        Check(fixedLife.TryUse(token, "s", out var value) && value == "v", "a grant ended early");
        clock.Now += TimeSpan.FromSeconds(1);
        Check(!fixedLife.TryUse(token, "s", out _), "a grant outlived its lifetime");
        Check(!fixedLife.TryTake(token, "s", out _), "an ended grant could be taken");

        using var sliding = new PageGrants<string>(clock, new GrantRules(Life, 4, Sliding: true));
        var kept = sliding.Issue("v", "s");
        for (var i = 0; i < 3; i++)
        {
            clock.Now += Life - TimeSpan.FromSeconds(1);
            Check(sliding.TryUse(kept, "s", out _), "a sliding grant in use ended");
        }
        clock.Now += Life;
        Check(!sliding.TryUse(kept, "s", out _), "a sliding grant left unused outlived its lifetime");
        // A fixed one in use is not renewed by it.
        var used = fixedLife.Issue("v", "s");
        clock.Now += Life / 2;
        fixedLife.TryUse(used, "s", out _);
        clock.Now += Life / 2;
        Check(!fixedLife.TryUse(used, "s", out _), "using a fixed grant renewed it");
        // A look (filling in a form again) does not renew a sliding one.
        var peeked = sliding.Issue("v", "s");
        clock.Now += Life - TimeSpan.FromSeconds(1);
        Check(sliding.TryPeek(peeked, "s", out _), "a look found nothing");
        clock.Now += TimeSpan.FromSeconds(1);
        Check(!sliding.TryPeek(peeked, "s", out _), "a look renewed a sliding grant");
        Console.WriteLine("PASS A page grant lives for its lifetime and not a moment past it, a sliding one from its last use, and an ended one is neither used nor taken");
    }

    // Taken once: the token is spent whatever the answer, so a second ask, another session's ask or a late one leaves
    // nothing for anyone.
    private static void SingleUse()
    {
        var clock = new Clock();
        var dropped = new List<string>();
        using var grants = new PageGrants<string>(clock, new GrantRules(Life, 4), dropped.Add);
        var token = grants.Issue("pass", "s");
        Check(grants.TryTake(token, "s", out var grant) && grant.Value == "pass" && dropped.Count == 0, "the right session could not take its grant");
        Check(!grants.TryTake(token, "s", out _) && !grants.TryUse(token, "s", out _), "a grant was taken twice");
        // Asked by another session: spent all the same, so the right one finds nothing after.
        var stolen = grants.Issue("pass", "s");
        Check(!grants.TryTake(stolen, "other", out _) && !grants.TryTake(stolen, "s", out _) && dropped.SequenceEqual(["pass"]), "a grant asked of by another session was left");
        // Asked with a token of another shape, or none: nothing.
        var kept = grants.Issue("kept", "s");
        Check(!grants.TryTake(kept.ToUpperInvariant(), "s", out _) && !grants.TryTake(kept[..63], "s", out _) && !grants.TryTake(null, "s", out _) && !grants.TryTake("", "s", out _),
            "a token not the one given was taken");
        Check(grants.TryUse(kept, "s", out _), "a near miss spent the grant");
        Console.WriteLine("PASS A page grant is taken once: a second ask, another session's ask or a late one spends it for everyone, and a token not exactly the one given takes nothing");
    }

    // Each grant is its session's alone; one given before a sign-in (setup) only to a browser with none.
    private static void Bindings()
    {
        var clock = new Clock();
        using var grants = new PageGrants<string>(clock, new GrantRules(Life, 4));
        var mine = grants.Issue("v", "session-a");
        Check(grants.TryUse(mine, "session-a", out _) && !grants.TryUse(mine, "session-b", out _) && !grants.TryUse(mine, null, out _) && !grants.TryUse(mine, "session-a ", out _),
            "a session's grant was another's");
        var before = grants.Issue("v", null);
        Check(grants.TryUse(before, null, out _) && !grants.TryUse(before, "session-a", out _), "a grant given before a sign-in was a signed-in browser's");
        Console.WriteLine("PASS A page grant is good for the session it was given to alone, and one given before a sign-in only to a browser that has none");
    }

    // At most so many: one more pushes out the oldest (a slot of one is replaced), and the store says so.
    private static void Capacity()
    {
        var clock = new Clock();
        var dropped = new List<string>();
        using var slot = new PageGrants<string>(clock, new GrantRules(Life, 1), dropped.Add);
        var first = slot.Issue("first", "s");
        var second = slot.Issue("second", "s");
        Check(!slot.TryUse(first, "s", out _) && slot.TryUse(second, "s", out _) && dropped.SequenceEqual(["first"]), "a slot kept the grant it replaced");
        using var few = new PageGrants<string>(clock, new GrantRules(Life, 3), dropped.Add);
        dropped.Clear();
        var tokens = Enumerable.Range(0, 5).Select(i => { clock.Now += TimeSpan.FromSeconds(1); return few.Issue("g" + i, "s"); }).ToArray();
        Check(few.Count == 3 && dropped.SequenceEqual(["g0", "g1"]) && tokens[2..].All(token => few.TryUse(token, "s", out _)), "past its capacity the store did not push out the oldest");
        Console.WriteLine("PASS A page grant store holds at most its capacity, pushing out the oldest (a slot of one is replaced) and saying which went");
    }

    // A grant taken for a step that then failed goes back as it was, unless a newer one came meanwhile or its lifetime
    // ran out.
    private static void PutBack()
    {
        var clock = new Clock();
        using var grants = new PageGrants<string>(clock, new GrantRules(Life, 1));
        var token = grants.Issue("choice", "s");
        clock.Now += TimeSpan.FromMinutes(4);
        Check(grants.TryTake(token, "s", out var taken) && grants.Count == 0);
        Check(grants.PutBack(taken) && grants.TryUse(token, "s", out var back) && back == "choice", "a grant put back was not held again");
        clock.Now += Life - TimeSpan.FromMinutes(4);
        Check(!grants.TryUse(token, "s", out _), "putting a grant back renewed its lifetime");
        var again = grants.Issue("choice", "s");
        Check(grants.TryTake(again, "s", out taken));
        grants.Issue("newer", "s");
        Check(!grants.PutBack(taken) && grants.Count == 1, "a grant was put back over a newer one");
        // A newer one given and gone again (taken, dropped) still means the earlier one was replaced.
        var replaced = grants.Issue("replaced", "s");
        Check(grants.TryTake(replaced, "s", out taken));
        var newest = grants.Issue("newest", "s");
        grants.Drop(newest);
        Check(!grants.PutBack(taken) && grants.Count == 0, "a grant was put back after a newer one came and went");
        var late = grants.Issue("late", "s");
        Check(grants.TryTake(late, "s", out taken));
        clock.Now += Life;
        Check(!grants.PutBack(taken), "an ended grant was put back");
        Console.WriteLine("PASS A page grant taken for a step that failed goes back with its own lifetime, but never over a newer one or once its lifetime ran out");
    }

    // A grant past its lifetime is forgotten by the sweep while nobody asks (a file server's password is not kept for
    // as long as the server runs), and the sweep runs only while something is held.
    private static void Sweep()
    {
        var clock = new Clock();
        var dropped = new List<string>();
        using var grants = new PageGrants<string>(clock, new GrantRules(Life, 4), dropped.Add);
        Check(clock.Live == 0, "a sweep ran with nothing held");
        grants.Issue("secret", "s");
        Check(clock.Live == 1, "nothing sweeps a held grant");
        clock.Now += Life - TimeSpan.FromSeconds(1);
        clock.Fire();
        Check(dropped.Count == 0 && clock.Live == 1, "the sweep dropped a live grant");
        clock.Now += TimeSpan.FromSeconds(1);
        clock.Fire();
        Check(dropped.SequenceEqual(["secret"]) && clock.Live == 0, "the sweep left an ended grant, or kept running with nothing held");
        // Disposed of: every grant is forgotten and said, none is handed out, and no new one is taken.
        dropped.Clear();
        var kept = grants.Issue("kept", "s");
        grants.Dispose();
        Check(dropped.SequenceEqual(["kept"]) && !grants.TryUse(kept, "s", out _) && clock.Live == 0, "a disposed store kept a grant");
        try { grants.Issue("after", "s"); Check(false, "a disposed store took a grant"); } catch (ObjectDisposedException) { }
        Console.WriteLine("PASS Page grants past their lifetime are swept away while nobody asks, said to their owner, and the sweep runs only while one is held");
    }

    // ---- The page with no listener ----

    internal sealed class PageClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal sealed record Answer(int Status, string? Location, IReadOnlyList<string> Cookies, string Body)
    {
        public string? Cookie(string name) => Cookies.FirstOrDefault(c => c.StartsWith(name + "=", StringComparison.Ordinal)) is { } set ? set[..set.IndexOf(';')] : null;
        public string Field(string name) => Regex.Match(Body, "name=\"" + name + "\" value=\"([^\"]*)\"").Groups[1].Value;
    }

    internal sealed class Bench : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-grants-" + Guid.NewGuid().ToString("N"));
        public PageClock Clock { get; } = new();
        public List<string> Lines { get; } = [];
        public List<string> Shown { get; } = [];
        public ServerPage Page { get; private set; } = null!;

        public static async Task<Bench> StartAsync(string? password, bool setup = false, TailnetBoard? tailnet = null, bool tailscale = false)
        {
            var bench = new Bench();
            var keys = Path.Combine(bench.Root, "keys");
            Directory.CreateDirectory(keys);
            void Log(string line) { lock (bench.Lines) bench.Lines.Add(line); }
            var devices = await DeviceRegistry.LoadAsync(Path.Combine(bench.Root, "data"), new TestKit.XorProtector(), bench.Clock, Log, keys);
            bench.Page = ServerPage.Create(new ServerPageParts(keys, devices, new PairingCodes(bench.Clock, Log), new JoinRequests(bench.Clock, Log, Path.Combine(keys, "join-requests-paused")),
                () => new string('a', 64), bench.Clock, Log)
            {
                Password = password, PasswordGrace = TimeSpan.Zero, Setup = setup || tailscale ? new ServerPageSetup(bench.Shown.Add, tailscale ? new TailscaleAdmin(keys, new TestKit.XorProtector(), Log) : null) : null, Tailnet = tailnet,
            }) ?? throw new InvalidOperationException("The page stayed off.");
            return bench;
        }

        // One request as a browser on the home network sends it to https://server.home:8443.
        public async Task<Answer> SendAsync(string target, string? cookie = null, IDictionary<string, string>? form = null, string? origin = "https://server.home:8443")
        {
            var context = new DefaultHttpContext();
            var request = context.Request;
            var at = target.IndexOf('?');
            request.Method = form is null ? "GET" : "POST";
            request.Scheme = "https";
            request.Host = new HostString("server.home", 8443);
            request.Path = at < 0 ? target : target[..at];
            request.QueryString = at < 0 ? QueryString.Empty : new QueryString(target[at..]);
            context.Connection.RemoteIpAddress = IPAddress.Parse("192.168.1.20");
            if (cookie is not null) request.Headers.Cookie = cookie;
            if (form is not null)
            {
                if (origin is not null) request.Headers.Origin = origin;
                var bytes = await new FormUrlEncodedContent(form).ReadAsByteArrayAsync();
                request.ContentType = "application/x-www-form-urlencoded";
                request.ContentLength = bytes.Length;
                request.Body = new MemoryStream(bytes);
            }
            var body = new MemoryStream();
            context.Response.Body = body;
            await Page.HandleAsync(context, draining: false);
            return new(context.Response.StatusCode, context.Response.Headers.Location.ToString() is { Length: > 0 } location ? location : null,
                context.Response.Headers.SetCookie.Select(value => value ?? "").ToArray(), Encoding.UTF8.GetString(body.ToArray()));
        }

        public async Task<(string Cookie, string Token)> SignedInAsync()
        {
            Clock.Now += PairingCodes.LongestWait;
            var signedIn = await SendAsync("/login", form: new Dictionary<string, string> { ["password"] = Password });
            var cookie = signedIn.Cookie(ServerPage.CookieName) ?? throw new InvalidOperationException("Not signed in: " + signedIn.Status);
            return (cookie, (await SendAsync("/", cookie)).Field("form"));
        }

        public ValueTask DisposeAsync()
        {
            try { Directory.Delete(Root, true); } catch (Exception) { }
            return ValueTask.CompletedTask;
        }
    }

    // Signing in, and the sign-in's end, with no listener: the cookie only for the password, kept to this page's HTTPS
    // and same-site, refused tampered or past its lifetime; a form only from this page's origin with the sign-in's own
    // token.
    private static async Task SignInAsync()
    {
        await using var bench = await Bench.StartAsync(Password);
        Check((await bench.SendAsync("/")).Location == "/login", "the page answered a browser not signed in");
        var wrong = await bench.SendAsync("/login", form: new Dictionary<string, string> { ["password"] = Password + "!" });
        Check(wrong.Status == StatusCodes.Status401Unauthorized && wrong.Cookies.Count == 0, "a wrong password signed in");
        bench.Clock.Now += PairingCodes.LongestWait;
        var right = await bench.SendAsync("/login", form: new Dictionary<string, string> { ["password"] = Password });
        var set = right.Cookies.SingleOrDefault() ?? "";
        Check(right.Status == StatusCodes.Status303SeeOther && right.Location == "/" && set.StartsWith(ServerPage.CookieName + "=", StringComparison.Ordinal)
            && set.Contains("secure", StringComparison.OrdinalIgnoreCase) && set.Contains("httponly", StringComparison.OrdinalIgnoreCase) && set.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase),
            "the sign-in's cookie: " + set);
        var cookie = right.Cookie(ServerPage.CookieName)!;
        var home = await bench.SendAsync("/", cookie);
        var token = home.Field("form");
        Check(home.Status == StatusCodes.Status200OK && token.Length > 0, "a signed-in browser was turned away");
        var value = cookie[(cookie.IndexOf('=') + 1)..];
        var tampered = ServerPage.CookieName + "=" + (value[0] == 'A' ? 'B' : 'A') + value[1..];
        Check((await bench.SendAsync("/", tampered)).Location == "/login", "a changed cookie was taken");
        // Forms: only this page's origin, only with the sign-in's own token.
        var mirror = new Dictionary<string, string> { ["form"] = token };
        Check((await bench.SendAsync("/mirror", cookie, mirror, origin: "https://elsewhere.example")).Status == StatusCodes.Status403Forbidden
            && (await bench.SendAsync("/mirror", cookie, mirror, origin: null)).Status == StatusCodes.Status403Forbidden
            && (await bench.SendAsync("/mirror", cookie, new Dictionary<string, string> { ["form"] = token[..^1] + (token[^1] == 'A' ? 'B' : 'A') })).Status == StatusCodes.Status403Forbidden
            && (await bench.SendAsync("/mirror", null, mirror)).Status == StatusCodes.Status403Forbidden,
            "a form from elsewhere, without its token or without a sign-in was taken");
        Check((await bench.SendAsync("/mirror", cookie, mirror)).Status == StatusCodes.Status303SeeOther, "the page's own form was refused");
        // A sign-in lasts its lifetime and no longer.
        bench.Clock.Now += ServerPage.SessionLifetime - TimeSpan.FromSeconds(30);
        Check((await bench.SendAsync("/", cookie)).Status == StatusCodes.Status200OK, "a sign-in ended early");
        bench.Clock.Now += TimeSpan.FromSeconds(30);
        Check((await bench.SendAsync("/", cookie)).Location == "/login", "a sign-in outlived its lifetime");
        // Signing out ends every sign-in.
        var (first, firstToken) = await bench.SignedInAsync();
        var (second, _) = await bench.SignedInAsync();
        Check((await bench.SendAsync("/logout", first, new Dictionary<string, string> { ["form"] = firstToken })).Location == "/login"
            && (await bench.SendAsync("/", first)).Location == "/login" && (await bench.SendAsync("/", second)).Location == "/login", "a sign-out left a sign-in working");
        Console.WriteLine("PASS With no listener, the page signs in only with the password, with a cookie kept to HTTPS, script-free and same-site, refused changed or past its seven days, forms only from its own origin with its own token, and a sign-out ends every sign-in");
    }

    // The phone page's New code needs no password again for half an hour, in the browser that typed it alone.
    private static async Task PhoneGrantAsync()
    {
        await using var bench = await Bench.StartAsync(Password);
        var (cookie, token) = await bench.SignedInAsync();
        bench.Clock.Now += PairingCodes.LongestWait;
        var shown = await bench.SendAsync("/phone", cookie, new Dictionary<string, string> { ["form"] = token, ["password"] = Password });
        var grant = shown.Field("grant");
        Check(shown.Status == StatusCodes.Status200OK && Regex.IsMatch(grant, "^[0-9a-f]{64}$"), "the phone's code was not shown with its grant: " + shown.Status);
        var newCode = await bench.SendAsync("/phone", cookie, new Dictionary<string, string> { ["form"] = token, ["password"] = "", ["grant"] = grant });
        Check(newCode.Status == StatusCodes.Status200OK && newCode.Field("grant") == grant, "New code asked for the password within its half hour");
        // Another browser holding the grant (a copied page) is asked for the password.
        var (other, otherToken) = await bench.SignedInAsync();
        Check((await bench.SendAsync("/phone", other, new Dictionary<string, string> { ["form"] = otherToken, ["password"] = "", ["grant"] = grant })).Status == StatusCodes.Status401Unauthorized,
            "another browser used the phone's grant");
        bench.Clock.Now += ServerPage.SetupWindow;
        Check((await bench.SendAsync("/phone", cookie, new Dictionary<string, string> { ["form"] = token, ["password"] = "", ["grant"] = grant })).Status == StatusCodes.Status401Unauthorized,
            "the phone's grant outlived its half hour");
        Console.WriteLine("PASS With no listener, the phone page's New code needs no password again for half an hour, only in the browser that typed it, and asks once that has passed");
    }

    // The first run: the setup code taken, then the password chosen within half an hour, only by the browser that gave
    // the code.
    private static async Task SetupGrantAsync()
    {
        await using var bench = await Bench.StartAsync(null, setup: true);
        string Code() => Regex.Match(bench.Shown.Last(line => line.StartsWith("server setup code=", StringComparison.Ordinal)), "code=(\\S+)").Groups[1].Value;
        Check((await bench.SendAsync("/")).Location == "/setup" && bench.Page.SettingUp, "the first run did not ask for the setup code");
        var taken = await bench.SendAsync("/setup", form: new Dictionary<string, string> { ["code"] = Code() });
        var setupCookie = taken.Cookie(ServerPage.SetupCookie);
        Check(taken.Status == StatusCodes.Status200OK && setupCookie is not null && taken.Cookies[0].Contains("path=/setup", StringComparison.OrdinalIgnoreCase), "the right code held nothing for this browser");
        var formToken = taken.Field("form");
        var choose = new Dictionary<string, string> { ["form"] = formToken, ["password"] = Password, ["again"] = Password };
        // Another browser (no cookie, or one of its own) can't choose the password.
        Check((await bench.SendAsync("/setup/password", form: choose)).Status == StatusCodes.Status403Forbidden
            && (await bench.SendAsync("/setup/password", ServerPage.SetupCookie + "=" + new string('0', 64), choose)).Status == StatusCodes.Status403Forbidden && bench.Page.SettingUp,
            "a browser that didn't give the code chose the password");
        bench.Clock.Now += ServerPage.SetupWindow;
        Check((await bench.SendAsync("/setup/password", setupCookie, choose)).Status == StatusCodes.Status403Forbidden && bench.Page.SettingUp, "the setup outlived its half hour");
        // A new code, and in time: the password is chosen, and the setup's grant is gone with it.
        bench.Clock.Now += PairingCodes.LongestWait;
        var again = await bench.SendAsync("/setup", form: new Dictionary<string, string> { ["code"] = Code() });
        var cookie = again.Cookie(ServerPage.SetupCookie)!;
        var chosen = await bench.SendAsync("/setup/password", cookie, new Dictionary<string, string> { ["form"] = again.Field("form"), ["password"] = Password, ["again"] = Password });
        Check(chosen.Status == StatusCodes.Status303SeeOther && chosen.Location == "/welcome" && chosen.Cookie(ServerPage.CookieName) is not null && !bench.Page.SettingUp, "the password chosen in time was refused");
        Console.WriteLine("PASS With no listener, the first run's password is chosen only in the browser that gave the setup code, and only within half an hour of it");
    }
}
