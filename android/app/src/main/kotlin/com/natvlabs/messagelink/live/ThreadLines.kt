package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.Person

/**
 * What the diary says of the conversation on screen changing between two publishings, and of rows whose newest message
 * came from somewhere else: kinds, counts and minutes only, never words, names or ids. The swaps a person sees (the
 * service's summary standing in for a message and then giving way to it, a sender drawn and taken away, rows that go) each
 * say so, beside the ordinary arrivals and receipts.
 */
internal object ThreadLines {
    /**
     * How the thread changed, each field a kind or a count; [sender], [side] and [route] only when the newest is the same message (or its stand-in's).
     * [changedOther]: messages drawn again in place for anything but their receipt, readers or reactions (a photo sharpening or read again, a link card
     * turning words into a card, a deletion, an edit, a reply, a time, an older message's sender).
     */
    class Change(
        val rows: String, val newest: String, val landed: Int, val gone: Int, val sender: String?, val side: String?, val route: String?,
        val statusMoved: Int, val readersMoved: Int, val reactionsChanged: Int, val changedOther: Int, val lead: String, val fresh: String,
        /** What changed in those messages, by part and count ("body:48,time:2"); empty when none did. */
        val otherKinds: String = "",
    ) {
        /**
         * Something drawn gave way to another version of itself, rather than more being added to it: said whatever brought
         * it. A message changed in place for anything but its receipt, readers or reactions is one (the photo that sharpens,
         * the link that becomes a card).
         */
        val swapped get() = newest == STAND_IN_TO_REAL || newest == REAL_TO_STAND_IN || gone > 0 || changedOther > 0 || lead != SAME ||
            sender != null && sender != SAME || side != null && side != SAME || route != null && route != SAME
    }

    /**
     * A thread that ends with the service's summary after held messages of the same conversation: the stretch between them is not drawn yet. One gap is told
     * from another by the two messages it lies between, but only [behindMin] is ever said: not a data class, so no id reaches a line by its toString.
     */
    class Gap(private val standIn: String, private val held: String, val behindMin: Long) {
        override fun equals(other: Any?) = other is Gap && other.standIn == standIn && other.held == held && other.behindMin == behindMin
        override fun hashCode() = (standIn.hashCode() * 31 + held.hashCode()) * 31 + behindMin.hashCode()
        override fun toString() = "Gap(behind_min=$behindMin)"
    }

    /** How [after] differs from [before], the same conversation published twice; null when nothing the thread draws changed. */
    fun compare(before: Chat, after: Chat): Change? {
        val a = before.messages
        val b = after.messages
        val leadA = leadOf(before)?.service?.name ?: NONE
        val leadB = leadOf(after)?.service?.name ?: NONE
        val lead = if (leadA == leadB) SAME else "$leadA>$leadB"
        val fresh = "${yes(before.fresh)}>${yes(after.fresh)}"
        // The same messages (same keeps a list that did not change as the very list): nothing in them to compare.
        if (a === b) {
            if (lead == SAME && before.fresh == after.fresh) return null
            return Change("${a.size}>${b.size}", SAME, 0, 0, SAME, SAME, SAME, 0, 0, 0, 0, lead, fresh)
        }
        // The newest from the server, as gapOf picks it: a send on its way is drawn after a stand-in that is still there, and
        // is neither (counted, it would make a stand-in look replaced).
        val newestA = a.lastOrNull(::fromServer)
        val newestB = b.lastOrNull(::fromServer)
        val was = HashMap<String, Message>(a.size * 2)
        for (m in a) was[m.id] = m
        var matched = 0
        var landed = 0
        var statusMoved = 0
        var readersMoved = 0
        var reactionsChanged = 0
        var changedOther = 0
        val otherKinds = HashMap<String, Int>()
        // Whether the newest before is still drawn: a stand-in still there has given way to nothing.
        var newestAStays = false
        for (m in b) {
            val old = was[m.id]
            if (old == null) {
                if (m.scheduledFor == null && (newestA == null || m.time.isAfter(newestA.time))) landed++
                continue
            }
            matched++
            if (old === newestA) newestAStays = true
            // A message that did not change is the object it was (same).
            if (old === m) continue
            val status = old.status != m.status
            val readers = !sameReaders(old.readBy, m.readBy)
            val reactions = old.reactions != m.reactions
            if (status) statusMoved++
            if (readers) readersMoved++
            if (reactions) reactionsChanged++
            if (!status && !readers && !reactions) changedOtherwise(old, m)?.let { kind -> changedOther++; otherKinds[kind] = (otherKinds[kind] ?: 0) + 1 }
        }
        // Each list holds an id once (mergedMessages drops a second).
        val gone = a.size - matched
        val newest = if (newestA?.id == newestB?.id) SAME else if (newestA == null || newestB == null) OTHER else when {
            standIn(newestA) && !standIn(newestB) && !newestAStays -> STAND_IN_TO_REAL
            !standIn(newestA) && standIn(newestB) && !newestAStays -> REAL_TO_STAND_IN
            was[newestB.id] == null && !standIn(newestB) -> "landed"
            else -> OTHER
        }
        // Who wrote the newest, which side it is on and how it went, where it is the same message drawn again (or the message its stand-in stood for).
        val same = newestA != null && newestB != null && (newest == SAME || newest == STAND_IN_TO_REAL)
        val sender = if (!same) null else senderChange(newestA!!.sender, newestB!!.sender)
        val side = if (!same) null else if (newestA!!.outgoing == newestB!!.outgoing) SAME else if (newestB.outgoing) "in>out" else "out>in"
        val route = if (!same) null else if (newestA!!.route == newestB!!.route) SAME else "${newestA.route?.name ?: NONE}>${newestB.route?.name ?: NONE}"
        val change = Change("${a.size}>${b.size}", newest, landed, gone, sender, side, route, statusMoved, readersMoved, reactionsChanged, changedOther, lead,
            fresh, otherKinds.entries.sortedWith(compareByDescending<Map.Entry<String, Int>> { it.value }.thenBy { it.key }).joinToString(",") { "${it.key}:${it.value}" })
        // No newest on either side (only sends on their way, or nothing) has no sender, side or route to have changed.
        val nothing = a.size == b.size && newest == SAME && landed == 0 && gone == 0 && (sender ?: SAME) == SAME && (side ?: SAME) == SAME &&
            (route ?: SAME) == SAME &&
            statusMoved == 0 && readersMoved == 0 && reactionsChanged == 0 && changedOther == 0 && lead == SAME && before.fresh == after.fresh
        return if (nothing) null else change
    }

