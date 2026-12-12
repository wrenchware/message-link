package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Status
import com.natvlabs.messagelink.protocol.ChatMessage
import java.time.Duration
import java.time.Instant

/**
 * What the outbox's matching sees of a send still on its way: plain values, read from the inbox's pending send at the moment of matching.
 * [albumSize]: the photos of an album sent as one message; [fileKind]: the MIME major type of a file being sent; [receiptIds]: the service's own message
 * for each of an album's photos, where it keeps an album as one message per photo (Messenger). [asked] and [known] are what [Outbox.match] needs to say
 * whether a row may be its copy by its look alone.
 */
internal data class OutboxSend(
    val localId: String,
    val chatId: String,
    val text: String,
    val at: Instant,
    val status: Status,
    val receiptId: String? = null,
    val receiptIds: List<String>? = null,
    val albumSize: Int? = null,
    val fileKind: String? = null,
    val asked: Boolean = false,
    val known: Set<String> = emptySet(),
) {
    val words get() = fileKind == null && albumSize == null
}

/**
 * A send and its copy among the server's: [copy] for a send that is one message, or [tiles], the copy of each photo of an album kept as one message per
 * photo, in the order the receipt named them (null: not arrived yet). [arrived]: the send's own copy is complete and its pending row goes.
 */
internal data class OutboxMatch(val localId: String, val copy: ChatMessage? = null, val tiles: List<ChatMessage?>? = null) {
    val arrived get() = copy != null || tiles?.all { it != null } == true
}

/**
 * One matching pass. [matches]: the sends with a copy, and every album kept as one message per photo, in the order of the sends. [aliases]: the ids to show
 * matched copies under (a copy's id or pendingId to the send's row id, or its tile's), to be added to the inbox's. [behind]: the receipts of the albums
 * still waiting for their other photos, whose copies stay unseen behind the collage drawn from the phone.
 */
internal data class OutboxMatches(val matches: List<OutboxMatch>, val aliases: Map<String, String>, val behind: Set<String>) {
    val arrived: Set<String> get() = matches.filter { it.arrived }.mapTo(HashSet()) { it.localId }
}

/**
 * The outbox: which of the server's copies is which pending send's own, as a value, with nothing changed. The inbox applies the result where it draws.
 * The order is the receipt (its id, or a copy whose pendingId names it), then for words alone an outgoing copy with the same words from 5 s before to
 * [window] after. One copy is never two sends'. An album or a file is matched by its receipt only: with none, its row stays
 * beside the server's copy until the person removes it. A guess by photo count or kind of file would take another device's album or file for a send
 * that may never have gone, which would then read as sent.
 */
internal object Outbox {
    internal val EARLY: Duration = Duration.ofSeconds(5)

    /**
     * [aliases]: the inbox's ids shown under other ids now (a copy already shown as one send's is never another's). [window]: how long after its send a
     * copy is matched by look (the PC's conversation takes two minutes).
     */
    fun match(sends: List<OutboxSend>, server: List<ChatMessage>, aliases: Map<String, String>, window: Duration): OutboxMatches {
        // The aliases this pass adds, read before the inbox's, so a copy taken by one send is not taken for a later one by look.
        val added = HashMap<String, String>()
        fun aliasOf(id: String) = added[id] ?: aliases[id]
        fun alias(id: String, local: String) { if (aliasOf(id) == null) added[id] = local }
        // Whether a row may be the send's copy with nothing but its look to go on. A row from before Send was pressed never is, nor one already shown as
        // another send's: taken for this one, a refused message would read as sent, or a new message's row be dropped as a repeat of an older one's id.
        fun mayBeCopyOf(send: OutboxSend, row: ChatMessage): Boolean {
            if (!send.asked || row.id in send.known) return false
            val shownAs = aliasOf(row.id) ?: row.pendingId?.let { aliasOf(it) }
            return shownAs == null || shownAs == send.localId
        }
        fun inWindow(send: OutboxSend, row: ChatMessage) = !row.timestamp.isBefore(send.at.minus(EARLY)) && Duration.between(send.at, row.timestamp) <= window

        val claimed = HashSet<String>()
        val matches = ArrayList<OutboxMatch>()
        for (send in sends) {
            // An album kept as one message per photo (Messenger's) has arrived once every photo has, never photo by photo: until then its copies wait
            // unseen behind the collage drawn from the phone (the PC's Outbox does the same). Each takes its tile's place: the receipt named them in the
            // order they were sent.
            val receiptIds = send.receiptIds
            if (receiptIds != null) {
                val tiles = albumCopies(send.chatId, receiptIds, server, claimed)
                tiles.forEachIndexed { i, copy ->
                    if (copy == null) return@forEachIndexed
                    claimed += copy.id
                    val local = if (i == 0) send.localId else send.localId + ALBUM_PART + i
                    added[copy.id] = local
                    copy.pendingId?.let { added[it] = local }
                }
                matches +=OutboxMatch(send.localId, tiles = tiles)
                continue
            }
            // Its id is the receipt's, or the copy names the receipt (Google's pendingId); failing both (a receipt that could not be read, one lost and
            // settled), an outgoing copy with its words.
            val copy = server.firstOrNull { it.id !in claimed && send.receiptId != null && (it.id == send.receiptId || it.pendingId == send.receiptId) }
                // An album's copy can arrive in stages: the collage drawn from the phone stays until the copy holds every photo (the PC's Outbox does the same).
                ?.takeIf { copy -> send.albumSize == null || copy.isDeleted || copy.attachments.size >= send.albumSize || copy.delivery.sendState?.uppercase()?.startsWith("FAIL") == true }
                ?: server.firstOrNull {
                    it.id !in claimed && send.words && send.status != Status.Failed && it.isOutgoing && it.chatId == send.chatId &&
                        mayBeCopyOf(send, it) && it.text == send.text && inWindow(send, it)
                }
            if (copy != null) {
                claimed += copy.id
                alias(copy.id, send.localId)
                copy.pendingId?.let { alias(it, send.localId) }
                matches += OutboxMatch(send.localId, copy = copy)
            }
        }
        val arrived = matches.filter { it.arrived }.mapTo(HashSet()) { it.localId }
        // After the last lookup (120 s), an album shows what did arrive: only its missing tiles stay Not confirmed yet.
        val behind = sends.filter { it.localId !in arrived && it.status != Status.Unconfirmed }.flatMapTo(HashSet()) { it.receiptIds.orEmpty() }
        return OutboxMatches(matches, added, behind)
    }
}
