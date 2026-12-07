using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.Presentation.ViewModels;

public sealed partial class ChatListViewModel
{
    private ChatItemViewModel? newChatDraft;
    private InboxViews.Promotion? promotion;
    // The promoted conversation is kept through the inbox's full reloads for as long as it is promoted.
    private void SetPromotion(InboxViews.Promotion? next)
    {
        promotion = next;
        Inbox.KeepThroughReloads(next?.Id);
    }
    // A chat opened from New chat goes to the top of the inbox below pinned chats, even when it is old or archived,
    // until a different chat is opened. It then returns to its place by activity.
    public void PromoteChat(ChatSummary chat)
    {
        SetPromotion(new(merges?.DisplayId(chat.Id) ?? chat.Id));
        Inbox.Include(chat);
    }
    // Each reconcile reads the promoted row again (InboxViews.Promotion). The presented row is read because a merge's
    // archive is its group's.
    private void SettlePromotion(IEnumerable<ChatSummary> presented)
    {
        if (promotion is null || presented.FirstOrDefault(c => c.Id == promotion.Id) is not { } row) return;
        var next = promotion.After(row.IsArchived, row.IsSpam);
        if (next is null) SetPromotion(null);
        else promotion = next;
    }
    public void ReleasePromotion(string? activeChatId)
    {
        if (promotion is null || activeChatId is null || activeChatId == promotion.Id) return;
        SetPromotion(null);
        Rebuild();
    }
    private string? heldUnreadChatId;
    // Reading a conversation is what removes it from the Unread view, so opening one from that view would otherwise
    // pull the row out from under the pointer and shift everything below it. The opened row keeps its place, by
    // activity like every other row, until the user opens something else or leaves the view. Only a row the Unread
    // view is actually showing is held: arriving from another view with a conversation already open must not add a
    // read conversation to a list of unread ones. The unread badge still counts only unread conversations.
    public void HoldUnreadChat(string? activeChatId)
    {
        var hold = Scope == InboxScope.Unread && activeChatId is not null &&
            (activeChatId == heldUnreadChatId || Chats.Any(c => c.Chat.Id == activeChatId)) ? activeChatId : null;
        if (hold == heldUnreadChatId) return;
        heldUnreadChatId = hold;
        Rebuild();
    }
    public ChatItemViewModel BeginNewChat()
    {
        newChatDraft ??= new(new("draft:new-chat", "", "New chat", "", "single", null, 0,
            false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0));
        Rebuild(); return newChatDraft;
    }
    public void EndNewChat() { newChatDraft = null; Rebuild(); }
}
