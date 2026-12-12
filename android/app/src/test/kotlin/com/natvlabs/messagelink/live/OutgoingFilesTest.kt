package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.OutgoingFile
import com.natvlabs.messagelink.protocol.AttachmentBatchParams
import com.natvlabs.messagelink.protocol.AttachmentCaptionSupport
import com.natvlabs.messagelink.protocol.AttachmentMeta
import com.natvlabs.messagelink.protocol.AttachmentSendParams
import com.natvlabs.messagelink.protocol.SendPermission
import com.natvlabs.messagelink.protocol.SendReceipt
import com.natvlabs.messagelink.protocol.UPLOAD_CHUNK
import com.natvlabs.messagelink.protocol.UploadBeginParams
import com.natvlabs.messagelink.protocol.UploadBegun
import com.natvlabs.messagelink.protocol.UploadChunkParams
import com.natvlabs.messagelink.protocol.UploadEnded
import com.natvlabs.messagelink.protocol.UploadReceived
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.int
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.Timeout
import java.io.File
import java.time.Instant

/** An in-memory server's side of files going out: each file's check, the service's answers, what it holds of each upload, and every send asked, in order. */
internal class FileServer : FilePort {
    /** The sends asked, as "file:<name>[+<caption>]" and "album:<name>,<name>", and each upload ended early, as "abort:<id>". */
    val asked = ArrayList<String>()
    /** The service's answers asked, "caption" and "album", in order. */
    val questions = ArrayList<String>()
    var allowed: (AttachmentMeta) -> SendPermission = { SendPermission(allowed = true) }
    /** The caption answer; null: the question fails. */
    var caption: AttachmentCaptionSupport? = AttachmentCaptionSupport(true, null)
    /** The album answer; null: the question fails. */
    var album: Boolean? = true
    /** How much less than it was sent the server says it holds after each chunk. */
    var shortBy = 0L
    var answer: (String) -> SendReceipt = { SendReceipt("messenger:sam", "r-$it") }
    private val held = HashMap<String, Long>()

    override suspend fun connectedBy(by: Instant) {}
    override suspend fun permission(chatId: String, file: AttachmentMeta, by: Instant?) = allowed(file)
    override suspend fun captionSupport(chatId: String, file: AttachmentMeta): AttachmentCaptionSupport {
        questions += "caption"
        return caption ?: throw java.io.IOException("no answer")
    }
    override suspend fun canSendBatch(chatId: String, files: List<AttachmentMeta>): Boolean {
        questions += "album"
        return album ?: throw java.io.IOException("no answer")
    }
    override suspend fun begin(params: UploadBeginParams, by: Instant) = UploadBegun("u${held.size + 1}").also { held[it.uploadId] = 0 }
    override suspend fun chunk(params: UploadChunkParams, by: Instant): UploadReceived {
        val now = held.getValue(params.uploadId) + java.util.Base64.getDecoder().decode(params.data).size - shortBy
        held[params.uploadId] = now
        return UploadReceived(now)
    }
    override suspend fun end(uploadId: String, by: Instant) = UploadEnded(uploadId, held.getValue(uploadId))
    override suspend fun abort(uploadId: String) { asked += "abort:$uploadId" }
    override suspend fun send(params: AttachmentSendParams, by: Instant, leaving: suspend () -> Unit): SendReceipt {
        leaving()
        asked += "file:${params.upload.fileName}" + (params.caption?.let { "+$it" } ?: "")
        return answer(params.clientOpId)
    }
    override suspend fun sendAlbum(params: AttachmentBatchParams, by: Instant, leaving: suspend () -> Unit): SendReceipt {
        leaving()
        asked += "album:" + params.uploads.joinToString(",") { it.fileName }
        return answer(params.clientOpId)
    }
}

/**
 * Files going out (OutgoingFiles) through an in-memory server: the plan, the window's SendPlan cases (Fixtures/send-plan.json), the answers asked ahead,
 * and the upload. Run by android/Test-Protocol.ps1.
 */
class OutgoingFilesTest {
    @get:Rule val timeout: Timeout = Timeout.seconds(10)

    private val takes = AttachmentCaptionSupport(true, null)
    private val chat = "messenger:sam"

    private fun photo(n: Int, mime: String = "image/jpeg") = OutgoingFile("photo-$n.jpg", mime, ByteArray(3) { n.toByte() })
    private fun photos(count: Int) = List(count, ::photo)
    private val recording = OutgoingFile("voice.m4a", "audio/mp4", ByteArray(3), voiceSeconds = 4.0)
    private val document = OutgoingFile("notes.pdf", "application/pdf", ByteArray(3))

    private fun shape(plan: SendPlan) = plan.pieces.joinToString(" ") { piece ->
        when (piece) {
            is SendPiece.Album -> "album:" + piece.items.joinToString(",")
            is SendPiece.One -> "one:${piece.item}" + if (piece.captioned) "+caption" else ""
            SendPiece.Words -> "words"
        }
    }

    private fun make(files: List<OutgoingFile>, words: String?, caption: AttachmentCaptionSupport?, album: Boolean) = shape(SendPlan.make(files, words, caption, album))

