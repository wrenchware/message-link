package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.DraftReply
import com.natvlabs.messagelink.model.NotSent
import com.natvlabs.messagelink.model.Status
import com.natvlabs.messagelink.protocol.AttachmentCaptionSupport
import com.natvlabs.messagelink.protocol.ErrorCodes
import com.natvlabs.messagelink.protocol.NoConnectionInTime
import com.natvlabs.messagelink.protocol.OpState
import com.natvlabs.messagelink.protocol.OpStatus
import com.natvlabs.messagelink.protocol.OutcomeUnknown
import com.natvlabs.messagelink.protocol.ProtocolError
import com.natvlabs.messagelink.protocol.SendPermission
import com.natvlabs.messagelink.protocol.SendReceipt
import com.natvlabs.messagelink.protocol.ServerRefused
import com.natvlabs.messagelink.protocol.WireJson
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.yield
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.Timeout
import java.time.Instant

/**
 * A send from Send until it is settled (Sends), through its ports alone: an in-memory server, store and inbox, with every wait over at once. No sample
 * server and no whole inbox. Run by android/Test-Protocol.ps1.
 */
class SendsTest {
    @get:Rule val timeout: Timeout = Timeout.seconds(10)

    private val at = Instant.parse("2026-11-26T12:00:00Z")
    private val chat = "messenger:sam"

    /** The server: what each text send does after it is written down as leaving, and what its journal says. */
    private class Server : SendPort {
        val asked = ArrayList<String>()
        var answer: (PendingSend) -> SendReceipt = { SendReceipt(it.chatId, "r-" + it.operationId) }
        var journal: (String) -> OpStatus = { OpStatus(OpState.Unknown) }
        val dismissed = ArrayList<String>()
        override suspend fun sendText(send: PendingSend, leaving: suspend () -> Unit): SendReceipt {
            leaving()
            asked += send.operationId
            return answer(send)
        }
        override suspend fun status(operationId: String) = journal(operationId)
        override suspend fun dismiss(ask: String, operationId: String, by: Instant) { dismissed += operationId }
    }

    private class Store : InboxMemory {
        var sends: List<KeptSend> = emptyList()
        var fails = false
        /** Each write waits for it, where set; [order] has "written" for each one that lands. */
        @Volatile var gate: java.util.concurrent.CountDownLatch? = null
        var order: MutableList<String>? = null
        override fun readHead(): Remembered? = null
        override fun read(): Remembered? = null
        override fun write(remembered: Remembered) {}
        override fun forget() {}
        override fun readSends() = sends
        override fun writeSends(kept: List<KeptSend>) {
            gate?.await()
            check(!fails) { "disk" }
            sends = kept
            order?.add("written")
        }
        /** A Send later's Not sent files, by operation. */
        val files = java.util.concurrent.ConcurrentHashMap<String, List<com.natvlabs.messagelink.model.OutgoingFile>>()
        /** How many times a Not sent file's bytes were read. */
        @Volatile var fileReads = 0
        override fun readNotSentFiles(operationId: String) = files[operationId].also { fileReads++ }
        override fun hasNotSentFiles(operationId: String) = files.containsKey(operationId)
        @Volatile var failFiles = false
        override fun writeNotSentFiles(operationId: String, files: List<com.natvlabs.messagelink.model.OutgoingFile>) { check(!failFiles) { "disk" }; this.files[operationId] = files }
        override fun keepNotSentFiles(operationIds: Set<String>) { files.keys.retainAll(operationIds) }
    }

    /** The drafts the words come back to: filed unless [files] is false, and kept on the phone unless [keeps] is. [order] has "kept" once they are. */
    private class Drafts(val order: MutableList<String>) : DraftReturns {
        val given = ArrayList<Pair<String, String>>()
        var files = true
        var keeps = true
        override suspend fun giveBack(listId: String, chatId: String, text: String, reply: DraftReply?, via: String?): DraftBack {
            if (!files) return DraftBack.NotFiled
            given += listId to text
            if (!keeps) return DraftBack.NotKept
            order += "kept"
            return DraftBack.Kept
        }
        override suspend fun ready() {}
    }

