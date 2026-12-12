package com.natvlabs.messagelink.live

import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.CopyOnWriteArrayList

/**
 * A TCP relay on 127.0.0.1 in front of the sample server on [to], for checks of a lost connection: [drop] ends every connection through it as a network
 * that dropped them would, with the server still up (so the feed resumes rather than starting over), and [holding] keeps back what the phone sends.
 */
internal class Relay(private val to: Int) : AutoCloseable {
    private val listener = ServerSocket(0, 50, InetAddress.getByName("127.0.0.1"))
    private val open = CopyOnWriteArrayList<Socket>()
    val port: Int get() = listener.localPort
    /** While set, what the phone sends waits here; dropped with the connection, it never reaches the server. */
    @Volatile var holding = false

    init {
        Thread {
            while (!listener.isClosed) {
                val phone = runCatching { listener.accept() }.getOrNull() ?: break
                val server = runCatching { Socket("127.0.0.1", to) }.getOrNull() ?: run { phone.close(); null } ?: continue
                open += phone
                open += server
                pump(phone, server, outward = true)
                pump(server, phone, outward = false)
            }
        }.apply { isDaemon = true }.start()
    }

    private fun pump(from: Socket, into: Socket, outward: Boolean) = Thread {
        val buffer = ByteArray(16 * 1024)
        try {
            val input = from.getInputStream()
            val output = into.getOutputStream()
            while (true) {
                val n = input.read(buffer)
                if (n < 0) break
                while (outward && holding && !from.isClosed) Thread.sleep(5)
                if (from.isClosed) break
                output.write(buffer, 0, n)
                output.flush()
            }
        } catch (e: Exception) {
            // Dropped: both ends close below.
        } finally {
            runCatching { from.close() }
            runCatching { into.close() }
        }
    }.apply { isDaemon = true }.start()

    /** Ends every connection through the relay; new ones are taken as before. */
    fun drop() {
        open.forEach { runCatching { it.close() } }
        open.clear()
    }

    override fun close() {
        listener.close()
        drop()
    }
}
