package com.natvlabs.messagelink.tailnet

import android.content.Context
import android.os.Build
import android.provider.Settings
import com.natvlabs.messagelink.protocol.DoorKey
import com.natvlabs.messagelink.protocol.Tailnet
import com.natvlabs.messagelink.protocol.TailnetDoor
import com.natvlabs.messagelink.protocol.TailnetUnavailable
import com.natvlabs.messagelink.protocol.TailnetUnavailable.Reason
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import java.io.File
import java.security.SecureRandom
import com.natvlabs.messagelink.gobind.tailnet.Tailnet as Node

/**
 * The app's own Tailscale node (android/tailnet): the phone joins the tailnet itself, with no VPN and without the Tailscale app, and reaches the
 * server's door through it. It runs only while something holds it (TailnetHolds): a push brings what arrives otherwise, so the app never needs a
 * persistent notification. Its identity is kept in the app's no-backup folder, so the sign-in happens once.
 */
object PhoneTailnet : TailnetDoor {
    /** The node's state (tailnet.go's state). [login] and [user] are for the screen only, never a log. */
    @Serializable
    data class State(
        val state: String,
        val login: String? = null,
        val user: String? = null,
        val name: String? = null,
        val address: String? = null,
        val lock: String = "unknown",
        val nodeKey: String? = null,
        /** When this phone's key expires (RFC 3339), "off" when its expiry is turned off, or null while not known. */
        val keyExpiry: String? = null,
    ) {
        /** When the key expires; null when it does not, or is not known ([keyExpiryOff] tells which). */
        val expires: java.time.Instant? get() = keyExpiry?.takeIf { it != "off" }?.let { runCatching { java.time.Instant.parse(it) }.getOrNull() }
        val keyExpiryOff get() = keyExpiry == "off"
        val running get() = state == "Running"
        val signedOut get() = state == "NeedsLogin"
        /** The tailnet wants each new device approved in its admin console. */
        val unapproved get() = state == "NeedsMachineAuth"
        /** The tailnet uses Tailnet Lock and this phone is not signed: nothing on the tailnet answers it until it is. */
        val locked get() = running && lock == "unsigned"
        /** Settled: on the tailnet, or waiting for the person (a sign-in link, an approval, a signature). */
        val settled get() = running || signedOut && !login.isNullOrEmpty() || unapproved
    }

    /**
     * A device found on the tailnet, with its stable node id ([id]). [other] is the node's answer when the device with the id asked for is not there and
     * another answers to the name (tailnet.go's FindNode); nothing else is said about that one.
     */
    @Serializable
    data class Device(
        val name: String = "", val address: String = "", val online: Boolean = false, val id: String? = null, val other: Boolean = false,
        /** The Tailscale login the device belongs to; null for a tagged device, which belongs to no person. Shown, never logged. */
        val owner: String? = null,
    )

    private val json = Json { ignoreUnknownKeys = true }
    private lateinit var app: Context
    // Made for this run of the app and never kept: what lets the app's own connections, and no other app's, through the door.
    private val secret = ByteArray(32).also { SecureRandom().nextBytes(it) }
    private val gate = Mutex()
    private var doorPort = 0
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private var watching: Job? = null
    private var watchingNode: String? = null
    // Counts stops, so a path watcher started just after one ends by itself.
    @Volatile private var generation = 0

    @Synchronized
    private fun stopWatching() {
        generation++
        watching?.cancel()
        watching = null
    }

    fun init(context: Context) {
        if (::app.isInitialized) return
        app = context.applicationContext
        Tailnet.door = this
    }

    private val stateDir get() = File(app.noBackupFilesDir, "tailnet")

    /** Whether Tailscale has run on this phone before (its identity is kept, signed in or not), so starting it shows straight away where it stands. */
    val known get() = File(stateDir, "tailscaled.state").exists()

    // Set at the first start. Until then nothing here touches the node, so a phone that never uses Tailscale never loads its 20 MB library.
    @Volatile private var loaded = false

    /** Starts the node, once; throws when it cannot. */
    suspend fun start() = withContext(Dispatchers.IO) {
        gate.withLock {
            loaded = true
            Net.watch(app)
            Net.push(app)
            Node.start(stateDir.apply { mkdirs() }.absolutePath, chosenNodeName(stateDir, deviceName()))
        }
    }

    /** Starts the node in the background, now: the app is opening and its connection will ask for it. A failure is met again by that connection. */
    fun startSoon(context: Context) {
        init(context)
        scope.launch { runCatching { start() } }
    }

