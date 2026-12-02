using System.Security.Cryptography;
using System.Text;
using MessageLink.Server.Linux;

// The fakes behind the Chrome-on-the-server checks: an X server that records what was done to it, a Chrome launcher
// that starts nothing, a cookie store that says what a script tells it to, and a picture encoder that makes no picture.
// Every value in them is synthetic.

/// <summary>An X display that does nothing but remember: every input operation is a line in <see cref="Ops"/>, in
/// order, from every connection to it.</summary>
internal sealed class FakeXServer
{
    private readonly object gate = new();
    private readonly List<string> ops = [];
    public int Width { get; init; } = 1280;
    public int Height { get; init; } = 800;
    public KeyboardMap Keyboard { get; } = BuildKeyboard();
    public int Opened, Disposed, UsedAfterDispose;
    public volatile byte Shade;
    public volatile bool Gone;
    /// <summary>Called with every input operation just after it is done (the harness takes the display away at a chosen
    /// one).</summary>
    public volatile Action<string>? Hook;
    /// <summary>Captures answer nothing (null) while this is set, as a display that has stopped answering without an
    /// error would.</summary>
    public volatile bool Silent;
    public string[] Ops { get { lock (gate) return [.. ops]; } }
    public void Add(string op) { lock (gate) ops.Add(op); }
    public void Clear() { lock (gate) ops.Clear(); }

    /// <summary>The keycode a character's key has in the fake keyboard: letters and digits, with the upper case and the
    /// symbol on level 1.</summary>
    internal const string Characters = "abcdefghijklmnopqrstuvwxyz0123456789-. @";
    public static int KeycodeOf(char character) => 20 + Characters.IndexOf(char.ToLowerInvariant(character));
    public const int ShiftKeycode = 50, ControlKeycode = 37, ReturnKeycode = 36, TabKeycode = 23, F5Keycode = 71;

    private static KeyboardMap BuildKeyboard()
    {
        const int first = 8, last = 255, per = 2;
        var syms = new long[(last - first + 1) * per];
        void Set(int keycode, long level0, long level1 = 0) { syms[(keycode - first) * per] = level0; syms[(keycode - first) * per + 1] = level1; }
        foreach (var character in Characters)
        {
            var upper = char.IsLetter(character) ? char.ToUpperInvariant(character) : character == '1' ? '!' : '\0';
            Set(KeycodeOf(character), character, upper);
        }
        Set(ShiftKeycode, 0xffe1); Set(ControlKeycode, 0xffe3); Set(ReturnKeycode, 0xff0d); Set(TabKeycode, 0xff09); Set(F5Keycode, 0xffc2);
        Set(22, 0xff08); Set(119, 0xffff); Set(9, 0xff1b); Set(113, 0xff51); Set(111, 0xff52); Set(114, 0xff53); Set(116, 0xff54); Set(110, 0xff50); Set(115, 0xff57); Set(112, 0xff55); Set(117, 0xff56);
        return new KeyboardMap(first, per, syms);
    }

    public IXDisplay Connect() { Interlocked.Increment(ref Opened); return new Connection(this); }

    private sealed class Connection(FakeXServer server) : IXDisplay
    {
        public int Width => server.Width;
        public int Height => server.Height;
        public KeyboardMap Keyboard => server.Keyboard;
        public byte[]? Capture()
        {
            if (server.Gone) throw new IOException("x_unavailable");
            if (server.Silent) return null;
            var pixels = new byte[server.Width * server.Height * 4];
            Array.Fill(pixels, server.Shade);
            return pixels;
        }
        public void MotionTo(int x, int y) => Do($"move {x},{y}");
        public void Button(int button, bool press) => Do($"button {button} {(press ? "down" : "up")}");
        public void Key(int keycode, bool press) => Do($"key {keycode} {(press ? "down" : "up")}");
        public void SetKeysym(int keycode, long keysym)
        {
            Do($"map {keycode}={keysym:x}");
            server.Keyboard.Keysyms.AsSpan((keycode - server.Keyboard.FirstKeycode) * server.Keyboard.PerKeycode, server.Keyboard.PerKeycode).Fill(keysym);
        }
        public bool FocusBrowser() { Do("focus"); return true; }
        public void Sync() { if (Volatile.Read(ref disposed) != 0) Interlocked.Increment(ref server.UsedAfterDispose); if (server.Gone) throw new IOException("x_unavailable"); }
        private int disposed;
        public void Dispose() { Interlocked.Exchange(ref disposed, 1); Interlocked.Increment(ref server.Disposed); }
        private void Do(string op)
        {
            if (Volatile.Read(ref disposed) != 0) Interlocked.Increment(ref server.UsedAfterDispose);
            if (server.Gone) throw new IOException("x_unavailable");
            server.Add(op);
            server.Hook?.Invoke(op);
        }
    }
}

