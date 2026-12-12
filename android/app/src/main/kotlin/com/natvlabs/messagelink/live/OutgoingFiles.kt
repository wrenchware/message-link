package com.natvlabs.messagelink.live

import android.os.SystemClock
import com.natvlabs.messagelink.live.LiveInbox.Companion.NO_CONNECTION
import com.natvlabs.messagelink.model.OutgoingFile
import com.natvlabs.messagelink.protocol.AttachmentBatchParams
import com.natvlabs.messagelink.protocol.AttachmentCaptionSupport
import com.natvlabs.messagelink.protocol.AttachmentMeta
import com.natvlabs.messagelink.protocol.AttachmentSendParams
import com.natvlabs.messagelink.protocol.NoConnectionInTime
import com.natvlabs.messagelink.protocol.SendPermission
import com.natvlabs.messagelink.protocol.SendReceipt
import com.natvlabs.messagelink.protocol.ServerRefused
import com.natvlabs.messagelink.protocol.UPLOAD_CHUNK
import com.natvlabs.messagelink.protocol.UploadBeginParams
import com.natvlabs.messagelink.protocol.UploadBegun
import com.natvlabs.messagelink.protocol.UploadChunkParams
import com.natvlabs.messagelink.protocol.UploadEnded
import com.natvlabs.messagelink.protocol.UploadReceived
import com.natvlabs.messagelink.protocol.UploadRef
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.withTimeoutOrNull
import java.time.Instant
import java.util.concurrent.ConcurrentHashMap

/** One piece of a send of files and words, in the order the pieces go (the window's SendPiece). Files are places in the list the plan was made from. */
internal sealed interface SendPiece {
    /** Several photos as one message. */
    data class Album(val items: List<Int>) : SendPiece
    /** One file, carrying the words as its caption or not. */
    data class One(val item: Int, val captioned: Boolean) : SendPiece
    /** The words as their own message. */
    data object Words : SendPiece
}

/**
 * How files and words pressed together go out, the window's SendPlan case for case (held to its cases by Fixtures/send-plan.json and
 * OutgoingFilesTest), so the phone, the window and a Send later the server sends all decide alike: one file carries the words as its caption where
 * the service takes a caption that long and the file is not a recording; several photos go as one album where the service makes one, else every
 * file goes one by one; words no file carried follow as their own message, never on the first of several files nor on a recording, which in
 * Messenger has nowhere to keep them. The phone sends no files with a reply, so the window's reply case has no counterpart, and a caption too long
 * goes as its own message, as the server's Send later does, where the window's composer refuses it.
 */
internal data class SendPlan(val pieces: List<SendPiece>) {
    val wordsApart get() = SendPiece.Words in pieces
    val album get() = pieces.any { it is SendPiece.Album }

    /**
     * Each piece as its row is drawn and its send made, in order: [files] under the keys their rows are drawn by (an album under its first photo's), the
     * words under [wordsLocal] a moment after [at], so they sort after the files.
     */
    fun laidOut(files: List<Pair<String, OutgoingFile>>, words: String?, wordsLocal: String, at: Instant): List<LaidOut> = pieces.map { piece ->
        when (piece) {
            // An album carries no caption: words go after a set, as the PC sends them (AttachmentBatchRules.Text).
            is SendPiece.Album -> LaidOut(files[piece.items.first()].first, "", at, album = piece.items.map(files::get))
            is SendPiece.One -> LaidOut(files[piece.item].first, if (piece.captioned) words!! else "", at, file = files[piece.item].second)
            SendPiece.Words -> LaidOut(wordsLocal, words!!, at.plusMillis(1))
        }
    }

    /** One piece under its row's key: [file], an [album], or neither for the words alone. */
    class LaidOut(val local: String, val text: String, val at: Instant, val file: OutgoingFile? = null, val album: List<Pair<String, OutgoingFile>>? = null) {
        /** The files its row draws, each under its own key. */
        val drawn get() = album ?: listOfNotNull(file?.let { local to it })
    }

