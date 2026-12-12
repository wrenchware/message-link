package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.EventKinds
import com.natvlabs.messagelink.protocol.FeedPosition
import com.natvlabs.messagelink.protocol.Incoming
import com.natvlabs.messagelink.protocol.Opening
import com.natvlabs.messagelink.protocol.ServerRefused
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.joinAll
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withPermit

/**
 * How the list follows the server's one feed across connections: where it stands ([Phase]), what each connection reads to bring the list level, when
 * an event's change is drawn, and the copies' upkeep after a list read. The rows are [rows]; everything read or drawn goes through [Port]. Called on
 * LiveInbox's one thread only.
 */
internal class CatchUp(
    private val scope: CoroutineScope,
    private val rows: RowList,
    private val port: Port,
    /**
     * Whether the server sends [chatId]'s row again by itself once an event changed it (a row frame, HistoryRows.RunAsync), as its service has it
     * then: such a row is never read back for an event.
     */
    private val framed: (String) -> Boolean,
    private val log: (String) -> Unit = {},
    /** Milliseconds on a clock that only goes forward. */
    private val clock: () -> Long = { System.nanoTime() / 1_000_000 },
) {
    interface Port {
        /** The list read from the feed, the shared rows first when [whole]. Throws as the session does when the connection goes or the server refuses. */
        suspend fun readList(whole: Boolean)
        /** [ids]' rows read again beside the feed; one a change here was newer than stays, and one whose connection went is owed. */
        suspend fun readRows(ids: List<String>)
        /** [id]'s row read again now, in order. */
        suspend fun readRow(id: String)
        /** Whether [id] is part of the conversation open on the screen. */
        fun isOpen(id: String): Boolean
        fun drawAll(why: String)
        fun drawRows(ids: List<String>, why: String)
        /** The list kept on the phone with where the feed stands. */
        suspend fun remember()
        /** The copies held compared with the server's (history.verify); false when none was held to compare and nothing was asked. */
        suspend fun compareCopies(): Boolean
        /** The list's newest conversations kept on the phone before they are opened. */
        suspend fun keepAhead()
    }

    sealed interface Phase {
        /** No connection: nothing is read until the next one subscribes. */
        data object Offline : Phase
        /** Level with the server: each event is drawn as it comes. */
        data object Live : Phase
        /**
         * A resumed feed replaying what was missed, up to the event at [head]. Draws wait for the replay's one change until [QUIET_MS] past [began]
         * (milliseconds on the clock), so a long replay never looks frozen.
         */
        class Replaying(val head: Long, val began: Long) : Phase {
            /** Events of the replay handled so far. */
            var events = 0
                internal set
            /** The head was reached; the reads the replay started are finishing. */
            var through = false
                internal set
        }
        /** The whole list read again: the feed started over, or a whole read is owed (an event cut off, or the server said resync). */
        data object ReadingWhole : Phase
    }

    var phase: Phase = Phase.Offline
        private set

    /** Whether draws wait for a replay's one change. */
    val holding get() = (phase as? Phase.Replaying)?.let { clock() - it.began < QUIET_MS } == true

    /** Whether the events coming now are a replay's. */
    val replaying get() = (phase as? Phase.Replaying)?.through == false

    /** Rows a replay's reads are still bringing: owed, should the app end before they are back. */
    val readsUnderWay: Set<String> get() = beside.keys

    // Rows a replay changed that its frames don't carry, each read once beside the replay rather than one per event in its way.
    private val beside = LinkedHashMap<String, Job>()
    private val besideReads = Semaphore(LiveInbox.CHAT_READS)
    // The subscription said resync: the resync event the server sends next is the same news, which the subscription's own read covers.
    private var resyncCovered = false
    // The list read under way: one at a time beside the feed, since a large list is some 47 pages at about half a second each, and a feed held that long
    // shows nothing new for most of a minute. One asked for while it runs follows it.
    private var listing: Job? = null
    private var listingWhole = false
    // Rows events changed, drawn together at most once a frame.
    private val owedRows = LinkedHashSet<String>()
    private var owedWhy = "event"
    private var owedDraw: Job? = null
    private var keepingAhead: Job? = null
    private var checkedAt = 0L

    // ---- Connections ----

    /**
     * A connection subscribed. Resumed, the server replays what was missed and the replay's frames bring it in; only what a replay cannot cover is read
     * again: the list's newest page (a row whose read was cut off with the last connection), the open conversation, and any conversation whose read
     * failed. Started over ([resync]), or with a whole read still owed, everything is read again.
     */
    suspend fun subscribed(resync: Boolean, head: Long) {
        resyncCovered = resync
        if (resync || rows.wholeOwed) {
            beside.clear()
            phase = Phase.ReadingWhole
            refresh(RowList.Read.Whole)
            return
        }
        val replay = Phase.Replaying(head, clock())
        phase = replay
        // A replay that runs past the quiet time is drawn then, whatever comes next.
        scope.launch { delay(QUIET_MS); if (phase === replay) port.drawAll("catch_up") }
        refresh(RowList.Read.Newest)
        if (rows.reached(head)) caughtUp(replay)
    }

    /** The connection ended: what is held stays, and the next subscription brings it up to date. */
    fun lost() {
        phase = Phase.Offline
    }

    /**
     * One event of the feed, [apply]'d unless the subscription's own read covers it; returns the conversations it changed, null for the whole list.
     * Once applied, the next run of the app resumes after it, and it counts toward the replay's end. One [apply] throws for is neither.
     */
    suspend fun event(frame: Incoming.Event, apply: suspend (Incoming.Event) -> List<String>?): List<String>? {
        val covered = resyncCovered && frame.kind == EventKinds.Resync
        resyncCovered = false
        val changed = if (covered) null else apply(frame)
        if (frame.seq > 0) rows.acted(FeedPosition(frame.epoch, frame.seq))
        val replay = phase as? Phase.Replaying
        if (replay != null && !replay.through && frame.seq > 0) {
            replay.events++
            if (frame.seq >= replay.head) caughtUp(replay)
        }
        return changed
    }

    /**
     * What an event changed, drawn: nothing while a replay holds (it is drawn as one change when it is through), the rows of [ids] together with the
     * others changed within the same frame, or with null the whole list. A burst of one conversation's events (a Hermes run's steps, a service's receipts
     * and edits) would otherwise draw it, and the open thread, once for each.
     */
    fun drawAfter(ids: List<String>?, why: String) {
        if (holding) return
        if (ids == null) return port.drawAll(why)
        owedRows += ids
        owedWhy = why
        if (owedDraw?.isActive == true) return
        owedDraw = scope.launch {
            delay(FRAME_MS)
            if (owedRows.isEmpty()) return@launch
            val drawn = owedRows.toList()
            owedRows.clear()
            port.drawRows(drawn, owedWhy)
        }
    }

    /** The whole list was drawn: the rows owed a draw are in it. */
    fun drewAll() = owedRows.clear()

    // ---- What an event changed ----

    /**
     * An event changed [chatId]'s row. The server builds it again and sends it as a row frame, so nothing is read, unless its frames don't carry it
     * ([framed]): then it is read now, in order, or in a replay beside it, once (the server's row is already as the replay ends). The open conversation is
     * always read in order.
     */
    suspend fun changed(chatId: String) {
        if (framed(chatId)) return
        if (!replaying || port.isOpen(chatId)) {
            log("live row read why=event")
            return port.readRow(chatId)
        }
        if (chatId in beside) return
        log("live row read why=replay")
        // Undispatched: the read leaves now, rather than once this thread has handled the rest of the replay.
        beside[chatId] = scope.launch(start = CoroutineStart.UNDISPATCHED) { besideReads.withPermit { port.readRows(listOf(chatId)) } }
    }

    /** [chatId] was deleted: a read under way for it is owed no more. */
    fun forget(chatId: String) {
        beside.remove(chatId)
    }

    // The replay has been handed on: once the rows it read beside it are in, it is drawn as one change and live events go on.
    private suspend fun caughtUp(replay: Phase.Replaying) {
        replay.through = true
        val reads = beside.values.toList()
        beside.clear()
        reads.joinAll()
        if (phase === replay) phase = if (listingWhole) Phase.ReadingWhole else Phase.Live
        port.drawAll("catch_up")
        log(Opening.line("caught_up", "events=${replay.events} chats=${reads.size}"))
        // Kept now with where the feed stands, so an app ended without leaving the screen (a crash) does not replay all of it again.
        if (replay.events > 0) scope.launch { port.remember() }
    }

    // ---- The list ----

    /** A read of the list asked for: [RowList.Read.Whole] reads the whole list again and owes it until done. */
    fun refresh(kind: RowList.Read) {
        rows.want(kind)
        if (kind == RowList.Read.Whole && phase == Phase.Live) phase = Phase.ReadingWhole
        if (listing?.isActive == true) return
        listing = scope.launch {
            try {
                while (true) {
                    val next = rows.nextRead() ?: break
                    listingWhole = next == RowList.Read.Whole
                    port.readList(whole = listingWhole)
                    listed()
                }
            } catch (e: java.io.IOException) {
                // The connection went while the list was read; the next one's subscription reads it again (a whole read stays owed).
            } catch (e: ServerRefused) {
                // Refused: a whole read stays owed until the next connection.
            } catch (e: kotlinx.serialization.SerializationException) {
                log("live list unreadable")
            } finally {
                listingWhole = false
                if (phase == Phase.ReadingWhole) phase = Phase.Live
            }
        }
    }

    // After a list read: the copies compared with the server's, and the newest kept ahead (one run at a time).
    private fun listed() {
        scope.launch { checkCopies() }
        if (keepingAhead?.isActive != true) keepingAhead = scope.launch { port.keepAhead() }
    }

    /**
     * The copies held compared with the server's, at most every [CHECK_EVERY_MS] ([at]: the wall clock's milliseconds). The half hour starts with the first
     * check that compares something: the list read at launch holds nothing yet.
     */
    suspend fun checkCopies(at: Long = System.currentTimeMillis()) {
        if (at - checkedAt < CHECK_EVERY_MS) return
        val before = checkedAt
        checkedAt = at
        if (!port.compareCopies()) checkedAt = before
    }

    companion object {
        // How long a replay's changes wait to be drawn together; longer than this, they show as they come (a measured replay of 21 changes took 3 s).
        const val QUIET_MS = 4_000L
        /** One frame at 60 Hz: live events within it are drawn together. */
        const val FRAME_MS = 16L
        const val CHECK_EVERY_MS = 30 * 60_000L
    }
}
