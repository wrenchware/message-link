package com.natvlabs.messagelink.car

import com.natvlabs.messagelink.live.KeptConversation
import com.natvlabs.messagelink.live.MergeEdits
import com.natvlabs.messagelink.live.MergedConversation
import com.natvlabs.messagelink.live.OfflineInbox
import com.natvlabs.messagelink.live.ReadState
import com.natvlabs.messagelink.live.ThreadCopy
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import java.time.Instant

/**
 * A conversation as the car lists it: its provider conversation (which Reply goes to), its newest messages, oldest first, and whether any is unread.
 * [reads]: what its Mark as read tells, every unread member of a merge ([merged]) or the conversation itself.
 */
data class CarConversation(val chat: ChatSummary, val messages: List<ChatMessage>, val unread: Boolean, val reads: List<ReadState.Ask>, val merged: Boolean = false)

/**
 * Which conversations the car shows, from what the phone keeps (InboxCache): Google's advice for a templated messaging app is the 5 to 10 newest, with
 * no more than 5 messages each. Archived (archive here too), spam, read-only and call-history rows are left out. A merge shows once, as its newest member
 * the car can reply to, since a reply in the car has no way to choose the service; only the merge's own archive leaves it out, as on the phone's list.
 */
object CarConversations {
    const val SHOWN = 10
    const val MESSAGES = 5

    /** [readHere]: the car's own Mark as read and replies, by conversation, with when, until the server's next push says them. */
    fun pick(inbox: OfflineInbox, limit: Int = SHOWN, readHere: Map<String, Instant> = emptyMap(), keptOf: (String) -> KeptConversation? = { null }): List<CarConversation> {
        val newest = compareByDescending<ChatSummary> { it.preview?.timestamp ?: Instant.EPOCH }
        // A conversation in a merge is archived only with its merge.
        val mergeOf = inbox.merged.filter { !it.merge.archived }.flatMap { merge -> merge.ids.map { it to merge } }.toMap()
        val listed = inbox.chats.filter {
            it.preview != null && it.mergedIntoChatId == null && !it.isSpam && !it.isReadOnly && !MergeEdits.isCall(it) && (it.id in mergeOf || !inbox.archived(it))
        }
        // Every member of an archived merge, and each other merge's members as the list folds them other than the newest the car lists. Merge rows from
        // two devices can name the same member: either one leaving it out keeps it out.
        val left = inbox.merged.flatMap { merge ->
            if (merge.merge.archived) merge.ids else listed.filter { it.id in merge.ids }.sortedWith(newest).drop(1).map { it.id }
        }.toSet()
        return listed.filter { it.id !in left }.sortedWith(newest).take(limit).map { chat ->
            val merge = mergeOf[chat.id]
            val kept = keptOf(chat.id)
            if (merge == null) CarConversation(chat, messagesOf(chat, kept), unreadOf(chat, inbox, readHere), listOfNotNull(askOf(chat, kept)))
            else CarConversation(chat, messagesOf(chat, kept), mergeUnread(chat, merge, inbox, readHere), mergeReads(merge, inbox, keptOf), merged = true)
        }
    }

    /** The lines the car would show of [chat]: the kept messages it draws, oldest first, with the list's newest after them if it came later. */
    fun lines(chat: ChatSummary, copy: List<ChatMessage>?): List<ChatMessage> =
        ThreadCopy.keptLines(copy?.let(::KeptConversation), chat.preview) { !it.isHidden && it.type != "system" }

    // The kept conversation's newest messages when it has some, with the list's newest after them if the conversation was kept before it came.
    private fun messagesOf(chat: ChatSummary, kept: KeptConversation?): List<ChatMessage> = lines(chat, kept?.messages).takeLast(MESSAGES)

    // Read up to its newest message from someone else that the car would show.
    private fun askOf(chat: ChatSummary, kept: KeptConversation?): ReadState.Ask? =
        lines(chat, kept?.messages).lastOrNull { !it.isOutgoing }?.let { ReadState.Ask(chat.id, it.id) }

    // The members a read of the merge reaches that have something to tell, each up to the message the car reads it to (MergedConversation). Only those
    // have their kept copy opened, which is read from storage. The car's own marks are left out: they stand for the merge in the car alone, and the
    // service still has the member unread.
    private fun mergeReads(merge: MergedConversation, inbox: OfflineInbox, keptOf: (String) -> KeptConversation?): List<ReadState.Ask> =
        merge.toRead.filter { !ReadState.isRead(it, inbox.unread(it)) }.mapNotNull { member ->
            MergedConversation.upTo(member, keptOf(member.id)?.messages, MergedConversation.Reader.Car)?.let { ReadState.Ask(member.id, it.id) }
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
    private fun mergeUnread(chat: ChatSummary, merge: MergedConversation, inbox: OfflineInbox, readHere: Map<String, Instant>): Boolean {
        val row = inbox.mergedRow(merge, readHere)
        if (!row.counted) return false
        val mark = readHere[chat.id] ?: return true
        return row.lastActivity?.isAfter(mark) ?: false
    }
}