    /** Who keeps the node up (TailnetHolds); the node stops when the last of them lets go. */
    val holds = TailnetHolds(object : TailnetHolds.Node {
        override suspend fun stopUnless(keep: () -> Boolean) {
            withContext(Dispatchers.IO) {
                if (!loaded) return@withContext
                gate.withLock {
                    if (keep()) return@withLock
                    stopWatching()
                    runCatching { Node.stop() }
                }
            }
        }

        override suspend fun running() = state().running
    }, { com.natvlabs.messagelink.AppFront.inFront }, scope)

    /**
     * The phone's networks handed to the node again and the node told to look at them: two connections in a row can fail to get through its door while
     * it says it is running (seen on a weak signal with a VPN app on). Not a restart.
     */
    fun nudge() {
        if (!loaded) return
        scope.launch {
            Net.push(app)
            Node.networkChanged()
        }
    }

    /** Takes the node off the tailnet. */
    suspend fun stop() = withContext(Dispatchers.IO) {
        holds.endSignIn()
        if (!loaded) return@withContext
        gate.withLock {
            stopWatching()
            runCatching { Node.stop() }
        }
    }

    /** Signs this phone out of Tailscale and forgets its identity, so the next sign-in can use another account. */
    suspend fun signOut() = withContext(Dispatchers.IO) {
        holds.endSignIn()
        if (!loaded) return@withContext
        gate.withLock {
            stopWatching()
            runCatching { Node.logout() }
            stateDir.deleteRecursively()
        }
    }

    /** Asks Tailscale for a new sign-in link: a key that expired while the node ran leaves it signed out with none to offer. */
    suspend fun login() = withContext(Dispatchers.IO) {
        if (loaded) runCatching { Node.login() }
    }

    /** The node's state now; it reads only the node's own memory. */
    suspend fun state(): State = if (!loaded) State("Stopped") else withContext(Dispatchers.IO) { json.decodeFromString(State.serializer(), Node.status()) }

    /** Waits up to [timeoutMs] for the node to settle (State.settled), and returns where it stands then. */
    suspend fun settle(timeoutMs: Long): State {
        val until = System.currentTimeMillis() + timeoutMs
        while (true) {
            val now = state()
            if (now.settled || System.currentTimeMillis() >= until) return now
            // Opening waits on this: often, as reading the node's state touches only its memory.
            delay(25)
        }
    }

    /** Tells the node to look at the phone's networks again: the app came back to the front, where Android may have held its network back. */
    fun look() {
        if (loaded) scope.launch { Node.networkChanged() }
    }

    /**
     * The device called [name] on the tailnet, waiting up to [timeoutMs] for the node's list of devices; null when there is none. [avoid] is passed over while
     * it is offline and another answers to the name ([locate]).
     */
    suspend fun find(name: String, timeoutMs: Long, avoid: String? = null): Device? = withContext(Dispatchers.IO) {
        try { json.decodeFromString(Device.serializer(), Node.find(name, avoid.orEmpty(), timeoutMs)) } catch (e: Exception) { null }
    }

    /** The device whose stable node id is [node], waiting up to [timeoutMs]; [Device.other] when it is not there and another answers to [name]. */
    private suspend fun findNode(node: String, name: String, timeoutMs: Long): Device? = withContext(Dispatchers.IO) {
        try { json.decodeFromString(Device.serializer(), Node.findNode(node, name, timeoutMs)) } catch (e: Exception) { null }
    }

    /** Starts the node and waits until it is on the tailnet; throws why not. */
    private suspend fun ready() {
        try { start() } catch (e: Exception) { throw TailnetUnavailable(Reason.Off, e) }
        val now = settle(START_MS)
        when {
            now.signedOut -> throw TailnetUnavailable(Reason.SignedOut)
            now.locked -> throw TailnetUnavailable(Reason.Locked)
            now.unapproved -> throw TailnetUnavailable(Reason.Unapproved)
            !now.running -> throw TailnetUnavailable(Reason.Off)
        }
    }

