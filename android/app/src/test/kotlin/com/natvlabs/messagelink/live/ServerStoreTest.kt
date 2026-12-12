package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.JoinedDevice
import com.natvlabs.messagelink.protocol.ServerAddress
import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.After
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.nio.file.Files
import java.security.SecureRandom
import javax.crypto.Cipher
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/**
 * The keystore on the JVM: AES-GCM under a key of its own, as the phone's keystore seals the token, which can be made to fail as a keystore can (a
 * [java.security.ProviderException] while it is busy or restarting).
 */
internal class FakeSeal : TokenSeal {
    private val key = SecretKeySpec(ByteArray(32).also { SecureRandom().nextBytes(it) }, "AES")
    @Volatile var failing = false
    var opens = 0

    override fun seal(plain: ByteArray, aad: ByteArray): Pair<ByteArray, ByteArray> {
        if (failing) throw java.security.ProviderException("Keystore operation failed")
        val cipher = Cipher.getInstance("AES/GCM/NoPadding").apply { init(Cipher.ENCRYPT_MODE, key); updateAAD(aad) }
        val sealed = cipher.doFinal(plain)
        return cipher.iv to sealed
    }

    override fun open(iv: ByteArray, sealed: ByteArray, aad: ByteArray): ByteArray {
        opens++
        if (failing) throw java.security.ProviderException("Keystore operation failed")
        return Cipher.getInstance("AES/GCM/NoPadding").apply { init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, iv)); updateAAD(aad) }.doFinal(sealed)
    }
}

/** What the phone keeps about its server (ServerStore), on the PC's JVM: a keystore that fails for a moment is never "not joined". */
class ServerStoreTest {
    private val folder: File = Files.createTempDirectory("messages-server-store").toFile()
    private val file = File(folder, "server.json")
    private val seal = FakeSeal()
    private val store = ServerStore(file, seal)
    private val token = ByteArray(32) { it.toByte() }
    private val pin = ByteArray(32) { (it * 3).toByte() }
    private val there = ServerAddress("messages-server", ServerAddress.DEFAULT_PORT, tailnet = true)

    @After
    fun clean() {
        folder.deleteRecursively()
    }

    @Test
    fun nothingSavedIsNotJoined() {
        assertSame(SavedJoin.None, store.open())
        assertNull(store.read())
    }

    @Test
    fun theServerOpensWithItsDevice() {
        store.save(there, JoinedDevice("phone-1", token, pin, node = "nS3rver1CNTRL"))
        val server = (store.open() as SavedJoin.Joined).server
        assertEquals(there.copy(node = "nS3rver1CNTRL"), server.address)
        assertEquals("phone-1", server.deviceId)
        assertArrayEquals(token, server.token)
        assertArrayEquals(pin, server.pin)
    }

    /** Taken as not joined, a keystore that fails for a moment would have the phone ask to join again and leave its device on the server, orphaned. */
    @Test
    fun aKeystoreThatFailsForAMomentIsStillJoined() {
        store.save(there, JoinedDevice("phone-1", token, pin, node = "nS3rver1CNTRL"))
        seal.failing = true
        val unopened = store.open()
        assertTrue("$unopened", unopened is SavedJoin.Unopened)
        assertTrue((unopened as SavedJoin.Unopened).cause is java.security.ProviderException)
        // A notification's reply simply does without; it is never a reason to ask to join.
        assertNull(store.read())
        assertTrue("the file must stay", file.exists())
        seal.failing = false
        assertArrayEquals(token, (store.open() as SavedJoin.Joined).server.token)
    }

    /** A file that will never open (its key gone, or written over) is still a join: only the person's Forget leaves it. */
    @Test
    fun aFileThatWillNotOpenWaitsForForget() {
        store.save(there, JoinedDevice("phone-1", token, pin))
        val other = ServerStore(file, FakeSeal())
        assertTrue(other.open() is SavedJoin.Unopened)
        file.writeText("{ half a file")
        assertTrue(store.open() is SavedJoin.Unopened)
        store.forget()
        assertSame(SavedJoin.None, store.open())
    }

