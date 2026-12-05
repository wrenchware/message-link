using Microsoft.Extensions.DependencyInjection;
using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;

/// <summary>
/// What a host says of itself on its page (<c>host.status</c>), and where Messenger's device goes when that account is
/// removed. Everything else about administering a server is <see cref="ServerAdmin"/>'s.
/// </summary>
/// <param name="Started">When the server started.</param>
/// <param name="Channel">Where the server came from: <c>windows</c> on a PC, the image's channel on Linux.</param>
/// <param name="ChromeSandbox">The latest reading of the server's Chrome (<see cref="ChromeSandboxWords"/>), or null
/// when it runs none.</param>
/// <param name="Revision">The image's revision, when the image says it.</param>
/// <param name="Built">When the image was built, when it says it.</param>
/// <param name="SetAside">Null keeps Messenger's device where it is, so a later sign-in reuses it (the PC); otherwise it
/// is moved out of the live root (the Linux image).</param>
internal sealed record ServerAdminHost(DateTimeOffset Started, string? Channel, Func<string?>? ChromeSandbox = null, string? Revision = null,
    DateTimeOffset? Built = null, MessengerSetAside? SetAside = null)
{
    /// <summary>The PC's server, which names itself by <c>windows</c> and keeps Messenger's device in place.</summary>
    public static ServerAdminHost Windows(DateTimeOffset started) => new(started, "windows");
}

/// <summary>
/// Where a removed Messenger account's device goes on a server that sets it aside: the helper's <c>accounts/&lt;key&gt;</c>
/// folder moves whole into <c>set-aside/</c> beside it. The device keys and history in it are never deleted here, and
/// once out of the live root no later sign-in on the server can run the same device as a PC that may hold it.
/// </summary>
/// <param name="Key">The helper's key for the Messenger account saved here (its <c>accounts/</c> folder name), from its
/// saved session, or null when none is known. Read before a sign-out deletes what it is read from.</param>
/// <param name="KeysRoot">The helper's private root (<c>&lt;keys&gt;/Messenger</c> on Linux).</param>
/// <param name="Time">What names the set-aside folder.</param>
/// <param name="EncryptedFlag">Messenger's <c>encrypted.on</c> beside its session, which goes with the device.</param>
internal sealed record MessengerSetAside(Func<Task<string?>> Key, string KeysRoot, TimeProvider Time, string? EncryptedFlag = null);

/// <summary>
/// A server's administration (protocol 20), the same on the PC and the Linux image: what the server is, the accounts it
/// holds, and removing one of them. A host gives only its own words and where Messenger's device goes
/// (<see cref="ServerAdminHost"/>).
/// <para>
/// Removing an account removes the server's copy and nothing else. It is that account's sign-out on the server: its
/// sign-in and the conversations it kept go, nothing is sent to the service, and the account itself, the phone and every
/// other device signed in to it are untouched. Google Messages is unpaired: the phone is asked to drop the server when it
/// is connected, and the pairing is forgotten either way (GoogleMessagesBackend.RemoveAsync). Messenger's device is kept
/// in place or set aside, as the host says. The originals of saved messages' photos stay: saved messages are every
/// device's. Messenger and Instagram are removed under the provider's lifecycle lock, shared with the start's restore,
/// so a restore cannot sign in the account being removed. Logged as fixed words only.
/// </para>
/// </summary>
internal sealed class ServerAdmin(ServerAdmin.Parts parts) : IServerAdmin
{
    /// <param name="App">The application version the server was built from.</param>
    /// <param name="GooglePaired">Whether Google Messages has a pairing saved here.</param>
    /// <param name="LoginGate">The provider's lifecycle lock, shared with the start's restore.</param>
    /// <param name="GoogleNumber">The paired phone's number, once a conversation has loaded.</param>
    /// <param name="MessengerName">The Facebook account's name, once a conversation has loaded.</param>
    /// <param name="GoogleRemove">Unpairs Google Messages, or null where it is not offered.</param>
    internal sealed record Parts(string App, ServerAdminHost Host, IMessengerAccount Messenger, IInstagramAccount Instagram, IGoogleVoiceAccounts Voice,
        bool VoiceRuns, bool GoogleRuns, Func<bool> GooglePaired, Func<string, SemaphoreSlim> LoginGate, Func<string, AccountHealth> Health, Action<string> Log,
        Func<string?>? GoogleNumber = null, Func<string?>? MessengerName = null, Func<CancellationToken, Task<string>>? GoogleRemove = null,
        Func<string, Task<string?>>? VoiceSavedNumber = null);

