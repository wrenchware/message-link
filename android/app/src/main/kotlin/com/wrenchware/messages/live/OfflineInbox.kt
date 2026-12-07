package com.wrenchware.messages.live

import com.wrenchware.messages.protocol.ChatSummary
import com.wrenchware.messages.push.Merges
import java.time.Instant

/**
 * The inbox cache's head (InboxCache), read once, answering with the live list's own rules (NameRows, AvatarRows, ListState, the merges): what the
 * surfaces outside the app (notifications, the car, the share sheet, a notification's actions, a background catch-up) ask of the list without the list
 * running. Each asks this rather than reading the head's rows, so none can name, merge or count a conversation differently from the list. A value: read
 * it again for a newer head.
 */
class OfflineInbox(private val head: Remembered) {
    private val view = SharedView(head.shared, head.profile, head.messengerScope)

    /** The kept conversations, in the order the list kept them. */
    val chats: List<ChatSummary> get() = head.chats
    val byId: Map<String, ChatSummary> by lazy { head.chats.associateBy { it.id } }
    val profile: String? get() = head.profile
    val messengerScope: String? get() = head.messengerScope

    fun chat(id: String): ChatSummary? = byId[id]

    /** [chat] with the names given on any device, as the list draws it: its title, and its people's names. */
    fun named(chat: ChatSummary): ChatSummary = NameRows.named(chat, view)

    /** The name given to [chat] on any device; null when none was, and the service's title stands. */
    fun givenName(chat: ChatSummary): String? = view.name(AvatarRows.idOf(chat))

    /** The name given on any device to [chat]'s member [personId]; null when none was. */
    fun givenName(chat: ChatSummary, personId: String): String? = view.name(AvatarRows.personId(chat.network, personId))

    /** The picture of the photo chosen for [id] (AvatarRows) on any device; null when none was, or it would not read. */
    fun photo(id: String): ByteArray? = (view.avatar(id) as? AvatarRows.Choice.Photo)?.let { view.avatarBytes(it.key) }

    /** Which conversations each merge holds (ConversationNotifications), as the list holds its members. */
    val merges: Merges by lazy { runCatching { Merges.of(view, byId) }.getOrDefault(Merges.none) }

    /** The merge holding [chatId]; null when it is in none. */
    fun mergeOf(chatId: String): MergeRow? = view.merges.firstOrNull { merge -> merge.members.any { it.id == chatId } }

    /** [merge]'s members as the list holds them: each its kept row where there is one. */
    fun membersOf(merge: MergeRow): List<ChatSummary> = MergeEdits.displayMembers(merge, byId)

    /** The merges as the shared row names them, each with its explicit members only (membersOf adds the Voice conversations the list folds in). */
    val mergeRows: List<MergeRow> get() = view.merges

    /** Unread as the list shows a conversation (ListState.unread), with [readHere]'s marks the caller holds in memory. */
    fun unread(chat: ChatSummary, readHere: Map<String, Instant> = emptyMap()): Int = ListState.unread(chat, view, readHere)

    /** The unread count alone, without a mark as unread (ListState.unreadCount). */
    fun unreadCount(chat: ChatSummary, readHere: Map<String, Instant> = emptyMap()): Int = ListState.unreadCount(chat, view, readHere)

    /** Marked unread on a device (ConversationPreferences). */
    fun markedUnread(chat: ChatSummary): Boolean = ConversationPreferences.markedUnread(chat, view)

    /**
     * Whether [merge] shows as marked unread: its own mark, or a member's from before the merge (ConversationPreferences.ofMerge). Every member counts,
     * not only those in the head: the head keeps only the newest rows, and a member older than them is still on the list the phone draws.
     */
    fun markedUnread(merge: MergeRow): Boolean = ConversationPreferences.ofMerge(merge, membersOf(merge), view, Instant.now()).markedUnread

    /**
     * [merge]'s row over [members] (MergedRow), each read with [readHere]'s marks; a member the head does not keep is its saved copy, read
     * (MergeEdits.displayMembers), and says nothing of how far the merge is read.
     */
    fun mergedRow(merge: MergeRow, members: List<ChatSummary>, readHere: Map<String, Instant> = emptyMap()): MergedRow =
        MergedRow.of(members.map { MergedRow.Member(it, ListState.shown(it, view, readHere), it.id in byId) }, merge.markedUnread, markedUnread(merge))

    /** Archived as the list shows a conversation (ConversationPreferences). */
    fun archived(chat: ChatSummary): Boolean = ConversationPreferences.archived(chat, view)

    /** Whether reading [word]'s conversations is kept from the service; with no profile known, kept, the safe answer (SharedView.readsPrivately). */
    fun readsPrivately(word: String): Boolean = !view.known || view.readsPrivately(word)

    companion object {
        /** The head [cache] keeps; null when there is none or it would not open. */
        fun of(cache: InboxMemory): OfflineInbox? = cache.readHead()?.let(::OfflineInbox)

        /** The head the phone keeps for the server it is joined to; null when it is joined to none, or the head would not open. */
        fun read(context: android.content.Context): OfflineInbox? = runCatching {
            ServerStore(context).read()?.let { of(InboxCache(context, it)) }
        }.getOrNull()
    }
}
