using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

namespace MessageLink.App.Services.Instagram;

/// <summary>
/// Instagram as an account kind (<see cref="AccountKind"/>): as Messenger, a saved session its restore logs in again
/// under the account's lifecycle lock, which the restore ledger counts. Its feed also waits until the start's restore has
/// no step left for the account, since the feed starts the inbox poll, which reads Instagram. Each account's session is
/// saved in its own slot, the first account's too.
/// </summary>
internal sealed class InstagramKind(IStateProtector protector, IAppPresence presence, InstagramBackend instagram) : SlotAccountKind
{
    // Made once, whoever asks first: its lifecycle lock is the account's.
    private ProviderAccounts.Account? first;

    public override string Service => "instagram";
    public override ServiceTag Tag => ServiceTags.Instagram;
    public override string SignInService => "instagram";

    public override ProviderAccounts.Account First =>
        LazyInitializer.EnsureInitialized(ref first, () => new ProviderAccounts.Account<InstagramBackend>(new(ProviderAccounts.FirstKey, Service), ProviderAccountSlot.Legacy, this, instagram));

    public static InstagramBackend Of(ProviderAccounts.Account account) => account.Own<InstagramBackend>();

    public override ProviderAccounts.Account Make(ProviderAccounts.Registration row, ProviderAccountSlot slot) =>
        new ProviderAccounts.Account<InstagramBackend>(row, slot, this, new(protector, presence, accountSlot: slot));

    public override bool SessionSavedAt(string root) => InstagramSessionStore.Exists(Path.Combine(root, "Instagram"));

    public override void Attach(ProviderAccounts.Account account, Func<string?, CancellationToken, Task> validate, Func<bool>? mayStart, Action? changed)
    {
        var backend = Of(account);
        backend.ValidateAccount = validate;
        if (mayStart is not null) backend.Helper.MayStart = mayStart;
        if (changed is not null) backend.ChatsChanged += (_, _) => changed();
    }

    public override bool SessionSaved(ProviderAccounts.Account account) => Of(account).HasSavedSession;
    public override Task<string?> SavedIdentityAsync(ProviderAccounts.Account account) => Of(account).SavedIdentityAsync();
    public override AccountRefusal UntoldFirst => AccountRefusal.ReconnectFirst;

    public override IRealtimeFeed Feed(ProviderAccounts.Account account) => Of(account);
    public override IChatReader Reader(ProviderAccounts.Account account) => Of(account);
    public override Func<bool>? FeedRuns(ProviderAccounts.Account account, Func<bool> restored) => restored;
    public override SemaphoreSlim? Lock(ProviderAccounts.Account account) => account.Lifecycle;
    public override bool CountsTowardLedger(ProviderAccounts.Account account) => Of(account).HasSavedSession;

    // Saved in the account's own slot, the first account's too: the port's state reads only the default place
    // (InstagramBackend.AnySavedSession).
    public override Task<string> RestoreAsync(ProviderAccounts.Account account, AccountRestoreStep step)
    {
        var backend = Of(account);
        var port = new InstagramAccountLifecycle(backend);
        return RestoreUnderLockAsync(account, step, () => backend.HasSavedSession && !backend.IsConnected, () => port.RestoreAsync(step.Stopped));
    }

    public override AccountPorts SignInPorts(ProviderAccounts.Account account) => new(Instagram: new InstagramAccountLifecycle(Of(account)));
    public override void EndLaunch(ProviderAccounts.Account account) => Of(account).Helper.Recovery.EndLaunch();
    public override Task StopAsync(ProviderAccounts.Account account) => Of(account).CloseAsync();

    public override async Task RemoveAsync(ProviderAccounts.Account account, Func<Task> close, CancellationToken token)
    {
        await Of(account).SignOutAsync();
        await close();
    }

    public override ValueTask CloseAsync(ProviderAccounts.Account account) => Of(account).DisposeAsync();

    public override async Task<IEnumerable<ChatAccount>> CatalogAsync(ProviderAccounts.Account account, CancellationToken token)
    {
        var i = Of(account);
        if (!i.HasSavedSession) return [];
        return (await i.GetAccountsAsync(token)).Select(entry => entry with { DisplayName = i.AccountName ?? ConnectionRows.FallbackName("Instagram") }).ToArray();
    }

    public override string? OwnName(ProviderAccounts.Account account) => Of(account).AccountName;

    // A page read that no event follows.
    public override IDisposable HearCaughtUp(ProviderAccounts.Account account, Action<CaughtUpNotice> heard)
    {
        var backend = Of(account);
        Action<string, IReadOnlyList<string>> handler = (chat, ids) => heard(new(chat, ids, false));
        backend.CaughtUp += handler;
        return new Hearing(() => backend.CaughtUp -= handler);
    }

    // A sign-in the client says it runs (Instagram's Connect) refuses it as the backend's own state does.
    protected override (IHelperRestartTarget Target, Func<bool> SigningIn) RestartTarget(ProviderAccounts.Account account, bool signingIn) =>
        (Of(account).Helper, () => signingIn);
}
