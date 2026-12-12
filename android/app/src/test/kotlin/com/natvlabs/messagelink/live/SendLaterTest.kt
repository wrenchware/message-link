package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.DraftReply
import com.natvlabs.messagelink.model.OutgoingFile
import com.natvlabs.messagelink.model.Scheduled
import com.natvlabs.messagelink.protocol.MessageAttachment
import com.natvlabs.messagelink.protocol.Methods
import com.natvlabs.messagelink.protocol.OpState
import com.natvlabs.messagelink.protocol.OpStatus
import com.natvlabs.messagelink.protocol.OutcomeUnknown
import com.natvlabs.messagelink.protocol.ProtocolError
import com.natvlabs.messagelink.protocol.ScheduledAnswer
import com.natvlabs.messagelink.protocol.ScheduledCommandParams
import com.natvlabs.messagelink.protocol.ScheduledCreateParams
import com.natvlabs.messagelink.protocol.ScheduledFile
import com.natvlabs.messagelink.protocol.ScheduledPlacedFile
import com.natvlabs.messagelink.protocol.ScheduledStatus
import com.natvlabs.messagelink.protocol.ScheduledText
import com.natvlabs.messagelink.protocol.ServerRefused
import com.natvlabs.messagelink.protocol.UploadRef
import com.natvlabs.messagelink.protocol.WireJson
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.yield
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.Timeout
import java.time.Instant

/**
 * Send later on the phone from Send later until its stand-in is settled (SendLater), through its ports alone: an in-memory server, store and inbox, with
 * every wait over at once. No sample server and no whole inbox. Run by android/Test-Protocol.ps1.
 */
class SendLaterTest {
    @get:Rule val timeout: Timeout = Timeout.seconds(10)

    private val due = Instant.parse("2026-12-01T09:00:00Z")
    private val list = "merge:sam"
    private val chat = "messenger:sam"
    private val photo = OutgoingFile("garden.png", "image/png", ByteArray(64) { 7 }, 640, 480)

    /** The server: what each create, command and upload does, and what its journal says. Each call can be held until the check lets it go. */
    private class Server : SendLaterPort {
        val created: MutableList<ScheduledCreateParams> = java.util.Collections.synchronizedList(ArrayList())
        val commands: MutableList<Pair<String, ScheduledCommandParams>> = java.util.Collections.synchronizedList(ArrayList())
        val journalAsked: MutableList<String> = java.util.Collections.synchronizedList(ArrayList())
        val uploaded: MutableList<String> = java.util.Collections.synchronizedList(ArrayList())
        /** Every call in order: "create", "upload", or a command's method. */
        val calls: MutableList<String> = java.util.Collections.synchronizedList(ArrayList())
        var create: (ScheduledCreateParams) -> ScheduledAnswer = { ScheduledAnswer(ScheduledStatus.Done, ScheduledStatus.idOf(it.clientOpId)) }
        var command: (String, ScheduledCommandParams) -> ScheduledAnswer = { _, _ -> ScheduledAnswer(ScheduledStatus.Done) }
        var journal: (String) -> OpStatus = { OpStatus(OpState.Unknown) }
        var upload: (OutgoingFile) -> UploadRef = { UploadRef("u-" + it.name, it.name, it.mimeType, it.bytes.size.toLong()) }
        var whole: (MessageAttachment) -> ByteArray? = { null }
        var hold: CompletableDeferred<Unit>? = null
        /** Holds the commands alone, where [hold] holds creates too. */
        var holdCommands: CompletableDeferred<Unit>? = null
        override suspend fun create(params: ScheduledCreateParams): ScheduledAnswer {
            synchronized(this) { created += params; calls += "create" }
            hold?.await()
            return create.invoke(params)
        }
        override suspend fun command(method: String, params: ScheduledCommandParams): ScheduledAnswer {
            synchronized(this) { commands += method to params; calls += method }
            (holdCommands ?: hold)?.await()
            return command.invoke(method, params)
        }
        /** Holds the journal's answers for creates; [holdDiscards], for a stand-in's discards. */
        var holdJournal: CompletableDeferred<Unit>? = null
        var holdDiscards: CompletableDeferred<Unit>? = null
        override suspend fun status(operationId: String): OpStatus {
            (if (operationId.startsWith("discard-")) holdDiscards else holdJournal)?.await()
            synchronized(this) { journalAsked += operationId }
            return journal(operationId)
        }
        override suspend fun upload(file: OutgoingFile): UploadRef { synchronized(this) { uploaded += file.name; calls += "upload" }; return upload.invoke(file) }
        override suspend fun readWhole(attachment: MessageAttachment) = whole(attachment)
    }

    private class Store : InboxMemory {
        @Volatile var standIns: List<KeptStandIn> = emptyList()
        override fun readHead(): Remembered? = null
        override fun read(): Remembered? = null
        override fun write(remembered: Remembered) {}
        override fun forget() {}
        override fun readStandIns() = standIns
        @Volatile var failStandIns = false
        override fun writeStandIns(kept: List<KeptStandIn>) { check(!failStandIns) { "disk" }; standIns = kept }
        val files = java.util.concurrent.ConcurrentHashMap<String, List<OutgoingFile>>()
        override fun readStandInFiles(operationId: String) = files[operationId]
        var onWrite: (String) -> Unit = {}
        override fun writeStandInFiles(operationId: String, files: List<OutgoingFile>) { onWrite(operationId); this.files[operationId] = files }
        override fun keepStandInFiles(operationIds: Set<String>) { files.keys.retainAll(operationIds) }
    }

