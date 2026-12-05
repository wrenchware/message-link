using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

internal static class AttachmentChecks
{
    public static async Task RunAsync()
    {
        var passed = 0;
        using (var outbox = new Outbox(new NoSend()))
        {
            var calls = 0;
            var uncertain = await outbox.SendOperationAsync("c", "Attachment: photo.png", _ => { calls++; throw new SendException(true, $"Unknown"); });
            await outbox.ReconcileAsync("c");
            Check(calls == 1 && outbox.ForChat("c").Single().State == OutgoingState.Unknown && outbox.TakeRejected("c") is null);
            // The operation hands back its own send as it left it, which the photo sends act on without looking through
            // the outbox.
            Check(uncertain is { State: OutgoingState.Unknown } && uncertain.LocalId == outbox.ForChat("c").Single().LocalId);
            var refused = await outbox.SendOperationAsync("c", "Attachment: rejected.png", _ => throw new SendException(false, $"Rejected"));
            Check(refused is { State: OutgoingState.Rejected, Explanation: "Rejected" } && refused.LocalId != uncertain?.LocalId);
            Check(outbox.TakeRejected("c") is null);
            // A send the outbox will not hold is refused by its own type, before anything of it is placed: the photo
            // sends give a caption back on that alone.
            var placed = outbox.ForChat("c").Count;
            try { await outbox.SendOperationAsync("c", "Attachment: again.png", _ => throw new SendException(false, $"Never asked"), localId: $"not-a-local-id"); Check(false); }
            catch (OutboxRefusedException) { Check(outbox.ForChat("c").Count == placed); }
            Console.WriteLine("PASS Attachment outbox retains uncertainty without retry or restoring filenames as text"); passed++;
        }
        Console.WriteLine($"{passed} attachment checks passed.");
    }
    private static void Check(bool condition) { if (!condition) throw new Exception("Attachment assertion failed"); }
    private sealed class NoSend : IMessageSender
    {
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}

