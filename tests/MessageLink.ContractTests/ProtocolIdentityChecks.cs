using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using static ProtocolTransportChecks;

// Saved-message scopes and the Google profile in the server's pushed state. The server computes who is paired, the key
// local data is filed under and each account's saved-message scope; a client reads them from the state, and before the
// first state from its own protected memory of the last one, so a launch never waits for the host. Everything runs on
// synthetic ports and a temporary folder; no account or session is touched.
internal static class ProtocolIdentityChecks
{
    public static async Task RunAsync()
    {
        await PortAsync();
        await WireAsync();
        await MemoryAsync();
        await ConservativeAsync();
        await BuilderAsync();
        await ProfileAsync();
        Wiring();
    }

    private const string VoiceKey = "0123456789abcdef", OtherVoiceKey = "fedcba9876543210";
    private const string DeviceMarker = "device-secret-marker";
    private const string InstagramAccount = "instagram:account";

    // The Google profile as GoogleSessionProfile hands it out: a hash of the paired device, never the device.
    private static string Paired => GoogleLocalProfile.DeviceProfile(DeviceMarker);

    private sealed class Tokens(string? value) : IAccessTokenStore
    {
        public volatile string? Value = value;
        public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => new(Value);
    }

    // The scopes as the window would compute them for itself, written out as the reference the server's must match.
    private static async Task<Dictionary<string, string>> Before(bool paired, Tokens tokens, string? messenger, string[] voice, string[] instagram)
    {
        var scopes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (paired && await NotificationIdentity.ProfileAsync(tokens) is { } google) scopes[GoogleModels.Account] = "google:" + google;
        if (messenger is not null) scopes[MessengerModels.Account] = messenger;
        foreach (var key in voice) scopes[GoogleVoiceIds.Account(key)] = GoogleVoiceIds.Account(key);
        foreach (var id in instagram) scopes[id] = id;
        return scopes;
    }

    private static ServerIdentityPort Port(Tokens tokens, bool paired, string? messenger, string[] voice, string[] instagram) =>
        new(tokens, () => paired, () => messenger, () => voice, _ => Task.FromResult<IReadOnlyList<string>>(instagram));

    private static string Json(ServerIdentity identity) => JsonSerializer.Serialize(identity, ProtocolJson.Options);

    private static string MessengerScope => "messenger:" + NotificationIdentity.Hash("synthetic-self");

    // ---- The rules, on the server ----

    private static async Task PortAsync()
    {
        var tokens = new Tokens(Paired);
        var now = await Port(tokens, true, MessengerScope, [OtherVoiceKey, VoiceKey], [InstagramAccount]).ReadAsync();
        var expected = await Before(true, tokens, MessengerScope, [OtherVoiceKey, VoiceKey], [InstagramAccount]);
        Check(now.GooglePaired && now.LocalKey == Paired);
        Check(now.SavedScopes.Count == 5 && expected.Count == 5, "five accounts, each once");
        // The same strings the window keyed saved messages by, under the same account ids.
        Check(now.SavedScopes.All(scope => expected.TryGetValue(scope.AccountId, out var old) && old == scope.Scope), "a scope differs from the window's own rule");
        Check(now.SavedScopes.Select(scope => scope.AccountId).SequenceEqual(now.SavedScopes.Select(scope => scope.AccountId).Order(StringComparer.Ordinal)), "sorted by account id");
        Check(Json(now) == Json(await Port(tokens, true, MessengerScope, [VoiceKey, OtherVoiceKey], [InstagramAccount]).ReadAsync()), "the same identity is the same JSON whatever order the backends list it in");

        // Not paired: the key may still exist (the fixed unpaired name while another service is signed in), and Google
        // has no scope.
        var unpaired = await Port(new Tokens(GoogleLocalProfile.Unpaired), false, null, [VoiceKey], []).ReadAsync();
        Check(!unpaired.GooglePaired && unpaired.LocalKey == GoogleLocalProfile.Unpaired && unpaired.SavedScopes.Select(scope => scope.AccountId).SequenceEqual([GoogleVoiceIds.Account(VoiceKey)]));
        var nobody = await Port(new Tokens(null), false, null, [], []).ReadAsync();
        Check(!nobody.GooglePaired && nobody.LocalKey is null && nobody.SavedScopes.Count == 0 && Json(nobody) == Json(ServerIdentity.Unknown));
        // A pairing whose key is blank names no Google account.
        var blank = await Port(new Tokens(" "), true, null, [], []).ReadAsync();
        Check(blank.GooglePaired && blank.LocalKey is null && blank.SavedScopes.Count == 0);

        // The window's profile is a function of the key alone, so a client holding only the key reads the same profile.
        Check(await NotificationIdentity.ProfileAsync(new IdentityAccessTokens(new FixedIdentity(now))) == await NotificationIdentity.ProfileAsync(tokens));
        Console.WriteLine("PASS The host's identity port answers the rules the window used (Google paired and its local key, the saved-message scope of each signed-in account) in a fixed order, and a client holding only the key reads the same profile");
    }