    private class Inbox : SendLaterHost {
        val notices = java.util.Collections.synchronizedList(ArrayList<String>())
        /** Words given back (wordsBack) and files back to the composer (filesBack), by list id. */
        val given = java.util.Collections.synchronizedList(ArrayList<Pair<String, String>>())
        val filesGiven = java.util.Collections.synchronizedList(ArrayList<Pair<String, List<OutgoingFile>>>())
        /** Whether words given back are kept on the phone, in their draft or as a Not sent row (Sends.notScheduled); in their draft unless [asRow]. */
        @Volatile var safe = true
        @Volatile var asRow = false
        val cleared = ArrayList<String>()
        val held = java.util.concurrent.ConcurrentHashMap<String, ByteArray>()
        val released = java.util.Collections.synchronizedList(ArrayList<String>())
        val rows = HashMap<String, ScheduledRow>()
        /** "publish", "give" (words) and "files" in the order they came. */
        val events = java.util.Collections.synchronizedList(ArrayList<String>())
        override fun publish(why: String) { events += "publish" }
        override fun notice(words: String) { notices += words }
        override fun clearDraft(listId: String) { cleared += listId }
        override suspend fun wordsBack(back: LaterWords, notice: String?, reason: String?): Boolean {
            given += back.listId to back.text
            events += "give"
            // Said only once they are kept in the draft.
            if (safe && !asRow) notice?.let { notices += it }
            return safe
        }
        /** The reason each set of files was given back with; whether they are kept on the phone as their Not sent rows. */
        val filesReasons = java.util.Collections.synchronizedList(ArrayList<String?>())
        @Volatile var filesSafe = true
        override suspend fun filesBack(back: LaterFiles, reason: String?): Boolean {
            filesGiven += back.listId to back.files
            filesReasons += reason
            events += "files"
            return filesSafe
        }
        override fun hold(key: String, file: OutgoingFile) { held[key] = file.bytes }
        override fun release(key: String, file: OutgoingFile) { held.remove(key); released += key }
        override fun bytesOf(key: String) = held[key]
        override fun posterOf(key: String, video: ByteArray): ByteArray? = null
        override fun row(rowId: String) = rows[rowId]
        override fun rev(rowId: String) = if (rowId in rows) 3L else 0L
        override fun shownId(real: String) = real
    }

    private class World(kept: List<KeptStandIn> = emptyList(), keptFiles: Map<String, List<OutgoingFile>> = emptyMap()) {
        val scope = CoroutineScope(Job() + Dispatchers.Default)
        val server = Server()
        val store = Store().apply { standIns = kept; files.putAll(keptFiles) }
        val inbox = Inbox()
        val log = java.util.Collections.synchronizedList(ArrayList<String>())
        // Every wait is over at once: the journal's schedules run on no time at all.
        val later = SendLater(server, inbox, store, scope, { log += it }, sleep = {})
        fun drawn() = later.drawn(listOf("messenger:sam"), emptyList())
        fun close() = scope.cancel()
    }

    private fun world(kept: List<KeptStandIn> = emptyList(), keptFiles: Map<String, List<OutgoingFile>> = emptyMap(), check: suspend World.() -> Unit) = runBlocking {
        val w = World(kept, keptFiles)
        try { w.later.recall(); w.check() } finally { w.close() }
    }

    private suspend fun until(what: String, condition: () -> Boolean) {
        try { withTimeout(5_000) { while (!condition()) { yield(); delay(5) } } } catch (e: Exception) { throw AssertionError("never: $what", e) }
    }

    private fun lost(): Nothing = throw OutcomeUnknown("op")

    private fun failed(message: String) = OpStatus(OpState.Failed, error = ProtocolError("invalid_request", message))

    // A stand-in whose create's answer was lost and whose journal could not say: not confirmed, waiting for the person.
    private suspend fun World.unconfirmed(files: List<OutgoingFile> = emptyList(), text: String = "Home by six"): StandIn {
        server.create = { lost() }
        later.schedule(list, chat, text, due, null, files)
        return drawn().single().also { assertEquals(Scheduled.Unconfirmed, it.shown) }
    }

    /** A create's lost answer is asked of the journal, which says it was made: the stand-in goes for the server's row, asked once and never again. */
    @Test
    fun aLostAnswerTheJournalSaysWasMadeSettles() = world {
        server.create = { lost() }
        server.journal = { OpStatus(OpState.Done, WireJson.encodeToJsonElement(ScheduledAnswer.serializer(), ScheduledAnswer(ScheduledStatus.Done))) }
        later.schedule(list, chat, "Home by six", due, null, emptyList())
        assertTrue(drawn().isEmpty())
        assertEquals(1, server.created.size)
        assertEquals(listOf(server.created.single().clientOpId), server.journalAsked)
        assertEquals(emptyList<String>(), inbox.notices)
        assertEquals(emptyList<Any>(), inbox.given)
        assertEquals(listOf(list), inbox.cleared)
    }

    /** The journal says the create failed for certain: the stand-in goes, its words back to the draft and its photo to the composer, the server's words said. */
    @Test
    fun aLostAnswerTheJournalSaysFailedGivesTheWordsAndFilesBack() = world {
        server.create = { lost() }
        server.journal = { failed("Too far ahead") }
        later.schedule(list, chat, "From the garden", due, null, listOf(photo))
        assertTrue(drawn().isEmpty())
        assertEquals(listOf(list to "From the garden"), inbox.given.toList())
        assertEquals(listOf(list to listOf(photo)), inbox.filesGiven.toList())
        assertEquals(listOf("Too far ahead"), inbox.notices.toList())
        assertTrue("the phone's bytes let go", inbox.held.isEmpty())
    }

    /** A journal that never says leaves the stand-in not confirmed after four asks; it is never made again by itself, and Try again asks under the same operation. */
    @Test
    fun aLostAnswerNobodyCanSettleWaitsAndTryAgainAsksTheSameOperation() = world {
        val standIn = unconfirmed()
        val operation = server.created.single().clientOpId
        assertEquals(List(4) { operation }, server.journalAsked)
        assertEquals(1, server.created.size)
        until("kept on the phone, as the app may end") { store.standIns.map { it.operationId } == listOf(operation) }
        server.create = { ScheduledAnswer(ScheduledStatus.Done) }
        later.sendNow(standIn.rowId).join()
        assertEquals(listOf(operation, operation), server.created.map { it.clientOpId })
        assertTrue(drawn().isEmpty())
        until("the kept stand-in goes") { store.standIns.isEmpty() }
    }