    companion object {
        /** The longest caption in UTF-8 bytes whatever a service says, the server's TextLimit.Default. */
        const val CAPTION_MOST = 65_536

        /** Whether the service's caption answer is used for these files, should they carry words: asked of nothing else. */
        fun asksCaption(files: List<OutgoingFile>) = files.size == 1 && !files[0].isVoiceNote

        /**
         * Whether the service's album answer is used: still photos, two to ten, what a service could put in one message (the window's
         * AttachmentBatchRules). The window asks of any two files; every service's answer for anything else is no, so the phone spares the question.
         */
        fun asksAlbum(files: List<OutgoingFile>) =
            files.size in 2..10 && files.all { it.isPicture && !it.isVoiceNote && it.mimeType.lowercase() != "image/gif" }

        /** [caption]: the service's answer for the one file, null where not asked or not answered. [album]: false where not asked or not answered. */
        fun make(files: List<OutgoingFile>, words: String?, caption: AttachmentCaptionSupport?, album: Boolean): SendPlan {
            val said = !words.isNullOrBlank()
            val fits = said && asksCaption(files) && caption != null && caption.supported &&
                words!!.encodeToByteArray().size <= minOf(caption.maxLength ?: CAPTION_MOST, CAPTION_MOST)
            val pieces = if (asksAlbum(files) && album) listOf(SendPiece.Album(files.indices.toList())) else files.indices.map { SendPiece.One(it, fits) }
            return SendPlan(pieces + listOfNotNull(SendPiece.Words.takeIf { said && !fits }))
        }
    }
}

/** The server's side of files going out (the inbox's session; an in-memory server in the checks). [by]: when a connection must be back by. */
internal interface FilePort {
    suspend fun connectedBy(by: Instant)
    /** attachments.filePermission; [by] null waits for a connection however long. */
    suspend fun permission(chatId: String, file: AttachmentMeta, by: Instant?): SendPermission
    suspend fun captionSupport(chatId: String, file: AttachmentMeta): AttachmentCaptionSupport
    suspend fun canSendBatch(chatId: String, files: List<AttachmentMeta>): Boolean
    suspend fun begin(params: UploadBeginParams, by: Instant): UploadBegun
    suspend fun chunk(params: UploadChunkParams, by: Instant): UploadReceived
    suspend fun end(uploadId: String, by: Instant): UploadEnded
    suspend fun abort(uploadId: String)
    /** attachments.send, once under its operation; [leaving] runs just before it can leave. */
    suspend fun send(params: AttachmentSendParams, by: Instant, leaving: suspend () -> Unit): SendReceipt
    /** attachments.sendBatch, once under its operation; [leaving] runs just before it can leave. */
    suspend fun sendAlbum(params: AttachmentBatchParams, by: Instant, leaving: suspend () -> Unit): SendReceipt
}

/** What became of one piece of files: the service took it, or it certainly never left ([reason], for its Not sent row). */
internal sealed interface FileGone {
    class Sent(val receipt: SendReceipt) : FileGone
    class NotSent(val reason: String) : FileGone
}

/**
 * Files going out: how a set goes ([SendPlan]), the service's answers asked while the files wait in the composer so Send needs no round trip before its
 * rows show, the composer's check of each file, the chunked upload whose wait moves with each chunk, and each piece's send. Sends hands it the pieces
 * and settles what it says became of them; Send later uploads through it. Nothing here keeps a send or draws a row.
 */
