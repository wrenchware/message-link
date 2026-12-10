using MessageLink.App.Services.Messenger;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// Settings → Connections' account rows (ConnectionRows) without a window: each service's state and the loaded
// accounts in, the rows out as "identity|word|attention|key" ("!" asks for attention, "-" does not). An account called
// No account is still an account: the name is never compared. Every account is made up.
internal static class ConnectionRowChecks
{
    private const string KeyA = "0123456789abcdef0123456789abcdef", KeyB = "fedcba9876543210fedcba9876543210";
    private static int cases;

    public static Task RunAsync()
    {
        cases = 0;
        GoogleMessages();
        GoogleInConsole();
        Messenger();
        MessengerEncrypted();
        GoogleVoice();
        Instagram();
        Hermes();
        Console.WriteLine($"PASS Connections rows: {cases} cases across Google Messages, Messenger, Google Voice, Instagram and Hermes, added accounts after the original one, and only an account not connected asks for attention");
        HealthCards();
        Console.WriteLine("PASS Connection health has a card with Restart for every set-up Messenger and Instagram account, added ones named as their Connections rows name them, and for each Voice number");
        return Task.CompletedTask;
    }

    // (health, identity, loaded, each added account's health) -> rows. No account set up is No account even when a name
    // is known; down says why, amber, in the words of the server's page and the phone link status. With an added account
    // the original row stays only while it is set up, so a connected copy that isn't lists the added ones alone.
    private static void GoogleMessages()
    {
        Rows(ConnectionRows.GoogleMessages(AccountHealth.NotSetUp, Named(null), [], Healths()), "No account|Not connected|-|");
        Rows(ConnectionRows.GoogleMessages(AccountHealth.NotSetUp, Named("Ann"), [], Healths()), "No account|Not connected|-|");
        Rows(ConnectionRows.GoogleMessages(Away, Named(null), [], Healths()), "Paired phone|Phone unavailable|!|");
        Rows(ConnectionRows.GoogleMessages(Away, Named("+1 555-0100"), [], Healths()), "+1 555-0100|Phone unavailable|!|");
        Rows(ConnectionRows.GoogleMessages(AccountHealth.Connected, Named(null), [], Healths()), "Paired phone|Connected|-|");
        Rows(ConnectionRows.GoogleMessages(AccountHealth.Connected, Named("Ann"), [], Healths()), "Ann|Connected|-|");
        // The original slot's own loaded account, and another service's added one, add nothing.
        Rows(ConnectionRows.GoogleMessages(AccountHealth.Connected, Named("Ann"), [Original("Google Messages", "Ann"), Added("Messenger", KeyA, "Sal")], Healths()), "Ann|Connected|-|");
        var work = Added("Google Messages", KeyA, "Work");
        var spare = Added("Google Messages", KeyB, "Spare");
        var healths = Healths((work, AccountHealth.Connected), (spare, AccountHealth.OfGoogle(GoogleLink.SignInNeedsRenewing)));
        Rows(ConnectionRows.GoogleMessages(AccountHealth.NotSetUp, Named(null), [work], healths), $"Work|Connected|-|{work.Id}");
        Rows(ConnectionRows.GoogleMessages(Away, Named(null), [work, spare], healths), "Paired phone|Phone unavailable|!|", $"Work|Connected|-|{work.Id}",
            $"Spare|Google sign-in needs renewing|!|{spare.Id}");
        Rows(ConnectionRows.GoogleMessages(AccountHealth.Connected, Named("Ann"), [work], healths), "Ann|Connected|-|", $"Work|Connected|-|{work.Id}");
        // The name is read off the loaded conversations, so a card with no account never asks for it.
        asked = 0;
        ConnectionRows.GoogleMessages(AccountHealth.NotSetUp, Named("Ann"), [], Healths());
        Check(asked == 0);
        ConnectionRows.GoogleMessages(Away, Named("Ann"), [], Healths());
        Check(asked == 1);
        // The window's last connect speaks at the card's foot only while the link is down and that connect did not succeed.
        Check(!ConnectionRows.GoogleStatusLineShown(AccountHealth.NotSetUp, false) && ConnectionRows.GoogleStatusLineShown(Away, false)
            && !ConnectionRows.GoogleStatusLineShown(Away, true) && !ConnectionRows.GoogleStatusLineShown(AccountHealth.Connected, false));
        // Each way the link can be down, from the account's state, in the words the server's page and the phone link
        // status use.
        Rows(ConnectionRows.GoogleMessages(Link(), Named("Ann"), [], Healths()), "Ann|Phone unavailable|!|");
        Rows(ConnectionRows.GoogleMessages(Link(settling: true), Named("Ann"), [], Healths()), "Ann|Renewing Google sign-in…|!|");
        Rows(ConnectionRows.GoogleMessages(Link(expired: true, held: true), Named("Ann"), [], Healths()), "Ann|Renewing Google sign-in…|!|");
        Rows(ConnectionRows.GoogleMessages(Link(expired: true), Named("Ann"), [], Healths()), "Ann|Google sign-in needs renewing|!|");
        Rows(ConnectionRows.GoogleMessages(Link(lost: true), Named("Ann"), [], Healths()), "Ann|Not paired|!|");
        // A pairing the phone removed is not called a paired phone.
        Rows(ConnectionRows.GoogleMessages(Link(lost: true), Named(null), [], Healths()), "Phone|Not paired|!|");
        Rows(ConnectionRows.GoogleMessages(Link(lost: true, connected: true), Named("Ann"), [], Healths()), "Ann|Not paired|!|");
        Rows(ConnectionRows.GoogleMessages(Link(expired: true, connected: true), Named("Ann"), [], Healths()), "Ann|Connected|-|");
    }