    /** One fixed-format line: `thread changed why=<why> service=<service|merged> rows=<a>><b> newest=<kind> landed=N gone=N ... since_open_ms=N`. */
    fun line(change: Change, why: String, service: String, sinceOpenMs: Long): String = buildString {
        append("thread changed why=").append(why).append(" service=").append(service).append(" rows=").append(change.rows)
        append(" newest=").append(change.newest).append(" landed=").append(change.landed).append(" gone=").append(change.gone)
        change.sender?.let { append(" sender=").append(it) }
        change.side?.let { append(" side=").append(it) }
        change.route?.let { append(" route=").append(it) }
        append(" status_moved=").append(change.statusMoved).append(" readers_moved=").append(change.readersMoved)
        append(" reactions_changed=").append(change.reactionsChanged).append(" changed_other=").append(change.changedOther)
        append(" lead=").append(change.lead).append(" fresh=").append(change.fresh)
        append(" since_open_ms=").append(sinceOpenMs)
        // Last, so every field before it keeps its place in each line.
        if (change.otherKinds.isNotEmpty()) append(" changed_kinds=").append(change.otherKinds)
    }

    /** The line for [after] against [before], or null when nothing in the thread changed. */
    fun describe(before: Chat, after: Chat, why: String, sinceOpenMs: Long): String? =
        compare(before, after)?.let { line(it, why, serviceWord(after), sinceOpenMs) }

    /**
     * Whether a change made for [why] is written: every change while the conversation opens, comes back after a connection or a push, or leaves (each
     * step there is one a person watches); otherwise only a swap, not an ordinary arrival or receipt, which would be most of the day's lines.
     */
    fun worthWriting(change: Change, why: String): Boolean = why.startsWith("open_") || why in ALWAYS || change.swapped

    /** The service a row's line names: its one service, or merged. */
    fun serviceWord(chat: Chat): String = if (chat.merged) "merged" else chat.members.firstOrNull()?.service?.name ?: NONE

    /**
     * The gap a thread ends with: its newest message from the server (scheduled ones and sends on their way, drawn after it, aside) the service's summary,
     * after held messages of the same conversation and newer than the last of them. [Gap.behindMin] is the whole minutes between that message and it.
     */
    fun gapOf(chat: Chat): Gap? {
        val messages = chat.messages
        val last = messages.indexOfLast(::fromServer)
        if (last < 0) return null
        val summary = messages[last]
        if (!standIn(summary)) return null
        for (i in last - 1 downTo 0) {
            val held = messages[i]
            if (held.chatId != summary.chatId || held.scheduledFor != null) continue
            if (standIn(held) || !summary.time.isAfter(held.time)) return null
            return Gap(summary.id, held.id, java.time.Duration.between(held.time, summary.time).toMinutes())
        }
        return null
    }

