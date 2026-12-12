package com.natvlabs.messagelink.live

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import com.natvlabs.messagelink.protocol.Admission
import com.natvlabs.messagelink.protocol.Connection
import com.natvlabs.messagelink.protocol.JoinedDevice
import com.natvlabs.messagelink.protocol.OpenFailure
import com.natvlabs.messagelink.protocol.ServerAddress
import com.natvlabs.messagelink.protocol.Tailnet
import com.natvlabs.messagelink.protocol.TailnetDoor
import com.natvlabs.messagelink.protocol.TailnetUnavailable
import com.natvlabs.messagelink.protocol.hex
import com.natvlabs.messagelink.protocol.tailnetReason
import com.natvlabs.messagelink.protocol.unhex
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import java.io.File
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * The server this phone joined: where it is, the certificate it pinned, and the device token, which reaches every account on it. On the tailnet, [address]
 * names the server's own device by its stable node id once the phone keeps one, and every connection goes to that device only.
 */
class SavedServer(
    address: ServerAddress, val deviceId: String, val pin: ByteArray, val token: ByteArray,
    /** Keeps a device learned here ([connect], [findAgain]) for the next run (ServerStore.learnNode); nothing in a check that keeps nothing. */
    private val keepNode: (String) -> Unit = {},
) : InboxServer {
    /** Read at each connection, so a device learned or found again counts from the next one. */
    @Volatile var address: ServerAddress = address
        private set

    /**
     * Opens a connection to the server with the token. A tailnet server saved without its device keeps the device this first
     * connection reached: trust on first use, which the pin makes safe, since nothing reaches this point without the server's
     * certificate. From then on only that device is connected to.
     */
    override suspend fun connect(app: String): Connection {
        val at = address
        val connection = Connection.open(at, pin, Admission.Token(token), app)
        val reached = connection.node
        if (at.tailnet && at.node == null && reached != null) learn(reached)
        return connection
    }

    /** What "Find the server again" came to. Every outcome is said to the person ([words]): the device kept never changes silently. */
    sealed interface FoundAgain {
        /** A device other than the one kept answered with the pinned certificate and took the token: it is the server, made anew, and kept from now on. */
        data object Found : FoundAgain
        /** The device kept is the one answering to the name, and it answered with the pinned certificate. Nothing changed. */
        data object Same : FoundAgain
        /** The device answering to the name has another certificate: not the server. Nothing was sent to it (TLS ended first) and nothing changed. */
        data object NotYourServer : FoundAgain
        /** Nothing could be told: Tailscale (its [TailnetUnavailable]), or the server's answer (an [OpenFailure]). Nothing changed. */
        data class Failed(val reason: Throwable) : FoundAgain

        /** The words for the person, [name] being the server's name on the tailnet. */
        fun words(name: String): String = when (this) {
            Found -> "Found your Message Link Server again. Message Link connects to it from now on."
            Same -> "Your Message Link Server answered. Connecting…"
            NotYourServer -> "The device called $name on your Tailscale network isn't your Message Link Server, so Message Link didn't connect to it."
            is Failed -> when (val why = reason) {
                is OpenFailure.Refused -> if (why.status == 401) "This phone was removed from the server. Forget the server and ask to join again."
                    else "Your Message Link Server didn't take the connection. Try again in a minute."
                is OpenFailure.TooOld -> "This version of Message Link can't talk to that server. Update the server."
                else -> when (tailnetReason(why)) {
                    TailnetUnavailable.Reason.NoDevice -> "There's no $name on your Tailscale network. Check that the server's Tailscale is on."
                    TailnetUnavailable.Reason.SignedOut -> "Tailscale signed this phone out. Sign in again first."
                    TailnetUnavailable.Reason.Locked -> "This phone isn't signed for Tailnet Lock yet. Sign it first."
                    TailnetUnavailable.Reason.Unapproved -> "Approve this phone in Tailscale's admin console first."
                    TailnetUnavailable.Reason.Off -> "Tailscale isn't running on this phone. Try again."
                    else -> "Found $name on your Tailscale network, but it didn't answer. Check that the server is running."
                }
            }
        }
    }

    /**
     * "Find the server again", for a server whose Tailscale state was reset (a new device, which the phone refuses by itself): finds the device called by
     * the server's name now, passing over the kept one while it is offline, and keeps it only once it answers with the pinned certificate and takes the
     * token. Only the person asks for this.
     */
    suspend fun findAgain(app: String, door: TailnetDoor? = Tailnet.door): FoundAgain {
        val at = address
        if (!at.tailnet) return FoundAgain.Failed(OpenFailure.Unreachable(null))
        door ?: return FoundAgain.Failed(TailnetUnavailable(TailnetUnavailable.Reason.Off))
        val candidate = try {
            door.locate(at.host, at.node)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            return FoundAgain.Failed(e)
        }
        val connection = try {
            Connection.open(at.copy(node = candidate), pin, Admission.Token(token), app)
        } catch (e: CancellationException) {
            throw e
        } catch (e: OpenFailure.WrongCertificate) {
            return FoundAgain.NotYourServer
        } catch (e: Exception) {
            return FoundAgain.Failed(e)
        }
        connection.close()
        if (candidate == at.node) return FoundAgain.Same
        learn(candidate)
        return FoundAgain.Found
    }

    private fun learn(node: String) {
        address = address.copy(node = node)
        // One that could not be written is learned again at the next launch, as it was this time.
        runCatching { keepNode(node) }
    }
}

