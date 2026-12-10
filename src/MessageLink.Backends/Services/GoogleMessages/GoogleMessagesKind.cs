using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

namespace MessageLink.App.Services.GoogleMessages;

/// <summary>A Google Messages account's parts: its backend, media, sign-in keeper, and an added account's own
/// archive.</summary>
internal sealed record GoogleAccountParts(GoogleMessagesBackend Backend, GoogleMediaBackend Media, GoogleSignInKeeper Keeper, MessageArchive? Archive = null);

/// <summary>
/// Google Messages as an account kind (<see cref="AccountKind"/>): a pairing with a phone, renewed by its own sign-in
/// keeper. Its feed waits on the server's Google gate and then for its own pairing, since let go it connects that
/// pairing by itself. Its steps take no lifecycle lock and its restore logs nobody in at Meta, so the ledger doesn't
/// count it. The first account's restore connects through the window's connect port under the keeper's mark; an added
/// one's finds its own pairing.
/// </summary>
internal sealed class GoogleMessagesKind(IStateProtector protector, IGoogleBrowser browser, IPrivateStateStore privateStore, MediaDiskCache mediaCache,
    GoogleMessagesBackend google, GoogleMediaBackend googleMedia, GoogleSignInKeeper keeper) : SlotAccountKind
{
    // Made once, whoever asks first: its lifecycle lock is the account's.
    private ProviderAccounts.Account? first;

    public override string Service => "google";
    public override ServiceTag Tag => ServiceTags.GoogleMessages;
    public override string SignInService => "google-messages";
    public override string? ProfileService => GoogleSignInProfile.MessagesService;

    public override ProviderAccounts.Account First =>
        LazyInitializer.EnsureInitialized(ref first, () => new ProviderAccounts.Account<GoogleAccountParts>(new(ProviderAccounts.FirstKey, Service), ProviderAccountSlot.Legacy, this, new(google, googleMedia, keeper)));

    public static GoogleAccountParts Of(ProviderAccounts.Account account) => account.Own<GoogleAccountParts>();

    public override ProviderAccounts.Account Make(ProviderAccounts.Registration row, ProviderAccountSlot slot)
    {
        var tokens = new GoogleSessionProfile(protector, slot);
        var archive = new MessageArchive(slot.PathFor("archive.db"), protector);
        var backend = new GoogleMessagesBackend(new GoogleArchive(archive), tokens, new PrivateState(privateStore, tokens), protector, slot);
        return new ProviderAccounts.Account<GoogleAccountParts>(row, slot, this,
            new(backend, new GoogleMediaBackend(backend, tokens, mediaCache), new GoogleSignInKeeper(backend, browser, tokens), archive));
    }

    public override bool SessionSavedAt(string root) => File.Exists(Path.Combine(root, "GoogleMessagesSpike", "session.protected"));

    public override void Attach(ProviderAccounts.Account account, Func<string?, CancellationToken, Task> validate, Func<bool>? mayStart, Action? changed)
    {
        var backend = Of(account).Backend;
        backend.ValidateAccount = validate;
        if (mayStart is not null) backend.Helper.MayStart = mayStart;
    }

    public override bool SessionSaved(ProviderAccounts.Account account) => Of(account).Backend.Files.SessionSaved;
    public override Task<string?> SavedIdentityAsync(ProviderAccounts.Account account) => Of(account).Backend.SavedIdentityAsync();
    // Google's older pairings never named an account, so they still pair again at the original slot, and an account is
    // added only once the first one's pairing names its own.
    public override AccountRefusal UntoldFirst => AccountRefusal.GoogleNoIdentity;
    public override bool RefusesUntoldFirstAtOpen => true;
    public override bool UntoldFirstKeepsSlot => false;

    public override IRealtimeFeed Feed(ProviderAccounts.Account account) => Of(account).Backend;
    public override IChatReader Reader(ProviderAccounts.Account account) => Of(account).Backend;
    public override bool FeedOnGoogleGate => true;
    public override Func<bool>? FeedRuns(ProviderAccounts.Account account, Func<bool> restored)
    {
        var files = Of(account).Backend.Files;
        return () => files.SessionSaved;
    }
    public override bool KeepsSignIn => true;

    public override Task<string> RestoreAsync(ProviderAccounts.Account account, AccountRestoreStep step)
    {
        var backend = Of(account).Backend;
        return step.Slot.RunAsync(async () =>
        {
            // A server that doesn't run Google Messages (its feed held for good) never connects a pairing.
            if (!step.Slot.KindRuns) return "not_run";
            if (!backend.Files.SessionSaved) return "not_saved";
            if (account.Slot.Key is not null)
            {
                await backend.DiscoverAsync(step.Stop).ConfigureAwait(false);
                return "discovered";
            }
            // The first account's connect is the window's Connect command's: its pairing found and its accounts listed
            // through the connect port, under the keeper's mark, so a renewal that ends meanwhile does not connect again
            // beside it.
            using var connecting = step.SignIn?.BeginConnect();
            var port = step.ConnectPort();
            await port.DiscoverAsync(step.Stop).ConfigureAwait(false);
            return $"accounts={(await port.GetAccountsAsync(step.Stop).ConfigureAwait(false)).Count}";
        });
    }

    public override AccountPorts SignInPorts(ProviderAccounts.Account account)
    {
        var parts = Of(account);
        return new(Google: new GoogleMessagesAccountPort(parts.Backend, parts.Media));
    }

    public override void SignedIn(ProviderAccounts.Account account) => Of(account).Keeper.SignedIn();
    public override Task StopAsync(ProviderAccounts.Account account) => Of(account).Backend.StopAsync();

    // As the first account's removal: the phone is asked to drop the server, and the pairing, its sign-in and the archive
    // go (GoogleMessagesBackend.RemoveAsync).
    public override async Task RemoveAsync(ProviderAccounts.Account account, Func<Task> close, CancellationToken token)
    {
        var backend = Of(account).Backend;
        try { await backend.RemoveAsync(token); }
        catch (BackendException) { /* a sign-in was open on it; the slot is fenced, and its session goes below */ }
        await close();
        if (File.Exists(backend.Files.SessionFile)) File.Delete(backend.Files.SessionFile);
    }

    public override ValueTask CloseAsync(ProviderAccounts.Account account)
    {
        var parts = Of(account);
        parts.Keeper.Dispose();
        parts.Backend.Dispose();
        return ValueTask.CompletedTask;
    }

    public override Task<IEnumerable<ChatAccount>> CatalogAsync(ProviderAccounts.Account account, CancellationToken token)
    {
        var g = Of(account).Backend;
        return Task.FromResult<IEnumerable<ChatAccount>>(g.Files.SessionSaved
            ? [new(g.Models.Account, "Google Messages", g.OwnNumber ?? "Google Messages account", g.CanReceive ? "Connected" : "Signed in", "", "direct")] : []);
    }

    public override string? OwnName(ProviderAccounts.Account account) => Of(account).Backend.OwnNumber;

    public override IDisposable HearCaughtUp(ProviderAccounts.Account account, Action<CaughtUpNotice> heard)
    {
        var backend = Of(account).Backend;
        Action<string, IReadOnlyList<string>> handler = (chat, ids) => heard(new(chat, ids, false));
        backend.CaughtUp += handler;
        return new Hearing(() => backend.CaughtUp -= handler);
    }

    // Google's invisible refresh is the account's keeper's, asked here.
    protected override (IHelperRestartTarget Target, Func<bool> SigningIn) RestartTarget(ProviderAccounts.Account account, bool signingIn)
    {
        var parts = Of(account);
        return (parts.Backend.Helper, () => parts.Keeper.Recovering);
    }
}
