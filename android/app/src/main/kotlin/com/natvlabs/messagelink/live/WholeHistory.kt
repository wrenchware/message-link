package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.HistoryChange
import com.natvlabs.messagelink.protocol.HistorySyncResult

/**
 * How a copy of a conversation follows the server's whole copy (protocol 24). The server keeps each conversation whole from its newest
 * message down to as far back as anyone has read, and numbers every change, so a copy that took every change after its revision is whole by construction: from
 * its newest down to its own oldest, with no gap, nothing to guess and nothing to read again. What it has not read yet (older than its oldest) it leaves.
 */
internal object WholeHistory {
    /** The order every copy sorts a conversation by (LiveInbox's own). */
    val order: Comparator<ChatMessage> = compareBy({ it.timestamp }, { it.sortKey }, { it.id })

    /**
     * What of [messages] arrived since a copy held [held]: newer than its newest. An edit, a receipt or a reaction changes a message held, and another
     * device paging back brings older ones; none of them is new to the conversation.
     */
    fun arrived(held: List<ChatMessage>, messages: List<ChatMessage>): List<ChatMessage> {
        val newest = held.maxWithOrNull(order) ?: return messages
        return messages.filter { order.compare(it, newest) > 0 }
    }

    /** [messages] with [changed] put in by id (a new one in order) and [removed] taken out; a changed message older than the oldest held is left out. */
    fun applied(messages: List<ChatMessage>, changed: List<ChatMessage>, removed: List<String>, order: Comparator<ChatMessage>): List<ChatMessage> {
        if (changed.isEmpty() && removed.isEmpty()) return messages
        val gone = removed.toHashSet()
        val oldest = messages.firstOrNull()
        val byId = LinkedHashMap<String, ChatMessage>(messages.size + changed.size)
        for (message in messages) if (message.id !in gone) byId[message.id] = message
        for (message in changed) {
            if (message.id in gone) continue
            // Not read yet by this copy: it comes with the older page that holds it.
            if (message.id !in byId && oldest != null && order.compare(message, oldest) < 0) continue
            byId[message.id] = message
        }
        return byId.values.sortedWith(order)
    }

    /** A copy after a sync: the server's newest when it said reset (or there was no copy), otherwise the copy with what changed. */
    fun synced(messages: List<ChatMessage>?, result: HistorySyncResult, order: Comparator<ChatMessage>): List<ChatMessage> =
        if (messages == null || result.reset) result.messages.sortedWith(order) else applied(messages, result.messages, result.removed, order)


    /**
     * Whether a copy at [revision] takes a change of the one feed or the history event: in the same run of the server's store, at or past the change's start
     * and short of its end. Every change of the conversation since its start is still numbered after it, or is in this change (a message keeps only its
     * newest number), so nothing is missed; what it already took is put in again by id. A copy at or past the end already holds as much ([holds]): taking it
     * then would put back an older edit, reaction or removed message, read in a snapshot from before.
     */
    fun follows(revision: String?, change: HistoryChange): Boolean {
        if (revision == null || change.reset || change.truncated) return false
        val at = position(revision) ?: return false
        val from = position(change.from) ?: return false
        val to = position(change.to) ?: return false
        return at.first == from.first && at.first == to.first && at.second >= from.second && at.second < to.second
    }

    /** Whether a copy at [revision] already holds everything [change] says: in the same run, at or past its end. */
    fun holds(revision: String?, change: HistoryChange): Boolean {
        val at = revision?.let(::position) ?: return false
        val to = position(change.to) ?: return false
        return at.first == to.first && at.second >= to.second
    }

    /** Whether a copy at [revision] is already past [answer] in the same run: a sync's answer read before a change the copy took since is older than it. */
    fun ahead(revision: String?, answer: String): Boolean {
        val at = revision?.let(::position) ?: return false
        val other = position(answer) ?: return false
        return at.first == other.first && at.second > other.second
    }

    /** The revision a copy is at after [change], given it was at [revision]: the later of the two. */
    fun after(revision: String?, change: HistoryChange): String {
        val at = revision?.let(::position)
        val to = position(change.to) ?: return change.to
        return if (at != null && at.first == to.first && at.second > to.second) revision else change.to
    }

    // "<epoch>.<number>", the number digits alone, as the PC reads it (ThreadRevision).
    private fun position(revision: String): Pair<String, Long>? {
        val dot = revision.lastIndexOf('.')
        if (dot <= 0) return null
        val number = revision.substring(dot + 1)
        if (number.isEmpty() || !number.all { it in '0'..'9' }) return null
        return revision.substring(0, dot) to (number.toLongOrNull() ?: return null)
    }
}
