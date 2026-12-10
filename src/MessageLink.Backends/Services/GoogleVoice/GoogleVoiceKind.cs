using MessageLink.Core.Services;

namespace MessageLink.App.Services.GoogleVoice;

/// <summary>
/// Google Voice as an account kind (<see cref="AccountKind"/>): its numbers are no slots of the server's accounts, since
/// it adds them itself (<see cref="GoogleVoiceAccounts"/>), so it has no first account. Its restore renews each saved
/// number through its own helper, beside the first accounts' steps, takes no lifecycle lock and logs nobody in at Meta.
/// </summary>
internal sealed class GoogleVoiceKind(GoogleVoiceAccounts voice) : AccountKind
{
    /// <summary>The word Google Voice's restore is logged with.</summary>
    public const string LogWord = "gvoice";

    public override string Service => "voice";
    public override ServiceTag Tag => ServiceTags.GoogleVoice;
    public override string SignInService => "google-voice";
    public override string? ProfileService => GoogleSignInProfile.VoiceService;
    public override string Logged => LogWord;

    public GoogleVoiceAccounts Accounts => voice;

    // A sign-in the caller says it runs (adding a Voice account) refuses it as the account's own state does.
    public override (IHelperRestartTarget Target, Func<bool> SigningIn)? RestartTarget(ConnectionScope scope, ProviderAccounts accounts, bool signingIn) =>
        (voice.RestartTarget(scope.Account!), () => signingIn);

    // Every number at once: one after another, at up to three seconds each, a few numbers would outrun the bound by
    // themselves. Each finishes its protected cookie save before its close completes.
    public override IEnumerable<(string Name, Func<Task> Stop)> Stops(ProviderAccounts accounts) =>
    [
        ("voice", async () =>
        {
            await Task.WhenAll(voice.Accounts.Select(account => account.DisposeAsync().AsTask()));
            await voice.DisposeAsync();
        }),
    ];

    /// <summary>The kind's step of the start's restore: each saved number through its own helper, a stale sign-in first
    /// renewed from its own browser profile; the outcome is how many failed.</summary>
    public override async Task<string> RestoreAsync(IAccountRestoreSlot slot, CancellationToken stop) =>
        $"failed={(await slot.RunAsync(() => voice.RestoreAsync(stop)).ConfigureAwait(false)).Count}";
}
