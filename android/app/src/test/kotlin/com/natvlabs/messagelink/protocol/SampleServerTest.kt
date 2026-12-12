package com.natvlabs.messagelink.protocol

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.filterIsInstance
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.After
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Before
import org.junit.Test
import java.io.File
import java.nio.file.Files
import java.util.Collections
import java.util.concurrent.TimeUnit

/**
 * The phone's protocol client against the sample-data server (tools/MessageLink.SampleServer), run on the PC's JVM by android/Test-Protocol.ps1, which
 * builds the server and names it in MESSAGES_SAMPLE_SERVER. Each test starts its own server in a temporary folder and reads the codes it says.
 */
class SampleServerTest {
    private var server: Process? = null
    private val lines: MutableList<String> = Collections.synchronizedList(mutableListOf())
    private lateinit var folder: File
    private var port = 0

    @Before
    fun start() {
        val path = System.getenv("MESSAGES_SAMPLE_SERVER")
        assumeTrue("MESSAGES_SAMPLE_SERVER names no sample server; run android/Test-Protocol.ps1", path != null && File(path).exists())
        folder = Files.createTempDirectory("messages-sample-kotlin").toFile()
        val process = ProcessBuilder(path, "--data", folder.absolutePath, "--port", "0").redirectErrorStream(true).start()
        server = process
        Thread {
            process.inputStream.bufferedReader().forEachLine { line -> lines.add(line) }
        }.apply { isDaemon = true }.start()
        val clock = System.nanoTime()
        while (port == 0) {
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

    private val address get() = ServerAddress("127.0.0.1", port)

    private suspend fun join(name: String = "Pixel 10", at: ServerAddress = address): JoinedDevice {
        var shown: String? = null
        val joined = NetworkJoin.join(at, name, "0.1-test", { shown = it }, finishCode = { again ->
            check(!again) { "the finish code the sample said did not match" }
            withTimeout(5000) {
                while (true) {
                    lines.toList().firstNotNullOfOrNull { Regex("finish code ([A-Z0-9]{3}-[A-Z0-9]{3})").find(it)?.groupValues?.get(1) }?.let { return@withTimeout it }
                    delay(10)
                }
                @Suppress("UNREACHABLE_CODE") null
            }
        }, keep = {})
        assertNotNull(shown)
        assertTrue("the sample did not say the code the phone showed", lines.toList().any { it.contains("\"$name\"") && it.contains(shown!!) })
        return joined
    }

    @Test
    fun syncUsesRevisionsAndReconcilesEventRows() = runBlocking {
        val joined = join()
        val connection = Connection.open(address, joined.pin, Admission.Token(joined.token), "0.1-test")
        try {
            suspend fun sync(p: ChatsSyncParams) = connection.call(Methods.ChatsSync, paramsOf(p), ChatsSyncResult.serializer())
            val first = sync(ChatsSyncParams())
            assertTrue(first.reset)
            assertEquals(19, first.items.size)
            assertNotNull(first.revision)
            val same = sync(ChatsSyncParams(first.revision))
            assertTrue(!same.reset && same.items.isEmpty() && same.removed.isEmpty())
            assertEquals(first.revision, same.revision)
            val recheck = sync(ChatsSyncParams(first.revision, recheck = listOf("google-direct:dad", "transient")))
            assertEquals(listOf("google-direct:dad"), recheck.items.map { it.id })
            assertEquals(listOf("transient"), recheck.removed)
            assertTrue(sync(ChatsSyncParams("expired-revision")).reset)
            assertTrue(sync(ChatsSyncParams(first.revision, "expired-page")).restart)
        } finally { connection.close() }
    }

    @Test
    fun joinsAndReadsTheInbox() = runBlocking {
        val joined = join()
        assertEquals(Tokens.LENGTH, joined.token.size)
        val connection = Connection.open(address, joined.pin, Admission.Token(joined.token), "0.1-test")
        try {
            assertEquals(PROTOCOL, connection.version)
            val accounts = connection.call(Methods.AccountsList, null, ListSerializer(ChatAccount.serializer()))
            assertEquals(listOf("Google Messages"), accounts.map { it.network })
            val page = connection.call(Methods.ChatsList, paramsOf(ChatsListParams()), Page.serializer(ChatSummary.serializer()))
            assertEquals(19, page.items.size)
            val becca = page.items.single { it.id == "google-direct:becca" }
            assertEquals("RCS", becca.expectedTransport)
            assertEquals(2, becca.unreadCount)
            assertTrue(becca.preview!!.timestamp.isAfter(java.time.Instant.now().minusSeconds(600)))
            // Tommy's long history, three pages back to its start.
            var cursor: String? = null
            val seen = mutableListOf<ChatMessage>()
            do {
                val messages = connection.call(Methods.MessagesPage, paramsOf(MessagesPageParams("messenger:tommy", cursor)), Page.serializer(ChatMessage.serializer()))
                seen.addAll(0, messages.items)
                cursor = messages.oldestCursor
            } while (messages.hasMore)
            assertEquals(123, seen.map { it.id }.distinct().size)
            // A photograph, a chunk at a time: the photo's own JPEG.
            val photo = connection.call(Methods.MessagesPage, paramsOf(MessagesPageParams("google-direct:becca")), Page.serializer(ChatMessage.serializer()))
                .items.flatMap { it.attachments }.first { it.type == "img" }
            val chunk = connection.call(Methods.MediaRead, paramsOf(MediaReadParams(photo, 0, 1 shl 20, inline = true)), MediaChunk.serializer())
            val bytes = java.util.Base64.getDecoder().decode(chunk.data)
            assertEquals(chunk.total, bytes.size.toLong())
            assertArrayEquals(byteArrayOf(0xFF.toByte(), 0xD8.toByte(), 0xFF.toByte()), bytes.copyOf(3))
        } finally {
            connection.close()
        }
    }

    @Test
    fun refusesAnotherCertificateAndAnUnknownToken() = runBlocking {
        val joined = join()
        val wrongPin = joined.pin.copyOf().also { it[0] = (it[0] + 1).toByte() }
        val wrong = runCatching { Connection.open(address, wrongPin, Admission.Token(joined.token), "0.1-test") }.exceptionOrNull()
        assertTrue("another certificate was trusted: $wrong", wrong is OpenFailure.WrongCertificate)
        val stranger = runCatching { Connection.open(address, joined.pin, Admission.Token(ByteArray(32) { 7 }), "0.1-test") }.exceptionOrNull()
        assertTrue("a token the server never gave was let in: $stranger", stranger is OpenFailure.Refused && stranger.status == 401)
    }

    @Test
    fun sendsAndFollowsTheFeed() = runBlocking {
        val joined = join()
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        val session = ProtocolSession(scope) { Connection.open(address, joined.pin, Admission.Token(joined.token), "0.1-test") }
        val events = Collections.synchronizedList(mutableListOf<SessionEvent>())
        scope.launch { session.events.collect { events.add(it) } }
        delay(50)
        session.start()
        try {
            withTimeout(5000) { session.status.first { it is Link.Connected } }
            // The state names the identity the shared rows are filed under; the merges row is there under its profile.
            val state = withTimeout(5000) {
                while (true) {
                    events.toList().filterIsInstance<SessionEvent.Event>().firstOrNull { it.frame.kind == EventKinds.State }?.let { return@withTimeout it }
                    delay(10)
                }
                @Suppress("UNREACHABLE_CODE") null
            }!!
            val identity = WireJson.decodeFromJsonElement(HostState.serializer(), state.frame.payload!!).identity!!
            val profile = SharedKeys.profileOf(identity.localKey)!!
            val sync = session.read(Methods.StateSync, paramsOf(StateSyncParams()), StateSyncResult.serializer())
            val merges = sync.rows.single { it.key == SharedKeys.Merges.keyOf(profile) }.value as JsonArray
            assertEquals(2, merges.size)
            assertEquals("Becca", merges[0].jsonObject["Title"]!!.jsonPrimitive.content)
            assertEquals(null, sync.rows.firstOrNull { it.key == SharedKeys.keyOf(profile, SharedKeys.Preferences, SharedKeys.PrivateReadingRowPrefix + "instagram") })
            // A text to Becca: the receipt names it, then it is delivered and read, and Becca answers.
            val op = ProtocolSession.newOperationId()
            val receipt = session.change(op, Methods.MessagesSend, paramsOf(SendTextParams(op, "google-direct:becca", "On my way")), SendReceipt.serializer())
            assertEquals("google-direct:becca", receipt.chatId)
            withTimeout(15_000) {
                while (true) {
                    val news = events.toList().filterIsInstance<SessionEvent.Event>().filter { it.frame.kind == EventKinds.Realtime }
                        .map { WireJson.decodeFromJsonElement(RealtimeEvent.serializer(), it.frame.payload!!) }
                    if (news.any { it.isNewMessage == true && it.chatId == "google-direct:becca" }) break
                    delay(20)
                }
            }
            val sent = session.read(Methods.MessagesResolve, paramsOf(MessageIdParams("google-direct:becca", receipt.pendingMessageId)), ChatMessage.serializer())
            assertEquals(true, sent.delivery.seen)
            assertEquals(1, sent.delivery.deliveredParticipantCount)
            // The same operation id again is answered as the first, and sends nothing twice.
            val again = session.change(op, Methods.MessagesSend, paramsOf(SendTextParams(op, "google-direct:becca", "On my way")), SendReceipt.serializer())
            assertEquals(receipt.pendingMessageId, again.pendingMessageId)
            // Read: the conversation's unread count goes to zero.
            val newest = session.read(Methods.ChatsGet, paramsOf(ChatIdParams("google-direct:becca")), ChatSummary.serializer()).preview!!
            session.read(Methods.ChatsMarkRead, paramsOf(MarkReadParams("google-direct:becca", newest.id, admitted = true, explicit = false)))
            assertEquals(0, session.read(Methods.ChatsGet, paramsOf(ChatIdParams("google-direct:becca")), ChatSummary.serializer()).unreadCount)
        } finally {
            session.stop()
            scope.cancel()
        }
    }

    // A server on the tailnet is checked in TailnetServerTest.
}

/** Runs without the sample server. */
class JoinMatchTest {
    @Test
    fun agreesWithThePc() {
        // What the PC's JoinMatch.Code and FinishProof give for these inputs (worked out with MessageLink.Protocol itself).
        val certificate = ByteArray(32) { it.toByte() }
        val client = ByteArray(16) { (it * 3).toByte() }
        val server = ByteArray(16) { (255 - it).toByte() }
        assertEquals("9WM-TPJ", JoinMatch.code(certificate, client, server, "request-1"))
        val proof = JoinMatch.finishProof("ab2-c3d", certificate, client, server, "request-1")
        assertEquals("78857d5d10dddab64c2eb5d8d534557447d0f755b1f23e4342ac7eb32ca38dbc", proof)
        assertTrue(JoinMatch.finishMatches("AB2 C3D", proof, certificate, client, server, "request-1"))
        assertTrue(!JoinMatch.finishMatches("AB2-C3E", proof, certificate, client, server, "request-1"))
    }

    @Test
    fun readsAddressesAsTyped() {
        assertEquals(ServerAddress("messages-server", 8787), ServerAddress.parse("messages-server"))
        assertEquals(ServerAddress("10.0.2.2", 8790), ServerAddress.parse(" wss://10.0.2.2:8790/ "))
        assertEquals(ServerAddress("fd7a::1", 8787), ServerAddress.parse("[fd7a::1]"))
        assertEquals(ServerAddress("fd7a::1", 9000), ServerAddress.parse("[fd7a::1]:9000"))
        assertEquals(null, ServerAddress.parse("http://x/y"))
        assertEquals(null, ServerAddress.parse("host:99999"))
        assertEquals("wss://[fd7a::1]:8787/v1/socket", ServerAddress("fd7a::1").socket)
    }
}
