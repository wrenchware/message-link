package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.OutgoingFile
import com.natvlabs.messagelink.model.Status
import com.natvlabs.messagelink.protocol.Link
import com.natvlabs.messagelink.protocol.Methods
import com.natvlabs.messagelink.protocol.NetworkJoin
import com.natvlabs.messagelink.protocol.RefusedDismissParams
import com.natvlabs.messagelink.protocol.SendTextParams
import com.natvlabs.messagelink.protocol.ServerAddress
import com.natvlabs.messagelink.protocol.paramsOf
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Before
import org.junit.Test
import java.io.File
import java.nio.file.Files
import java.time.Instant
import java.util.Collections
import java.util.UUID
import java.util.concurrent.TimeUnit

/**
 * A send its service refuses, against the sample server started with --refuse-sends: it is reported once, on its own row, and not after it goes.
 * The row says Not sent with the reason, Retry, Edit for words and Remove, with no notice and nothing put back in the message box; Retry sends it
 * once per tap, and never by itself. The server's record of a refusal (a refused: row) is a banner on
 * the other devices only, and goes for every device once the send is retried, removed or edited, or the banner dismissed.
 */
class NotSentTest {
    private var server: Process? = null
    private val lines: MutableList<String> = Collections.synchronizedList(mutableListOf())
    private lateinit var folder: File
    private var port = 0
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)

    @Before
    fun start() {
        val path = System.getenv("MESSAGES_SAMPLE_SERVER")
        assumeTrue("MESSAGES_SAMPLE_SERVER names no sample server; run android/Test-Protocol.ps1", path != null && File(path).exists())
        folder = Files.createTempDirectory("messages-sample-notsent").toFile()
        launch(0, "--refuse-sends")
    }

    @After
    fun stop() {
        scope.cancel()
        server?.destroy()
        server?.waitFor(5, TimeUnit.SECONDS)
        if (::folder.isInitialized) folder.deleteRecursively()
    }

    private fun launch(at: Int, vararg options: String) {
        lines.clear()
        port = 0
        val process = ProcessBuilder(System.getenv("MESSAGES_SAMPLE_SERVER")!!, "--data", folder.absolutePath, "--port", at.toString(), *options).redirectErrorStream(true).start()
        server = process
        Thread { process.inputStream.bufferedReader().forEachLine { lines.add(it) } }.apply { isDaemon = true }.start()
        val clock = System.nanoTime()
        while (port == 0) {
            lines.toList().firstNotNullOfOrNull { Regex("wss://127\\.0\\.0\\.1:(\\d+)").find(it)?.groupValues?.get(1)?.toInt() }?.let { port = it }
            check(System.nanoTime() - clock < TimeUnit.SECONDS.toNanos(30)) { "The sample server did not start" }
            Thread.sleep(20)
        }
    }

    // The same server on the same port and folder, taking sends now: what a service that took the second try is.
    private suspend fun takingSends(vararg inboxes: LiveInbox) {
        val at = port
        server!!.destroy()
        server!!.waitFor(5, TimeUnit.SECONDS)
        launch(at)
        for (inbox in inboxes) withTimeout(20_000) { inbox.link.first { it is Link.Connected } }
    }

    private suspend fun joined(name: String = "Pixel 10"): SavedServer {
        val address = ServerAddress("127.0.0.1", port)
        val from = lines.size
        val device = NetworkJoin.join(address, name, "0.1-test", {}, finishCode = {
            withTimeout(5000) {
                var code: String? = null
                while (code == null) {
                    code = lines.toList().drop(from).firstNotNullOfOrNull { Regex("finish code ([A-Z0-9]{3}-[A-Z0-9]{3})").find(it)?.groupValues?.get(1) }
                    if (code == null) delay(10)
                }
                code
            }
        }, keep = {})
        return SavedServer(address, device.deviceId, device.pin, device.token)
    }

    private suspend fun LiveInbox.until(what: String, condition: (List<Chat>) -> Boolean): List<Chat> = try {
        withTimeout(10_000) { chats.first(condition) }
    } catch (e: Exception) {
        throw AssertionError("$what never held; last: ${chats.value.joinToString { "${it.id}=${it.messages.size}/${it.sendNotes.size}" }}", e)
    }

    private class Kept : InboxMemory {
        @Volatile var kept: Remembered? = null
        override fun readHead() = kept?.let { InboxMemory.headOf(it) }
        override fun read() = kept
        override fun write(remembered: Remembered) { kept = remembered }
        override fun forget() { kept = null }
        @Volatile var sends: List<KeptSend> = emptyList()
        override fun readSends() = sends
        /** The phone's storage refusing writes of its sends. */
        @Volatile var sendsFail = false
        override fun writeSends(kept: List<KeptSend>) { check(!sendsFail) { "disk" }; sends = kept }
    }

    private fun Chat.holdsWords(words: String) = messages.count { (it.body as? Body.Text)?.text == words }
    private fun List<Chat>.dad() = single { it.id == DAD }

    // An inbox with every notice it says written down, Dad's conversation open.
    private suspend fun opened(saved: SavedServer, memory: InboxMemory? = null): Pair<LiveInbox, MutableList<String>> {
        val inbox = if (memory != null) LiveInbox(scope, saved, "0.1-test", memory) else LiveInbox(scope, saved, "0.1-test")
        val said = Collections.synchronizedList(mutableListOf<String>())
        scope.launch { inbox.notices.collect { said += it } }
        inbox.start()
        inbox.until("the inbox") { list -> list.any { it.id == DAD } }
        inbox.open(DAD)
        inbox.until("Dad opened") { list -> list.dad().loaded }
        return inbox to said
    }

    @Test
    fun aRefusedTextStaysOnItsRowAndRetrySendsItOnce() = runBlocking {
        val saved = joined()
        val memory = Kept()
        val (phone, said) = opened(saved, memory)
        val local = phone.send(DAD, "Please take this", phone.chats.value.dad().members.first(), null).ids.single()
        val row = phone.until("Not sent on its row") { list -> list.dad().messages.singleOrNull { it.id == local }?.notSent != null }
            .dad().messages.single { it.id == local }
        assertEquals(Status.Failed, row.status)
        assertTrue(row.notSent!!.reason!!.contains("sample refuses"))
        assertTrue("words can be sent again and edited", row.notSent!!.canRetry && row.notSent.canEdit)
        // Nothing else says it, and nothing went back into the message box.
        delay(1500)
        assertTrue("no notice: $said", said.isEmpty())
        assertTrue(phone.chats.value.dad().draft.isNullOrBlank())
        // Kept on the phone as its row, since the draft no longer holds the words.
        assertEquals("The sample refuses this send.", memory.sends.single().refused)
        // The server keeps its record for every device: drawn on another, never here, where the row says it.
        assertTrue(phone.chats.value.dad().sendNotes.isEmpty())
        val (pc, _) = opened(saved)
        pc.until("the record on another device") { list -> list.dad().sendNotes.singleOrNull()?.refused == true }

        takingSends(phone, pc)
        // Two taps: one send.
        phone.retrySend(local)
        phone.retrySend(local)
        phone.until("sent once, as the same row") { list -> list.dad().let { it.holdsWords("Please take this") == 1 && it.messages.single { m -> m.id == local }.status != Status.Failed } }
        delay(1500)
        assertEquals(1, phone.chats.value.dad().holdsWords("Please take this"))
        assertNull(phone.chats.value.dad().messages.single { it.id == local }.notSent)
        // Settled: the record goes for every device, and the phone keeps nothing of it.
        pc.until("the record gone") { list -> list.dad().sendNotes.isEmpty() }
        assertTrue(memory.sends.none { it.refused != null })
        assertTrue("no notice: $said", said.isEmpty())
        phone.close(); pc.close()
    }

    @Test
    fun editPutsTheWordsBackAndSettlesTheRecord() = runBlocking {
        val saved = joined()
        val (phone, said) = opened(saved)
        val (pc, _) = opened(saved)
        val local = phone.send(DAD, "Fix this first", phone.chats.value.dad().members.first(), null).ids.single()
        phone.until("Not sent") { list -> list.dad().messages.singleOrNull { it.id == local }?.notSent != null }
        pc.until("the record on another device") { list -> list.dad().sendNotes.size == 1 }
        phone.editNotSent(local)
        phone.until("the words in the draft, the row gone") { list -> list.dad().let { it.draft == "Fix this first" && it.messages.none { m -> m.id == local } } }
        pc.until("the record gone") { list -> list.dad().sendNotes.isEmpty() }
        assertTrue("no notice: $said", said.isEmpty())
        phone.close(); pc.close()
    }

    /** Edit and then Retry tapped at once: the words wait in the draft and are not sent as well. */
    @Test
    fun retryAfterEditSendsNothing() = runBlocking {
        val saved = joined()
        val (phone, _) = opened(saved)
        val local = phone.send(DAD, "Either one", phone.chats.value.dad().members.first(), null).ids.single()
        phone.until("Not sent") { list -> list.dad().messages.singleOrNull { it.id == local }?.notSent != null }
        takingSends(phone)
        phone.editNotSent(local)
        phone.retrySend(local)
        phone.until("the words in the draft") { list -> list.dad().draft == "Either one" }
        delay(1500)
        assertEquals("not sent as well", 0, phone.chats.value.dad().holdsWords("Either one"))
        phone.close()
    }

    /** A retry the phone can't write down first is not sent: the refusal stays, with its Retry, and the phone says why. */
    @Test
    fun aRetryThePhoneCannotKeepIsNotSent() = runBlocking {
        val saved = joined()
        val memory = Kept()
        val (phone, said) = opened(saved, memory)
        val local = phone.send(DAD, "Keep me", phone.chats.value.dad().members.first(), null).ids.single()
        phone.until("Not sent") { list -> list.dad().messages.singleOrNull { it.id == local }?.notSent != null }
        withTimeout(5_000) { while (memory.sends.none { it.refused != null }) delay(10) }
        takingSends(phone)
        memory.sendsFail = true
        phone.retrySend(local)
        withTimeout(5_000) { while (said.none { it == LiveInbox.COULD_NOT_KEEP_RETRY }) delay(10) }
        delay(1500)
        val row = phone.chats.value.dad().messages.single { it.id == local }
        assertEquals(Status.Failed, row.status)
        assertTrue(row.notSent!!.canRetry)
        assertEquals(1, phone.chats.value.dad().holdsWords("Keep me"))
        assertEquals("the refusal still kept", 1, memory.sends.count { it.refused != null })
        // Once it can be written, Retry goes.
        memory.sendsFail = false
        phone.retrySend(local)
        phone.until("sent") { list -> list.dad().messages.single { it.id == local }.let { it.status != Status.Failed && it.status != Status.Sending } }
        phone.close()
    }

    @Test
    fun removeTakesTheRowAndTheRecordAway() = runBlocking {
        val saved = joined()
        val (phone, _) = opened(saved)
        val (pc, _) = opened(saved)
        val local = phone.send(DAD, "Never mind", phone.chats.value.dad().members.first(), null).ids.single()
        phone.until("Not sent") { list -> list.dad().messages.singleOrNull { it.id == local }?.notSent != null }
        pc.until("the record on another device") { list -> list.dad().sendNotes.size == 1 }
        phone.dismissSend(local)
        phone.until("the row gone") { list -> list.dad().messages.none { it.id == local } }
        pc.until("the record gone") { list -> list.dad().sendNotes.isEmpty() }
        assertEquals(0, phone.chats.value.dad().holdsWords("Never mind"))
        phone.close(); pc.close()
    }

    /** A refusal on the PC is the phone's banner, until the PC deals with it; the phone's own Dismiss takes one away for every device. */
    @Test
    fun aRefusalOnThePcIsABannerUntilItIsDealtWith() = runBlocking {
        val saved = joined()
        val (phone, said) = opened(saved)
        val pc = saved.connect("0.1-test-pc")
        try {
            suspend fun refusedOnPc(words: String): String {
                val operation = UUID.randomUUID().toString()
                val refused = runCatching { pc.call(Methods.MessagesSend, paramsOf(SendTextParams(operation, DAD, words)), mutating = true) }
                assertTrue("the sample refused it", refused.isFailure)
                return operation
            }
            val first = refusedOnPc("From the PC")
            val note = phone.until("the banner") { list -> list.dad().sendNotes.size == 1 }.dad().sendNotes.single()
            assertEquals(first, note.operationId)
            assertTrue(note.refused)
            assertFalse(note.scheduled)
            // The PC retried or removed it: its record goes, and the banner with it.
            pc.call(Methods.RefusedDismiss, paramsOf(RefusedDismissParams(UUID.randomUUID().toString(), first)), mutating = true)
            phone.until("the banner gone") { list -> list.dad().sendNotes.isEmpty() }
            // Dismissed on the phone: gone here, and for every device.
            val second = refusedOnPc("Again from the PC")
            val shown = phone.until("the banner again") { list -> list.dad().sendNotes.size == 1 }.dad().sendNotes.map { it.operationId }
            // One more arrives after the banner was drawn: Dismiss takes only what the person saw.
            val third = refusedOnPc("And once more")
            phone.until("the newer one too") { list -> list.dad().sendNotes.size == 2 }
            phone.dismissSendNotes(shown)
            phone.until("only what was shown dismissed") { list -> list.dad().sendNotes.map { it.operationId } == listOf(third) }
            val (later, _) = opened(saved)
            later.until("the newer one still kept for every device") { list -> list.dad().sendNotes.map { it.operationId } == listOf(third) }
            assertFalse(second in later.chats.value.dad().sendNotes.map { it.operationId })
            later.close()
            assertTrue("no notice: $said", said.isEmpty())
        } finally { pc.close() }
        phone.close()
    }

    /** A refused photo keeps its caption on its row rather than sending it alone as a text, and Retry sends both. */
    @Test
    fun aRefusedPhotoKeepsItsCaptionAndRetrySendsBoth() = runBlocking {
        val saved = joined()
        val (phone, said) = opened(saved)
        val photo = OutgoingFile("garden.png", "image/png", ByteArray(4096) { (it % 251).toByte() })
        val local = phone.sendFiles(DAD, listOf(photo), "From the garden", phone.chats.value.dad().members.first()).ids.single()
        val row = phone.until("the photo Not sent") { list -> list.dad().messages.singleOrNull { it.id == local }?.notSent != null }.dad().messages.single { it.id == local }
        assertEquals("From the garden", (row.body as Body.Photo).caption)
        assertTrue(row.notSent!!.canRetry)
        assertFalse("a photo has no words to edit", row.notSent.canEdit)
        delay(1500)
        assertEquals("the caption never went alone", 0, phone.chats.value.dad().holdsWords("From the garden"))
        assertTrue("no notice: $said", said.isEmpty())
        takingSends(phone)
        phone.retrySend(local)
        val sent = phone.until("the photo sent with its caption") { list ->
            list.dad().messages.singleOrNull { it.id == local }?.let { it.status != Status.Failed && it.status != Status.Sending && it.notSent == null } == true
        }.dad()
        assertEquals("From the garden", (sent.messages.single { it.id == local }.body as Body.Photo).caption)
        assertEquals(0, sent.holdsWords("From the garden"))
        phone.close()
    }

    /**
     * A refused Messenger album is one collage with one Retry: every tile names the album's send. The words that were to follow it never go and come back to
     * the box, as the PC gives back separate words after a set it didn't send; nothing is said beside the row.
     */
    @Test
    fun aRefusedAlbumIsOneSendWithOneRetry() = runBlocking {
        val saved = joined()
        val (phone, said) = opened(saved)
        phone.open(DANIELLE)
        phone.until("Danielle opened") { list -> list.single { it.id == DANIELLE }.loaded }
        val danielle = phone.chats.value.single { it.id == DANIELLE }
        val photos = listOf(OutgoingFile("one.jpg", "image/jpeg", ByteArray(4096) { 1 }), OutgoingFile("two.jpg", "image/jpeg", ByteArray(4096) { 2 }))
        phone.prepareFiles(DANIELLE, danielle.members.first(), photos)!!.join()
        val album = phone.sendFiles(DANIELLE, photos, "Both of them", danielle.members.first()).ids.first()
        val tiles = phone.until("the album Not sent") { list -> list.single { it.id == DANIELLE }.messages.count { it.notSent?.sendId == album } == 2 }
            .single { it.id == DANIELLE }.messages.filter { it.notSent != null }
        assertTrue(tiles.all { it.notSent!!.album && it.notSent.canRetry && it.notSent.sendId == album })
        phone.until("the words back in the box") { list -> list.single { it.id == DANIELLE }.let { it.draft == "Both of them" && it.holdsWords("Both of them") == 0 } }
        assertTrue("no notice: $said", said.isEmpty())
        takingSends(phone)
        phone.retrySend(album)
        phone.until("the album sent") { list -> list.single { it.id == DANIELLE }.messages.let { rows -> rows.none { it.notSent != null } && rows.any { it.id == album && it.status != Status.Failed } } }
        phone.close()
    }

    /** Refused words outlive the app as their row, with Retry; one only uncertain comes back as May not have sent, never with Retry. */
    @Test
    fun refusedWordsComeBackAsTheirRowAndAnUncertainOneNeverOffersRetry() = runBlocking {
        val saved = joined()
        val memory = Kept()
        val (first, _) = opened(saved, memory)
        first.send(DAD, "Still here", first.chats.value.dad().members.first(), null)
        first.until("Not sent") { list -> list.dad().messages.any { it.notSent != null } }
        withTimeout(5_000) { while (memory.sends.none { it.refused != null }) delay(10) }
        first.close()
        // And one whose answer was lost after it left, which the server's journal doesn't know.
        memory.sends = memory.sends + KeptSend(listOf(UUID.randomUUID().toString()), DAD, DAD, "Maybe went", Instant.now(), left = true)
        val (again, _) = opened(saved, memory)
        val chat = again.until("both back") { list -> list.dad().let { it.holdsWords("Still here") == 1 && it.holdsWords("Maybe went") == 1 } }.dad()
        val refused = chat.messages.single { (it.body as? Body.Text)?.text == "Still here" }
        assertEquals(Status.Failed, refused.status)
        assertTrue(refused.notSent!!.canRetry)
        val unsure = chat.messages.single { (it.body as? Body.Text)?.text == "Maybe went" }
        assertEquals(Status.Unknown, unsure.status)
        assertNull("an uncertain send is never offered Retry", unsure.notSent)
        again.retrySend(unsure.id)
        delay(1000)
        assertEquals(Status.Unknown, again.chats.value.dad().messages.single { it.id == unsure.id }.status)
        // Its own refusal's record is shown on the row, not as a banner.
        assertTrue(again.chats.value.dad().sendNotes.isEmpty())
        again.close()
    }

    private companion object {
        const val DAD = "google-direct:dad"
        const val DANIELLE = "messenger:danielle"
    }
}
