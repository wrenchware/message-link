using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>
/// How a Settings row stands, for its dot: connected, an account down for any reason (its word says which), or no account.
/// </summary>
public enum ServiceState { Connected, Down, NotConnected }

/// <summary>
/// One row of a Settings → Connections card: who the account is, and how it stands at the row's right, in plain words when all is well and amber with a dot
/// when it needs a look, as Windows' own Settings shows a Bluetooth device. <paramref name="Key"/> tells two accounts with the same name
/// apart. A service with no account has the one <see cref="ConnectionRows.NoAccount"/> row, which is not an account.
/// </summary>
public sealed record ConnectionRow(string Identity, ServiceState State, string Word, bool IsAccount, string? Key = null)
{
    /// <summary>A service with no account has nothing wrong with it, so only an account that isn't connected asks for attention.</summary>
    public bool NeedsAttention => IsAccount && State != ServiceState.Connected;
}

/// <summary>
/// Messenger's encrypted conversations as its card shows them: the pill (shown while they are turned on, its word and colour), the line under it, whether the
/// section is there at all, and whether to ask the server again for the encrypted connection's state.
/// </summary>
public sealed record MessengerEncryptedCard(bool PillShown, string Word, bool? Healthy, string Description, bool SectionShown, bool AskAgain);

/// <summary>
/// Settings → Connections: each service's account rows from each account's health as the server's state says it (<see cref="IProviderConnectionState.Health"/>),
/// in the words the server's page uses (<see cref="HealthWords"/>), so five cards cannot drift into five. The window draws what this returns: a brush for the
/// state, the caution brush for a row that needs attention, and the words.
/// </summary>
/// <remarks>
/// A service's original account (its unslotted one, which Google Messages, Messenger and Instagram each have) is its first scope's; accounts added beside it
/// (<see cref="AccountNamespace"/> keys) are the loaded accounts of its network with their own scopes' health, in the order they were loaded. With an added
/// account, the original row stays only while that account is set up, so a card never says No account above an account it lists.
/// </remarks>
public static class ConnectionRows
{
    /// <summary>The generic noun for an account whose name is not known yet, and the row for a service with no account at all.</summary>
    public const string NoAccountWord = "No account";

    /// <summary>The Settings line while encrypted conversations are off: a saved session from before a new sign-in turned them on by itself, or a sign-in where
    /// that did not work. A new sign-in on the server's page is what turns them on.</summary>
    public const string MessengerEncryptedOff = "Encrypted conversations aren't on. Sign in to Messenger again on the server's page.";

    public static ConnectionRow NoAccount { get; } = new(NoAccountWord, ServiceState.NotConnected, "Not connected", IsAccount: false);

    /// <summary>The name a Messenger or Instagram account's row has until its own name is known, the first account's and
    /// an added one's alike (the server's catalog names an added one by it).</summary>
    public static string FallbackName(string network) => network + " account";

    /// <summary>
    /// Google Messages is paired with a phone, not signed in to an account, so its amber state says why the link to the phone is down, in the words the
    /// server's page and a conversation's phone link status use (<see cref="GoogleLinkWords"/>); a pairing the phone removed is no longer a paired phone. The
    /// row's label is also what a screen reader announces, so the two stay in step. <paramref name="identity"/> (here and for Messenger) reads the loaded
    /// conversations, so it is asked only for a row that names an account.
    /// </summary>
    public static IReadOnlyList<ConnectionRow> GoogleMessages(AccountHealth health, Func<string?> identity, IEnumerable<ChatAccount> loaded, Func<string, AccountHealth> healthOf) =>
        WithAdded(Row(health, HealthWords.GoogleMessages, () => identity() ?? (health.Google == GoogleLink.NotPaired ? "Phone" : "Paired phone")), HealthWords.GoogleMessages, loaded, healthOf);

    /// <summary>The line at the foot of Google's card (the window's last connect's word): a connected card says nothing beyond its row, one never paired has
    /// no connection to report on, and a connect that succeeded has nothing to add to a row that says why the link is down now.</summary>
    public static bool GoogleStatusLineShown(AccountHealth health, bool windowConnected) => health.IsDown && !windowConnected;

    public static IReadOnlyList<ConnectionRow> Messenger(AccountHealth health, Func<string?> identity, IEnumerable<ChatAccount> loaded, Func<string, AccountHealth> healthOf) =>
        WithAdded(Row(health, "Messenger", () => identity() ?? FallbackName("Messenger")), "Messenger", loaded, healthOf);

