package com.natvlabs.messagelink.live

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.media.MediaDataSource
import android.media.MediaMetadataRetriever
import com.natvlabs.messagelink.model.Picture
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.withContext
import java.io.ByteArrayOutputStream
import java.io.File
import kotlin.coroutines.coroutineContext

/** Google can hand out a playable video without a readable still. Keep a real frame, not the MP4 in the image cache. */
class VideoPosters(private val media: MediaFiles, private val pictures: PictureFiles) {
    // A missing service thumbnail can require the original. One such download/decoder at a time, separate from normal image reads.
    private val frames = Semaphore(1)

    suspend fun read(picture: Picture, thumbnail: suspend () -> ByteArray?, original: suspend () -> File?): ByteArray? = withContext(Dispatchers.IO) {
        // Both the bubble and viewer use the same bounded still; opening the viewer must not fetch the original twice.
        val key = picture.key + "#video-poster"
        pictures.read(key)?.takeIf(::isStill)?.let { return@withContext it }
        frames.withPermit {
            pictures.read(key)?.takeIf(::isStill)?.let { return@withPermit it }
            // Already played on this phone: no need to ask the service for its missing thumbnail again.
            val kept = media.fileOf(picture, save = true).takeIf { it.length() > 0 }
            val bytes = kept?.let(VideoFrames::of)
                ?: thumbnail()?.takeIf(::isStill)
                ?: original()?.let(VideoFrames::of)
            coroutineContext.ensureActive()
            bytes?.also { pictures.write(key, it) }
        }
    }

    private fun isStill(bytes: ByteArray): Boolean = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        .also { BitmapFactory.decodeByteArray(bytes, 0, bytes.size, it) }.outWidth > 0
}

/** A bounded, upright JPEG from a clip, off the UI thread at every caller. No copy of the whole decoded video is held. */
object VideoFrames {
    fun of(file: File): ByteArray? = frame { setDataSource(file.path) }

    fun of(bytes: ByteArray): ByteArray? = object : MediaDataSource() {
        override fun getSize(): Long = bytes.size.toLong()
        override fun close() = Unit
        override fun readAt(position: Long, buffer: ByteArray, offset: Int, size: Int): Int {
            if (position < 0 || position >= bytes.size) return -1
            val count = minOf(size, bytes.size - position.toInt())
            bytes.copyInto(buffer, offset, position.toInt(), position.toInt() + count)
            return count
        }
    }.use { source -> frame { setDataSource(source) } }

    private fun frame(source: MediaMetadataRetriever.() -> Unit): ByteArray? = try {
        MediaMetadataRetriever().use { retriever ->
            retriever.source()
            // Avoid a camera's black first frame; for a short clip choose its middle, for longer clips at most a second in.
            val millis = retriever.extractMetadata(MediaMetadataRetriever.METADATA_KEY_DURATION)?.toLongOrNull() ?: 0
            val at = (millis / 2).coerceIn(0, 1000) * 1000
            val bitmap = retriever.getScaledFrameAtTime(at, MediaMetadataRetriever.OPTION_CLOSEST_SYNC, 960, 960) ?: return null
            try {
                ByteArrayOutputStream().use { out -> if (bitmap.compress(Bitmap.CompressFormat.JPEG, 85, out)) out.toByteArray() else null }
            } finally { bitmap.recycle() }
        }
    } catch (e: Exception) {
        android.util.Log.i("MessageLink", "video thumbnail failed type=${e.javaClass.simpleName}")
        null
    }
}
