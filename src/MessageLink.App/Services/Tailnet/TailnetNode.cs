using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.App.Services.Helpers;

namespace MessageLink.App.Services.Tailnet;

/// <summary>
/// What the node said of itself (the helper's <c>status</c> event, <c>Status()</c> in android/tailnet): Tailscale's backend state (<c>NeedsLogin</c>,
/// <c>NeedsMachineAuth</c>, <c>Starting</c>, <c>Running</c>…), the sign-in page while one is needed, the signed-in account, this PC's name and address on the
/// Tailscale network, Tailnet Lock (<c>off</c>, <c>signed</c>, <c>unsigned</c> with <see cref="NodeKey"/>, <c>unknown</c>) and the key's expiry (RFC 3339, <c>off</c>, or
/// empty while unknown). Shown on the Server screen only: none of it is ever logged.
/// </summary>
internal sealed record TailnetStatus(string State, string? LoginUrl, string? User, string? Name, string? Address, string Lock, string? NodeKey, string? KeyExpiry)
{
    public bool Running => State == "Running";

    public static TailnetStatus? Parse(JsonElement status)
    {
        if (status.ValueKind != JsonValueKind.Object) return null;
        string? Text(string name) => status.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;
        if (Text("state") is not { } state) return null;
        return new(state, Text("login"), Text("user"), Text("name"), Text("address"), Text("lock") ?? "unknown", Text("nodeKey"), Text("keyExpiry"));
    }

    /// <summary>The sign-in page, only when it is Tailscale's own over https: nothing else is ever opened from what the helper says.</summary>
    public Uri? SignInPage => LoginUrl is { } url && Uri.TryCreate(url, UriKind.Absolute, out var page) && page.Scheme == Uri.UriSchemeHttps
        && (page.Host.Equals("tailscale.com", StringComparison.OrdinalIgnoreCase) || page.Host.EndsWith(".tailscale.com", StringComparison.OrdinalIgnoreCase)) ? page : null;
}

/// <summary>Another device on the Tailscale network, as the helper's <c>peers</c> lists it (android/tailnet <c>Peers()</c>). Never logged.</summary>
internal sealed record TailnetPeer(string Name, string Dns, string Address, string Id, bool Online, bool Mine, bool Tagged, string Os)
{
    public static IReadOnlyList<TailnetPeer> ParseList(JsonElement list)
    {
        if (list.ValueKind != JsonValueKind.Array) return [];
        var peers = new List<TailnetPeer>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string Text(string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
            bool Flag(string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
            peers.Add(new(Text("name"), Text("dns"), Text("address"), Text("id"), Flag("online"), Flag("mine"), Flag("tagged"), Text("os")));
        }
        return peers;
    }
}

/// <summary>How this PC's node stands, as the Server screen draws it.</summary>
internal enum TailnetPhase
{
    /// <summary>Not started: never signed in here, signed out, or not wanted.</summary>
    Off,
    /// <summary>Started, and Tailscale has not said yet where it stands.</summary>
    Starting,
    /// <summary>Tailscale wants the person to sign in (first use, or the key expired).</summary>
    NeedsLogin,
    /// <summary>Signed in, and the network's admin has to approve this PC.</summary>
    NeedsApproval,
    /// <summary>Running, and the network's Tailnet Lock has not signed this PC yet.</summary>
    Locked,
    Running,
    /// <summary>The helper could not run (missing, or its saved state could not be read).</summary>
    CouldNotStart,
}

/// <summary>A call to the helper that did not answer with a result: <see cref="Word"/> is its error word, <c>not_running</c> or <c>timeout</c>.</summary>
internal sealed class TailnetCallException(string word) : IOException($"The Tailscale helper did not answer ({word}).")
{
    public string Word { get; } = word;
}

/// <summary>What the dialer needs of a node: whether it is meant to be up, and its door (<see cref="MessageLink.Protocol.TailnetDial"/>).</summary>
internal interface ITailnetDoor
{
    bool Enabled { get; }
    /// <summary>The running helper's door port and that helper's own secret, read together so a port is never paired with another run's secret.</summary>
    (int Port, byte[] Secret)? Door { get; }
}

/// <summary>
/// This PC's own Tailscale node, so a laptop reaches its server away from home as the phone does, with nothing else to install:
/// <c>tailnet-helper.exe</c> beside the app (helpers/Tailnet/pc), run in the helpers' kill-on-close job with an empty environment (only <c>SystemRoot</c>, and
/// <c>TMP</c>/<c>TEMP</c> in its own folder), its state sealed in <c>&lt;data root&gt;\Tailnet</c>. Never through <c>HelperConnection</c>, which a client of a server
/// refuses to start.
/// <para>
/// Its input's first line is this run's door secret (32 random bytes, hex); every later line is one request. Its output is JSON lines only: the door's port, the
/// node's status whenever it changes, and replies matched by id. A helper that ends by itself is started again after 2 s, doubling to 5 minutes (back to 2 s after
/// a run of 10 minutes). Exit 3 is a sign-out: its state folder is removed and it is not started again unless asked. Exit 4 is a sealed state this Windows user
/// cannot read: said once, and not started again (the screen says Tailscale couldn't start).
/// </para>
/// <para>
/// Logged: <c>tailnet start</c>, <c>tailnet state=&lt;word&gt;</c> on a change, <c>tailnet door port_ok</c>, <c>tailnet exited code= restart_s=</c>,
/// <c>tailnet signed out from=settings|tailscale</c>. Never the sign-in page, the account, a name, an address or a device.
/// </para>
/// </summary>
internal sealed partial class TailnetNode : ITailnetDoor, IAsyncDisposable
{
    public const string Executable = "tailnet-helper";
    public const string StateFolderName = "Tailnet";
    /// <summary>The sealed node state (android/tailnet's store_windows.go): its presence means this PC has a Tailscale identity.</summary>
    public const string StateFile = "tailscaled.state.sealed";
    public const string NodeNameFile = "node-name";
    public const int SignedOutCode = 3, UnreadableCode = 4;