    fun gapLine(gap: Gap, why: String) = "thread gap why=$why behind_min=${gap.behindMin}"

    /** `merge route changed ...` when the member the merge sends through (Chat.automaticRoute) is another conversation; null otherwise. */
    fun routeLine(before: Chat, after: Chat, why: String, staleMembers: Int): String? {
        if (!after.merged) return null
        val a = leadOf(before)
        val b = leadOf(after)
        if (a?.chatId == b?.chatId) return null
        return "merge route changed from=${a?.service?.name ?: NONE} to=${b?.service?.name ?: NONE} why=$why stale_members=$staleMembers"
    }

    private fun leadOf(chat: Chat) = if (chat.members.isEmpty()) null else chat.automaticRoute

    /** `live row source changed why=<why> rows=N <from>><to>=<n> ...`, the most frequent first, from each change's count. */
    fun sourceLine(why: String, moved: Map<String, Int>): String =
        "live row source changed why=$why rows=${moved.values.sum()} " +
            moved.entries.sortedWith(compareByDescending<Map.Entry<String, Int>> { it.value }.thenBy { it.key }).joinToString(" ") { "${it.key}=${it.value}" }

    /** The service's summary under an id of its own, standing in for a message (StandIns). */
    fun standIn(message: Message) = StandIns.isStandIn(message.id) || StandIns.isStandIn(message.sourceId)

    // A message the server has, rather than one kept to send later or a send on its way (whose id is still the phone's own until its receipt).
    private fun fromServer(message: Message) = message.scheduledFor == null && !(message.sourceId ?: message.id).startsWith("local:")

    // Who wrote it, by who they are and the name drawn: a face read again under a new address is the same sender.
    private fun senderChange(a: Person?, b: Person?) = when {
        samePerson(a, b) -> SAME
        a == null -> "none>person"
        b == null -> "person>none"
        else -> OTHER
    }

    private fun samePerson(a: Person?, b: Person?) = a?.id == b?.id && a?.name == b?.name

    // The same readers, by who they are: their faces are built again from the addresses each publishing reads, and a new address is no reader moving.
    private fun sameReaders(a: List<Person>, b: List<Person>): Boolean {
        if (a === b) return true
        if (a.size != b.size) return false
        for (i in a.indices) if (a[i].id != b[i].id) return false
        return true
    }

    /**
     * A message drawn again in place (status, readers and reactions as they were) for something else in it: its body (a photo, its picture or whether it
     * can be read, a link card), a deletion, an edit, a reply, its time or its sender. Faces read again under new addresses alone, of its sender or its
     * readers, are not (senderChange holds the same): the same people, drawn the same. Nor is what the service said of its delivery, which only the Info
     * sheet draws: a group's delivered count moving is a receipt, not a swap.
     */
    private fun changedOtherwise(old: Message, new: Message): String? {
        val readerFaces = old.readBy != new.readBy
        val senderFace = old.sender != new.sender && samePerson(old.sender, new.sender)
        val delivery = old.delivery != new.delivery
        // Only when one of those differs: the message with them put in, compared again (rare, and only for a message that changed).
        val was = if (!readerFaces && !senderFace && !delivery) old
            else old.copy(readBy = new.readBy, sender = if (senderFace) new.sender else old.sender, delivery = new.delivery)
        return if (was == new) null else kindOf(was, new)
    }

    /**
     * Which part of a message changed in place, the first found, by name only: whether a page over a copy kept on the phone
     * redraws a thread's photos or only a field the bubble never shows (on the emulator, 50 of 57 changed on one open).
     */
    private fun kindOf(old: Message, new: Message): String = when {
        old.body::class != new.body::class -> "body_kind"
        old.body != new.body -> "body"
        old.time != new.time -> "time"
        old.sender != new.sender -> "sender"
        old.replyTo != new.replyTo -> "reply"
        old.edited != new.edited -> "edited"
        old.note != new.note -> "note"
        old.route != new.route -> "route"
        old.outgoing != new.outgoing -> "side"
        old.chatId != new.chatId -> "chat"
        old.sourceId != new.sourceId -> "source"
        old.scheduled != new.scheduled || old.scheduledFor != new.scheduledFor -> "scheduled"
        old.service != new.service -> "service"
        else -> "other"
    }

    private fun yes(value: Boolean) = if (value) "yes" else "no"

    // The reasons whose every change is written (worthWriting).
    private val ALWAYS = setOf("reconnect", "catch_up", "push", "close", "let_go")
    private const val SAME = "same"
    private const val OTHER = "other"
    private const val NONE = "none"
    private const val STAND_IN_TO_REAL = "stand_in>real"
    private const val REAL_TO_STAND_IN = "real>stand_in"
}
