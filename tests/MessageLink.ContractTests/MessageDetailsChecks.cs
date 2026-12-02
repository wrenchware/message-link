using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

internal static class MessageDetailsChecks
{
    public static void Run()
    {
        var at = new DateTimeOffset(2026, 9, 22, 14, 0, 0, TimeSpan.Zero);
        var message = new ChatMessage("same-id", "instagram:source", "person", "Synthetic person", at, "1", "Synthetic body",
            "text", true, false, false, null, "earlier", [], [], new("SUCCESS", null, null, null, new Dictionary<string, bool?>()));
        var source = new ChatSummary(message.ChatId, "account-a", "Synthetic conversation", "Instagram", "single", at,
            0, false, false, false, false, null, message, [], null, null, ChatCapabilities.Unknown, [], 1);
        var details = MessageDetails.Create(message, source, "Synthetic account");
        Check(details.Fields.Any(f => f.Name == "Account / service" && f.Value == "Instagram · Synthetic account") && details.Technical.Any(f => f.Name == "Conversation ID" && f.Value == message.ChatId));
        Check(MessageDetails.Create(message, source, " Instagram ").Fields.Single(f => f.Name == "Account / service").Value == "Instagram");
        Check(!details.Fields.Any(f => f.Name is "Account" or "Service"));
        Check(!details.Fields.Any(f => f.Name is "Read" or "Edited" or "Conversation encryption"));
        Check(details.Fields.Any(f => f.Name == "Status" && f.Value == "Sent"));
        try { MessageDetails.Create(message, source with { Id = "other-source" }); throw new Exception("Mismatched detail source accepted"); }
        catch (ArgumentException) { }
        Console.WriteLine("PASS Message details stay on the original source and omit unknown encryption, read and edit facts");

        var media = message with { Id = "specific-photo", Transport = "RCS", EditedAt = at.AddMinutes(1),
            Delivery = new(null, null, false, null, new Dictionary<string, bool?>()) { Local = new(LocalSendState.Unknown) },
            Attachments = [new("Synthetic.png", "img", "image/png", 2048, false, false, false, "attachment-id",
                "https://invalid.example/signed?secret=not-for-details", 1200, 800, Link: "https://invalid.example/private")] };
        var mediaDetails = MessageDetails.Create(media, source);
        Check(mediaDetails.Technical.Any(f => f.Name == "Message ID" && f.Value == "specific-photo"));
        Check(mediaDetails.Fields.Any(f => f.Name == "Attachment 1" && f.Value.Contains("1200 × 800")));
        Check(mediaDetails.Fields.Any(f => f.Name == "Status" && f.Value.Contains("May not have sent")) && !mediaDetails.Fields.Any(f => f.Name == "Sent as"));
        Check(mediaDetails.Fields.Concat(mediaDetails.Technical).All(f => !f.Value.Contains("https:") && !f.Value.Contains("Synthetic body")));
        Console.WriteLine("PASS Details show selected attachment metadata and uncertain send state without media URLs or invented transport");

        var merged = new MessageItemViewModel(message, null, source, new Dictionary<string, ChatMessage>(), showService: true);
        var direct = new MessageItemViewModel(message, null, source, new Dictionary<string, ChatMessage>());
        Check(merged.HeaderName.Length == 0 && merged.FullTime.Contains("Instagram") && !direct.FullTime.Contains("Instagram"));
        Check(!merged.HasSameContent(direct)); direct.UpdateFrom(merged.Row);
        Check(direct.FullTime.Contains("Instagram") && direct.SourceChat.Id == source.Id);
        var group = new MessageItemViewModel(message with { IsOutgoing = false }, null, source with { Type = "group" }, new Dictionary<string, ChatMessage>(), showService: true);
        Check(group.HeaderName == "Synthetic person");
        Console.WriteLine("PASS Service metadata survives row recycling without replacing group sender names or standalone timestamps");
    }
    private static void Check(bool value) { if (!value) throw new Exception("Message details contract failed"); }
}
