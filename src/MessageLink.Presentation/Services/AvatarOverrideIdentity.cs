using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

// Local photos follow a person across their one-to-one conversations. Groups and merged rows keep a
// conversation-specific identity because there is no single contact to own their picture.
public static class AvatarOverrideIdentity
{
    public static ChatParticipant? SingleContact(ChatSummary chat)
    {
        if (chat.Type == "group" || chat.MemberChatIds.Count != 0) return null;
        ChatParticipant? single = null;
        for (var i = 0; i < chat.Participants.Count; i++)
        {
            var person = chat.Participants[i];
            if (person.IsSelf == true || string.IsNullOrWhiteSpace(person.Id)) continue;
            if (single is not null) return null;
            single = person;
        }
        return single;
    }

    public static string ForChat(ChatSummary chat) =>
        SingleContact(chat) is { } contact ? ForContact(chat.Network, contact.Id) : "chat:" + chat.Id;

    public static string ForParticipant(ChatSummary chat, string participantId) =>
        ForContact(chat.Network, participantId);

    private static string ForContact(string network, string participantId) =>
        "contact:" + network.ToLowerInvariant() + ":" + participantId;
}
