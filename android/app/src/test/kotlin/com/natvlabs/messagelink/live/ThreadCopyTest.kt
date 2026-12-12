package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.HistoryChange
import com.natvlabs.messagelink.protocol.HistoryOlderResult
import com.natvlabs.messagelink.protocol.HistorySyncResult
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import java.time.Instant
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test

// The phone's copies of a conversation (ThreadCopy, docs/GLOSSARY.md): the cached copy's one rule, without a server.
class ThreadCopyTest {
    private fun m(id: String, minute: Long, chat: String = "c") = ChatMessage(id = id, chatId = chat, timestamp = Instant.ofEpochSecond(minute * 60), text = id)
    private fun many(count: Int) = (1..count).map { m("m$it", it.toLong()) }

    @Test
    fun aCachedCopyHoldsOnlyItsNewestMessages() {
        val kept = KeptConversation(many(ThreadCopy.KEPT_MESSAGES + 5), oldestCursor = "x", hasMore = false, revision = "e.1").capped()
        assertEquals(ThreadCopy.KEPT_MESSAGES, kept.messages.size)
        assertEquals("m6", kept.messages.first().id)
        assertTrue(kept.hasMore && kept.trimmed)
        assertNull(kept.oldestCursor)
        assertEquals("e.1", kept.revision)
    }

    @Test
    fun aShortCopyIsKeptAsItIs() {
        val kept = KeptConversation(many(3), oldestCursor = "x", revision = "e.1")
        assertSame(kept, kept.capped())
    }

    @Test
    fun aCachedCopyTakesOnlyAChangeAtItsStart() {
        val kept = KeptConversation(listOf(m("a", 1), m("b", 2)), revision = "e.4")
        val next = ThreadCopy.taking(kept, HistoryChange("c", from = "e.3", to = "e.6", messages = listOf(m("c", 3)), removed = listOf("a")))!!
        assertEquals(listOf("b", "c"), next.messages.map { it.id })
        assertEquals("e.6", next.revision)
        assertNull(ThreadCopy.taking(kept, HistoryChange("c", from = "e.5", to = "e.6", messages = listOf(m("c", 3)))))
        assertNull(ThreadCopy.taking(kept, HistoryChange("c", from = "f.1", to = "f.2", messages = listOf(m("c", 3)))))
    }

    @Test
    fun aChangeThatOverfillsACachedCopyTrimsIt() {
        val kept = KeptConversation(many(ThreadCopy.KEPT_MESSAGES), revision = "e.1")
        val next = ThreadCopy.taking(kept, HistoryChange("c", from = "e.1", to = "e.2", messages = listOf(m("new", 5_000))))!!
        assertEquals(ThreadCopy.KEPT_MESSAGES, next.messages.size)
        assertEquals("new", next.messages.last().id)
        assertTrue(next.trimmed && next.hasMore)
        assertEquals("e.2", next.revision)
    }

    @Test
    fun aPushedMessageReplacesItsIdInOrder() {
        val kept = KeptConversation(listOf(m("a", 1), m("b", 3)), revision = "e.1")
        val next = ThreadCopy.withMessage(kept, m("p", 2))
        assertEquals(listOf("a", "p", "b"), next.messages.map { it.id })
        assertEquals("e.1", next.revision)
        val again = ThreadCopy.withMessage(next, m("p", 2).copy(text = "edited"))
        assertEquals(listOf("a", "p", "b"), again.messages.map { it.id })
        assertEquals("edited", again.messages[1].text)
    }

    @Test
    fun aPushThatTrimsACachedCopyKeepsItsRevision() {
        val next = ThreadCopy.withMessage(KeptConversation(many(ThreadCopy.KEPT_MESSAGES), revision = "e.1"), m("p", 5_000))
        assertEquals(ThreadCopy.KEPT_MESSAGES, next.messages.size)
        assertEquals("p", next.messages.last().id)
        assertTrue(next.trimmed && next.hasMore)
        assertEquals("e.1", next.revision)
    }

    @Test
    fun theCarDrawsACachedCopyWithTheListsNewerLine() {
        val kept = KeptConversation(listOf(m("a", 1), m("b", 2)))
        assertEquals(listOf("a", "b", "line"), ThreadCopy.keptLines(kept, m("line", 3)) { true }.map { it.id })
        assertEquals(listOf("a", "b"), ThreadCopy.keptLines(kept, m("b", 2)) { true }.map { it.id })
        assertEquals(listOf("a", "b"), ThreadCopy.keptLines(kept, m("old", 0)) { true }.map { it.id })
        assertEquals(listOf("line"), ThreadCopy.keptLines(null, m("line", 3)) { true }.map { it.id })
        assertFalse(ThreadCopy.keptLines(kept, null) { it.id != "a" }.any { it.id == "a" })
        // The thread's own rule (withRowLine): never a stand-in, and at the same minute only a line after the last by sort key.
        assertEquals(listOf("a", "b"), ThreadCopy.keptLines(kept, m("google-direct:preview:c", 3)) { true }.map { it.id })
        val sorted = KeptConversation(listOf(m("a", 1), m("b", 2).copy(sortKey = "5")))
        assertEquals(listOf("a", "b"), ThreadCopy.keptLines(sorted, m("line", 2).copy(sortKey = "4")) { true }.map { it.id })
        assertEquals(listOf("a", "b", "line"), ThreadCopy.keptLines(sorted, m("line", 2).copy(sortKey = "6")) { true }.map { it.id })
    }

    // ---- Holding, opening and drawing a thread, on a clock of its own ----

    private class Memory : InboxMemory {
        override fun readHead(): Remembered? = null
        override fun read(): Remembered? = null
        override fun write(remembered: Remembered) {}
        override fun forget() {}
        val conversations = HashMap<String, KeptConversation>()
        override fun readConversation(chatId: String) = conversations[chatId]
        override fun writeConversation(chatId: String, kept: KeptConversation) { conversations[chatId] = kept }
        override fun keepsConversation(chatId: String) = chatId in conversations
    }

