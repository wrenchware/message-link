package com.natvlabs.messagelink.protocol

import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.net.SocketAddress
import java.net.SocketTimeoutException
import javax.net.SocketFactory

/**
 * The phone's own Tailscale node as the protocol client sees it: a door on 127.0.0.1 that passes a connection on to a device on the
 * server's tailnet (android/tailnet/door.go). OkHttp still speaks TLS to the server itself over the door's socket, pinned to the server's certificate, and
 * the device token goes inside that TLS: the node only carries the bytes, as the server's own door (messages-tailnet) does at the other end.
 */
interface TailnetDoor {
    /**
     * Starts the node if it is not running, waits until it can reach the server, and says where the door is and which device it reaches: the device whose
     * stable node id is [node] once the phone keeps one (then never another, [TailnetUnavailable.Reason.OtherDevice] when another answers to [name]), and
     * otherwise the device called [name]. Throws [TailnetUnavailable].
     */
    suspend fun open(name: String, node: String?): DoorKey

    /**
     * "Find the server again": the stable node id of the device called [name] now, passing over [avoid] (the one the phone kept) while it is offline and
     * another answers to the name. Only a lookup; whether it is the server is the pin's to say. Throws [TailnetUnavailable].
     */
    suspend fun locate(name: String, avoid: String?): String
}

/**
 * Where the door listens on 127.0.0.1, and the secret this run of the app opens each of its connections with: no other app on the phone has it. [node] is
 * the stable node id of the device its connections reach, when the node said.
 */
/** [laps]: how long opening it took, step by step, in fixed words for the diary's connected line. */
class DoorKey(val port: Int, val secret: ByteArray, val node: String? = null, val laps: String = "")

/** Why the node cannot reach the server now; the cause of [OpenFailure.Unreachable] on a tailnet route. */
class TailnetUnavailable(val reason: Reason, cause: Throwable? = null) : IOException("Tailscale cannot reach the server ($reason).", cause) {
    enum class Reason {
        /** The node is not running, or would not start. */
        Off,
        /** Tailscale needs this phone signed in: first use, or its key expired. */
        SignedOut,
        /** The tailnet uses Tailnet Lock and this phone is not signed yet. */
        Locked,
        /** The tailnet wants each new device approved in its admin console, and this one is not yet. */
        Unapproved,
        /** No device of the server's name on the tailnet. */
        NoDevice,
        /** The device is there, but its port did not take the connection. */
        NoConnection,
        /** The door has as many connections as it takes. */
        Busy,
        /**
         * The device this phone joined (its stable node id) is not on the tailnet, and another answers to the server's name: the server's Tailscale state
         * was reset, or another device asked for the name. The phone does not connect to it by itself; "Find the server again" checks it against the pin.
         */
        OtherDevice,
    }

    companion object {
        /** The door's one-byte answer (door.go). */
        fun ofAnswer(answer: Int) = when (answer) {
            2 -> Reason.SignedOut
            3 -> Reason.NoDevice
            4 -> Reason.NoConnection
            5 -> Reason.Busy
            6 -> Reason.OtherDevice
            else -> Reason.Off
        }
    }
}

/**
 * Whether [node] can be a stable node id as the door takes one (door.go's nodeID): Tailscale's are letters and digits, and nothing that could be read as part
 * of an address goes into a door's target.
 */
fun isNodeId(node: String?): Boolean = node != null && node.length in 1..64 && node.all { it in 'a'..'z' || it in 'A'..'Z' || it in '0'..'9' || it == '-' || it == '_' || it == '.' }

/** What a connection names at the door: "name:port", or "name/id:port" for only the device whose stable node id is [node]; an IPv6 address in brackets. */
internal fun doorTarget(host: String, node: String?, port: Int): String {
    val name = if (node != null) "$host/$node" else host
    return "${if (':' in host) "[$name]" else name}:$port"
}

/** The app's node, set by the Android side once it can make one; a tailnet address with none set cannot be reached. */
object Tailnet {
    @Volatile var door: TailnetDoor? = null
}

/** Makes sockets that connect to the door and name [target] ("name:port") first. Only [createSocket] with no arguments is used, as OkHttp does. */
internal class DoorSockets(private val key: DoorKey, private val target: String) : SocketFactory() {
    override fun createSocket(): Socket = DoorSocket(key, target)
    override fun createSocket(host: String?, port: Int): Socket = throw UnsupportedOperationException()
    override fun createSocket(host: String?, port: Int, localHost: InetAddress?, localPort: Int): Socket = throw UnsupportedOperationException()
    override fun createSocket(host: InetAddress?, port: Int): Socket = throw UnsupportedOperationException()
    override fun createSocket(address: InetAddress?, port: Int, localAddress: InetAddress?, localPort: Int): Socket = throw UnsupportedOperationException()
}

/**
 * A socket whose connect goes to the door rather than where it is asked: it sends the secret and the target, and returns once the door says the far end
 * took the connection. From then on it is a plain socket to the server, and TLS goes over it.
 */
internal class DoorSocket(private val key: DoorKey, private val target: String) : Socket() {
    override fun connect(endpoint: SocketAddress?, timeout: Int) {
        // 127.0.0.1 by number: Android's InetAddress.getLoopbackAddress() is ::1, where the door does not listen (a desktop JVM gives
        // 127.0.0.1, so the checks on the PC would not catch it).
        super.connect(InetSocketAddress(DOOR_HOST, key.port), timeout)
        try {
            val name = target.toByteArray(Charsets.US_ASCII)
            if (name.size !in 1..255) throw IOException("Not a name the door takes.")
            getOutputStream().apply { write(key.secret + name.size.toByte() + name); flush() }
            val before = soTimeout
            soTimeout = ANSWER_MS
            // One byte from the socket itself, which buffers nothing: the server's first TLS byte comes next.
            val answer = try { getInputStream().read() } catch (e: SocketTimeoutException) { throw TailnetUnavailable(TailnetUnavailable.Reason.NoConnection, e) }
            if (answer != 0) throw TailnetUnavailable(if (answer < 0) TailnetUnavailable.Reason.Off else TailnetUnavailable.ofAnswer(answer))
            soTimeout = before
        } catch (e: Exception) {
            close()
            throw e
        }
    }

    private companion object {
        val DOOR_HOST: InetAddress = InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1))
        /** A little over the door's own bound on connecting (connectWait, 8 s), which ends inside the 10 s a connection has to open. */
        const val ANSWER_MS = 9_500
    }
}

/** Why Tailscale could not reach the server, when that is what a failure comes down to. */
fun tailnetReason(e: Throwable): TailnetUnavailable.Reason? =
    generateSequence(e) { it.cause }.take(6).filterIsInstance<TailnetUnavailable>().firstOrNull()?.reason
