package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage

/**
 * A held conversation's messages kept in reading order as pages and single messages join it, without sorting the whole of it again: a long history
 * (1,000 messages) would take a sort and a scan of every message for each message of a page.
 */
object Pages {
    /** [messages] (in [order]) with [message] in its place: the copy of the same id it replaces goes. */
    fun with(messages: List<ChatMessage>, message: ChatMessage, order: Comparator<ChatMessage>): List<ChatMessage> {
        val out = ArrayList<ChatMessage>(messages.size + 1)
        for (held in messages) if (held.id != message.id) out += held
        // Held out of order (it never should be): sorted whole.
        if (!isSorted(out, order)) return (out + message).sortedWith(order)
        val at =out.binarySearch(message, order).let { if (it < 0) -it - 1 else it }
        out.add(at, message)
        return out
    }

    /**
     * An older [page] joined to what is held, both in [order]: each id once (the copy held wins, as it is the newer), in one pass over the two. A page
     * not wholly older than what is held still lands each message in its place.
     */
    fun older(page: List<ChatMessage>, held: List<ChatMessage>, order: Comparator<ChatMessage>): List<ChatMessage> {
        if (page.isEmpty()) return held
        val ids = HashSet<String>(held.size * 2).apply { held.forEach { add(it.id) } }
        val fresh = page.filter { it.id !in ids }.let { if (isSorted(it, order)) it else it.sortedWith(order) }
        if (fresh.isEmpty()) return held
        val out = ArrayList<ChatMessage>(fresh.size + held.size)
        var a = 0
        var b = 0
        while (a < fresh.size && b < held.size) out += if (order.compare(fresh[a], held[b]) <= 0) fresh[a++] else held[b++]
        while (a < fresh.size) out += fresh[a++]
        while (b < held.size) out += held[b++]
        return out
    }

    /**
     * How far back a merge is whole: the newest of the oldest messages held of each member ([held] in order, and whether it has older pages to read).
     * A row older than that would sit above a stretch of that member not read yet, so it waits until paging reaches it, as the PC's MergedChatReader
     * takes no row older than what every member has given. Each member's newest page reaches back its own way (Google's 50 rows a few days, a Voice
     * call record years), and drawn together they would show a few days of texts and then old missed calls with nothing between.
     * Null when no member has more to read.
     */
    fun readBackTo(members: List<Pair<List<ChatMessage>, Boolean>>): java.time.Instant? =
        members.filter { (held, more) -> more && held.isNotEmpty() }.maxOfOrNull { (held, _) -> held.first().timestamp }

    private fun isSorted(list: List<ChatMessage>, order: Comparator<ChatMessage>) = (1 until list.size).all { order.compare(list[it - 1], list[it]) <= 0 }
}