internal sealed class FakeXConnector(FakeXServer server) : IXConnector
{
    public List<(int Display, string File)> Opens { get; } = [];
    public IXDisplay Open(int displayNumber, string authorityFile)
    {
        lock (Opens) Opens.Add((displayNumber, authorityFile));
        return server.Connect();
    }
}

internal sealed class FakeChromeLauncher : IChromeLauncher
{
    private readonly object gate = new();
    public List<string> Starts { get; } = [];
    /// <summary>The page each start opened (null: the configuration page).</summary>
    public List<string?> Pages { get; } = [];
    public int Closed, Killed;
    public bool NeverUp;
    /// <summary>How long a closing Chrome takes to exit (a real one takes seconds to write its state).</summary>
    public TimeSpan CloseDelay;
    private Running? last;

    public IChromeRunning Start(string profileFolder, string? page = null)
    {
        lock (gate)
        {
            Starts.Add(profileFolder);
            Pages.Add(page);
            last = new Running(this, profileFolder);
            return last;
        }
    }

    public int StartCount { get { lock (gate) return Starts.Count; } }

    /// <summary>The newest Chrome dies by itself.</summary>
    public void Crash() { lock (gate) last?.End(); }

    private sealed class Running(FakeChromeLauncher owner, string folder) : IChromeRunning
    {
        private readonly TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string AuthorityFile { get; } = Path.Combine(folder, ".xauth");
        public Task Exited => exited.Task;
        public Task<int?> DisplayAsync(CancellationToken cancellationToken) => Task.FromResult<int?>(owner.NeverUp ? null : 7);
        public void Close()
        {
            Interlocked.Increment(ref owner.Closed);
            if (owner.CloseDelay > TimeSpan.Zero) _ = Task.Delay(owner.CloseDelay).ContinueWith(_ => End(), TaskScheduler.Default);
            else End();
        }
        public void Kill() { Interlocked.Increment(ref owner.Killed); End(); }
        public void End() => exited.TrySetResult();
        public ValueTask DisposeAsync() { End(); return ValueTask.CompletedTask; }
    }
}

/// <summary>A cookie store that answers what it is told, one answer per read and then the last for ever.</summary>
internal sealed class ScriptedCookies : IChromeCookieSource
{
    private readonly object gate = new();
    private readonly Queue<ChromeCookieRead?> script = new();
    private ChromeCookieRead? current;
    public int Reads;
    public List<string> Folders { get; } = [];
    /// <summary>The service each read asked for, in order (Messages' reads are the two-argument form).</summary>
    public List<string> Services { get; } = [];
    private readonly Dictionary<string, ChromeCookieRead?> perFolder = new(StringComparer.Ordinal);

    public void Set(ChromeCookieRead? read) { lock (gate) { script.Clear(); current = read; } }
    public void Then(params ChromeCookieRead?[] reads) { lock (gate) foreach (var read in reads) script.Enqueue(read); }
    /// <summary>What a read of this profile folder answers, whatever is scripted (a Voice profile's jar beside the
    /// Messages one's).</summary>
    public void SetFor(string folder, ChromeCookieRead? read) { lock (gate) perFolder[folder] = read; }

    public Task<ChromeCookieRead?> ReadAsync(string profileFolder, CancellationToken cancellationToken) => ReadAsync(profileFolder, ChromiumRenewalTarget.Messages, cancellationToken);

    public Task<ChromeCookieRead?> ReadAsync(string profileFolder, ChromiumRenewalTarget target, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            Reads++;
            Folders.Add(profileFolder);
            Services.Add(target.Service);
            var answer = current;
            if (perFolder.TryGetValue(profileFolder, out var own)) answer = own;
            else if (script.Count > 0) answer = current = script.Dequeue();
            return Task.FromResult(answer is null ? null : new ChromeCookieRead(new Dictionary<string, string>(answer.Cookies, StringComparer.Ordinal), answer.SidtsLifetime, answer.Target));
        }
    }

    /// <summary>A complete Voice sign-in (the five account cookies and Voice's own <c>OSID</c>, which only a Voice page
    /// that loaded sets) with this timestamp cookie, or none; every value is synthetic.</summary>
    public static ChromeCookieRead VoiceJar(string? sidts = "voice-sidts-1", bool osid = true, bool complete = true, string sid = "voice-sid-synthetic")
    {
        var cookies = new Dictionary<string, string>(StringComparer.Ordinal) { ["SID"] = sid };
        if (complete) foreach (var name in new[] { "HSID", "SSID", "APISID", "SAPISID" }) cookies[name] = "voice-" + name.ToLowerInvariant() + "-synthetic";
        if (osid) cookies["OSID"] = "voice-osid-synthetic";
        if (sidts is not null) cookies["__Secure-1PSIDTS"] = sidts;
        return new ChromeCookieRead(cookies, sidts is null ? "none" : "525599", ChromiumRenewalTarget.Voice);
    }

    /// <summary>A complete Google sign-in with this timestamp cookie; every value is synthetic.</summary>
    public static ChromeCookieRead Jar(string sidts = "sidts-synthetic-1", bool complete = true, string sid = "sid-synthetic-value")
    {
        var cookies = new Dictionary<string, string>(StringComparer.Ordinal) { ["SID"] = sid, ["__Secure-1PSIDTS"] = sidts };
        if (complete)
            foreach (var name in new[] { "HSID", "SSID", "OSID", "APISID", "SAPISID" }) cookies[name] = name.ToLowerInvariant() + "-synthetic-value";
        return new ChromeCookieRead(cookies, "525599");
    }

    /// <summary>A whole sign-in with no timestamp cookie at all, as Google can give the server's own Chrome.</summary>
    public static ChromeCookieRead NoTimestamp()
    {
        var cookies = new Dictionary<string, string>(Jar().Cookies, StringComparer.Ordinal);
        cookies.Remove("__Secure-1PSIDTS");
        return new ChromeCookieRead(cookies, "none");
    }
}

