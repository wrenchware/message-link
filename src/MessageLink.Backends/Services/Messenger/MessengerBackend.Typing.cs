using System.Text.Json;
using MessageLink.App.Services.Helpers;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Messenger;

// Typing for Messenger, on both of its connections, through its typing channel. The helper reports who started or
// stopped; anyone not reported again within a few seconds is taken to have stopped, which is how Facebook's own clients
// behave.
internal sealed partial class MessengerBackend : ITypingService
{
    private static readonly TimeSpan TypingLasts = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan TypingIdle = TimeSpan.FromSeconds(5);
    private TypingChannel? typingChannel;
    private object? typingChannelLock;

    /// <summary>Others' typing and this account's. Others' typing is heard while there is a helper and dropped by a
    /// watcher's tick that finds none; a stop is owed on the helper its start went to.</summary>
    internal TypingChannel Typing => LazyInitializer.EnsureInitialized(ref typingChannel, ref typingChannelLock,
        () => new(Helper, () => helper is not null, TypistName, TypingHeardEnds.AtTickWithoutHelper, sends: new(TypingIdle, SendTypingAsync)));

    // Connected, not merely a helper: Adopt puts one in place before its login, which typing has nothing to go out on.
    public bool CanReceive => IsConnected;
    public bool CanSend => IsConnected;

    // Called from the helper's "typing" events (Adopt), with the helper that sent them.
    private void ReceiveTyping(HelperConnection from, JsonElement data)
    {
        var chat = data.TryGetProperty("chatId", out var c) ? c.GetString() : null;
        var sender = data.TryGetProperty("sender", out var s) ? s.GetString() : null;
        if (string.IsNullOrEmpty(chat) || string.IsNullOrEmpty(sender)) return;
        var typing = data.TryGetProperty("typing", out var t) && t.GetBoolean();
        Typing.Heard(from, Models.Qualify(chat), MessengerModels.Person(sender), typing, TypingLasts);
    }

    private string? TypistName(string chatId, string person)
    {
        var native = Models.Native(chatId);
        return chats.FirstOrDefault(chat => chat.Id == native)?.Participants.FirstOrDefault(p => MessengerModels.Person(p.Id) == person)?.Name;
    }

    public IAsyncEnumerable<TypingUpdate> WatchAsync(CancellationToken cancellationToken = default) => Typing.WatchAsync(cancellationToken);

    // A start as the person types, returning once it is sent; the stop once they have paused (TypingChannel). A message
    // sent does not end it here: the stop still waits out the pause, as it always has for Messenger.
    public async Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default)
    {
        if (helper is not { } started || !IsConnected || !Models.Owns(chatId)) return;
        await Typing.SetAsync(started, chatId, Models.Native(chatId), isTyping);
    }

    /// <summary>An edit in the composer, which puts off the stop for a conversation typing was sent to.</summary>
    public void NoteComposerActivity(string? chatId)
    {
        if (chatId is null || !Models.Owns(chatId)) return;
        Typing.Activity(chatId);
    }

    // A start that finds the pipe busy is skipped: the next edit brings another. A stop is not, because nothing brings
    // another, and a skipped one leaves the other person watching dots until Facebook times them out.
    private static async Task SendTypingAsync(HelperConnection started, string native, bool typing)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await started.CallAsync("ui.typing", new { chatId = native, typing }, timeout.Token, skipIfBusy: typing);
        }
        catch (Exception) { /* Typing is best effort and never retried. */ }
    }
}
