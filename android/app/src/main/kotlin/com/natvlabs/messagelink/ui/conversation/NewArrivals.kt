package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.model.Message
import java.time.LocalDateTime

/**
 * The messages that came in while the person read further up the thread, for Jump to latest's "N new", as the PC's NewMessageTracker counts them: only
 * ones newer than any the thread had (an older page read meanwhile brings none), once the thread is the server's own, never the person's own, and not one
 * deleted since. Seeing the bottom clears them.
 */
class NewArrivals {
    private val known = HashSet<String>()
    private val unseen = LinkedHashSet<String>()
    private var newest: LocalDateTime? = null

    val count get() = unseen.size

    /** [messages] as the thread has them now; [live] when they are the server's own, [away] when the person is not at the bottom. */
    fun update(messages: List<Message>, live: Boolean, away: Boolean): Int {
        val before = newest
        for (message in messages) {
            if (message.scheduledFor != null) continue
            val fresh = known.add(message.id)
            if (fresh && before != null && live && away && message.time.isAfter(before) && !message.outgoing && !message.deleted && !message.note) unseen.add(message.id)
            if (message.deleted) unseen.remove(message.id)
            if (newest == null || message.time.isAfter(newest)) newest = message.time
        }
        // Every message's id gathered only when there is something to keep: on the main thread, for each change to the open thread.
        if (unseen.isNotEmpty()) unseen.retainAll(messages.mapTo(HashSet()) { it.id })
        if (!away) unseen.clear()
        return count
    }

    /** The person came back to the newest messages. */
    fun seen() = unseen.clear()
}
