package com.natvlabs.messagelink.tailnet

import com.natvlabs.messagelink.protocol.TailnetUnavailable
import com.natvlabs.messagelink.protocol.TailnetUnavailable.Reason
import com.natvlabs.messagelink.protocol.isNodeId
import kotlinx.serialization.json.Json
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** Runs on the PC's JVM; nothing here loads the node. */
class PhoneTailnetTest {
    @Test
    fun keepsTheChosenNameAcrossRestarts() {
        for (old in listOf(false, true)) {
            val dir = java.nio.file.Files.createTempDirectory("node-name-test").toFile()
            try {
                if (old) java.io.File(dir, "tailscaled.state").writeText("untouched")
                val expected = if (old) "messages-phone" else "messagelink-phone"
                assertEquals(expected, PhoneTailnet.chosenNodeName(dir, "phone"))
                java.io.File(dir, "tailscaled.state").writeText("untouched")
                assertEquals(expected, PhoneTailnet.chosenNodeName(dir, "a different phone name"))
                assertEquals("untouched", java.io.File(dir, "tailscaled.state").readText())
            } finally { dir.deleteRecursively() }
        }
    }

    @Test
    fun namesThePhoneForTheTailnet() {
        assertEquals("messagelink-daves-galaxy-s26", PhoneTailnet.nodeName("Dave's Galaxy S26"))
        assertEquals("messagelink-sm-s948u1", PhoneTailnet.nodeName("SM-S948U1"))
        assertEquals("messagelink-phone", PhoneTailnet.nodeName("  ***  "))
        val long = PhoneTailnet.nodeName("a".repeat(40) + " " + "b".repeat(40))
        assertTrue(long, long.length <= 63 && long.startsWith("messagelink-a") && !long.endsWith("-"))
    }

    private fun refused(found: PhoneTailnet.Device?, node: String?): Reason? =
        try { PhoneTailnet.reach(found, node); null } catch (e: TailnetUnavailable) { e.reason }

    /** What the node found decides what is connected to: with a kept device, that device and never another that answers to the name. */
    @Test
    fun reachesOnlyTheKeptDevice() {
        val server = PhoneTailnet.Device("messages-server", "100.64.0.9", online = true, id = "nS3rver1CNTRL")
        assertEquals(server, PhoneTailnet.reach(server, "nS3rver1CNTRL"))
        // No device kept yet (asking to join, or a join saved without one): the device called by the name, whose id the
        // connection then names.
        assertEquals(server, PhoneTailnet.reach(server, null))
        assertEquals(Reason.NoDevice, refused(null, "nS3rver1CNTRL"))
        assertEquals(Reason.NoDevice, refused(null, null))
        // The node's own answer that another device holds the name.
        assertEquals(Reason.OtherDevice, refused(PhoneTailnet.Device(other = true), "nS3rver1CNTRL"))
        // A device whose id is not the kept one, however it came.
        assertEquals(Reason.OtherDevice, refused(server.copy(id = "nN3wCNTRL"), "nS3rver1CNTRL"))
        assertEquals(Reason.OtherDevice, refused(server.copy(id = null), "nS3rver1CNTRL"))
    }

    /** tailnet.go's found, as Find and FindNode write it. */
    @Test
    fun readsTheNodesAnswers() {
        val json = Json { ignoreUnknownKeys = true }
        val found = json.decodeFromString(PhoneTailnet.Device.serializer(), """{"name":"messages-server","address":"100.64.0.9","online":true,"id":"nS3rver1CNTRL"}""")
        assertEquals(PhoneTailnet.Device("messages-server", "100.64.0.9", true, "nS3rver1CNTRL"), found)
        val other = json.decodeFromString(PhoneTailnet.Device.serializer(), """{"online":false,"other":true}""")
        assertTrue(other.other)
        assertEquals(Reason.OtherDevice, refused(other, "nS3rver1CNTRL"))
    }

    @Test
    fun takesOnlyIdsTheDoorTakes() {
        assertTrue(isNodeId("nS3rver1CNTRL"))
        assertTrue(isNodeId("12345"))
        for (bad in listOf(null, "", "n/1", "n:1", "n 1", "n@1", "a".repeat(65))) assertFalse("$bad", isNodeId(bad))
    }
}