    /** Cancel on a stand-in never confirmed asks the server to close its id (rev 0) under one operation for every press, never to make it. */
    @Test
    fun aDiscardIsOneFixedOperationThatNeverMakes() = world {
        val standIn = unconfirmed()
        server.command = { _, _ -> lost() }
        later.cancel(standIn.rowId).join()
        assertEquals(listOf(LiveInbox.SCHEDULED_NO_ANSWER), inbox.notices.toList())
        assertEquals("still there, as the answer was lost", 1, drawn().size)
        server.command = { _, _ -> ScheduledAnswer(ScheduledStatus.Retired) }
        later.cancel(standIn.rowId).join()
        val discard = "discard-cancel:" + standIn.operationId
        assertEquals(List(2) { Methods.ScheduledCancel to ScheduledCommandParams(discard, standIn.rowId, 0) }, server.commands.toList())
        assertEquals(1, server.created.size)
        assertTrue(drawn().isEmpty())
        assertEquals("gone already is said", LiveInbox.SCHEDULED_GONE, inbox.notices.last())
    }

    /**
     * Try again with files closes the first id before asking for a new message with its files uploaded again; a second Try again while that runs is told
     * to wait, and asks nothing.
     */
    @Test
    fun tryAgainWithFilesClosesTheOldIdFirstAndOnlyOnce() = world {
        val standIn = unconfirmed(listOf(photo))
        val first = server.created.single().clientOpId
        server.calls.clear()
        server.create = { ScheduledAnswer(ScheduledStatus.Done) }
        val gate = CompletableDeferred<Unit>()
        server.holdCommands = gate
        val trying = later.sendNow(standIn.rowId)
        until("the discard asked") { server.commands.isNotEmpty() }
        assertEquals(Scheduled.Scheduling, drawn().single().shown)
        assertEquals("nothing goes up before the discard is answered", listOf(Methods.ScheduledEdit), server.calls.toList())
        later.sendNow(standIn.rowId).join()
        later.cancel(standIn.rowId).join()
        assertEquals(List(2) { LiveInbox.SCHEDULED_STILL_ASKING }, inbox.notices.toList())
        gate.complete(Unit)
        trying.join()
        assertEquals(listOf(Methods.ScheduledEdit, "upload", "create"), server.calls.toList())
        assertEquals(Methods.ScheduledEdit to ScheduledCommandParams("discard-edit:$first", standIn.rowId, 0), server.commands.single())
        val again = server.created.last()
        assertTrue("a new operation", again.clientOpId != first)
        assertEquals("u-garden.png", again.files!!.single().upload.uploadId)
        assertTrue(drawn().isEmpty())
        assertTrue(inbox.held.isEmpty())
    }

    /** Try again with files whose discard got no answer leaves the stand-in not confirmed, with nothing made again. */
    @Test
    fun tryAgainWithFilesWithNoAnswerToTheDiscardWaits() = world {
        val standIn = unconfirmed(listOf(photo))
        server.command = { _, _ -> lost() }
        later.sendNow(standIn.rowId).join()
        assertEquals(1, server.created.size)
        assertEquals(Scheduled.Unconfirmed, drawn().single().shown)
        assertEquals(listOf(LiveInbox.SCHEDULED_NO_ANSWER), inbox.notices.toList())
    }

    /** Try again with files whose first id has gone already (sent, or cancelled elsewhere) makes nothing again, and says so. */
    @Test
    fun tryAgainWithFilesOfAnIdGoneMakesNothing() = world {
        val standIn = unconfirmed(listOf(photo))
        server.command = { _, _ -> ScheduledAnswer(ScheduledStatus.Retired) }
        later.sendNow(standIn.rowId).join()
        assertEquals(1, server.created.size)
        assertEquals(1, server.uploaded.size)
        assertTrue(drawn().isEmpty())
        assertEquals(listOf(LiveInbox.SCHEDULED_GONE), inbox.notices.toList())
        assertEquals(emptyList<Any>(), inbox.given.toList())
    }

    /** While the create is on its way, Cancel, Send now and Edit on its stand-in are told to wait, and nothing is asked. */
    @Test
    fun aStandInStillAskingTakesNoCommand() = world {
        val gate = CompletableDeferred<Unit>()
        server.hold = gate
        val scheduling = scope.launch { later.schedule(list, chat, "Home by six", due, null, emptyList()) }
        until("asked") { server.created.isNotEmpty() }
        val rowId = drawn().single().rowId
        later.cancel(rowId).join()
        later.sendNow(rowId).join()
        assertNull(later.edit(rowId, list))
        assertEquals(List(3) { LiveInbox.SCHEDULED_STILL_ASKING }, inbox.notices.toList())
        assertEquals(emptyList<Any>(), server.commands.toList())
        gate.complete(Unit)
        scheduling.join()
        assertTrue(drawn().isEmpty())
    }

    /**
     * A stand-in kept when the app ended comes back not confirmed with its files gone, and is asked of the journal. Try again and Edit can't go without its
     * files; Cancel still closes its id.
     */
    @Test
    fun aRecalledStandInWaitsWithItsFilesGone() = world(listOf(KeptStandIn("op-1", list, chat, "From the garden", due, files = 2))) {
        val standIn = drawn().single()
        assertEquals(Scheduled.Unconfirmed, standIn.shown)
        assertEquals(emptyList<Any>(), standIn.drawnFiles)
        until("asked of the journal") { server.journalAsked.size == 4 }
        later.sendNow(standIn.rowId).join()
        assertNull(later.edit(standIn.rowId, list))
        assertEquals(listOf(LiveInbox.SCHEDULED_FILES_LOST, LiveInbox.SCHEDULED_FILES_WAIT), inbox.notices.toList())
        assertTrue(server.created.isEmpty() && server.commands.isEmpty())
        later.cancel(standIn.rowId).join()
        assertEquals(Methods.ScheduledCancel to ScheduledCommandParams("discard-cancel:op-1", standIn.rowId, 0), server.commands.single())
        assertTrue(drawn().isEmpty())
        until("forgotten on the phone too") { store.standIns.isEmpty() }
    }

    /** A recalled stand-in the journal says was made is settled by it. */
    @Test
    fun aRecalledStandInTheJournalSettles() = runBlocking {
        val w = World(listOf(KeptStandIn("op-1", list, chat, "Home by six", due)))
        try {
            w.server.journal = { OpStatus(OpState.Done) }
            w.later.recall()
            until("settled") { w.drawn().isEmpty() }
            assertEquals(emptyList<Any>(), w.inbox.given)
        } finally { w.close() }
    }

