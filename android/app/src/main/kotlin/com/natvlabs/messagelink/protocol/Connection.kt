package com.natvlabs.messagelink.protocol

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.channels.ReceiveChannel
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.DeserializationStrategy
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import java.net.InetAddress
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicLong
import javax.net.ssl.SSLContext
import javax.net.ssl.X509TrustManager
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException

/**
 * Where a server is: `wss://host[:port]`, its socket at /v1/socket (NetworkEndpoint.cs). With [tailnet] the host is a device on the server's tailnet,
 * reached through the phone's own Tailscale node ([Tailnet]) rather than the phone's networks: the server's door, `messages-server` by default.
 * [node] is that device's stable node id once the phone keeps one (from its join, or learned on its first connection): connections then go to that
 * device only, whatever else answers to [host].
 */
data class ServerAddress(val host: String, val port: Int = DEFAULT_PORT, val tailnet: Boolean = false, val node: String? = null) {
    val socket get() = "wss://${if (':' in host) "[$host]" else host}:$port/v1/socket"
    override fun toString() = if (port == DEFAULT_PORT) host else "$host:$port"

    companion object {
        const val DEFAULT_PORT = 8787

        /** What a person typed: a name or address, a port after it, `wss://` or not. Null when it is not one. */
        fun parse(text: String): ServerAddress? {
            var rest = text.trim().removePrefix("wss://").removeSuffix("/")
            if (rest.isEmpty() || rest.any { it.isWhitespace() || it == '/' || it == '?' || it == '#' || it == '@' }) return null
            var port = DEFAULT_PORT
            val bracket = rest.startsWith("[")
            val colon = if (bracket) rest.indexOf("]:").let { if (it < 0) -1 else it + 1 } else rest.lastIndexOf(':').takeIf { rest.count { c -> c == ':' } == 1 } ?: -1
            if (colon > 0) {
                port = rest.substring(colon + 1).toIntOrNull()?.takeIf { it in 1..65535 } ?: return null
                rest = rest.substring(0, colon)
            }
            rest = rest.removePrefix("[").removeSuffix("]")
            return if (rest.isEmpty()) null else ServerAddress(rest, port)
        }
    }
}

/** How the upgrade is let in: the device's token, a request to join (protocol 21), or the server's one-time pairing code (the QR code). */
sealed interface Admission {
    class Token(val token: ByteArray) : Admission
    data object Join : Admission
    class Pair(val code: String) : Admission
}

/**
 * Why a connection did not open. [Refused] is the server's answer at its door: [status] 401 (the token is not one it knows), 403 (a request to join from
 * outside the home network), 409 (nobody could approve a request to join), 429 (too soon). [WrongCertificate] ended in the TLS handshake, before anything
 * was sent: it is not the pinned server.
 */
sealed class OpenFailure(message: String, cause: Throwable? = null) : java.io.IOException(message, cause) {
    class Refused(val status: Int) : OpenFailure("The server refused the connection ($status).")
    class WrongCertificate : OpenFailure("The server's certificate is not the one this phone trusts.")
    class Unreachable(cause: Throwable?) : OpenFailure("The server could not be reached.", cause)
    class TooOld(val error: ProtocolError?) : OpenFailure("The server does not speak this version of the protocol.")
}

/**
 * The pin is the whole of the trust (NetworkEndpoint.cs): the server's certificate is self-signed, so a certificate whose SHA-256 is the pinned one is
 * accepted whatever its chain or names say, and every other one is refused, a certificate a public authority vouches for included. With nothing pinned yet
 * (asking to join), whatever answers is let through and its fingerprint kept, and the code the server's owner matches is what tells the right server
 * from another.
 */
internal class PinnedTrust(private val pin: ByteArray?) : X509TrustManager {
    @Volatile var seen: ByteArray? = null
        private set
    @Volatile var mismatch = false
        private set

    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        val leaf = chain?.firstOrNull() ?: throw CertificateException("No certificate.")
        val hash = MessageDigest.getInstance("SHA-256").digest(leaf.encoded)
        if (pin != null && !MessageDigest.isEqual(hash, pin)) {
            mismatch = true
            throw CertificateException("Not the pinned certificate.")
        }
        seen = hash
    }

    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) = throw CertificateException("Not a server.")
    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
}

/**
 * One connection to a server: a WebSocket over TLS to the pinned certificate, the hello each way, and requests answered by id. The events the
 * server sends after `events.subscribe` arrive on [events] in order. When the socket ends, every call still waiting fails with [ConnectionLost]
 * and [events] closes. Made by [open]; nothing is reused across connections. [node] is the stable node id of the tailnet device it reached, when the
 * phone's node said (null for a server reached directly).
 */
