using System.Runtime.CompilerServices;
using MessageLink.Core.Messaging;
using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Server.Network;
using MessageLink.Protocol;
using MessageLink.Server.Linux;
using static TestKit;

// The server's administration (protocol 20): host.status and host.accounts for any paired device, host.removeAccount
// refused to every device on a server's door (its page does it), devices.rename by the revoke's rule, and the Linux
// server's port behind them (ServerAdmin with the Linux image's words). Everything runs on scratch folders against fakes and a 127.0.0.1 host:
// no account, no provider, no real data. Every removal here is synthetic.
internal static partial class ServerAdminChecks
{
    public static async Task RunAsync()
    {
        Catalogue();
        await ReadsAndRemovalAsync();
        await AccountsOnThePageAsync();
        await AccountNamesAsync();
        await AccountsLocalAsync();
        AccountsOnServerPage();
        await RenameAsync();
        await RenameKeptOrRestoredAsync();
        Status();
        await ListAsync();
        await RemoveMessengerAsync();
        await RemoveOthersAsync();
        await RemoveRefusedAsync();
        await RemovalCasesAsync();
        await GoogleRemoveAsync();
        await RemoveWaitsForLoginAsync();
        await RemoveThroughProtocolAsync();
        SandboxReading();
        await ComposedAsync();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ServerAdminChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private const string MessengerKey = "0123456789abcdef0123456789abcdef";
    private const string VoiceKey = "a1b2c3d4e5f60718";

    public static bool Owns(string method) => method is ProtocolMethods.ServerStatusRead or ProtocolMethods.ServerAccountsList or ProtocolMethods.ServerAccountRemove or ProtocolMethods.DevicesRename;

    internal static IEnumerable<(Type Type, object Value)> Samples()
    {
        yield return (typeof(ServerStatus), new ServerStatus("0.1.405", 19, 16, new DateTimeOffset(2026, 10, 13, 3, 0, 0, TimeSpan.Zero), ChromeSandboxWords.Active, "ghcr:google",
            "0123456789ab", new DateTimeOffset(2026, 10, 13, 2, 0, 0, TimeSpan.Zero)));
        yield return (typeof(IReadOnlyList<ServerAccount>), (IReadOnlyList<ServerAccount>)[new ServerAccount(ServerAccountProviders.GoogleVoice, ServerAccountStates.Connected, true, VoiceKey, "+1 555 0100")]);
        yield return (typeof(AccountRemoveParams), new AccountRemoveParams("op-1", ServerAccountProviders.GoogleVoice, VoiceKey));
        yield return (typeof(AccountRemoved), new AccountRemoved(true));
        yield return (typeof(DeviceRenameParams), new DeviceRenameParams("0123456789abcdef", "Living room PC"));
        yield return (typeof(DeviceRenamed), new DeviceRenamed(true, "Living room PC"));
    }

    private static void Catalogue()
    {
        foreach (var (name, mutation, parameters, result) in new (string, bool, Type?, Type)[]
        {
            (ProtocolMethods.ServerStatusRead, false, null, typeof(ServerStatus)),
            (ProtocolMethods.ServerAccountsList, false, null, typeof(IReadOnlyList<ServerAccount>)),
            (ProtocolMethods.ServerAccountRemove, true, typeof(AccountRemoveParams), typeof(AccountRemoved)),
            (ProtocolMethods.DevicesRename, false, typeof(DeviceRenameParams), typeof(DeviceRenamed)),
        })
        {
            var entry = ProtocolMethods.Catalog.Single(entry => entry.Name == name);
            Check(entry.Mutation == mutation && entry.Params == parameters && entry.Result == result, name);
        }
        Check(ProtocolDispatcher.Mismatches().Count == 0 && ProtocolVersion.ServerAdmin == 20 && ProtocolVersion.Current >= ProtocolVersion.ServerAdmin);
        Check(AccountRemoveWords.All.All(ProtocolDispatcher.IsCodeWord), "a refusal word cannot cross as account_failed");
        Console.WriteLine("PASS host.status, host.accounts, host.removeAccount (a journaled mutation) and devices.rename are in the catalogue and the routes (protocol 20), and every refusal word can cross");
    }

    // ---- Who is served ----

    private sealed class CountingAdmin : IServerAdmin
    {
        public readonly List<string> Calls = [];
        public Task<ServerStatus> StatusAsync(CancellationToken cancellationToken = default)
        {
            lock (Calls) Calls.Add("status");
            return Task.FromResult(new ServerStatus("9.9.9", ProtocolVersion.Current, ProtocolVersion.Supported, DateTimeOffset.UnixEpoch));
        }
        public Task<IReadOnlyList<ServerAccount>> AccountsAsync(CancellationToken cancellationToken = default)
        {
            lock (Calls) Calls.Add("accounts");
            return Task.FromResult<IReadOnlyList<ServerAccount>>([new(ServerAccountProviders.Messenger, ServerAccountStates.Connected, true)]);
        }
        public Task<AccountRemoved> RemoveAccountAsync(string provider, string? key, CancellationToken cancellationToken = default)
        {
            lock (Calls) Calls.Add("remove " + provider + (key is null ? "" : " " + key));
            return Task.FromResult(new AccountRemoved(true));
        }
    }

    internal static ProtocolClient ClientAt(Pc pc, NetworkRig.Server server, StateImportChecks.Lines log, int protocol)
    {
        var settings = new RemoteSettings(server.Socket, server.Pin, server.Code());
        var token = new ClientToken(Path.Combine(pc.Root, "Server"), new XorProtector(), RemoteServer.TokenFile);
        var binding = new ServerBinding(Path.Combine(pc.Root, "Server", RemoteServer.ServerFile), new XorProtector());
        return new ProtocolClient(RemoteServer.Connector(settings, token, binding, "0.0.0-test", "Test PC", log.Add), "0.0.0-test", log: log.Add, protocol: protocol, minProtocol: protocol);
    }

    private static async Task<bool> RefusedAsync(Func<Task> call)
    {
        try { await Within(call()); }
        catch (BackendException failure) when (failure.Failure == BackendFailure.Forbidden) { return true; }
        return false;
    }

    private static async Task ReadsAndRemovalAsync()
    {
        var admin = new CountingAdmin();
        await using var server = new NetworkRig.Server(extend: services => services with { Admin = admin });
        await server.StartAsync();
        var lines = new StateImportChecks.Lines();
        using var firstPc = new Pc();
        using var first = NetworkRig.ClientOf(firstPc, server, lines);
        await Within(first.ConnectAsync());
        using var secondPc = new Pc();
        using var second = NetworkRig.ClientOf(secondPc, server, lines);
        await Within(second.ConnectAsync());

        // Both reads go to every paired device, in the order they paired or not; the removal to none, before the port
        // is reached.
        foreach (var client in new[] { first, second })
        {
            var proxy = new ServerAdminProxy(client);
            Check((await Within(proxy.StatusAsync())).App == "9.9.9");
            Check((await Within(proxy.AccountsAsync())).Single().Provider == ServerAccountProviders.Messenger);
            Check(await ForbiddenAsync(() => proxy.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, VoiceKey)) == AccountRefusal, "a device removed an account");
        }
        Check(admin.Calls.SequenceEqual(["status", "accounts", "status", "accounts"]), string.Join("|", admin.Calls));
        Check(server.Lines.Count("^protocol server admin refused reason=on_page$") == 2 && !server.Lines.All.Any(line => line.Contains("not_owner", StringComparison.Ordinal)), "no refusal lines");
        Console.WriteLine("PASS Every paired device, whichever paired first, is served host.status and host.accounts; host.removeAccount is refused to all of them in fixed words before the port is reached, in one line each");
    }