    /** The server's row arriving settles a stand-in however its answer went, and lets the phone's bytes go. */
    @Test
    fun theServersRowSettlesAStandIn() = world {
        val standIn = unconfirmed(listOf(photo))
        later.settleByRows { listOf("k" to ScheduledRow(standIn.rowId, chat)) }
        assertTrue(drawn().isEmpty())
        assertEquals(listOf(com.natvlabs.messagelink.protocol.ScheduledFiles.idOf(standIn.rowId, 0)), inbox.released.toList())
    }

    /** Edit on a stand-in never confirmed closes its id under its own fixed operation and brings back its words and the phone's files. */
    @Test
    fun editOnAStandInTakesItBackWithItsFiles() = world {
        val standIn = unconfirmed(listOf(photo), "From the garden")
        server.command = { _, _ -> ScheduledAnswer(ScheduledStatus.Done, text = ScheduledText(chat, "As the server kept it", files = listOf(ScheduledPlacedFile(0)))) }
        val taken = later.edit(standIn.rowId, list)!!
        assertEquals("the server's words, where it made the message", "As the server kept it", taken.text)
        assertEquals(listOf(photo), taken.files)
        assertEquals(ScheduledCommandParams("discard-edit:" + standIn.operationId, standIn.rowId, 0), server.commands.single().second)
        assertTrue(drawn().isEmpty())
    }

    /**
     * Edit on a stand-in whose discard answer was lost asks the journal under the discard's operation. Done: the server's files went with it, so the
     * phone's come back with the words, and the stand-in goes.
     */
    @Test
    fun aLostStandInEditTheJournalSaysWentBringsTheFilesBack() = world {
        val standIn = unconfirmed(listOf(photo), "From the garden")
        server.journalAsked.clear()
        server.command = { _, _ -> lost() }
        val answer = ScheduledAnswer(ScheduledStatus.Done, text = ScheduledText(chat, "From the garden", files = listOf(ScheduledPlacedFile(0))))
        server.journal = { OpStatus(OpState.Done, WireJson.encodeToJsonElement(ScheduledAnswer.serializer(), answer)) }
        val taken = later.edit(standIn.rowId, list)!!
        assertEquals(listOf("discard-edit:" + standIn.operationId), server.journalAsked.toList())
        assertEquals("From the garden", taken.text)
        assertEquals(listOf(photo), taken.files)
        assertEquals(emptyList<String>(), inbox.notices.toList())
        assertTrue("settled: a later answer for its create has nothing to take", drawn().isEmpty())
    }

    /**
     * Edit on a stand-in whose discard answers done without its words, where the server made the message and may have sent part of it: after a restart, or
     * settled by the journal. The words come back as a copy that may have partly gone, never as the whole message. The stand-in is taken back.
     */
    @Test
    fun aStandInEditAnsweredWithoutItsWordsIsACopy() = world {
        val restarted = unconfirmed(listOf(photo), "From the garden")
        server.command = { _, _ -> ScheduledAnswer(ScheduledStatus.Done, restarted.rowId, textLost = true) }
        val copy = later.edit(restarted.rowId, list)!!
        assertEquals("From the garden", copy.text)
        assertEquals("the phone's files are their only copy now", listOf(photo), copy.files)
        assertEquals(listOf(LiveInbox.SCHEDULED_PARTLY_COPY), inbox.notices.toList())
        assertTrue(drawn().isEmpty())
        inbox.notices.clear()
        val settled = unconfirmed(text = "From the porch")
        server.command = { _, _ -> lost() }
        server.journal = { OpStatus(OpState.Done, WireJson.encodeToJsonElement(ScheduledAnswer.serializer(), ScheduledAnswer(ScheduledStatus.Done, settled.rowId))) }
        assertEquals("From the porch", later.edit(settled.rowId, list)!!.text)
        assertEquals(listOf(LiveInbox.SCHEDULED_PARTLY_COPY), inbox.notices.toList())
        assertTrue(drawn().isEmpty())
    }

    /** The same edit the journal can't settle: the words come back as a copy, and the stand-in waits with its files until the person acts. */
    @Test
    fun aLostStandInEditNobodyCanSettleKeepsTheStandInAndItsFiles() = world {
        val standIn = unconfirmed(listOf(photo), "From the garden")
        server.journalAsked.clear()
        server.command = { _, _ -> lost() }
        val taken = later.edit(standIn.rowId, list)!!
        assertEquals(List(3) { "discard-edit:" + standIn.operationId }, server.journalAsked.toList())
        assertEquals("From the garden", taken.text)
        assertEquals(emptyList<OutgoingFile>(), taken.files)
        assertEquals(listOf(LiveInbox.SCHEDULED_EDIT_COPY), inbox.notices.toList())
        val waiting = drawn().single()
        assertEquals(Scheduled.Unconfirmed, waiting.shown)
        assertEquals(listOf(photo), waiting.held)
    }

    /**
     * A recalled stand-in whose Edit discard nobody can settle is not settled by its create's journal saying done after: the discard may have taken the
     * server's copy, and the phone's files are then the only one.
     */
    @Test
    fun aCreateDoneAfterAnUnsureDiscardKeepsTheFiles() = runBlocking {
        val w = World(listOf(KeptStandIn("op-1", list, chat, "From the garden", due, files = 1)), mapOf("op-1" to listOf(photo)))
        try {
            val journal = CompletableDeferred<Unit>()
            w.server.holdJournal = journal
            w.server.journal = { op -> if (op.startsWith("discard-")) OpStatus(OpState.Unknown) else OpStatus(OpState.Done) }
            w.later.recall()
            val standIn = w.drawn().single()
            w.server.command = { _, _ -> lost() }
            assertEquals(emptyList<OutgoingFile>(), w.later.edit(standIn.rowId, list)!!.files)
            val published = w.inbox.events.count { it == "publish" }
            journal.complete(Unit)
            until("the create's journal answered") { w.inbox.events.count { it == "publish" } > published }
            assertEquals(Scheduled.Unconfirmed, w.drawn().single().shown)
            assertEquals(listOf(photo), w.drawn().single().held)
        } finally { w.close() }
    }

