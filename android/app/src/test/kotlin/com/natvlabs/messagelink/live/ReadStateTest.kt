package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.SharedKeys
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.yield
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant

/** What the phone shows as read and what each service is told (ReadState), through its interface alone: no inbox, no server. Run by android/Test-Protocol.ps1. */
class ReadStateTest {
    @get:org.junit.Rule val timeout: org.junit.rules.Timeout = org.junit.rules.Timeout.seconds(10)

    private val me = "profile"
    private val at = Instant.parse("2026-11-26T10:00:00Z")

    private fun row(id: String, unread: Int = 2, last: Instant = at) = ChatSummary(
        id = id, accountId = "account", title = "Synthetic $id", lastActivity = last, unreadCount = unread,
        preview = ChatMessage(id = "m-$id", chatId = id, senderId = "someone", timestamp = last, text = "Words"),
    )

    private fun privateKey(service: Service) = SharedKeys.keyOf(me, SharedKeys.Preferences, SharedKeys.PrivateReadingRowPrefix + wordOf(service))

    // Every service told (no private reading), but those in [privately].
    private fun view(vararg privately: Service, extra: Map<String, JsonElement> = emptyMap()) =
        SharedView(Service.entries.filter { it !in privately }.associate { privateKey(it) to JsonPrimitive(false) as JsonElement } + extra, me)

    private class Calls : ReadService {
        val asked = ArrayList<String>()
        val told = ArrayList<Triple<String, String, Boolean>>()
        var can = true
        var refuse: Exception? = null
        override suspend fun canMarkRead(chatId: String): Boolean { asked += chatId; return can }
        override suspend fun markRead(chatId: String, messageId: String, explicit: Boolean, wanted: () -> Boolean): Boolean {
            refuse?.let { throw it }
            if (!wanted()) return false
            told += Triple(chatId, messageId, explicit)
            return true
        }
    }

    private class Rows : ReadRows {
        val rows = HashMap<String, JsonElement?>()
        val makes = HashMap<String, (JsonElement?) -> JsonElement?>()
        var flushes = 0
        override fun set(key: String, value: JsonElement?) { rows[key] = value }
        override fun change(key: String, make: (JsonElement?) -> JsonElement?) { makes[key] = make; rows[key] = make(rows[key]) }
        override fun flush() { flushes++ }
    }

    private class Host : ReadHost {
        val rows = HashMap<String, ChatSummary>()
        val refreshed = ArrayList<String>()
        var screen: String? = null
        var readAgain = 0
        var redraws = 0
        override fun redraw(ids: List<String>) { redraws++ }
        override fun redrawAll() { redraws++ }
        override suspend fun refresh(chatId: String) { refreshed += chatId }
        override fun row(chatId: String) = rows[chatId]
        override fun onScreen(chatId: String) = screen == chatId
        override suspend fun readOnScreen() { readAgain++ }
    }

    // Each grace waits for one pass, however late it began waiting.
    private class Clock {
        private val passes = kotlinx.coroutines.channels.Channel<Unit>(kotlinx.coroutines.channels.Channel.UNLIMITED)
        suspend fun sleep(@Suppress("UNUSED_PARAMETER") ms: Long) = passes.receive()
        suspend fun pass() { passes.send(Unit); repeat(10) { yield() } }
    }

    private class World(scope: CoroutineScope) {
        val calls = Calls()
        val rows = Rows()
        val host = Host()
        val clock = Clock()
        val reads = ReadState(calls, rows, host, scope, sleep = clock::sleep)
    }

    private fun member(chat: ChatSummary, service: Service, held: Boolean = true) = ReadState.Member(chat, service, chat.preview?.id, chat.preview?.timestamp, held)

    @Test
    fun aReadIsToldOnceForItsNewestMessage() = runBlocking {
        val w = World(this)
        val sam = row("messenger:sam")
        w.host.rows[sam.id] = sam
        val told = w.reads.read(listOf(member(sam, Service.Messenger)), view(), me, explicit = false)
        assertFalse(told.left)
        assertEquals(listOf(Triple(sam.id, "m-messenger:sam", false)), w.calls.told)
        assertEquals("shown read at once", 0, w.reads.unread(sam, view()))
        w.reads.read(listOf(member(sam, Service.Messenger)), view(), me, explicit = false)
        assertEquals("the same read is not told again", 1, w.calls.told.size)
        // A conversation never opened, already read, has nothing to be read through.
        val dad = row("google-direct:dad", unread = 0)
        w.reads.read(listOf(member(dad, Service.GoogleMessages, held = false)), view(), me, explicit = false)
        assertEquals(1, w.calls.told.size)
        w.clock.pass()
    }

