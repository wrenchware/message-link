package com.natvlabs.messagelink.protocol

import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.serialization.DeserializationStrategy
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import java.util.UUID

/** Where the phone stands with its server. */
sealed interface Link {
    data object Connecting : Link
    data class Connected(val version: Int) : Link
    /** Not reachable now; tried again by itself. */
    data class Waiting(val reason: Throwable) : Link
    /** The server will not have this phone as it is: its token is not known there (removed), its certificate is another, or it is too old. Not retried. */
    data class Refused(val reason: OpenFailure) : Link
}

/** Where an event feed stands: the server's run ([epoch]) and the last event of it ([seq]). Kept with the phone's list, so the next run resumes there. */
@kotlinx.serialization.Serializable
data class FeedPosition(val epoch: String, val seq: Long)

/** What the session hands on, in the server's order. */
sealed interface SessionEvent {
    /**
     * A new connection's feed began; [resync] says the server could not replay what was missed. Otherwise the events up to [head] that follow are the
     * replay of what this phone missed, and live events come after them.
     */
    data class Subscribed(val resync: Boolean, val head: Long = 0) : SessionEvent
    data class Event(val frame: Incoming.Event) : SessionEvent
    /** The connection ended; what is open stays, and is brought up to date once a new one subscribes. */
    data object Lost : SessionEvent
}

/** A change was sent and its answer lost: whether it was made is unknown. It is never made again; [OpsStatus] is asked once the server is back. */
class OutcomeUnknown(val operationId: String, cause: Throwable? = null) : java.io.IOException("It may or may not have gone through.", cause)

/**
 * A probe (ProtocolSession.probe) the server did not answer in time. [kept]: a change was outstanding on the connection, so it was not closed; what the probe
 * said is still unacknowledged and is said again.
 */
class ProbeUnanswered(val kept: Boolean, cause: Throwable? = null) : ConnectionLost("The server did not answer in time.", cause)

/** No connection came by the time a change allowed: nothing left the phone, so it certainly was not made. */
class NoConnectionInTime : java.io.IOException("No connection came in time; nothing was sent.")

/** What a change needs of the connection it goes on: the protocol [version] that reads it whole, else it is refused before anything leaves, with [sentence]. */
class Needs(val version: Int, val sentence: String)

/**
 * The phone's one link to its server while the app is open: [connect] opens a connection, and the session keeps one open, reconnecting with a back-off
 * and resuming the event feed from the last event it handed on (`events.subscribe` since/epoch), which the server replays if it still holds it and
 * otherwise answers with a resync. A new run of the app resumes from where the last one had acted ([resume]). The server does not replay what it has
 * already sent, so whoever reads the feed re-reads at each [SessionEvent.Subscribed] what an event handed on just before a connection ended might
 * have left undone. Nothing is held while the app is closed: notifications come as pushes, not over this.
 */