    internal static TimeSpan FirstWait { get; set; } = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan Settled = TimeSpan.FromMinutes(10);
    /// <summary>How long a stop gives the helper to close its node after its input ends, before it is killed.</summary>
    internal static TimeSpan StopWait { get; set; } = TimeSpan.FromSeconds(2);
    /// <summary>How long one call may wait for its reply; the helper bounds its own Tailscale calls at 3 to 10 s.</summary>
    internal static TimeSpan CallWait { get; set; } = TimeSpan.FromSeconds(15);
    private const int LongestLine = 1 << 20;

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex Label();

    [GeneratedRegex("^[A-Za-z]{1,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex StateWord();

    private readonly string executable, stateFolder;
    private readonly Action<string> log;
    private readonly Func<ProcessStartInfo, Process> launch;
    private readonly object gate = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> pending = new();
    private long nextId;
    private CancellationTokenSource? stopping;
    private Task supervising = Task.CompletedTask;
    private Process? running;
    // Done once the supervisor has dealt with the running helper's end (its state removed after a sign-out): what a stop and a sign-out wait for.
    private Task runEnded = Task.CompletedTask;
    private int? doorPort;
    // Each helper start gets its own door secret: one that reached whatever bound a freed port dies with the helper that used it.
    private byte[] secret = RandomNumberGenerator.GetBytes(32);
    private TailnetStatus? status;
    private string? loggedState;
    private bool wanted, unreadable, missing;
    // Set by a sign-out asked from here: the helper's exit 3 then removes the state; with startAgain it starts at once with none, to sign in anew.
    private int signingOut;
    private bool startAgain;
    private int unreadableLines;

    public TailnetNode(string executable, string stateFolder, Action<string> log, Func<ProcessStartInfo, Process>? launch = null)
    {
        this.executable = executable;
        this.stateFolder = stateFolder;
        this.log = log;
        this.launch = launch ?? Launch;
    }

    /// <summary>The running helper's door secret: new for each helper started, and given to every connection through its door.</summary>
    public byte[] Secret { get { lock (gate) return secret; } }

    /// <summary>The door's port on 127.0.0.1, while a helper that opened it runs.</summary>
    public int? DoorPort { get { lock (gate) return doorPort; } }

    public (int Port, byte[] Secret)? Door { get { lock (gate) return doorPort is { } port ? (port, secret) : null; } }

    public TailnetStatus? Status { get { lock (gate) return status; } }

    /// <summary>Started and meant to stay up (neither stopped, signed out nor unable to start).</summary>
    public bool Enabled { get { lock (gate) return wanted && !unreadable && !missing; } }

    /// <summary>The helper's saved state could not be read on this PC by this Windows user (exit 4).</summary>
    public bool Unreadable { get { lock (gate) return unreadable; } }

    public TailnetPhase Phase
    {
        get
        {
            lock (gate) return PhaseOf(wanted, unreadable || missing, status);
        }
    }

    /// <summary>The node's phase from what is known of it.</summary>
    internal static TailnetPhase PhaseOf(bool wanted, bool failed, TailnetStatus? status) =>
        failed ? TailnetPhase.CouldNotStart
        : !wanted ? TailnetPhase.Off
        : status?.State switch
        {
            "NeedsLogin" => TailnetPhase.NeedsLogin,
            "NeedsMachineAuth" => TailnetPhase.NeedsApproval,
            "Running" when status.Lock == "unsigned" => TailnetPhase.Locked,
            "Running" => TailnetPhase.Running,
            _ => TailnetPhase.Starting,
        };

    /// <summary>Something the screen shows changed: the phase, the status, the door. Raised on whatever thread saw it.</summary>
    public event Action? Changed;

    /// <summary>Whether <paramref name="stateFolder"/> holds a Tailscale identity for this PC.</summary>
    public static bool HasIdentity(string stateFolder) => File.Exists(Path.Combine(stateFolder, StateFile));

    /// <summary>
    /// This PC's name on the Tailscale network: <c>messagelink-</c> and the computer's name (lowercase, anything but a-z and 0-9 a dash), at most 63 characters, kept in
    /// <c>node-name</c> before the first start and used from then on, as the phone does, because Tailscale applies the name given at every start.
    /// </summary>
    public static string NodeName(string stateFolder, string machineName)
    {
        var file = Path.Combine(stateFolder, NodeNameFile);
        try
        {
            if (File.Exists(file) && File.ReadAllText(file).Trim() is var kept && Label().IsMatch(kept)) return kept;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        var name = ChosenName(machineName);
        try
        {
            Directory.CreateDirectory(stateFolder);
            File.WriteAllText(file, name, new UTF8Encoding(false));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        return name;
    }

    internal static string ChosenName(string machineName)
    {
        var text = new StringBuilder("messagelink-");
        foreach (var c in (machineName ?? "").ToLowerInvariant().Replace("'", "", StringComparison.Ordinal))
            text.Append(c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : '-');
        var name = text.ToString();
        if (name.Length > 63) name = name[..63];
        name = name.TrimEnd('-');
        return Label().IsMatch(name) && name.Length > "messagelink-".Length ? name : "messagelink-pc";
    }

    /// <summary>
    /// The helper's command: its state folder and name as arguments, its pipes, and an environment holding only <c>SystemRoot</c> (Windows' own libraries) and
    /// <c>TMP</c>/<c>TEMP</c> in its state folder, so nothing of the app's environment reaches it and Go's temporary files stay with its state.
    /// </summary>
    internal static ProcessStartInfo StartInfo(string executable, string stateFolder, string hostname)
    {
        var start = new ProcessStartInfo(Path.GetFullPath(executable))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetFullPath(stateFolder),
        };
        foreach (var argument in new[] { "--state", Path.GetFullPath(stateFolder), "--hostname", hostname }) start.ArgumentList.Add(argument);
        start.Environment.Clear();
        if (Environment.GetEnvironmentVariable("SystemRoot") is { Length: > 0 } systemRoot) start.Environment["SystemRoot"] = systemRoot;
        var temporary = Path.Combine(Path.GetFullPath(stateFolder), "tmp");
        start.Environment["TMP"] = temporary;
        start.Environment["TEMP"] = temporary;
        return start;
    }

    private static Process Launch(ProcessStartInfo start)
    {
        var process = HelperJob.Start(start);
        HelperJob.Assign(process);
        return process;
    }

    /// <summary>Starts the node, or does nothing when it runs already. Off the calling thread: the helper is started and watched on the pool.</summary>
    public void Start()
    {
        lock (gate)
        {
            // A supervisor that ends clears its own source in the same lock that sets its final state, so a start in the moment before its task completes is never lost.
            if (stopping is { IsCancellationRequested: false }) { wanted = true; return; }
            wanted = true;
            unreadable = missing = false;
            var mine = stopping = new CancellationTokenSource();
            supervising = Task.Run(() => SuperviseAsync(mine));
        }
        Raise();
    }

    /// <summary>Ends the node: no new start, its input ended (the helper closes the node and exits), and after <see cref="StopWait"/> a kill.</summary>
    public async Task StopAsync()
    {
        Process? process;
        Task watched, ended;
        lock (gate)
        {
            wanted = false;
            stopping?.Cancel();
            process = running;
            watched = supervising;
            ended = runEnded;
        }
        if (process is not null)
        {
            EndInput(process);
            try { await ended.WaitAsync(StopWait).ConfigureAwait(false); }
            catch (TimeoutException) { Kill(process); }
            catch (Exception) { }
        }
        try { await watched.WaitAsync(StopWait).ConfigureAwait(false); }
        catch (Exception) { }
        Raise();
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    /// <summary>
    /// Signs this PC out of Tailscale (Sign out, Use another account): the helper signs out and ends with exit 3, its state folder is removed, and with
    /// <paramref name="again"/> it starts at once with no identity, to sign in anew. With no helper running, only the folder is removed.
    /// </summary>
    public async Task SignOutAsync(bool again, CancellationToken cancellationToken = default)
    {
        Process? process;
        Task watched, ended;
        lock (gate)
        {
            process = running;
            watched = supervising;
            ended = runEnded;
            startAgain = again;
            if (process is not null) signingOut = 1;
            else
            {
                // Nothing to ask (never started, waiting to start again, or unable to start): the supervisor stops, and only the state goes.
                wanted = false;
                unreadable = missing = false;
                stopping?.Cancel();
            }
        }
        if (process is null)
        {
            try { await watched.WaitAsync(StopWait, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { }
            Forget();
            log("tailnet signed out from=settings");
            if (again) Start();
            else Raise();
            return;
        }
        var reply = "ok";
        try { await CallAsync("logout", null, cancellationToken).ConfigureAwait(false); }
        catch (TailnetCallException failed) { reply = failed.Word; }
        log($"tailnet sign_out reply={reply}");
        // The helper ends by itself after its logout; the supervisor removes the state when it does.
        try { await ended.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) { Kill(process); }
    }

    /// <summary>Every other device on the network, sorted by name.</summary>
    public async Task<IReadOnlyList<TailnetPeer>> PeersAsync(CancellationToken cancellationToken = default) =>
        TailnetPeer.ParseList(await CallAsync("peers", null, cancellationToken).ConfigureAwait(false));

    /// <summary>How this PC reaches the device: <c>direct</c>, <c>relayed</c>, <c>none</c> or <c>unknown</c>.</summary>
    public async Task<string> PathAsync(string? name, string? id, CancellationToken cancellationToken = default)
    {
        var answer = await CallAsync("path", new Dictionary<string, string> { ["name"] = name ?? "", ["id"] = id ?? "" }, cancellationToken).ConfigureAwait(false);
        return answer.ValueKind == JsonValueKind.String && answer.GetString() is "direct" or "relayed" or "none" or "unknown" ? answer.GetString()! : "unknown";
    }

    /// <summary>Asks Tailscale for a sign-in page: a node whose key expired while it ran gets none until asked.</summary>
    public Task LoginAsync(CancellationToken cancellationToken = default) => CallAsync("login", null, cancellationToken);

    /// <summary>Tells the node the network changed, so it finds its path again at once.</summary>
    public void NetworkChanged()
    {
        if (DoorPort is null) return;
        _ = CallAsync("networkChanged", null, CancellationToken.None).ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
    }

    private async Task<JsonElement> CallAsync(string method, object? parameters, CancellationToken cancellationToken, TimeSpan? wait = null)
    {
        Process? process;
        lock (gate) process = running;
        if (process is null) throw new TailnetCallException("not_running");
        var id = Interlocked.Increment(ref nextId);
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = reply;
        try
        {
            var line = JsonSerializer.Serialize(new Dictionary<string, object?> { ["id"] = id, ["method"] = method, ["params"] = parameters ?? new Dictionary<string, string>() });
            try
            {
                lock (process)
                {
                    process.StandardInput.Write(line + "\n");
                    process.StandardInput.Flush();
                }
            }
            catch (Exception failure) when (failure is IOException or ObjectDisposedException or InvalidOperationException) { throw new TailnetCallException("not_running"); }
            try { return await reply.Task.WaitAsync(wait ?? CallWait, cancellationToken).ConfigureAwait(false); }
            catch (TimeoutException) { throw new TailnetCallException("timeout"); }
        }
        finally { pending.TryRemove(id, out _); }
    }

    /// <summary>One line of the helper's output: its door, its status, or a reply. Anything else is counted, never kept.</summary>
    internal void Take(string line)
    {
        if (line.Length > LongestLine) { Interlocked.Increment(ref unreadableLines); return; }
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { Interlocked.Increment(ref unreadableLines); return; }
            if (root.TryGetProperty("event", out var kind) && kind.ValueKind == JsonValueKind.String)
            {
                switch (kind.GetString())
                {
                    case "door" when root.TryGetProperty("port", out var port) && port.TryGetInt32(out var number) && number is > 0 and < 65536:
                        lock (gate) doorPort = number;
                        log("tailnet door port_ok");
                        Raise();
                        return;
                    case "status" when root.TryGetProperty("status", out var body) && TailnetStatus.Parse(body) is { } said:
                        string? word = null;
                        lock (gate)
                        {
                            status = said;
                            var state = StateWord().IsMatch(said.State) ? said.State : "unknown";
                            if (state != loggedState) word = loggedState = state;
                        }
                        if (word is not null) log($"tailnet state={word}");
                        Raise();
                        return;
                }
                Interlocked.Increment(ref unreadableLines);
                return;
            }
            if (root.TryGetProperty("id", out var idValue) && idValue.TryGetInt64(out var id) && id > 0 && pending.TryGetValue(id, out var reply))
            {
                if (root.TryGetProperty("error", out var error))
                    reply.TrySetException(new TailnetCallException(error.ValueKind == JsonValueKind.String && error.GetString() is { } said && StateWord().IsMatch(said.Replace("_", "", StringComparison.Ordinal)) ? said : "failed"));
                else reply.TrySetResult(root.TryGetProperty("result", out var result) ? result.Clone() : default);
                return;
            }
            // A reply to nobody (id 0 is the helper's word for a request it could not read): counted only.
            Interlocked.Increment(ref unreadableLines);
        }
        catch (JsonException) { Interlocked.Increment(ref unreadableLines); }
    }

    private async Task SuperviseAsync(CancellationTokenSource mine)
    {
        var token = mine.Token;
        var wait = FirstWait;
        while (!token.IsCancellationRequested)
        {
            if (!File.Exists(executable))
            {
                lock (gate)
                {
                    missing = true;
                    if (ReferenceEquals(stopping, mine)) stopping = null;
                }
                log("tailnet start failed reason=no_helper");
                Raise();
                return;
            }
            Process? process = null;
            try
            {
                Directory.CreateDirectory(stateFolder);
                Directory.CreateDirectory(Path.Combine(stateFolder, "tmp"));
                process = launch(StartInfo(executable, stateFolder, NodeName(stateFolder, MachineName())));
            }
            catch (Exception failure) { log($"tailnet start failed type={failure.GetType().Name}"); }
            if (process is not null)
            {
                var ran = Stopwatch.StartNew();
                var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var runSecret = RandomNumberGenerator.GetBytes(32);
                lock (gate)
                {
                    running = process;
                    runEnded = ended.Task;
                    secret = runSecret;
                }
                log("tailnet start");
                try
                {
                    lock (process)
                    {
                        process.StandardInput.Write(Convert.ToHexStringLower(runSecret) + "\n");
                        process.StandardInput.Flush();
                    }
                }
                catch (Exception failure) when (failure is IOException or ObjectDisposedException or InvalidOperationException) { }
                // A stop that came while it was starting found nothing to end.
                if (token.IsCancellationRequested) EndInput(process);
                var errors = Task.Run(async () =>
                {
                    // Go writes only a crash here, which can name an address: drained and dropped.
                    try { while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is not null) { } }
                    catch (Exception) { }
                });
                try
                {
                    while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line) Take(line);
                }
                catch (Exception) { }
                // Its output ended: the helper is gone or going and its port is free for anything to bind, so no dial is given that port from now.
                lock (gate) doorPort = null;
                try { await process.WaitForExitAsync().ConfigureAwait(false); } catch (Exception) { }
                await errors.ConfigureAwait(false);
                var code = Code(process);
                lock (gate)
                {
                    running = null;
                    doorPort = null;
                    status = null;
                    loggedState = null;
                }
                foreach (var waiting in pending.Values) waiting.TrySetException(new TailnetCallException("not_running"));
                var extra = Interlocked.Exchange(ref unreadableLines, 0) is var dropped and > 0 ? $" unreadable_lines={dropped}" : "";
                process.Dispose();
                try
                {
                    // Read on every exit, so a flag left by a sign-out never applies to a later, unrelated one.
                    var asked = Interlocked.Exchange(ref signingOut, 0) == 1;
                    if (token.IsCancellationRequested)
                    {
                        lock (gate) startAgain = false;
                        log($"tailnet stopped code={code}{extra}");
                        Raise();
                        return;
                    }
                    var signedOut = code == SignedOutCode.ToString(CultureInfo.InvariantCulture);
                    // Once a sign-out is asked, any end is the sign-out: a helper killed after its logout went unanswered, or one that crashed first, must not come
                    // back on the identity the person asked to leave.
                    if (asked || signedOut)
                    {
                        Forget();
                        log($"tailnet signed out from={(asked ? "settings" : "tailscale")}{(signedOut ? "" : $" code={code}")}{extra}");
                        bool again;
                        lock (gate)
                        {
                            again = asked && startAgain;
                            startAgain = false;
                            if (!again)
                            {
                                wanted = false;
                                if (ReferenceEquals(stopping, mine)) stopping = null;
                            }
                        }
                        Raise();
                        if (!again) return;
                        wait = FirstWait;
                        continue;
                    }
                    if (code == UnreadableCode.ToString(CultureInfo.InvariantCulture))
                    {
                        lock (gate)
                        {
                            unreadable = true;
                            if (ReferenceEquals(stopping, mine)) stopping = null;
                        }
                        log($"tailnet exited code={code} reason=unreadable{extra}");
                        Raise();
                        return;
                    }
                    if (ran.Elapsed >= Settled) wait = FirstWait;
                    log($"tailnet exited code={code} restart_s={(long)Math.Ceiling(wait.TotalSeconds)}{extra}");
                    Raise();
                }
                finally { ended.TrySetResult(); }
            }
            try { await Task.Delay(wait, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            wait = wait * 2 > LongestWait ? LongestWait : wait * 2;
        }
    }

    private static string MachineName()
    {
        try { return Environment.MachineName; }
        catch (InvalidOperationException) { return "pc"; }
    }

    // The node's state, removed so the next start is a new device: whatever is in the folder is the node's. A link is unlinked, never followed.
    private void Forget()
    {
        try
        {
            if (!Directory.Exists(stateFolder)) return;
            if (new DirectoryInfo(stateFolder).LinkTarget is not null) { Directory.Delete(stateFolder, false); return; }
            foreach (var file in Directory.EnumerateFiles(stateFolder)) File.Delete(file);
            foreach (var folder in Directory.EnumerateDirectories(stateFolder)) DeleteTree(folder);
            Directory.Delete(stateFolder, false);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            log($"tailnet forget failed type={failure.GetType().Name}");
        }
    }

    private static void DeleteTree(string folder)
    {
        if (new DirectoryInfo(folder).LinkTarget is not null) { Directory.Delete(folder, false); return; }
        foreach (var file in Directory.EnumerateFiles(folder)) File.Delete(file);
        foreach (var inner in Directory.EnumerateDirectories(folder)) DeleteTree(inner);
        Directory.Delete(folder, false);
    }

    private static string Code(Process process)
    {
        try { return process.ExitCode.ToString(CultureInfo.InvariantCulture); }
        catch (Exception) { return "unknown"; }
    }

    private static void EndInput(Process process)
    {
        try { lock (process) process.StandardInput.Close(); } catch (Exception) { }
    }

    private static void Kill(Process process)
    {
        try { process.Kill(); } catch (Exception) { }
    }

    private void Raise()
    {
        try { Changed?.Invoke(); }
        catch (Exception failure) { log($"tailnet changed handler error={failure.GetType().Name}"); }
    }
}
