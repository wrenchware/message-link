using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services.Messenger;

/// <summary>
/// Messenger as an account kind (<see cref="AccountKind"/>): a saved session its restore logs in again, so the restore
/// ledger counts it, under the account's lifecycle lock, which its sign-in and a helper restart take too. The first
/// account and an added one differ only in their slot.
/// </summary>
internal sealed class MessengerKind(IStateProtector protector, MessengerBackend messenger) : SlotAccountKind
{
    // Made once, whoever asks first: its lifecycle lock is the account's.
    private ProviderAccounts.Account? first;

    public override string Service => "messenger";
    public override ServiceTag Tag => ServiceTags.Messenger;
    public override string SignInService => "messenger";

    public override ProviderAccounts.Account First =>
        LazyInitializer.EnsureInitialized(ref first, () => new ProviderAccounts.Account<MessengerBackend>(new(ProviderAccounts.FirstKey, Service), ProviderAccountSlot.Legacy, this, messenger));

    public static MessengerBackend Of(ProviderAccounts.Account account) => account.Own<MessengerBackend>();

    public override ProviderAccounts.Account Make(ProviderAccounts.Registration row, ProviderAccountSlot slot) =>
        new ProviderAccounts.Account<MessengerBackend>(row, slot, this, new(protector, slot));

    public override bool SessionSavedAt(string root) => File.Exists(Path.Combine(root, "Messenger", "session.protected"));

    public override void Attach(ProviderAccounts.Account account, Func<string?, CancellationToken, Task> validate, Func<bool>? mayStart, Action? changed)
    {
        var backend = Of(account);
        backend.ValidateAccount = validate;
        if (mayStart is not null) backend.Helper.MayStart = mayStart;
        if (changed is not null) backend.ChatsChanged += (_, _) => changed();
    }

    public override bool SessionSaved(ProviderAccounts.Account account) => Of(account).SessionSaved;
    public override Task<string?> SavedIdentityAsync(ProviderAccounts.Account account) => Of(account).SavedIdentityAsync();
    public override AccountRefusal UntoldFirst => AccountRefusal.ReconnectFirst;

    public override IRealtimeFeed Feed(ProviderAccounts.Account account) => Of(account);
    public override IChatReader Reader(ProviderAccounts.Account account) => Of(account);
    public override SemaphoreSlim? Lock(ProviderAccounts.Account account) => account.Lifecycle;
    public override bool CountsTowardLedger(ProviderAccounts.Account account) => Of(account).SessionSaved;

    public override Task<string> RestoreAsync(ProviderAccounts.Account account, AccountRestoreStep step)
    {
        var port = new MessengerAccount(Of(account));
        return RestoreUnderLockAsync(account, step, () => port.State is { Saved: true, Connected: false }, () => port.RestoreAsync(step.Stopped));
    }

    public override AccountPorts SignInPorts(ProviderAccounts.Account account) => new(Messenger: new MessengerAccount(Of(account)));
    public override void EndLaunch(ProviderAccounts.Account account) => Of(account).Helper.Recovery.EndLaunch();
    public override Task StopAsync(ProviderAccounts.Account account) => Of(account).ShutdownAsync();

    public override async Task RemoveAsync(ProviderAccounts.Account account, Func<Task> close, CancellationToken token)
    {
        await Of(account).SignOutAsync();
        await close();
    }

    public override ValueTask CloseAsync(ProviderAccounts.Account account) => Of(account).DisposeAsync();

    public override Task<IEnumerable<ChatAccount>> CatalogAsync(ProviderAccounts.Account account, CancellationToken token)
    {
        var m = Of(account);
        return Task.FromResult<IEnumerable<ChatAccount>>(m.SessionSaved
            ? [new(m.Models.Account, "Messenger", m.OwnName ?? ConnectionRows.FallbackName("Messenger"), m.IsConnected ? "Connected" : "Signed in", "", "messenger")] : []);
    }

    public override string? OwnName(ProviderAccounts.Account account) => Of(account).OwnName;

    // Messenger delivers its messages as it connects and announces them, so its notice says so.
    public override IDisposable HearCaughtUp(ProviderAccounts.Account account, Action<CaughtUpNotice> heard)
    {
        var backend = Of(account);
        Action<string, IReadOnlyList<string>> handler = (chat, ids) => heard(new(chat, ids, true));
        backend.CaughtUp += handler;
        return new Hearing(() => backend.CaughtUp -= handler);
    }

    // A sign-in the client says it runs (Messenger's Connect) refuses it as the backend's own state does.
    protected override (IHelperRestartTarget Target, Func<bool> SigningIn) RestartTarget(ProviderAccounts.Account account, bool signingIn) =>
        (Of(account).Helper, () => signingIn);
}
