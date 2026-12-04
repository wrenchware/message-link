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
        return Task.CompletedTask;
    }

    // (link, paired, identity, loaded) -> rows. Not paired is No account even when a name is known; paired and not
    // connected says why, amber, in the words of the server's page and the phone link status. With an added account the original row stays only while the phone is paired, so a
    // connected copy that isn't paired lists the added ones alone.
    private static void GoogleMessages()
    {
        Rows(ConnectionRows.GoogleMessages(Away, false, Named(null), []), "No account|Not connected|-|");
        Rows(ConnectionRows.GoogleMessages(Away, false, Named("Ann"), []), "No account|Not connected|-|");
        Rows(ConnectionRows.GoogleMessages(Away, true, Named(null), []), "Paired phone|Phone unavailable|!|");
        Rows(ConnectionRows.GoogleMessages(Away, true, Named("+1 555-0100"), []), "+1 555-0100|Phone unavailable|!|");
        Rows(ConnectionRows.GoogleMessages(Up, true, Named(null), []), "Paired phone|Connected|-|");
        Rows(ConnectionRows.GoogleMessages(Up, true, Named("Ann"), []), "Ann|Connected|-|");
        Rows(ConnectionRows.GoogleMessages(Up, false, Named("Ann"), []), "Ann|Connected|-|");
        // The original slot's own loaded account, and another service's added one, add nothing.
        Rows(ConnectionRows.GoogleMessages(Up, true, Named("Ann"), [Original("Google Messages", "Ann"), Added("Messenger", KeyA, "Sal", "Connected")]), "Ann|Connected|-|");
        var work = Added("Google Messages", KeyA, "Work", "Connected");
        var spare = Added("Google Messages", KeyB, "Spare", "Disconnected");
        Rows(ConnectionRows.GoogleMessages(Away, false, Named(null), [work]), $"Work|Connected|-|{work.Id}");
        Rows(ConnectionRows.GoogleMessages(Away, true, Named(null), [work, spare]), "Paired phone|Phone unavailable|!|", $"Work|Connected|-|{work.Id}", $"Spare|Signed in|!|{spare.Id}");
        Rows(ConnectionRows.GoogleMessages(Up, false, Named("Ann"), [spare, work]), $"Spare|Signed in|!|{spare.Id}", $"Work|Connected|-|{work.Id}");
        Rows(ConnectionRows.GoogleMessages(Up, true, Named("Ann"), [work]), "Ann|Connected|-|", $"Work|Connected|-|{work.Id}");
        // The name is read off the loaded conversations, so a card with no account never asks for it.
        asked = 0;
        ConnectionRows.GoogleMessages(Away, false, Named("Ann"), []);
        Check(asked == 0);
        ConnectionRows.GoogleMessages(Away, true, Named("Ann"), []);
        Check(asked == 1);
        Check(!ConnectionRows.GoogleStatusLineShown(Away, false) && ConnectionRows.GoogleStatusLineShown(Away, true)
            && !ConnectionRows.GoogleStatusLineShown(Up, true) && !ConnectionRows.GoogleStatusLineShown(Up, false));
        // Each way the link can be down, from the account's state, in the words the server's page and the phone link
        // status use.
        Rows(ConnectionRows.GoogleMessages(Link(), true, Named("Ann"), []), "Ann|Phone unavailable|!|");
        Rows(ConnectionRows.GoogleMessages(Link(settling: true), true, Named("Ann"), []), "Ann|Renewing Google sign-in…|!|");
        Rows(ConnectionRows.GoogleMessages(Link(expired: true, held: true), true, Named("Ann"), []), "Ann|Renewing Google sign-in…|!|");
        Rows(ConnectionRows.GoogleMessages(Link(expired: true), true, Named("Ann"), []), "Ann|Google sign-in needs renewing|!|");
        Rows(ConnectionRows.GoogleMessages(Link(lost: true), true, Named("Ann"), []), "Ann|Not paired|!|");
        // A pairing the phone removed is not called a paired phone.
        Rows(ConnectionRows.GoogleMessages(Link(lost: true), true, Named(null), []), "Phone|Not paired|!|");
        Rows(ConnectionRows.GoogleMessages(Link(lost: true, connected: true), true, Named("Ann"), []), "Ann|Not paired|!|");
        Rows(ConnectionRows.GoogleMessages(Link(expired: true, connected: true), true, Named("Ann"), []), "Ann|Connected|-|");
        Rows(ConnectionRows.GoogleMessages(GoogleLinks.Link(null, connected: false), true, Named("Ann"), []), "Ann|Phone unavailable|!|");
    }

    // mlink's Google row says the same, in its own lower case, glyph and ink.
    private static void GoogleInConsole()
    {
        string Drawn(GoogleLink link) => TopApp.State(
            new("Google Messages", GoogleLinkWords.ConsoleState(link), Word: GoogleLinkWords.ConsoleWord(link))) is var span ? span.Text + "|" + span.Tone : "";
        Check(Drawn(GoogleLink.Connected) == "● connected|Ok" && Drawn(GoogleLink.PhoneUnavailable) == "○ phone unavailable|Warn"
            && Drawn(GoogleLink.Renewing) == "○ renewing Google sign-in…|Warn" && Drawn(GoogleLink.SignInNeedsRenewing) == "○ Google sign-in needs renewing|Warn"
            && Drawn(GoogleLink.NotPaired) == "✗ not paired|Error");
        Check(new ConsoleProcessStatus("Messenger", ConsoleServiceState.SignInNeeded).Says == "sign-in needed"
            && TopApp.State(new("Messenger", ConsoleServiceState.SignInNeeded)).Text == "✗ sign in");
        cases++;
    }

    private const GoogleLink Up = GoogleLink.Connected, Away = GoogleLink.PhoneUnavailable;

    private static GoogleLink Link(bool lost = false, bool expired = false, bool held = false, bool settling = false, bool connected = false) =>
        new GoogleMessagesAccountState(lost, expired, held, settling, null, null, false).Link(connected);

    // (connected, saved, identity, loaded) -> rows. The original row stands while signed in or connected.
    private static void Messenger()
    {
        Rows(ConnectionRows.Messenger(Messenger(false, false), Named(null), []), "No account|Not connected|-|");
        Rows(ConnectionRows.Messenger(Messenger(false, false), Named("Sal"), []), "No account|Not connected|-|");
        Rows(ConnectionRows.Messenger(Messenger(false, true), Named(null), []), "Facebook account|Signed in|!|");
        Rows(ConnectionRows.Messenger(Messenger(false, true), Named("Sal"), []), "Sal|Signed in|!|");
        Rows(ConnectionRows.Messenger(Messenger(true, false), Named("Sal"), []), "Sal|Connected|-|");
        Rows(ConnectionRows.Messenger(Messenger(true, true), Named(null), []), "Facebook account|Connected|-|");
        var page = Added("Messenger", KeyA, "Page", "Connected");
        var other = Added("Messenger", KeyB, "Other", "Signed in");
        Rows(ConnectionRows.Messenger(Messenger(false, false), Named("Sal"), [page]), $"Page|Connected|-|{page.Id}");
        Rows(ConnectionRows.Messenger(Messenger(false, true), Named("Sal"), [page, other]), "Sal|Signed in|!|", $"Page|Connected|-|{page.Id}", $"Other|Signed in|!|{other.Id}");
        Rows(ConnectionRows.Messenger(Messenger(true, true), Named("Sal"), [Added("Instagram", KeyA, "Ig", "Connected"), Original("Messenger", "Sal")]), "Sal|Connected|-|");
        // Connected without a saved session still stands beside an added account.
        Rows(ConnectionRows.Messenger(Messenger(true, false), Named("Sal"), [page]), "Sal|Connected|-|", $"Page|Connected|-|{page.Id}");
        // An account that happens to be called No account is still an account: amber while not connected, kept beside
        // an added one.
        Rows(ConnectionRows.Messenger(Messenger(false, true), Named("No account"), [page]), "No account|Signed in|!|", $"Page|Connected|-|{page.Id}");
        var unnamed = Added("Messenger", KeyB, "No account", "Disconnected");
        Rows(ConnectionRows.Messenger(Messenger(false, false), Named(null), [unnamed]), $"No account|Signed in|!|{unnamed.Id}");
        asked = 0;
        ConnectionRows.Messenger(Messenger(false, false), Named("Sal"), [page]);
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

    // accounts -> one row each, in their order, keyed by the account; no account is No account. Voice has no original
    // slot, so loaded accounts add nothing.
    private static void GoogleVoice()
    {
        Rows(ConnectionRows.GoogleVoice([]), "No account|Not connected|-|");
        Rows(ConnectionRows.GoogleVoice([new(KeyA, "+1 555-0101", "connected", 4, true), new(KeyB, null, "signed_in", null, false)]),
            $"+1 555-0101|Connected|-|{KeyA}", $"Google Voice account|Signed in|!|{KeyB}");
        Rows(ConnectionRows.GoogleVoice([new(KeyA, null, "connected", null, true)]), $"Google Voice account|Connected|-|{KeyA}");
    }

    // (connected, saved, account name, loaded) -> rows; a blank name is Instagram account.
    private static void Instagram()
    {
        Rows(ConnectionRows.Instagram(new(false, false, "1", "ig.name"), []), "No account|Not connected|-|");
        Rows(ConnectionRows.Instagram(new(false, true, null, "  "), []), "Instagram account|Signed in|!|");
        Rows(ConnectionRows.Instagram(new(false, true, null, "ig.name"), []), "ig.name|Signed in|!|");
        Rows(ConnectionRows.Instagram(new(true, false, "1", "ig.name"), []), "ig.name|Connected|-|");
        Rows(ConnectionRows.Instagram(new(true, true, null, null), []), "Instagram account|Connected|-|");
        var shop = Added("Instagram", KeyA, "shop", "Connected");
        var art = Added("Instagram", KeyB, "art", "Signed in");
        Rows(ConnectionRows.Instagram(new(false, false, null, "ig.name"), [shop]), $"shop|Connected|-|{shop.Id}");
        Rows(ConnectionRows.Instagram(new(true, true, null, "ig.name"), [shop, art]), "ig.name|Connected|-|", $"shop|Connected|-|{shop.Id}", $"art|Signed in|!|{art.Id}");
        // Saved but not connected still stands beside an added account, and so does one called No account.
        Rows(ConnectionRows.Instagram(new(false, true, null, "ig.name"), [shop]), "ig.name|Signed in|!|", $"shop|Connected|-|{shop.Id}");
        Rows(ConnectionRows.Instagram(new(true, true, null, "No account"), [shop]), "No account|Connected|-|", $"shop|Connected|-|{shop.Id}");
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

    private static MessengerAccountState Messenger(bool connected, bool saved, bool enabled = true, MessengerEncryption encrypted = MessengerEncryption.Ready) =>
        new(connected, saved, enabled, encrypted);

    private static int asked;
    private static Func<string?> Named(string? name) => () => { asked++; return name; };

    private static ChatAccount Original(string network, string name) => new("google:self", network, name, "Connected", "", "");
    private static ChatAccount Added(string network, string key, string name, string status) => new($"x:account:{key}:self", network, name, status, "", "");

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
            Check(row.Word == ConnectionRows.Word(row.State) || GoogleWords.Contains(row.Word) || HermesWords.Contains(row.Word));
        }
    }

    private static readonly string[] HermesWords = ["Ready", "Can't reach Hermes", "Wrong API key", "Not found in Hermes", "Checking"];
    private static readonly string[] GoogleWords = [.. Enum.GetValues<GoogleLink>().Select(GoogleLinkWords.Word)];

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