internal class OutgoingFiles(
    private val port: FilePort, private val log: (String) -> Unit = {}, private val clock: () -> Long = SystemClock::elapsedRealtime,
) {
    // What the server said of captions and albums. Over the tailnet each question asked at Send costs a round trip of its own before the first row. Kept a
    // few minutes; the send itself is checked again by the server, whose word counts.
    private class Answer<T>(val value: T, val at: Long)
    private val captions = ConcurrentHashMap<String, Answer<AttachmentCaptionSupport>>()
    private val albums = ConcurrentHashMap<String, Answer<Boolean>>()
    private fun <T> fresh(answer: Answer<T>?) = answer?.takeIf { clock() - it.at < ANSWER_KEPT_MS }?.value
    private fun captionKey(chatId: String, file: OutgoingFile) = "$chatId\n${file.mimeType}"
    private fun albumKey(chatId: String, files: List<OutgoingFile>) = "$chatId\n" + files.joinToString("\n") { "${it.mimeType} ${it.bytes.size}" }

    /** Asks ahead what a send of [files] to [chatId] will need to know, while they wait in the composer, so Send shows its rows at once. */
    suspend fun prepare(chatId: String, files: List<OutgoingFile>) {
        if (SendPlan.asksAlbum(files)) album(chatId, files)
        if (SendPlan.asksCaption(files)) caption(chatId, files[0])
    }

    /** The plan from what [prepare] brought, so the rows can be drawn the moment Send is pressed; null where an answer it needs is not back yet. */
    fun planNow(chatId: String?, files: List<OutgoingFile>, words: String?): SendPlan? {
        chatId ?: return null
        val album = if (!SendPlan.asksAlbum(files)) false else fresh(albums[albumKey(chatId, files)]) ?: return null
        val caption = if (words.isNullOrBlank() || !SendPlan.asksCaption(files)) null else fresh(captions[captionKey(chatId, files[0])]) ?: return null
        return SendPlan.make(files, words, caption, album)
    }

    /** The plan, asking what [prepare] had not brought for a moment at most: no answer in time is no album and no caption, which every service takes. */
    suspend fun plan(chatId: String, files: List<OutgoingFile>, words: String?): SendPlan {
        planNow(chatId, files, words)?.let { return it }
        val album = SendPlan.asksAlbum(files) && album(chatId, files) == true
        val caption = if (words.isNullOrBlank() || !SendPlan.asksCaption(files)) null else withTimeoutOrNull(CAPTION_ASK_MS) { caption(chatId, files[0]) }
        return SendPlan.make(files, words, caption, album)
    }

    private suspend fun album(chatId: String, files: List<OutgoingFile>): Boolean? {
        val key = albumKey(chatId, files)
        fresh(albums[key])?.let { return it }
        return withTimeoutOrNull(CAPTION_ASK_MS) { runCatching { port.canSendBatch(chatId, files.map(::metaOf)) }.getOrNull() }
            ?.also { albums[key] = Answer(it, clock()) }
    }

    private suspend fun caption(chatId: String, file: OutgoingFile): AttachmentCaptionSupport? {
        val key = captionKey(chatId, file)
        fresh(captions[key])?.let { return it }
        return runCatching { port.captionSupport(chatId, metaOf(file)) }.getOrNull()?.also { captions[key] = Answer(it, clock()) }
    }

    /**
     * The service's own words for why [chatId] takes no [file] (attachments.filePermission), or null when it does: the composer's check as a file is
     * attached. A server that cannot be asked is a refusal too: unknown is unavailable.
     */
    suspend fun refusal(chatId: String, file: OutgoingFile): String? = refusal(chatId, metaOf(file))

    /** As [refusal], for a file described without its bytes (the camera asking how large a clip the conversation takes). */
    suspend fun refusal(chatId: String, file: AttachmentMeta): String? {
        val answer = try {
            port.permission(chatId, file, null)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            return CANNOT_CHECK_FILE
        }
        return if (answer.allowed) null else answer.reason.ifBlank { CANNOT_CHECK_FILE }
    }

    /**
     * [send]'s file, or its album's photos, checked and uploaded in order, then one send naming them, under its operation. Each file is asked again as it
     * goes: the route can change between picking and sending, and the server's word is the one that counts. Anything refused or not uploaded is
     * [FileGone.NotSent]: until a send names an upload, nothing has been sent. Uploading moves [send]'s deadline on by [waitMillis] with each chunk the
     * server takes. The send's own failure (lost, refused) is thrown, for Sends to settle.
     */
    suspend fun go(send: PendingSend, waitMillis: Long, leaving: suspend () -> Unit): FileGone {
        try {
            port.connectedBy(send.deadline)
        } catch (e: NoConnectionInTime) {
            return FileGone.NotSent(NO_CONNECTION)
        }
        val files = send.album?.map { it.second } ?: listOf(send.file!!)
        val uploads = ArrayList<UploadRef>()
        for (file in files) {
            val answer = runCatching { port.permission(send.chatId, metaOf(file), send.deadline) }.getOrNull()
            if (answer == null || !answer.allowed) return FileGone.NotSent(answer?.reason?.ifBlank { null } ?: CANNOT_CHECK_SENT)
            uploads += try {
                upload(file, { send.deadline }) { send.deadline = Instant.now().plusMillis(waitMillis) }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                log("live upload failed type=${e.javaClass.simpleName}")
                return FileGone.NotSent((e as? ServerRefused)?.error?.message?.ifBlank { null } ?: COULD_NOT_UPLOAD)
            }
        }
        if (send.album != null) {
            log("live album send count=${uploads.size}")
            return FileGone.Sent(port.sendAlbum(AttachmentBatchParams(send.operationId, send.chatId, uploads), send.deadline, leaving))
        }
        return FileGone.Sent(port.send(AttachmentSendParams(send.operationId, send.chatId, uploads.single(), send.text.ifEmpty { null }), send.deadline, leaving))
    }

    /**
     * The bytes up under a handle, a chunk at a time, each answered with how much the server holds (MediaTransfer.UploadAsync). Any failure ends the
     * upload on the server, as far as it can be told, and is thrown: until a send names the handle nothing has been sent. [deadline] is when a connection
     * must be back by, which [moved] puts off as each part is taken.
     */
    suspend fun upload(file: OutgoingFile, deadline: () -> Instant, moved: () -> Unit): UploadRef {
        // The type each file goes up as, and its size: what tells a GIF that went as one (image/gif) from one that went as a still.
        log("live upload type=${loggedType(file.mimeType)} bytes=${file.bytes.size}")
        val begun = port.begin(UploadBeginParams(file.mimeType, file.bytes.size.toLong(), file.name), deadline())
        // An upload that is moving is not waiting: the wait starts again from each chunk the server has, so only a connection gone that long ends it.
        moved()
        try {
            var offset = 0
            while (offset < file.bytes.size) {
                val count = minOf(UPLOAD_CHUNK, file.bytes.size - offset)
                val data = java.util.Base64.getEncoder().encodeToString(file.bytes.copyOfRange(offset, offset + count))
                val received = port.chunk(UploadChunkParams(begun.uploadId, offset.toLong(), data), deadline())
                offset += count
                if (received.received != offset.toLong()) throw java.io.IOException("The server holds another amount than was sent.")
                moved()
            }
            val ended = port.end(begun.uploadId, deadline())
            if (ended.length != file.bytes.size.toLong()) throw java.io.IOException("The server holds another amount than was sent.")
            moved()
            return UploadRef(begun.uploadId, file.name, file.mimeType, file.bytes.size.toLong(), file.isVoiceNote, file.voiceSeconds)
        } catch (e: Exception) {
            runCatching { port.abort(begun.uploadId) }
            throw e
        }
    }

    // The type a file goes up as, for the diary: it comes from whichever app shared the file, and the diary leaves the phone through Settings, so only
    // a plain type/subtype passes, and anything else is said by its kind alone.
    private fun loggedType(mime: String): String {
        val plain = mime.lowercase()
        if (plain.matches(Regex("(image|video|audio)/[a-z0-9.+-]{1,24}"))) return plain
        return plain.substringBefore('/').takeIf { it in setOf("image", "video", "audio", "text", "application") }?.let { "$it/other" } ?: "other"
    }

    private fun metaOf(file: OutgoingFile) = AttachmentMeta(file.name, file.mimeType, file.bytes.size.toLong(), file.isVoiceNote, file.voiceSeconds)

    companion object {
        /** The longest a send waits to learn whether its caption rides on a file, or its photos go as one, before anything shows (a read the server answers in milliseconds). */
        const val CAPTION_ASK_MS = 1_500L
        /** How long an answer about captions or albums, asked while files wait in the composer, is used without asking again. */
        const val ANSWER_KEPT_MS = 5 * 60_000L
        const val CANNOT_CHECK_FILE = "Message Link Server couldn't say whether this file can be sent. Try again when it's connected."
        // Why a file is Not sent, drawn after those words on its row (where Retry is), so no "try again" of their own.
        const val CANNOT_CHECK_SENT = "Message Link Server couldn't say whether this file can be sent."
        const val COULD_NOT_UPLOAD = "It didn't reach Message Link Server."
    }
}