    /**
     * Try again with files whose lost discard the journal settles with no words left named (a server restarted since keeps none) asks for nothing again:
     * what of it went can't be told. It waits for the person.
     */
    @Test
    fun tryAgainSettledByAJournalWithNoWordsAsksNothingAgain() = world {
        val standIn = unconfirmed(listOf(photo))
        server.command = { _, _ -> lost() }
        server.journal = { OpStatus(OpState.Done, WireJson.encodeToJsonElement(ScheduledAnswer.serializer(), ScheduledAnswer(ScheduledStatus.Done, standIn.rowId))) }
        later.sendNow(standIn.rowId).join()
        assertEquals(1, server.created.size)
        assertEquals(1, server.uploaded.size)
        assertEquals(listOf(LiveInbox.SCHEDULED_NO_ANSWER), inbox.notices.toList())
        assertEquals(Scheduled.Unconfirmed, drawn().single().shown)
        assertEquals(listOf(photo), drawn().single().held)
    }

    /**
     * The mark an unsure discard leaves outlives the app: it is written with the stand-in, and a recalled stand-in so marked is not settled by its create's
     * journal saying done, nor are its files let go.
     */
    @Test
    fun anUnsureDiscardIsRememberedAfterTheAppEnds() = runBlocking {
        val first = World()
        val kept = try {
            first.later.recall()
            val standIn = first.run { unconfirmed(listOf(photo), "From the garden") }
            first.server.command = { _, _ -> lost() }
            first.server.journal = { OpStatus(OpState.Unknown) }
            first.later.edit(standIn.rowId, list)
            until("the mark was written") { first.store.standIns.singleOrNull()?.mayBeClosed == true }
            first.store.standIns to first.store.files.toMap()
        } finally { first.close() }
        val w = World(kept.first, kept.second)
        try {
            w.server.journal = { OpStatus(OpState.Done) }
            w.later.recall()
            until("the create's journal answered") { w.server.journalAsked.isNotEmpty() && w.inbox.events.count { it == "publish" } > 1 }
            assertEquals(Scheduled.Unconfirmed, w.drawn().single().shown)
            assertEquals(listOf(photo), w.drawn().single().held)
        } finally { w.close() }
    }

    /**
     * The mark is written before the discard is asked: the app ending while the server may be taking the message back, before any answer, leaves it
     * on the phone, and the recalled stand-in is not settled by its create's journal saying done, nor are its files let go.
     */
    @Test
    fun theMarkIsWrittenBeforeTheDiscardIsAsked() = runBlocking {
        val first = World()
        val kept = try {
            first.later.recall()
            val standIn = first.run { unconfirmed(listOf(photo), "From the garden") }
            first.server.holdCommands = CompletableDeferred()
            first.scope.launch { first.later.edit(standIn.rowId, list) }
            until("the discard reached the server") { first.server.commands.isNotEmpty() }
            // The app ends here, with nothing answered.
            first.store.standIns to first.store.files.toMap()
        } finally { first.close() }
        assertTrue("the mark was not on the phone", kept.first.single().mayBeClosed)
        val w = World(kept.first, kept.second)
        try {
            w.server.journal = { OpStatus(OpState.Done) }
            w.later.recall()
            until("the create's journal answered") { w.server.journalAsked.isNotEmpty() && w.inbox.events.count { it == "publish" } > 1 }
            assertEquals(Scheduled.Unconfirmed, w.drawn().single().shown)
            assertEquals(listOf(photo), w.drawn().single().held)
        } finally { w.close() }
    }

    /** A mark the phone can't write stops the discard before it is asked: nothing is asked, it is said, and the stand-in waits as it was. */
    @Test
    fun aMarkThePhoneCantWriteAsksNothing() = world {
        val standIn = unconfirmed()
        store.failStandIns = true
        later.cancel(standIn.rowId).join()
        assertTrue(server.commands.isEmpty())
        assertEquals(listOf(LiveInbox.SCHEDULED_COULD_NOT_KEEP), inbox.notices.toList())
        assertEquals(Scheduled.Unconfirmed, drawn().single().shown)
        assertEquals(false, drawn().single().mayBeClosed)
    }

    /** A discard answered with a definite no took nothing: the mark it wrote is taken back, so its create's journal can settle it again. */
    @Test
    fun aDiscardAnsweredNoTakesItsMarkBack() = world {
        val standIn = unconfirmed()
        server.command = { _, _ -> ScheduledAnswer(ScheduledStatus.AlreadySending) }
        later.cancel(standIn.rowId).join()
        assertEquals(false, drawn().single().mayBeClosed)
        until("the mark was taken back on the phone") { store.standIns.singleOrNull()?.mayBeClosed == false }
    }

    /**
     * The same Try again pressed again after the server restarted: the server's journal answers the repeated discard itself, without its words, saying it had
     * made the message. Asked again, all of it could go twice: it waits for the person.
     */
    @Test
    fun tryAgainAnsweredWithoutItsWordsAfterARestartAsksNothingAgain() = world {
        val standIn = unconfirmed(listOf(photo))
        server.command = { _, _ -> ScheduledAnswer(ScheduledStatus.Done, standIn.rowId, textLost = true) }
        later.sendNow(standIn.rowId).join()
        assertEquals(1, server.created.size)
        assertEquals(1, server.uploaded.size)
        assertEquals(listOf(LiveInbox.SCHEDULED_NO_ANSWER), inbox.notices.toList())
        assertEquals(Scheduled.Unconfirmed, drawn().single().shown)
        assertEquals(listOf(photo), drawn().single().held)
    }

    /** A journal that can't be reached holds a stand-in's command only so long: it says no answer, and the stand-in takes commands again. */
    @Test
    fun anUnreachableJournalHoldsAStandInOnlySoLong() = world {
        val standIn = unconfirmed(listOf(photo))
        later.journalMillis = 50
        server.holdDiscards = CompletableDeferred()
        server.command = { _, _ -> lost() }
        later.cancel(standIn.rowId).join()
        assertEquals(listOf(LiveInbox.SCHEDULED_NO_ANSWER), inbox.notices.toList())
        server.command = { _, _ -> ScheduledAnswer(ScheduledStatus.Done) }
        later.cancel(standIn.rowId).join()
        assertTrue("a second press is taken", drawn().isEmpty())
    }

