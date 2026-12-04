using System.Text.Json;
using MessageLink.Core.Services;
using MessageLink.App.Services.Helpers;

namespace MessageLink.App.Services.Instagram;

// Typing for Instagram, in both directions, through its typing channel. The helper reports who started or stopped in
// the app's own ids, and anyone not reported again within a few seconds is taken to have stopped — upstream's fixed
// six seconds, since Instagram's own time-to-live has no documented unit. Only inbox conversations: the helper drops
// reports from anywhere else, and a message request or spam thread is never told this account is typing.
internal sealed partial class InstagramBackend : ITypingService
{
    private static readonly TimeSpan TypingLasts = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan TypingIdle = TimeSpan.FromSeconds(5);

    /// <summary>Others' typing and this account's, forgotten with the helper that reported it or that a stop was owed
    /// on.</summary>
    internal TypingChannel Typing { get; }

    public bool CanReceive => IsConnected;
    public bool CanSend => IsConnected;

    private void ReceiveTyping(HelperConnection from, JsonElement data)
    {
        if (identity is not { } known || InstagramTypingEvent.Read(data, known) is not { } report) return;
        // The time is read before the channel takes its lock, where Instagram always read it.
        var now = Typing.Clock.GetUtcNow();
        Typing.Heard(from, report.ChatId, report.PersonId, report.Active, now + TypingLasts, now);
    }

    private string? TypistName(string chatId, string person)
    {
        if (identity is not { } known) return null;
        return chats.FirstOrDefault(chat => known.Chat(chat.Id) == chatId)?.Participants.FirstOrDefault(p => known.Person(p.Id) == person)?.Name;
    }

    public IAsyncEnumerable<TypingUpdate> WatchAsync(CancellationToken cancellationToken = default) => Typing.WatchAsync(cancellationToken);

    // A start as the person types, returning once it is sent; the stop once they have paused (TypingChannel).
    public async Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default)
    {
        if (identity is not { } known || helper is not { } started || !IsConnected || !known.Owns(chatId)) return;
        var native = known.NativeChat(chatId);
        if (chats.FirstOrDefault(chat => chat.Id == native) is not { Folder: "inbox", ReadOnly: false }) return;
        await Typing.SetAsync(started, chatId, native, isTyping);
    }

    /// <summary>An edit in the composer, which puts off the stop for a conversation typing was sent to. Every account
    /// hears every edit (TypingRouter); each minds only its own conversations.</summary>
    public void NoteComposerActivity(string? chatId)
    {
        if (chatId is null || !InstagramIdentity.OwnsAny(chatId) || MessageLink.Core.Messaging.AccountNamespace.KeyOf(chatId) != Slot.Ids.Key) return;
        Typing.Activity(chatId);
    }

    // The helper answers typing beside its queue within six seconds, and at most one more waits per conversation, so
    // this allows for one ahead of it. Best effort and never retried: a typing call that fails is simply not shown.
    // Only a start is skipped when the pipe is busy (a conversation full of pictures can fill it); the next edit brings
    // another start, but nothing brings another stop.
    private static async Task SendTypingAsync(HelperConnection started, string native, bool typing)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await started.CallAsync("ui.typing", new { chatId = native, typing }, timeout.Token, skipIfBusy: typing);
        }
        catch (Exception) { }
    }
}
