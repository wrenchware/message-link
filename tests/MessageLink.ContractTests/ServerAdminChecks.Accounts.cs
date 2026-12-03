using System.Text.RegularExpressions;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using static TestKit;

// Where an account changes on a server: on its page. No paired device, the first included, signs an account in or out,
// pairs Google Messages, signs in in the server's own browser or registers the server as a Messenger device; every
// paired device keeps what keeps an account connected (a restore, a resume, a connect with the saved session) and reads
// and sends as before; a host with no paired devices has one user, who does it all. Counting fakes stand in for every
// port; nothing here touches an account.
internal static partial class ServerAdminChecks
{
    private const string AccountRefusal = "Accounts are connected and removed on the server's page.";

    // Every method that changes an account, refused to every device on a server before its port is reached.
    private static readonly string[] PageAccountMethods =
    [
        ProtocolMethods.AccountsMessengerConnect, ProtocolMethods.AccountsMessengerEnableEncrypted, ProtocolMethods.AccountsMessengerEnableEncryptedAfterSignIn,
        ProtocolMethods.AccountsMessengerSignOut, ProtocolMethods.AccountsInstagramConnect, ProtocolMethods.AccountsInstagramSignOut, ProtocolMethods.AccountsGoogleSignIn,
        ProtocolMethods.AccountsVoiceAdd, ProtocolMethods.AccountsVoiceSignOut,
    ];