    override suspend fun open(name: String, node: String?): DoorKey {
        val started = generation
        val clock = System.nanoTime()
        fun lap() = (System.nanoTime() - clock) / 1_000_000
        ready()
        val running = lap()
        val device = reach(if (node != null) findNode(node, name, FIND_MS) else find(name, FIND_MS), node)
        val found = lap()
        val port = withContext(Dispatchers.IO) {
            gate.withLock {
                if (doorPort == 0) doorPort = try { Node.openDoor(secret).toInt() } catch (e: Exception) { throw TailnetUnavailable(Reason.Off, e) }
                doorPort
            }
        }
        // Where opening the app waits on Tailscale: the node started and on the tailnet, the server among its devices, and the door.
        val laps = "running_ms=$running find_ms=${found - running} door_ms=${lap() - found}"
        android.util.Log.i("MessageLink", com.natvlabs.messagelink.protocol.Opening.line("tailnet", laps))
        watchPath(name, device.id, started)
        return DoorKey(port, secret.copyOf(), device.id, laps)
    }

    override suspend fun locate(name: String, avoid: String?): String {
        ready()
        return find(name, FIND_MS, avoid)?.id?.takeIf { com.natvlabs.messagelink.protocol.isNodeId(it) } ?: throw TailnetUnavailable(Reason.NoDevice)
    }

    /**
     * What the node found for the server, or why it will not be connected to: nothing found ([Reason.NoDevice]), or, with a kept [node], another device on
     * the name ([Reason.OtherDevice]) — the node's own answer, or a device whose id is not the kept one.
     */
    fun reach(found: Device?, node: String?): Device = when {
        found == null -> throw TailnetUnavailable(Reason.NoDevice)
        found.other -> throw TailnetUnavailable(Reason.OtherDevice)
        node != null && found.id != node -> throw TailnetUnavailable(Reason.OtherDevice)
        else -> found
    }

    /**
     * Says in logcat how the phone reaches the server each time it changes: direct (a path of its own) or relayed (through Tailscale's servers). Fixed words
     * only. At home, relayed means the phone could not reach the server across the home network (Android 17's local network permission, for one).
     */
    @Synchronized
    private fun watchPath(name: String, node: String?, started: Int) {
        watchingName = name
        if (generation != started || watching?.isActive == true && watchingNode == node) return
        // The server found again under a new id: watched from now on instead.
        watching?.cancel()
        watchingNode = node
        watching = scope.launch {
            var said = ""
            // A stop ends it, as does one that came while the connection opened (above).
            while (isActive && generation == started) {
                val path = Node.path(name, node.orEmpty())
                if (path != said) {
                    android.util.Log.i("MessageLink", "tailnet path=$path")
                    said = path
                }
                delay(if (path == "direct") 30_000 else 5_000)
            }
        }
    }

    /** The server's name the last connection went to, for [path]. */
    @Volatile private var watchingName: String? = null

    /**
     * How the phone reaches the server now, for Settings: direct, relayed, none or unknown (tailnet.go's Path, the words the path watcher logs). One read
     * of the node's memory; unknown while the node is not running or no connection has gone to the server.
     */
    suspend fun path(): String = withContext(Dispatchers.IO) {
        val name = watchingName
        if (!loaded || name == null) "unknown" else runCatching { Node.path(name, watchingNode.orEmpty()) }.getOrDefault("unknown")
    }

    /** The phone's own name, which [chosenNodeName] turns into the node's DNS name behind its prefix. */
    private fun deviceName(): String = Settings.Global.getString(app.contentResolver, Settings.Global.DEVICE_NAME)?.takeIf { it.isNotBlank() } ?: Build.MODEL ?: "phone"

    internal fun chosenNodeName(folder: File, device: String): String {
        val name = File(folder, "node-name")
        if (name.exists()) return name.readText().trim().also { require(it.matches(Regex("[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?"))) }
        // tsnet applies the supplied name on every start, so the choice is saved before it creates its state. A node that already has state keeps
        // the messages- prefix its DNS name was made with.
        val chosen = nodeName(device, if (File(folder, "tailscaled.state").exists()) "messages-" else "messagelink-")
        folder.mkdirs()
        val temporary = File(folder, "node-name.tmp")
        temporary.writeText(chosen)
        check(temporary.renameTo(name))
        return chosen
    }

    /** "Sam's Pixel 9" → messagelink-sams-pixel-9: a DNS label of at most 63 characters. */
    fun nodeName(device: String, prefix: String = "messagelink-"): String {
        val slug = device.lowercase().replace("'", "").replace("’", "").replace(Regex("[^a-z0-9]+"), "-").trim('-')
        return (prefix + slug.ifEmpty { "phone" }).take(63).trimEnd('-')
    }

    /** Waiting for the node to say where it stands after a start. */
    const val START_MS = 20_000L
    /** Waiting for the node's list of devices: about a second after a start, 15 s at worst. */
    const val FIND_MS = 15_000L
}
