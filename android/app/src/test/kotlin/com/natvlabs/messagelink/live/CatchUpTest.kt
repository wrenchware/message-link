package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.EventKinds
import com.natvlabs.messagelink.protocol.FeedPosition
import com.natvlabs.messagelink.protocol.Incoming
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.advanceTimeBy
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** How the list follows the feed across connections (CatchUp), through its own interface, with a server and screens of the check's own. */
@OptIn(ExperimentalCoroutinesApi::class)
class CatchUpTest {
    private inner class Port : CatchUp.Port {
        /** Each list read, true for a whole one. */
        val lists = ArrayList<Boolean>()
        /** Rows read in order, and beside a replay. */
        val inOrder = ArrayList<String>()
        val beside = ArrayList<String>()
        val draws = ArrayList<String>()
        var remembered = 0
        var compared = 0
        var keptAhead = 0
        var open = emptySet<String>()
        /** Whether a copy is held to compare. */
        var held = true
        /** Holds each list read until completed. */
        var listGate: CompletableDeferred<Unit>? = null
        /** Holds each read beside a replay until completed. */
        var besideGate: CompletableDeferred<Unit>? = null
        var listFails: Throwable? = null

        override suspend fun readList(whole: Boolean) {
            lists += whole
            listGate?.await()
            listFails?.let { listFails = null; throw it }
            rows.listed()
        }
        override suspend fun readRows(ids: List<String>) { besideGate?.await(); beside += ids }
        override suspend fun readRow(id: String) { inOrder += id }
        override fun isOpen(id: String) = id in open
        override fun drawAll(why: String) { draws += "all:$why" }
        override fun drawRows(ids: List<String>, why: String) { draws += "rows:${ids.joinToString(",")}:$why" }
        override suspend fun remember() { remembered++ }
        override suspend fun compareCopies(): Boolean { if (held) compared++; return held }
        override suspend fun keepAhead() { keptAhead++ }
    }

    private val rows = RowList()
    private val port = Port()

    // Rows whose server sends them again as row frames; "ig:" stands for a service whose rows it builds from its last list read.
    private fun TestScope.catchUp() = CatchUp(this, rows, port, framed = { !it.startsWith("ig:") }, clock = { testScheduler.currentTime })

    private fun event(seq: Long, kind: String = EventKinds.Realtime) = Incoming.Event(seq, "epoch", kind, null)

    @Test
    fun aResumedFeedReplaysToItsHeadAndIsDrawnOnceThrough() = runTest {
        val catchUp = catchUp()
        rows.acted(FeedPosition("epoch", 7))
        catchUp.subscribed(resync = false, head = 10)
        runCurrent()
        assertTrue(catchUp.phase is CatchUp.Phase.Replaying)
        assertEquals("the newest page only", listOf(false), port.lists)
        for (seq in 8L..9L) {
            catchUp.drawAfter(catchUp.event(event(seq)) { listOf("a") }, "event")
            assertTrue(catchUp.replaying)
        }
        advanceTimeBy(100)
        assertEquals("nothing drawn event by event", emptyList<String>(), port.draws)
        catchUp.drawAfter(catchUp.event(event(10)) { listOf("a") }, "event")
        runCurrent()
        assertEquals(CatchUp.Phase.Live, catchUp.phase)
        assertEquals(listOf("all:catch_up"), port.draws)
        assertEquals("kept with where the feed stands", 1, port.remembered)
        assertTrue(rows.reached(10))
        // Live from here: an event's row is drawn within the frame.
        catchUp.drawAfter(catchUp.event(event(11)) { listOf("b") }, "event")
        advanceTimeBy(CatchUp.FRAME_MS + 1)
        assertEquals("the last replayed event's row, and the next", listOf("all:catch_up", "rows:a,b:event"), port.draws)
    }

    @Test
    fun aFeedAlreadyAtItsHeadIsLiveAtOnce() = runTest {
        val catchUp = catchUp()
        rows.acted(FeedPosition("epoch", 10))
        catchUp.subscribed(resync = false, head = 10)
        runCurrent()
        assertEquals(CatchUp.Phase.Live, catchUp.phase)
        assertFalse(catchUp.holding)
    }

