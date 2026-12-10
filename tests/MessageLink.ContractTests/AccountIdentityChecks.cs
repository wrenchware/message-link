using MessageLink.App.Services.Instagram;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Settings names the account each service is signed in as. Google Messages and Messenger cost nothing to ask: both
// mark the account's own participant in a conversation, so the answer comes from conversations already loaded.
// Instagram does not, so its helper reports the account instead. These hold the two properties that make either
// worth doing — it is the right account, and it is never a guess.
internal static class AccountIdentityChecks
{
    public static async Task RunAsync()
    {
        using var model = new ChatListViewModel(new InboxState(new NoChats()));

        // Nothing loaded is not "no account": it is no answer. A card with no answer says nothing rather than
        // inventing one, which is the whole reason this returns a participant and not a string.
        Check(model.Inbox.FirstAccountSelfOn("Instagram") is null && model.Inbox.FirstAccountSelfOn("Google Messages") is null);
        Console.WriteLine("PASS Account identity: a service with no loaded conversation has no answer");

        model.PromoteChat(Chat("gm-1", "Google Messages", [
            Person("+15551230000", "Sam Rivers", phone: "+15551230000"),
            Person("+12025550147", "Participant", self: true)]));
        model.PromoteChat(Chat("msgr-1", "Messenger", [
            Person("messenger:user:9", "Jordan Rivera", self: true)]));

        // The right account, from the right service. A network's answer never comes from another network's chat.
        Check(model.Inbox.FirstAccountSelfOn("Messenger")?.DisplayName == "Jordan Rivera");
        Check(model.Inbox.FirstAccountSelfOn("Google Messages")?.Id == "+12025550147");
        Console.WriteLine("PASS Account identity: each service answers with its own account's participant");

        // Case is the provider's business, not the caller's: the network string reaching this comes from four
        // different backends and two of them spell their own name in more than one place.
        Check(model.Inbox.FirstAccountSelfOn("messenger")?.DisplayName == "Jordan Rivera");
        Check(model.Inbox.FirstAccountSelfOn("GOOGLE MESSAGES")?.Id == "+12025550147");
        Console.WriteLine("PASS Account identity: the network is matched without regard to case");

        // A conversation whose participants are all counterparts contributes no answer, and must not make the
        // search stop early: the answer may be in the next conversation down.
        using var later = new ChatListViewModel(new InboxState(new NoChats()));
        later.PromoteChat(Chat("msgr-quiet", "Messenger", [Person("messenger:user:2", "Sam Rivers")]));
        Check(later.Inbox.FirstAccountSelfOn("Messenger") is null);
        later.PromoteChat(Chat("msgr-loud", "Messenger", [Person("messenger:user:9", "Jordan Rivera", self: true)]));
        Check(later.Inbox.FirstAccountSelfOn("Messenger")?.DisplayName == "Jordan Rivera");
        Console.WriteLine("PASS Account identity: a conversation without the account keeps the search going");

        AddedAccounts();
        Instagram();
        await Task.CompletedTask;
        Console.WriteLine("6 account-identity checks passed.");
    }

    // The answer names the first account's row, so an added account's conversation, loaded first or alone, never
    // answers for it: both rows would read the same. Its own name comes from the server instead.
    private static void AddedAccounts()
    {
        const string Key = "0123456789abcdef0123456789abcdef";
        using var model = new ChatListViewModel(new InboxState(new NoChats()));
        model.PromoteChat(Chat($"messenger:account:{Key}:7", "Messenger", [Person($"messenger:account:{Key}:user:5", "Sal Added", self: true)]));
        model.PromoteChat(Chat($"google-direct:account:{Key}:42", "Google Messages", [Person("+12025550199", "Work phone", self: true)]));
        Check(model.Inbox.FirstAccountSelfOn("Messenger") is null && model.Inbox.FirstAccountSelfOn("Google Messages") is null);
        model.PromoteChat(Chat("messenger:8", "Messenger", [Person("messenger:user:9", "Jordan Rivera", self: true)]));
        model.PromoteChat(Chat("google-direct:43", "Google Messages", [Person("+12025550147", "Participant", self: true)]));
        Check(model.Inbox.FirstAccountSelfOn("Messenger")?.DisplayName == "Jordan Rivera");
        Check(model.Inbox.FirstAccountSelfOn("Google Messages")?.Id == "+12025550147");
        Console.WriteLine("PASS Account identity: an added account's conversation never names the first account");
    }

    // Instagram is the exception, and the reason the rest of this is not one rule for four services: Instagram does
    // not reliably list the viewer among a thread's participants, so it is named by its helper's login answer instead.
    private static void Instagram()
    {
        Check(InstagramAccount.Named(Json("""{"account":"jordan.avery","accountName":"Jordan Avery"}""")) == "Jordan Avery");
        // An account with no full name set is ordinary on Instagram, and the handle is what it is known by there.
        Check(InstagramAccount.Named(Json("""{"account":"jordan.avery"}""")) == "@jordan.avery");
        Check(InstagramAccount.Named(Json("""{"account":"jordan.avery","accountName":"  "}""")) == "@jordan.avery");
        // Named neither is no name. Settings shows no line at all rather than a placeholder or an empty row.
        foreach (var empty in new[] { "{}", """{"account":"","accountName":""}""", """{"threads":63}""", "null", "42" })
            Check(InstagramAccount.Named(Json(empty)) is null);
        // A number where a name was expected is not a name, even though JSON would happily carry one.
        Check(InstagramAccount.Named(Json("""{"account":12345}""")) is null);
        Console.WriteLine("PASS Account identity: Instagram takes its account from the helper, name before handle");
    }

    private static System.Text.Json.JsonElement Json(string raw) =>
        System.Text.Json.JsonDocument.Parse(raw).RootElement;

    private static ChatParticipant Person(string id, string name, bool self = false, string? phone = null) =>
        new(id, name, null, self ? true : null, phone);

    private static ChatSummary Chat(string id, string network, ChatParticipant[] people) =>
        new(id, "account", "Chat", network, "single", DateTimeOffset.UnixEpoch, 0, false, false, false, false,
            null, null, [], null, null, new(0, 0, 0, 0, false, true), people, people.Length);

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Account identity check failed.");
    }

    // Nothing is read here: the conversations arrive by PromoteChat.
    private sealed class NoChats : IChatReader
    {
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