    @Test
    fun aReadTheServiceDidNotTakeIsTakenBack() = runBlocking {
        val w = World(this)
        val sam = row("messenger:sam")
        w.calls.can = false
        assertTrue(w.reads.read(listOf(member(sam, Service.Messenger)), view(), me, explicit = false).redraw)
        assertEquals(2, w.reads.unread(sam, view()))
        w.calls.can = true
        w.calls.refuse = java.io.IOException("unreachable")
        assertTrue(w.reads.read(listOf(member(sam, Service.Messenger)), view(), me, explicit = false).redraw)
        assertEquals(2, w.reads.unread(sam, view()))
        // Google Messages is never asked first.
        w.calls.refuse = null
        val dad = row("google-direct:dad")
        w.reads.read(listOf(member(dad, Service.GoogleMessages)), view(), me, explicit = false)
        assertEquals(listOf(sam.id, sam.id), w.calls.asked)
        assertEquals(dad.id, w.calls.told.single().first)
        w.clock.pass()
    }

    @Test
    fun aReadThePersonLeftBeforeItWentStops() = runBlocking {
        val w = World(this)
        val sam = row("messenger:sam")
        val told = w.reads.read(listOf(member(sam, Service.Messenger)), view(), me, explicit = false) { false }
        assertTrue(told.left)
        assertEquals(emptyList<Any>(), w.calls.told)
        assertEquals(2, w.reads.unread(sam, view()))
    }

    @Test
    fun aPrivateReadIsAMarkForEveryDeviceAndTellsNoService() = runBlocking {
        val w = World(this)
        val sam = row("messenger:sam")
        w.reads.read(listOf(member(sam, Service.Messenger)), view(Service.Messenger), me, explicit = true)
        assertEquals(emptyList<Any>(), w.calls.asked + w.calls.told)
        val mark = w.rows.rows[ReadHereEdits.key(me)]
        assertEquals(mapOf(sam.id to at), ReadHereEdits.marks(mark))
        assertEquals(1, w.rows.flushes)
        // Already marked there: not written again.
        val marked = view(Service.Messenger, extra = mapOf(ReadHereEdits.key(me) to mark!!))
        w.reads.read(listOf(member(sam.copy(unreadCount = 3), Service.Messenger)), marked, me, explicit = true)
        assertEquals(1, w.rows.flushes)
        // Settled once the service reports it read for that activity.
        w.host.rows[sam.id] = sam.copy(unreadCount = 0)
        w.reads.settle(marked, me)
        assertEquals(emptyMap<String, Instant>(), ReadHereEdits.marks(w.rows.rows[ReadHereEdits.key(me)]))
    }

    @Test
    fun earlyMarksShowAtOnceAndGoIfLeftBeforeTheServiceIsTold() = runBlocking {
        val w = World(this)
        val sam = row("messenger:sam")
        assertTrue(w.reads.openedEarly(listOf(sam)))
        assertEquals(0, w.reads.unread(sam, view()))
        assertFalse("already shown", w.reads.openedEarly(listOf(sam)))
        assertTrue(w.reads.takeBackEarly(sam.id))
        assertEquals(2, w.reads.unread(sam, view()))
        // An automatic read of a copy older than the server's waits for its page; a read asked for by name does not, and takes the early mark back to tell it.
        w.reads.openedEarly(listOf(sam))
        assertFalse(w.reads.begin(listOf(sam.id), explicit = false, stale = 1))
        assertEquals(0, w.reads.unread(sam, view()))
        assertTrue(w.reads.begin(listOf(sam.id), explicit = true, stale = 1))
        assertEquals(2, w.reads.unread(sam, view()))
    }