    // mlink's rows say the same, in its own lower case, glyph and ink.
    private static void GoogleInConsole()
    {
        string Drawn(AccountHealth health, string network) => TopApp.State(
            new(network, HealthWords.ConsoleState(health, network), Word: HealthWords.ConsoleWord(health, network))) is var span ? span.Text + "|" + span.Tone : "";
        string Google(GoogleLink link) => Drawn(AccountHealth.OfGoogle(link), HealthWords.GoogleMessages);
        Check(Google(GoogleLink.Connected) == "● connected|Ok" && Google(GoogleLink.PhoneUnavailable) == "○ phone unavailable|Warn"
            && Google(GoogleLink.Renewing) == "○ renewing Google sign-in…|Warn" && Google(GoogleLink.SignInNeedsRenewing) == "○ Google sign-in needs renewing|Warn"
            && Google(GoogleLink.NotPaired) == "✗ not paired|Error");
        Check(Drawn(AccountHealth.Reconnecting, "Messenger") == "○ reconnecting…|Warn" && Drawn(AccountHealth.GaveUp, "Messenger") == "○ not connected|Warn"
            && Drawn(AccountHealth.WaitsOnSignIn(AccountHealthReasons.AccountCheck), "Instagram") == "✗ account check needed|Error"
            && Drawn(AccountHealth.NotSetUp, "Instagram") == "· not set up|Dim");
        Check(new ConsoleProcessStatus("Messenger", ConsoleServiceState.SignInNeeded).Says == "sign-in needed"
            && TopApp.State(new("Messenger", ConsoleServiceState.SignInNeeded)).Text == "✗ sign in");
        cases++;
    }

    private static readonly AccountHealth Away = AccountHealth.OfGoogle(GoogleLink.PhoneUnavailable);

    private static AccountHealth Link(bool lost = false, bool expired = false, bool held = false, bool settling = false, bool connected = false) =>
        AccountHealth.OfGoogle(new GoogleMessagesAccountState(lost, expired, held, settling, null, null, false).Link(connected));