    /** Try again with files whose new stand-in the phone can't write asks for nothing new: it waits for the person, its files with it. */
    @Test
    fun tryAgainWithFilesThePhoneCantWriteAsksNothingNew() = world {
        val standIn = unconfirmed(listOf(photo), "From the garden")
        server.command = { _, _ -> store.failStandIns = true; ScheduledAnswer(ScheduledStatus.Done, standIn.rowId) }
        later.sendNow(standIn.rowId).join()
        assertEquals("only the first create", 1, server.created.size)
        assertEquals(listOf(LiveInbox.SCHEDULED_COULD_NOT_KEEP), inbox.notices.toList())
        val waiting = drawn().single()
        assertEquals(Scheduled.Unconfirmed, waiting.shown)
        assertEquals(listOf(photo), waiting.held)
    }

    /** A command answered with a failure the server marks done went: Cancel on a stand-in takes it away, with nothing said. */
    @Test
    fun aCommandRefusedButDoneWent() = world {
        val standIn = unconfirmed()
        server.command = { _, _ -> throw ServerRefused(ProtocolError("send_failed", "Couldn't", done = true)) }
        later.cancel(standIn.rowId).join()
        assertTrue(drawn().isEmpty())
        assertEquals(emptyList<String>(), inbox.notices.toList())
    }

    /** An edit of a server's row whose answer was lost asks the journal: done, its answer is taken back; still unknown, the words come back as a copy. */
    @Test
    fun aLostEditAsksTheJournal() = world {
        val rowId = ScheduledStatus.idOf("op-row")
        inbox.rows[rowId] = ScheduledRow(rowId, chat, "Leaving now", due)
        server.command = { _, _ -> lost() }
        server.journal = { OpStatus(OpState.Done, WireJson.encodeToJsonElement(ScheduledAnswer.serializer(), ScheduledAnswer(ScheduledStatus.Done, text = ScheduledText(chat, "Leaving now")))) }
        assertEquals("Leaving now", later.edit(rowId, list)!!.text)
        val edit = server.commands.single()
        assertEquals(Methods.ScheduledEdit, edit.first)
        assertEquals(3L, edit.second.ifRev)
        assertEquals(listOf(edit.second.clientOpId), server.journalAsked)
        assertEquals(emptyList<String>(), inbox.notices.toList())
        server.journal = { OpStatus(OpState.Unknown) }
        assertEquals("Leaving now", later.edit(rowId, list)!!.text)
        assertEquals(3, server.journalAsked.size - 1)
        assertEquals(listOf(LiveInbox.SCHEDULED_EDIT_COPY), inbox.notices.toList())
        // Failed for certain: nothing was taken, so nothing comes back.
        server.journal = { failed("Changed") }
        assertNull(later.edit(rowId, list))
    }

    /** A file that can't go up made nothing: the files come back as their Not sent rows, which say why, and nothing is asked. */
    @Test
    fun anUploadThatFailsGivesEverythingBack() = world {
        server.upload = { throw ServerRefused(ProtocolError("invalid_request", "Too large")) }
        later.schedule(list, chat, "", due, null, listOf(photo))
        assertTrue(server.created.isEmpty())
        assertTrue(drawn().isEmpty())
        assertEquals(emptyList<Any>(), inbox.given.toList())
        assertEquals(listOf(list to listOf(photo)), inbox.filesGiven.toList())
        assertEquals(listOf<String?>("Too large"), inbox.filesReasons.toList())
        assertEquals("the rows are the report", emptyList<String>(), inbox.notices.toList())
    }

    /**
     * A refused Send later's stand-in is kept on the phone until its files are, as until its words are: files their Not sent rows could not keep
     * leave its record in place, so the next start asks the journal again and gives them back then.
     */
    @Test
    fun aRefusedSendLatersRecordStaysUntilItsFilesAreKept() = world {
        inbox.filesSafe = false
        server.create = { ScheduledAnswer(ScheduledStatus.Refused, message = "Too far ahead") }
        later.schedule(list, chat, "", due, null, listOf(photo))
        assertEquals(listOf(list to listOf(photo)), inbox.filesGiven.toList())
        until("its record written") { store.standIns.size == 1 }
        val refused = store.standIns.single().operationId
        // Another stand-in settled after it writes the list again, without that one: the refused one's record and files are still there.
        server.create = { ScheduledAnswer(ScheduledStatus.Done, ScheduledStatus.idOf(it.clientOpId)) }
        later.schedule(list, chat, "Another", due, null, emptyList())
        until("the list written again") { store.standIns.map { it.operationId } == listOf(refused) }
        assertEquals(setOf(refused), store.files.keys)
    }

    /** An edit whose caller left before the answer gives the words back to the conversation's draft and the files as Not sent rows instead. */
    @Test
    fun anEditWhoseCallerLeftGivesBack() = world {
        val rowId = ScheduledStatus.idOf("op-row")
        val file = ScheduledFile("garden.png", "image/png", photo.bytes.size.toLong(), width = 640, height = 480)
        inbox.rows[rowId] = ScheduledRow(rowId, chat, "From the garden", due, files = listOf(file))
        server.whole = { photo.bytes }
        val gate = CompletableDeferred<Unit>()
        server.hold = gate
        server.command = { _, _ -> ScheduledAnswer(ScheduledStatus.Done, text = ScheduledText(chat, "From the garden", files = listOf(ScheduledPlacedFile(0, file)))) }
        scope.launch { later.edit(rowId, list) }.apply { until("asked") { server.commands.isNotEmpty() } }.cancel()
        gate.complete(Unit)
        until("given back") { inbox.given.isNotEmpty() && inbox.filesGiven.isNotEmpty() }
        assertEquals(listOf(list to "From the garden"), inbox.given.toList())
        val (to, files) = inbox.filesGiven.single()
        assertEquals(list, to)
        assertTrue(photo.bytes.contentEquals(files.single().bytes))
    }

