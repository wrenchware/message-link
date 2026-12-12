package com.natvlabs.messagelink.protocol

import com.natvlabs.messagelink.tailnet.PhoneTailnet
import kotlinx.coroutines.delay
import kotlinx.coroutines.withTimeout
import org.junit.Assume.assumeTrue
import java.io.File
import java.nio.file.Files
import java.util.Collections
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.TimeUnit

/**
 * One sample-data server (tools/MessageLink.SampleServer) in a temporary folder, as SampleServerTest starts its own; each has its own certificate, so a
 * second one stands in for a device that is not the server. Skips the check when android/Test-Protocol.ps1 named none.
 */
internal class SampleServerProcess : AutoCloseable {
    private val process: Process
    private val folder: File = Files.createTempDirectory("messages-sample-kotlin").toFile()
    val lines: MutableList<String> = Collections.synchronizedList(mutableListOf())
    val port: Int

    init {
        val path = System.getenv("MESSAGES_SAMPLE_SERVER")
        assumeTrue("MESSAGES_SAMPLE_SERVER names no sample server; run android/Test-Protocol.ps1", path != null && File(path).exists())
        process = ProcessBuilder(path, "--data", folder.absolutePath, "--port", "0").redirectErrorStream(true).start()
        Thread { process.inputStream.bufferedReader().forEachLine { line -> lines.add(line) } }.apply { isDaemon = true }.start()
        val clock = System.nanoTime()
        var found = 0
        while (found == 0) {
            lines.toList().firstNotNullOfOrNull { Regex("wss://127\\.0\\.0\\.1:(\\d+)").find(it)?.groupValues?.get(1)?.toInt() }?.let { found = it }
            check(System.nanoTime() - clock < TimeUnit.SECONDS.toNanos(30)) { "The sample server did not start: ${lines.joinToString("\n")}" }
            Thread.sleep(20)
        }
        port = found
    }

    /** Asks to join [at] (this server, however it is reached) as [name], typing the finish code the server says. */
    suspend fun join(at: ServerAddress, name: String = "Galaxy S26"): JoinedDevice {
        val from = lines.size
        return NetworkJoin.join(at, name, "0.1-test", {}, finishCode = { again ->
            check(!again) { "the finish code the sample said did not match" }
            withTimeout(5000) {
                var code: String? = null
                while (code == null) {
                    code = lines.toList().drop(from).firstNotNullOfOrNull { Regex("finish code ([A-Z0-9]{3}-[A-Z0-9]{3})").find(it)?.groupValues?.get(1) }
                    if (code == null) delay(10)
                }
                code
            }
        }, keep = {})
    }

    override fun close() {
        process.destroy()
        process.waitFor(5, TimeUnit.SECONDS)
        folder.deleteRecursively()
    }
}

/**
 * A tailnet on the JVM: devices by name, each with a stable node id and the port of what answers there. [door] is door.go's side of the local
 * door (the secret, the target, one byte of answer, then the bytes both ways); [phone] is the app's node as the protocol sees it, deciding with
 * PhoneTailnet's own [PhoneTailnet.reach], over lookups that do what tailnet.go's identify and pick do.
 */
internal class FakeTailnet : AutoCloseable {
    data class Device(val name: String, val id: String, val port: Int, val online: Boolean = true)

    val devices = CopyOnWriteArrayList<Device>()
    val door = FakeDoor(this)
    /** Times the phone side was asked to open the door, by its arguments. */
    val opened: MutableList<String> = Collections.synchronizedList(mutableListOf())

    val phone = object : TailnetDoor {
        override suspend fun open(name: String, node: String?): DoorKey {
            opened.add("$name/${node ?: ""}")
            val device = PhoneTailnet.reach(if (node != null) findNode(node, name) else find(name, null), node)
            return DoorKey(door.port, door.secret.copyOf(), device.id)
        }

        override suspend fun locate(name: String, avoid: String?): String = find(name, avoid)?.id ?: throw TailnetUnavailable(TailnetUnavailable.Reason.NoDevice)
    }

    fun byId(id: String) = devices.firstOrNull { it.id == id }

    private fun found(device: Device) = PhoneTailnet.Device(device.name, "100.64.0.${devices.indexOf(device) + 1}", device.online, device.id)

    // tailnet.go's identify: the device with the id, whatever it is called; without it, whether another answers to the name.
    private fun findNode(node: String, name: String): PhoneTailnet.Device? {
        byId(node)?.let { return found(it) }
        return if (devices.any { it.name == name }) PhoneTailnet.Device(other = true) else null
    }

    // tailnet.go's pick: the device called name, passing over avoid while it is offline and another answers.
    private fun find(name: String, avoid: String?): PhoneTailnet.Device? {
        val named = devices.filter { it.name == name }
        val chosen = named.firstOrNull { !(it.id == avoid && !it.online) } ?: named.firstOrNull()
        return chosen?.let { found(it) }
    }

    override fun close() = door.close()
}

/** door.go's side of the local door, on the JVM, over [tailnet]'s devices. [asked] is every target named after the secret. */
internal class FakeDoor(private val tailnet: FakeTailnet) {
    val secret = ByteArray(32).also { java.security.SecureRandom().nextBytes(it) }
    val asked: MutableList<String> = Collections.synchronizedList(mutableListOf())
    private val listener = java.net.ServerSocket(0, 16, java.net.InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1)))
    val port get() = listener.localPort

    init {
        Thread {
            while (!listener.isClosed) {
                val socket = try { listener.accept() } catch (e: java.io.IOException) { break }
                Thread { pass(socket) }.apply { isDaemon = true }.start()
            }
        }.apply { isDaemon = true }.start()
    }

    private fun pass(socket: java.net.Socket) = socket.use {
        val input = java.io.DataInputStream(socket.getInputStream())
        val head = ByteArray(33).also { input.readFully(it) }
        if (!java.security.MessageDigest.isEqual(head.copyOf(32), secret)) return
        val target = String(ByteArray(head[32].toInt() and 0xFF).also { input.readFully(it) }, Charsets.US_ASCII)
        asked.add(target)
        val host = target.substringBeforeLast(':').removePrefix("[").removeSuffix("]")
        val name = host.substringBefore('/')
        val id = host.substringAfter('/', "").ifEmpty { null }
        // As throughNode: by the id when one is named (another device on the name is answerOtherDevice), and otherwise by the name.
        val device = if (id != null) tailnet.byId(id) else tailnet.devices.firstOrNull { it.name == name }
        val out = socket.getOutputStream()
        if (device == null) { out.write(if (id != null && tailnet.devices.any { it.name == name }) 6 else 3); return }
        val far = if (!device.online) null else try { java.net.Socket(java.net.InetAddress.getLoopbackAddress(), device.port) } catch (e: java.io.IOException) { null }
        if (far == null) { out.write(4); return }
        far.use {
            out.write(0)
            val back = Thread { runCatching { far.getInputStream().copyTo(out) }; runCatching { socket.shutdownOutput() } }.apply { start() }
            runCatching { input.copyTo(far.getOutputStream()) }
            runCatching { far.shutdownOutput() }
            back.join(5000)
        }
    }

    fun close() = listener.close()
}