    // ---- Renaming a device ----

    private static async Task RenameAsync()
    {
        await using var server = new NetworkRig.Server();
        await server.StartAsync();
        var lines = new StateImportChecks.Lines();
        using var firstPc = new Pc();
        using var first = NetworkRig.ClientOf(firstPc, server, lines);
        await Within(first.ConnectAsync());
        using var secondPc = new Pc();
        using var second = NetworkRig.ClientOf(secondPc, server, lines);
        await Within(second.ConnectAsync());
        using var thirdPc = new Pc();
        using var third = NetworkRig.ClientOf(thirdPc, server, lines);
        await Within(third.ConnectAsync());

        var firstDevices = new PairedDevicesProxy(first);
        var secondDevices = new PairedDevicesProxy(second);
        var list = await Within(firstDevices.ListAsync());
        var firstId = list.Single(device => device.Current).Id;
        var secondId = (await Within(secondDevices.ListAsync())).Single(device => device.Current).Id;
        var thirdId = (await Within(new PairedDevicesProxy(third).ListAsync())).Single(device => device.Current).Id;

        // A device renames itself; the name is cleaned as a pairing's is (control characters out, trimmed, cut to the
        // longest kept).
        var renamed = await Within(firstDevices.RenameAsync(firstId, "  Living\u0007 room\u0000 PC  "));
        Check(renamed is { Renamed: true, Name: "Living room PC" }, renamed.Name);
        var longName = await Within(firstDevices.RenameAsync(firstId, new string('x', 200)));
        Check(longName.Name.Length == NetworkPairing.MaxDeviceName);
        Check(await Within(firstDevices.RenameAsync(firstId, "Living room PC")) is { Renamed: true, Name: "Living room PC" });
        Check(await Within(secondDevices.RenameAsync(secondId, "Study")) is { Renamed: true, Name: "Study" });
        // Another device is the page's to rename, whichever was paired first: the first may not, and neither may a
        // later one.
        Check(await RefusedAsync(() => firstDevices.RenameAsync(secondId, "Taken over")), "the first device renamed another");
        Check(await RefusedAsync(() => secondDevices.RenameAsync(firstId, "Taken over")), "a second device renamed the first");
        Check(await RefusedAsync(() => secondDevices.RenameAsync(thirdId, "Taken over")), "a second device renamed a third");
        Check(server.Lines.Count("^server device rename refused reason=on_page$") == 3);
        // No such device: refused like any other that is not this one, and the page's own rename says so.
        Check(await RefusedAsync(() => firstDevices.RenameAsync("ffffffffffffffff", "Nobody")), "a device was answered about an id that is not its own");
        Check(await Within(server.Host.Devices.RenameAsync("ffffffffffffffff", "Nobody")) is null);
        var after = await Within(firstDevices.ListAsync());
        Check(after.Single(device => device.Id == firstId).Name == "Living room PC" && after.Single(device => device.Id == secondId).Name == "Study" && after.Single(device => device.Id == thirdId).Name == list.Single(device => device.Id == thirdId).Name);
        Check(!server.Lines.All.Any(line => line.Contains("Study", StringComparison.Ordinal) || line.Contains("Living", StringComparison.Ordinal)), "a name reached the log");

        // Kept: the server stopped and started again on the same folder still says so.
        await server.StopAsync();
        await server.StartAsync();
        using var again = NetworkRig.ClientOf(firstPc, server, lines);
        Check((await Within(new PairedDevicesProxy(again).ListAsync())).Single(device => device.Id == secondId).Name == "Study", "the name did not survive a restart");
        Console.WriteLine("PASS devices.rename: a device renames itself and no other, whichever paired first (the page renames another), names are cleaned and never logged, an unknown id is refused here and said by the page's own rename, and the name survives a restart");
    }

    private sealed class FailingProtector : IStateProtector
    {
        public volatile bool Fail;
        public Task<byte[]> ProtectAsync(byte[] value) => Fail ? throw new IOException("disk full") : Task.FromResult(value.Reverse().ToArray());
        public Task<byte[]> UnprotectAsync(byte[] value) => Task.FromResult(value.Reverse().ToArray());
    }