    // (health, identity, loaded) -> rows. The original row stands while set up.
    private static void Messenger()
    {
        var down = AccountHealth.Reconnecting;
        Rows(ConnectionRows.Messenger(AccountHealth.NotSetUp, Named(null), [], Healths()), "No account|Not connected|-|");
        Rows(ConnectionRows.Messenger(AccountHealth.NotSetUp, Named("Sal"), [], Healths()), "No account|Not connected|-|");
        Rows(ConnectionRows.Messenger(down, Named(null), [], Healths()), "Messenger account|Reconnecting…|!|");
        Rows(ConnectionRows.Messenger(down, Named("Sal"), [], Healths()), "Sal|Reconnecting…|!|");
        Rows(ConnectionRows.Messenger(AccountHealth.Connected, Named("Sal"), [], Healths()), "Sal|Connected|-|");
        Rows(ConnectionRows.Messenger(AccountHealth.Connected, Named(null), [], Healths()), "Messenger account|Connected|-|");
        // The first account's row is an ordinary one: unnamed, it has the fallback name an added one has (the server's
        // catalog, ProviderAccounts.CatalogAsync).
        Check(ConnectionRows.Messenger(AccountHealth.Connected, Named(null), [], Healths())[0].Identity == ConnectionRows.FallbackName("Messenger")
            && ConnectionRows.Instagram(AccountHealth.Connected, new(false, false, null, null), [], Healths())[0].Identity == ConnectionRows.FallbackName("Instagram"));
        // Each reason in its own words.
        Rows(ConnectionRows.Messenger(AccountHealth.GaveUp, Named("Sal"), [], Healths()), "Sal|Not connected|!|");
        Rows(ConnectionRows.Messenger(AccountHealth.WaitsOnSignIn(AccountHealthReasons.SignedOut), Named("Sal"), [], Healths()), "Sal|Signed out|!|");
        Rows(ConnectionRows.Messenger(AccountHealth.WaitsOnSignIn(AccountHealthReasons.SessionUnreadable), Named("Sal"), [], Healths()), "Sal|Sign in again|!|");
        Rows(ConnectionRows.Messenger(AccountHealth.WaitsOnSignIn(AccountHealthReasons.AccountCheck), Named("Sal"), [], Healths()), "Sal|Account check needed|!|");
        Rows(ConnectionRows.Messenger(AccountHealth.WaitsOnSignIn("a_reason_from_later"), Named("Sal"), [], Healths()), "Sal|Sign in again|!|");
        var page = Added("Messenger", KeyA, "Page");
        var other = Added("Messenger", KeyB, "Other");
        var healths = Healths((page, AccountHealth.Connected), (other, down));
        Rows(ConnectionRows.Messenger(AccountHealth.NotSetUp, Named("Sal"), [page], healths), $"Page|Connected|-|{page.Id}");
        Rows(ConnectionRows.Messenger(down, Named("Sal"), [page, other], healths), "Sal|Reconnecting…|!|", $"Page|Connected|-|{page.Id}", $"Other|Reconnecting…|!|{other.Id}");
        Rows(ConnectionRows.Messenger(AccountHealth.Connected, Named("Sal"), [Added("Instagram", KeyA, "Ig"), Original("Messenger", "Sal")], healths), "Sal|Connected|-|");
        // An account that happens to be called No account is still an account: amber while not connected, kept beside
        // an added one.
        Rows(ConnectionRows.Messenger(down, Named("No account"), [page], healths), "No account|Reconnecting…|!|", $"Page|Connected|-|{page.Id}");
        var unnamed = Added("Messenger", KeyB, "No account");
        Rows(ConnectionRows.Messenger(AccountHealth.NotSetUp, Named(null), [unnamed], Healths((unnamed, down))), $"No account|Reconnecting…|!|{unnamed.Id}");
        asked = 0;
        ConnectionRows.Messenger(AccountHealth.NotSetUp, Named("Sal"), [page], healths);
        Check(asked == 0);
    }