    private sealed class FixedIdentity(ServerIdentity identity) : IServerIdentity
    {
        public bool GooglePaired => identity.GooglePaired;
        public Task<ServerIdentity> ReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(identity);
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public event EventHandler? Changed { add { } remove { } }
    }

    // ---- Direct and proxied give the same scopes and profile ----

    private static async Task WireAsync()
    {
        var tokens = new Tokens(Paired);
        var port = Port(tokens, true, MessengerScope, [VoiceKey], [InstagramAccount]);
        var direct = await port.ReadAsync();
        using var rig = new ProtocolStateChecks.Rig(identity: port);
        using var client = new StateIdentity(rig.Cache);
        using var stop = new CancellationTokenSource();
        var receiver = new ProtocolStateChecks.Receiver();
        var running = rig.Feed.RunAsync(receiver.Receive, stop.Token);
        await Until(() => rig.Cache.HasState, "the first state");

        var viaState = await Within(client.ReadAsync());
        Check(Json(viaState) == Json(direct), "the proxied identity differs from the direct one");
        Check(client.GooglePaired == port.GooglePaired);
        var clientTokens = new IdentityAccessTokens(client);
        Check(await clientTokens.GetAsync() == await tokens.GetAsync());
        Check(await NotificationIdentity.ProfileAsync(clientTokens) == await NotificationIdentity.ProfileAsync(tokens), "the profile the window draws with differs");
        var asked = (await client.ReadAsync()).SavedScopes.ToDictionary(scope => scope.AccountId, scope => scope.Scope);
        var before = await Before(true, tokens, MessengerScope, [VoiceKey], [InstagramAccount]);
        Check(asked.Count == before.Count && asked.All(pair => before.TryGetValue(pair.Key, out var old) && old == pair.Value), "the proxied scopes are not the window's old ones");

        // A change on the server reaches the client as a changed state, once; one that changes nothing appends nothing.
        var seen = new ConcurrentQueue<string>();
        rig.Cache.IdentityChanged += (_, identity) => seen.Enqueue(Json(identity));
        var appended = rig.Publisher.Appended;
        Check(!rig.Publisher.Refresh() && rig.Publisher.Appended == appended, "an unchanged identity appended a state");
        tokens.Value = GoogleLocalProfile.DeviceProfile("another-device");
        Check(rig.Publisher.Refresh());
        await Until(() => seen.Count == 1, "the changed identity");
        Check((await client.ReadAsync()).LocalKey == tokens.Value && await NotificationIdentity.ProfileAsync(clientTokens) == await NotificationIdentity.ProfileAsync(tokens));
        Check((await client.ReadAsync()).SavedScopes.Single(scope => scope.AccountId == GoogleModels.Account).Scope == "google:" + await NotificationIdentity.ProfileAsync(tokens), "the Google scope followed the key");
        // A connection that is lost leaves the identity: what is paired does not depend on the link.
        rig.Cache.MarkLost();
        Check(Json(await client.ReadAsync()) == Json(await port.ReadAsync()) && client.GooglePaired);

        // The state travels as JSON and survives it unchanged.
        var state = rig.Publisher.Latest!.Value.State;
        var round = JsonSerializer.Deserialize<ServerState>(JsonSerializer.Serialize(state, ProtocolJson.Options), ProtocolJson.Options)!;
        Check(Json(round.Identity!) == Json(state.Identity!));
        // A state from a server that had none carries no identity, and a client that knew one keeps it.
        var without = state with { Identity = null };
        Check(!JsonSerializer.Serialize(without, ProtocolJson.Options).Contains("\"identity\"", StringComparison.Ordinal));
        rig.Cache.Apply(without);
        Check(Json(await client.ReadAsync()) == Json(await port.ReadAsync()), "a state without an identity forgot the one known");
        stop.Cancel();
        await Within(running);
        Console.WriteLine("PASS Direct and proxied agree: the identity read from the pushed state is the host's own, scope for scope, and so is the profile the window draws with; a change reaches the client once and an unchanged one appends nothing");
    }

