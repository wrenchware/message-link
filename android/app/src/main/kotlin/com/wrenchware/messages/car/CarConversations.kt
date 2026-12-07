package com.wrenchware.messages.car

import com.wrenchware.messages.live.KeptConversation
import com.wrenchware.messages.live.MergeEdits
import com.wrenchware.messages.live.MergeRow
import com.wrenchware.messages.live.OfflineInbox
import com.wrenchware.messages.live.ThreadCopy
import com.wrenchware.messages.protocol.ChatMessage
import com.wrenchware.messages.protocol.ChatSummary
import java.time.Instant

/** A conversation as the car lists it: its provider conversation (which Reply and Mark as read go to), its newest messages, oldest first, and whether any is unread. */
data class CarConversation(val chat: ChatSummary, val messages: List<ChatMessage>, val unread: Boolean)

/**
 * Which conversations the car shows, from what the phone keeps (InboxCache): Google's advice for a templated messaging app is the 5 to 10 newest, with
 * no more than 5 messages each. Archived (archive here too), spam, read-only and call-history rows are left out. A merge shows once, as its newest member,
 * since a reply in the car has no way to choose the service.
 */
object CarConversations {
    const val SHOWN = 10
    const val MESSAGES = 5

    /** [readHere]: the car's own Mark as read and replies, by conversation, with when, until the server's next push says them. */
    fun pick(inbox: OfflineInbox, limit: Int = SHOWN, readHere: Map<String, Instant> = emptyMap(), keptOf: (String) -> KeptConversation? = { null }): List<CarConversation> {
        val newest = compareByDescending<ChatSummary> { it.preview?.timestamp ?: Instant.EPOCH }
        val listed = inbox.chats.filter {
            it.preview != null && it.mergedIntoChatId == null && !inbox.archived(it) && !it.isSpam && !it.isReadOnly && !MergeEdits.isCall(it)
        }
        // A merge's named members other than its newest listed one, and every member of an archived merge. Not the Voice conversations the list folds into
        // a merge (OfflineInbox.membersOf): the car lists those apart.
        val left = inbox.mergeRows.flatMap { merge ->
            val ids = merge.members.map { it.id }.toSet()
            if (merge.archived) ids else listed.filter { it.id in ids }.sortedWith(newest).drop(1).map { it.id }
        }.toSet()
        val mergeOf = inbox.mergeRows.filter { !it.archived }.flatMap { merge -> merge.members.map { it.id to merge } }.toMap()
        return listed.filter { it.id !in left }.sortedWith(newest).take(limit).map { chat ->
            val merge = mergeOf[chat.id]
            CarConversation(chat, messagesOf(chat, keptOf(chat.id)), if (merge != null) mergeUnread(chat, merge, inbox, readHere) else unreadOf(chat, inbox, readHere))
        }
    }

    // The kept conversation's newest messages when it has some, with the list's newest after them if the conversation was kept before it came.
    private fun messagesOf(chat: ChatSummary, kept: KeptConversation?): List<ChatMessage> =
        ThreadCopy.keptLines(kept, chat.preview) { !it.isHidden && it.type != "system" }.takeLast(MESSAGES)

    // Unread as the phone's list counts it (ListState). The car cannot take a mark as unread off (only the app writes shared rows), so its own Mark as
    // read sets one aside in the car alone, until something newer arrives.
    private fun unreadOf(chat: ChatSummary, inbox: OfflineInbox, readHere: Map<String, Instant>): Boolean {
        if (inbox.unreadCount(chat, readHere) > 0) return true
        if (!inbox.markedUnread(chat)) return false
        val mark = readHere[chat.id] ?: return true
        val activity = chat.lastActivity ?: return false
        return activity.isAfter(mark)
    }

    // A merge as every list shows it (MergedRow), over the conversations it names: the Voice conversations the list folds into it are listed apart here.
    // The car's Mark as read goes to the member that stands for the merge, so in the car it covers the whole merge until something newer arrives.
    private fun mergeUnread(chat: ChatSummary, merge: MergeRow, inbox: OfflineInbox, readHere: Map<String, Instant>): Boolean {
        val row = inbox.mergedRow(merge, MergeEdits.namedMembers(merge, inbox.byId), readHere)
        if (!row.counted) return false
        val mark = readHere[chat.id] ?: return true
        return row.lastActivity?.isAfter(mark) ?: false
    }
}
