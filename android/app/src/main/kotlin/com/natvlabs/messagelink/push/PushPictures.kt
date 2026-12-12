package com.natvlabs.messagelink.push

import com.natvlabs.messagelink.live.PictureFiles
import com.natvlabs.messagelink.live.serviceOf
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.Connection
import com.natvlabs.messagelink.protocol.HistoryFeedResult
import com.natvlabs.messagelink.protocol.MediaChunk
import com.natvlabs.messagelink.protocol.MediaReadParams
import com.natvlabs.messagelink.protocol.MessageAttachment
import com.natvlabs.messagelink.protocol.Methods
import com.natvlabs.messagelink.protocol.paramsOf
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.withTimeoutOrNull

/**
 * The photos a push's catch-up brought, read into the phone's picture store (PictureFiles, under the key InboxStore.picture reads) while the catch-up's
 * connection is open. Opened later, the conversation draws them at once rather than as a grey tile until a new connection is made, which can take
 * seconds (a 7 s reconnect left a photo grey for 3 s).
 *
 * Only photos someone else sent, the smaller copy a conversation draws, a few a read. Never Instagram's: its background reads are budgeted.
 */
internal object PushPictures {
    private const val MOST = 6
    private const val CHUNK = 1 shl 20
    private const val LIMIT = 16L shl 20
    private const val PICTURE_MS = 20_000L

    /** The photos in [result] worth reading ahead, in order. */
    fun wanted(result: HistoryFeedResult): List<MessageAttachment> =
        result.changes.asSequence()
            .filter { serviceOf(it.chatId).let { service -> service != null && service != Service.Instagram } }
            .flatMap { it.messages.asSequence() }
            .filter { !it.isOutgoing && !it.isDeleted }
            .flatMap { it.attachments.asSequence() }
            // A preview Google holds while its phone fetches the whole photo is never kept (InboxStore.picture), so it is not read ahead either.
            .filter { it.type == "img" && it.id != null && it.link == null && it.availability == null && it.mimeType?.startsWith("video/") != true }
            .distinctBy { it.id }
            .take(MOST)
            .toList()

    /** Reads each of [photos] the store does not hold yet; how many it kept. A photo that cannot be read is left to the conversation. */
    suspend fun keep(connection: Connection, files: PictureFiles, photos: List<MessageAttachment>): Int {
        var kept = 0
        for (photo in photos) {
            val key = photo.id!! + "#inline"
            if (files.has(key)) continue
            // Each bounded: one the server stalls is left to the conversation rather than holding up the catch-up and the photos after it.
            val bytes = try { withTimeoutOrNull(PICTURE_MS) { read(connection, photo) } } catch (e: CancellationException) { throw e } catch (e: Exception) { null } ?: continue
            // Bytes that are no picture (an error page, a cut-off read) are not kept, as InboxStore.picture does not keep them.
            val bounds = android.graphics.BitmapFactory.Options().apply { inJustDecodeBounds = true }
            android.graphics.BitmapFactory.decodeByteArray(bytes, 0, bytes.size, bounds)
            if (bounds.outWidth <= 0) continue
            files.write(key, bytes)
            kept++
        }
        return kept
    }

    private suspend fun read(connection: Connection, photo: MessageAttachment): ByteArray? {
        val bytes = java.io.ByteArrayOutputStream()
        do {
            val chunk = connection.call(Methods.MediaRead, paramsOf(MediaReadParams(photo, bytes.size().toLong(), CHUNK, inline = true)), MediaChunk.serializer())
            val data = java.util.Base64.getDecoder().decode(chunk.data)
            if (data.isEmpty()) return null
            bytes.write(data)
            if (chunk.total > LIMIT) return null
        } while (bytes.size() < chunk.total)
        return bytes.toByteArray()
    }
}
