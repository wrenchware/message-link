package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.Connection
import com.natvlabs.messagelink.protocol.Incoming
import com.natvlabs.messagelink.protocol.Methods
import com.natvlabs.messagelink.protocol.PROTOCOL
import com.natvlabs.messagelink.protocol.ProtocolSession
import com.natvlabs.messagelink.protocol.SharedChange
import com.natvlabs.messagelink.protocol.SharedKeys
import com.natvlabs.messagelink.protocol.SharedPosition
import com.natvlabs.messagelink.protocol.SharedRow
import com.natvlabs.messagelink.protocol.SharedWriteResult
import com.natvlabs.messagelink.protocol.StatePutParams
import com.natvlabs.messagelink.protocol.StatePutResult
import com.natvlabs.messagelink.protocol.WireJson
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import okhttp3.Request
import okhttp3.WebSocket
import okio.ByteString
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Test
import java.util.Collections

/** The write engine's own rules, without a server: what would wipe or undo another device's rows. */
class SharedWriterTest {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
    // Never connects: nothing here reaches a server.
    private val session = ProtocolSession(scope) { throw java.io.IOException("no server here") }

    /** The phone's put lands at rev 10 after the PC's at 11 has come: the PC's row stands (it was made over this phone's, or wins after it). */
    @Test
    fun anOlderAnswerNeverPutsBackAnOlderRow() = runBlocking {
        val replica = Replica(session)
        replica.seed(mapOf("labels:K" to JsonPrimitive("pc")), SharedPosition("e", 11), mapOf("labels:K" to 11L))
        replica.putLocal("labels:K", JsonPrimitive("phone"))
        replica.settle("labels:K", 10, JsonPrimitive("phone"), stillLocal = false)
        assertEquals(JsonPrimitive("pc"), replica["labels:K"])
        assertEquals(11L, replica.rev("labels:K"))
    }

    /** A row whose value did not come never takes the new rev: a change made over the old value would otherwise be written over the server's newer row. */
    @Test
    fun aRevIsNeverKeptWithoutItsValue() = runBlocking {
        val replica = Replica(session)
        replica.seed(mapOf("merges:K" to JsonPrimitive("old")), SharedPosition("e", 4), mapOf("merges:K" to 4L))
        // The commit came by size only and the server cannot be asked for it now: the change is not applied, and nothing moves.
        val applied = runCatching { kotlinx.coroutines.withTimeout(500) { replica.apply(SharedChange("e", 5, listOf(SharedRow("merges:K", 5, null, false, 70_000)))) } }
        assertEquals(true, applied.isFailure)
        assertEquals(4L, replica.rev("merges:K"))
        assertEquals(JsonPrimitive("old"), replica["merges:K"])
    }

    /** Every write a run left unsent comes back, in order, and the row shows the newest. */
    @Test
    fun everyKeptWriteComesBack() {
        val replica = Replica(session)
        val writer = SharedWriter(session, replica, scope, {}, {}, {})
        writer.restore(listOf(
            SharedWriter.Kept("draft:A", JsonPrimitive("Hey, can you"), opId = "1", sent = true),
            SharedWriter.Kept("draft:A", JsonPrimitive("Hey, can you pick up milk"), opId = "2"),
            SharedWriter.Kept("labels:B", JsonPrimitive("book"), ifRev = 3, epoch = "e", opId = "3", cas = true),
        ))
        assertEquals(listOf("1", "2", "3"), writer.keep().map { it.opId })
        assertEquals(JsonPrimitive("Hey, can you pick up milk"), replica["draft:A"])
        assertEquals(true, writer.keep().single { it.opId == "3" }.cas)
    }

    // ---- Against a host: private reading's "not private" (a change, never made again) and "private" (a plain write) on one row ----

    /**
     * Answers `state.put` as the server's store does: a write with ifRev is taken only while the row is at that rev (else "conflict" with the row), one
     * without always; each taken write moves the row on. A put can be [held] until the test lets its answer go.
     */
    private class Host(key: String, rev: Long, value: JsonElement?) : WebSocket {
        val rows = HashMap<String, Pair<Long, JsonElement?>>().apply { put(key, rev to value) }
        /** Every write as it arrived: its value and ifRev. */
        val writes: MutableList<Pair<JsonElement?, Long?>> = Collections.synchronizedList(mutableListOf())
        lateinit var inbox: Connection.Inbox
        @Volatile var held = false
        private var waiting: (() -> Unit)? = null

        override fun send(text: String): Boolean {
            val frame = WireJson.parseToJsonElement(text).jsonObject
            if (frame["t"]?.jsonPrimitive?.content != "req") return true
            val id = frame["id"]!!.jsonPrimitive.content
            val answer: JsonElement = when (frame["method"]!!.jsonPrimitive.content) {
                Methods.EventsSubscribe -> buildJsonObject { put("epoch", "e"); put("head", 0); put("resync", false) }
                Methods.StatePut -> put(WireJson.decodeFromJsonElement(StatePutParams.serializer(), frame["params"]!!))
                else -> return true
            }
            val reply = { inbox.pending.remove(id)?.complete(Incoming.Response(id, answer, null)); Unit }
            if (held && frame["method"]!!.jsonPrimitive.content == Methods.StatePut) waiting = reply else reply()
            return true
        }