    /** A server saved without its device opens without one, and keeps the one learned, the token sealed as it was. */
    @Test
    fun aJoinFromBeforeKeepsTheDeviceLearned() {
        store.save(there, JoinedDevice("phone-1", token, pin))
        val before = file.readText()
        assertTrue(before, !before.contains("node"))
        val server = (store.open() as SavedJoin.Joined).server
        assertNull(server.address.node)
        store.learnNode("phone-1", "nS3rver1CNTRL")
        val after = (store.open() as SavedJoin.Joined).server
        assertEquals("nS3rver1CNTRL", after.address.node)
        assertArrayEquals(token, after.token)
        // Learned for another join (the phone joined again since): that join's own device stands.
        store.learnNode("phone-0", "nOldCNTRL")
        assertEquals("nS3rver1CNTRL", (store.open() as SavedJoin.Joined).server.address.node)
        // Learned while the keystore fails: still kept, since the token is not opened to write it.
        seal.failing = true
        store.learnNode("phone-1", "nN3wCNTRL")
        seal.failing = false
        assertEquals("nN3wCNTRL", (store.open() as SavedJoin.Joined).server.address.node)
        // A connection that ends just after the person forgot the server never writes it back.
        store.forget()
        store.learnNode("phone-1", "nS3rver1CNTRL")
        assertTrue(!file.exists())
        assertSame(SavedJoin.None, store.open())
    }

    /** Files in the earlier shapes (no tailnet, no device; tailnet, no device) still open, their tokens sealed as they were. */
    @Test
    fun filesFromBeforeOpen() {
        for (address in listOf(ServerAddress("server.lan", 8787), there)) {
            store.save(address, JoinedDevice("phone-1", token, pin))
            val saved = kotlinx.serialization.json.Json.parseToJsonElement(file.readText()).jsonObject
            fun field(name: String) = saved.getValue(name).jsonPrimitive.content
            // Written out by hand, with only the fields those versions wrote.
            val tailnet = if (address.tailnet) ",\"tailnet\":true" else ""
            file.writeText("{\"host\":\"${field("host")}\",\"port\":${field("port")},\"deviceId\":\"phone-1\",\"pin\":\"${field("pin")}\"," +
                "\"iv\":\"${field("iv")}\",\"sealed\":\"${field("sealed")}\"$tailnet}")
            val server = (store.open() as SavedJoin.Joined).server
            assertEquals(address, server.address)
            assertNull(server.address.node)
            assertArrayEquals(token, server.token)
        }
    }

    @Test
    fun reopeningWaitsUntilTheServerOpens() = runBlocking {
        store.save(there, JoinedDevice("phone-1", token, pin, node = "nS3rver1CNTRL"))
        seal.failing = true
        val waited = mutableListOf<Int>()
        val reopening = Reopening(store::open, pause = { 20L })
        val result = async { reopening.await { tries, _ -> waited.add(tries); if (tries == 3) seal.failing = false } }
        val saved = withTimeout(5_000) { result.await() }
        assertTrue("$saved", saved is SavedJoin.Joined)
        assertEquals(listOf(1, 2, 3), waited)
        assertEquals(4, seal.opens)
    }

    @Test
    fun reopeningEndsAtNothingSavedWithoutWaiting() = runBlocking {
        var waited = false
        assertSame(SavedJoin.None, Reopening(store::open).await { _, _ -> waited = true })
        assertTrue(!waited)
        // Forgotten while it waited: nothing saved, so the first screen.
        store.save(there, JoinedDevice("phone-1", token, pin))
        seal.failing = true
        val reopening = Reopening(store::open, pause = { 20L })
        assertSame(SavedJoin.None, withTimeout(5_000) { reopening.await { _, _ -> store.forget() } })
    }

    @Test
    fun tryAgainDoesNotWaitOutThePause() = runBlocking {
        store.save(there, JoinedDevice("phone-1", token, pin))
        seal.failing = true
        val reopening = Reopening(store::open, pause = { 60_000L })
        val result = async { reopening.await { _, _ -> } }
        delay(100)
        seal.failing = false
        reopening.nudge()
        assertTrue(withTimeout(5_000) { result.await() } is SavedJoin.Joined)
    }

    // The saved server learns its device through the store that opened it, and Forget goes through another: one lock for both, so a device learned
    // just as the person forgets is written before the file goes, never after it.
    @Test
    fun forgetWaitsForAnotherStoresWrite() {
        store.save(there, JoinedDevice("phone-1", token, pin))
        val forgot = java.util.concurrent.CountDownLatch(1)
        synchronized(ServerStore.LOCK) {
            Thread { ServerStore(file, seal).forget(); forgot.countDown() }.start()
            org.junit.Assert.assertFalse(forgot.await(200, java.util.concurrent.TimeUnit.MILLISECONDS))
            store.learnNode("phone-1", "nS3rver2CNTRL")
        }
        assertTrue(forgot.await(5, java.util.concurrent.TimeUnit.SECONDS))
        org.junit.Assert.assertFalse(file.exists())
    }

    @Test
    fun theWaitGrowsToHalfAMinute() {
        assertEquals(listOf(1_000L, 2_000L, 4_000L, 8_000L, 16_000L, 30_000L, 30_000L), (1..7).map { reopenPause(it) })
    }
}