    /// <summary>The administration over a composed server's backends, Google and Voice only where the server runs
    /// them.</summary>
    internal static ServerAdmin Over(ServerBackends backends, ServerAdminHost host, ServerFeeds feeds, Action<string> log) =>
        new(new Parts(backends.Version, host, backends.Services.GetRequiredService<IMessengerAccount>(),
            backends.Unavailable?.Instagram ?? backends.Services.GetRequiredService<IInstagramAccount>(), backends.Unavailable?.Voice ?? backends.VoicePort,
            feeds.Voice, feeds.Google, () => MessageLink.App.Services.GoogleMessages.GoogleSessionProfile.HasSavedSession, backends.LoginGate, backends.Health, log,
            () => backends.Google.OwnNumber, () => backends.Messenger.OwnName, backends.Google.RemoveAsync, feeds.Voice ? backends.Voice.SavedNumberAsync : null));

    /// <summary>
    /// Told of an account removed here, as a client's sign-out tells the server (<c>ProtocolServices.AccountEnded</c>:
    /// <c>messenger</c>, <c>instagram</c>, or <c>google-reset</c>), so what the server keeps of it goes too: the whole
    /// history's copies of its conversations. A Voice number's sign-out forgets its own.
    /// </summary>
    public Action<string, string?>? Ended { get; set; }

