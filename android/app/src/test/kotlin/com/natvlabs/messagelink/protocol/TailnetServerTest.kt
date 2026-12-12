package com.natvlabs.messagelink.protocol

import com.natvlabs.messagelink.live.FakeSeal
import com.natvlabs.messagelink.live.SavedJoin
import com.natvlabs.messagelink.live.SavedServer
import com.natvlabs.messagelink.live.ServerStore
import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import java.io.File
import java.nio.file.Files

/**
 * A server on the tailnet, on the PC's JVM: every socket goes to the node's door on 127.0.0.1 with the run's secret and the server's name, and TLS, the
 * pin and the token run inside it as they do directly. The server is a device: its stable node id is kept at join (or learned on the first connection of a
 * join saved without it), and from then on only that device is connected to, whatever else answers to the name. [FakeTailnet] is the tailnet of the
 * server's owner, with the sample server as the server's device.
 */
class TailnetServerTest {
    private lateinit var server: SampleServerProcess
    private val tailnet = FakeTailnet()
    private val there = ServerAddress("messages-server", ServerAddress.DEFAULT_PORT, tailnet = true)

    @Before
    fun start() {
        server = SampleServerProcess()
        tailnet.devices.add(FakeTailnet.Device("messages-server", SERVER, server.port))
        Tailnet.door = tailnet.phone
    }

    @After
    fun stop() {
        Tailnet.door = null
        tailnet.close()
        if (::server.isInitialized) server.close()
    }

    private fun reason(failure: Throwable?) = generateSequence(failure) { it.cause }.filterIsInstance<TailnetUnavailable>().firstOrNull()?.reason

    private suspend fun SavedServer.listsChats() {
        val connection = connect("0.1-test")
        try {
            assertEquals(19, connection.call(Methods.ChatsList, paramsOf(ChatsListParams()), Page.serializer(ChatSummary.serializer())).items.size)
        } finally {
            connection.close()
        }
    }

    @Test
    fun joinsAndConnectsToTheServersDevice() = runBlocking {
        val joined = server.join(there)
        // The device that answered the join (the server whose code the person matched) is kept with it.
        assertEquals(SERVER, joined.node)
        val connection = Connection.open(there.copy(node = joined.node), joined.pin, Admission.Token(joined.token), "0.1-test")
        try {
            assertEquals(SERVER, connection.node)
            assertEquals(19, connection.call(Methods.ChatsList, paramsOf(ChatsListParams()), Page.serializer(ChatSummary.serializer())).items.size)
        } finally {
            connection.close()
        }
        // The join's socket, then the token's: each named the server's device, and the phone's own DNS was never asked for a name only the tailnet knows.
        assertEquals(listOf("messages-server/$SERVER:8787", "messages-server/$SERVER:8787"), tailnet.door.asked.toList())
        // A device the tailnet does not have: the phone hears why.
        val failure = runCatching { Connection.open(ServerAddress("elsewhere", 8787, tailnet = true), joined.pin, Admission.Token(joined.token), "0.1-test") }.exceptionOrNull()
        assertTrue("$failure", failure is OpenFailure.Unreachable)
        assertEquals(TailnetUnavailable.Reason.NoDevice, reason(failure))
        // With no node at all, a tailnet address is unreachable rather than looked up elsewhere.
        Tailnet.door = null
        val none = runCatching { Connection.open(there, joined.pin, Admission.Token(joined.token), "0.1-test") }.exceptionOrNull()
        assertEquals(TailnetUnavailable.Reason.Off, (none?.cause as? TailnetUnavailable)?.reason)
    }