    private var now = 0L
    // Writes the cached copies as they are asked for, on the test's own thread.
    private fun copies(memory: InboxMemory? = Memory()) = ThreadCopy(memory, CoroutineScope(Dispatchers.Unconfined), {}, Dispatchers.Unconfined) { now }
    private fun row(id: String, line: ChatMessage?) = ChatSummary(id = id, preview = line)
    private fun ThreadCopy.Drawn.ids() = messages.map { it.id }

    // What the open thread of [chats] draws, by id ([ThreadCopy.thread] over what [draw] says).
    private fun ThreadCopy.Drawn.thread() = ThreadCopy.thread(Chat("c", "Sample", emptyList(), emptyList(),
        messages = messages.map { Message(it.id, false, null, Service.Messenger, null, Body.Text(it.id), java.time.Instant.parse("2026-12-01T12:00:00Z")) },
        threadLeavesOut = leftOut, loaded = loaded)).messages.map { it.id }

    /**
     * A conversation whose cached copy is behind opens with that copy whole, without the list's newest line while connected; the page then brings the
     * messages it lacks at the bottom, the line with them, and nothing above.
     */
    @Test
    fun aCopyBehindDrawsWholeAndThePageComesAtTheBottom() = runBlocking {
        val memory = Memory().apply { conversations["c"] = KeptConversation(listOf(m("a", 1), m("b", 2)), revision = "e.1") }
        val copies = copies(memory)
        val line = m("line", 10)
        assertEquals(listOf("c"), copies.toRead(listOf("c")))
        copies.beginReading(listOf("c"))
        assertEquals(1, copies.recallKept(listOf("c"))!!.size)
        val kept = copies.draw(listOf(row("c", line)), merge = false, connected = true) { null }
        assertEquals("the row keeps its line", listOf("a", "b", "line"), kept.ids())
        assertEquals("the thread draws the copy alone", listOf("a", "b"), kept.thread())
        assertTrue(kept.loaded && !kept.fresh)
        // The page: the messages before the line, and the line, together after the copy.
        copies.synced("c", HistorySyncResult("e.3", messages = listOf(m("x", 9), line)))
        copies.endReading(listOf("c"))
        val read = copies.draw(listOf(row("c", line)), merge = false, connected = true) { null }
        assertEquals(listOf("a", "b", "x", "line"), read.thread())
        assertTrue(read.leftOut.isEmpty() && read.loaded && read.fresh)
        assertEquals("kept at its new revision", "e.3", memory.conversations["c"]!!.revision)
    }

    /** Not connected, no page is coming: the copy draws with the list's newer line after it at once, and stays not read. */
    @Test
    fun notConnectedTheLineIsDrawnAtOnce() = runBlocking {
        val copies = copies(Memory().apply { conversations["c"] = KeptConversation(listOf(m("a", 1)), revision = "e.1") })
        copies.beginReading(listOf("c"))
        copies.recallKept(listOf("c"))
        val drawn = copies.draw(listOf(row("c", m("line", 10))), merge = false, connected = false) { null }
        assertEquals(listOf("a", "line"), drawn.thread())
        assertFalse("still not read", drawn.fresh)
    }