    /** The same edit nobody can settle: the files are a copy the original may still send, and their rows say so, not only Not sent. */
    @Test
    fun anUnsureEditWhoseCallerLeftSaysItsFilesAreACopy() = world {
        val rowId = ScheduledStatus.idOf("op-row")
        val file = ScheduledFile("garden.png", "image/png", photo.bytes.size.toLong(), width = 640, height = 480)
        inbox.rows[rowId] = ScheduledRow(rowId, chat, "From the garden", due, files = listOf(file))
        server.whole = { photo.bytes }
        val gate = CompletableDeferred<Unit>()
        server.hold = gate
        server.command = { _, _ -> lost() }
        scope.launch { later.edit(rowId, list) }.apply { until("asked") { server.commands.isNotEmpty() } }.cancel()
        gate.complete(Unit)
        until("given back") { inbox.filesGiven.isNotEmpty() }
        assertEquals(listOf<String?>(LiveInbox.SCHEDULED_EDIT_COPY_FILES), inbox.filesReasons.toList())
    }

    private val clip = OutgoingFile("walk.mp4", "video/mp4", ByteArray(96) { 3 }, 1280, 720, thumbnail = ByteArray(8) { 1 })

    /** A Send later the server refuses leaves the stand-ins drawn without it: its words and files come back, and only then is the list drawn again. */
    @Test
    fun aRefusedSendLaterIsDrawnAgainAfterItsWordsComeBack() = world {
        server.create = { ScheduledAnswer(ScheduledStatus.Refused, message = "Too far ahead") }
        later.schedule(list, chat, "From the garden", due, null, listOf(photo))
        assertTrue(drawn().isEmpty())
        assertEquals(listOf("publish", "give", "files", "publish"), inbox.events.toList())
    }

    /**
     * A refused Send later's stand-in is kept on the phone until its words are: words neither the draft nor a Not sent row could keep leave its
     * record in place, so the next start asks the journal again and gives them back then. Not drawn meanwhile, as its words are shown as their row.
     */
    @Test
    fun aRefusedSendLatersRecordStaysUntilItsWordsAreKept() = runBlocking {
        val w = World()
        val next: World
        try {
            w.later.recall()
            w.inbox.safe = false
            w.server.create = { ScheduledAnswer(ScheduledStatus.Refused, message = "Too far ahead") }
            w.later.schedule(list, chat, "At nine", due, null, emptyList())
            assertEquals(listOf(list to "At nine"), w.inbox.given.toList())
            assertTrue("not drawn: its words show as their row", w.drawn().isEmpty())
            // Another stand-in settled after it writes the list again, without that one: the refused one's record is still there.
            w.server.create = { ScheduledAnswer(ScheduledStatus.Done, ScheduledStatus.idOf(it.clientOpId)) }
            w.later.schedule(list, chat, "Another", due, null, emptyList())
            until("the list written again") { w.store.standIns.map { it.text } == listOf("At nine") }
            next = World(w.store.standIns)
        } finally { w.close() }
        try {
            next.server.journal = { failed("Too far ahead") }
            next.later.recall()
            until("given back at the next start") { next.inbox.given.toList() == listOf(list to "At nine") }
            until("and its record gone once they are kept") { next.store.standIns.isEmpty() }
            assertEquals(listOf("Too far ahead"), next.inbox.notices.toList())
        } finally { next.close() }
    }

    /**
     * Try again of a stand-in the server made and another device sent part of, this phone never having seen its row, asks for only what is still to go
     * : the discard's answer names it, and only those files go up again.
     */
    @Test
    fun tryAgainOfAPartlySentMessageAsksOnlyForWhatIsLeft() = world {
        val standIn = unconfirmed(listOf(photo, clip), "From the garden")
        server.create = { ScheduledAnswer(ScheduledStatus.Done) }
        server.command = { _, _ -> ScheduledAnswer(ScheduledStatus.Done, text = ScheduledText(chat, "", files = listOf(ScheduledPlacedFile(1)))) }
        server.uploaded.clear()
        later.sendNow(standIn.rowId).join()
        val again = server.created.last()
        assertEquals("the words went already", "", again.text)
        assertEquals(listOf("walk.mp4"), server.uploaded.toList())
        assertEquals(1, again.files!!.size)
        assertTrue(drawn().isEmpty())
    }

    /** Try again of a stand-in the server never made asks for all of it again. */
    @Test
    fun tryAgainOfAMessageNeverMadeAsksForAllOfIt() = world {
        val standIn = unconfirmed(listOf(photo, clip), "From the garden")
        server.create = { ScheduledAnswer(ScheduledStatus.Done) }
        server.command = { _, _ -> ScheduledAnswer(ScheduledStatus.Done, standIn.rowId) }
        server.uploaded.clear()
        later.sendNow(standIn.rowId).join()
        assertEquals("From the garden", server.created.last().text)
        assertEquals(listOf("garden.png", "walk.mp4"), server.uploaded.toList())
    }

    /** A stand-in's files are kept on the phone before anything is asked, and go once the server settles it. */
    @Test
    fun aStandInsFilesAreKeptUntilItIsSettled() = world {
        val keptWhenAsked = ArrayList<List<OutgoingFile>?>()
        server.create = { keptWhenAsked += store.files[it.clientOpId]; lost() }
        later.schedule(list, chat, "From the garden", due, null, listOf(photo))
        val standIn = drawn().single()
        assertEquals(listOf(listOf(photo)), keptWhenAsked)
        until("kept with the stand-in") { store.standIns.size == 1 }
        assertEquals(setOf(standIn.operationId), store.files.keys)
        later.settleByRows { listOf("k" to ScheduledRow(standIn.rowId, chat)) }
        until("its files go") { store.files.isEmpty() }
    }