internal sealed class FakeEncoder : IFrameEncoder
{
    public int Calls;
    public List<int> Qualities { get; } = [];
    /// <summary>Qualities at or above this one make a picture too large for the protocol.</summary>
    public int TooLargeFrom = int.MaxValue;
    public string? Encode(byte[] bgra, int width, int height, int quality)
    {
        Interlocked.Increment(ref Calls);
        lock (Qualities) Qualities.Add(quality);
        return quality >= TooLargeFrom ? new string('A', MessageLink.Protocol.RemoteSignIn.MaxFrameCharacters + 1) : Convert.ToBase64String(Encoding.ASCII.GetBytes("FRAME-" + bgra[0]));
    }
}

/// <summary>A Chrome cookie database as Chrome writes it (the columns that matter), with known plaintext, encrypted by
/// this file's own code and not by the server's.</summary>
internal static class ChromeFixture
{
    public static byte[] Encrypt(string plain, string hostKey, bool domainHash, string prefix = "v10")
    {
        var body = Encoding.UTF8.GetBytes(plain);
        if (domainHash) body = [.. SHA256.HashData(Encoding.UTF8.GetBytes(hostKey)), .. body];
        using var aes = Aes.Create();
        aes.Key = Rfc2898DeriveBytes.Pbkdf2(Encoding.ASCII.GetBytes("peanuts"), Encoding.ASCII.GetBytes("saltysalt"), 1, HashAlgorithmName.SHA1, 16);
        var cipher = aes.EncryptCbc(body, Enumerable.Repeat((byte)' ', 16).ToArray(), PaddingMode.PKCS7);
        return [.. Encoding.ASCII.GetBytes(prefix), .. cipher];
    }

    public static long ChromeTime(DateTimeOffset when) => (when.ToUnixTimeSeconds() + 11_644_473_600L) * 1_000_000L;
}

/// <summary>The Voice accounts as the server's sign-in adds an account to them: it records what it was handed (the
/// cookies, the profile id and whether that profile existed then), and can refuse or wait.</summary>
internal sealed class FakeVoiceAccounts : MessageLink.Core.Services.IGoogleVoiceAccounts
{
    public List<(Dictionary<string, string> Cookies, string ProfileId, bool ProfileExisted)> Adds { get; } = [];
    public Exception? Fail;
    public TaskCompletionSource? Hold;
    public int Restores, SignOuts;
    public IReadOnlyList<MessageLink.Core.Services.GoogleVoiceAccountState> Accounts => [];
    public IReadOnlyList<string> KnownAccountKeys => [];
    public event EventHandler? Changed { add { } remove { } }
    public Task<IReadOnlyList<string>> RestoreAsync(CancellationToken cancellationToken = default) { Restores++; return Task.FromResult<IReadOnlyList<string>>([]); }
    public async Task<MessageLink.Core.Services.GoogleVoiceAccountState> AddAsync(Dictionary<string, string> cookies, string profileId, CancellationToken cancellationToken = default)
    {
        var existed = MessageLink.App.GoogleSignInProfile.TryOpen(profileId, out _, MessageLink.App.GoogleSignInProfile.VoiceService);
        lock (Adds) Adds.Add((new Dictionary<string, string>(cookies, StringComparer.Ordinal), profileId, existed));
        cookies.Clear();
        if (Hold is { } hold) await hold.Task.WaitAsync(cancellationToken);
        if (Fail is { } failure) throw failure;
        return new("voicekey0000000a", "+1 555 0100", "Connected", 3, true);
    }
    public Task SignOutAsync(string key) { SignOuts++; return Task.CompletedTask; }
}