    private sealed class CountingSignIn : IRemoteSignInHost
    {
        public int SignIns;
        public Task SignInAsync(RemoteSignInRequest request, IRemoteSignInOutput output, IProgress<string> pairingEmoji, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref SignIns);
            return Task.CompletedTask;
        }
        public Task InputAsync(object owner, IReadOnlyList<RemoteSignInInput> events, CancellationToken cancellationToken) => Task.FromException(new InvalidOperationException("no_sign_in"));
    }

    private sealed record AccountPorts(ProtocolStateChecks.MessengerFake Messenger, ProtocolStateChecks.InstagramFake Instagram, ProtocolStateChecks.GoogleFake Google,
        ProtocolStateChecks.VoiceFake Voice, CountingSignIn SignIn, CountingSignIn VoiceSignIn)
    {
        public AccountPorts() : this(new(), new(), new(), new(), new(), new()) { }
        public ProtocolServices On(ProtocolServices services) => services with
        {
            MessengerAccount = Messenger, InstagramAccount = Instagram, GoogleAccount = Google, VoiceAccounts = Voice, RemoteSignIn = SignIn, VoiceRemoteSignIn = VoiceSignIn,
        };
        public string Reached => string.Join("|", Messenger.Actions.Select(action => "messenger " + action).Concat(Instagram.Actions.Select(action => "instagram " + action))
            .Concat(Google.Actions.Select(action => "google " + action)).Concat(Voice.Actions.Select(action => "voice " + action))
            .Concat(Enumerable.Repeat("signin", SignIn.SignIns)).Concat(Enumerable.Repeat("voice-signin", VoiceSignIn.SignIns)));
        public void Clear()
        {
            Messenger.Actions.Clear(); Instagram.Actions.Clear(); Google.Actions.Clear(); Voice.Actions.Clear();
            SignIn.SignIns = VoiceSignIn.SignIns = 0;
        }
    }

    // Each account change, made through the proxies the window uses, in PageAccountMethods' order.
    private static Func<Task>[] AccountChanges(ProtocolClient client)
    {
        var cache = new ServerStateCache();
        var messenger = new MessengerAccountProxy(client, cache);
        var instagram = new InstagramAccountProxy(client, cache);
        var google = new GoogleMessagesAccountProxy(client, cache);
        var voice = new GoogleVoiceAccountsProxy(client, cache);
        Dictionary<string, string> Cookies() => new() { ["c_user"] = "1", ["xs"] = "2" };
        return
        [
            () => messenger.ConnectAsync(Cookies()), () => messenger.EnableEncryptedAsync(), () => messenger.EnableEncryptedAfterSignInAsync(), () => messenger.SignOutAsync(),
            () => instagram.ConnectAsync(Cookies()), () => instagram.SignOutAsync(),
            () => google.SignInAsync(Cookies(), new Progress<string>(), CancellationToken.None),
            () => voice.AddAsync(Cookies(), "profile-1"), () => voice.SignOutAsync(VoiceKey),
        ];
    }

    private static async Task<string?> ForbiddenAsync(Func<Task> call)
    {
        try { await call().WaitAsync(Patience); }
        catch (BackendException failure) when (failure.Failure == BackendFailure.Forbidden) { return failure.Message; }
        return null;
    }

    private static async Task AccountsOnThePageAsync()
    {
        var ports = new AccountPorts();
        await using var server = new NetworkRig.Server(extend: ports.On);
        await server.StartAsync();
        var lines = new StateImportChecks.Lines();
        using var firstPc = new Pc();
        using var first = NetworkRig.ClientOf(firstPc, server, lines);
        await first.ConnectAsync().WaitAsync(Patience);
        Check(PageAccountMethods.Distinct().Count() == 9 && AccountChanges(first).Length == PageAccountMethods.Length);

        // The device paired first, and later ones at the floor of the support window as the installed release is and at
        // the current version: every account change is refused in the server's sentence, nothing reaches a port, and
        // each refusal is one fixed line naming the method.
        async Task AllRefusedAsync(ProtocolClient client, string who)
        {
            var changes = AccountChanges(client);
            for (var index = 0; index < changes.Length; index++)
                Check(await ForbiddenAsync(changes[index]) == AccountRefusal, $"{who} was not refused {PageAccountMethods[index]}");
            Check(ports.Reached.Length == 0, "a refused change reached a port: " + ports.Reached);
        }
        await AllRefusedAsync(first, "the first device");
        foreach (var version in new[] { ProtocolVersion.Supported, ProtocolVersion.Current })
        {
            using var pc = new Pc();
            using var other = ClientAt(pc, server, lines, version);
            await other.ConnectAsync().WaitAsync(Patience);
            Check(other.Version == version);
            await AllRefusedAsync(other, $"a later device of {version}");
        }
        foreach (var method in PageAccountMethods)
            Check(server.Lines.Count("^protocol account refused reason=on_page method=" + Regex.Escape(method) + "$") == 3, method + " has no refusal line of its own");
        Check(server.Lines.Count("^protocol account refused ") == 3 * PageAccountMethods.Length && !server.Lines.All.Any(line => line.Contains("not_owner", StringComparison.Ordinal)), "a refusal line too many");

        // What keeps an account connected with what the server already holds, and what changes only what the server
        // keeps, stays any device's.
        using (var pc = new Pc())
        using (var client = NetworkRig.ClientOf(pc, server, lines))
        {
            await client.ConnectAsync().WaitAsync(Patience);
            var cache = new ServerStateCache();
            var messenger = new MessengerAccountProxy(client, cache);
            var instagram = new InstagramAccountProxy(client, cache);
            var google = new GoogleMessagesAccountProxy(client, cache);
            var voice = new GoogleVoiceAccountsProxy(client, cache);
            Check(await messenger.HasUsableSavedSessionAsync().WaitAsync(Patience) && await messenger.ConnectAsync(null).WaitAsync(Patience) == 3);
            await messenger.RestoreAsync(() => false).WaitAsync(Patience);
            await instagram.ResumeAsync().WaitAsync(Patience);
            await instagram.RestoreAsync(() => false).WaitAsync(Patience);
            await google.SetHistoryIndexingAsync(true).WaitAsync(Patience);
            await google.ForgetAvatarsAsync().WaitAsync(Patience);
            await google.ResetLocalAsync("profile").WaitAsync(Patience);
            await voice.RestoreAsync().WaitAsync(Patience);
            Check(ports.Reached == "messenger usable|messenger connect|messenger restore|instagram resume|instagram restore|google indexing:True|google forget|google reset|voice restore", ports.Reached);
            Check(server.Lines.Count("^protocol account refused ") == 3 * PageAccountMethods.Length, "a device was refused what keeps an account connected");
        }
        ports.Clear();

        // The same operation id repeated is refused each time, from any device, and is never answered from the journal:
        // a refused request never reached it.
        var signOut = new AccountOpParams("sign-out-1");
        Check(await ForbiddenAsync(() => first.MutateAsync<AccountOpParams, Done>(ProtocolMethods.AccountsMessengerSignOut, signOut)) == AccountRefusal, "a sign-out was served");
        using (var pc = new Pc())
        using (var other = NetworkRig.ClientOf(pc, server, lines))
        {
            await other.ConnectAsync().WaitAsync(Patience);
            Check(await ForbiddenAsync(() => other.MutateAsync<AccountOpParams, Done>(ProtocolMethods.AccountsMessengerSignOut, signOut)) == AccountRefusal, "a repeat was answered to another device");
        }
        Check(await ForbiddenAsync(() => first.MutateAsync<AccountOpParams, Done>(ProtocolMethods.AccountsMessengerSignOut, signOut)) == AccountRefusal, "a repeat was served");
        Check(ports.Reached.Length == 0, ports.Reached);
        Check(server.Lines.Count("^protocol account refused ") == 3 * PageAccountMethods.Length + 3, "a refusal line too many");
        Console.WriteLine("PASS No paired device changes an account on a server, the first included: at the floor of the window and now, each is refused every sign-in, sign-out, "
            + "and Messenger device registration in the server's sentence, a repeated operation id included, before any port is reached and in one "
            + "fixed line each; each still restores, resumes, reconnects with the saved session and resets what the server keeps");
    }

    // A host with no paired devices (the app's own, a local pipe, the loopback) has one user: every account change is
    // served, nothing is refused, and a repeat is answered from the journal.
    private static async Task AccountsLocalAsync()
    {
        var ports = new AccountPorts();
        var lines = new StateImportChecks.Lines();
        using var loopback = LoopbackProtocol.Start(ports.On(new ProtocolServices()), "0.0.0-test", lines.Add);
        await loopback.Client.ConnectAsync().WaitAsync(Patience);
        foreach (var change in AccountChanges(loopback.Client)) await change().WaitAsync(Patience);
        Check(ports.Reached == "messenger connect|messenger enable|messenger enable-after|messenger signout|instagram connect|instagram signout|google signin|voice add|voice signout:"
            + VoiceKey, ports.Reached);
        ports.Clear();
        var signOut = new AccountOpParams("sign-out-1");
        await loopback.Client.MutateAsync<AccountOpParams, Done>(ProtocolMethods.AccountsMessengerSignOut, signOut).WaitAsync(Patience);
        await loopback.Client.MutateAsync<AccountOpParams, Done>(ProtocolMethods.AccountsMessengerSignOut, signOut).WaitAsync(Patience);
        Check(ports.Reached == "messenger signout", ports.Reached);
        Check(lines.Count("refused") == 0, "a host with no paired devices refused its one user");
        Console.WriteLine("PASS A host with no paired devices (the app's own, a local pipe, the loopback) serves every account change to its one user, refuses nothing, and answers a repeated operation id from the journal");
    }

    // Settings changes no account: every sign-in, sign-out, Add and Messenger's encrypted button is on the server's
    // page, and each service's card opens that service on the page, or in the sample says nothing connects there.
    private static void AccountsOnServerPage()
    {
        string Source(string file) => Regex.Replace(File.ReadAllText(Path.Combine(AppSourceRoot(), "src", "MessageLink.App", file)), "//[^\r\n]*", "");
        foreach (var file in new[] { "MainWindow.Messenger.cs", "MainWindow.Instagram.cs", "MainWindow.GoogleVoice.cs", "MainWindow.Hermes.cs", "MainWindow.Settings.cs" })
        {
            var source = Source(file);
            foreach (var change in new[] { ".ConnectAsync(", ".SignOutAsync(", ".EnableEncryptedAsync(", ".AddAsync(", ".ConfigureAsync(", ".SignInAsync(", ".RestoreAsync(" })
                Check(!source.Contains(change, StringComparison.Ordinal), $"{file} changes an account ({change})");
        }
        Check(!File.Exists(Path.Combine(AppSourceRoot(), "src", "MessageLink.App", "MainWindow.GoogleSignIn.cs")), "the Google pairing dialog came back");
        var view = Source("SettingsView.xaml");
        foreach (var gone in new[] { "GoogleReconnectButton", "GoogleSignInButton", "MessengerConnectButton", "MessengerSignOutButton", "MessengerEncryptedButton",
            "GoogleVoiceAddButton", "InstagramConnectButton", "InstagramSignOutButton", "HermesSetUpButton" })
            Check(!view.Contains(gone, StringComparison.Ordinal), $"Settings offers {gone} again");
        var cards = Source("MainWindow.ServiceAccounts.cs");
        Check(cards.Contains("if (RefusedInSample(\"server_page\") || !Services.ProtocolMode.IsLocal) return;", StringComparison.Ordinal) &&
            cards.Contains("_ = App.Current.OpenServerPageAsync(provider);", StringComparison.Ordinal) && !cards.Contains("AccountsUseServerPage", StringComparison.Ordinal),
            "an account's card doesn't open the server's page unconditionally");
        Console.WriteLine("PASS Settings changes no account: no sign-in, sign-out or encrypted button, and each service's card opens the server's page (the sample's says nothing connects)");
    }
}
