using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

// The conversation reader the suites share. A reader that holds, counts or scripts its reads for one suite stays in
// that suite.

/// <summary>The conversations a check lists, read at each call so a check may change them, each with no
/// messages.</summary>
internal sealed class ListedChats(params IReadOnlyList<ChatSummary> chats) : IChatReader
{
    private volatile IReadOnlyList<ChatSummary> chats = chats;

    public IReadOnlyList<ChatSummary> Chats { get => chats; set => chats = value; }

    public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats.Single(chat => chat.Id == chatId));
    public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
    public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
}
