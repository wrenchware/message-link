using System.Runtime.CompilerServices;
using System.Threading.Channels;
using MessageLink.Core.Services;

namespace MessageLink.SampleServer;

/// <summary>Typing on the sample: before a one-to-one conversation answers a send, its person types for a moment. What a client says it types goes nowhere.</summary>
internal sealed partial class SampleProvider : ITypingService
{
    private readonly Channel<TypingUpdate> typing = Channel.CreateUnbounded<TypingUpdate>();

    public bool CanReceive => true;
    public bool CanSend => true;

    public async IAsyncEnumerable<TypingUpdate> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in typing.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false)) yield return update;
    }

    // Said on the console, which the Android client's checks read to tell whether a note reached the server.
    public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default)
    {
        Console.WriteLine($">> Typing {chatId} {(isTyping ? "on" : "off")}");
        return Task.CompletedTask;
    }

    // The person of a one-to-one conversation starts or stops typing.
    private void Types(SampleWorld.Chat chat, bool on)
    {
        var person = chat.People.FirstOrDefault(p => p.IsSelf != true);
        if (person is null) return;
        typing.Writer.TryWrite(new TypingUpdate(chat.Id, on ? [new TypingParticipant(person.Id, person.DisplayName, world.Now.AddSeconds(8))] : []));
    }
}