        /** Lets a held put's answer go. */
        fun release() { held = false; waiting?.invoke(); waiting = null }

        private fun put(params: StatePutParams): JsonElement = synchronized(rows) {
            val results = params.writes.map { write ->
                writes += write.value to write.ifRev
                val (rev, value) = rows[write.key] ?: (0L to null)
                if (write.ifRev != null && write.ifRev != rev) SharedWriteResult(write.key, "conflict", current = SharedRow(write.key, rev, value, value == null))
                else {
                    rows[write.key] = rev + 1 to write.value
                    SharedWriteResult(write.key, "written", rev + 1)
                }
            }
            WireJson.encodeToJsonElement(StatePutResult.serializer(), StatePutResult(results.maxOf { it.rev }, results))
        }

        override fun send(bytes: ByteString) = false
        override fun close(code: Int, reason: String?) = true
        override fun cancel() {}
        override fun queueSize() = 0L
        override fun request(): Request = Request.Builder().url("https://127.0.0.1/v1/socket").build()
    }

    private val key = "preferences:private-reading.messenger"

    // A phone that last read the row at rev 4 as [holds]; the host's row has moved on to rev 5 since (another device, or the server's first defaults).
    private fun phoneOver(host: Host, holds: JsonElement = JsonPrimitive(true)): Triple<ProtocolSession, Replica, MutableList<String>> {
        val session = ProtocolSession(scope) { Connection.Inbox().let { inbox -> host.inbox = inbox; Connection(host, inbox, PROTOCOL, "test", ByteArray(32)) } }
        session.start()
        val replica = Replica(session)
        replica.seed(mapOf(key to holds), SharedPosition("e", 4), mapOf(key to 4L))
        return Triple(session, replica, Collections.synchronizedList(mutableListOf()))
    }

    // LiveInbox.setPrivateReading's two writes.
    private fun SharedWriter.private() = set(key, JsonPrimitive(true))
    private fun SharedWriter.notPrivate() {
        var made = false
        change(key) {
            if (made) throw EditRefused(SharedWriter.CHANGED_ELSEWHERE)
            made = true
            JsonPrimitive(false)
        }
    }

    /** "Not private" then "private" before either went: the newest word goes as a plain write, whatever the server holds, and nothing is refused. */
    @Test
    fun privateAfterAnUnsentNotPrivateIsWrittenWhateverTheRow() = runBlocking {
        val host = Host(key, 5, JsonPrimitive(false))
        val (session, replica, notices) = phoneOver(host)
        val writer = SharedWriter(session, replica, scope, {}, { notices += it }, {})
        writer.notPrivate()
        writer.private()
        withTimeout(5000) { writer.flush() }
        assertEquals(6L to JsonPrimitive(true), host.rows[key])
        assertEquals(listOf<Pair<JsonElement?, Long?>>(JsonPrimitive(true) to null), host.writes.toList())
        assertEquals(JsonPrimitive(true), replica[key])
        assertFalse(writer.pending(key))
        assertEquals(emptyList<String>(), notices.toList())
        session.stop()
    }

    /** "Private" made while "not private" is on its way: the server refusing the "not private" never takes the "private" behind it with it. */
    @Test
    fun privateBehindARefusedNotPrivateStillGoes() = runBlocking {
        val host = Host(key, 5, JsonPrimitive(false)).apply { held = true }
        val (session, replica, notices) = phoneOver(host)
        val writer = SharedWriter(session, replica, scope, {}, { notices += it }, {})
        writer.notPrivate()
        val flushing = launch { writer.flush() }
        withTimeout(5000) { while (host.writes.isEmpty()) delay(5) }
        writer.private()
        host.release()
        withTimeout(5000) { flushing.join(); writer.flush() }
        assertEquals(6L to JsonPrimitive(true), host.rows[key])
        assertEquals(listOf<Pair<JsonElement?, Long?>>(JsonPrimitive(false) to 4L, JsonPrimitive(true) to null), host.writes.toList())
        assertEquals(JsonPrimitive(true), replica[key])
        assertFalse(writer.pending(key))
        session.stop()
    }

    /** A "not private" kept from the last run and lost to another device's row still lets the "private" kept behind it go. */
    @Test
    fun aKeptNotPrivateLostLetsTheKeptPrivateGo() = runBlocking {
        val host = Host(key, 5, JsonPrimitive(false))
        val (session, replica, notices) = phoneOver(host)
        val writer = SharedWriter(session, replica, scope, {}, { notices += it }, {})
        writer.restore(listOf(
            SharedWriter.Kept(key, JsonPrimitive(false), ifRev = 4, epoch = "e", opId = "1", sent = true, cas = true),
            SharedWriter.Kept(key, JsonPrimitive(true), opId = "2"),
        ))
        withTimeout(5000) { writer.flush() }
        assertEquals(6L to JsonPrimitive(true), host.rows[key])
        assertEquals(JsonPrimitive(true), replica[key])
        session.stop()
    }