    /** [order] has each notice as it is said. */
    private class Inbox(val order: MutableList<String>) : SendHost {
        val notices = ArrayList<String>()
        val aliases = HashMap<String, String>()
        override fun publish(ids: List<String>, why: String) {}
        override fun publishAll(why: String) {}
        override fun notice(words: String) { notices += words; order += words }
        override fun outgoingHeld(chatId: String) = emptySet<String>()
        override fun alias(id: String, local: String) { aliases[id] = local }
        override fun shownId(real: String) = aliases[real] ?: real
        override fun forgetPictures(send: PendingSend) {}
        /** The rows whose pictures are drawn from the phone's bytes now. */
        val held = ArrayList<String>()
        override fun holdPictures(send: PendingSend) { held += send.localId }
        /** Each row's file as its row would read it, drawn or opened. */
        val shelved = HashMap<String, ShelvedFile>()
        override fun shelve(send: PendingSend, source: ShelvedFile) { shelved[send.localId] = source }
        override suspend fun lookUp(chatId: String, ids: List<String>) = false
        val matchedSends = ArrayList<String>()
        override fun matched(send: PendingSend, match: OutboxMatch) { matchedSends += send.localId }
    }

    private class World(scope: CoroutineScope, kept: List<KeptSend> = emptyList(), keptFiles: Map<String, List<com.natvlabs.messagelink.model.OutgoingFile>> = emptyMap()) {
        val server = Server()
        val order = java.util.Collections.synchronizedList(ArrayList<String>())
        val store = Store().also { it.sends = kept; it.order = order; it.files.putAll(keptFiles) }
        val inbox = Inbox(order)
        val drafts = Drafts(order)
        val log = ArrayList<String>()
        // Every wait is over at once: the schedules run on no time at all.
        val files = FileServer()
        val sends = Sends(server, OutgoingFiles(files, clock = { 0L }), inbox, drafts, store, scope, { log += it }, sleep = {}).apply { confirmationMillis = 1_000 }
    }

    private fun text(local: String = "local:1", operation: String = "op-1", words: String = "Home by six") =
        PendingSend(local, chat, words, null, at, operation, deadline = at.plusSeconds(600))

    private suspend fun World.pressed(send: PendingSend): PendingSend { sends.pending += send; sends.deliver(send); return send }

    private suspend fun until(what: String, condition: () -> Boolean) {
        try { withTimeout(5_000) { while (!condition()) { yield(); delay(5) } } } catch (e: Exception) { throw AssertionError("never: $what", e) }
    }