    @Test
    fun aLongReplayShowsWhereItStandsAfterTheQuietTime() = runTest {
        val catchUp = catchUp()
        catchUp.subscribed(resync = false, head = 100)
        catchUp.event(event(1)) { listOf("a") }
        advanceTimeBy(CatchUp.QUIET_MS + 1)
        assertEquals(listOf("all:catch_up"), port.draws)
        assertFalse(catchUp.holding)
        // Still replaying, but drawn as it comes.
        catchUp.drawAfter(catchUp.event(event(2)) { listOf("a") }, "event")
        advanceTimeBy(CatchUp.FRAME_MS + 1)
        assertEquals(listOf("all:catch_up", "rows:a:event"), port.draws)
        assertTrue(catchUp.replaying)
    }

    /** The server's ring no longer holds where the phone left: the subscription starts over, and the whole list is read, once. */
    @Test
    fun overrunningTheEventRingReadsTheWholeListOnce() = runTest {
        val catchUp = catchUp()
        val gate = CompletableDeferred<Unit>()
        port.listGate = gate
        catchUp.subscribed(resync = true, head = 50)
        runCurrent()
        assertEquals(CatchUp.Phase.ReadingWhole, catchUp.phase)
        assertEquals(listOf(true), port.lists)
        // The resync event the server sends next is the same news: not applied again.
        var applied = 0
        assertEquals(null, catchUp.event(event(51, EventKinds.Resync)) { applied++; listOf("x") })
        assertEquals(0, applied)
        // Events go on as they come meanwhile: nothing holds them.
        assertFalse(catchUp.holding)
        catchUp.event(event(52)) { applied++; listOf("a") }
        assertEquals(1, applied)
        gate.complete(Unit)
        runCurrent()
        assertEquals(CatchUp.Phase.Live, catchUp.phase)
        assertEquals("one whole read", listOf(true), port.lists)
        assertEquals("the copies compared, and the newest kept ahead, after it", listOf(1, 1), listOf(port.compared, port.keptAhead))
        // A later resync is news again.
        port.listGate = null
        catchUp.event(event(53, EventKinds.Resync)) { applied++; catchUp.refresh(RowList.Read.Whole); null }
        runCurrent()
        assertEquals(2, applied)
        assertEquals(listOf(true, true), port.lists)
    }

    /** The phone's own end fell behind (an event cut off with its connection): the next connection reads the whole list rather than replaying. */
    @Test
    fun anEventCutOffReadsTheWholeListAtTheNextConnection() = runTest {
        val catchUp = catchUp()
        rows.cutOff()
        catchUp.lost()
        catchUp.subscribed(resync = false, head = 20)
        runCurrent()
        assertEquals(listOf(true), port.lists)
        assertEquals(CatchUp.Phase.Live, catchUp.phase)
        assertFalse(rows.wholeOwed)
    }

    @Test
    fun offlineDrawsAtOnceAndAReplayCutShortDrawsNothingLater() = runTest {
        val catchUp = catchUp()
        assertEquals(CatchUp.Phase.Offline, catchUp.phase)
        catchUp.subscribed(resync = false, head = 30)
        catchUp.event(event(1)) { listOf("a") }
        catchUp.lost()
        assertEquals(CatchUp.Phase.Offline, catchUp.phase)
        assertFalse(catchUp.holding)
        catchUp.drawAfter(null, "lost")
        assertEquals(listOf("all:lost"), port.draws)
        // The replay's quiet time passes with the connection gone: nothing more is drawn for it.
        advanceTimeBy(CatchUp.QUIET_MS + 1)
        assertEquals(listOf("all:lost"), port.draws)
        // A list read cut off with the connection leaves a whole read owed, and Offline stays.
        catchUp.subscribed(resync = true, head = 30)
        port.listFails = java.io.IOException("gone")
        runCurrent()
        catchUp.lost()
        assertEquals(CatchUp.Phase.Offline, catchUp.phase)
        assertTrue(rows.wholeOwed)
    }

