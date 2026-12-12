package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.DraftReply
import com.natvlabs.messagelink.protocol.NetworkJoin
import com.natvlabs.messagelink.protocol.ServerAddress
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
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
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Before
import org.junit.Test
import java.io.File
import java.nio.file.Files
import java.time.Instant
import java.util.Collections
import java.util.concurrent.TimeUnit

/**
 * The phone's shared writes against the sample server, two devices at once: what one sets shows on the other once the server has it, in the rows
 * the PC writes. Run by android/Test-Protocol.ps1.
 */
class SharedWritesTest {
    private var server: Process? = null
    private val lines: MutableList<String> = Collections.synchronizedList(mutableListOf())
    private lateinit var folder: File
    private var port = 0
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)

    @Before
    fun start() {
        val path = System.getenv("MESSAGES_SAMPLE_SERVER")
        assumeTrue("MESSAGES_SAMPLE_SERVER names no sample server; run android/Test-Protocol.ps1", path != null && File(path).exists())
        folder = Files.createTempDirectory("messages-sample-writes").toFile()
        val process = ProcessBuilder(path, "--data", folder.absolutePath, "--port", "0").redirectErrorStream(true).start()
        server = process
        Thread { process.inputStream.bufferedReader().forEachLine { lines.add(it) } }.apply { isDaemon = true }.start()
        val clock = System.nanoTime()
        while (port == 0) {
            lines.toList().firstNotNullOfOrNull { Regex("wss://127\\.0\\.0\\.1:(\\d+)").find(it)?.groupValues?.get(1)?.toInt() }?.let { port = it }
            check(System.nanoTime() - clock < TimeUnit.SECONDS.toNanos(30)) { "The sample server did not start" }
            Thread.sleep(20)
        }
    }

    @After
    fun stop() {
        scope.cancel()
        server?.destroy()
        server?.waitFor(5, TimeUnit.SECONDS)
        if (::folder.isInitialized) folder.deleteRecursively()
    }

    private suspend fun joined(name: String): SavedServer {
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
        throw AssertionError("$what never held", e)
    }

    private fun List<Chat>.of(id: String) = single { it.id == id }

    private suspend fun held(what: String, condition: () -> Boolean) = try {
        withTimeout(10_000) { while (!condition()) delay(20) }
    } catch (e: Exception) {
        throw AssertionError("$what never held", e)
    }

    // The other device is a second connection with the same token: the server spaces out requests to join, and every connection hears the shared
    // rows alike.
    private suspend fun twoDevices(): Pair<LiveInbox, LiveInbox> {
        val saved = joined("Pixel 10")
        val phone = LiveInbox(scope, saved, "0.1-test").also { it.start() }
        val other = LiveInbox(scope, saved, "0.1-test").also { it.start() }
        phone.until("the inbox") { list -> list.any { it.merged } }
        other.until("the other inbox") { list -> list.any { it.merged } }
        return phone to other
    }

    private fun noticeFrom(inbox: LiveInbox) = CompletableDeferred<String>().also { done ->
        scope.launch(start = CoroutineStart.UNDISPATCHED) { done.complete(inbox.notices.first()) }
    }

    @Test
    fun settingsShowOnTheOtherDevice() = runBlocking {
        val (phone, other) = twoDevices()
        val dad = "google-direct:dad"
        phone.setPinned(dad, true)
        phone.until("pinned here") { it.of(dad).pinned }
        other.until("pinned there") { it.of(dad).pinned && it.of(dad).pinRank == 0 }
        // A timed mute carries its end, which the menu names.
        val hour = Instant.now().plusSeconds(3600).truncatedTo(java.time.temporal.ChronoUnit.MILLIS)
        phone.setMuted(dad, true, hour)
        other.until("muted there until its end") { it.of(dad).muted && it.of(dad).mutedUntil == hour }
        phone.setMuted(dad, false)
        other.until("unmuted there") { !it.of(dad).muted }
        phone.snooze(dad, Instant.now().plusSeconds(1800))
        other.until("reminder there") { it.of(dad).snoozed }
        phone.snooze(dad, null)
        other.until("reminder called off there") { !it.of(dad).snoozed }
        // Marked unread there; reading it here takes the mark off everywhere.
        phone.until("read before") { it.of(dad).unread == 0 }
        phone.setMarkedUnread(dad, true)
        other.until("marked unread there") { it.of(dad).unread == 1 }
        phone.markRead(dad)
        other.until("the mark taken off there") { it.of(dad).unread == 0 }
        // Archive a merged conversation: a row of its own, apart from its members'.
        val becca = phone.chats.value.first { it.merged && it.title == "Becca" }.id
        phone.setArchived(becca, true)
        other.until("the merge archived there") { it.of(becca).archived }
        phone.setArchived(becca, false)
        other.until("the merge back there") { !it.of(becca).archived }
        // A merge's timed mute is its own field, its end with it.
        phone.setMuted(becca, true, hour)
        other.until("the merge muted there until its end") { it.of(becca).muted && it.of(becca).mutedUntil == hour }
        phone.setMuted(becca, false)
        other.until("the merge unmuted there") { !it.of(becca).muted && it.of(becca).mutedUntil == null }
        phone.close(); other.close()
    }

    @Test
    fun labelsAndMergesFollowTheOtherDevice() = runBlocking {
        val (phone, other) = twoDevices()
        val dad = "google-direct:dad"
        phone.createLabel("Errands", "teal", dad)
        other.until("the label there") { list -> list.of(dad).labels.any { it.name == "Errands" } }
        // Two devices make labels at once: both are kept, the later made again over the first (a conflict replayed).
        phone.createLabel("Work", "blue", null)
        other.createLabel("Gym", "green", null)
        // Labels on no conversation change no row of the list, so they are watched directly.
        held("both labels here") { phone.labels().map { it.name }.containsAll(listOf("Work", "Gym")) }
        held("both labels there") { other.labels().map { it.name }.containsAll(listOf("Work", "Gym")) }
        // A name another label has is refused, with words for the person.
        val notice = noticeFrom(phone)
        phone.createLabel("errands", "red", null)
        assertEquals("A label with this name already exists.", withTimeout(5000) { notice.await() })
        // Merge Dad with another single conversation: the merge shows on the other device, wearing Dad's label; unmerged, both wear it again.
        val second = phone.chats.value.first { it.canMerge && it.id != dad }.id
        assertTrue(phone.chats.value.single { it.id == dad }.canMerge)
        phone.merge(listOf(dad, second), "Dad")
        // The labels move in their own row, a moment after the merge (as on the PC).
        val merged = other.until("the merge there, wearing the label") { list -> list.any { it.merged && it.title == "Dad" && it.labels.any { l -> l.name == "Errands" } } }
            .first { it.merged && it.title == "Dad" }
        assertTrue(other.chats.value.none { it.id == dad })
        phone.unmerge(merged.id)
        other.until("unmerged there") { list -> list.any { it.id == dad } && list.any { it.id == second } && list.none { it.id == merged.id } }
        other.until("labels handed back") { list -> list.of(second).labels.any { it.name == "Errands" } }
        phone.close(); other.close()
    }

    @Test
    fun draftsGoToTheOtherDevice() = runBlocking {
        val (phone, other) = twoDevices()
        val dad = "google-direct:dad"
        phone.setDraft(dad, "Pick up milk")
        other.until("the draft there") { it.of(dad).draft == "Pick up milk" }
        phone.setDraft(dad, "")
        other.until("the draft gone there") { it.of(dad).draft == null }
        phone.close(); other.close()
    }

    /** A draft's reply goes with it as the PC keeps one: the message's id, its line as the PC words it, and the conversation it is in; then a reply alone. */
    @Test
    fun aDraftsReplyGoesWithIt() = runBlocking {
        val (phone, other) = twoDevices()
        val dad = "google-direct:dad"
        phone.open(dad)
        val answered = phone.until("Dad's messages") { list -> list.of(dad).let { it.loaded && it.messages.any { m -> !m.outgoing && m.scheduledFor == null } } }
            .of(dad).messages.last { !it.outgoing && it.scheduledFor == null }
        phone.setDraft(dad, "On my way", DraftReply(answered.id, "stand-in"))
        val there = other.until("the draft and its reply there") { it.of(dad).draft == "On my way" && it.of(dad).draftReply != null }.of(dad).draftReply!!
        assertEquals(answered.id, there.messageId)
        assertEquals(dad, there.chatId)
        assertEquals("Call me when you're out of the meeting", there.preview)
        // The words taken away and the reply kept: still a draft there, which the list shows no words for.
        phone.setDraft(dad, "", there)
        other.until("the reply alone there") { it.of(dad).draft == null && it.of(dad).draftReply?.messageId == answered.id }
        phone.setDraft(dad, "", null)
        other.until("nothing there") { it.of(dad).draftReply == null }
        phone.close(); other.close()
    }

    private suspend fun LiveInbox.savedUntil(what: String, condition: (com.natvlabs.messagelink.model.SavedList) -> Boolean) = try {
        withTimeout(10_000) { saved.first(condition) }
    } catch (e: Exception) {
        throw AssertionError("$what never held", e)
    }

    /**
     * Star (the PC's Saved Messages): a message starred here is saved there, both starring one at once leaves one saved and no words for either, and
     * unstarring there takes it off here.
     */
    @Test
    fun aStarGoesToTheOtherDevice() = runBlocking {
        val (phone, other) = twoDevices()
        val dad = "google-direct:dad"
        phone.open(dad)
        other.open(dad)
        val messages = phone.until("Dad's messages") { list -> list.of(dad).let { it.loaded && it.messages.count { m -> m.scheduledFor == null && !m.note } >= 2 } }
            .of(dad).messages.filter { it.scheduledFor == null && !it.note }
        other.until("Dad's messages there") { list -> list.of(dad).loaded }
        val first = messages.last()
        phone.setSaved(dad, first.id, true)
        val there = other.savedUntil("the star there") { it.items.any { item -> item.message.id == first.id } }.items.single()
        assertEquals(dad, there.chatId)
        assertEquals("Dad", there.title)
        assertTrue(there.key.startsWith("saved:"))
        // Starred on both at once: one create wins, the other takes its row as done, and nothing is said.
        val notice = noticeFrom(phone)
        val otherNotice = noticeFrom(other)
        val second = messages[messages.size - 2]
        phone.setSaved(dad, second.id, true)
        other.setSaved(dad, second.id, true)
        phone.savedUntil("both stars here") { it.items.size == 2 }
        other.savedUntil("both stars there") { it.items.size == 2 }
        delay(500)
        assertTrue(!notice.isCompleted && !otherNotice.isCompleted)
        // Newest saved first, as the PC lists them.
        assertEquals(second.id, phone.saved.value.items.first().message.id)
        // Unstarred there, by its row, as Saved Messages does: gone here.
        other.unsave(there.key)
        phone.savedUntil("the first star gone here") { list -> list.items.none { it.message.id == first.id } && list.items.size == 1 }
        phone.setSaved(dad, second.id, false)
        other.savedUntil("no stars there") { it.items.isEmpty() }
        phone.close(); other.close()
    }

    /** A change made with no connection waits on the phone, kept across a restart, and goes on the next one. */
    @Test
    fun aChangeMadeOfflineGoesLater() = runBlocking {
        val saved = joined("Pixel 10")
        val memory = Memory()
        val first = LiveInbox(scope, saved, "0.1-test", memory).also { it.start() }
        first.until("the inbox") { list -> list.any { it.merged } }
        withTimeout(10_000) { while (memory.kept == null) delay(20) }
        // No connection: the session is stopped, as it is a minute after the app leaves the screen.
        first.stop()
        first.setPinned("google-direct:dad", true)
        first.until("pinned here, offline") { it.of("google-direct:dad").pinned }
        withTimeout(5000) { while (memory.unsent.isEmpty()) delay(20) }
        first.close()
        // The next run: the unsent pin goes on its first connection, and another device sees it.
        val next = LiveInbox(scope, saved, "0.1-test", memory).also { it.start() }
        val other = LiveInbox(scope, saved, "0.1-test").also { it.start() }
        other.until("the pin there after the restart") { list -> list.any { it.id == "google-direct:dad" && it.pinned } }
        withTimeout(5000) { while (memory.unsent.isNotEmpty()) delay(20) }
        next.close(); other.close()
    }

    /**
     * Change custom name… on a merge: the merge's own name, trimmed, on every device. A name row left on the merge's own id goes in the same
     * write, as on the PC (RenameMergeAsync).
     */
    @Test
    fun aMergeRenamedIsRenamedOnTheOtherDevice() = runBlocking {
        val saved = joined("Pixel 10")
        val memory = Memory()
        val phone = LiveInbox(scope, saved, "0.1-test").also { it.start() }
        val other = LiveInbox(scope, saved, "0.1-test", memory).also { it.start() }
        val becca = phone.until("the inbox") { list -> list.any { it.merged && it.title == "Becca" } }.first { it.merged && it.title == "Becca" }.id
        other.until("the other inbox") { list -> list.any { it.id == becca } }
        val leftover = AvatarRows.conversationId(becca)
        // What the other device holds from the server, kept (as it is when the app leaves the screen) to be read.
        fun leftoverThere(): Boolean? { other.keep(); return memory.kept?.let { kept -> kept.shared.containsKey(NameRows.key(kept.profile!!, leftover)) } }
        phone.setName(leftover, "Left from before")
        held("the leftover there") { leftoverThere() == true }
        phone.renameMerge(becca, "  Becca and family ")
        phone.until("renamed here") { it.of(becca).title == "Becca and family" }
        other.until("renamed there") { it.of(becca).title == "Becca and family" }
        held("the leftover gone there") { leftoverThere() == false }
        // Blank changes nothing: a merge has no service name to go back to.
        phone.renameMerge(becca, "  ").join()
        assertEquals("Becca and family", phone.chats.value.of(becca).title)
        phone.close(); other.close()
    }

    /** What a run keeps, held in memory so a test can read it. */
    private class Memory : InboxMemory {
        @Volatile var kept: Remembered? = null
        @Volatile var unsent: List<SharedWriter.Kept> = emptyList()
        override fun readHead() = kept?.let { InboxMemory.headOf(it) }
        override fun read() = kept
        override fun write(remembered: Remembered) { kept = remembered }
        override fun forget() { kept = null }
        override fun readPending() = unsent
        override fun writePending(kept: List<SharedWriter.Kept>) { unsent = kept }
    }
}