    /** With nothing kept on the phone, the thread draws nothing until the page comes, connected or not: never the list's newest alone. */
    @Test
    fun withNothingKeptTheThreadWaitsForItsPage() = runBlocking {
        val copies = copies(Memory())
        val chats = listOf(row("c", m("line", 10)))
        assertEquals(listOf("c"), copies.toRead(listOf("c")))
        copies.beginReading(listOf("c"))
        assertEquals(emptyList<KeptConversation>(), copies.recallKept(listOf("c")))
        for (connected in listOf(true, false)) {
            val waiting = copies.draw(chats, merge = false, connected) { null }
            assertEquals("the row keeps its line", listOf("line"), waiting.ids())
            assertFalse(waiting.loaded)
            assertEquals("connected=$connected", emptyList<String>(), waiting.thread())
        }
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("a", 1), m("line", 10))))
        copies.endReading(listOf("c"))
        assertEquals("then whole at once", listOf("a", "line"), copies.draw(chats, merge = false, connected = true) { null }.thread())
    }

    /**
     * A page that failed while connected says so, with nothing kept and with a copy behind the server alike, but not while the phone is away (the
     * connection reads it again) or while it is being read once more; the page coming ends it.
     */
    @Test
    fun aFailedPageSaysSoUntilAPageComes() = runBlocking {
        val copies = copies(Memory().apply { conversations["kept"] = KeptConversation(listOf(m("a", 1, "kept")), revision = "e.1") })
        val empty = listOf(row("c", m("line", 10)))
        val behind = listOf(row("kept", m("newer", 10, "kept")))
        copies.recallKept(listOf("kept"))
        assertFalse("nothing failed yet", copies.draw(empty, merge = false, connected = true) { null }.failed)
        copies.pageFailed("c")
        copies.pageFailed("kept")
        assertTrue("nothing kept", copies.draw(empty, merge = false, connected = true) { null }.failed)
        assertTrue("a copy behind", copies.draw(behind, merge = false, connected = true) { null }.failed)
        assertFalse("not while away", copies.draw(empty, merge = false, connected = false) { null }.failed)
        // Try again: asked once more, and only for what failed.
        assertEquals(listOf("c"), copies.retry(listOf("c", "other")))
        copies.beginReading(listOf("c"))
        assertFalse("not while read again", copies.draw(empty, merge = false, connected = true) { null }.failed)
        copies.endReading(listOf("c"))
        copies.pageFailed("c")
        assertTrue("failed again", copies.draw(empty, merge = false, connected = true) { null }.failed)
        assertEquals("a second tap asks again", listOf("c"), copies.retry(listOf("c")))
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("a", 1), m("line", 10))))
        assertFalse("its page came", copies.draw(empty, merge = false, connected = true) { null }.failed)
        copies.pageFailed("c")
        assertFalse("a read that failed after another brought it", copies.draw(empty, merge = false, connected = true) { null }.failed)
        copies.synced("kept", HistorySyncResult("e.2", messages = listOf(m("newer", 10, "kept"))))
        assertFalse(copies.draw(behind, merge = false, connected = true) { null }.failed)
    }

    /** A send on its way or a scheduled message is drawn in a thread waiting for its page: they are this phone's, not the page's. */
    @Test
    fun aWaitingThreadDrawsOnlyWhatThisPhoneSends() {
        fun message(id: String) = Message(id, true, null, Service.Messenger, null, Body.Text(id), java.time.Instant.parse("2026-12-01T12:00:00Z"))
        val later = message("s1").copy(scheduledFor = java.time.LocalDateTime.of(2026, 12, 2, 9, 0))
        val chat = Chat("c", "Sample", emptyList(), emptyList(), messages = listOf(message("line"), message(ThreadCopy.LOCAL_SEND + "1"), later), loaded = false)
        assertEquals(listOf(ThreadCopy.LOCAL_SEND + "1", "s1"), ThreadCopy.thread(chat).messages.map { it.id })
    }

    /**
     * A message a push put in past the copy's revision (the app away from the server) is left out while connected until the sync fills the gap before it,
     * and drawn when not connected; the same once it is kept on the phone and opened again.
     */
    @Test
    fun aPushedMessagePastTheCopyWaitsForTheSyncWhileConnected() = runBlocking {
        val memory = Memory()
        val copies = copies(memory)
        copies.visit(listOf("c"))
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("a", 1))))
        copies.pushed("c", m("p", 10))
        val chats = listOf(row("c", m("p", 10)))
        assertEquals(listOf("a"), copies.draw(chats, merge = false, connected = true) { null }.thread())
        assertEquals(listOf("a", "p"), copies.draw(chats, merge = false, connected = false) { null }.thread())
        // Kept on the phone with the mark, and read back with it.
        copies.keepAll()
        copies.forget("c")
        assertEquals(listOf("p"), memory.conversations["c"]!!.ahead)
        copies.recallKept(listOf("c"))
        assertEquals(listOf("a"), copies.draw(chats, merge = false, connected = true) { null }.thread())
        // The sync brings what came before it, and it with them.
        copies.synced("c", HistorySyncResult("e.3", messages = listOf(m("b", 5), m("p", 10))))
        assertEquals(listOf("a", "b", "p"), copies.draw(chats, merge = false, connected = true) { null }.thread())
        assertEquals(emptyList<String>(), memory.conversations["c"]!!.ahead)
    }

    /** A push into a copy kept on the phone marks it ahead; a change or sync that brings it takes the mark off. */
    @Test
    fun aKeptCopyMarksWhatAPushPutPastIt() {
        val kept = ThreadCopy.withMessage(KeptConversation(listOf(m("a", 1)), revision = "e.1"), m("p", 10))
        assertEquals(listOf("p"), kept.ahead)
        assertEquals(listOf("p"), ThreadCopy.withMessage(kept, m("p", 10)).ahead)
        assertEquals("one it already held from the server", listOf("p"), ThreadCopy.withMessage(kept, m("a", 1)).ahead)
        assertEquals("a change without it", listOf("p"), ThreadCopy.taking(kept, HistoryChange("c", from = "e.1", to = "e.2", messages = listOf(m("b", 2))))!!.ahead)
        assertEquals(emptyList<String>(), ThreadCopy.taking(kept, HistoryChange("c", from = "e.1", to = "e.2", messages = listOf(m("p", 10))))!!.ahead)
        assertEquals(emptyList<String>(), ThreadCopy.syncedKept(kept, "e.1", HistorySyncResult("e.4", messages = listOf(m("b", 2))))!!.ahead)
    }

    /** A message resolved live for a copy behind the server waits for its page while connected, as a push does; for a copy up to date it is drawn at once. */
    @Test
    fun aLiveMessageIntoACopyBehindWaitsForItsPage() = runBlocking {
        val copies = copies(Memory().apply { conversations["c"] = KeptConversation(listOf(m("a", 1)), revision = "e.1") })
        copies.recallKept(listOf("c"))
        copies.resolved("c", copies.handle("c"), m("new", 10))
        val chats = listOf(row("c", m("new", 10)))
        assertEquals(listOf("a"), copies.draw(chats, merge = false, connected = true) { null }.thread())
        copies.synced("c", HistorySyncResult("e.3", messages = listOf(m("b", 5), m("new", 10))))
        assertEquals(listOf("a", "b", "new"), copies.draw(chats, merge = false, connected = true) { null }.thread())
        copies.resolved("c", copies.handle("c"), m("next", 11))
        assertEquals(listOf("a", "b", "new", "next"), copies.draw(listOf(row("c", m("next", 11))), merge = false, connected = true) { null }.thread())
    }

    /** A merge member's pushed message is no part of what its copy holds: it still waits for the page that fills the gap before it. */
    @Test
    fun aPushedMessageDoesNotEndAMergesWait() = runBlocking {
        val copies = copies(Memory().apply { conversations["google"] = KeptConversation((10L..20L).map { m("g$it", it, "google") }, revision = "e.1") })
        copies.synced("messenger", HistorySyncResult("e.1", messages = (1L..50L).map { m("f$it", it, "messenger") }))
        copies.recallKept(listOf("google"))
        copies.pushed("google", m("g40", 40, "google"))
        copies.beginReading(listOf("google"))
        assertTrue(copies.reading("google"))
        val chats = listOf(row("google", m("g40", 40, "google")), row("messenger", m("f50", 50, "messenger")))
        assertFalse(copies.draw(chats, merge = true, connected = true) { null }.loaded)
    }

    /** A merge whose member being read stops short of its newest waits whole while connected, rather than drawing the others back to that newest. */
    @Test
    fun aMergeWithAMemberShortOfItsNewestWaitsWhileConnected() = runBlocking {
        val copies = copies(Memory().apply { conversations["google"] = KeptConversation((10L..20L).map { m("g$it", it, "google") }, revision = "e.1") })
        copies.synced("messenger", HistorySyncResult("e.1", messages = (1L..30L).map { m("f$it", it, "messenger") }))
        copies.beginReading(listOf("google"))
        copies.recallKept(listOf("google"))
        val chats = listOf(row("google", m("g40", 40, "google")), row("messenger", m("f30", 30, "messenger")))
        assertFalse(copies.draw(chats, merge = true, connected = true) { null }.loaded)
        assertTrue("no page is coming", copies.draw(chats, merge = true, connected = false) { null }.loaded)
        copies.endReading(listOf("google"))
        assertTrue("the read is over", copies.draw(chats, merge = true, connected = true) { null }.loaded)
    }

    /** A line of the service's own wording (a stand-in) is never drawn as a message, and one not newer than the copy is not drawn twice. */
    @Test
    fun aStaleCopyDrawsOnlyANewerLineOfTheServersOwn() = runBlocking {
        val copies = copies(Memory().apply { conversations["c"] = KeptConversation(listOf(m("a", 1), m("b", 2)), revision = "e.1") })
        copies.recallKept(listOf("c"))
        assertEquals(listOf("a", "b"), copies.draw(listOf(row("c", m("x:preview", 10))), merge = false, connected = true) { null }.ids())
        assertEquals(listOf("a", "b"), copies.draw(listOf(row("c", m("old", 0))), merge = false, connected = true) { null }.ids())
        assertEquals(listOf("a", "b"), copies.draw(listOf(row("c", m("b", 2))), merge = false, connected = true) { null }.ids())
    }

    /** A merge draws a call record from its preview, loaded without a read; a member not held draws the list's line and is not loaded. */
    @Test
    fun aMergeDrawsEachMemberAsItIsHeld() {
        val copies = copies()
        copies.synced("text", HistorySyncResult("e.1", messages = listOf(m("t1", 1), m("t2", 2)), moreOlder = true))
        val call = ChatSummary(id = "call", preview = m("rang", 3, "call"), isCallHistory = true)
        val drawn = copies.draw(listOf(row("text", m("t2", 2)), call), merge = true, connected = true) { id -> if (id == "call") m("rang", 3, "call") else null }
        assertEquals(listOf("t1", "t2", "rang"), drawn.ids())
        assertTrue("a call record is whole in its preview", drawn.loaded)
        assertFalse("but only in a merge", copies.draw(listOf(call), merge = false, connected = true) { m("rang", 3, "call") }.loaded)
        assertTrue(drawn.olderAvailable && drawn.fresh)
        assertFalse(copies.draw(listOf(row("text", null), row("other", m("o", 4))), merge = true, connected = true) { null }.loaded)
    }

    @Test
    fun aChangeAtTheCopysStartIsTakenAndKept() = runBlocking {
        val memory = Memory()
        val copies = copies(memory)
        copies.synced("c", HistorySyncResult("e.2", messages = listOf(m("a", 1))))
        assertFalse(copies.changed(HistoryChange("c", from = "e.2", to = "e.3", messages = listOf(m("b", 2)))))
        assertEquals(listOf("a", "b"), copies.messagesOf("c")!!.map { it.id })
        assertEquals("e.3", memory.conversations["c"]!!.revision)
        // Already held: nothing again.
        assertFalse(copies.changed(HistoryChange("c", from = "e.1", to = "e.3", messages = listOf(m("old-edit", 2)))))
        assertEquals(listOf("a", "b"), copies.messagesOf("c")!!.map { it.id })
        assertFalse(copies.isStale("c"))
    }

    @Test
    fun aCopyBehindAChangeIsReadAgain() = runBlocking {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.2", messages = listOf(m("a", 1))))
        assertTrue(copies.changed(HistoryChange("c", from = "e.5", to = "e.6", messages = listOf(m("b", 2)))))
        assertTrue(copies.isStale("c"))
        assertEquals(listOf("c"), copies.toRead(listOf("c")))
        assertFalse(copies.draw(listOf(row("c", null)), merge = false, connected = true) { null }.fresh)
    }

    @Test
    fun aChangeToAConversationNotHeldGoesIntoItsCachedCopy() = runBlocking {
        val memory = Memory().apply { conversations["c"] = KeptConversation(listOf(m("a", 1)), revision = "e.2") }
        val copies = copies(memory)
        assertFalse(copies.changed(HistoryChange("c", from = "e.2", to = "e.4", messages = listOf(m("b", 2)))))
        assertFalse(copies.holds("c"))
        assertEquals(listOf("a", "b"), memory.conversations["c"]!!.messages.map { it.id })
        assertEquals("e.4", memory.conversations["c"]!!.revision)
    }

    /** A sync's answer read before a change the copy took since is older than the copy: it would drop that arrival or put back an older edit. */
    @Test
    fun aSyncAnswerOlderThanTheCopyIsLeft() = runBlocking {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.2", messages = listOf(m("a", 1))))
        copies.changed(HistoryChange("c", from = "e.2", to = "e.5", messages = listOf(m("b", 2))))
        copies.synced("c", HistorySyncResult("e.3", reset = true, messages = listOf(m("a", 1))))
        assertEquals(listOf("a", "b"), copies.messagesOf("c")!!.map { it.id })
        assertEquals("e.5", copies.syncRevision("c"))
    }

    /** An empty copy asks for the newest, not for what changed since its revision. */
    @Test
    fun anEmptyCopySyncsFromNothing() {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.2"))
        assertNull(copies.syncRevision("c"))
    }

    /** Closed copies past the newest few go from memory, kept on the phone first; the one on screen and one with a send on its way stay. */
    @Test
    fun closedCopiesPastTheNewestFewAreLetGo() {
        val memory = Memory()
        val copies = copies(memory)
        val ids = (0..ThreadCopy.HELD_CLOSED + 2).map { "c$it" }
        for (id in ids) {
            copies.visit(listOf(id))
            copies.synced(id, HistorySyncResult("e.1", messages = listOf(m("$id-a", 1, id))))
        }
        // Changed here since it was last kept: kept again as it goes.
        copies.edit(ids[1]) { it + m("${ids[1]}-b", 2, ids[1]) }
        val going = copies.letGo(open = listOf(ids.last())) { it == ids.first() }
        assertEquals(listOf(ids[1]), going)
        assertFalse(copies.holds(ids[1]))
        assertTrue(copies.holds(ids.first()) && copies.holds(ids.last()))
        assertEquals("kept as it goes", listOf("${ids[1]}-a", "${ids[1]}-b"), memory.conversations[ids[1]]!!.messages.map { it.id })
        assertTrue("nothing more to let go", copies.letGo(open = listOf(ids.last())) { it == ids.first() }.isEmpty())
    }

    @Test
    fun withNothingKeptOnThePhoneNothingIsLetGo() {
        val copies = copies(memory = null)
        val ids = (0..ThreadCopy.HELD_CLOSED + 2).map { "c$it" }
        for (id in ids) { copies.visit(listOf(id)); copies.synced(id, HistorySyncResult("e.1", messages = listOf(m("$id-a", 1, id)))) }
        assertTrue(copies.letGo(emptyList()) { false }.isEmpty())
    }

    /** A copy the server found different is read again when next opened, unless it moved on since it was compared. */
    @Test
    fun aCopyThatDiffersIsReadAgainUnlessItMovedOn() {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.2", messages = listOf(m("a", 1))))
        assertEquals(listOf("c"), copies.digests(64).map { it.chatId })
        assertFalse(copies.differs("c", "e.1"))
        assertTrue(copies.differs("c", "e.2"))
        assertTrue(copies.isStale("c"))
        assertTrue("only copies read since are compared", copies.digests(64).isEmpty())
    }

    /** A push's message goes into the copy held, or the one kept on the phone when none is held. */
    @Test
    fun aPushedMessageGoesWhereTheCopyIs() = runBlocking {
        val memory = Memory().apply { conversations["kept"] = KeptConversation(listOf(m("a", 1)), revision = "e.1") }
        val copies = copies(memory)
        copies.synced("held", HistorySyncResult("e.1", messages = listOf(m("h", 1, "held"))))
        copies.pushed("held", m("p", 2, "held"))
        copies.pushed("kept", m("q", 2))
        assertEquals(listOf("h", "p"), copies.messagesOf("held")!!.map { it.id })
        assertEquals(listOf("a", "q"), memory.conversations["kept"]!!.messages.map { it.id })
    }

    // ---- Older pages ----

    private class Older(val pages: Map<String, List<HistoryOlderResult>>) {
        val asked = ArrayList<Pair<String, String>>()
        private val next = HashMap<String, Int>()
        suspend fun read(member: String, oldest: ChatMessage): HistoryOlderResult {
            asked += member to oldest.id
            val i = next.merge(member, 1, Int::plus)!! - 1
            return pages[member]?.getOrNull(i) ?: throw java.io.IOException("no page")
        }
    }

    private suspend fun ThreadCopy.older(id: String, members: List<String>, older: Older, line: (String) -> ChatMessage? = { null }, drew: () -> Unit = {}) =
        loadOlder(id, members.size > 1, { members }, { false }, line, older::read, drew)

    @Test
    fun anOlderPageJoinsTheCopyAndIsKept() = runBlocking {
        val memory = Memory()
        val copies = copies(memory)
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("c", 3), m("d", 4)), moreOlder = true))
        val older = Older(mapOf("c" to listOf(HistoryOlderResult(listOf(m("a", 1), m("b", 2)), more = false))))
        var drawn = 0
        copies.older("c", listOf("c"), older) { drawn++ }
        assertEquals(listOf("c" to "c"), older.asked)
        assertEquals(listOf("a", "b", "c", "d"), copies.messagesOf("c")!!.map { it.id })
        assertEquals(listOf("a", "b", "c", "d"), memory.conversations["c"]!!.messages.map { it.id })
        assertFalse(copies.draw(listOf(row("c", null)), merge = false, connected = true) { null }.olderAvailable)
        assertEquals(1, drawn)
        // Read to its start: nothing more is asked.
        copies.older("c", listOf("c"), older)
        assertEquals(1, older.asked.size)
    }

    /** One that did not come is asked again once, at the next subscription, if it is still on screen; then it waits for the one after. */
    @Test
    fun aFailedOlderPageIsAskedAgainAtTheNextSubscription() = runBlocking {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("c", 3)), moreOlder = true))
        copies.older("c", listOf("c"), Older(emptyMap()))
        assertTrue("left as it was", copies.draw(listOf(row("c", null)), merge = false, connected = true) { null }.olderAvailable)
        assertNull("not on screen", copies.olderRetryDue("other"))
        copies.older("c", listOf("c"), Older(emptyMap()))
        assertEquals("c", copies.olderRetryDue("c"))
        assertNull(copies.olderRetryDue("c"))
    }

    @Test
    fun oneOlderLoadAtATime() = runBlocking {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("c", 3)), moreOlder = true))
        val gate = kotlinx.coroutines.CompletableDeferred<Unit>()
        var reads = 0
        val first = launch(Dispatchers.Unconfined) {
            copies.loadOlder("c", false, { listOf("c") }, { false }, { null }, { _, _ -> reads++; gate.await(); HistoryOlderResult(listOf(m("b", 2)), more = true) }, {})
        }
        copies.loadOlder("c", false, { listOf("c") }, { false }, { null }, { _, _ -> reads++; HistoryOlderResult() }, {})
        assertEquals(1, reads)
        gate.complete(Unit)
        first.join()
        assertEquals(listOf("b", "c"), copies.messagesOf("c")!!.map { it.id })
    }

    /**
     * A merge reads the member holding the rest back, again (or the next one behind) until enough rows show: reading every member at once brought each its
     * own stretch while the rows that showed stayed few.
     */
    @Test
    fun aMergeReadsTheMemberHoldingTheRestBack() = runBlocking {
        val copies = copies()
        // Google's page reaches back a few minutes, Messenger's much further.
        copies.synced("google", HistorySyncResult("e.1", messages = (900L..950L).map { m("g$it", it, "google") }, moreOlder = true))
        copies.synced("messenger", HistorySyncResult("e.1", messages = (100L..950L step 10).map { m("f$it", it, "messenger") }, moreOlder = true))
        fun page(from: Long, to: Long) = HistoryOlderResult((from until to).map { m("g$it", it, "google") }, more = true)
        val older = Older(mapOf("google" to listOf(page(890, 900), page(880, 890), page(870, 880), page(860, 870), page(850, 860))))
        var drawn = 0
        copies.older("merged:x", listOf("google", "messenger"), older) { drawn++ }
        assertTrue("only Google was read: ${older.asked}", older.asked.all { it.first == "google" })
        assertEquals("at most four reads for one scroll", ThreadCopy.MERGE_OLDER_READS, older.asked.size)
        assertEquals("each page drawn, and once at the end", ThreadCopy.MERGE_OLDER_READS + 1, drawn)
        assertEquals(java.time.Instant.ofEpochSecond(860 * 60), copies.readBackTo(listOf("google", "messenger"), { false }, { null }))
    }

    /**
     * Where a merge sends is looked for further back from the server's copy: the member holding the rest back is read first, page after page, until
     * the shown part settles it, so an incoming message found is newer than anything still unread on another member.
     */
    @Test
    fun aMergeLooksBackFromTheMemberHoldingTheRestBackUntilSettled() = runBlocking {
        val copies = copies()
        fun mine(id: String, minute: Long, chat: String) = m(id, minute, chat).copy(isOutgoing = true)
        // Each first page only the user's own; Messenger's reaches back further.
        copies.synced("google", HistorySyncResult("e.1", messages = (90L..99L).map { mine("g$it", it, "google") }, moreOlder = true))
        copies.synced("messenger", HistorySyncResult("e.1", messages = (60L..99L step 3).map { mine("f$it", it, "messenger") }, moreOlder = true))
        val members = listOf("google", "messenger")
        // Settled once an incoming message shows in what the merge shows whole, as the route judges it.
        fun settled(): Boolean {
            val edge = copies.readBackTo(members, { false }, { null })
            return members.any { id -> copies.messagesOf(id)!!.any { !it.isOutgoing && (edge == null || !it.timestamp.isBefore(edge)) } }
        }
        // Messenger's own incoming at minute 40 is further back than Google's copy reaches: only Google's pages decide until Google's edge passes it.
        val older = Older(mapOf(
            "google" to listOf(HistoryOlderResult((80L..89L).map { mine("g$it", it, "google") }, more = true),
                HistoryOlderResult((70L..79L).map { mine("g$it", it, "google") } + m("in72", 72, "google"), more = true)),
            "messenger" to listOf(HistoryOlderResult(listOf(m("in40", 40, "messenger")), more = true))))
        var drawn = 0
        assertTrue(copies.lookBack("merged:x", { members }, { false }, { null }, older::read, ::settled) { drawn++ })
        assertEquals("the member behind first, until settled", listOf("google" to "g90", "google" to "g80"), older.asked)
        assertEquals(2, drawn)
        assertTrue(copies.messagesOf("google")!!.any { it.id == "in72" })
    }

    /** The server's copy running out stops the look-back unsettled, and that member still reads on from the service when the person scrolls. */
    @Test
    fun aLookBackStopsWhereTheServersCopyEnds() = runBlocking {
        val memory = Memory()
        val copies = copies(memory)
        copies.synced("google", HistorySyncResult("e.1", messages = listOf(m("g9", 9, "google").copy(isOutgoing = true)), moreOlder = true))
        copies.synced("messenger", HistorySyncResult("e.1", messages = listOf(m("f5", 5, "messenger").copy(isOutgoing = true)), moreOlder = true))
        val members = listOf("google", "messenger")
        // The server holds nothing older of Google's, though the service may.
        val older = Older(mapOf("google" to listOf(HistoryOlderResult(emptyList(), more = false, complete = false))))
        assertFalse(copies.lookBack("merged:x", { members }, { false }, { null }, older::read, { false }) {})
        assertEquals(1, older.asked.size)
        assertTrue("still more to read when scrolled", copies.draw(listOf(row("google", null)), merge = false, connected = true) { null }.olderAvailable)
        // A read that fails stops it too.
        assertFalse(copies.lookBack("merged:x", { members }, { false }, { null }, Older(emptyMap())::read, { false }) {})
        // The service's start, as the server knows it: the member is read to its start, and kept so, though no message came.
        val start = Older(mapOf("google" to listOf(HistoryOlderResult(emptyList(), more = false, complete = true))))
        assertFalse(copies.lookBack("merged:x", { members }, { false }, { null }, start::read, { false }) {})
        assertFalse(copies.draw(listOf(row("google", null)), merge = false, connected = true) { null }.olderAvailable)
        assertFalse("the flag alone is kept", memory.conversations["google"]!!.hasMore)
    }

    /** The server's copy ending with a page still in it stops at once, without asking it again for what it said it does not hold. */
    @Test
    fun aLookBackAsksNoMoreOfACopyThatEnded() = runBlocking {
        val copies = copies()
        copies.synced("google", HistorySyncResult("e.1", messages = listOf(m("g9", 9, "google").copy(isOutgoing = true)), moreOlder = true))
        copies.synced("messenger", HistorySyncResult("e.1", messages = listOf(m("f5", 5, "messenger").copy(isOutgoing = true)), moreOlder = true))
        val older = Older(mapOf("google" to listOf(HistoryOlderResult(listOf(m("g8", 8, "google").copy(isOutgoing = true)), more = false, complete = false))))
        var drawn = 0
        assertFalse(copies.lookBack("merged:x", { listOf("google", "messenger") }, { false }, { null }, older::read, { false }) { drawn++ })
        assertEquals(1, older.asked.size)
        assertEquals("what came is drawn", 1, drawn)
        assertTrue(copies.messagesOf("google")!!.any { it.id == "g8" })
    }

    /** A merge opened again while an earlier visit's look-back still reads waits for it and judges afresh, rather than giving up unread. */
    @Test
    fun aLookBackOfAnEarlierVisitIsWaitedFor() = runBlocking {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("c", 3, "c").copy(isOutgoing = true)), moreOlder = true))
        copies.synced("d", HistorySyncResult("e.1", messages = listOf(m("d", 2, "d").copy(isOutgoing = true)), moreOlder = true))
        val gate = kotlinx.coroutines.CompletableDeferred<Unit>()
        var firstVisit = true
        val earlier = launch(Dispatchers.Unconfined) {
            copies.lookBack("merged:x", { listOf("c", "d") }, { false }, { null },
                { _, _ -> gate.await(); HistoryOlderResult(listOf(m("c1", 1, "c").copy(isOutgoing = true)), more = true) }, { !firstVisit }) {}
        }
        var later: Boolean? = null
        val reopened = launch(Dispatchers.Unconfined) {
            later = copies.lookBack("merged:x", { listOf("c", "d") }, { false }, { null },
                { _, _ -> HistoryOlderResult(listOf(m("in0", 0, "d")), more = true) }, { copies.messagesOf("d")!!.any { it.id == "in0" } }) {}
        }
        assertNull("waiting for the earlier one", later)
        firstVisit = false
        gate.complete(Unit)
        earlier.join(); reopened.join()
        assertEquals("then it read and settled", true, later)
    }

    /** A scroll asked while the look-back reads waits for it and then loads, rather than being dropped: at the top the screen cannot ask again. */
    @Test
    fun aScrollDuringALookBackWaitsForIt() = runBlocking {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("c", 3, "c")), moreOlder = true))
        copies.synced("d", HistorySyncResult("e.1", messages = listOf(m("d", 2, "d")), moreOlder = true))
        val gate = kotlinx.coroutines.CompletableDeferred<Unit>()
        val looking = launch(Dispatchers.Unconfined) {
            copies.lookBack("merged:x", { listOf("c", "d") }, { false }, { null },
                { _, _ -> gate.await(); HistoryOlderResult(emptyList(), more = false, complete = false) }, { false }) {}
        }
        var scrolled = 0
        val scroll = launch(Dispatchers.Unconfined) {
            copies.loadOlder("merged:x", true, { listOf("c", "d") }, { false }, { null }, { _, _ -> scrolled++; HistoryOlderResult(listOf(m("b", 1, "c")), more = true) }, {})
        }
        assertEquals("held behind the look-back", 0, scrolled)
        gate.complete(Unit)
        looking.join(); scroll.join()
        assertTrue("then loaded", scrolled > 0)
    }

    /**
     * A look-back asked while the person's scroll loads (the screen reads a short merge's older page by itself as it opens) waits for it and then judges
     * afresh with what it read, rather than giving up as unable to tell though nothing failed.
     */
    @Test
    fun aLookBackDuringAScrollWaitsForIt() = runBlocking {
        val copies = copies()
        copies.synced("c", HistorySyncResult("e.1", messages = listOf(m("c", 3, "c").copy(isOutgoing = true)), moreOlder = true))
        copies.synced("d", HistorySyncResult("e.1", messages = listOf(m("d", 2, "d").copy(isOutgoing = true)), moreOlder = true))
        val gate = kotlinx.coroutines.CompletableDeferred<Unit>()
        val scroll = launch(Dispatchers.Unconfined) {
            copies.loadOlder("merged:x", true, { listOf("c", "d") }, { false }, { null },
                { _, _ -> gate.await(); HistoryOlderResult(listOf(m("in1", 1, "c")), more = true) }, {})
        }
        var looked: Boolean? = null
        var asked = 0
        val looking = launch(Dispatchers.Unconfined) {
            looked = copies.lookBack("merged:x", { listOf("c", "d") }, { false }, { null },
                { _, _ -> asked++; HistoryOlderResult(emptyList(), more = false, complete = false) }, { copies.messagesOf("c")!!.any { it.id == "in1" } }) {}
        }
        assertNull("waiting behind the scroll", looked)
        gate.complete(Unit)
        scroll.join(); looking.join()
        assertEquals("then judged with what the scroll read: settled, nothing more asked", true, looked)
        assertEquals(0, asked)
    }

    /** A member being read on opening whose copy stops short of the list's newest holds the merge back to that newest until its page comes. */
    @Test
    fun aMemberOpeningShortOfItsNewestHoldsTheMergeBack() = runBlocking {
        val copies = copies(Memory().apply { conversations["google"] = KeptConversation((10L..20L).map { m("g$it", it, "google") }, hasMore = true, revision = "e.1") })
        copies.synced("messenger", HistorySyncResult("e.1", messages = (1L..30L).map { m("f$it", it, "messenger") }, moreOlder = true))
        copies.recallKept(listOf("google"))
        val newest = m("g40", 40, "google")
        val lines = mapOf("google" to newest)
        assertEquals(java.time.Instant.ofEpochSecond(10 * 60), copies.readBackTo(listOf("google", "messenger"), { false }, lines::get))
        copies.beginReading(listOf("google"))
        assertEquals(newest.timestamp, copies.readBackTo(listOf("google", "messenger"), { false }, lines::get))
        copies.endReading(listOf("google"))
        assertNull("one conversation is never held back", copies.readBackTo(listOf("google"), { false }, lines::get))
    }

    /** Pages and single messages join a held conversation in reading order, each id once, the same as sorting the whole of it. */
    @Test
    fun pagesJoinInOrder() {
        val order = WholeHistory.order
        fun m(id: String, at: Long) = ChatMessage(id, "c", "a", null, Instant.ofEpochSecond(at), at.toString().padStart(6, '0'), id, "text")
        val held = (10L..20L).map { m("h$it", it) }
        val page = (1L..12L).map { m(if (it >= 10) "h$it" else "p$it", it) }
        val joined = Pages.older(page, held, order)
        assertEquals((page + held).distinctBy { it.id }.sortedWith(order).map { it.id }, joined.map { it.id })
        assertTrue("the held copy wins", joined.filter { it.id.startsWith("h") }.zip(held).all { (a, b) -> a === b })
        val late = m("h15", 25)
        assertEquals((held.filter { it.id != "h15" } + late).sortedWith(order).map { it.id }, Pages.with(held, late, order).map { it.id })
        assertEquals(held.map { it.id } + "x", Pages.with(held, m("x", 30), order).map { it.id })
        assertEquals(listOf("x") + held.map { it.id }, Pages.with(held, m("x", 0), order).map { it.id })
    }

    /**
     * A merge is whole only as far back as the member read the least far: Google's page of a few days, beside a Messenger page of months and a call
     * record of years, holds the others' older rows back until paging reaches them. A member read to its start, or not read at all, holds nothing back.
     */
    @Test
    fun mergesShowOnlyAsFarBackAsEveryMemberIsRead() {
        fun m(id: String, at: Long) = ChatMessage(id, "c", "a", null, Instant.ofEpochSecond(at), at.toString(), id, "text")
        val google = (900L..950L).map { m("g$it", it) }
        val messenger = (100L..950L step 10).map { m("f$it", it) }
        val call = listOf(m("call", 5))
        assertEquals(Instant.ofEpochSecond(900), Pages.readBackTo(listOf(google to true, messenger to true, call to false)))
        // Google read back further than Messenger: Messenger now holds it back.
        val googleOlder = (50L..950L).map { m("g$it", it) }
        assertEquals(Instant.ofEpochSecond(100), Pages.readBackTo(listOf(googleOlder to true, messenger to true, call to false)))
        // Google read to its start: only Messenger's own stretch is left to read.
        assertEquals(Instant.ofEpochSecond(100), Pages.readBackTo(listOf(google to false, messenger to true)))
        assertEquals(null, Pages.readBackTo(listOf(google to false, messenger to false, call to false)))
        assertEquals(null, Pages.readBackTo(listOf(emptyList<ChatMessage>() to true, call to false)))
    }

    /** The open thread leaves out the lines its copy holds back, every part of an album with its own. */
    @Test
    fun theThreadLeavesOutWhatItHoldsBack() {
        fun message(id: String) = Message(id, false, null, Service.Messenger, null, Body.Text(id), java.time.Instant.parse("2026-11-20T12:00:00Z"))
        val chat = Chat("c", "Sample", emptyList(), emptyList(), messages = listOf(message("a"), message("line"), message("line" + ALBUM_PART + 1)))
        assertSame(chat, ThreadCopy.thread(chat))
        assertEquals(listOf("a"), ThreadCopy.thread(chat.copy(threadLeavesOut = setOf("line"))).messages.map { it.id })
    }

    // ---- A push's read ahead (PushCatchUp.readAhead) ----

    @Test
    fun aSyncIsKeptOnlyWhenItIsStillForTheCopy() {
        val newest = HistorySyncResult("e.3", reset = true, messages = listOf(m("b", 2), m("a", 1)), moreOlder = true)
        val made = ThreadCopy.syncedKept(null, null, newest)!!
        assertEquals(listOf("a", "b"), made.messages.map { it.id })
        assertTrue(made.hasMore)
        assertEquals("e.3", made.revision)
        val kept = KeptConversation(listOf(m("a", 1)), revision = "e.2")
        val changed = HistorySyncResult("e.4", messages = listOf(m("c", 3)))
        assertEquals(listOf("a", "c"), ThreadCopy.syncedKept(kept, "e.2", changed)!!.messages.map { it.id })
        assertNull("the copy moved since it was asked from", ThreadCopy.syncedKept(kept, "e.1", changed))
        assertNull("nothing kept to change", ThreadCopy.syncedKept(null, "e.2", changed))
        assertNull("the copy is past the answer", ThreadCopy.syncedKept(KeptConversation(listOf(m("a", 1)), revision = "e.5"), null, newest))
    }

    /** A group never opened on the phone, read ahead when its notification came: opened from it, the thread draws whole at once. */
    @Test
    fun aConversationReadAheadByAPushOpensWhole() = runBlocking {
        val memory = Memory()
        val copies = copies(memory)
        val line = m("line", 10)
        assertNull(copies.aheadSince("c"))
        assertTrue(copies.readAhead("c", null, HistorySyncResult("e.3", reset = true, messages = listOf(m("a", 1), line))))
        assertEquals("e.3", copies.aheadSince("c"))
        assertEquals("e.3", memory.conversations["c"]!!.revision)
        copies.beginReading(copies.toRead(listOf("c")))
        assertEquals(1, copies.recallKept(listOf("c"))!!.size)
        val drawn = copies.draw(listOf(row("c", line)), merge = false, connected = true) { null }
        assertEquals(listOf("a", "line"), drawn.ids())
        assertTrue("nothing waits for the page", drawn.leftOut.isEmpty())
    }

    /** The list's walk ahead reads only conversations with no copy here, and a newest page it read never replaces a copy held meanwhile. */
    @Test
    fun theListsWalkReadsOnlyWhatIsNotKept() = runBlocking {
        val memory = Memory().apply { conversations["kept"] = KeptConversation(listOf(m("k", 1)), revision = "e.1") }
        val copies = copies(memory)
        copies.visit(listOf("held"))
        copies.synced("held", HistorySyncResult("e.2", messages = listOf(m("h", 1), m("h2", 2))))
        assertEquals(listOf("new"), copies.notKept(listOf("kept", "held", "new")))
        assertTrue(copies.readAhead("new", null, HistorySyncResult("e.3", reset = true, messages = listOf(m("n", 1)))))
        assertEquals(emptyList<String>(), copies.notKept(listOf("kept", "held", "new")))
        assertFalse("a newest page read before it was held", copies.readAhead("held", null, HistorySyncResult("e.4", reset = true, messages = listOf(m("h2", 2)))))
        assertEquals(listOf("h", "h2"), copies.messagesOf("held")!!.map { it.id })
    }

    @Test
    fun aReadAheadTakesNothingIntoAHeldCopyThatMoved() = runBlocking {
        val copies = copies()
        copies.visit(listOf("c"))
        copies.synced("c", HistorySyncResult("e.2", messages = listOf(m("a", 1))))
        assertFalse(copies.readAhead("c", "e.1", HistorySyncResult("e.3", messages = listOf(m("b", 2)))))
        assertTrue(copies.readAhead("c", "e.2", HistorySyncResult("e.3", messages = listOf(m("b", 2)))))
        assertEquals(listOf("a", "b"), copies.messagesOf("c")!!.map { it.id })
    }
}