/** What [ServerStore.open] found. */
sealed interface SavedJoin {
    /** Nothing saved: never joined, or forgotten. The only case in which the phone asks to join. */
    data object None : SavedJoin
    class Joined(val server: SavedServer) : SavedJoin
    /**
     * Saved, but it would not open just now: the keystore failing for a moment, most likely. The phone is still joined, so it waits and tries again; asking to
     * join instead would leave this device on the server, orphaned. Only the person's own Forget leaves it.
     */
    class Unopened(val cause: Exception) : SavedJoin
}

/** Seals and opens the token with a key kept apart from the file; the phone's keystore, and in a check a fake that fails as a keystore can. */
interface TokenSeal {
    /** The token sealed under [aad]: the IV, and the sealed bytes. */
    fun seal(plain: ByteArray, aad: ByteArray): Pair<ByteArray, ByteArray>
    fun open(iv: ByteArray, sealed: ByteArray, aad: ByteArray): ByteArray
}

/**
 * Keeps [SavedServer] in the app's no-backup folder (the manifest already keeps the app out of backups and transfers). The token is sealed with an
 * AES key that lives in the phone's keystore and never leaves it, so the file alone opens nothing; the address, ids and pin are not secret.
 * A file that is there but does not open is never read as "not joined" ([SavedJoin.Unopened]).
 */
class ServerStore internal constructor(private val file: File, private val seal: TokenSeal) {
    constructor(context: Context) : this(File(context.noBackupFilesDir, "server.json"), KeystoreSeal)

    @Serializable
    // No tailnet: a server reached over the phone's own networks. No node: the server's device is not kept yet.
    private data class Stored(
        val host: String, val port: Int, val deviceId: String, val pin: String, val iv: String, val sealed: String, val tailnet: Boolean = false,
        val node: String? = null,
    )

    private val json = Json { ignoreUnknownKeys = true }

    /** What is saved: nothing, the server, or a server that would not open just now. */
    fun open(): SavedJoin {
        if (!file.exists()) return SavedJoin.None
        return try {
            val stored = json.decodeFromString(Stored.serializer(), file.readText())
            val token = seal.open(unhex(stored.iv)!!, unhex(stored.sealed)!!, bound(stored.host, stored.port, stored.tailnet, stored.deviceId, stored.pin))
            val address = ServerAddress(stored.host, stored.port, stored.tailnet, stored.node)
            SavedJoin.Joined(SavedServer(address, stored.deviceId, unhex(stored.pin)!!, token) { node -> learnNode(stored.deviceId, node) })
        } catch (e: Exception) {
            // Forgotten while it was read is nothing saved; anything else that is there is still a join.
            if (file.exists()) SavedJoin.Unopened(e) else SavedJoin.None
        }
    }

    /**
     * The server when it opens now, and null otherwise: for a notification's reply or face, which simply does without. Never a reason to ask to join again;
     * the screens use [open].
     */
    fun read(): SavedServer? = (open() as? SavedJoin.Joined)?.server

    /** Whether the joined server is reached through the phone's Tailscale, from the file's plain part: nothing is opened, so it costs no keystore call. */
    fun reachedByTailnet(): Boolean = runCatching { json.decodeFromString(Stored.serializer(), file.readText()).tailnet }.getOrDefault(false)

    fun save(address: ServerAddress, joined: JoinedDevice) {
        val (iv, sealed) = seal.seal(joined.token, bound(address.host, address.port, address.tailnet, joined.deviceId, hex(joined.pin)))
        write(Stored(address.host, address.port, joined.deviceId, hex(joined.pin), hex(iv), hex(sealed), address.tailnet, joined.node ?: address.node))
    }

    /**
     * Keeps [node] as the tailnet device of the server [deviceId] joined, the token staying sealed as it was. The id is left out of the token's seal (see
     * [bound]): the pin decides who is given the token, and the id only which device is tried, so a changed id can at most send the phone to a device the pin
     * refuses; and a device learned while the keystore fails is still kept.
     */
    fun learnNode(deviceId: String, node: String) {
        synchronized(LOCK) {
            // Forgotten (or never written): nothing to keep it in, and nothing is written back.
            if (!file.exists()) return
            val stored = json.decodeFromString(Stored.serializer(), file.readText())
            // Joined again since: that join's own device stands.
            if (stored.deviceId != deviceId || stored.node == node) return
            write(stored.copy(node = node))
            // Fixed words for logcat, never the id: replaced=no is a first device kept, yes is Find the server again.
            android.util.Log.i("MessageLink", "server device kept replaced=${if (stored.node == null) "no" else "yes"}")
        }
    }

