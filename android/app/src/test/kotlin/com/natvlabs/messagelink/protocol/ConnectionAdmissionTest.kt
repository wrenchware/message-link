package com.natvlabs.messagelink.protocol

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.yield
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.put
import okhttp3.Request
import okhttp3.WebSocket
import okio.ByteString
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test
import java.util.Collections
import java.util.concurrent.CountDownLatch

/**
 * The probe's give-up and a change handed to the same connection (Connection.closeIfIdle against a mutating call), the stall the dot reads, and a read mark
 * that waits for a connection asking again whether it is still wanted.
 */
class ConnectionAdmissionTest {
    // Takes every frame and answers only what [answer] says to; nothing reaches a server.
    private class FakeSocket(private val answer: (method: String) -> JsonObject? = { null }) : WebSocket {
        val methods: MutableList<String> = Collections.synchronizedList(mutableListOf())
        lateinit var inbox: Connection.Inbox
        @Volatile var closed = false

        override fun send(text: String): Boolean {
            if (closed) return false
            val frame = WireJson.parseToJsonElement(text).jsonObject
            if (frame["t"]?.jsonPrimitive?.content != "req") return true
            val method = frame["method"]!!.jsonPrimitive.content
            val id = frame["id"]!!.jsonPrimitive.content
            methods += method
            answer(method)?.let { result -> inbox.pending.remove(id)?.complete(Incoming.Response(id, result, null)) }
            return true
        }

        override fun send(bytes: ByteString) = false
        override fun close(code: Int, reason: String?): Boolean { closed = true; return true }
        override fun cancel() { closed = true }
        override fun queueSize() = 0L
        override fun request(): Request = Request.Builder().url("https://127.0.0.1/v1/socket").build()
    }

    private fun connectionOver(socket: FakeSocket): Connection {
        val inbox = Connection.Inbox()
        socket.inbox = inbox
        return Connection(socket, inbox, PROTOCOL, "test", ByteArray(32))
    }

    private val sendParams = buildJsonObject { put("clientOpId", "op"); put("chatId", "c"); put("text", "t") }

    @Test fun anIdleConnectionClosesAndTurnsAwayALaterChangeUnsent() = runBlocking {
        val socket = FakeSocket()
        val connection = connectionOver(socket)
        assertTrue(connection.closeIfIdle())
        assertTrue(connection.closed)
        try {
            connection.call(Methods.MessagesSend, sendParams, mutating = true)
            fail("a change on a connection being let go must not be handed over")
        } catch (e: NotSent) {
        }
        assertFalse(Methods.MessagesSend in socket.methods)
    }

    @Test fun aChangeOutstandingKeepsTheConnection() = runBlocking {
        val socket = FakeSocket()
        val connection = connectionOver(socket)
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        val change = scope.async { connection.call(Methods.MessagesSend, sendParams, mutating = true) }
        withTimeout(2000) { while (Methods.MessagesSend !in socket.methods) yield() }
        assertFalse(connection.closeIfIdle())
        assertFalse(connection.closed)
        // Its answer comes on the connection that was kept.
        connection.inbox.pending.values.single().complete(Incoming.Response("1", JsonNull, null))
        change.await()
        assertTrue(connection.closeIfIdle())
        scope.cancel()
    }

    @Test fun aReadOutstandingDoesNotKeepTheConnection() = runBlocking {
        val socket = FakeSocket()
        val connection = connectionOver(socket)
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        scope.async { runCatching { connection.call(Methods.ChatsGet, null) } }
        withTimeout(2000) { while (Methods.ChatsGet !in socket.methods) yield() }
        assertTrue(connection.closeIfIdle())
        scope.cancel()
    }

    // The two at once, many times: a change is never handed to a connection the probe let go, and one handed over always keeps it.
    @Test fun closeIfIdleAndAChangeNeverBothWin() {
        repeat(500) {
            val socket = FakeSocket()
            val connection = connectionOver(socket)
            val start = CountDownLatch(1)
            var closed = false
            var notSent = false
            val probe = Thread { start.await(); closed = connection.closeIfIdle() }
            val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
            val changer = Thread {
                start.await()
                runBlocking {
                    val change = scope.async { connection.call(Methods.MessagesSend, sendParams, mutating = true) }
                    // Handed over and waiting, or refused before anything was written.
                    while (Methods.MessagesSend !in socket.methods && !change.isCompleted) yield()
                    if (change.isCompleted) notSent = runCatching { change.await() }.exceptionOrNull() is NotSent
                }
            }
            probe.start(); changer.start(); start.countDown(); probe.join(); changer.join()
            val handed = Methods.MessagesSend in socket.methods
            if (handed) assertFalse("closed with a change outstanding", closed) else assertTrue("refused without being let go", closed && notSent)
            scope.cancel()
        }
    }

    @Test fun aQuickCallWithNothingHeardForTenSecondsIsStalled() = runBlocking {
        val socket = FakeSocket()
        val connection = connectionOver(socket)
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        val began = System.nanoTime()
        connection.inbox.lastInbound = began
        assertFalse("nothing outstanding", connection.stalled(began + 60_000_000_000))
        scope.async { runCatching { connection.call(Methods.MediaRead, null) } }
        withTimeout(2000) { while (Methods.MediaRead !in socket.methods) yield() }
        assertFalse("a slow call is not a quick one", connection.stalled(System.nanoTime() + 60_000_000_000))
        scope.async { runCatching { connection.call(Methods.ChatsGet, null, quick = true) } }
        withTimeout(2000) { while (Methods.ChatsGet !in socket.methods) yield() }
        val later = System.nanoTime() + 11_000_000_000
        assertTrue(connection.stalled(later))
        // Anything at all from the server in the last ten seconds says it is carrying.
        connection.inbox.lastInbound = later - 2_000_000_000
        assertFalse(connection.stalled(later))
        assertFalse("not yet ten seconds", connection.stalled(System.nanoTime() + 5_000_000_000))
        scope.cancel()
    }

    // A read mark decided before a connection came is not made once the person has left by the time one does.
    @Test fun aReadMarkAsksAgainOnceAConnectionComes() = runBlocking {
        val socket = FakeSocket { method ->
            when (method) {
                Methods.EventsSubscribe -> buildJsonObject { put("epoch", "e"); put("head", 0); put("resync", false) }
                else -> buildJsonObject {}
            }
        }
        val gate = CompletableDeferred<Unit>()
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        val session = ProtocolSession(scope) { gate.await(); connectionOver(socket) }
        session.start()
        var wanted = true
        val read = scope.async { session.markRead(buildJsonObject { put("chatId", "c") }) { wanted } }
        delay(100)
        wanted = false
        gate.complete(Unit)
        assertFalse(withTimeout(5000) { read.await() })
        assertFalse(Methods.ChatsMarkRead in socket.methods)
        // Still wanted, it goes once.
        assertTrue(withTimeout(5000) { session.markRead(buildJsonObject { put("chatId", "c") }) { true } })
        assertEquals(1, socket.methods.count { it == Methods.ChatsMarkRead })
        session.stop()
        scope.cancel()
    }
}