    /**
     * "Private" then "not private" before either went: the "not private" still goes only over the row it was chosen against, so another device's
     * "private" since (rev 5 here) stands and shows.
     */
    @Test
    fun notPrivateAfterAnUnsentPrivateStillGoesOnlyOverItsRow() = runBlocking {
        val host = Host(key, 5, JsonPrimitive(true))
        val (session, replica, notices) = phoneOver(host, holds = JsonPrimitive(false))
        val writer = SharedWriter(session, replica, scope, {}, { notices += it }, {})
        writer.private()
        writer.notPrivate()
        withTimeout(5000) { writer.flush() }
        assertEquals(5L to JsonPrimitive(true), host.rows[key])
        assertEquals(listOf<Pair<JsonElement?, Long?>>(JsonPrimitive(false) to 4L), host.writes.toList())
        assertEquals(JsonPrimitive(true), replica[key])
        assertEquals(listOf(SharedWriter.CHANGED_ELSEWHERE), notices.toList())
        session.stop()
    }

    /** "Private" chosen at launch, before the last run's list is read back: the last run's "not private" is let go, never sent after it. */
    @Test
    fun aRowChangedBeforeTheKeptListIsReadKeepsTheNewerWord() {
        val replica = Replica(session)
        replica.seed(mapOf(key to JsonPrimitive(true)), SharedPosition("e", 4), mapOf(key to 4L))
        val writer = SharedWriter(session, replica, scope, {}, {}, {})
        writer.private()
        writer.restore(listOf(
            SharedWriter.Kept(key, JsonPrimitive(false), ifRev = 4, epoch = "e", opId = "old", cas = true),
            SharedWriter.Kept("draft:A", JsonPrimitive("Hey"), opId = "draft"),
        ))
        assertEquals(listOf(false to JsonPrimitive(true), false to JsonPrimitive("Hey")), writer.keep().map { it.cas to it.value })
        assertEquals(JsonPrimitive(true), replica[key])
    }

    /**
     * A write restored as unsent may have reached the server before the last run ended (its list is written behind the send): one folded into it goes
     * under a new id, as the server refuses a known id with another shape.
     */
    @Test
    fun aWriteFoldedIntoARestoredOneGoesUnderANewId() {
        val replica = Replica(session)
        replica.seed(mapOf(key to JsonPrimitive(true)), SharedPosition("e", 4), mapOf(key to 4L))
        val writer = SharedWriter(session, replica, scope, {}, {}, {})
        writer.restore(listOf(SharedWriter.Kept(key, JsonPrimitive(false), ifRev = 4, epoch = "e", opId = "1", cas = true)))
        writer.private()
        val folded = writer.keep().single()
        assertEquals(false, folded.cas)
        assertEquals(true, folded.opId != "1")
        writer.notPrivate()
        assertEquals(true, writer.keep().single().let { it.cas && it.opId != folded.opId })
    }

    /** Private reading's writes kept by an earlier version in the wrong kind: a plain "not private" is let go, a conditional "private" goes plain. */
    @Test
    fun privateReadingKeptByAnEarlierVersionTakesTheRightKind() {
        val row = { word: String -> SharedKeys.keyOf("p", SharedKeys.Preferences, SharedKeys.PrivateReadingRowPrefix + word) }
        val kept = ReadState.privateReadingKept(listOf(
            SharedWriter.Kept(row("messenger"), JsonPrimitive(false), opId = "plain-off"),
            SharedWriter.Kept(row("instagram"), JsonPrimitive(true), ifRev = 3, epoch = "e", opId = "cas-on", sent = true, cas = true),
            SharedWriter.Kept(row("google-voice"), JsonPrimitive(false), ifRev = 3, epoch = "e", opId = "cas-off", cas = true),
            SharedWriter.Kept(row("google-messages"), JsonPrimitive(true), opId = "plain-on"),
            SharedWriter.Kept("draft:A", JsonPrimitive(false), opId = "draft"),
        ), "p")
        assertEquals(listOf("cas-on", "cas-off", "plain-on", "draft"), kept.map { if (it.opId.length == 32) "cas-on" else it.opId })
        val on = kept.first()
        assertEquals(listOf(false, null, null, false), listOf(on.cas, on.ifRev, on.epoch, on.sent))
        assertEquals(true, kept[1].cas)
        assertEquals(kept, ReadState.privateReadingKept(kept, null))
    }

    /** "Not private" alone over a row another device moved: sent once, never made again, and the server's row shows. */
    @Test
    fun aRefusedNotPrivateIsNotMadeAgain() = runBlocking {
        val host = Host(key, 5, JsonPrimitive(true))
        val (session, replica, notices) = phoneOver(host)
        val writer = SharedWriter(session, replica, scope, {}, { notices += it }, {})
        writer.notPrivate()
        withTimeout(5000) { writer.flush() }
        assertEquals(5L to JsonPrimitive(true), host.rows[key])
        assertEquals(1, host.writes.size)
        assertEquals(JsonPrimitive(true), replica[key])
        assertFalse(writer.pending(key))
        assertEquals(listOf(SharedWriter.CHANGED_ELSEWHERE), notices.toList())
        session.stop()
    }
}