    public Task<ServerStatus> StatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ServerStatus(parts.App, ProtocolVersion.Current, ProtocolVersion.Supported, parts.Host.Started, parts.Host.ChromeSandbox?.Invoke(),
            parts.Host.Channel, parts.Host.Revision, parts.Host.Built));

    // Every account by its health (ServerAccountList); Google and Voice only where the server runs them.
    public Task<IReadOnlyList<ServerAccount>> AccountsAsync(CancellationToken cancellationToken = default) =>
        new ServerAccountList(parts.Health, parts.GoogleRuns, GoogleRemovable: parts.GoogleRemove is not null, parts.VoiceRuns ? parts.Voice : null,
            parts.GoogleNumber, parts.MessengerName, () => parts.Instagram.State.AccountName, parts.VoiceSavedNumber).RowsAsync();

    public async Task<AccountRemoved> RemoveAccountAsync(string provider, string? key, CancellationToken cancellationToken = default)
    {
        switch (provider)
        {
            case ServerAccountProviders.GoogleMessages:
                return Told(await RemoveGoogleAsync(cancellationToken).ConfigureAwait(false), "google-reset");
            case ServerAccountProviders.GoogleVoice:
                // What the server kept of the number goes with the sign-out, only when the number is gone: a sign-in of
                // it again meanwhile keeps its own.
                return await RemoveVoiceAsync(key).ConfigureAwait(false);
            case ServerAccountProviders.Messenger:
                return Told(await UnderLoginGateAsync(provider, RemoveMessengerAsync, cancellationToken).ConfigureAwait(false), "messenger");
            case ServerAccountProviders.Instagram:
                return Told(await UnderLoginGateAsync(provider, RemoveInstagramAsync, cancellationToken).ConfigureAwait(false), "instagram");
            default:
                parts.Log("server account remove refused reason=unknown");
                throw new InvalidOperationException(AccountRemoveWords.Unknown);
        }
    }

    // The server is told after the lifecycle lock is let go.
    private AccountRemoved Told(AccountRemoved removed, string account)
    {
        if (removed.Removed)
        {
            try { Ended?.Invoke(account, null); }
            catch (Exception) { /* a hook that fails must not undo the removal */ }
        }
        return removed;
    }

    // The phone is asked to drop the server when it can be; the pairing is forgotten either way
    // (GoogleMessagesBackend.RemoveAsync).
    private async Task<AccountRemoved> RemoveGoogleAsync(CancellationToken cancellationToken)
    {
        if (!parts.GoogleRuns || parts.GoogleRemove is not { } remove)
        {
            parts.Log("server account remove refused provider=google-messages reason=not_offered");
            throw new InvalidOperationException(AccountRemoveWords.NotOffered);
        }
        if (!parts.GooglePaired()) { parts.Log("server account remove provider=google-messages outcome=none"); return new(false); }
        var phone = await remove(cancellationToken).ConfigureAwait(false);
        parts.Log($"server account remove provider=google-messages outcome=removed phone={phone}");
        return new(true);
    }

    private async Task<AccountRemoved> RemoveVoiceAsync(string? key)
    {
        // A number is named by its key: a removal without one, or where Voice doesn't run, is not guessed at.
        if (!parts.VoiceRuns || string.IsNullOrEmpty(key))
        {
            parts.Log("server account remove refused provider=google-voice reason=unknown");
            throw new InvalidOperationException(AccountRemoveWords.Unknown);
        }
        // A saved number that never came back at the start is signed out as a listed one is.
        if (!parts.Voice.KnownAccountKeys.Contains(key, StringComparer.Ordinal))
        {
            parts.Log("server account remove provider=google-voice outcome=none");
            return new(false);
        }
        var gone = await parts.Voice.SignOutGoneAsync(key).ConfigureAwait(false);
        parts.Log("server account remove provider=google-voice outcome=removed" + (gone ? "" : " kept=signed_in_again"));
        return new(true);
    }

    // The start's restore takes this same provider lock: whichever comes second finds the account already connected, or
    // gone. Messenger's key read, sign-out and set-aside therefore concern one identity.
    private async Task<AccountRemoved> UnderLoginGateAsync(string provider, Func<Task<AccountRemoved>> remove, CancellationToken cancellationToken)
    {
        var gate = parts.LoginGate(provider);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await remove().ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    private async Task<AccountRemoved> RemoveInstagramAsync()
    {
        if (parts.Instagram.State is { Saved: false, Connected: false }) { parts.Log("server account remove provider=instagram outcome=none"); return new(false); }
        await parts.Instagram.SignOutAsync().ConfigureAwait(false);
        parts.Log("server account remove provider=instagram outcome=removed");
        return new(true);
    }

    // Where the device is set aside, a device left behind by a sign-out is still this account's to remove.
    private async Task<AccountRemoved> RemoveMessengerAsync()
    {
        var aside = parts.Host.SetAside;
        var key = aside is null ? null : await aside.Key().ConfigureAwait(false);
        var device = aside is null || key is null ? null : Path.Combine(aside.KeysRoot, "accounts", key);
        if (parts.Messenger.State is { Saved: false, Connected: false } && (device is null || !Directory.Exists(device)))
        {
            parts.Log("server account remove provider=messenger outcome=none");
            return new(false);
        }
        await parts.Messenger.SignOutAsync().ConfigureAwait(false);
        parts.Log("server account remove provider=messenger outcome=removed" + (aside is null ? "" : $" device={SetAside(aside, device, key)}"));
        return new(true);
    }

    // The device's folder out of the live root, kept: set_aside, none (nothing there, or no key known) or failed (the
    // sign-out stands; a later sign-in here would reuse the device). Its encryption flag goes into the folder first:
    // left behind, it says encryption is on for a server signed out of Messenger, and a later sign-in there begins with
    // a reconnect to a device that is not there.
    private static string SetAside(MessengerSetAside aside, string? device, string? key)
    {
        if (device is null || key is null || !Directory.Exists(device)) return "none";
        try
        {
            if (aside.EncryptedFlag is { } flag && File.Exists(flag)) File.Move(flag, Path.Combine(device, Path.GetFileName(flag)), overwrite: true);
            var folder = Path.Combine(aside.KeysRoot, "set-aside");
            Directory.CreateDirectory(folder);
            Directory.Move(device, Path.Combine(folder, $"{key}-removed-{aside.Time.GetUtcNow().ToUnixTimeMilliseconds()}"));
            return "set_aside";
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { return "failed"; }
    }
}