    /** Another device answering to the name is refused before anything reaches it, even one that would have taken the connection. */
    @Test
    fun aDifferentDeviceOnTheNameIsRefused() = runBlocking {
        val joined = server.join(there)
        val saved = SavedServer(there.copy(node = SERVER), joined.deviceId, joined.pin, joined.token)
        // The server's device leaves, and another takes its name: here the same sample server behind it, so only the id can tell.
        tailnet.devices.clear()
        tailnet.devices.add(FakeTailnet.Device("messages-server", IMPOSTOR, server.port))
        val asked = tailnet.door.asked.size
        val failure = runCatching { saved.connect("0.1-test") }.exceptionOrNull()
        assertTrue("$failure", failure is OpenFailure.Unreachable)
        assertEquals(TailnetUnavailable.Reason.OtherDevice, reason(failure))
        assertEquals("nothing was asked of the door", asked, tailnet.door.asked.size)
        assertEquals(SERVER, saved.address.node)

        // A node that did not look before handing over the door: the door itself refuses the kept id on another device.
        Tailnet.door = object : TailnetDoor {
            override suspend fun open(name: String, node: String?) = DoorKey(tailnet.door.port, tailnet.door.secret.copyOf(), node)
            override suspend fun locate(name: String, avoid: String?) = throw TailnetUnavailable(TailnetUnavailable.Reason.NoDevice)
        }
        val atTheDoor = runCatching { saved.connect("0.1-test") }.exceptionOrNull()
        assertEquals(TailnetUnavailable.Reason.OtherDevice, reason(atTheDoor))
        assertEquals("messages-server/$SERVER:8787", tailnet.door.asked.last())

        // And one that answered with another device: the connection does not take it, and never reaches the door.
        Tailnet.door = object : TailnetDoor {
            override suspend fun open(name: String, node: String?) = DoorKey(tailnet.door.port, tailnet.door.secret.copyOf(), IMPOSTOR)
            override suspend fun locate(name: String, avoid: String?) = throw TailnetUnavailable(TailnetUnavailable.Reason.NoDevice)
        }
        val before = tailnet.door.asked.size
        val swapped = runCatching { saved.connect("0.1-test") }.exceptionOrNull()
        assertEquals(TailnetUnavailable.Reason.OtherDevice, reason(swapped))
        assertEquals("nothing was asked of the door", before, tailnet.door.asked.size)
    }

    /** Trust on first use rests on the pin: a first connection that meets another certificate keeps nothing, and sends no token. */
    @Test
    fun theFirstConnectionKeepsNothingFromAnotherServer() = runBlocking {
        val joined = server.join(there)
        var kept: String? = null
        val saved = SavedServer(there, joined.deviceId, joined.pin, joined.token) { kept = it }
        SampleServerProcess().use { other ->
            tailnet.devices.clear()
            tailnet.devices.add(FakeTailnet.Device("messages-server", IMPOSTOR, other.port))
            val failure = runCatching { saved.connect("0.1-test") }.exceptionOrNull()
            assertTrue("$failure", failure is OpenFailure.WrongCertificate)
            assertEquals("messages-server/$IMPOSTOR:8787", tailnet.door.asked.last())
            assertNull(saved.address.node)
            assertNull(kept)
        }
        // The server itself, next: that one is kept.
        tailnet.devices.clear()
        tailnet.devices.add(FakeTailnet.Device("messages-server", SERVER, server.port))
        saved.listsChats()
        assertEquals(SERVER, kept)
    }

    /** A join saved without the server's device: its first connection keeps the device it reached (the pin was checked), and from then on only that device. */
    @Test
    fun theFirstConnectionKeepsTheDevice() = runBlocking {
        val joined = server.join(there)
        val folder = Files.createTempDirectory("messages-server-store").toFile()
        try {
            val store = ServerStore(File(folder, "server.json"), FakeSeal())
            store.save(there, JoinedDevice(joined.deviceId, joined.token, joined.pin))
            val saved = (store.open() as SavedJoin.Joined).server
            assertNull(saved.address.node)
            saved.listsChats()
            assertEquals(SERVER, saved.address.node)
            assertEquals("messages-server/$SERVER:8787", tailnet.door.asked.last())
            // Kept for the next run too.
            assertEquals(SERVER, (store.open() as SavedJoin.Joined).server.address.node)
            // Then another device takes the name: refused, by this run and the next.
            tailnet.devices.clear()
            tailnet.devices.add(FakeTailnet.Device("messages-server", IMPOSTOR, server.port))
            assertEquals(TailnetUnavailable.Reason.OtherDevice, reason(runCatching { saved.connect("0.1-test") }.exceptionOrNull()))
            val next = (store.open() as SavedJoin.Joined).server
            assertEquals(TailnetUnavailable.Reason.OtherDevice, reason(runCatching { next.connect("0.1-test") }.exceptionOrNull()))
        } finally {
            folder.deleteRecursively()
        }
    }

