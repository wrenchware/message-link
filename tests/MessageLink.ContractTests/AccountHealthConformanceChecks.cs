using System.Text.Json;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

// One account health, the same state in every place that shows it: for each case (each service, each state and reason),
// the server's state row as the wire carries it, read back by a client; the server's page row and its words; the PC's
// Settings row; mlink's state and words. The same cases, with each row as the server writes it and the state every place
// must show, are held in Fixtures/account-health.json, which the phone's AccountHealthTest reads with its own parser and
// words (android\Test-Protocol.ps1).
internal static class AccountHealthConformanceChecks
{
    // What every place shows a case as: connected, not set up, getting back by itself, out of reconnects, or waiting on the
    // person.
    private const string Connected = "connected", NotSetUp = "not_set_up", Waiting = "waiting", Stopped = "stopped", NeedsSignIn = "needs_sign_in";

    private sealed record Case(string Network, string Provider, string Scope, AccountHealth Health);

    public static Task RunAsync()
    {
        var cases = Cases().ToList();
        var lines = new List<string>();
        foreach (var item in cases)
        {
            var expected = ClassOf(item.Health);
            var what = $"{item.Network} {item.Health}";

            // The server's state row, as the wire carries it, read back by a client.
            var row = ScopeState.For(item.Scope, item.Health);
            var wire = JsonSerializer.Serialize(row, ProtocolJson.Options);
            var read = JsonSerializer.Deserialize<ScopeState>(wire, ProtocolJson.Options)!;
            var client = new ServerStateCache();
            client.Apply(StateWith(read));
            Check(client.Health(item.Scope) == item.Health && client.Health(item.Scope + "chat") == item.Health, "a client read another health: " + what);
            // An older client's flags say the same.
            Check(read.Connected == (expected == Connected) && read.Configured == (expected != NotSetUp) && read.WaitsOnSignIn == (expected == NeedsSignIn), "the older flags: " + what);

            // The server's page: its row reads back as the same health, an older reader's word says connected only when
            // it is, and the word beside it is the PC's.
            var account = ServerAccount.Of(item.Provider, item.Health, true);
            var listed = JsonSerializer.Deserialize<ServerAccount>(JsonSerializer.Serialize(account, ProtocolJson.Options), ProtocolJson.Options)!;
            Check(listed.AccountHealth == item.Health && listed.State == ServerAccountStates.Connected == (expected == Connected), "the server's page row: " + what);
            var word = HealthWords.Word(listed.AccountHealth, item.Network);

            // The PC's Settings row: no account when not set up; otherwise the same word, amber unless connected.
            var settings = Rows(item.Network, item.Health).Single();
            Check(expected == NotSetUp ? settings == ConnectionRows.NoAccount && word is null
                : settings.Word == word && settings.NeedsAttention == (expected != Connected) && settings.State == (expected == Connected ? ServiceState.Connected : ServiceState.Down),
                "the PC's row: " + what + " " + settings);

            // mlink: its state, and a word of its own for each case.
            var console = HealthWords.ConsoleState(item.Health, item.Network);
            Check(console == expected switch
            {
                Connected => ConsoleServiceState.Connected,
                NotSetUp => ConsoleServiceState.Unconfigured,
                NeedsSignIn when !(item.Network == "Google Messages" && item.Health.Google == GoogleLink.SignInNeedsRenewing) => ConsoleServiceState.SignInNeeded,
                _ => ConsoleServiceState.Offline,
            }, "mlink's state: " + what);

            lines.Add(JsonSerializer.Serialize(new { service = item.Network, row = JsonDocument.Parse(wire).RootElement, state = expected }));
        }
        // Each place tells every case of one service apart, so no two causes read the same anywhere.
        foreach (var service in cases.GroupBy(item => item.Network))
        {
            var down = service.Where(item => ClassOf(item.Health) is not (Connected or NotSetUp)).ToList();
            Check(down.Select(item => HealthWords.Word(item.Health, service.Key)).Distinct().Count() == down.Count
                && down.Select(item => HealthWords.ConsoleWord(item.Health, service.Key)).Distinct().Count() == down.Count, "two cases of " + service.Key + " read the same");
        }
        FixtureFiles.Written("account-health.json", string.Join("\n", lines), "MESSAGES_HEALTH_FIXTURE_WRITE", "the account health cases");
        Console.WriteLine($"PASS Account health: {cases.Count} cases read the same on the wire, by a client, on the server's page, in Settings and in mlink, and each service's causes read apart everywhere");
        return Task.CompletedTask;
    }

    private static IEnumerable<Case> Cases()
    {
        foreach (var link in Enum.GetValues<GoogleLink>())
            yield return new("Google Messages", ServerAccountProviders.GoogleMessages, ProviderScopes.Google, AccountHealth.OfGoogle(link));
        yield return new("Google Messages", ServerAccountProviders.GoogleMessages, ProviderScopes.Google, AccountHealth.NotSetUp);
        AccountHealth[] others = [AccountHealth.NotSetUp, AccountHealth.Connected, AccountHealth.Reconnecting, AccountHealth.GaveUp,
            .. new[] { AccountHealthReasons.SignedOut, AccountHealthReasons.SessionUnreadable, AccountHealthReasons.AccountCheck, AccountHealthReasons.AccountSuspended }
                .Select(AccountHealth.WaitsOnSignIn)];
        foreach (var (network, provider, scope) in new[] { ("Messenger", ServerAccountProviders.Messenger, ProviderScopes.Messenger),
            ("Google Voice", ServerAccountProviders.GoogleVoice, ProviderScopes.Voice("0123456789abcdef")), ("Instagram", ServerAccountProviders.Instagram, ProviderScopes.Instagram) })
            foreach (var health in others) yield return new(network, provider, scope, health);
    }

    private static string ClassOf(AccountHealth health) => health.State switch
    {
        AccountHealthState.Connected => Connected,
        AccountHealthState.NotSetUp => NotSetUp,
        AccountHealthState.Reconnecting => Waiting,
        AccountHealthState.GaveUp => Stopped,
        _ => NeedsSignIn,
    };

    private static IReadOnlyList<ConnectionRow> Rows(string network, AccountHealth health) => network switch
    {
        "Google Messages" => ConnectionRows.GoogleMessages(health, () => "Account", [], _ => AccountHealth.NotSetUp),
        "Messenger" => ConnectionRows.Messenger(health, () => "Account", [], _ => AccountHealth.NotSetUp),
        "Instagram" => ConnectionRows.Instagram(health, new(false, false, null, "Account"), [], _ => AccountHealth.NotSetUp),
        _ => health.State == AccountHealthState.NotSetUp ? ConnectionRows.GoogleVoice([], _ => health)
            : ConnectionRows.GoogleVoice([new("0123456789abcdef", "Account", "", null, health.IsConnected)], _ => health),
    };

    private static ServerState StateWith(ScopeState row) => new([row], new(false, false, false, MessengerEncryption.Unknown), new(false, false, null, null),
        new(false, false, false, false, null, null, false), [], ["0123456789abcdef"], new ServerLimits(), new TypingState(), new AccountRevisions());

    private static void Check(bool value, string what, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at AccountHealthConformanceChecks.cs:{line} {what}");
    }
}