    /** A row the server sends again by itself is never read back for an event; one it doesn't is read in order, or beside a replay once. */
    @Test
    fun onlyRowsTheFramesDontCarryAreReadBack() = runTest {
        val catchUp = catchUp()
        rows.acted(FeedPosition("epoch", 1))
        catchUp.subscribed(resync = false, head = 1)
        runCurrent()
        catchUp.changed("gm:a")
        catchUp.changed("ig:b")
        assertEquals(listOf("ig:b"), port.inOrder)
        // In a replay: beside it, once however many events name it, and the replay's draw waits for it.
        val gate = CompletableDeferred<Unit>()
        port.besideGate = gate
        catchUp.lost()
        port.draws.clear()
        catchUp.subscribed(resync = false, head = 5)
        catchUp.event(event(2)) { catchUp.changed("ig:b"); catchUp.changed("gm:a"); listOf("ig:b") }
        catchUp.event(event(3)) { catchUp.changed("ig:b"); listOf("ig:b") }
        assertEquals(setOf("ig:b"), catchUp.readsUnderWay)
        // The open conversation is read in order, even in a replay.
        port.open = setOf("ig:c")
        catchUp.event(event(4)) { catchUp.changed("ig:c"); listOf("ig:c") }
        assertEquals(listOf("ig:b", "ig:c"), port.inOrder)
        val through = launch { catchUp.event(event(5)) { null } }
        runCurrent()
        assertFalse("the replay's one change waits for its reads", port.draws.contains("all:catch_up"))
        gate.complete(Unit)
        runCurrent()
        through.join()
        assertEquals(listOf("ig:b"), port.beside)
        assertTrue(port.draws.contains("all:catch_up"))
        assertEquals(CatchUp.Phase.Live, catchUp.phase)
    }

    @Test
    fun aDeletedConversationIsOwedNoRead() = runTest {
        val catchUp = catchUp()
        port.besideGate = CompletableDeferred()
        catchUp.subscribed(resync = false, head = 9)
        catchUp.event(event(1)) { catchUp.changed("ig:b"); null }
        assertEquals(setOf("ig:b"), catchUp.readsUnderWay)
        catchUp.forget("ig:b")
        assertEquals(emptySet<String>(), catchUp.readsUnderWay)
        port.besideGate!!.complete(Unit)
    }

    @Test
    fun rowsChangedWithinAFrameAreDrawnTogetherUnlessTheWholeListWas() = runTest {
        val catchUp = catchUp()
        rows.acted(FeedPosition("epoch", 1))
        catchUp.subscribed(resync = false, head = 1)
        runCurrent()
        port.draws.clear()
        catchUp.drawAfter(listOf("a"), "event")
        catchUp.drawAfter(listOf("b", "a"), "typing")
        advanceTimeBy(CatchUp.FRAME_MS + 1)
        assertEquals(listOf("rows:a,b:typing"), port.draws)
        catchUp.drawAfter(listOf("c"), "event")
        catchUp.drewAll()
        advanceTimeBy(CatchUp.FRAME_MS + 1)
        assertEquals(listOf("rows:a,b:typing"), port.draws)
    }

    @Test
    fun aWholeReadAskedForWhileLiveIsReadingTheWholeListUntilDone() = runTest {
        val catchUp = catchUp()
        rows.acted(FeedPosition("epoch", 1))
        catchUp.subscribed(resync = false, head = 1)
        runCurrent()
        val gate = CompletableDeferred<Unit>()
        port.listGate = gate
        catchUp.refresh(RowList.Read.Whole)
        catchUp.refresh(RowList.Read.Whole)
        runCurrent()
        assertEquals(CatchUp.Phase.ReadingWhole, catchUp.phase)
        gate.complete(Unit)
        runCurrent()
        assertEquals(CatchUp.Phase.Live, catchUp.phase)
        assertEquals("the newest page, then one whole read for both asks", listOf(false, true), port.lists)
    }

    @Test
    fun theCopiesAreComparedAtMostEveryHalfHourOnceOneIsHeld() = runTest {
        val catchUp = catchUp()
        port.held = false
        catchUp.checkCopies(at = CatchUp.CHECK_EVERY_MS)
        port.held = true
        catchUp.checkCopies(at = CatchUp.CHECK_EVERY_MS + 1)
        assertEquals("nothing held did not start the half hour", 1, port.compared)
        catchUp.checkCopies(at = CatchUp.CHECK_EVERY_MS * 2)
        assertEquals(1, port.compared)
        catchUp.checkCopies(at = CatchUp.CHECK_EVERY_MS * 2 + 1)
        assertEquals(2, port.compared)
    }
}
