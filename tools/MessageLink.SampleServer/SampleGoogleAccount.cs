using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.SampleServer;

/// <summary>
/// The sample's Google Messages account, as far as a client reads it: the conversations the server keeps
/// (accounts.google.knownConversations), which hold one older than the list, for the merge pickers to offer. Nothing
/// here signs in, pairs or resets: those answer unsupported, as they did before the sample had this port.
/// </summary>
internal sealed class SampleGoogleAccount(SampleWorld world, GoogleMessagesAccountState state) : IGoogleMessagesAccount
{
    public GoogleMessagesAccountState State => state;
    public event EventHandler? Changed { add { } remove { } }
    public event EventHandler? SimsChanged { add { } remove { } }
    public event EventHandler? DefaultSmsAppChanged { add { } remove { } }
    public event EventHandler<bool>? RenumberedChanged { add { } remove { } }

    public IReadOnlyList<ChatSummary> KnownConversations => world.KnownGoogle();

    public GoogleSimChip? SimFor(string? chatId) => null;
    public Task LoadRenumberedAsync() => Task.CompletedTask;
    public void WarmArchive() { }

    public Task SignInAsync(IReadOnlyDictionary<string, string> cookies, IProgress<string> pairingEmoji, CancellationToken cancellationToken, bool asNewDevice = false) =>
        throw new NotSupportedException();
    public Task SetHistoryIndexingAsync(bool enabled, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<GoogleKnownChat>> KnownChatsForResetAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<string>> AvatarCacheKeysAsync(IReadOnlyList<string> nativeIds, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task ForgetAvatarsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task ResetLocalAsync(string profile) => throw new NotSupportedException();
}