    /** A stand-in recalled with its files kept can be tried again and edited with them, as before the app ended. */
    @Test
    fun aRecalledStandInWithItsFilesKeptCanBeTriedAgain() = world(listOf(KeptStandIn("op-1", list, chat, "From the garden", due, files = 2)),
        mapOf("op-1" to listOf(photo, clip))) {
        val standIn = drawn().single()
        assertEquals(2, standIn.drawnFiles.size)
        assertTrue("drawn from the phone's bytes", photo.bytes.contentEquals(inbox.held[com.natvlabs.messagelink.protocol.ScheduledFiles.idOf(standIn.rowId, 0)]))
        until("asked of the journal") { server.journalAsked.size == 4 }
        server.create = { ScheduledAnswer(ScheduledStatus.Done) }
        server.command = { _, _ -> ScheduledAnswer(ScheduledStatus.Done, standIn.rowId) }
        later.sendNow(standIn.rowId).join()
        assertEquals(listOf("garden.png", "walk.mp4"), server.uploaded.toList())
        assertEquals("From the garden", server.created.single().text)
        assertEquals(emptyList<String>(), inbox.notices.toList())
        until("the old stand-in's files go, the new one's too once made") { store.files.isEmpty() }
    }

    /** Edit on a recalled stand-in with its files kept takes them back. */
    @Test
    fun aRecalledStandInWithItsFilesKeptCanBeEdited() = world(listOf(KeptStandIn("op-1", list, chat, "From the garden", due, files = 1)),
        mapOf("op-1" to listOf(photo))) {
        val standIn = drawn().single()
        until("asked of the journal") { server.journalAsked.size == 4 }
        server.command = { _, _ -> ScheduledAnswer(ScheduledStatus.Done, standIn.rowId) }
        val taken = later.edit(standIn.rowId, list)!!
        assertEquals("From the garden", taken.text)
        assertEquals(listOf(photo), taken.files)
    }

    /** Try again while Edit is taking a stand-in back is told to wait: both close its id under one operation, and only one may have what is left. */
    @Test
    fun tryAgainWhileEditTakesItBackWaits() = world {
        val standIn = unconfirmed(listOf(photo), "From the garden")
        val gate = CompletableDeferred<Unit>()
        server.holdCommands = gate
        server.command = { _, _ -> ScheduledAnswer(ScheduledStatus.Done, text = ScheduledText(chat, "From the garden", files = listOf(ScheduledPlacedFile(0)))) }
        val editing = scope.async { later.edit(standIn.rowId, list) }
        until("the edit asked") { server.commands.isNotEmpty() }
        assertEquals("still drawn as not confirmed", Scheduled.Unconfirmed, drawn().single().shown)
        later.sendNow(standIn.rowId).join()
        assertEquals(listOf(LiveInbox.SCHEDULED_STILL_ASKING), inbox.notices.toList())
        gate.complete(Unit)
        assertEquals(listOf(photo), editing.await()!!.files)
        assertEquals(1, server.commands.size)
        assertEquals(1, server.created.size)
    }

    /** Try again with files keeps the new stand-in's files before the first one goes, and the two change places in one write. */
    @Test
    fun tryAgainKeepsTheNewFilesBeforeTheFirstGoes() = world {
        val standIn = unconfirmed(listOf(photo))
        until("kept") { store.standIns.size == 1 && store.files.size == 1 }
        val whenWritten = ArrayList<Pair<Set<String>, List<String>>>()
        store.onWrite = { whenWritten += store.files.keys.toSet() to drawn().map { it.operationId } }
        val whenCreated = ArrayList<Pair<List<String>, Set<String>>>()
        server.create = { whenCreated += store.standIns.map { s -> s.operationId } to store.files.keys.toSet(); ScheduledAnswer(ScheduledStatus.Done) }
        server.command = { _, _ -> ScheduledAnswer(ScheduledStatus.Done, standIn.rowId) }
        later.sendNow(standIn.rowId).join()
        val again = server.created.last().clientOpId
        assertEquals("the new one alone kept, with its files, before its create leaves", listOf(listOf(again) to setOf(again)), whenCreated)
        assertEquals("the first one's files and stand-in still there", listOf(setOf(standIn.operationId) to listOf(standIn.operationId)), whenWritten)
        until("both gone once made") { store.standIns.isEmpty() && store.files.isEmpty() }
    }

    /** A recalled stand-in's journal saying nothing while Edit takes it back leaves it with Edit: a second Edit or Try again waits. */
    @Test
    fun theJournalNeverFreesAStandInEditHolds() = runBlocking {
        val w = World(listOf(KeptStandIn("op-1", list, chat, "From the garden", due, files = 1)), mapOf("op-1" to listOf(photo)))
        try {
            val journal = CompletableDeferred<Unit>()
            w.server.holdJournal = journal
            w.later.recall()
            val standIn = w.drawn().single()
            val commands = CompletableDeferred<Unit>()
            w.server.holdCommands = commands
            w.server.command = { _, _ -> ScheduledAnswer(ScheduledStatus.Done, text = ScheduledText(chat, "From the garden", files = listOf(ScheduledPlacedFile(0)))) }
            val editing = w.scope.async { w.later.edit(standIn.rowId, list) }
            until("the edit asked") { w.server.commands.isNotEmpty() }
            journal.complete(Unit)
            until("the journal said nothing") { w.server.journalAsked.size == 4 }
            assertNull(w.later.edit(standIn.rowId, list))
            w.later.sendNow(standIn.rowId).join()
            w.later.cancel(standIn.rowId).join()
            assertEquals(List(3) { LiveInbox.SCHEDULED_STILL_ASKING }, w.inbox.notices.toList())
            commands.complete(Unit)
            assertEquals(listOf(photo), editing.await()!!.files)
            assertEquals(1, w.server.commands.size)
        } finally { w.close() }
    }

    /** Edit or Try again while Cancel closes a stand-in is told to wait. */
    @Test
    fun aStandInCancelHoldsTakesNoOtherCommand() = world {
        val standIn = unconfirmed(listOf(photo))
        val gate = CompletableDeferred<Unit>()
        server.holdCommands = gate
        val cancelling = later.cancel(standIn.rowId)
        until("the cancel asked") { server.commands.isNotEmpty() }
        assertNull(later.edit(standIn.rowId, list))
        later.sendNow(standIn.rowId).join()
        assertEquals(List(2) { LiveInbox.SCHEDULED_STILL_ASKING }, inbox.notices.toList())
        gate.complete(Unit)
        cancelling.join()
        assertEquals(listOf(Methods.ScheduledCancel), server.commands.map { it.first })
        assertTrue(drawn().isEmpty())
    }
}
