package com.wrenchware.messages.protocol

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** The server's "Add a phone" code as the phone reads it (JoinLink), over made-up values. */
class JoinLinkTest {
    private val fingerprint = "ab".repeat(32)
    private val base = "https://wrenchware.github.io/message-link/join"

    private fun link(fragment: String) = JoinLink.parse("$base#$fragment")

    private fun read(fragment: String): JoinLink {
        val parsed = link(fragment)
        assertTrue("not read: $parsed", parsed is JoinLink.Parsed.Link)
        return (parsed as JoinLink.Parsed.Link).link
    }

    @Test
    fun readsEveryPart() {
        val joined = read("v=1&n=messages-server&a=192.168.1.20%3A8787&f=$fingerprint&c=ABCDE-FGHJK&u=owner%2Btest%40example.com")
        assertEquals("messages-server", joined.tailnetName)
        assertEquals(ServerAddress("192.168.1.20", 8787), joined.address)
        assertArrayEquals(ByteArray(32) { 0xab.toByte() }, joined.pin)
        assertEquals("ABCDE-FGHJK", joined.code)
        // A '+' in a login stays one, encoded or not.
        assertEquals("owner+test@example.com", joined.tailscaleUser)
        assertEquals("owner+test@example.com", read("v=1&n=messages-server&f=$fingerprint&c=ABCDE-FGHJK&u=owner+test@example.com").tailscaleUser)
    }

    @Test
    fun takesEitherPlaceAlone() {
        val tailnetOnly = read("v=1&n=messages-server-1&f=$fingerprint&c=ABCDEFGHJK")
        assertNull(tailnetOnly.address)
        assertNull(tailnetOnly.tailscaleUser)
        assertEquals("ABCDE-FGHJK", tailnetOnly.code)
        val addressOnly = read("v=1&a=server.lan&f=${fingerprint.uppercase()}&c=abcde-fghjk")
        assertNull(addressOnly.tailnetName)
        assertEquals(ServerAddress("server.lan", ServerAddress.DEFAULT_PORT), addressOnly.address)
        assertEquals("ABCDE-FGHJK", addressOnly.code)
    }

    @Test
    fun keepsTailnetAndHomePortsIndependent() {
        val custom = read("v=2&n=messages-server&a=server.lan%3A9443&p=9876&f=$fingerprint&c=ABCDE-FGHJK")
        assertEquals(ServerAddress("messages-server", 9876, tailnet = true), custom.tailnetAddress)
        assertEquals(ServerAddress("server.lan", 9443), custom.address)
        assertEquals(ServerAddress.DEFAULT_PORT, read("v=1&n=messages-server&f=$fingerprint&c=ABCDE-FGHJK").tailnetPort)
        for (port in listOf("", "0", "65536", "-1", "abc", "+9876")) {
            assertEquals(JoinLink.Parsed.Damaged, link("v=2&n=server&p=$port&f=$fingerprint&c=ABCDE-FGHJK"))
        }
        assertEquals(JoinLink.Parsed.Damaged, link("v=2&n=server&f=$fingerprint&c=ABCDE-FGHJK"))
    }

    @Test
    fun leavesUnknownKeysAndTakesTheFirstOfTwo() {
        val joined = read("x=later&v=1&n=first&n=second&a=&f=$fingerprint&c=ABCDE-FGHJK&u=&extra")
        assertEquals("first", joined.tailnetName)
        assertNull(joined.address)
        assertNull(joined.tailscaleUser)
        // A slash after the path, and the address in capitals, are the same link.
        assertTrue(JoinLink.parse("HTTPS://Wrenchware.GitHub.io/message-link/join/#v=1&n=a&f=$fingerprint&c=ABCDE-FGHJK") is JoinLink.Parsed.Link)
    }

    @Test
    fun asksForAnUpdateForAnotherVersion() {
        assertEquals(JoinLink.Parsed.TooNew, link("v=3&n=messages-server&f=$fingerprint&c=ABCDE-FGHJK"))
        assertEquals(JoinLink.Parsed.TooNew, link("v=1.1&something=new"))
    }

    @Test
    fun refusesWhatIsMissingOrDamaged() {
        val damaged = listOf(
            "n=messages-server&f=$fingerprint&c=ABCDE-FGHJK",              // no version
            "v=1&f=$fingerprint&c=ABCDE-FGHJK",                            // neither place
            "v=1&n=messages-server&c=ABCDE-FGHJK",                         // no fingerprint
            "v=1&n=messages-server&f=${fingerprint.dropLast(2)}&c=ABCDE-FGHJK",
            "v=1&n=messages-server&f=${fingerprint.dropLast(1)}g&c=ABCDE-FGHJK",
            "v=1&n=messages-server&f=$fingerprint",                        // no code
            "v=1&n=messages-server&f=$fingerprint&c=ABCDE-FGHJ",           // short code
            "v=1&n=messages-server&f=$fingerprint&c=ABCDE-FGHJ0",          // 0 is not in the alphabet
            "v=1&n=messages%20server&f=$fingerprint&c=ABCDE-FGHJK",        // not a machine name
            "v=1&a=no%20such%20address&f=$fingerprint&c=ABCDE-FGHJK",
            "v=1&n=messages-server&f=$fingerprint&c=ABCDE-FGHJK&u=%E2%28", // not UTF-8
            "v=1&n=messages-server&f=$fingerprint&c=ABCDE-FGHJK&u=%4",
        )
        for (fragment in damaged) assertEquals(fragment, JoinLink.Parsed.Damaged, link(fragment))
        assertEquals(JoinLink.Parsed.Damaged, JoinLink.parse(base))
    }

    @Test
    fun turnsAwayOtherLinks() {
        val others = listOf(
            null, "", "hello", "ABCDE-FGHJK",
            "http://wrenchware.github.io/message-link/join#v=1&n=a&f=$fingerprint&c=ABCDE-FGHJK",
            "https://example.com/message-link/join#v=1&n=a&f=$fingerprint&c=ABCDE-FGHJK",
            "https://wrenchware.github.io/message-link/joined#v=1&n=a&f=$fingerprint&c=ABCDE-FGHJK",
            "https://wrenchware.github.io/message-link/#v=1&n=a&f=$fingerprint&c=ABCDE-FGHJK",
            "https://wrenchware.github.io.example.com/message-link/join#v=1",
        )
        for (text in others) assertEquals(text, JoinLink.Parsed.NotOurs, JoinLink.parse(text))
    }

    @Test
    fun writesPairingCodesOneWay() {
        assertEquals("ABCDE-FGHJK", JoinLink.pairingCode(" abcde fghjk "))
        assertNull(JoinLink.pairingCode("ABCDE-FGHJKL"))
        assertNull(JoinLink.pairingCode(null))
    }
}