class Connection internal constructor(
    private val socket: WebSocket, internal val inbox: Inbox, val version: Int, val serverApp: String, val certificate: ByteArray, val node: String? = null,
    /** How long opening took, step by step, in fixed words: the diary's connected line carries it, so a slow open says where its time went. */
    val opening: String = "",
) {
    private val ids = AtomicLong()

    val events: ReceiveChannel<Incoming.Event> get() = inbox.events
    val closed get() = inbox.ended.isCompleted

    /** Waits for the connection to end, for whatever reason. */
    suspend fun awaitClosed() { inbox.ended.await() }

    // Mutating calls admitted and not yet answered, and whether the connection is being let go (closeIfIdle): both under [admission], so a probe that
    // gives up on the connection and a send handed to it at the same moment cannot both win.
    private val admission = Any()
    private var mutations = 0
    private var closing = false

    /**
     * Calls [method] and returns its result as JSON. Throws [ServerRefused] with the server's error, or [ConnectionLost]. A [mutating] call (a change, a
     * read mark) on a connection being let go throws [NotSent] before anything is written, so it goes on the next one. A [quick] call is one the server
     * answers at once; one outstanding with nothing heard is what [stalled] reads.
     */
    suspend fun call(method: String, params: JsonObject? = null, mutating: Boolean = false, quick: Boolean = false): JsonElement {
        val id = ids.incrementAndGet().toString()
        if (mutating) synchronized(admission) {
            if (closing || inbox.ended.isCompleted) throw NotSent()
            mutations++
        }
        try {
            val answer = CompletableDeferred<Incoming.Response>()
            inbox.pending[id] = answer
            if (quick) inbox.quick[id] = System.nanoTime()
            if (inbox.ended.isCompleted || !socket.send(Frames.request(id, method, params))) {
                inbox.pending.remove(id)
                throw NotSent()
            }
            val response = try { answer.await() } catch (e: kotlinx.coroutines.CancellationException) {
                // The server still answers a cancelled call; a read is told to stop working on it. A change handed over is left to finish: told to stop,
                // a send the server could still have made would only become unknown, and what became of it is asked of the journal instead (ops.status).
                inbox.pending.remove(id)
                if (!mutating) socket.send(Frames.cancel(id))
                throw e
            }
            response.error?.let { throw ServerRefused(it) }
            return response.result ?: kotlinx.serialization.json.JsonNull
        } finally {
            if (quick) inbox.quick.remove(id)
            if (mutating) synchronized(admission) { mutations-- }
        }
    }

    /**
     * Closes the connection only when no mutating call is outstanding on it, and from then on admits none (they throw [NotSent] and go on the next
     * connection). False, with nothing changed, when one is outstanding: closing would leave a send handed over with its answer lost.
     */
    fun closeIfIdle(): Boolean {
        synchronized(admission) {
            if (mutations > 0) return false
            closing = true
        }
        close()
        return true
    }

    /**
     * Whether a call the server answers at once has waited longer than [STALL_MS] while nothing at all came from the server for as long: a connection that
     * looks open and carries nothing (a weak signal under a VPN app). For the dot only: nothing closes or retries because of it.
     */
    fun stalled(now: Long = System.nanoTime()): Boolean {
        val oldest = inbox.quick.values.minOrNull() ?: return false
        val bound = STALL_MS * 1_000_000
        return now - oldest > bound && now - inbox.lastInbound > bound
    }

    suspend fun <T> call(method: String, params: JsonObject?, result: DeserializationStrategy<T>, mutating: Boolean = false): T =
        WireJson.decodeFromJsonElement(result, call(method, params, mutating = mutating))

    fun close() {
        socket.close(1000, null)
        inbox.end(ConnectionLost("The connection was closed."))
    }

    internal class Inbox {
        val pending = ConcurrentHashMap<String, CompletableDeferred<Incoming.Response>>()
        val events = Channel<Incoming.Event>(EVENT_CAPACITY)
        val hello = CompletableDeferred<Incoming.Hello>()
        val ended = CompletableDeferred<Throwable>()
        /** When each outstanding quick call was handed over (System.nanoTime), by id. */
        val quick = ConcurrentHashMap<String, Long>()
        /** When the server last sent anything on this connection (System.nanoTime). */
        @Volatile var lastInbound = System.nanoTime()

        /** One frame from the server. False when the phone has fallen too far behind its events: the connection has ended, and the caller closes it. */
        fun take(text: String): Boolean {
            lastInbound = System.nanoTime()
            when (val frame = Frames.parse(text)) {
                is Incoming.Hello -> hello.complete(frame)
                is Incoming.Response -> pending.remove(frame.id)?.complete(frame)
                is Incoming.Event -> if (events.trySend(frame).isFailure) {
                    end(ConnectionLost("The phone fell behind the server's events."))
                    return false
                }
                null -> {}
            }
            return true
        }

        fun end(reason: Throwable) {
            if (!ended.complete(reason)) return
            hello.completeExceptionally(reason)
            for (waiter in pending.values) waiter.completeExceptionally(ConnectionLost(cause = reason))
            pending.clear()
            events.close(ConnectionLost(cause = reason))
        }
    }

    companion object {
        /** How long a connection may take to open (TCP, TLS and the upgrade), and its hello. */
        const val OPEN_SECONDS = 5L
        /** How often the phone checks the server is still there while a connection is open. Only while the app is open: nothing holds one in the background. */
        const val PING_SECONDS = 20L
        /** Events held for a reader that has not caught up; past this the connection is dropped and the next one resumes or resyncs. */
        const val EVENT_CAPACITY = 4096
        /** How long a quick call waits, with nothing heard from the server, before the connection reads as stalled ([stalled]). */
        const val STALL_MS = 10_000L

        private val base by lazy {
            OkHttpClient.Builder()
                .connectTimeout(OPEN_SECONDS, TimeUnit.SECONDS)
                .readTimeout(0, TimeUnit.SECONDS)
                .pingInterval(PING_SECONDS, TimeUnit.SECONDS)
                // Straight to the server: a proxy in between would be a party to the connection nobody chose.
                .proxy(java.net.Proxy.NO_PROXY)
                .retryOnConnectionFailure(false)
                .build()
        }

        /**
         * A connection to a server in this process ([InProcessPeer]; the demo's made-up server, sample/SampleServer): the same frames as over the network,
         * handed across without a socket, so everything above the connection runs as it does against a real server. [open] is given what delivers the
         * server's frames and what ends the connection from its side, and returns where the phone's frames go.
         */
        suspend fun inProcess(app: String, open: (deliver: (String) -> Unit, end: () -> Unit) -> InProcessPeer): Connection {
            val inbox = Inbox()
            var peer: InProcessPeer? = null
            val socket = object : WebSocket {
                override fun request(): Request = Request.Builder().url("http://127.0.0.1/v1/socket").build()
                override fun queueSize() = 0L
                override fun send(text: String): Boolean {
                    if (inbox.ended.isCompleted) return false
                    peer?.receive(text) ?: return false
                    return true
                }
                override fun send(bytes: okio.ByteString) = false
                override fun close(code: Int, reason: String?): Boolean {
                    if (inbox.ended.isCompleted) return false
                    inbox.end(ConnectionLost("The connection was closed."))
                    peer?.close()
                    return true
                }
                override fun cancel() { close(1000, null) }
            }
            peer = open({ text -> if (!inbox.take(text)) socket.close(1008, null) }, { if (!inbox.ended.isCompleted) { inbox.end(ConnectionLost()); peer?.close() } })
            try {
                return withTimeout(OPEN_SECONDS * 1000) {
                    socket.send(Frames.hello(app))
                    val hello = inbox.hello.await()
                    if (hello.error != null || hello.protocol < MIN_PROTOCOL || hello.protocol > PROTOCOL) throw OpenFailure.TooOld(hello.error)
                    Connection(socket, inbox, hello.protocol, hello.app, ByteArray(0), opening = "in_process")
                }
            } catch (e: Throwable) {
                socket.close(1000, null)
                if (e is kotlinx.coroutines.TimeoutCancellationException) throw OpenFailure.Unreachable(e)
                throw e
            }
        }

        /**
         * Opens a connection to [address], trusting only [pin] (or, with no pin, recording what answers: asking to join), admitted by [admission], and says
         * hello. Throws [OpenFailure].
         */
        suspend fun open(address: ServerAddress, pin: ByteArray?, admission: Admission, app: String, minProtocol: Int = MIN_PROTOCOL): Connection {
            val began = System.nanoTime()
            fun lap() = (System.nanoTime() - began) / 1_000_000
            val trust = PinnedTrust(pin)
            val tls = SSLContext.getInstance("TLS").apply { init(null, arrayOf(trust), SecureRandom()) }
            var reached: String? = null
            var tailnet = ""
            val client = base.newBuilder()
                .sslSocketFactory(tls.socketFactory, trust)
                // The pin decides; the certificate names whatever the server was called when it made it.
                .hostnameVerifier { _, _ -> true }
                .apply {
                    if (!address.tailnet) return@apply
                    // Through the node: every socket goes to its door, which finds the device, so the phone's own DNS is never asked.
                    val door = Tailnet.door ?: throw OpenFailure.Unreachable(TailnetUnavailable(TailnetUnavailable.Reason.Off))
                    val key = try { door.open(address.host, address.node) } catch (e: TailnetUnavailable) { throw OpenFailure.Unreachable(e) }
                    // A kept device is the only one: a door that found another is not listened to.
                    if (address.node != null && key.node != null && key.node != address.node) {
                        throw OpenFailure.Unreachable(TailnetUnavailable(TailnetUnavailable.Reason.OtherDevice))
                    }
                    // Every socket of this connection names the one device found (its id), so the device that answers TLS is the one this says it reached.
                    if (address.node != null && !isNodeId(address.node)) throw OpenFailure.Unreachable(TailnetUnavailable(TailnetUnavailable.Reason.NoDevice))
                    reached = (address.node ?: key.node)?.takeIf { isNodeId(it) }
                    tailnet = "tailnet_ms=${lap()} ${key.laps} ".replace("  ", " ")
                    socketFactory(DoorSockets(key, doorTarget(address.host, reached, address.port)))
                    dns { host -> listOf(InetAddress.getByAddress(host, byteArrayOf(127, 0, 0, 1))) }
                }
                .build()
            val request = Request.Builder().url(address.socket).apply {
                when (admission) {
                    is Admission.Token -> header("Authorization", "Bearer " + Tokens.encode(admission.token))
                    Admission.Join -> header("X-Messages-Join", "1")
                    is Admission.Pair -> header("X-Messages-Pair", admission.code)
                }
            }.build()
            val inbox = Inbox()
            val opened = CompletableDeferred<WebSocket>()
            val socket = client.newWebSocket(request, object : WebSocketListener() {
                override fun onOpen(webSocket: WebSocket, response: Response) {
                    opened.complete(webSocket)
                }

                override fun onMessage(webSocket: WebSocket, text: String) {
                    // A reader this far behind is better served by resuming on a new connection.
                    if (!inbox.take(text)) webSocket.close(1008, null)
                }

                override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
                    webSocket.close(1000, null)
                    inbox.end(ConnectionLost())
                }

                override fun onClosed(webSocket: WebSocket, code: Int, reason: String) = inbox.end(ConnectionLost())

                override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                    // Once open, a failure is a connection that ended; before, it says why it never opened.
                    val wasOpen = opened.isCompleted
                    val failure = when {
                        wasOpen -> ConnectionLost(cause = t)
                        trust.mismatch -> OpenFailure.WrongCertificate()
                        response != null && response.code != 101 -> OpenFailure.Refused(response.code)
                        else -> OpenFailure.Unreachable(t)
                    }
                    response?.close()
                    opened.completeExceptionally(failure)
                    inbox.end(failure)
                }
            })
            try {
                val built = lap()
                return withTimeout(OPEN_SECONDS * 2000) {
                    opened.await()
                    // The socket: TCP (through the door on a tailnet), TLS and the WebSocket upgrade, which the server answers once it has read the token.
                    val open = lap()
                    socket.send(Frames.hello(app, minProtocol = minProtocol))
                    val hello = inbox.hello.await()
                    if (hello.error != null || hello.protocol < minProtocol || hello.protocol > PROTOCOL) {
                        socket.close(1000, null)
                        throw OpenFailure.TooOld(hello.error)
                    }
                    Connection(socket, inbox, hello.protocol, hello.app, trust.seen ?: throw OpenFailure.WrongCertificate(), reached,
                        "${tailnet}socket_ms=${open - built} hello_ms=${lap() - open}")
                }
            } catch (e: kotlinx.coroutines.TimeoutCancellationException) {
                socket.cancel()
                inbox.end(OpenFailure.Unreachable(e))
                throw OpenFailure.Unreachable(e)
            } catch (e: Throwable) {
                socket.cancel()
                inbox.end(e)
                throw e
            }
        }
    }
}

/** The server's end of an in-process connection ([Connection.inProcess]): each frame the phone sends, and the phone closing it. */
interface InProcessPeer {
    fun receive(text: String)
    fun close()
}

/** A device token as text: base64url without padding (ClientToken.cs). */
object Tokens {
    const val LENGTH = 32
    fun encode(token: ByteArray): String = java.util.Base64.getUrlEncoder().withoutPadding().encodeToString(token)
    fun decode(text: String?): ByteArray? = try {
        text?.trim()?.let { java.util.Base64.getUrlDecoder().decode(it.trimEnd('=')) }?.takeIf { it.size == LENGTH }
    } catch (e: IllegalArgumentException) { null }
}