    // ---- The first frame draws from this PC's own memory ----

    private sealed class Protector : IStateProtector
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        public int Protected;
        public Task<byte[]> ProtectAsync(byte[] value)
        {
            Interlocked.Increment(ref Protected);
            var output = new byte[value.Length + 28];
            RandomNumberGenerator.Fill(output.AsSpan(0, 12));
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(output.AsSpan(0, 12), value, output.AsSpan(28), output.AsSpan(12, 16));
            return Task.FromResult(output);
        }
        public Task<byte[]> UnprotectAsync(byte[] value)
        {
            var output = new byte[value.Length - 28];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(value.AsSpan(0, 12), value.AsSpan(28), value.AsSpan(12, 16), output);
            return Task.FromResult(output);
        }
    }

    private static ServerState StateWith(ServerIdentity? identity) => new([], new(false, false, false, MessengerEncryption.Unknown), new(false, false, null, null),
        new(false, false, false, false, null, null, false), [], [], new ServerLimits(), new TypingState(), new AccountRevisions(), identity);

    private static async Task MemoryAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "nb-identity-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(folder, "identity.protected");
            var protector = new Protector();
            var remembered = new ServerIdentity(true, Paired, [new(GoogleModels.Account, "google:" + NotificationIdentity.ProfileOf(Paired)), new(GoogleVoiceIds.Account(VoiceKey), GoogleVoiceIds.Account(VoiceKey))]);
            var memory = new LastKnownIdentity(path, protector);
            Check(await memory.LoadAsync() is null, "no file is no memory");
            await memory.SaveAsync(remembered);
            var text = System.Text.Encoding.UTF8.GetString(await File.ReadAllBytesAsync(path));
            Check(!text.Contains(Paired, StringComparison.Ordinal) && !text.Contains("google:", StringComparison.Ordinal), "the memory is not in the clear");
            Check(Directory.EnumerateFiles(folder).Count() == 1, "nothing else is left beside it");
            Check(Json((await new LastKnownIdentity(path, protector).LoadAsync())!) == Json(remembered));

            // Before any state, with the server not heard from at all, the first frame is drawn from the memory.
            var cache = new ServerStateCache();
            using var client = new StateIdentity(cache, new LastKnownIdentity(path, protector));
            Check(!cache.HasState);
            Check(client.GooglePaired, "paired, from the memory");
            Check(Json(await Within(client.ReadAsync())) == Json(remembered), "the identity, from the memory");
            Check(await NotificationIdentity.ProfileAsync(new IdentityAccessTokens(client)) == NotificationIdentity.ProfileOf(Paired), "the profile the window draws with, from the memory");

            // A first state that says the same writes nothing again. A state that differs replaces what the client
            // answers and what the disk holds.
            var calls = Volatile.Read(ref protector.Protected);
            cache.Apply(StateWith(remembered));
            var changed = remembered with { GooglePaired = false, LocalKey = GoogleLocalProfile.Unpaired, SavedScopes = [new(GoogleVoiceIds.Account(VoiceKey), GoogleVoiceIds.Account(VoiceKey))] };
            cache.Apply(StateWith(changed));
            Check(!client.GooglePaired && Json(await client.ReadAsync()) == Json(changed), "the state that differs wins");
            await Until(async () => await new LastKnownIdentity(path, protector).LoadAsync() is { } saved && Json(saved) == Json(changed), "the changed identity saved");
            Check(Volatile.Read(ref protector.Protected) == calls + 1, "an identity the disk already held was written again: " + (Volatile.Read(ref protector.Protected) - calls));
            // A later run draws from it.
            using var next = new StateIdentity(new ServerStateCache(), new LastKnownIdentity(path, protector));
            Check(!next.GooglePaired && Json(await next.ReadAsync()) == Json(changed));

            // A memory that cannot be trusted is none: damaged, too large, or protected by another key.
            await File.WriteAllBytesAsync(path, [1, 2, 3, 4]);
            Check(await new LastKnownIdentity(path, protector).LoadAsync() is null);
            await File.WriteAllBytesAsync(path, new byte[70 * 1024]);
            Check(await new LastKnownIdentity(path, protector).LoadAsync() is null);
            await memory.SaveAsync(remembered);
            Check(await new LastKnownIdentity(path, new Protector()).LoadAsync() is null);
            using var damaged = new StateIdentity(new ServerStateCache(), new LastKnownIdentity(path, new Protector()));
            Check(!damaged.GooglePaired && Json(await damaged.ReadAsync()) == Json(ServerIdentity.Unknown));
            Console.WriteLine("PASS Before the first state the client answers from its protected memory of the last identity and never waits for the host; a state that differs replaces it once; a damaged, oversized or foreign memory is none");
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }

    private static async Task Until(Func<Task<bool>> condition, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!await condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException(what + " never held");
            await Task.Delay(10);
        }
    }

    private static Task Until(Func<bool> condition, string what) => Until(() => Task.FromResult(condition()), what);

    private static async Task ConservativeAsync()
    {
        // No state and no memory: unknown capability means unavailable. Not paired, no key, no account.
        var cache = new ServerStateCache();
        using var client = new StateIdentity(cache);
        Check(!client.GooglePaired && Json(await Within(client.ReadAsync())) == Json(ServerIdentity.Unknown));
        Check(await new IdentityAccessTokens(client).GetAsync() is null && await NotificationIdentity.ProfileAsync(new IdentityAccessTokens(client)) is null);
        // A server that sends no identity changes nothing, even with a state.
        cache.Apply(StateWith(null));
        Check(!client.GooglePaired && Json(await client.ReadAsync()) == Json(ServerIdentity.Unknown) && cache.Identity is null);
        // A cache primed with the host's first state (the in-process loopback) answers at once, with no memory to read.
        var identity = new ServerIdentity(true, Paired, [new(MessengerModels.Account, MessengerScope)]);
        var primed = new ServerStateCache();
        primed.Apply(StateWith(identity));
        using var immediate = new StateIdentity(primed);
        Check(immediate.GooglePaired && Json(await immediate.ReadAsync()) == Json(identity));
        // The event is for changes: an identity the client already holds is not announced again.
        var heard = 0;
        primed.IdentityChanged += (_, _) => Interlocked.Increment(ref heard);
        primed.Apply(StateWith(identity) with { Revisions = new AccountRevisions(1) });
        Check(Volatile.Read(ref heard) == 0, "an unchanged identity was announced");
        Console.WriteLine("PASS With no state and no memory the client answers conservatively (not paired, no key, no account); a host that sends no identity changes nothing; a primed cache answers at once");
    }

    // ---- The builder ----

    private sealed class Throwing : IServerIdentity
    {
        public bool GooglePaired => true;
        public Task<ServerIdentity> ReadAsync(CancellationToken cancellationToken = default) => throw new IOException("synthetic");
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public event EventHandler? Changed { add { } remove { } }
    }

    private static async Task BuilderAsync()
    {
        var tokens = new Tokens(Paired);
        var port = Port(tokens, true, MessengerScope, [VoiceKey], [InstagramAccount]);
        using (var rig = new ProtocolStateChecks.Rig(identity: port))
        {
            var state = rig.Publisher.Latest!.Value.State;
            Check(state.Identity is { GooglePaired: true } && Json(state.Identity) == Json(await port.ReadAsync()));
            var text = JsonSerializer.Serialize(state, ProtocolJson.Options);
            // Only one-way values cross: the device the key was derived from, and every raw account name, are nowhere
            // in the state or the server's log.
            Check(!text.Contains(DeviceMarker, StringComparison.Ordinal) && !text.Contains("synthetic-self", StringComparison.Ordinal), "a raw identity is in the state");
            lock (rig.Lines) Check(!rig.Lines.Any(line => line.Contains(Paired, StringComparison.Ordinal) || line.Contains(DeviceMarker, StringComparison.Ordinal) || line.Contains("google:", StringComparison.Ordinal)), "an identity is in the host's log");
            Check(state.Identity!.SavedScopes.All(scope => Regex.IsMatch(scope.Scope, "^(google:[0-9A-F]{64}|messenger:[0-9A-F]{64}|gvoice:[0-9a-f]{16}|instagram:account)$")), "a scope is not a derived value");
            Check(Regex.IsMatch(state.Identity.LocalKey!, "^google-direct:[0-9A-F]{64}$"));
        }
        // An identity that cannot be read is absent, not a failed state: the client keeps what it knew.
        using (var rig = new ProtocolStateChecks.Rig(identity: new Throwing()))
            Check(rig.Publisher.Latest is { } latest && latest.State.Identity is null && latest.State.Scopes.Count == 3);
        // And a host with no identity port sends none.
        using (var rig = new ProtocolStateChecks.Rig())
            Check(rig.Publisher.Latest!.Value.State.Identity is null);
        Console.WriteLine("PASS The builder puts the host's identity in the state (nothing raw, nothing in the log) and leaves it out when it cannot be read");
    }

    // ---- The Google profile on real files: a failed read, what is watched, and the key after a read fails ----

    // Reads nothing protected: the files hold plain JSON. Counts what is read, and fails on demand.
    private sealed class Plain : IStateProtector
    {
        public int Unprotected;
        public volatile bool Failing;
        public Task<byte[]> ProtectAsync(byte[] value) => Task.FromResult(value);
        public Task<byte[]> UnprotectAsync(byte[] value)
        {
            Interlocked.Increment(ref Unprotected);
            return Failing ? throw new IOException("synthetic") : Task.FromResult(value);
        }
    }

    private static string SessionJson(string device, string account, int revision) =>
        "{\"mobile\":{\"userID\":\"" + device + "\",\"sourceID\":\"" + account + "\"},\"revision\":" + revision + "}";

    private static string KeptFile => Path.Combine(Path.GetDirectoryName(GoogleSessionProfile.SessionPath)!, "profile.protected");

    private static async Task ProfileAsync()
    {
        if (!AppPaths.IsIsolated) { Console.WriteLine("SKIP The Google profile on real files (set MESSAGELINK_DATA_ROOT)"); return; }
        string[] files = [GoogleSessionProfile.SessionPath, KeptFile, Path.Combine(Path.GetDirectoryName(GoogleSessionProfile.SessionPath)!, "unpaired-profile.marker")];
        if (files.Any(File.Exists)) { Console.WriteLine("SKIP The Google profile on real files (the data root already holds a pairing)"); return; }
        Directory.CreateDirectory(Path.GetDirectoryName(GoogleSessionProfile.SessionPath)!);
        string KeyOf(string device) => GoogleLocalProfile.DeviceProfile("\"" + device + "\"");
        async Task WriteSession(string device, string account, int revision)
        {
            await File.WriteAllTextAsync(GoogleSessionProfile.SessionPath, SessionJson(device, account, revision));
            // The clock can hand the same tick to two writes; a rewrite is one the stamp could tell from the last.
            File.SetLastWriteTimeUtc(GoogleSessionProfile.SessionPath, DateTime.UtcNow.AddSeconds(revision));
        }
        try
        {
            // A read that failed is not kept: the next call reads again, instead of failing until a file changes.
            var protector = new Plain();
            var profile = new GoogleSessionProfile(protector);
            await WriteSession("device-one", "account-a", 1);
            protector.Failing = true;
            var failed = false;
            try { await profile.GetAsync(); } catch (IOException) { failed = true; }
            Check(failed, "a read that fails reports it");
            protector.Failing = false;
            Check(await profile.GetAsync() == KeyOf("device-one"), "a failed read was kept");
            var reads = protector.Unprotected;
            Check(await profile.GetAsync() == KeyOf("device-one") && protector.Unprotected == reads, "an answer that was read is kept");

            // A failure the files did not announce keeps the last key; one that follows a sign-in does not serve what
            // the sign-in replaced.
            profile.Refresh();
            protector.Failing = true;
            Check(await profile.GetAsync() == KeyOf("device-one"), "a transient failure changed the key");
            profile.Invalidate();
            failed = false;
            try { await profile.GetAsync(); } catch (IOException) { failed = true; }
            Check(failed, "a key from before the sign-in was served");
            protector.Failing = false;

            // A kept record that cannot be opened for a moment is not "none": the key stays the record's, never the
            // paired device's.
            await File.WriteAllTextAsync(KeptFile, "{\"Device\":\"\\\"device-old\\\"\",\"Account\":\"account-a\"}");
            var kept = new GoogleSessionProfile(protector);
            Check(await kept.GetAsync() == KeyOf("device-old"), "the kept device names the profile");
            kept.Refresh();
            await using (new FileStream(KeptFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Check(await kept.GetAsync() == KeyOf("device-old"), "a kept record held open changed the key");
                var fresh = new GoogleSessionProfile(protector);
                failed = false;
                try { await fresh.GetAsync(); } catch (IOException) { failed = true; }
                Check(failed, "a kept record that cannot be opened read as none");
            }
            Check(await new GoogleSessionProfile(protector).GetAsync() == KeyOf("device-old"));
            File.Delete(KeptFile);

            // What the server watches: a rewrite of the session (every helper update) is not a change of identity; the
            // kept record is.
            protector = new Plain();
            profile = new GoogleSessionProfile(protector);
            var port = new ServerIdentityPort(profile, () => GoogleSessionProfile.HasSavedSession, () => MessengerScope, () => [], _ => Task.FromResult<IReadOnlyList<string>>([]), followsFiles: true);
            Check((await port.ReadAsync()).LocalKey == KeyOf("device-one"));
            reads = protector.Unprotected;
            for (var revision = 2; revision < 5; revision++)
            {
                await WriteSession("device-one", "account-a", revision);
                Check((await port.ReadAsync()).LocalKey == KeyOf("device-one"));
            }
            Check(protector.Unprotected == reads, "a rewritten session was read again: " + (protector.Unprotected - reads));
            await File.WriteAllTextAsync(KeptFile, "{\"Device\":\"\\\"device-old\\\"\",\"Account\":\"account-a\"}");
            Check((await port.ReadAsync()).LocalKey == KeyOf("device-old") && protector.Unprotected > reads, "a changed kept record was not followed");

            // Paired stays true when the key cannot be read, and the other accounts still come through.
            profile.Invalidate();
            protector.Failing = true;
            var unreadable = await new ServerIdentityPort(profile, () => GoogleSessionProfile.HasSavedSession, () => MessengerScope, () => [VoiceKey], _ => Task.FromResult<IReadOnlyList<string>>([InstagramAccount])).ReadAsync();
            Check(unreadable.GooglePaired && unreadable.LocalKey is null, "an unreadable key unpaired Google");
            Check(unreadable.SavedScopes.Select(scope => scope.AccountId).Order(StringComparer.Ordinal).SequenceEqual(new[] { MessengerModels.Account, GoogleVoiceIds.Account(VoiceKey), InstagramAccount }.Order(StringComparer.Ordinal)),
                "the other accounts' scopes were lost with the key");
            Check(new ServerIdentityPort(profile, () => GoogleSessionProfile.HasSavedSession, () => null, () => [], _ => Task.FromResult<IReadOnlyList<string>>([])).GooglePaired);
            protector.Failing = false;

            // Loopback: the window's sign-in has the host read it again at once, and its client has the new key when
            // that returns.
            File.Delete(KeptFile);
            profile.Invalidate();
            var hosted = new ServerIdentityPort(profile, () => GoogleSessionProfile.HasSavedSession, () => null, () => [], _ => Task.FromResult<IReadOnlyList<string>>([]));
            using var rig = new ProtocolStateChecks.Rig(identity: hosted);
            using var client = new StateIdentity(rig.Cache, refresh: async token =>
            {
                await hosted.RefreshAsync(token);
                await Task.Run(() => rig.Publisher.Refresh(), token);
                return rig.Publisher.Latest?.State.Identity;
            });
            using var stop = new CancellationTokenSource();
            var running = rig.Feed.RunAsync(new ProtocolStateChecks.Receiver().Receive, stop.Token);
            await Until(() => rig.Cache.HasState, "the first state");
            Check((await Within(client.ReadAsync())).LocalKey == KeyOf("device-one"));
            var heard = 0;
            client.Changed += (_, _) => Interlocked.Increment(ref heard);
            // The pairing is replaced by another device. Nothing on the host's side hears of it (it follows no files
            // here), as before the sign-in returns.
            await WriteSession("device-two", "account-b", 9);
            Check(!rig.Publisher.Refresh() && (await client.ReadAsync()).LocalKey == KeyOf("device-one"), "the test would pass without a refresh");
            await Within(client.RefreshAsync());
            Check((await client.ReadAsync()).LocalKey == KeyOf("device-two"), "the client still has the old key after the refresh");
            Check(await new IdentityAccessTokens(client).GetAsync() == KeyOf("device-two"));
            // Over a real pipe the change notice can land a moment after the refresh returns.
            await Until(() => Volatile.Read(ref heard) >= 1, "the change being heard");
            Check(Volatile.Read(ref heard) == 1, "the change was heard more than once");
            stop.Cancel();
            await Within(running);
        }
        finally { foreach (var file in files) try { File.Delete(file); } catch (IOException) { } }
        Console.WriteLine("PASS The Google profile never keeps a failed read, keeps its last key through a failure the files did not announce, ignores a session rewrite and follows the kept record; Google stays paired when the key cannot be read; a sign-in refreshes the host's identity at once");
    }

    // ---- The seams ----

    private static void Wiring()
    {
        var root = RepositoryRoot();
        string Source(string path) => File.ReadAllText(Path.Combine(root, path));
        // The window reads who is paired from the identity, not from the session file.
        var app = Path.Combine(root, "src", "MessageLink.App");
        foreach (var path in Directory.EnumerateFiles(app, "*.cs").Where(path => Path.GetFileName(path).StartsWith("MainWindow", StringComparison.Ordinal) || Path.GetFileName(path).StartsWith("ConversationView", StringComparison.Ordinal)
                     || Path.GetFileName(path) == "GoogleSignInWindow.cs"))
            Check(!Regex.Replace(File.ReadAllText(path), "//[^\\r\\n]*", "").Contains("GoogleSessionProfile.HasSavedSession", StringComparison.Ordinal), Path.GetFileName(path) + " reads the session file for whether Google is paired");
        var saved = Source("src/MessageLink.App/WindowPorts.cs");
        Check(saved.Contains("GetService<IServerIdentity>()", StringComparison.Ordinal) && saved.Contains("(await identity.ReadAsync()).SavedScopes", StringComparison.Ordinal));
        Check(!Regex.IsMatch(Regex.Replace(saved, "//[^\\r\\n]*", ""), "\\b(MessengerBackend|InstagramBackend|GoogleVoiceAccounts)\\b"), "the saved-message scopes still ask a concrete backend");
        // Under the switch the window's token store reads the state, and the backends keep the real one.
        var protocol = AppSource.Protocol(root);
        Check(protocol.Contains("Replace(ServiceDescriptor.Singleton<IServerIdentity>(sp => Ports(sp).Identity))", StringComparison.Ordinal)
            && protocol.Contains("Replace(ServiceDescriptor.Singleton<IAccessTokenStore>(sp => Ports(sp).AccessTokens))", StringComparison.Ordinal)
            && AppSource.Seams(root).Contains("Identity = identity, AccessTokens = new IdentityAccessTokens(identity)", StringComparison.Ordinal));
        var seams = AppSource.Seams(root);
        Check(seams.Contains("new StateIdentity(state, new LastKnownIdentity(", StringComparison.Ordinal) && !seams.Contains("BackendServices", StringComparison.Ordinal));
        Check(Source("src/MessageLink.Server/ProtocolServer.cs").Contains("ServerIdentityPort.Over(tokens, options.Messenger, options.Instagram, options.VoiceAccounts, followsFiles: true)", StringComparison.Ordinal));
        // A sign-in (on the server's page; the window opens none) reaches the window through the identity, and the
        // backend invalidates the profile itself where it replaces the session, for a server whose window is not there
        // to say so.
        Check(!File.Exists(Path.Combine(root, "src/MessageLink.App/MainWindow.GoogleSignIn.cs"))
            && !Regex.Replace(Source("src/MessageLink.App/MainWindow.GoogleVoice.cs"), "//[^\\r\\n]*", "").Contains("is GoogleSessionProfile", StringComparison.Ordinal)
            && !Source("src/MessageLink.App/MainWindow.GoogleVoice.cs").Contains("GoogleSessionProfile profile", StringComparison.Ordinal), "the window invalidates a store it no longer holds");
        Check(!File.Exists(Path.Combine(root, "src", "MessageLink.App", "MainWindow.GoogleSignIn.cs")));
        // No server is in this process to refresh at once: the client of a server relies on the server following its
        // own files.
        Check(AppSource.Seams(root).Contains("provider.GetRequiredService<PrivateReading>(), null, link: link", StringComparison.Ordinal) && !AppSource.Seams(root).Contains("host.RefreshIdentityAsync", StringComparison.Ordinal));
        var authentication = Source("src/MessageLink.Backends/Services/GoogleMessages/GoogleMessagesBackend.Authentication.cs");
        Check(authentication.IndexOf("await CommitSessionAsync(encrypted);", StringComparison.Ordinal) is var commit and > 0
            && authentication.IndexOf("if (tokens is GoogleSessionProfile profile) profile.Invalidate();", StringComparison.Ordinal) > commit, "the backend does not invalidate the profile after it replaces the session");
        string[] hostSide =
        [
            "src/MessageLink.Backends/Services/GoogleMessages/GoogleMessagesBackend.cs", "src/MessageLink.Backends/Services/GoogleMessages/GoogleMediaBackend.cs",
            "src/MessageLink.Backends/Services/GoogleMessages/GoogleSignInKeeper.cs", "src/MessageLink.Backends/Services/Messenger/MediaRouter.cs",
        ];
        foreach (var file in hostSide)
            Check(Source(file).Contains("FromKeyedServices(BackendServices.ServerTokensKey)] IAccessTokenStore tokens", StringComparison.Ordinal), file + " would follow the client's token store");
        // GoogleMessagesBackend reads the profile through PrivateState too, and that is the server's own as well: a
        // client's token store may be waiting on the server.
        Check(Source(hostSide[0]).Contains("FromKeyedServices(BackendServices.ServerTokensKey)] PrivateState privateState", StringComparison.Ordinal));
        var services = Source("src/MessageLink.Backends/Services/BackendServices.cs");
        Check(services.Contains("AddKeyedSingleton<MessageLink.Presentation.Services.PrivateState>(ServerTokensKey", StringComparison.Ordinal));
        Check(services.IndexOf("AddSingleton<IAccessTokenStore>(", StringComparison.Ordinal) is var plain and > 0 && services.IndexOf("AddKeyedSingleton<IAccessTokenStore>(ServerTokensKey", StringComparison.Ordinal) > plain,
            "the unkeyed token store is registered first, so Replace takes it");
        // Replace swaps the unkeyed store and leaves the keyed one the backends read.
        var hostStore = new Tokens(Paired);
        var clientStore = new Tokens("client");
        var collection = new ServiceCollection();
        collection.AddSingleton<IAccessTokenStore>(_ => hostStore);
        collection.AddKeyedSingleton<IAccessTokenStore>(BackendServices.ServerTokensKey, (_, _) => hostStore);
        collection.Replace(ServiceDescriptor.Singleton<IAccessTokenStore>(_ => clientStore));
        Check(collection.Count(descriptor => descriptor.ServiceType == typeof(IAccessTokenStore)) == 2, "Replace changed the number of token stores");
        Check(ReferenceEquals(collection.Single(descriptor => descriptor.ServiceType == typeof(IAccessTokenStore) && !descriptor.IsKeyedService).ImplementationFactory!(null!), clientStore)
            && ReferenceEquals(collection.Single(descriptor => descriptor.ServiceType == typeof(IAccessTokenStore) && descriptor.IsKeyedService).KeyedImplementationFactory!(null!, null), hostStore), "Replace took the keyed store");
        Check(typeof(ServerIdentity).GetProperties().Select(property => property.Name).All(name => !Regex.IsMatch(name, "cookie|token|secret|password|credential|session|profile|path|body|text|chatid|messageid", RegexOptions.IgnoreCase)));
        Console.WriteLine("PASS The window reads Google paired and the saved-message scopes from the identity, no window file asks the session file, and under the switch only the window's token store follows the state while the backends keep the host's");
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ProtocolIdentityChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