    private fun write(stored: Stored) {
        synchronized(LOCK) {
            val temporary = File(file.parentFile, file.name + ".tmp")
            // On the disk before it replaces the file: a phone switched off now keeps the old file or the new one, never half of one.
            java.io.FileOutputStream(temporary).use { out ->
                out.write(Json.encodeToString(Stored.serializer(), stored).toByteArray())
                out.fd.sync()
            }
            // Replaced in one step, never deleted first: a device learned for a joined server rewrites this file, and a failure between a delete and a rename
            // would leave no file, which reads as not joined.
            java.nio.file.Files.move(temporary.toPath(), file.toPath(), java.nio.file.StandardCopyOption.ATOMIC_MOVE, java.nio.file.StandardCopyOption.REPLACE_EXISTING)
        }
    }

    /**
     * Forgets the server: the phone asks to join again. The server keeps it listed until the server's owner removes it. Under the same lock as [learnNode], so a
     * connection that ends just as the person forgets cannot write the server back. That lock is the process's, not this instance's: the saved server's
     * [learnNode] belongs to the store that opened it, and Forget is most often another's.
     */
    fun forget() {
        synchronized(LOCK) { file.delete() }
    }

    internal companion object {
        val LOCK = Any()
    }
}

/** The token's key in the phone's keystore. */
private object KeystoreSeal : TokenSeal {
    const val ALIAS = "messages.server.token"
    const val TRANSFORMATION = "AES/GCM/NoPadding"

    override fun seal(plain: ByteArray, aad: ByteArray): Pair<ByteArray, ByteArray> {
        val cipher = Cipher.getInstance(TRANSFORMATION).apply {
            init(Cipher.ENCRYPT_MODE, key(create = true))
            updateAAD(aad)
        }
        val sealed = cipher.doFinal(plain)
        return cipher.iv to sealed
    }

    override fun open(iv: ByteArray, sealed: ByteArray, aad: ByteArray): ByteArray {
        val cipher = Cipher.getInstance(TRANSFORMATION).apply {
            init(Cipher.DECRYPT_MODE, key(create = false), GCMParameterSpec(128, iv))
            updateAAD(aad)
        }
        return cipher.doFinal(sealed)
    }

    private fun key(create: Boolean): SecretKey {
        val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (store.getKey(ALIAS, null) as? SecretKey)?.let { return it }
        // Opening never makes a key: one missing for a moment and replaced by a new one would leave the saved token closed for good.
        if (!create) throw java.security.KeyStoreException("The server's key is not in the keystore.")
        return KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore").apply {
            init(
                KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                    .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                    .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                    .setKeySize(256)
                    .build(),
            )
        }.generateKey()
    }
}

// The server's details go with the token as GCM's associated data: a file whose address, id or pin was changed opens nothing, so a token can never be
// presented to a server other than the one it was given by. A server on the tailnet is named as such, so its name is never looked up on the phone's own
// networks instead; one reached directly carries no prefix, so its saved tokens still open.
private fun bound(host: String, port: Int, tailnet: Boolean, deviceId: String, pin: String): ByteArray =
    "messages-server-token-v1|${if (tailnet) "tailnet:" else ""}$host|$port|$deviceId|${pin.lowercase()}".toByteArray()

/**
 * Opens the saved server for the screens, waiting out a keystore that fails for a moment: returns once the server opens ([SavedJoin.Joined]) or nothing is
 * saved ([SavedJoin.None]), and never in between. While the file is there and will not open, [await]'s waiting is told how many tries failed, and the next
 * comes after a growing pause, or at once when [nudge]d (Try again, the app back in front).
 */
class Reopening(
    private val open: () -> SavedJoin,
    private val pause: (tries: Int) -> Long = ::reopenPause,
    private val io: CoroutineDispatcher = Dispatchers.IO,
) {
    private val nudges = Channel<Unit>(Channel.CONFLATED)

    fun nudge() {
        nudges.trySend(Unit)
    }

    /**
     * Every try is made on [io], the first too: on the caller's thread, reading the file and asking the keystore would hold
     * the main thread as the app starts. The screens hold Android's splash until it has answered (InboxStore.ready), so a
     * phone whose keystore answers still opens on its list without a frame of anything else.
     */
    suspend fun await(waiting: (tries: Int, cause: Exception) -> Unit): SavedJoin {
        var tries = 0
        while (true) {
            val saved = withContext(io) { open() }
            if (saved !is SavedJoin.Unopened) return saved
            tries++
            waiting(tries, saved.cause)
            withTimeoutOrNull(pause(tries)) { nudges.receive() }
        }
    }
}

/** 1, 2, 4, 8, 16 and then 30 seconds: the keystore is only asked, nothing leaves the phone. */
fun reopenPause(tries: Int): Long = (1_000L shl (tries - 1).coerceIn(0, 5)).coerceAtMost(30_000L)