    // (enabled, connected, saved, encrypted) -> the pill, its word and colour, the line, whether the section is there,
    // whether to ask again; through the real MessengerEncryptedStatus.Card, as the window calls it. Signed out reads
    // Off whatever the switch; only connected reads the helper's state.
    private static void MessengerEncrypted()
    {
        const string Healthy = "This PC receives new end-to-end encrypted messages. Earlier messages stay in Messenger.";
        Encrypted(Messenger(false, false, enabled: true, MessengerEncryption.Ready), true, "Off", null, MessengerEncryptedStatus.SignedOut, false, false);
        Encrypted(Messenger(false, false, enabled: false, MessengerEncryption.Down), false, "Off", null, ConnectionRows.MessengerEncryptedOff, false, false);
        Encrypted(Messenger(true, true, enabled: true, MessengerEncryption.Ready), true, "On", true, Healthy, false, true);
        Encrypted(Messenger(true, false, enabled: true, MessengerEncryption.Unknown), true, "On", true, Healthy, false, true);
        Encrypted(Messenger(true, true, enabled: true, MessengerEncryption.Down), true, "Not connected", false, MessengerEncryptedStatus.Down, true, true);
        Encrypted(Messenger(true, true, enabled: true, MessengerEncryption.Off), true, "Not connected", false, MessengerEncryptedStatus.Down, true, true);
        Encrypted(Messenger(true, true, enabled: true, MessengerEncryption.Connecting), true, "Connecting", false, MessengerEncryptedStatus.Connecting, true, true);
        Encrypted(Messenger(true, true, enabled: true, MessengerEncryption.DeviceGone), true, "Removed", false, MessengerEncryptedStatus.DeviceGone, true, true);
        Encrypted(Messenger(true, true, enabled: true, MessengerEncryption.DeviceMissing), true, "Keys missing", false, MessengerEncryptedStatus.DeviceMissing, true, true);
        // Saved but not connected: the helper's last word is not read, so even a removed device keeps the plain On, and
        // nothing is asked.
        Encrypted(Messenger(false, true, enabled: true, MessengerEncryption.DeviceGone), true, "On", true, Healthy, false, false);
        // Turned off while signed in: the section is there with the off line, and the pill is not.
        Encrypted(Messenger(true, true, enabled: false, MessengerEncryption.Ready), false, "On", true, ConnectionRows.MessengerEncryptedOff, true, false);
        Encrypted(Messenger(false, true, enabled: false, MessengerEncryption.Unknown), false, "On", true, ConnectionRows.MessengerEncryptedOff, true, false);
    }

    // accounts -> one row each, in their order, keyed by the account and by its own scope's health; no account is No
    // account. Voice has no original slot, so loaded accounts add nothing.
    private static void GoogleVoice()
    {
        var healths = new Dictionary<string, AccountHealth> { ["gvoice:" + KeyA + ":"] = AccountHealth.Connected, ["gvoice:" + KeyB + ":"] = AccountHealth.GaveUp };
        AccountHealth Of(string scope) => healths.GetValueOrDefault(scope, AccountHealth.NotSetUp);
        Rows(ConnectionRows.GoogleVoice([], Of), "No account|Not connected|-|");
        Rows(ConnectionRows.GoogleVoice([new(KeyA, "+1 555-0101", "Connected", 4, true), new(KeyB, null, "Disconnected", null, false)], Of),
            $"+1 555-0101|Connected|-|{KeyA}", $"Google Voice account|Not connected|!|{KeyB}");
        healths["gvoice:" + KeyB + ":"] = AccountHealth.WaitsOnSignIn(AccountHealthReasons.SignedOut);
        Rows(ConnectionRows.GoogleVoice([new(KeyB, "+1 555-0102", "Sign in again", null, false)], Of), $"+1 555-0102|Signed out|!|{KeyB}");
    }

