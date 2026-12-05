using MessageLink.Core.Services;

namespace MessageLink.Server;

/// <summary>
/// Hermes's account as a server serves it: the backend's, except that no client sets the address and keys. The server's
/// page has the form, as for every account.
/// </summary>
internal sealed class ServerHermesAccount(IHermesAccount backend) : IHermesAccount
{
    public HermesAccountState State => backend.State with { CanConfigure = false };
    public event EventHandler? Changed
    {
        add => backend.Changed += value;
        remove => backend.Changed -= value;
    }
    public Task ConfigureAsync(string? address, IReadOnlyList<HermesProfileInput> profiles, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
    public Task NewConversationAsync(string chatId, CancellationToken cancellationToken = default) => backend.NewConversationAsync(chatId, cancellationToken);
    // Any device joined to the server may answer: the request is in a thread every one of them shows.
    public Task<string> AnswerApprovalAsync(string chatId, string messageId, bool approve, CancellationToken cancellationToken = default) =>
        backend.AnswerApprovalAsync(chatId, messageId, approve, cancellationToken);
}