    /// <summary>
    /// On is not the same as working: the pill and the line under it follow what the helper last said about the encrypted connection, so a dropped one is not
    /// shown as On; a copy not connected reads it as unknown, which keeps the plain On. Encryption comes on by itself at sign-in, so a card that says
    /// On says nothing: it is still a connection of its own that can drop, so the section is there only when something is wrong. Nothing on
    /// the card turns it on; a new sign-in on the server's page does. <paramref name="card"/> is the encrypted connection's words for a state
    /// (MessengerEncryptedStatus.Card), given whether Messenger is signed in.
    /// </summary>
    public static MessengerEncryptedCard MessengerEncrypted(MessengerAccountState state,
        Func<MessengerEncryption, bool, (string Label, bool? Healthy, string Description)> card)
    {
        var signedIn = state.Connected || state.Saved;
        var (word, healthy, line) = card(state.Connected ? state.Encrypted : MessengerEncryption.Unknown, signedIn);
        var enabled = state.EncryptedEnabled;
        return new(enabled, word, healthy, enabled ? line : MessengerEncryptedOff, SectionShown: signedIn && (!enabled || healthy == false),
            AskAgain: enabled && state.Connected);
    }

    /// <summary>Each number is a row of its own, by its own scope's health; the card says nothing of its own about them.</summary>
    public static IReadOnlyList<ConnectionRow> GoogleVoice(IReadOnlyList<GoogleVoiceAccountState> accounts, Func<string, AccountHealth> healthOf) => accounts.Count == 0 ? [NoAccount]
        : [.. accounts.Select(account => Account(account.Number ?? "Google Voice account", healthOf(GoogleVoiceIds.Qualify(account.Key, "")), "Google Voice", account.Key))];

    /// <summary>
    /// Instagram is the one service that cannot be read off a conversation: it does not list the viewer among a thread's participants, so the helper reports
    /// the account from its own viewer record instead.
    /// </summary>
    public static IReadOnlyList<ConnectionRow> Instagram(AccountHealth health, InstagramAccountState state, IEnumerable<ChatAccount> loaded, Func<string, AccountHealth> healthOf) =>
        WithAdded(Row(health, "Instagram", () => string.IsNullOrWhiteSpace(state.AccountName) ? FallbackName("Instagram") : state.AccountName), "Instagram", loaded, healthOf);

    /// <summary>One row a profile, in the words <see cref="HermesThreads.StatusWord"/> gives its state.</summary>
    public static IReadOnlyList<ConnectionRow> Hermes(HermesAccountState state) => state.Agents.Count == 0 ? [NoAccount]
        : [.. state.Agents.Select(agent => new ConnectionRow(HermesThreads.Title(agent), agent.Status == "connected" ? ServiceState.Connected : ServiceState.Down,
            HermesThreads.StatusWord(agent.Status), IsAccount: true, agent.Name))];

    private static ConnectionRow Row(AccountHealth health, string network, Func<string> identity) =>
        health.State == AccountHealthState.NotSetUp ? NoAccount : Account(identity(), health, network);

    private static ConnectionRow Account(string identity, AccountHealth health, string network, string? key = null) =>
        new(identity, health.IsConnected ? ServiceState.Connected : ServiceState.Down, HealthWords.Word(health, network) ?? "Not connected", IsAccount: true, key);

    /// <summary>The accounts added beside a service's original one, among the loaded accounts of its network, in the order they were loaded;
    /// Connection health lists the same ones (<see cref="ConnectionHealthCards"/>).</summary>
    public static IReadOnlyList<ChatAccount> AddedOf(IEnumerable<ChatAccount> loaded, string network) =>
        [.. loaded.Where(account => account.Network == network && AccountNamespace.KeyOf(account.Id) is not null)];

    private static IReadOnlyList<ConnectionRow> WithAdded(ConnectionRow original, string network, IEnumerable<ChatAccount> loaded, Func<string, AccountHealth> healthOf)
    {
        var added = AddedOf(loaded, network);
        if (added.Count == 0) return [original];
        return [.. (original.IsAccount ? [original] : Array.Empty<ConnectionRow>()), .. added.Select(account => Account(account.DisplayName, healthOf(account.Id), network, account.Id))];
    }
}