    // (health, account name, loaded) -> rows; a blank name is Instagram account.
    private static void Instagram()
    {
        InstagramAccountState Named(string? name) => new(false, false, null, name);
        Rows(ConnectionRows.Instagram(AccountHealth.NotSetUp, Named("ig.name"), [], Healths()), "No account|Not connected|-|");
        Rows(ConnectionRows.Instagram(AccountHealth.Reconnecting, Named("  "), [], Healths()), "Instagram account|Reconnecting…|!|");
        Rows(ConnectionRows.Instagram(AccountHealth.WaitsOnSignIn(AccountHealthReasons.AccountSuspended), Named("ig.name"), [], Healths()), "ig.name|Suspended|!|");
        Rows(ConnectionRows.Instagram(AccountHealth.Connected, Named(null), [], Healths()), "Instagram account|Connected|-|");
        var shop = Added("Instagram", KeyA, "shop");
        var art = Added("Instagram", KeyB, "art");
        var healths = Healths((shop, AccountHealth.Connected), (art, AccountHealth.WaitsOnSignIn(AccountHealthReasons.AccountCheck)));
        Rows(ConnectionRows.Instagram(AccountHealth.NotSetUp, Named("ig.name"), [shop], healths), $"shop|Connected|-|{shop.Id}");
        Rows(ConnectionRows.Instagram(AccountHealth.Connected, Named("ig.name"), [shop, art], healths), "ig.name|Connected|-|", $"shop|Connected|-|{shop.Id}", $"art|Account check needed|!|{art.Id}");
        // Not connected still stands beside an added account, and so does one called No account.
        Rows(ConnectionRows.Instagram(AccountHealth.GaveUp, Named("ig.name"), [shop], healths), "ig.name|Not connected|!|", $"shop|Connected|-|{shop.Id}");
        Rows(ConnectionRows.Instagram(AccountHealth.Connected, Named("No account"), [shop], healths), "No account|Connected|-|", $"shop|Connected|-|{shop.Id}");
    }

    // agents -> one row each, titled as its thread, in HermesThreads' words, keyed by the profile; only a connected one
    // is not amber.
    private static void Hermes()
    {
        Rows(ConnectionRows.Hermes(HermesAccountState.None), "No account|Not connected|-|");
        Rows(ConnectionRows.Hermes(new("http://hermes.invalid", [new("default", null, "connected"), new("research-bot", "Research", "unreachable"),
                new("night_owl", null, "key_rejected"), new("gone", "", "no_profile"), new("fresh", null, "unchecked")])),
            "Hermes|Ready|-|default", "Research|Can't reach Hermes|!|research-bot", "Night owl|Wrong API key|!|night_owl", "Gone|Not found in Hermes|!|gone", "Fresh|Checking|!|fresh");
    }

    // Settings > Troubleshooting > Connection health (ConnectionHealthCards): each helper's first account by its service's name, each added
    // account (Google Messages, Messenger, Instagram) after it by the name its Connections row gives it, then each Voice number. Restart is on every card whose
    // account is set up, as the server's state answers for that account's own scope.
    private static void HealthCards()
    {
        const string voiceKey = "0123456789abcdef";
        var sal = Added("Messenger", KeyA, "Sal");
        var art = Added("Instagram", KeyB, "art.account");
        var phone = Added("Google Messages", KeyB, "Work phone");
        var state = new Server(("messenger:", true, true), ($"messenger:account:{KeyA}:", false, true), ($"instagram:account:{KeyB}:", true, true),
            ($"google-direct:account:{KeyB}:", true, true),
            ($"gvoice:{voiceKey}:", false, true));
        Cards(ConnectionHealthCards.For([Original("Messenger", "Me"), sal, art, phone], [voiceKey], state),
            "google-direct:|Google Messages — Not configured|-",
            $"google-direct:account:{KeyB}:|Google Messages (Work phone) — Connected|restart",
            "messenger:|Messenger — Connected|restart",
            $"messenger:account:{KeyA}:|Messenger (Sal) — Not connected|restart",
            "instagram:|Instagram — Not configured|-",
            $"instagram:account:{KeyB}:|Instagram (art.account) — Connected|restart",
            $"gvoice:{voiceKey}:|Google Voice 1 — Not connected|restart");
        // An added account the state has no row for is not set up here, so it has no Restart; one listed twice has one card.
        Cards(ConnectionHealthCards.For([sal, sal], [], new Server()),
            "google-direct:|Google Messages — Not configured|-", "messenger:|Messenger — Not configured|-",
            $"messenger:account:{KeyA}:|Messenger (Sal) — Not configured|-", "instagram:|Instagram — Not configured|-");
    }

