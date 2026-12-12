package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.HistoryFeedResult
import com.natvlabs.messagelink.protocol.HistorySyncResult
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.atomic.AtomicBoolean

/** Where a push's read goes (PushTarget): one copy for the whole read, and nothing once it is no longer current. Run by android/Test-Protocol.ps1. */
class PushTargetTest {
    private val scope = CoroutineScope(SupervisorJob())

    /** An inbox cache that takes everything, and notes for each write whether the gate was held and which screens were current. */
    private class Kept : KeptFeed {
        val writes = java.util.concurrent.ConcurrentLinkedQueue<Triple<String, Long, LiveInbox?>>()
        private fun wrote(what: String) {
            assertTrue("written under the gate", Thread.holdsLock(Pushed.gate))
            writes += Triple(what, Pushed.attaches, Pushed.live)
        }
        override fun keepFed(result: HistoryFeedResult, done: Pair<String, Set<String>?>?) = wrote("fed")
        override fun keepAdvanced(expected: Remembered?, change: (Remembered) -> Remembered): Boolean { wrote("advanced"); return true }
        override fun aheadSince(chatId: String): String? = null
        override fun keepAhead(chatId: String, since: String?, result: HistorySyncResult): Boolean { wrote("ahead"); return true }
    }

    // Never started, so it never connects: a push's read only.
    private fun inbox() = LiveInbox(scope, { throw java.io.IOException("no server") }, "0.1-test")

    private val answer = HistoryFeedResult(revision = "r1")
    private val page = HistorySyncResult("e.1", reset = true)

    @After
    fun stop() {
        Pushed.live?.let(Pushed::detach)
        scope.cancel()
    }

    /** A read begun into the inbox cache writes nothing more once screens take an inbox, nor after they let it go again: that inbox wrote its own list. */
    @Test
    fun aKeptReadEndsWhenScreensOpenAndCloseDuringIt() = runBlocking {
        val kept = Kept()
        val target = PushTarget.choose(kept) { true }
        assertEquals("kept", target.into)
        assertTrue(target.take(answer, null, null))
        val screens = inbox()
        Pushed.attach(screens)
        assertFalse(target.take(answer, null, null))
        Pushed.detach(screens)
        assertFalse("opened and closed again during the read", target.take(answer, null, null))
        assertNull(target.readAhead("google-direct:dad", null, page))
        assertEquals("owner", target.advance(null) { it })
        assertEquals(listOf("fed"), kept.writes.map { it.first })
    }

    /** A read begun into the screens' inbox never falls through to the inbox cache when they let it go, and never moves the kept feed. */
    @Test
    fun aLiveReadNeverFallsThroughToTheInboxCache() = runBlocking {
        val kept = Kept()
        val screens = inbox()
        Pushed.attach(screens)
        val target = PushTarget.choose(kept) { true }
        assertEquals("live", target.into)
        assertTrue(target.take(answer, target.feedSince("kept-revision"), null))
        assertEquals("owner", target.advance(null) { it })
        Pushed.detach(screens)
        screens.close()
        assertFalse(target.take(answer, null, null))
        assertNull(target.readAhead("google-direct:dad", null, page))
        assertEquals("owner", target.advance(null) { it })
        assertEquals(emptyList<Triple<String, Long, LiveInbox?>>(), kept.writes.toList())
    }

    /** A queued job of a server forgotten since writes nothing into the next one's copies. */
    @Test
    fun aForgottenServersReadTakesNothing() = runBlocking {
        val kept = Kept()
        val joined = AtomicBoolean(true)
        val target = PushTarget.choose(kept) { joined.get() }
        assertEquals("advanced", target.advance(null) { it })
        joined.set(false)
        assertFalse(target.take(answer, null, null))
        assertNull(target.readAhead("google-direct:dad", null, page))
        joined.set(true)
        assertFalse("once let go, never taken again", target.take(answer, null, null))
        assertEquals(listOf("advanced"), kept.writes.map { it.first })
    }

    /**
     * Screens attaching and detaching on another thread while a kept read takes its answers and reads ahead: every write the inbox cache took was made with
     * no screens attached since the read began, and once one attached, the read wrote nothing more.
     */
    @Test
    fun attachAndDetachRacingAKeptRead() = runBlocking {
        repeat(200) {
            val kept = Kept()
            val target = PushTarget.choose(kept) { true }
            val began = Pushed.attaches
            val screens = inbox()
            val racing = Thread { repeat(20) { Pushed.attach(screens); Thread.yield(); Pushed.detach(screens) } }
            racing.start()
            var refused = false
            repeat(50) { step ->
                val taken = if (step % 2 == 0) target.take(answer, null, null) else target.readAhead("google-direct:dad", null, page) != null
                if (refused) assertFalse("taken after one was refused", taken)
                if (!taken) refused = true
            }
            racing.join()
            assertFalse(target.take(answer, null, null))
            assertTrue(kept.writes.all { (_, attaches, live) -> attaches == began && live == null })
            screens.close()
        }
    }
}