    // A list that cannot be written fails the rename and keeps the old name, in memory as on disk.
    private static async Task RenameKeptOrRestoredAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messages-rename-" + Guid.NewGuid().ToString("N"));
        try
        {
            var protector = new FailingProtector();
            var lines = new StateImportChecks.Lines();
            var registry = await DeviceRegistry.LoadAsync(folder, protector, TimeProvider.System, lines.Add);
            var (id, _) = (await registry.AddAsync("Kitchen"))!.Value;
            protector.Fail = true;
            var failed = false;
            try { await registry.RenameAsync(id, "Garage"); }
            catch (IOException) { failed = true; }
            Check(failed && registry.List(null).Single().Name == "Kitchen", "a rename that was not kept stayed in memory");
            Check(lines.All.Contains("server device rename failed type=IOException"));
            protector.Fail = false;
            Check(await registry.RenameAsync(id, "Garage") == "Garage");
            var reread = await DeviceRegistry.LoadAsync(folder, protector, TimeProvider.System, lines.Add);
            Check(reread.List(null).Single().Name == "Garage" && reread.Generation == registry.Generation);
            Console.WriteLine("PASS A rename that cannot be written fails and keeps the old name; one that is written is read back after a restart");
        }
        finally { try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    // ---- The Linux server's port ----

    private sealed class Messenger : IMessengerAccount
    {
        public bool Saved, Connected;
        public int SignOuts;
        public Func<Task>? OnSignOut;
        public MessengerAccountState State => new(Connected, Saved, false, MessengerEncryption.Unknown);
        public event EventHandler? Changed { add { } remove { } }
        public Task<bool> HasUsableSavedSessionAsync(CancellationToken cancellationToken = default) => Task.FromResult(Saved);
        public Task<int> ConnectAsync(Dictionary<string, string>? cookies, CancellationToken cancellationToken = default) => throw new InvalidOperationException("not_in_test");
        public Task<AccountRestore> RestoreAsync(Func<bool> stopped) => throw new InvalidOperationException("not_in_test");
        public Task<string> DescribeAsync(CancellationToken cancellationToken = default) => Task.FromResult("");
        public Task<bool> RefreshEncryptedStateAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<string?> EnableEncryptedAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("not_in_test");
        public Task<string?> EnableEncryptedAfterSignInAsync() => throw new InvalidOperationException("not_in_test");
        public async Task SignOutAsync()
        {
            SignOuts++;
            if (OnSignOut is not null) await OnSignOut();
            Saved = Connected = false;
        }
    }

    private sealed class Instagram : IInstagramAccount
    {
        public bool Saved, Connected;
        public int SignOuts;
        public InstagramAccountState State => new(Connected, Saved, Saved ? "17841400000000000" : null, Saved ? "someone" : null);
        public event EventHandler? Changed { add { } remove { } }
        public event EventHandler? ReconnectAbandoned { add { } remove { } }
        public Task<int> ResumeAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("not_in_test");
        public Task<int> ConnectAsync(Dictionary<string, string> cookies, CancellationToken cancellationToken = default) => throw new InvalidOperationException("not_in_test");
        public Task<AccountRestore> RestoreAsync(Func<bool> stopped) => throw new InvalidOperationException("not_in_test");
        public Task SignOutAsync() { SignOuts++; Saved = Connected = false; return Task.CompletedTask; }
        public bool AnswersFromMemory(string chatId, string messageId) => false;
    }

    private sealed class Voice : IGoogleVoiceAccounts
    {
        public readonly List<string> SignedOut = [];
        public IReadOnlyList<GoogleVoiceAccountState> Accounts { get; set; } = [];
        // Saved numbers that never came back at the start: known, never listed.
        public List<string> Saved { get; } = [];
        public IReadOnlyList<string> KnownAccountKeys => [.. Accounts.Select(account => account.Key).Concat(Saved).Distinct()];
        public event EventHandler? Changed { add { } remove { } }
        public Task<IReadOnlyList<string>> RestoreAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("not_in_test");
        public Task<GoogleVoiceAccountState> AddAsync(Dictionary<string, string> cookies, string profileId, CancellationToken cancellationToken = default) => throw new InvalidOperationException("not_in_test");
        // A number signed in again while its sign-out runs: the sign-out keeps the new sign-in's session.
        public string? SignedInAgain;
        public Task SignOutAsync(string key)
        {
            SignedOut.Add(key);
            Accounts = [.. Accounts.Where(account => account.Key != key)];
            if (key != SignedInAgain) Saved.Remove(key);
            return Task.CompletedTask;
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 10, 13, 4, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // Who each account is, from its own entry in the conversations already loaded: a phone's number for Google
    // Messages, a name for the rest, and nothing invented.
    private static async Task AccountNamesAsync()
    {
        using var rig = new Rig();
        rig.Messenger.Connected = true;
        var admin = rig.With(parts => parts with { GoogleNumber = () => "+15550100123", MessengerName = () => "Sam Sample" });
        var accounts = await admin.AccountsAsync();
        Check(accounts.Single(account => account.Provider == ServerAccountProviders.GoogleMessages).Name == "+15550100123"
            && accounts.Single(account => account.Provider == ServerAccountProviders.Messenger).Name == "Sam Sample", "the accounts aren't named");
        Check((await rig.Admin.AccountsAsync()).Single(account => account.Provider == ServerAccountProviders.GoogleMessages).Name is null, "a name was invented");
        Check(AccountIdentity.Of([("+15550100123", "Me")], preferNumber: true) == "+15550100123" && AccountIdentity.Of([("+15550100123", "Me")]) == "Me"
            && AccountIdentity.Of([("100000000000001", "Participant")]) == "100000000000001" && AccountIdentity.Of([("abc", "Participant")]) is null && AccountIdentity.Of([]) is null
            && AccountIdentity.Of([("abc", "Me"), ("+15550100123", "Me")], preferNumber: true) == "+15550100123", "the rule for an account's name");
        Check(!rig.Lines.All.Any(line => line.Contains("Sam Sample", StringComparison.Ordinal) || line.Contains("5550100123", StringComparison.Ordinal)), "a name or a number reached the log");
        Console.WriteLine("PASS Each account on a server is named as Settings names it: Google Messages by its phone's number, the others by name, from conversations already loaded, nothing invented or logged");
    }

    // A Linux server's port over fakes, with a keys folder of its own.
    private sealed class Rig : IDisposable
    {
        public string Keys { get; } = Path.Combine(Path.GetTempPath(), "messages-admin-" + Guid.NewGuid().ToString("N"));
        public Messenger Messenger { get; } = new();
        public Instagram Instagram { get; } = new();
        public Voice Voice { get; } = new();
        public Clock Clock { get; } = new();
        public StateImportChecks.Lines Lines { get; } = new();
        public SemaphoreSlim MessengerLogin { get; } = new(1, 1);
        public SemaphoreSlim InstagramLogin { get; } = new(1, 1);
        public string? Key = MessengerKey;
        public bool GooglePaired = true, GoogleConnected, VoiceRuns = true, GoogleRuns = true;
        public GoogleMessagesAccountState GoogleAccount = GoogleState();

        // Each account's health as the server's router would answer it from these fakes: Google by its link to the phone, the
        // others connected or getting back, a saved Voice number nothing reconnects given up.
        public AccountHealth HealthOf(string scope) => scope switch
        {
            ProviderScopes.Google => GooglePaired ? AccountHealth.OfGoogle(GoogleAccount.Link(GoogleConnected)) : AccountHealth.NotSetUp,
            ProviderScopes.Messenger => Messenger.State.Connected ? AccountHealth.Connected : Messenger.State.Saved ? AccountHealth.Reconnecting : AccountHealth.NotSetUp,
            ProviderScopes.Instagram => Instagram.State.Connected ? AccountHealth.Connected : Instagram.State.Saved ? AccountHealth.Reconnecting : AccountHealth.NotSetUp,
            _ => Voice.Accounts.FirstOrDefault(account => ProviderScopes.Voice(account.Key) == scope) is { } listed ? listed.Connected ? AccountHealth.Connected : AccountHealth.Reconnecting
                : Voice.KnownAccountKeys.Any(key => ProviderScopes.Voice(key) == scope) ? AccountHealth.GaveUp : AccountHealth.NotSetUp,
        };
        public string? Sandbox = ChromeSandboxWords.Active;
        public ServerImage Image = new("ghcr:google", "0123456789ab", null);
        public MessageLink.Server.ServerAdmin Admin { get; }

        public Rig()
        {
            Directory.CreateDirectory(Keys);
            Admin = new(Parts(new DateTimeOffset(2026, 10, 13, 3, 0, 0, TimeSpan.Zero)));
        }

        public MessageLink.Server.ServerAdmin With(Func<MessageLink.Server.ServerAdmin.Parts, MessageLink.Server.ServerAdmin.Parts> change) => new(change(Parts(DateTimeOffset.UnixEpoch)));

        // The Linux image's: its image's words, and Messenger's device set aside under the keys folder.
        public MessageLink.Server.ServerAdmin.Parts Parts(DateTimeOffset started) =>
            new("0.1.405", new MessageLink.Server.ServerAdminHost(started, Image.Channel, () => Sandbox, Image.Revision, Image.Built,
                    new MessageLink.Server.MessengerSetAside(() => Task.FromResult<string?>(Key), Keys, Clock)),
                Messenger, Instagram, Voice, VoiceRuns, GoogleRuns, () => GooglePaired, provider => provider == ServerAccountProviders.Messenger ? MessengerLogin : InstagramLogin,
                HealthOf, Lines.Add);

        // A Messenger device as the helper keeps it: e2ee.db and messages.db in accounts/<key>.
        public string Device(string key)
        {
            var folder = Path.Combine(Keys, "accounts", key);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "e2ee.db"), "device keys " + key);
            File.WriteAllText(Path.Combine(folder, "messages.db"), "history " + key);
            return folder;
        }

        public void Dispose() { try { Directory.Delete(Keys, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    private static void Status()
    {
        using var rig = new Rig();
        var status = rig.Admin.StatusAsync().GetAwaiter().GetResult();
        Check(status == new ServerStatus("0.1.405", ProtocolVersion.Current, ProtocolVersion.Supported, new DateTimeOffset(2026, 10, 13, 3, 0, 0, TimeSpan.Zero), ChromeSandboxWords.Active,
            "ghcr:google", "0123456789ab", null), status.ToString());
        // What the image says is shown only in the shape it should have; anything else is not shown.
        string? Variable(Dictionary<string, string> values, string name) => values.GetValueOrDefault(name);
        var good = ServerImage.FromEnvironment(name => Variable(new() { ["MESSAGES_CHANNEL"] = "ghcr:google", ["MESSAGES_REVISION"] = "f04ac0ca0123456789abcdef0123456789abcdef",
            ["MESSAGES_IMAGE_BUILT"] = "20261013T020000Z" }, name));
        Check(good == new ServerImage("ghcr:google", "f04ac0ca0123", new DateTimeOffset(2026, 10, 13, 2, 0, 0, TimeSpan.Zero)), good.ToString());
        var chrome = ServerImage.FromEnvironment(name => Variable(new() { ["MESSAGES_CHANNEL"] = "local", ["MESSAGES_CHROME_BUILT"] = "20261001T120000Z" }, name));
        Check(chrome == new ServerImage("local", null, new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero)), chrome.ToString());
        var bad = ServerImage.FromEnvironment(name => Variable(new() { ["MESSAGES_CHANNEL"] = "ghcr:latest\nsecret=1", ["MESSAGES_REVISION"] = "not-a-sha", ["MESSAGES_IMAGE_BUILT"] = "yesterday" }, name));
        Check(bad == new ServerImage(null, null, null), bad.ToString());
        Check(ServerImage.FromEnvironment(_ => null) == new ServerImage(null, null, null));
        // A value with a newline at its end is not in its shape either.
        Check(ServerImage.FromEnvironment(name => Variable(new() { ["MESSAGES_CHANNEL"] = "local\n", ["MESSAGES_REVISION"] = "0123456789ab\n" }, name)) == new ServerImage(null, null, null),
            "a value ending in a newline was taken");
        Console.WriteLine("PASS host.status says the version, the protocol window, the start, the Chrome sandbox and where the image came from, and only what has the expected shape");
    }

    private static async Task ListAsync()
    {
        using var rig = new Rig();
        rig.Messenger.Saved = rig.Messenger.Connected = true;
        rig.Instagram.Saved = true;
        rig.Voice.Accounts = [new(VoiceKey, "+1 555 0100", "Connected", 3, true), new("0000000000000001", null, "NeedsSignIn", null, false)];
        rig.GoogleConnected = true;
        var accounts = await rig.Admin.AccountsAsync();
        Check(accounts.SequenceEqual([
            ServerAccount.Of(ServerAccountProviders.GoogleMessages, AccountHealth.Connected, false),
            ServerAccount.Of(ServerAccountProviders.Messenger, AccountHealth.Connected, true),
            ServerAccount.Of(ServerAccountProviders.Instagram, AccountHealth.Reconnecting, true, name: "someone"),
            ServerAccount.Of(ServerAccountProviders.GoogleVoice, AccountHealth.Connected, true, VoiceKey, "+1 555 0100"),
            ServerAccount.Of(ServerAccountProviders.GoogleVoice, AccountHealth.Reconnecting, true, "0000000000000001")]), string.Join(" | ", accounts));
        // As a client from before health reads them: connected, or saved.
        Check(accounts.Select(account => account.State).SequenceEqual([ServerAccountStates.Connected, ServerAccountStates.Connected, ServerAccountStates.Saved,
            ServerAccountStates.Connected, ServerAccountStates.Saved]), "a row's older words");
        // Saved numbers that didn't come back at the start: given up and removable, after the listed ones, named when
        // their session can be read.
        rig.Voice.Saved.AddRange(["0000000000000002", "0000000000000003"]);
        var named = rig.With(parts => parts with { VoiceSavedNumber = key => Task.FromResult(key == "0000000000000002" ? "+1 555 0102" : null) });
        Check((await named.AccountsAsync()).Where(account => account.Provider == ServerAccountProviders.GoogleVoice).Skip(2).SequenceEqual([
            ServerAccount.Of(ServerAccountProviders.GoogleVoice, AccountHealth.GaveUp, true, "0000000000000002", "+1 555 0102"),
            ServerAccount.Of(ServerAccountProviders.GoogleVoice, AccountHealth.GaveUp, true, "0000000000000003")]), "a saved number that didn't come back was not listed");
        Check(!rig.Lines.All.Any(line => line.Contains("0102", StringComparison.Ordinal)), "a saved number reached the log");
        rig.Voice.Saved.Clear();
        rig.Messenger.Saved = rig.Messenger.Connected = rig.Instagram.Saved = false;
        var bare = rig.With(parts => parts with { GoogleRuns = false, VoiceRuns = false });
        Check((await bare.AccountsAsync()).Count == 0);
        // Not connected: Paired, with why, while waiting can bring it back; Saved once only a sign-in or a pairing can.
        rig.GoogleConnected = false;
        async Task<string> Listed() => (await rig.Admin.AccountsAsync())[0] is var row ? row.State + "/" + row.Health + "/" + row.Reason : "";
        Check(await Listed() == "paired/reconnecting/phone_unavailable", "a Google pairing nothing doubts was not listed as its phone away");
        rig.GoogleAccount = GoogleState(signInExpired: true, held: true);
        Check(await Listed() == "paired/reconnecting/renewing", "a refused sign-in a refresh may still bring back was not listed as renewing");
        rig.GoogleAccount = GoogleState(signInExpired: true);
        Check(await Listed() == "saved/waits_on_sign_in/sign_in_expired", "a Google sign-in that needs renewing was not listed as such");
        rig.GoogleAccount = GoogleState(pairingLost: true);
        Check(await Listed() == "saved/waits_on_sign_in/pairing_lost", "a pairing the phone removed was not listed as not paired");
        rig.GoogleConnected = true;
        Check(await Listed() == "saved/waits_on_sign_in/pairing_lost", "a pairing the phone removed was listed as connected");
        rig.GoogleAccount = GoogleState(signInExpired: true);
        Check(await Listed() == "connected/connected/", "a connected Google Messages was not listed as connected");
        rig.GoogleConnected = false;
        rig.GooglePaired = false;
        Check((await rig.Admin.AccountsAsync()).All(account => account.Provider == ServerAccountProviders.GoogleVoice), "an unpaired Google Messages was listed");
        Console.WriteLine("PASS host.accounts lists every account the server holds with its state, and marks Google Messages as not removable");
    }

    private static GoogleMessagesAccountState GoogleState(bool pairingLost = false, bool signInExpired = false, bool held = false) =>
        new(pairingLost, signInExpired, held, SignInSettling: false, LastSignInFailure: null, DefaultSmsLine: null, HistoryIndexing: false);

    private static async Task RemoveMessengerAsync()
    {
        using var rig = new Rig();
        rig.Messenger.Saved = rig.Messenger.Connected = true;
        var device = rig.Device(MessengerKey);
        var otherDevice = rig.Device("ffffffffffffffffffffffffffffffff");
        var removed = await rig.Admin.RemoveAccountAsync(ServerAccountProviders.Messenger, null);
        Check(removed.Removed && rig.Messenger.SignOuts == 1, "not signed out");
        // The device and its history are set aside, whole, and no longer where a sign-in would find them; another
        // account's device is untouched.
        var aside = Path.Combine(rig.Keys, "set-aside", $"{MessengerKey}-removed-{rig.Clock.Now.ToUnixTimeMilliseconds()}");
        Check(!Directory.Exists(device) && File.ReadAllText(Path.Combine(aside, "e2ee.db")) == "device keys " + MessengerKey && File.ReadAllText(Path.Combine(aside, "messages.db")) == "history " + MessengerKey,
            "the device was not set aside whole");
        Check(Directory.Exists(otherDevice) && File.Exists(Path.Combine(otherDevice, "e2ee.db")), "another account's device was touched");
        Check(rig.Lines.All.Contains("server account remove provider=messenger outcome=removed device=set_aside"));
        Check(!rig.Lines.All.Any(line => line.Contains(MessengerKey, StringComparison.Ordinal)), "the key reached the log");
        // Again: nothing is left, and nothing is done.
        Check(!(await rig.Admin.RemoveAccountAsync(ServerAccountProviders.Messenger, null)).Removed && rig.Messenger.SignOuts == 1);
        Check(rig.Lines.All.Contains("server account remove provider=messenger outcome=none"));
        // Saved but with no key known (no identity, no session): signed out, and nothing on the keys volume is guessed
        // at.
        rig.Messenger.Saved = true;
        rig.Key = null;
        var unknown = rig.Device("eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee");
        Check((await rig.Admin.RemoveAccountAsync(ServerAccountProviders.Messenger, null)).Removed && rig.Messenger.SignOuts == 2 && Directory.Exists(unknown));
        Check(rig.Lines.All.Contains("server account remove provider=messenger outcome=removed device=none"));
        Console.WriteLine("PASS Removing Messenger signs it out and sets its device keys and history aside whole (never deleted, out of the live root), leaves other devices alone, logs no key, and a repeat does nothing");
    }

    private static async Task RemoveOthersAsync()
    {
        using var rig = new Rig();
        rig.Instagram.Saved = true;
        Check((await rig.Admin.RemoveAccountAsync(ServerAccountProviders.Instagram, null)).Removed && rig.Instagram.SignOuts == 1);
        Check(!(await rig.Admin.RemoveAccountAsync(ServerAccountProviders.Instagram, null)).Removed && rig.Instagram.SignOuts == 1, "a second removal signed out again");
        rig.Voice.Accounts = [new(VoiceKey, "+1 555 0100", "Connected", 3, true), new("0000000000000001", null, "Connected", 1, true)];
        Check((await rig.Admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, VoiceKey)).Removed && rig.Voice.SignedOut.SequenceEqual([VoiceKey]));
        Check(rig.Voice.Accounts.Single().Key == "0000000000000001", "the other Voice account went too");
        Check(!(await rig.Admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, VoiceKey)).Removed && rig.Voice.SignedOut.Count == 1);
        // A saved number that never came back at the start is removed as a listed one is.
        rig.Voice.Saved.Add("0000000000000002");
        Check((await rig.Admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, "0000000000000002")).Removed && rig.Voice.SignedOut.SequenceEqual([VoiceKey, "0000000000000002"]),
            "a saved number that never came back was not removed");
        // Signed in again while it was removed: the new sign-in keeps what the server holds of the number, which the
        // sign-out itself forgets only when the number is gone (VoiceSignOutChecks), so the administration tells the
        // server of neither.
        var ended = new List<string>();
        rig.Admin.Ended = (account, key) => ended.Add(account + ":" + key);
        rig.Voice.Saved.Add("0000000000000003");
        rig.Voice.SignedInAgain = "0000000000000003";
        Check((await rig.Admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, "0000000000000003")).Removed
            && rig.Lines.All.Contains("server account remove provider=google-voice outcome=removed kept=signed_in_again"), "a number signed in again was not kept");
        rig.Voice.SignedInAgain = null;
        Check((await rig.Admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, "0000000000000003")).Removed && ended.Count == 0, "a Voice removal was told to the server");
        Check(rig.Lines.All.Contains("server account remove provider=instagram outcome=removed") && rig.Lines.All.Contains("server account remove provider=google-voice outcome=removed"));
        Console.WriteLine("PASS Removing Instagram or one Google Voice account signs out only that one, and a repeat finds nothing and does nothing");
    }

    private static async Task<string> RefusalAsync(Func<Task> call)
    {
        try { await call(); }
        catch (InvalidOperationException refused) { return refused.Message; }
        return "not refused";
    }

    private static async Task RemoveRefusedAsync()
    {
        using var rig = new Rig();
        rig.Messenger.Saved = rig.Instagram.Saved = true;
        var device = rig.Device(MessengerKey);
        // Google Messages is never removed here, and an unknown provider or a Voice removal with no key is not guessed
        // at.
        Check(await RefusalAsync(() => rig.Admin.RemoveAccountAsync(ServerAccountProviders.GoogleMessages, null)) == AccountRemoveWords.NotOffered);
        Check(await RefusalAsync(() => rig.Admin.RemoveAccountAsync("madeup", null)) == AccountRemoveWords.Unknown);
        Check(await RefusalAsync(() => rig.Admin.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, null)) == AccountRemoveWords.Unknown);
        var noVoice = rig.With(parts => parts with { VoiceRuns = false });
        Check(await RefusalAsync(() => noVoice.RemoveAccountAsync(ServerAccountProviders.GoogleVoice, VoiceKey)) == AccountRemoveWords.Unknown);
        Check(rig.Voice.SignedOut.Count == 0);
        Check(rig.Messenger.SignOuts == 0 && rig.Instagram.SignOuts == 0 && Directory.Exists(device) && !Directory.Exists(Path.Combine(rig.Keys, "set-aside")), "a refused removal touched an account");
        Check(rig.Lines.All.Contains("server account remove refused provider=google-messages reason=not_offered"));
        Console.WriteLine("PASS A removal is refused in a fixed word, with nothing reached, for Google Messages, and for an unknown provider or account");
    }

    // A removal waits for the lock the start's restore holds, so it cannot sign the account in halfway through it.
    private static async Task RemoveWaitsForLoginAsync()
    {
        using var rig = new Rig();
        rig.Messenger.Saved = true;
        await rig.MessengerLogin.WaitAsync();
        var removing = rig.Admin.RemoveAccountAsync(ServerAccountProviders.Messenger, null);
        // Fixed: a removal blocked on the lock gives no signal; it only does not finish.
        await Task.Delay(150);
        Check(!removing.IsCompleted && rig.Messenger.SignOuts == 0, "the removal did not wait for the login lock");
        rig.MessengerLogin.Release();
        Check((await Within(removing)).Removed && rig.Messenger.SignOuts == 1);
        // And it holds the lock while it signs out: a login that comes meanwhile waits for it.
        var signingOut = new TaskCompletionSource();
        var letGo = new TaskCompletionSource();
        rig.Messenger.Saved = true;
        rig.Messenger.OnSignOut = async () => { signingOut.SetResult(); await letGo.Task; };
        var second = rig.Admin.RemoveAccountAsync(ServerAccountProviders.Messenger, null);
        await Within(signingOut.Task);
        Check(!rig.MessengerLogin.Wait(0), "the login lock was free during the sign-out");
        letGo.SetResult();
        Check((await Within(second)).Removed && rig.MessengerLogin.Wait(0));
        rig.MessengerLogin.Release();
        Console.WriteLine("PASS A removal takes the same lock as the start's restore, waits for it, and holds it while it signs the account out");
    }

    // Through the dispatcher: journaled (a repeat of one operation id answers the first answer, the port asked once),
    // and the saved photos are not told of an ending.
    private static async Task RemoveThroughProtocolAsync()
    {
        using var rig = new Rig();
        rig.Instagram.Saved = true;
        var ended = new List<string>();
        using var protocol = ProtocolRig.Start(new ProtocolServices(Admin: rig.Admin, AccountEnded: (account, _) => ended.Add(account)), "0.0.0-test");
        var parameters = new AccountRemoveParams("remove-op-1", ServerAccountProviders.Instagram);
        var first = await Within(protocol.Client.MutateAsync<AccountRemoveParams, AccountRemoved>(ProtocolMethods.ServerAccountRemove, parameters));
        var repeat = await Within(protocol.Client.MutateAsync<AccountRemoveParams, AccountRemoved>(ProtocolMethods.ServerAccountRemove, parameters));
        Check(first.Removed && repeat.Removed && rig.Instagram.SignOuts == 1, "a repeated operation id removed twice");
        Check(ended.Count == 0, "a removal told the saved photos an account ended");
        // A refusal crosses as its word.
        var refused = await RefusalAsync(() => Within(new ServerAdminProxy(protocol.Client).RemoveAccountAsync(ServerAccountProviders.GoogleMessages, null)));
        Check(refused == AccountRemoveWords.NotOffered, refused);
        // A removal with no operation id, or no provider, is refused at the door.
        var invalid = false;
        try { await Within(protocol.Client.MutateAsync<AccountRemoveParams, AccountRemoved>(ProtocolMethods.ServerAccountRemove, new AccountRemoveParams("remove-op-2", null!))); }
        catch (BackendException) { invalid = true; }
        catch (SendException) { invalid = true; }
        Check(invalid && rig.Instagram.SignOuts == 1);
        Console.WriteLine("PASS host.removeAccount is journaled (a repeated operation id answers the first answer), leaves the saved photos alone, carries its refusal word, and refuses params with no provider");
    }

    private static void SandboxReading()
    {
        var reading = new ChromeSandboxReading(ChromeSandboxWords.Unknown);
        var logged = new List<string>();
        var log = reading.Tee(logged.Add);
        log("google chrome sandbox=unknown renderers=0 filtered=0");
        Check(reading.Word == ChromeSandboxWords.Unknown);
        log("google chrome sandbox=active renderers=3 filtered=3");
        Check(reading.Word == ChromeSandboxWords.Active);
        log("google chrome census browser=1");
        log("server google chrome sandbox=inactive (not the line)");
        Check(reading.Word == ChromeSandboxWords.Active && logged.Count == 4, "a line was lost or misread");
        log("google chrome sandbox=inactive renderers=2 filtered=1");
        Check(reading.Word == ChromeSandboxWords.Inactive);
        Check(new ChromeSandboxReading(ChromeSandboxWords.Off).Word == ChromeSandboxWords.Off);
        Console.WriteLine("PASS The Chrome sandbox host.status reports is the word of the server's own google chrome sandbox= line, off when started without one, and every line still reaches the log");
    }

    // The real composition serves it: the Linux host's services carry the port, and its status names this build.
    private static async Task ComposedAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-admin-compose-" + Guid.NewGuid().ToString("N"));
        var keysRoot = Path.Combine(Path.GetTempPath(), "messages-admin-keys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(keysRoot);
        MessageLink.Server.ComposedServer? composed = null;
        try
        {
            var (keys, refusal) = LinuxServerKeys.Prepare(root, keysRoot, _ => { });
            Check(keys is not null, "keys: " + refusal);
            composed = LinuxServerStartup.Compose(root, keys!, _ => { });
            Check(composed.Host.Services.Admin is not null, "the Linux host serves no administration");
            var status = await composed.Host.Services.Admin!.StatusAsync();
            Check(status.App == composed.Host.Version && status.Protocol == ProtocolVersion.Current && status.ChromeSandbox is null
                && status.Started <= DateTimeOffset.UtcNow && status.Started > DateTimeOffset.UtcNow.AddDays(-1), status.ToString());
            Check((await composed.Host.Services.Admin.AccountsAsync()).Count == 0, "a fresh server listed an account");
            // Exercise the composed lock, rather than looking for wrapper spellings in its source.
            var lifecycle = composed.LoginGate(ServerAccountProviders.Messenger);
            await lifecycle.WaitAsync();
            var removing = composed.Host.Services.Admin.RemoveAccountAsync(ServerAccountProviders.Messenger, null);
            Check(!removing.IsCompleted, "the composed removal did not take the restore's lifecycle lock");
            lifecycle.Release();
            Check(!(await Within(removing)).Removed);
            Console.WriteLine("PASS The Linux host's administration shares the restore's lifecycle lock, and a fresh server says its version and start and lists no account");
            await ComposedRemovalAsync(composed, keys!);
        }
        finally
        {
            composed?.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var folder in new[] { root, keysRoot }) try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // A removal through the real composition: the key is the saved session's account, never the one a stale
    // conversation list names (a list left in memory by an account signed in before), its device folder is set aside
    // with its encryption flag, and another account's device stays where it is. Synthetic ids; the harness's own data
    // root (the backends' AppPaths), whose session and flag are put back afterwards.
    private static async Task ComposedRemovalAsync(MessageLink.Server.ComposedServer composed, LinuxServerKeys keys)
    {
        const string Saved = "100000000000001", Stale = "200000000000002";
        var sessionPath = MessageLink.App.Services.Messenger.MessengerBackend.SessionPath;
        var flagPath = Path.Combine(Path.GetDirectoryName(sessionPath)!, "encrypted.on");
        var sessionBefore = File.Exists(sessionPath) ? File.ReadAllBytes(sessionPath) : null;
        var flagBefore = File.Exists(flagPath) ? File.ReadAllBytes(flagPath) : null;
        try
        {
            var messenger = composed.Services.GetRequiredService<MessageLink.App.Services.Messenger.MessengerBackend>();
            // A stand-in helper saves the session as Saved and lists a conversation naming Stale as the account, then
            // closes, leaving that list in memory. The real launcher is put back so nothing below could start a helper.
            var launcher = messenger.Helper.Launcher;
            messenger.Helper.Launcher = new FakeHelper((method, _, _) => Task.FromResult<object?>(method switch
            {
                "hello" => new { protocol = messenger.Helper.Protocol },
                "session" => new { cookies = new { c_user = Saved, xs = "synthetic" } },
                "ui.chats" => new MessageLink.App.Services.Messenger.MessengerChat[]
                {
                    new("messenger:synthetic", "Synthetic", [new MessageLink.App.Services.Messenger.MessengerPerson(Stale, "Stale", true, Stale)], "", DateTimeOffset.UtcNow, false, false),
                },
                _ => new { },
            }));
            await messenger.ConnectAsync(new() { ["c_user"] = Saved, ["xs"] = "synthetic" });
            await messenger.ShutdownAsync();
            messenger.Helper.Launcher = launcher;
            Check(messenger.HistoryAccountKey == MessageLink.App.Services.Messenger.MessengerBackend.AccountKey(Stale), "the stand-in for a stale list did not take");
            File.WriteAllText(flagPath, "");
            string Device(string id)
            {
                var folder = Path.Combine(keys.HelperFolder, "accounts", MessageLink.App.Services.Messenger.MessengerBackend.AccountKey(id));
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "e2ee.db"), "keys " + id);
                return folder;
            }
            var saved = Device(Saved);
            var stale = Device(Stale);
            var listed = await composed.Host.Services.Admin!.AccountsAsync();
            Check(listed.Single() is { Provider: ServerAccountProviders.Messenger, State: ServerAccountStates.Saved, Removable: true }, string.Join("|", listed));
            Check((await composed.Host.Services.Admin.RemoveAccountAsync(ServerAccountProviders.Messenger, null)).Removed);
            var aside = Directory.GetDirectories(Path.Combine(keys.HelperFolder, "set-aside")).Single();
            Check(Path.GetFileName(aside).StartsWith(MessageLink.App.Services.Messenger.MessengerBackend.AccountKey(Saved) + "-removed-", StringComparison.Ordinal)
                && File.ReadAllText(Path.Combine(aside, "e2ee.db")) == "keys " + Saved && File.Exists(Path.Combine(aside, "encrypted.on")), "the saved account's device was not the one set aside");
            Check(!Directory.Exists(saved) && Directory.Exists(stale) && File.Exists(Path.Combine(stale, "e2ee.db")) && !File.Exists(sessionPath) && !File.Exists(flagPath),
                "another account's device moved, or the session or flag stayed");
            Check((await composed.Host.Services.Admin.AccountsAsync()).Count == 0);
            // A connect that read the saved cookies before the removal took the backend's lock (Settings' Connect from
            // another device) finds no session under it, and signs nothing back in. No Messenger helper is beside the
            // harness, so even without that guard nothing could start: it would fail as helper_missing instead.
            Check(!File.Exists(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "messenger-helper.exe" : "messenger-helper")), "a Messenger helper is beside the harness");
            var late = await RefusalAsync(() => messenger.ConnectAsync(new() { ["c_user"] = Saved, ["xs"] = "synthetic" }, adoptLegacy: true));
            Check(late == MessageLink.App.Services.Messenger.MessengerFailure.SessionGone && !File.Exists(sessionPath), "a connect with cookies read before the removal went ahead: " + late);
            // A session this server cannot read (cut short, or not in its key file's format) names no device, and is
            // still removed, not refused with a failure.
            File.WriteAllBytes(sessionPath, "not this server's format"u8.ToArray());
            var unreadable = Device(Saved);
            Check((await composed.Host.Services.Admin.AccountsAsync()).Single() is { Provider: ServerAccountProviders.Messenger, Removable: true });
            Check((await composed.Host.Services.Admin.RemoveAccountAsync(ServerAccountProviders.Messenger, null)).Removed && !File.Exists(sessionPath)
                && Directory.Exists(unreadable) && Directory.GetDirectories(Path.Combine(keys.HelperFolder, "set-aside")).Length == 1, "an unreadable session could not be removed");
            Console.WriteLine("PASS Through the real composition a removal sets aside the saved session's account's device, with its encryption flag, never the account a stale conversation list names; an unreadable session is still removed and guesses at no device");
        }
        finally
        {
            if (sessionBefore is null) File.Delete(sessionPath); else File.WriteAllBytes(sessionPath, sessionBefore);
            if (flagBefore is null) File.Delete(flagPath); else File.WriteAllBytes(flagPath, flagBefore);
        }
    }
}