class ProtocolSession(
    private val scope: CoroutineScope,
    /** Asks the feed for the typing of the people in the conversations, as `typing` frames beside the events. */
    private val typing: Boolean = false,
    /** Fixed-format lines (Opening's steps): how long each connection took to open and subscribe. */
    private val log: (String) -> Unit = {},
    /**
     * Where the last run of the app had acted up to, asked once while the first connection opens: its feed resumes there rather than starting over.
     * Null when nothing was kept (or what was kept is behind a read still owed), which starts over.
     */
    private val resume: suspend () -> FeedPosition? = { null },
    private val connect: suspend () -> Connection,
) {
    @Volatile private var resumed = false
    private val link = MutableStateFlow<Link>(Link.Connecting)
    /** The open connection, and null from the moment it ends: a call never waits on a connection that is gone. */
    private val current = MutableStateFlow<Connection?>(null)
    private val feed = MutableSharedFlow<SessionEvent>(extraBufferCapacity = Connection.EVENT_CAPACITY)
    private var job: Job? = null
    @Volatile private var epoch: String? = null
    @Volatile private var since: Long? = null

    val status: StateFlow<Link> = link.asStateFlow()
    /** Collect it before [start]: an event emitted with nobody collecting is gone. */
    val events: SharedFlow<SessionEvent> = feed

    /** Starts keeping a connection, once. */
    fun start() {
        if (job?.isActive == true) return
        job = scope.launch { run() }
    }

    // Set by wake(): the wait before the next try ends now.
    private val nudge = kotlinx.coroutines.channels.Channel<Unit>(kotlinx.coroutines.channels.Channel.CONFLATED)
    @Volatile private var backoff = FIRST_DELAY_MS

    /**
     * The app is back in front: a connection that is being tried again stops waiting out its back-off and tries now, from the first delay. Android
     * cuts a background app's network and then freezes it, so the tries made while it is away fail and the wait can be seconds long.
     */
    fun wake() {
        backoff = FIRST_DELAY_MS
        nudge.trySend(Unit)
    }

    /**
     * [method] on the open connection, bounded by [timeoutMs] rather than [CALL_SECONDS]: a connection that does not answer in that time is taken as
     * dead (Android froze the app with it open, and neither end has noticed yet) and is opened again at once. Throws [ProbeUnanswered] then. Not while a
     * change or read mark is outstanding on it: closing would lose that answer and leave a send unknown, so the connection is kept (Connection.closeIfIdle)
     * and OkHttp's ping is left to find it dead.
     */
    suspend fun probe(method: String, params: JsonObject?, timeoutMs: Long): JsonElement {
        val connection = current.value ?: throw ConnectionLost("Not connected.")
        return try {
            withTimeout(timeoutMs) { connection.call(method, params, quick = true) }
        } catch (e: TimeoutCancellationException) {
            val closed = connection.closeIfIdle()
            if (closed) {
                log("session probe unanswered ms=$timeoutMs")
                wake()
            } else log("session probe slow ms=$timeoutMs kept=mutation")
            throw ProbeUnanswered(kept = !closed, cause = e)
        } catch (e: ConnectionLost) {
            // Gone already: opened again at once rather than after the back-off.
            wake()
            throw e
        }
    }

    fun stop() {
        job?.cancel()
        job = null
        current.value?.close()
        current.value = null
    }

    private suspend fun run() {
        backoff = FIRST_DELAY_MS
        suspend fun later(reason: Throwable) {
            link.value = Link.Waiting(reason)
            val waited = backoff
            // Ended early by wake(), which also starts the delays over.
            if (withTimeoutOrNull(waited) { nudge.receive() } == null) backoff = (waited * 2).coerceAtMost(MAX_DELAY_MS)
        }
        var attempt = 0
        while (scope.isActive) {
            link.value = Link.Connecting
            attempt++
            val began = System.nanoTime()
            val connection = try {
                connect()
            } catch (e: CancellationException) {
                throw e
            } catch (e: OpenFailure) {
                // Only an answer that will not change by itself stops trying: a token the server does not know, another certificate, too old a
                // server. A door that is restarting (the nightly image) or pacing answers with something else, and is tried again.
                val final = e is OpenFailure.WrongCertificate || e is OpenFailure.TooOld || e is OpenFailure.Refused && e.status == 401
                if (!final) { later(e); continue }
                link.value = Link.Refused(e)
                return
            } catch (e: Exception) {
                later(e)
                continue
            }
            val watcher = scope.launch {
                connection.awaitClosed()
                current.compareAndSet(connection, null)
            }
            log(Opening.line("connected", "attempt=$attempt took_ms=${(System.nanoTime() - began) / 1_000_000} ${connection.opening}".trimEnd()))
            attempt = 0
            try {
                // Read while this connection opened (the kept list's head); a slow read only costs the replay, never the connection.
                if (!resumed) {
                    resumed = true
                    if (epoch == null) withTimeoutOrNull(RESUME_WAIT_MS) { resume() }?.let { epoch = it.epoch; since = it.seq }
                }
                val asked = since
                val answer = connection.call(Methods.EventsSubscribe, paramsOf(EventsSubscribeParams(since, epoch, typing)), EventsSubscribed.serializer())
                // How many events the server replays: the feed resumes, or (resync) starts over.
                log(Opening.line("subscribed", "resync=${answer.resync} replay=${if (answer.resync || asked == null) 0 else (answer.head - asked).coerceAtLeast(0)}"))
                // A feed in another epoch (the server restarted) starts over; the resync that follows says so.
                if (answer.epoch != epoch) { epoch = answer.epoch; since = null }
                current.value = connection
                link.value = Link.Connected(connection.version)
                backoff = FIRST_DELAY_MS
                // A wake from before this connection is spent: it does not cut short the wait after the next loss.
                nudge.tryReceive()
                feed.emit(SessionEvent.Subscribed(answer.resync, answer.head))
                for (frame in connection.events) {
                    if (frame.seq > 0) { epoch = frame.epoch; since = frame.seq }
                    feed.emit(SessionEvent.Event(frame))
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                // Lost, or the feed refused: reconnect below.
            } finally {
                watcher.cancel()
                current.compareAndSet(connection, null)
                connection.close()
            }
            feed.emit(SessionEvent.Lost)
            later(ConnectionLost())
        }
    }

    /**
     * A read: waits for a connection, and is asked again on a newer one if the connection ends before its answer. A read the server does not answer
     * within [CALL_SECONDS] is a connection that failed.
     */
    suspend fun read(method: String, params: JsonObject? = null, connectBy: java.time.Instant? = null): JsonElement {
        var failed: Connection? = null
        var attempt = 0
        while (true) {
            val connection = connectionBy(connectBy, failed)
            try {
                // The first sync request enumerates providers inside the host. A large inbox's complete list has taken 43 s;
                // applying a single-page read's 30 s bound here would repeatedly abandon an otherwise healthy reconnect.
                val seconds = if (method == Methods.ChatsSync || method == Methods.HistoryFeed) LIST_SYNC_SECONDS else CALL_SECONDS
                // Only what the server answers at once feeds the dot's stall: a message lookup has taken the server 30 s, and an older page
                // can read the service further back.
                return withTimeout(seconds * 1000) { connection.call(method, params, quick = method == Methods.ClientState || method == Methods.OpsStatus) }
            } catch (e: TimeoutCancellationException) {
                throw ConnectionLost("The server did not answer in time.", e)
            } catch (e: ConnectionLost) {
                failed = connection
                if (++attempt >= READ_TRIES) throw e
            }
        }
    }

    suspend fun <T> read(method: String, params: JsonObject?, result: DeserializationStrategy<T>, connectBy: java.time.Instant? = null): T =
        WireJson.decodeFromJsonElement(result, read(method, params, connectBy))

    /** The connection open now, for [once]; null when none is. */
    fun openNow(): Connection? = current.value

    /**
     * [method] asked once on [on] (from [openNow]), only while it is still the open connection and [wanted] holds just before it is handed over: never
     * waited for, and never asked again on a newer connection. For what is true only now, as a typing note: asked again after a
     * reconnect, it would tell the contact of typing that had long stopped. False when nothing was asked.
     */
    suspend fun once(on: Connection, method: String, params: JsonObject?, wanted: () -> Boolean = { true }): Boolean =
        askOnce(on, method, params, wanted) != null

    /**
     * [once], with the answer: null when nothing was asked. For a read nobody asked for, which must not follow the person onto a newer connection (a server
     * of another version, after they left). Not answered in time, it is a [ConnectionLost].
     */
    suspend fun askOnce(on: Connection, method: String, params: JsonObject?, wanted: () -> Boolean = { true }): JsonElement? {
        if (current.value !== on || !wanted()) return null
        return try {
            withTimeout(CALL_SECONDS * 1000) { on.call(method, params) }
        } catch (e: TimeoutCancellationException) {
            throw ConnectionLost("The server did not answer in time.", e)
        }
    }

    /**
     * Marks a conversation read (chats.markRead with [params]), only while [wanted] holds: it is asked on each connection immediately before the mark is
     * handed over, so a read decided before a wait for a connection is not made once the person has left. False when it no longer held and nothing was
     * sent. A mark that never left (the connection was being let go) goes on the next connection; one whose answer was lost throws [ConnectionLost] and
     * is never made again by itself, as a later mark could take in messages that arrived since.
     */
    suspend fun markRead(params: JsonObject, wanted: () -> Boolean): Boolean {
        var failed: Connection? = null
        while (true) {
            val connection = connectionBy(null, failed)
            if (!wanted()) return false
            try {
                withTimeout(CALL_SECONDS * 1000) { connection.call(Methods.ChatsMarkRead, params, mutating = true, quick = true) }
                return true
            } catch (e: NotSent) {
                failed = connection
            } catch (e: TimeoutCancellationException) {
                throw ConnectionLost("The server did not answer in time.", e)
            }
        }
    }

    // The connection the dot last read as stalled, and when the server had last sent anything on it then; null when none is (or it ended without answering).
    private var stallSaid: Connection? = null
    private var stallInbound = 0L

    /**
     * Whether the open connection has a quick call waiting with nothing heard from the server (Connection.stalled), read about once a second while the dot
     * shows connected. Display only; the diary says each change on the same connection.
     */
    @Synchronized
    fun stalledNow(): Boolean {
        val connection = current.value
        val stalled = connection?.stalled() == true
        if (stalled && stallSaid !== connection) {
            stallSaid = connection
            stallInbound = connection!!.inbox.lastInbound
            log("link stalled")
        } else if (!stalled && stallSaid != null) {
            // Answered only when the server was heard again; a quick call that gave up (its own time ran out) ends the stall with nothing heard.
            if (stallSaid === connection) log(if (connection!!.inbox.lastInbound != stallInbound) "link answered" else "link stall ended heard=no")
            stallSaid = null
        }
        return stalled
    }

    /** A connection is open as far as this knows; it may turn out to have ended. */
    val connected: Boolean get() = current.value != null

    /**
     * A change, under [operationId] (made by the caller before anything is sent, one per action the person took): the server makes it at most once per id.
     * One that never left (the connection had ended) goes on the next connection. Throws [OutcomeUnknown] when the request left and its answer did not
     * come (the connection ended, the server says it cannot tell, or nothing came within [CHANGE_SECONDS]); [ServerRefused] when it was not done. With
     * [connectBy], [NoConnectionInTime] instead of asking past that time; [leaving] runs each time just before it is asked, for what must be recorded first.
     */
    suspend fun <T> change(
        operationId: String, method: String, params: JsonObject, result: DeserializationStrategy<T>, connectBy: java.time.Instant? = null, needs: Needs? = null,
        leaving: (suspend () -> Unit)? = null,
    ): T {
        var failed: Connection? = null
        while (true) {
            val connection = connectionBy(connectBy, failed)
            // Judged on the connection it would go on, each time one is chosen: a reconnect can land on an older server, which would read the request as less.
            if (needs != null && connection.version < needs.version) throw ServerRefused(ProtocolError(ErrorCodes.NotSupported, needs.sentence))
            leaving?.invoke()
            // Writing that down can take a while, and the app can be frozen across it.
            if (leaving != null && connectBy != null && java.time.Instant.now().isAfter(connectBy)) throw NoConnectionInTime()
            val answer = try {
                withTimeout(CHANGE_SECONDS * 1000) { connection.call(method, params, mutating = true, quick = method == Methods.MessagesSend || method == Methods.MessagesReply) }
            } catch (e: NotSent) {
                failed = connection
                continue
            } catch (e: TimeoutCancellationException) {
                throw OutcomeUnknown(operationId, e)
            } catch (e: ConnectionLost) {
                throw OutcomeUnknown(operationId, e)
            } catch (e: ServerRefused) {
                if (e.error.uncertain) throw OutcomeUnknown(operationId, e)
                throw e
            }
            return WireJson.decodeFromJsonElement(result, answer)
        }
    }

    // A connection other than [failed]. By [by], if named: nothing has left the phone when this throws, so what was waiting is certainly not sent. The clock is
    // read again after the wait, as a timer does not run while Android has the app frozen and a connection can open the moment it thaws.
    private suspend fun connectionBy(by: java.time.Instant?, failed: Connection?): Connection {
        if (by == null) return current.first { it != null && it !== failed }!!
        val left = java.time.Duration.between(java.time.Instant.now(), by).toMillis()
        val found = if (left <= 0) null else withTimeoutOrNull(left) { current.first { it != null && it !== failed } }
        if (found == null || java.time.Instant.now().isAfter(by)) throw NoConnectionInTime()
        return found
    }

    /** Waits for a connection until [by]; [NoConnectionInTime] past it. For work that has to start before a [change] that names the same time. */
    suspend fun connectedBy(by: java.time.Instant) { connectionBy(by, null) }

    /** What became of a change whose answer was lost. A lookup: it never makes or repeats anything. */
    suspend fun status(operationId: String): OpStatus = read(Methods.OpsStatus, paramsOf(OpStatusParams(operationId)), OpStatus.serializer())

    companion object {
        const val FIRST_DELAY_MS = 250L
        const val MAX_DELAY_MS = 10_000L
        const val READ_TRIES = 3
        /** A read longer than this is a connection that failed. */
        const val CALL_SECONDS = 30L
        const val LIST_SYNC_SECONDS = 120L
        /** A send can take a provider a while (a photo set, a slow phone); past this its outcome is unknown and it is asked about instead. */
        const val CHANGE_SECONDS = 90L
        /** The longest the first subscription waits for [resume]: past it the feed starts over, as a phone with nothing kept does. */
        const val RESUME_WAIT_MS = 3_000L

        /** One person's action: a new id each time, never reused for another. */
        fun newOperationId(): String = UUID.randomUUID().toString().replace("-", "")
    }
}
