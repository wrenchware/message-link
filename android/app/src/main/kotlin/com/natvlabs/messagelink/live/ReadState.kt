package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.ProtocolSession
import com.natvlabs.messagelink.protocol.ServerRefused
import com.natvlabs.messagelink.protocol.SharedKeys
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonPrimitive
import java.time.Instant

/** The service's side of a read: the inbox's live session, a notification's own connection (NotificationActions), or a recording fake in the checks. */
interface ReadService {
    /** Whether the server says [chatId] can be marked read now (chats.canMarkRead). */
    suspend fun canMarkRead(chatId: String): Boolean
    /** Tells the service [chatId] is read up to [messageId]: false when [wanted] said no before it left; ServerRefused or IOException when not taken. */
    suspend fun markRead(chatId: String, messageId: String, explicit: Boolean, wanted: () -> Boolean): Boolean
}

/** A read over one connection of its own, as a notification's or the car's Mark as read makes it (NotificationActions). */
class ConnectionReads(private val connection: com.natvlabs.messagelink.protocol.Connection) : ReadService {
    override suspend fun canMarkRead(chatId: String) =
        connection.call(com.natvlabs.messagelink.protocol.Methods.ChatsCanMarkRead, com.natvlabs.messagelink.protocol.paramsOf(com.natvlabs.messagelink.protocol.ChatIdParams(chatId))).toString().toBoolean()
    override suspend fun markRead(chatId: String, messageId: String, explicit: Boolean, wanted: () -> Boolean): Boolean {
        if (!wanted()) return false
        connection.call(com.natvlabs.messagelink.protocol.Methods.ChatsMarkRead,
            com.natvlabs.messagelink.protocol.paramsOf(com.natvlabs.messagelink.protocol.MarkReadParams(chatId, messageId, admitted = true, explicit = explicit)), mutating = true)
        return true
    }
}

/** The rows of the person's settings a read writes: the inbox's SharedWriter, or a fake. */
interface ReadRows {
    /** Last writer wins (SharedWriter.set). */
    fun set(key: String, value: JsonElement?)
    /** Made over the row read, and made again over another device's (SharedWriter.change); [make] may refuse with EditRefused. */
    fun change(key: String, make: (JsonElement?) -> JsonElement?)
    /** Sends what was written, in the background. */
    fun flush()
}

/** What the inbox does for a read: draw rows again, read a row afresh, and say what is on screen. */
interface ReadHost {
    fun redraw(ids: List<String>)
    fun redrawAll()
    /** [chatId]'s row from the server again (LiveInbox.refreshChat). */
    suspend fun refresh(chatId: String)
    fun row(chatId: String): ChatSummary?
    /** Whether [chatId] is a member of the conversation on screen, in front. */
    fun onScreen(chatId: String): Boolean
    /** Reads the conversation on screen again, as being on it does. */
    suspend fun readOnScreen()
}

/**
 * What the phone shows as read, what each service was told, and the rules between them, on the inbox's own thread:
 * - opening shows a conversation read at once (an early mark), taken back if it is left before the service is told;
 * - a read is told once per newest message, and one the service did not take is taken back;
 * - [graceMs] after a read the service took, its own unread shows again, and a conversation still unread for the same activity is told again once;
 * - a service read privately is told nothing: the read is a read-here mark every device shows (ReadHereMarks), settled once the service catches up;
 * - private reading's choice is written "private" plainly and "not private" only over the row it was chosen against.
 * Mark as read from a notification or the car is the person's own ask, and tells the service even where reading is private ([readAsked]).
 */