    /**
     * The server's Tailscale state reset: a new device, the old one offline and keeping its name. The phone refuses the new one by itself; Find the server
     * again keeps it only once it answers with the pinned certificate, and never one that does not.
     */
    @Test
    fun findTheServerAgainKeepsOnlyTheServer() = runBlocking {
        val joined = server.join(there)
        var kept: String? = null
        val saved = SavedServer(there.copy(node = SERVER), joined.deviceId, joined.pin, joined.token) { kept = it }
        // The kept device answering: Same, and nothing kept anew.
        assertSame(SavedServer.FoundAgain.Same, saved.findAgain("0.1-test"))
        assertNull(kept)

        // Another server (its own certificate) takes the name while the server's device is offline: not the server, and nothing changed. TLS ended
        // before the token could be sent (PinnedTrust).
        SampleServerProcess().use { other ->
            tailnet.devices.clear()
            tailnet.devices.add(FakeTailnet.Device("messages-server", SERVER, deadPort(), online = false))
            tailnet.devices.add(FakeTailnet.Device("messages-server", IMPOSTOR, other.port))
            assertEquals(TailnetUnavailable.Reason.NoConnection, reason(runCatching { saved.connect("0.1-test") }.exceptionOrNull()))
            assertSame(SavedServer.FoundAgain.NotYourServer, saved.findAgain("0.1-test"))
            assertEquals("messages-server/$IMPOSTOR:8787", tailnet.door.asked.last())
            assertEquals(SERVER, saved.address.node)
            assertNull(kept)
        }

        // The server back as a new device beside its old, offline one: found, and kept from now on.
        tailnet.devices.clear()
        tailnet.devices.add(FakeTailnet.Device("messages-server", SERVER, deadPort(), online = false))
        tailnet.devices.add(FakeTailnet.Device("messages-server", RENEWED, server.port))
        assertEquals(TailnetUnavailable.Reason.NoConnection, reason(runCatching { saved.connect("0.1-test") }.exceptionOrNull()))
        assertSame(SavedServer.FoundAgain.Found, saved.findAgain("0.1-test"))
        assertEquals(RENEWED, kept)
        assertEquals(RENEWED, saved.address.node)
        saved.listsChats()
        assertEquals("messages-server/$RENEWED:8787", tailnet.door.asked.last())

        // Nothing on the name at all: said, nothing changed.
        tailnet.devices.clear()
        val gone = saved.findAgain("0.1-test")
        assertTrue("$gone", gone is SavedServer.FoundAgain.Failed && reason(gone.reason) == TailnetUnavailable.Reason.NoDevice)
        assertEquals(RENEWED, saved.address.node)
        // Every outcome has words for the person.
        for (outcome in listOf(SavedServer.FoundAgain.Found, SavedServer.FoundAgain.Same, SavedServer.FoundAgain.NotYourServer, gone)) {
            assertTrue(outcome.words("messages-server").isNotBlank())
        }
    }

    private fun deadPort(): Int = java.net.ServerSocket(0).use { it.localPort }

    private companion object {
        const val SERVER = "nS3rver1CNTRL"
        const val IMPOSTOR = "nImp0sterCNTRL"
        const val RENEWED = "nRen3wedCNTRL"
    }
}
