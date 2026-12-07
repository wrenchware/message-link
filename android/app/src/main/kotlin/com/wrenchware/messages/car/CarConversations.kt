package com.wrenchware.messages.car

import com.wrenchware.messages.live.KeptConversation
import com.wrenchware.messages.live.MergeEdits
import com.wrenchware.messages.live.MergeRow
import com.wrenchware.messages.live.OfflineInbox
import com.wrenchware.messages.live.ReadState
import com.wrenchware.messages.live.ThreadCopy
import com.wrenchware.messages.protocol.ChatMessage
import com.wrenchware.messages.protocol.ChatSummary
import java.time.Instant

/**
 * A conversation as the car lists it: its provider conversation (which Reply goes to), its newest messages, oldest first, and whether any is unread.
 * [reads]: what its Mark as read tells, every unread member of a merge ([merged]) or the conversation itself.
 */
data class CarConversation(val chat: ChatSummary, val messages: List<ChatMessage>, val unread: Boolean, val reads: List<ReadState.Ask>, val merged: Boolean = false)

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
            val kept = keptOf(chat.id)
            if (merge == null) CarConversation(chat, messagesOf(chat, kept), unreadOf(chat, inbox, readHere), listOfNotNull(askOf(chat, kept)))
            else CarConversation(chat, messagesOf(chat, kept), mergeUnread(chat, merge, inbox, readHere), mergeReads(merge, inbox, keptOf), merged = true)
        }
    }

    // The kept conversation's newest messages when it has some, with the list's newest after them if the conversation was kept before it came.
    private fun messagesOf(chat: ChatSummary, kept: KeptConversation?): List<ChatMessage> =
        ThreadCopy.keptLines(kept, chat.preview) { !it.isHidden && it.type != "system" }.takeLast(MESSAGES)

    // Read up to its newest message from someone else that the car would show.
    private fun askOf(chat: ChatSummary, kept: KeptConversation?): ReadState.Ask? =
        ThreadCopy.keptLines(kept, chat.preview) { !it.isHidden && it.type != "system" }.lastOrNull { !it.isOutgoing }?.let { ReadState.Ask(chat.id, it.id) }

    // The members opening the merge on the phone reads (MergeEdits.toMarkRead, over the members as the list folds them whose rows the phone keeps, as
    // LiveInbox's read takes them) that have something to tell. The car's own marks are left out: they stand for the merge in the car alone, and the
    // service still has the member unread. A member kept only as the merge's snapshot has no newest message the phone knows. One the phone keeps no copy
    // of is read up to its list line, a stand-in included, as LiveInbox reads it: the service knows the message a stand-in names (Instagram's read marker).
    private fun mergeReads(merge: MergeRow, inbox: OfflineInbox, keptOf: (String) -> KeptConversation?): List<ReadState.Ask> =
        MergeEdits.toMarkRead(inbox.membersOf(merge).filter { inbox.chat(it.id) != null })
            .filter { !ReadState.isRead(it, inbox.unread(it)) }
            .mapNotNull { member ->
                val kept = keptOf(member.id)?.takeIf { it.messages.isNotEmpty() }
                if (kept != null) askOf(member, kept) else member.preview?.takeIf { !it.id.startsWith("local:") }?.let { ReadState.Ask(member.id, it.id) }
            }

    // Unread as the phone's list counts it (ListState). The car cannot take a mark as unread off (only the app writes shared rows), so its own Mark as
    // read sets one aside in the car alone, until something newer arrives.
    private fun unreadOf(chat: ChatSummary, inbox: OfflineInbox, readHere: Map<String, Instant>): Boolean {
        if (inbox.unreadCount(chat, readHere) > 0) return true
        if (!inbox.markedUnread(chat)) return false
        val mark = readHere[chat.id] ?: return true
        val activity = chat.lastActivity ?: return false
        return activity.isAfter(mark)
    }

    // A merge as every list shows it (MergedRow), over its members as the list folds them (a call record the car leaves out counts too). The car's Mark
    // as read tells every unread member ([mergeReads]), and its own mark on the member that stands for the merge covers it in the car until something
    // newer arrives.
    private fun mergeUnread(chat: ChatSummary, merge: MergeRow, inbox: OfflineInbox, readHere: Map<String, Instant>): Boolean {
        val row = inbox.mergedRow(merge, inbox.membersOf(merge), readHere)
        if (!row.counted) return false
        val mark = readHere[chat.id] ?: return true
        return row.lastActivity?.isAfter(mark) ?: false
    }
}