    @Test
    fun aReadTheServiceLostIsToldAgainOnceAfterTheGrace() = runBlocking {
        val w = World(this)
        val sam = row("messenger:sam")
        w.host.rows[sam.id] = sam
        w.host.screen = sam.id
        w.reads.read(listOf(member(sam, Service.Messenger)), view(), me, explicit = false)
        assertEquals(0, w.reads.unread(sam, view()))
        w.clock.pass()
        assertEquals("asked for its row once more", listOf(sam.id), w.host.refreshed)
        assertEquals("the service's own unread shows again", 2, w.reads.unread(sam, view()))
        assertEquals(1, w.host.readAgain)
        // Told again (no longer counted as told), and lost again: not told a third time.
        w.reads.read(listOf(member(sam, Service.Messenger)), view(), me, explicit = false)
        assertEquals(2, w.calls.told.size)
        w.clock.pass()
        assertEquals(1, w.host.readAgain)
        // Instagram's row is not asked for again: asking is a request to Instagram.
        val ig = row("instagram:ana")
        w.reads.read(listOf(member(ig, Service.Instagram)), view(), me, explicit = false)
        w.clock.pass()
        assertEquals(listOf(sam.id, sam.id), w.host.refreshed)
    }

    @Test
    fun privateReadingIsChosenPlainlyAndUnchosenOnlyOverItsRow() {
        val w = World(CoroutineScope(Dispatchers.Unconfined))
        val key = privateKey(Service.Messenger)
        w.reads.choosePrivateReading(me, Service.Messenger, private = true)
        assertEquals(JsonPrimitive(true), w.rows.rows[key])
        assertTrue("written plainly", key !in w.rows.makes)
        w.reads.choosePrivateReading(me, Service.Messenger, private = false)
        assertEquals(JsonPrimitive(false), w.rows.rows[key])
        val again = runCatching { w.rows.makes.getValue(key)(JsonPrimitive(true)) }.exceptionOrNull()
        assertTrue("never made again over another device's row", again is EditRefused)
    }

    @Test
    fun markAsReadFromANotificationTellsTheServiceEvenWhereReadingIsPrivate() = runBlocking {
        val calls = Calls()
        ReadState.readAsked(calls, listOf(ReadState.Ask("messenger:sam", "m-1")))
        assertEquals(listOf(Triple("messenger:sam", "m-1", true)), calls.told)
        assertEquals("the server's own check decides", emptyList<String>(), calls.asked)
    }

    @Test
    fun markAsReadOnAMergeTellsEachMemberAndStopsAtOneNotTaken() = runBlocking {
        val calls = Calls()
        ReadState.readAsked(calls, listOf(ReadState.Ask("messenger:sam", "m-1"), ReadState.Ask("gmessages:sam", "m-2")))
        assertEquals(listOf(Triple("messenger:sam", "m-1", true), Triple("gmessages:sam", "m-2", true)), calls.told)
        // One the server refuses leaves the others told, as the phone's read goes on past it, and the read is still not taken.
        val picky = object : ReadService {
            val told = ArrayList<String>()
            override suspend fun canMarkRead(chatId: String) = true
            override suspend fun markRead(chatId: String, messageId: String, explicit: Boolean, wanted: () -> Boolean): Boolean {
                if (chatId.startsWith("instagram:")) throw com.natvlabs.messagelink.protocol.ServerRefused(com.natvlabs.messagelink.protocol.ProtocolError(code = "refused"))
                told += chatId
                return true
            }
        }
        val refused = runCatching {
            ReadState.readAsked(picky, listOf(ReadState.Ask("messenger:sam", "m-1"), ReadState.Ask("instagram:sam", "m-2"), ReadState.Ask("gmessages:sam", "m-3")))
        }.exceptionOrNull()
        assertTrue(refused is com.natvlabs.messagelink.protocol.ServerRefused)
        assertEquals(listOf("messenger:sam", "gmessages:sam"), picky.told)
        // A connection that fails stops it: nothing after it could go.
        calls.refuse = java.io.IOException("not taken")
        assertTrue(runCatching { ReadState.readAsked(calls, listOf(ReadState.Ask("instagram:sam", "m-3"))) }.exceptionOrNull() is java.io.IOException)
    }
}
