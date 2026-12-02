package com.wrenchware.messages.protocol

import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Assume.assumeTrue
import org.junit.Before
import org.junit.Test
import java.io.File
import java.nio.file.Files
import java.util.Collections
import java.util.concurrent.TimeUnit

/**
 * Joining with a server's code (CodePairing) against the sample-data server, run by android/Test-Protocol.ps1: a server with no device prints a pairing
 * code and its fingerprint, which is what the "Add a phone" QR code carries.
 */
class CodePairingTest {
    private var server: Process? = null
    private val lines: MutableList<String> = Collections.synchronizedList(mutableListOf())
    private lateinit var folder: File
    private var port = 0

    @Before
    fun start() {
        val path = System.getenv("MESSAGES_SAMPLE_SERVER")
        assumeTrue("MESSAGES_SAMPLE_SERVER names no sample server; run android/Test-Protocol.ps1", path != null && File(path).exists())
        folder = Files.createTempDirectory("messages-sample-pairing").toFile()
        val process = ProcessBuilder(path, "--data", folder.absolutePath, "--port", "0").redirectErrorStream(true).start()
        server = process
        Thread { process.inputStream.bufferedReader().forEachLine { lines.add(it) } }.apply { isDaemon = true }.start()
        val clock = System.nanoTime()
        while (port == 0 || code() == null || fingerprint() == null) {
            lines.toList().firstNotNullOfOrNull { Regex("wss://127\\.0\\.0\\.1:(\\d+)").find(it)?.groupValues?.get(1)?.toInt() }?.let { port = it }
            check(System.nanoTime() - clock < TimeUnit.SECONDS.toNanos(30)) { "The sample server did not start: ${lines.joinToString("\n")}" }
            Thread.sleep(20)
        }
    }

    @After
    fun stop() {
        server?.destroy()
        server?.waitFor(5, TimeUnit.SECONDS)
        if (::folder.isInitialized) folder.deleteRecursively()
    }

    private fun code() = lines.toList().firstNotNullOfOrNull { Regex("pairing code=([A-Z0-9]{5}-[A-Z0-9]{5})").find(it)?.groupValues?.get(1) }
    private fun fingerprint() = lines.toList().firstNotNullOfOrNull { Regex("fingerprint ([0-9a-fA-F]{64})").find(it)?.groupValues?.get(1) }

    private val address get() = ServerAddress("127.0.0.1", port)

    @Test
    fun pairsWithTheCodeAndThePinnedCertificate() = runBlocking {
        // The link as the server's page would write it, read back as the phone reads a scanned one.
        val parsed = JoinLink.parse("https://wrenchware.github.io/message-link/join#v=1&a=127.0.0.1%3A$port&f=${fingerprint()}&c=${code()!!.lowercase()}")
        val link = (parsed as JoinLink.Parsed.Link).link

        // Another certificate pinned: refused in the handshake, before the code is sent, so it is not spent.
        try {
            CodePairing.pair(link.address!!, ByteArray(32) { 7 }, link.code, "Pixel 10", "0.1-test") { fail("kept a device for the wrong server") }
            fail("paired with a server whose certificate was not the pinned one")
        } catch (e: OpenFailure.WrongCertificate) { }

        var kept: JoinedDevice? = null
        val joined = CodePairing.pair(link.address!!, link.pin, link.code, "Pixel 10", "0.1-test") { kept = it }
        assertNotNull(kept)
        assertEquals(Tokens.LENGTH, joined.token.size)
        assertTrue(joined.pin.contentEquals(link.pin))
        val connection = Connection.open(address, joined.pin, Admission.Token(joined.token), "0.1-test")
        try { assertEquals(PROTOCOL, connection.version) } finally { connection.close() }

        // Used once, the code is gone (after the server's second between codes, so the try is looked at rather than paced).
        delay(1_100)
        try {
            CodePairing.pair(link.address!!, link.pin, link.code, "Pixel 11", "0.1-test") { fail("kept a second device for a used code") }
            fail("a used code paired again")
        } catch (e: PairFailure.CodeRefused) { }
    }
}
