#if DEBUG
using MessageLink.App.Services.Move;
using MessageLink.App.Services.Tailnet;
using MessageLink.Protocol;

namespace MessageLink.App.Services;

/// <summary>
/// --shell-preview (tools\Run-DevBuild.ps1 -Preview): the server's screen with sample data and no server, so its look can be checked on a copy with nothing real in
/// it. Asking to join shows a code and is approved after a few seconds; nothing is saved, sent or opened, and Tailscale draws signed out. <paramref name="state"/>
/// (-ServerState connected or lost) draws this PC as a client of a server, which a preview otherwise never is. Debug builds only, so a release never takes this
/// path; what it doesn't replace is this PC's own (<see cref="LiveServerPlace"/>).
/// </summary>
internal sealed class PreviewServerPlace(string? state, ServerPlaceHooks hooks) : LiveServerPlace(hooks)
{
    public const string Server = "server.lan:8787", ShownCode = "K7P-4QX", FinishCode = "M4R-9TE";

    private bool anywhereHidden;

    /// <summary>Where the sample stands: not set up until a join is approved, and again once forgotten.</summary>
    public ServerPage Page { get; private set; } = ServerPage.NotSetUp;

    /// <summary>How long the server's owner takes to approve the sample's request to join.</summary>
    public TimeSpan ApprovalWait { get; init; } = TimeSpan.FromSeconds(8);

    private ServerView View => state is not null
        ? new(ServerPage.Joined, Server, false)
        : new(Page, Page == ServerPage.NotSetUp ? null : Server, false);

    public override Task<ServerReading> ReadAsync() => Task.FromResult(new ServerReading(View, null));

    public override ServerConnectionState? Connection => state is { } drawn
        ? drawn == "connected" ? ServerConnectionState.ConnectedAt(ProtocolVersion.Current) : ServerConnectionState.WaitingToRetry : base.Connection;
    public override string? Route => null;

    public override bool TailnetAllowed => true;
    public override NodeReading? Node => null;
    public override bool HasTailnetIdentity => false;

    // Hide lasts the run, so the preview never writes the real preferences.
    public override bool AnywhereHidden => anywhereHidden;
    public override void HideAnywhere() => anywhereHidden = true;

    // Any code that reads the same as the sample's finish code is taken.
    public override async Task<JoinResult> JoinAsync(string address, Action<string> showCode, Func<bool, CancellationToken, Task<string?>> finishCode, TailnetRoute? tailnet,
        CancellationToken cancellationToken)
    {
        showCode(ShownCode);
        try
        {
            await Task.Delay(ApprovalWait, cancellationToken);
            for (var again = false; ; again = true)
            {
                var typed = await finishCode(again, cancellationToken);
                if (typed is null) return new JoinResult(JoinOutcome.FinishMismatch);
                if (string.Concat(typed.Where(char.IsAsciiLetterOrDigit)).Equals(FinishCode.Replace("-", ""), StringComparison.OrdinalIgnoreCase)) break;
            }
        }
        catch (OperationCanceledException) { return new JoinResult(JoinOutcome.Cancelled); }
        Page = ServerPage.Connected;
        return new JoinResult(JoinOutcome.Connected);
    }

    public override Task<AddressOutcome> ChangeAddressAsync(string typed) => Task.FromResult(AddressOutcome.Changed);

    public override Task<ConnectResult> PairAgainAsync(string typed, CancellationToken cancellationToken,
        Func<string, string, string, CancellationToken, Task<ConnectResult>> connect) => Task.FromResult(new ConnectResult(ConnectOutcome.Connected));

    public override void Forget() => Page = ServerPage.NotSetUp;

    public override void OpenServerPage() { }
    public override void Restart() { }
    public override void OpenJoinPage(Uri page) { }
    public override void OpenTailnetPage(Uri page) { }
    public override void SignInTailnet() { }
    public override Task<bool> ConfirmSignOutAsync(Func<Task<bool>> ask) => Task.FromResult(false);
    public override Task SignOutTailnetAsync(bool again) => Task.CompletedTask;
    public override void FindAgain() { }
}
#endif