class ReadState(
    private val service: ReadService, private val rows: ReadRows, private val host: ReadHost, private val scope: CoroutineScope,
    private val log: (String) -> Unit = {}, private val graceMs: Long = READ_TRUST_GRACE_MS, private val sleep: suspend (Long) -> Unit = { delay(it) },
) {
    /** Conversations read on this phone while the service could not be told, or not yet told, until the activity named: this phone's own read marks. */
    private val readHere = HashMap<String, Instant>()
    // The marks opening puts in readHere before the service is told (a read takes them back and tells it, closing takes back one never told).
    private val shownReadEarly = HashMap<String, Instant>()
    // "chat\nmessage" for each read a service took this run, so a conversation already read is not told the same read on every open.
    private val toldRead = LinkedHashSet<String>()
    // The reads told again because the service still said unread once their grace was over: told again once only, not every 30 s.
    private val retold = LinkedHashSet<String>()

    /** The unread count alone, as the list shows it (ListState.unreadCount) with this phone's marks. */
    fun unreadCount(chat: ChatSummary, view: SharedView?): Int = ListState.unreadCount(chat, view, readHere)

    /** Unread as the list shows it (ListState.unread) with this phone's marks. */
    fun unread(chat: ChatSummary, view: SharedView?): Int = ListState.unread(chat, view, readHere)

    /** The whole verdict as the list shows it (ListState.shown) with this phone's marks. */
    fun shown(chat: ChatSummary, view: SharedView?): ShownUnread = ListState.shown(chat, view, readHere)

    /** Opened in front: [members]' rows show read at once, before the service is told once the page has come. True when one changed. */
    fun openedEarly(members: List<ChatSummary>): Boolean {
        var shown = false
        for (chat in members) {
            val at = chat.lastActivity ?: continue
            if (unreadCount(chat, null) == 0 || readHere[chat.id]?.let { !it.isBefore(at) } == true) continue
            readHere[chat.id] = at
            shownReadEarly[chat.id] = at
            shown = true
        }
        return shown
    }

    /** Left before the service was told: [member] is unread again, as it still is there. True when it had an early mark. */
    fun takeBackEarly(member: String): Boolean {
        val at = shownReadEarly.remove(member) ?: return false
        if (readHere[member] == at) readHere.remove(member)
        return true
    }

    /** One member a read may tell: its row, its service, and its newest message as the phone holds it (null for none). */
    class Member(val chat: ChatSummary, val service: Service, val newestId: String?, val newestAt: Instant?, val held: Boolean)

    /** Whether a read is going ahead: an automatic read of a conversation with a copy older than the server's ([stale] members) waits for its page. */
    fun begin(members: List<String>, explicit: Boolean, stale: Int): Boolean {
        // A conversation drawn from its cached copy is read once its page has come, so it is not read up to an older message.
        // Asked for by name (Mark all read), one not read since the last connection is read up to the list's own newest line:
        // held back, it would stay unread however often it is asked.
        // Logged, so a conversation left unread on screen can be told from one read.
        if (!explicit && stale > 0) { log("live read held back reason=stale members=$stale"); return false }
        // The mark opening showed is the phone's alone: without taking it back here the service would look read already and never be told.
        members.forEach(::takeBackEarly)
        return true
    }

    /** One conversation a Mark as read from a notification or the car tells ([readAsked]), up to [messageId]: for a merge, each member with something to tell. */
    data class Ask(val chatId: String, val messageId: String)

    /** How a read ended:[redraw] the conversation once more; [left] the person left before it went, and nothing after it is done. */
    class Told(val redraw: Boolean, val left: Boolean)

    /**
     * Reads [members] (unread first) up to each one's newest message: shown read here at once, then told to the service, or, where [view] says it is
     * read privately, written as a read-here mark under [profile] for every device. [wanted] is asked again before each call: a read decided before a
     * wait (the connection, canMarkRead) is not made if the person has left.
     */
    suspend fun read(members: List<Member>, view: SharedView, profile: String?, explicit: Boolean, wanted: () -> Boolean = { true }): Told {
        var redraw = false
        for (member in members.sortedByDescending { unread(it.chat, view) }) {
            val chat = member.chat
            // One already read here is still told once per message while its page is open, as the PC does: the phone's copy can
            // say read while the service still says unread (Messenger's web can keep a conversation unread that the server shows
            // read), and only a read the service takes clears it there. A conversation never opened has nothing on screen to be
            // read through.
            val alreadyRead = isRead(chat, unread(chat, view))
            if (alreadyRead && !member.held) continue
            val newest = member.newestId ?: continue
            val told = chat.id + "\n" + newest
            if (alreadyRead && told in toldRead) continue
            if (!wanted()) return Told(redraw, left = true)
            val at = chat.lastActivity ?: member.newestAt ?: continue
            val before = readHere[chat.id]
            readHere[chat.id] = at
            host.redraw(listOf(chat.id))
            // A read the service did not take is not shown, as on the PC: the row goes back to the service's answer.
            fun notTaken() {
                if (readHere[chat.id] != at) return
                if (before != null) readHere[chat.id] = before else readHere.remove(chat.id)
                redraw = true
                log("live read not taken service=${wordOf(member.service)}")
            }
            if (view.readsPrivately(wordOf(member.service))) {
                // Read here and not told: every device shows it read until something newer arrives (ReadHereMarks), as the PC marks it.
                // Written only when it moves the mark: the row is every conversation's, and every device reads it again on each write.
                if (view.readHere[chat.id]?.let { it >= at } != true) profile?.let { me ->
                    rows.change(ReadHereEdits.key(me)) { ReadHereEdits.mark(it, chat.id, at) }
                    rows.flush()
                }
                continue
            }
            try {
                if (member.service != Service.GoogleMessages && !service.canMarkRead(chat.id)) { notTaken(); continue }
                // Asked again right before the mark leaves, on whichever connection takes it: the person may have left while it waited for one.
                if (!service.markRead(chat.id, newest, explicit, wanted)) { notTaken(); host.redraw(listOf(chat.id)); return Told(redraw, left = true) }
                if (toldRead.size >= KEPT_READS) toldRead.remove(toldRead.first())
                toldRead += told
                trustServiceAfterGrace(chat.id, at, told, member.service)
            } catch (e: ServerRefused) {
                notTaken()
            } catch (e: java.io.IOException) {
                notTaken()
            }
        }
        return Told(redraw, left = false)
    }

    /**
     * Once a read the service took has had [graceMs], the service's own unread shows again (the PC's ReadTrustGrace):
     * otherwise a read the service took and then lost would stay read on the phone until something newer came, while the
     * service's own app keeps it unread. One still unread for the same activity is told again when next read, and at once,
     * once only, if it is on screen.
     */
    private fun trustServiceAfterGrace(chatId: String, at: Instant, told: String, service: Service) = scope.launch {
        sleep(graceMs)
        if (readHere[chatId] != at) return@launch
        // The row may be the copy from before the read, if the service announced nothing after taking it, so it is asked for once more. Not
        // Instagram's (as on the PC): asking is a request to Instagram, and its read already announced the conversation.
        if (service != Service.Instagram) host.refresh(chatId)
        if (readHere[chatId] != at) return@launch
        readHere.remove(chatId)
        val chat = host.row(chatId)
        host.redrawAll()
        if (chat == null || chat.unreadCount <= 0 || chat.lastActivity?.isAfter(at) == true) return@launch
        log("live read not kept service=${wordOf(service)}")
        toldRead -= told
        if (host.onScreen(chatId) && retold.add(told)) {
            if (retold.size > KEPT_READS) retold.remove(retold.first())
            host.readOnScreen()
        }
    }

    /**
     * Read-here marks the service has caught up with go, for every device (ReadHereMarks.Settle): a conversation the service itself reports with nothing
     * unread, and whose newest activity is not before the mark (a copy older than a read made elsewhere since says nothing). Written only when one goes.
     */
    fun settle(view: SharedView, profile: String?) {
        val me = profile ?: return
        val marks = view.readHere
        if (marks.isEmpty()) return
        val settled = marks.filter { (id, at) ->
            host.row(id)?.let { chat -> chat.unreadCount <= 0 && chat.lastActivity?.let { !it.isBefore(at) } == true } == true
        }
        if (settled.isEmpty()) return
        rows.change(ReadHereEdits.key(me)) { ReadHereEdits.drop(it, settled) }
        rows.flush()
    }

    /**
     * The private reading choice for [service], for every device (the PC's Settings › Private reading). "Not private" lets the service see what is
     * read, so it goes only over the row it was chosen against, as the PC writes it (SharedPrivateReading): another device's later "private" wins, and
     * one chosen offline days ago never undoes it. Never made again. A "private" chosen after it goes whatever becomes of this one (SharedWriter.set
     * writes a plain write over a change not sent yet).
     */
    fun choosePrivateReading(profile: String, service: Service, private: Boolean) {
        val key = privateReadingKey(profile, wordOf(service))
        if (private) return rows.set(key, JsonPrimitive(true))
        var made = false
        rows.change(key) {
            if (made) throw EditRefused(SharedWriter.CHANGED_ELSEWHERE)
            made = true
            JsonPrimitive(false)
        }
    }

    companion object {
        /** How long a read the service took shows read whatever the service says next: long enough for its unread to catch up (Voice lists every 10 s). */
        const val READ_TRUST_GRACE_MS = 30_000L
        private const val KEPT_READS = 2000

        private fun privateReadingKey(profile: String, word: String) = SharedKeys.keyOf(profile, SharedKeys.Preferences, SharedKeys.PrivateReadingRowPrefix + word)

        /**
         * Private reading's kept writes, brought to the kinds this version writes: "private" plain, "not private" only over
         * its row. A kept plain "not private" (it would undo another device's "private") is let go and the server's row
         * shows. A kept conditional "private" (it would be lost with a refused "not private") goes plain, under a new id as
         * its shape changed.
         */
        fun privateReadingKept(kept: List<SharedWriter.Kept>, profile: String?): List<SharedWriter.Kept> {
            val keys = profile?.let { p -> SharedKeys.PrivateReadingWords.map { privateReadingKey(p, it) }.toSet() } ?: return kept
            return kept.mapNotNull { k ->
                when {
                    k.key !in keys -> k
                    k.value == JsonPrimitive(true) && (k.cas || k.create) ->
                        k.copy(cas = false, create = false, ifRev = null, epoch = null, sent = false, opId = ProtocolSession.newOperationId())
                    k.value == JsonPrimitive(false) && !k.cas -> null
                    else -> k
                }
            }
        }

        /**
         * Whether a read has nothing to tell [chat], [unread] being its unread as the list shows it: the service itself may still keep it marked unread
         * (Messenger's web can). One rule for the phone's open ([read]) and the car's Mark as read on a merge (CarConversations).
         */
        fun isRead(chat: ChatSummary, unread: Int) = unread == 0 && !chat.isMarkedUnread

        /**
         * Mark as read from a notification or the car: the person's own ask, so it tells the service even where reading is private, as the PC's
         * notification does, and leaves the server's own check that the service can take it to the server (admitted, explicit). Once, never asked again
         * later: a late read could take in what arrived since. [asks] in turn: one the server refuses leaves the rest told, as [read] goes on past it, and
         * is thrown once they are, so the read is not taken; a connection that fails stops it. What reading clears (ReadClears) follows on the same
         * connection, by its caller.
         */
        suspend fun readAsked(service: ReadService, asks: List<Ask>) {
            var refused: ServerRefused? = null
            for (ask in asks) {
                try {
                    service.markRead(ask.chatId, ask.messageId, explicit = true) { true }
                } catch (e: ServerRefused) {
                    refused = refused ?: e
                }
            }
            refused?.let { throw it }
        }
    }
}