    private static void Cards(IReadOnlyList<ConnectionHealthCard> cards, params string[] expected)
    {
        cases++;
        var actual = cards.Select(card => $"{card.Scope}|{card.Title}|{(card.OffersRestart ? "restart" : "-")}").ToArray();
        if (!actual.SequenceEqual(expected))
            throw new Exception($"Connection health cards: expected [{string.Join("; ", expected)}], got [{string.Join("; ", actual)}]");
    }

    // Each scope's (connected, set up) as a server's state answers it for that scope's own row alone (ServerStateCache, whose answers for an
    // added account's scope ProtocolStateChecks holds); any other is neither.
    private sealed class Server(params (string Scope, bool Connected, bool Configured)[] rows) : IProviderConnectionState
    {
        public bool AnyConnected => rows.Any(row => row.Connected);
        public bool IsConnected(string chatId) => false;
        public bool IsScopeConnected(string scope) => rows.Any(row => row.Scope == scope && row.Connected);
        public bool IsConfigured(string scope) => rows.Any(row => row.Scope == scope && row.Configured);
    }

    private static MessengerAccountState Messenger(bool connected, bool saved, bool enabled = true, MessengerEncryption encrypted = MessengerEncryption.Ready) =>
        new(connected, saved, enabled, encrypted);

    private static int asked;
    private static Func<string?> Named(string? name) => () => { asked++; return name; };

    private static ChatAccount Original(string network, string name) => new("google:self", network, name, "", "", "");
    private static ChatAccount Added(string network, string key, string name) => new($"x:account:{key}:self", network, name, "", "", "");

    // Each added account's health by its id, as the server's state would answer; any other is not set up.
    private static Func<string, AccountHealth> Healths(params (ChatAccount Account, AccountHealth Health)[] known) =>
        id => known.FirstOrDefault(entry => entry.Account.Id == id).Health ?? AccountHealth.NotSetUp;

    private static void Rows(IReadOnlyList<ConnectionRow> rows, params string[] expected)
    {
        cases++;
        var actual = rows.Select(row => $"{row.Identity}|{row.Word}|{(row.NeedsAttention ? "!" : "-")}|{row.Key}").ToArray();
        if (!actual.SequenceEqual(expected))
            throw new Exception($"Connections rows: expected [{string.Join("; ", expected)}], got [{string.Join("; ", actual)}]");
        foreach (var row in rows)
        {
            // Attention follows the state: every row not connected asks for it, except the No account row, whatever an
            // account is called.
            Check(row.NeedsAttention == (row != ConnectionRows.NoAccount && row.State != ServiceState.Connected));
            Check(row.IsAccount ? row.State != ServiceState.NotConnected : row == ConnectionRows.NoAccount);
        }
    }

    private static void Encrypted(MessengerAccountState state, bool pill, string word, bool? healthy, string description, bool section, bool askAgain)
    {
        cases++;
        var card = ConnectionRows.MessengerEncrypted(state, MessengerEncryptedStatus.Card);
        if (card != new MessengerEncryptedCard(pill, word, healthy, description, section, askAgain))
            throw new Exception($"Messenger encryption for {state}: got {card}");
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Connections rows assertion failed at ConnectionRowChecks.cs:{line}");
    }
}