    /** A send is written down as possibly gone before it is asked, and the receipt keeps it Sending, shown under its row's id. */
    @Test
    fun aSendIsWrittenDownBeforeItCanLeave() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        w.server.answer = { send ->
            assertTrue("written down as leaving before it was asked", w.store.sends.single().let { it.left && it.operationIds == listOf(send.operationId) })
            SendReceipt(send.chatId, "r-1")
        }
        val send = w.pressed(text())
        assertEquals(Status.Sending, send.status)
        assertEquals("local:1", w.inbox.aliases["r-1"])
        assertTrue(send.answered)
        until("the kept record goes") { w.store.sends.isEmpty() }
        w.sends.pending.clear()
    }

    /** A send that cannot be written down is never asked: its words go back to the draft, said once. */
    @Test
    fun aSendThatCannotBeWrittenDownIsNotAsked() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        w.store.fails = true
        w.pressed(text())
        assertEquals(emptyList<String>(), w.server.asked)
        assertEquals(listOf(chat to "Home by six"), w.drafts.given)
        assertEquals("said once, after the words are kept in the draft", listOf("kept", LiveInbox.COULD_NOT_KEEP), w.order)
        assertTrue(w.sends.pending.isEmpty())
    }

    /**
     * A send that can't be written down, whose draft can't be filed either, is Not sent on its row with why and Retry: no notice says its words are
     * in the draft, and its row is kept as any refusal's is once the phone can write.
     */
    @Test
    fun aSendThatCannotBeWrittenDownNorFiledIsNotSentOnItsRow() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        w.store.fails = true
        w.drafts.files = false
        val send = w.pressed(text())
        assertEquals(emptyList<String>(), w.server.asked)
        assertEquals(Status.Failed, send.status)
        assertEquals(NotSent(LiveInbox.COULD_NOT_KEEP_TO_SEND, canRetry = true, canEdit = true, sendId = "local:1"), w.sends.notSentOf(send))
        assertEquals("the row is the only report", emptyList<String>(), w.inbox.notices)
        w.store.fails = false
        w.sends.keepSends()
        assertEquals(listOf(LiveInbox.COULD_NOT_KEEP_TO_SEND), w.store.sends.map { it.refused })
        w.sends.pending.clear()
    }

    /**
     * A send the app ended before it left, whose draft can't be filed at the next start, is Not sent on its row for that reason, with Retry. Nothing
     * says its words are back, and the start after it shows the same row again rather than trying the draft and saying so again.
     */
    @Test
    fun aSendThatNeverLeftIsNotSentWhereItsDraftCantTakeIt() = runBlocking {
        val w = World(this, listOf(KeptSend(listOf("op-never"), chat, chat, "Never asked", at)))
        w.drafts.files = false
        w.sends.recallSends()
        until("Not sent on its row") { w.sends.pending.singleOrNull()?.status == Status.Failed }
        val row = w.sends.pending.single()
        assertEquals(NotSent(LiveInbox.NOT_SENT_CLOSED, canRetry = true, canEdit = true, sendId = row.localId), w.sends.notSentOf(row))
        until("kept as its row") { w.store.sends.singleOrNull()?.refused == LiveInbox.NOT_SENT_CLOSED }
        assertEquals("the row is the only report", emptyList<String>(), w.inbox.notices)
        val next = World(this, w.store.sends)
        next.sends.recallSends()
        val again = next.sends.pending.single()
        assertEquals(NotSent(LiveInbox.NOT_SENT_CLOSED, canRetry = true, canEdit = true, sendId = again.localId), next.sends.notSentOf(again))
        repeat(20) { yield() }
        assertEquals("nothing said at the next start", emptyList<String>(), next.inbox.notices)
        assertEquals(emptyList<Pair<String, String>>(), w.drafts.given + next.drafts.given)
        assertEquals("nothing sent", emptyList<String>(), w.server.asked + next.server.asked)
        w.sends.pending.clear()
        next.sends.pending.clear()
    }

    /** Words the draft takes but the phone can't keep there are not said to be back: they stay Not sent on their row too, a copy too many rather than none. */
    @Test
    fun wordsInADraftThePhoneCantKeepAreNotSaidToBeBack() = runBlocking {
        val w = World(this, listOf(KeptSend(listOf("op-never"), chat, chat, "Never asked", at)))
        w.drafts.keeps = false
        w.sends.recallSends()
        until("Not sent on its row") { w.sends.pending.singleOrNull()?.status == Status.Failed }
        assertEquals(listOf(chat to "Never asked"), w.drafts.given)
        assertEquals(emptyList<String>(), w.inbox.notices)
        w.sends.pending.clear()
    }

    /**
     * Words of a Send later the server refused, whose draft can't be filed: a Not sent row with the server's reason, Edit and Remove, and no Retry, which
     * would send at once what was meant for a set time. Kept as such, so a next start shows it the same; Edit then puts the words in the draft.
     */
    @Test
    fun aRefusedSendLatersWordsAreANotSentRowWithoutRetry() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        w.drafts.files = false
        assertTrue("kept on the phone", w.sends.notScheduled(LaterWords(chat, chat, "At nine", null), null, notice = "Too far ahead", reason = "Too far ahead"))
        val row = w.sends.pending.single()
        assertEquals(NotSent("Too far ahead", canRetry = false, canEdit = true, sendId = row.localId), w.sends.notSentOf(row))
        assertEquals("the row is the only report", emptyList<String>(), w.inbox.notices)
        assertEquals(listOf("Too far ahead" to true), w.store.sends.map { it.refused to it.sendLater })
        w.sends.retrySend(row.localId).join()
        assertEquals("Retry sends nothing", emptyList<String>(), w.server.asked)
        val next = World(this, w.store.sends)
        next.sends.recallSends()
        val again = next.sends.pending.single()
        assertEquals(NotSent("Too far ahead", canRetry = false, canEdit = true, sendId = again.localId), next.sends.notSentOf(again))
        next.sends.editNotSent(again.localId).join()
        assertEquals(listOf(chat to "At nine"), next.drafts.given)
        assertTrue(next.sends.pending.isEmpty())
        until("its record gone") { next.store.sends.isEmpty() }
        assertEquals(emptyList<String>(), next.server.asked)
        w.sends.pending.clear()
    }

    /**
     * Photos and files of a Send later that will not go: each a Not sent row of its own with the server's reason, Remove and no Retry or Edit.
     * Kept with their bytes, so a next start draws them the same; Remove lets the record and the bytes go.
     */
    @Test
    fun aRefusedSendLatersFilesAreNotSentRowsKeptWithTheirBytes() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        val photo = com.natvlabs.messagelink.model.OutgoingFile("garden.png", "image/png", ByteArray(64) { 7 }, 640, 480)
        assertTrue("kept on the phone", w.sends.filesNotScheduled(LaterFiles(chat, chat, listOf(photo)), "Too far ahead"))
        val row = w.sends.pending.single()
        assertEquals(NotSent("Too far ahead", canRetry = false, canEdit = false, sendId = row.localId), w.sends.notSentOf(row))
        assertEquals(listOf(row.localId), w.inbox.held)
        assertEquals(listOf(true to "Too far ahead"), w.store.sends.map { it.notSentFile to it.refused })
        assertEquals(setOf(row.operationId), w.store.files.keys)
        w.sends.retrySend(row.localId).join()
        assertEquals("Retry sends nothing", Status.Failed, row.status)
        val next = World(this, w.store.sends, w.store.files)
        next.sends.recallSends()
        val again = next.sends.pending.single()
        // Drawn from its record alone: no bytes read at start.
        assertEquals(0, next.store.fileReads)
        assertEquals(listOf("garden.png", "image/png", "64", "640x480"), again.file!!.let { listOf(it.name, it.mimeType, it.length.toString(), "${it.width}x${it.height}") })
        assertEquals(NotSent("Too far ahead", canRetry = false, canEdit = false, sendId = again.localId), next.sends.notSentOf(again))
        assertTrue("read from the shelf when drawn", photo.bytes.contentEquals(next.inbox.shelved.getValue(again.localId).file()!!.bytes))
        next.sends.dismissSend(again.localId).join()
        until("its record and bytes gone") { next.store.sends.isEmpty() && next.store.files.isEmpty() }
        w.sends.pending.clear()
    }

    /**
     * A Send later's file whose bytes can't be written is shown on its row but never recorded, and said not kept. One recorded whose bytes can't be read at
     * the next start is still drawn, by its name, and says so once it is drawn or opened, with Remove: its record and bytes stay as
     * they were until Remove lets both go.
     */
    @Test
    fun aNotSentFileIsRecordedOnlyWithItsBytes() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        val photo = com.natvlabs.messagelink.model.OutgoingFile("garden.png", "image/png", ByteArray(64) { 7 }, 640, 480)
        w.store.failFiles = true
        assertFalse(w.sends.filesNotScheduled(LaterFiles(chat, chat, listOf(photo)), "Too far ahead"))
        assertEquals(1, w.sends.pending.size)
        assertTrue("never recorded", w.store.sends.isEmpty())
        w.sends.pending.clear()
        val record = KeptSend(listOf("op-unread"), chat, chat, "", at, refused = "Too far ahead", sendLater = true, notSentFile = true, fileName = "garden.png",
            fileType = "image/png", fileSize = 64, fileWidth = 640, fileHeight = 480)
        val next = World(this, listOf(record), mapOf("op-unread" to listOf(photo, photo)))
        next.sends.recallSends()
        assertEquals("Too far ahead", next.sends.pending.single().reason)
        val drawn = next.sends.pending.single()
        assertEquals(null, next.inbox.shelved.getValue(drawn.localId).file())
        // Drawn as a file card by its name once it can't be read, not as a blank photo tile.
        val row = next.sends.pending.single()
        assertEquals(listOf("garden.png", "application/octet-stream"), listOf(row.file!!.name, row.file!!.mimeType))
        assertEquals(NotSent(LiveInbox.FILE_UNREADABLE, canRetry = false, canEdit = false, sendId = row.localId), next.sends.notSentOf(row))
        next.drafts.files = false
        assertTrue(next.sends.notScheduled(LaterWords(chat, chat, "At nine", null), null, notice = null, reason = null))
        assertEquals("the unread record stays as it was", record, next.store.sends.single { it.notSentFile })
        assertEquals(setOf("op-unread"), next.store.files.keys)
        next.sends.dismissSend(row.localId).join()
        until("its record and bytes gone") { next.store.sends.none { it.notSentFile } && next.store.files.isEmpty() }
        next.sends.pending.clear()
        // Gone from the shelf altogether: said at start, before anything draws or opens it, with nothing read.
        val missing = World(this, listOf(record))
        missing.sends.recallSends()
        assertEquals(LiveInbox.FILE_UNREADABLE, missing.sends.pending.single().reason)
        assertEquals(0, missing.store.fileReads)
        missing.sends.pending.clear()
    }

    /** Words of a refused Send later the draft takes: the server's words are said once they are kept there, and no row is left. */
    @Test
    fun aRefusedSendLatersWordsGoBackToTheDraftThenItIsSaid() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        assertTrue(w.sends.notScheduled(LaterWords(chat, chat, "At nine", null), null, notice = "Too far ahead", reason = "Too far ahead"))
        assertEquals(listOf(chat to "At nine"), w.drafts.given)
        assertEquals(listOf("kept", "Too far ahead"), w.order)
        assertTrue(w.sends.pending.isEmpty())
        assertTrue(w.store.sends.isEmpty())
    }

    /** An answer lost after it left is asked of the journal, never sent again; the journal's receipt settles it. */
    @Test
    fun aLostAnswerIsAskedOfTheJournalAndNeverSentAgain() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        w.server.answer = { throw OutcomeUnknown(it.operationId) }
        w.server.journal = { OpStatus(OpState.Done, WireJson.encodeToJsonElement(SendReceipt.serializer(), SendReceipt(chat, "r-journal"))) }
        val send = w.pressed(text())
        until("settled by the journal") { send.receiptId == "r-journal" }
        // Taken: Sending, then (every wait over at once here) Not confirmed yet as no copy is found; never May not have sent again.
        assertTrue(send.status == Status.Sending || send.status == Status.Unconfirmed)
        assertEquals("asked once, never again", listOf("op-1"), w.server.asked)
        w.sends.pending.clear()
    }

    /** The journal certain it was refused: Not sent on its row with the server's words; uncertain: May not have sent, never sent again. */
    @Test
    fun theJournalDecidesALostAnswerOnlyWhenItIsCertain() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        w.server.answer = { throw OutcomeUnknown(it.operationId) }
        w.server.journal = { OpStatus(OpState.Failed, error = ProtocolError(ErrorCodes.Forbidden, "Not allowed here.")) }
        val refused = w.pressed(text())
        until("refused") { refused.status == Status.Failed }
        assertEquals("Not allowed here.", refused.reason)
        assertTrue(refused.refusedOnServer)
        w.server.journal = { OpStatus(OpState.Failed, error = ProtocolError(ErrorCodes.OutcomeUnknown, "")) }
        val unsure = w.pressed(text("local:2", "op-2"))
        repeat(20) { yield() }
        assertEquals(Status.Unknown, unsure.status)
        assertEquals(listOf("op-1", "op-2"), w.server.asked)
    }

    /** No connection in time is Not sent on its row (no server record); the server's refusal is, with its record. */
    @Test
    fun refusalsAreNotSentRows() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        w.server.answer = { throw NoConnectionInTime() }
        val late = w.pressed(text())
        assertEquals(LiveInbox.NO_CONNECTION, late.reason)
        assertFalse(late.refusedOnServer)
        w.server.answer = { throw ServerRefused(ProtocolError(ErrorCodes.Forbidden, "Blocked.")) }
        val refused = w.pressed(text("local:2", "op-2"))
        assertEquals("Blocked.", refused.reason)
        assertTrue(refused.refusedOnServer)
        // A refusal "done" went after all: Sending, its copy found by its words.
        w.server.answer = { throw ServerRefused(ProtocolError(ErrorCodes.Forbidden, "", done = true)) }
        val went = w.pressed(text("local:3", "op-3"))
        assertEquals(Status.Sending, went.status)
        assertTrue(went.answered)
        w.sends.pending.clear()
    }

    /** A refused text's row Removed while its refusal is being kept, which then fails: it stays gone, and its words don't come back to the draft. */
    @Test
    fun aRowRemovedWhileItsRefusalIsBeingKeptStaysGone() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        val gate = java.util.concurrent.CountDownLatch(1)
        // Written down as leaving, then no connection in time; the Not sent row's write waits, then fails.
        w.server.answer = { throw NoConnectionInTime().also { w.store.gate = gate; w.store.fails = true } }
        val send = text()
        val pressing = launch { w.pressed(send) }
        until("Not sent on its row") { send.status == Status.Failed }
        w.sends.dismissSend(send.localId)
        until("removed") { w.sends.pending.isEmpty() }
        gate.countDown()
        pressing.join()
        assertEquals(emptyList<Pair<String, String>>(), w.drafts.given)
        assertTrue(w.sends.pending.isEmpty())
        assertEquals(emptyList<String>(), w.inbox.notices)
    }

    /** Retry sends once per tap, under a new operation, and takes the server's record away; a second tap finds nothing to retry. */
    @Test
    fun retrySendsOncePerTap() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        w.server.answer = { throw ServerRefused(ProtocolError(ErrorCodes.Forbidden, "Blocked.")) }
        w.pressed(text())
        w.server.answer = { SendReceipt(it.chatId, "r-" + it.operationId) }
        w.sends.retrySend("local:1").join()
        w.sends.retrySend("local:1").join()
        assertEquals(2, w.server.asked.size)
        assertTrue(w.server.asked[1] != "op-1")
        until("the refusal's record dismissed") { w.server.dismissed == listOf("op-1") }
        w.sends.pending.clear()
    }

    /** Edit on a refused text's row: its words back in the draft, the row gone, the server's record taken away; nothing sent. */
    @Test
    fun editTakesARefusedTextBackToTheDraft() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        w.server.answer = { throw ServerRefused(ProtocolError(ErrorCodes.Forbidden, "Blocked.")) }
        w.pressed(text())
        w.sends.editNotSent("local:1").join()
        assertEquals(listOf(chat to "Home by six"), w.drafts.given)
        assertTrue(w.sends.pending.isEmpty())
        until("the refusal's record dismissed") { w.server.dismissed == listOf("op-1") }
        assertEquals(listOf("op-1"), w.server.asked)
    }

    /** At a next start, words that never left go back to the draft; words that may have left are asked of the journal and never sent. */
    @Test
    fun aNextStartGivesBackWhatNeverLeftAndAsksAboutTheRest() = runBlocking {
        val never = KeptSend(listOf("op-never"), chat, chat, "Never asked", at, left = false)
        val maybe = KeptSend(listOf("op-maybe"), chat, chat, "Maybe went", at, left = true)
        val w = World(this, listOf(never, maybe))
        val journaled = ArrayList<String>()
        w.server.journal = { op -> journaled += op; OpStatus(OpState.Unknown) }
        w.sends.recallSends()
        until("the words that never left are back") { w.drafts.given == listOf(chat to "Never asked") }
        until("said") { w.inbox.notices.isNotEmpty() }
        assertEquals("said once, after the words are kept in the draft and the send's record is gone", listOf("kept", "written", LiveInbox.NOT_SENT_BEFORE),
            w.order.take(3))
        until("the other asked of the journal") { "op-maybe" in journaled }
        assertEquals(Status.Unknown, w.sends.pending.single().status)
        assertEquals("nothing sent again", emptyList<String>(), w.server.asked)
        w.sends.pending.clear()
    }

    /** A send's status moves only along the moves a send can make: Not confirmed yet is where one that went ends, whatever is said of it after. */
    @Test
    fun aSettledSendDoesNotMoveBack() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        val send = text().also { it.status = Status.Unconfirmed; w.sends.pending += it }
        w.sends.sent(send, SendReceipt(chat, "r-late"))
        assertEquals(Status.Unconfirmed, send.status)
        assertTrue(w.log.any { it == "live send move refused from=Unconfirmed to=Sending" })
        w.sends.pending.clear()
    }

    /** Remove takes a May not have sent row, or an album or a file Not confirmed yet, off the phone; a text Not confirmed yet stays to be matched by its words. */
    @Test
    fun removeTakesUncertainRowsAndUnconfirmedFiles() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        val unsure = text().also { it.status = Status.Unknown; w.sends.pending += it }
        val words = text("local:2", "op-2").also { it.status = Status.Unconfirmed; w.sends.pending += it }
        val file = PendingSend("local:3", chat, "", null, at, "op-3", file = com.natvlabs.messagelink.model.OutgoingFile("p.jpg", "image/jpeg", ByteArray(1)))
            .also { it.status = Status.Unconfirmed; w.sends.pending += it }
        listOf(unsure, words, file).forEach { w.sends.dismissSend(it.localId).join() }
        assertEquals(listOf(words), w.sends.pending)
        w.sends.pending.clear()
    }

    /** Taking in a conversation's copies before it is drawn: a send whose copy came is shown under its row's id, carries its pixels and goes, and its
     * record with it; one still waiting stays. */
    @Test
    fun takingInCopiesSettlesTheSendsWhoseCopyCame() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        val came = w.pressed(text())
        val waiting = text("local:2", "op-2", words = "Still on its way").also { w.sends.pending += it }
        val copy = com.natvlabs.messagelink.protocol.ChatMessage(id = "r-op-1", chatId = chat, timestamp = at.plusSeconds(1), text = "Home by six", isOutgoing = true)
        val matched = w.sends.take(listOf(copy), w.inbox.aliases, java.time.Duration.ofMinutes(2))
        assertEquals(setOf("local:1"), matched.arrived)
        assertEquals(listOf("local:1"), w.inbox.matchedSends)
        assertEquals("local:1", w.inbox.aliases["r-op-1"])
        assertEquals(listOf(waiting), w.sends.pending)
        assertTrue(came.answered)
        w.sends.pending.clear()
    }

    private fun photo(n: Int, mime: String = "image/jpeg") = com.natvlabs.messagelink.model.OutgoingFile("photo-$n.jpg", mime, ByteArray(3) { n.toByte() })

    private suspend fun World.pressedFiles(files: List<com.natvlabs.messagelink.model.OutgoingFile>, words: String?, plan: SendPlan): List<PendingSend> {
        var draftGone = false
        val keyed = files.mapIndexed { i, file -> "local:f$i" to file }
        sends.sendFiles(FilesPressed(chat, chat, keyed, words, "local:words", at, null), {
            // The plan can wait on the server, while the composer's emptied draft is saved: the words are kept with the batch before it is asked.
            assertTrue("the draft let go of the words only once kept", draftGone)
            assertEquals(listOf(words.orEmpty()), store.sends.filter { it.files == files.size }.map { it.text })
            plan
        }) { draftGone = true }
        return listOfNotNull(*keyed.map { (local, _) -> sends.pending.firstOrNull { it.localId == local } }.toTypedArray(), sends.pending.firstOrNull { it.localId == "local:words" })
    }

    /** Several files that go one by one are each a send, in order, and the words follow them as their own, asked last. */
    @Test
    fun severalFilesGoOneByOneAndTheWordsLast() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        val files = listOf(photo(0), com.natvlabs.messagelink.model.OutgoingFile("notes.pdf", "application/pdf", ByteArray(3)))
        w.server.answer = { send ->
            assertEquals("the words after every file", listOf("file:photo-0.jpg", "file:notes.pdf"), w.files.asked)
            SendReceipt(send.chatId, "r-words")
        }
        val sent = w.pressedFiles(files, "Synthetic words", SendPlan.make(files, "Synthetic words", AttachmentCaptionSupport(true, null), album = false))
        assertEquals(listOf("", "", "Synthetic words"), sent.map { it.text })
        assertEquals(1, w.server.asked.size)
        assertTrue(sent.all { it.answered && (it.status == Status.Sending || it.status == Status.Unconfirmed) })
        until("the kept batch goes") { w.store.sends.isEmpty() }
        w.sends.pending.clear()
    }

    /** An album certainly not sent is one Not sent row; the words that were to follow it never go and come back to the draft, as the PC gives them back. */
    @Test
    fun aRefusedAlbumGivesItsWordsBack() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        w.files.allowed = { if (it.fileName == "photo-1.jpg") SendPermission(false, "Too big here.") else SendPermission(true) }
        val photos = listOf(photo(0), photo(1))
        w.pressedFiles(photos, "Both of them", SendPlan.make(photos, "Both of them", null, album = true))
        val album = w.sends.pending.single()
        assertEquals("Too big here.", album.reason)
        assertEquals(2, album.album!!.size)
        assertEquals(listOf(chat to "Both of them"), w.drafts.given)
        assertEquals("nothing said beyond the album's row", emptyList<String>(), w.inbox.notices)
        assertEquals("the words never asked", emptyList<String>(), w.server.asked)
        assertEquals(emptyList<String>(), w.files.asked)
        w.sends.pending.clear()
    }

    /**
     * A refused album's words whose draft can't be saved stay Not sent on their own row, never asked, and kept as it: a next start shows the row again
     * rather than giving them back. Not in the batch's record: that goes with the album's answer, so a next start says nothing more of the
     * photos (Retry may have sent them since).
     */
    @Test
    fun aRefusedAlbumsWordsAreKeptAsTheirRowWhenTheirDraftIsNot() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        w.drafts.keeps = false
        w.files.allowed = { if (it.fileName == "photo-1.jpg") SendPermission(false, "Too big here.") else SendPermission(true) }
        val photos = listOf(photo(0), photo(1))
        w.pressedFiles(photos, "Both of them", SendPlan.make(photos, "Both of them", null, album = true))
        assertEquals("the words never asked", emptyList<String>(), w.server.asked)
        assertEquals("the words kept as their own row, the batch gone", listOf(Triple("Both of them", 0, "")), w.store.sends.map { Triple(it.text, it.files, it.refused) })
        assertEquals("nothing said beyond the rows", emptyList<String>(), w.inbox.notices)
        val next = World(this, w.store.sends)
        next.sends.recallSends()
        val row = next.sends.pending.single()
        assertEquals(NotSent(null, canRetry = true, canEdit = true, sendId = row.localId), next.sends.notSentOf(row))
        assertEquals(emptyList<Pair<String, String>>(), next.drafts.given)
        w.sends.pending.clear()
        next.sends.pending.clear()
    }

    /** At a next start, a batch's words whose draft can't be filed are Not sent on a row of their own, never sent, and kept as that row. */
    @Test
    fun aBatchsWordsAreNotSentOnTheirOwnRowWhileTheirDraftCantBeFiled() = runBlocking {
        val batch = KeptSend(emptyList(), chat, chat, "Both of them", at, files = 2, parts = 1)
        val w = World(this, listOf(batch))
        w.drafts.files = false
        w.sends.recallSends()
        until("the words are a row") { w.sends.pending.singleOrNull()?.status == Status.Failed }
        assertEquals(LiveInbox.NOT_SENT_CLOSED, w.sends.pending.single().reason)
        until("kept as their own row") { w.store.sends.map { Triple(it.text, it.files, it.refused) } == listOf(Triple("Both of them", 0, LiveInbox.NOT_SENT_CLOSED)) }
        assertEquals(emptyList<Pair<String, String>>(), w.drafts.given)
        assertEquals("the files' notice alone", listOf(LiveInbox.FILES_NOT_SENT), w.inbox.notices)
        assertEquals("nothing sent", emptyList<String>(), w.server.asked)
        w.sends.pending.clear()
    }

    /** Refused words that could be kept neither as their row nor in their draft stay Not sent on their row, and are kept as it once the phone can write again. */
    @Test
    fun refusedWordsKeptNowhereAreKeptOnceThePhoneCanWrite() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        w.drafts.files = false
        // Written down as leaving, then no connection in time, and the phone can't write its Not sent row.
        w.server.answer = { throw NoConnectionInTime().also { w.store.fails = true } }
        val send = w.pressed(text())
        assertEquals(Status.Failed, send.status)
        assertEquals(LiveInbox.NO_CONNECTION, send.reason)
        assertEquals(emptyList<String>(), w.inbox.notices)
        w.store.fails = false
        w.sends.keepSends()
        assertEquals(listOf("Home by six" to LiveInbox.NO_CONNECTION), w.store.sends.map { it.text to it.refused })
        w.sends.pending.clear()
    }

    /** A batch's words the server's journal refused are Not sent on their row with its reason, and the refusal's record goes with the row. */
    @Test
    fun aBatchsRefusedWordsAreNotSentWithTheJournalsReason() = runBlocking {
        val batch = KeptSend(listOf("op-words"), chat, chat, "Both of them", at, files = 1, parts = 1, wordsOperation = "op-words", wordsApart = true)
        val w = World(this, listOf(batch))
        w.drafts.files = false
        w.server.journal = { OpStatus(OpState.Failed, error = ProtocolError(ErrorCodes.Forbidden, "Blocked.")) }
        w.sends.recallSends()
        until("the words are a row") { w.sends.pending.singleOrNull()?.status == Status.Failed }
        val row = w.sends.pending.single()
        assertEquals("Blocked.", row.reason)
        w.sends.dismissSend(row.localId).join()
        until("the refusal's record dismissed") { w.server.dismissed == listOf("op-words") }
        assertEquals("nothing sent", emptyList<String>(), w.server.asked)
    }

    /** A refused file's Retry goes up again through the same files module, its caption with it, under a new operation. */
    @Test
    fun aRefusedFilesRetryGoesUpAgainWithItsCaption() = runBlocking {
        val w = World(this)
        w.sends.recallSends()
        w.files.allowed = { SendPermission(false, "Not now.") }
        val one = listOf(photo(0))
        val refused = w.pressedFiles(one, "From the garden", SendPlan.make(one, "From the garden", AttachmentCaptionSupport(true, null), album = false)).single()
        assertEquals("Not now.", refused.reason)
        w.files.allowed = { SendPermission(true) }
        w.sends.retrySend(refused.localId).join()
        assertEquals(listOf("file:photo-0.jpg+From the garden"), w.files.asked)
        val again = w.sends.pending.single()
        assertTrue(again.operationId != refused.operationId && again.answered)
        w.sends.pending.clear()
    }
}