    @Test
    fun plansEveryCaseAsTheWindowDoes() {
        // The window's SendPlan cases (the harness's SendPlanChecks writes them): the same files, words and answers make the same pieces. Gradle runs unit
        // tests from the module's folder (android/app).
        val fixture = File("../../tests/MessageLink.ContractTests/Fixtures/send-plan.json")
        assertTrue("the send plan fixture is missing", fixture.isFile)
        val cases = Json.parseToJsonElement(fixture.readText()).jsonObject["cases"]!!.jsonArray
        assertTrue(cases.size > 20)
        cases.forEachIndexed { index, element ->
            val case = element.jsonObject
            val files = case["files"]!!.jsonArray.mapIndexed { n, kind ->
                when (kind.jsonPrimitive.content) {
                    "photo" -> photo(n)
                    "gif" -> photo(n, "image/gif")
                    "video" -> OutgoingFile("clip-$n.mp4", "video/mp4", ByteArray(3))
                    "document" -> document
                    "recording" -> recording
                    else -> error("case $index names an unknown kind")
                }
            }
            val words = case["words"]!!.jsonPrimitive.content.repeat(case["repeat"]!!.jsonPrimitive.int)
            val caption = (case["caption"] as? JsonObject)?.let { AttachmentCaptionSupport(it["supported"]!!.jsonPrimitive.boolean, it["maxLength"]!!.jsonPrimitive.intOrNull) }
            assertEquals("case $index", case["pieces"]!!.jsonPrimitive.content, make(files, words, caption, case["album"]!!.jsonPrimitive.boolean))
        }
    }

    /** What only the phone does: it asks the caption of one file that is not a recording, and the album of two to ten still photos (the window asks any two). */
    @Test
    fun asksOnlyWhatItsAnswerDecides() {
        assertTrue(SendPlan.asksCaption(photos(1)) && !SendPlan.asksCaption(photos(2)) && !SendPlan.asksCaption(listOf(recording)))
        assertTrue(SendPlan.asksAlbum(photos(2)) && SendPlan.asksAlbum(photos(10)))
        assertTrue(!SendPlan.asksAlbum(photos(1)) && !SendPlan.asksAlbum(photos(11)) && !SendPlan.asksAlbum(listOf(photo(0), document)))
        assertTrue(!SendPlan.asksAlbum(listOf(photo(0), photo(1, "image/gif"))))
        assertEquals("one:0 one:1", make(listOf(photo(0), document), null, null, true))
        assertEquals("one:0", make(photos(1), null, takes, false))
    }

    /** Asked while the files wait in the composer, the plan is there the moment Send is pressed; not back yet, it is asked then, briefly. */
    @Test
    fun answersAskedAheadPlanSendAtOnce() = runBlocking {
        val server = FileServer()
        val files = OutgoingFiles(server, clock = { 0L })
        assertNull("an answer not back yet", files.planNow(chat, photos(2), "Synthetic words"))
        assertNull("no conversation yet", files.planNow(null, photos(1), null))
        files.prepare(chat, photos(2))
        files.prepare(chat, photos(1))
        assertEquals(listOf("album", "caption"), server.questions)
        assertEquals("album:0,1 words", shape(files.planNow(chat, photos(2), "Synthetic words")!!))
        assertEquals("one:0+caption", shape(files.planNow(chat, photos(1), "Synthetic words")!!))
        // A recording, or a document beside a photo, needs no answer at all.
        assertEquals("one:0 words", shape(files.planNow(chat, listOf(recording), "Synthetic words")!!))
        assertEquals("one:0 one:1", shape(files.planNow(chat, listOf(photo(0), document), null)!!))
        assertEquals(2, server.questions.size)
        // Not asked ahead: asked at Send, and a question that fails is no caption.
        val other = FileServer().apply { caption = null }
        assertEquals("one:0 words", shape(OutgoingFiles(other, clock = { 0L }).plan(chat, photos(1), "Synthetic words")))
        assertEquals(listOf("caption"), other.questions)
    }

    @Test
    fun answersAreAskedAgainAfterAFewMinutes() = runBlocking {
        val server = FileServer()
        var now = 0L
        val files = OutgoingFiles(server, clock = { now })
        files.prepare(chat, photos(1))
        now = OutgoingFiles.ANSWER_KEPT_MS
        assertNull(files.planNow(chat, photos(1), "Synthetic words"))
    }

    /** The bytes go up a chunk at a time; a server that holds another amount than was sent ends the upload there, and nothing is sent. */
    @Test
    fun aChunkCountMismatchAbortsTheUpload() = runBlocking {
        val server = FileServer()
        val files = OutgoingFiles(server, clock = { 0L })
        val big = OutgoingFile("big.jpg", "image/jpeg", ByteArray(UPLOAD_CHUNK + 5))
        val start = Instant.now()
        val send = PendingSend("local:1", chat, "", null, start, "op-1", file = big, deadline = start)
        val ok = files.go(send, 60_000) {}
        assertTrue(ok is FileGone.Sent)
        assertEquals(listOf("file:big.jpg"), server.asked)
        assertTrue("each chunk taken moves the wait on", send.deadline.isAfter(start))
        server.asked.clear()
        server.shortBy = 1
        val gone = files.go(PendingSend("local:2", chat, "", null, start, "op-2", file = big, deadline = start.plusSeconds(60)), 60_000) {}
        assertEquals(OutgoingFiles.COULD_NOT_UPLOAD, (gone as FileGone.NotSent).reason)
        assertEquals(listOf("abort:u2"), server.asked)
    }

    /** Each file is checked as it goes: an album with a photo refused is not sent, with the service's words. */
    @Test
    fun aRefusedPhotoStopsItsAlbum() = runBlocking {
        val server = FileServer().apply { allowed = { if (it.fileName == "photo-1.jpg") SendPermission(false, "Too big here.") else SendPermission(true) } }
        val files = OutgoingFiles(server, clock = { 0L })
        val album = photos(2).mapIndexed { i, file -> "local:$i" to file }
        val gone = files.go(PendingSend("local:0", chat, "", null, Instant.now(), "op-1", album = album, deadline = Instant.now().plusSeconds(60)), 60_000) {}
        assertEquals("Too big here.", (gone as FileGone.NotSent).reason)
        assertEquals(emptyList<String>(), server.asked)
    }
}
