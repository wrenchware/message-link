using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// The conversation menu's order and groups (ConversationMenu), which the Windows list menu and a conversation window's
// ⋯ build from, and the custom name's words the list's menu and the header's share.
internal static class ConversationMenuChecks
{
    private static readonly ConversationMenuItem[] Everything = Enum.GetValues<ConversationMenuItem>();

    public static Task RunAsync()
    {
        Layout();
        Name();
        return Task.CompletedTask;
    }

    private static string Shown(Func<ConversationMenuItem, bool> offered) =>
        string.Join(" ", ConversationMenu.Layout(offered).Select(item => item?.ToString() ?? "|"));

    private static void Layout()
    {
        // Every item once, each in its group; Block and Not spam are never both offered, Not spam taking Block's place.
        Check(Shown(_ => true) ==
            "Window KeepOnTop Details SharedContent MessengerPage NewHermesConversation | " +
            "Pin MarkUnread SendReadReceipt Mute RemindMe Labels Archive | " +
            "NameAndPhoto AddContact Merge | Export Block NotSpam | Delete", Shown(_ => true));
        Check(ConversationMenu.Layout(_ => true).OfType<ConversationMenuItem>().Count() == Everything.Length, "every item placed");
        // A Hermes conversation in the main window, not open: no Details, no archive, block or delete; its Export alone
        // in the fourth group.
        var hermes = new HashSet<ConversationMenuItem>
        {
            ConversationMenuItem.Window, ConversationMenuItem.SharedContent, ConversationMenuItem.NewHermesConversation, ConversationMenuItem.Pin,
            ConversationMenuItem.Mute, ConversationMenuItem.RemindMe, ConversationMenuItem.NameAndPhoto, ConversationMenuItem.AddContact,
            ConversationMenuItem.Export,
        };
        Check(Shown(hermes.Contains) == "Window SharedContent NewHermesConversation | Pin Mute RemindMe | NameAndPhoto AddContact | Export", Shown(hermes.Contains));
        // A group that offers nothing leaves no separator: none at the end without Delete, none doubled without Export
        // or Block.
        hermes.Remove(ConversationMenuItem.Export);
        Check(Shown(hermes.Contains) == "Window SharedContent NewHermesConversation | Pin Mute RemindMe | NameAndPhoto AddContact", Shown(hermes.Contains));
        var spam = new HashSet<ConversationMenuItem>(hermes) { ConversationMenuItem.NotSpam, ConversationMenuItem.Delete };
        spam.Remove(ConversationMenuItem.NewHermesConversation);
        Check(Shown(spam.Contains) == "Window SharedContent | Pin Mute RemindMe | NameAndPhoto AddContact | NotSpam | Delete", Shown(spam.Contains));
        Check(ConversationMenu.Layout(_ => false).Count == 0, "nothing offered, nothing shown");
        Console.WriteLine("PASS Conversation menu: the five groups in order, a separator only between two groups that offer something");
    }

    private static void Name()
    {
        var google = Chat("google-direct:conv", "Google Messages");
        var merged = Chat("merged:person", "");
        // One-to-one Google Messages chats are named too: the name is Message Link's, never the phone's contacts.
        Check(ConversationMenu.Name(google, named: false) == new NameOffer("Set custom name…", false), "unnamed");
        Check(ConversationMenu.Name(google, named: true) == new NameOffer("Change custom name…", true), "named");
        Check(ConversationMenu.Name(Chat("messenger:conv", "Messenger") with { Type = "group" }, named: true) == new NameOffer("Change custom name…", true), "group");
        // A merge is always named, by the merge itself: Change alone.
        Check(ConversationMenu.Name(merged, named: false) == new NameOffer("Change custom name…", false), "merged");
        Check(ConversationMenu.Name(merged, named: true) == new NameOffer("Change custom name…", false), "merged named");
        Check(ConversationMenu.NameAndPhoto == "Name and photo" && ConversationMenu.RemoveName == "Remove custom name", "words");
        Console.WriteLine("PASS Conversation menu: Set custom name… until one is set, then Change custom name… and Remove custom name; a merge Change alone");
    }

    private static ChatSummary Chat(string id, string network) =>
        new(id, "account", "Alex", network, "single", DateTimeOffset.UnixEpoch, 0, false, false, false, false,
            null, null, [], null, null, ChatCapabilities.Unknown, [new("me", "Me", IsSelf: true), new("alex", "Alex")], 2);

    private static void Check(bool value, string what, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new InvalidOperationException($"Conversation menu check failed at line {line}: {what}");
    }
}
