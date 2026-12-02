using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

internal static class SharedContentChecks
{
    public static Task RunAsync()
    {
        var photo = new MessageAttachment("photo", "img", "image/jpeg", null, false, false, false, "photo-id");
        var link = photo with { Link = "https://example.com/share", Name = "Shared post" };
        var audio = photo with { Type = "audio", MimeType = "audio/mpeg", IsVoiceNote = true };
        var file = photo with { Type = "file", MimeType = "application/pdf" };
        var message = new ChatMessage("same-id", "messenger:test", "sender", null, DateTimeOffset.UtcNow, "1",
            "https://example.com/share and <a href='https://example.com/other'>another</a>", "text", false, false, false,
            null, null, [photo, link, audio, file], [], new(null, null, null, null, new Dictionary<string, bool?>()));
        Check(SharedContent.Collect([message], SharedContentKind.Links).Count == 2);
        Check(SharedContent.Collect([message], SharedContentKind.Media).Count == 1);
        Check(SharedContent.Collect([message], SharedContentKind.Audio).Single().Attachment == audio);
        Check(SharedContent.Collect([message], SharedContentKind.Files).Single().Attachment == file);
        var deleted = file with { Name = "Gone.pdf", MimeType = null, Id = null, Availability = AttachmentAvailability.Deleted };
        Check(SharedContent.Collect([message with { Attachments = [file, deleted] }], SharedContentKind.Files).Single().Attachment == file);
        Console.WriteLine("PASS Shared content separates link previews, media, documents and audio without duplicate links");
        var otherSource = message with { ChatId = "instagram:other", Timestamp = message.Timestamp.AddDays(-1) };
        Check(SharedContent.Collect([otherSource, message, message], SharedContentKind.Media).Select(item => item.Message.ChatId).SequenceEqual([message.ChatId, otherSource.ChatId]));
        foreach (var kind in Enum.GetValues<SharedContentKind>())
            Check(SharedContent.Collect([message with { IsDeleted = true }, otherSource with { IsHidden = true }], kind).Count == 0);
        var unsafeLink = message with { Text = "<a href='javascript:bad'>bad</a>", Attachments = [link with { Link = "file:///private" }] };
        Check(SharedContent.Collect([unsafeLink], SharedContentKind.Links).Count == 0);
        Console.WriteLine("PASS Shared content keeps source identity and excludes hidden, deleted and unsafe destinations");
        var health = new ConnectionHealth();
        health.Observe(new(RealtimeKind.MessageChanged, "gvoice:account:thread"));
        Check(health.LastEvent("gvoice:account:") is not null && health.LastEvent("gvoice:other:") is null);
        health.Confirmed(message with { IsOutgoing = true, Delivery = message.Delivery with { SendState = "PENDING" } });
        Check(health.LastConfirmedSend("messenger:") is null);
        health.Confirmed(message with { IsOutgoing = true, Delivery = message.Delivery with { SendState = "SUCCESS" } });
        Check(health.LastConfirmedSend("messenger:") is not null && health.LastConfirmedSend("instagram:") is null);
        Console.WriteLine("PASS Connection health isolates accounts and reports only confirmed outgoing sends");
        return Task.CompletedTask;
    }
    private static void Check(bool value) { if (!value) throw new InvalidOperationException("Shared content contract failed."); }
}
