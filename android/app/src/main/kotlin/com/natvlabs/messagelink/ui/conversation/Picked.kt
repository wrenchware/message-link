package com.natvlabs.messagelink.ui.conversation

import android.content.Context
import android.graphics.BitmapFactory
import android.media.ExifInterface
import android.net.Uri
import android.provider.OpenableColumns
import com.natvlabs.messagelink.model.OutgoingFile
import java.io.ByteArrayInputStream

/** The most the photo picker hands over at once. */
const val MAX_PICKED = 10

/**
 * The most one file may hold to be read here: it goes up whole from memory, and the services' own limits are well under it (the server says each one's
 * when asked before sending).
 */
private const val MAX_FILE_BYTES = 100L * 1024 * 1024

/** The most one pick or share may hold in all: every file is in memory until it has gone up. */
private const val MAX_TOTAL_BYTES = 100L * 1024 * 1024

/**
 * Reads what the pickers returned: each file's shown name, its type and its bytes. Returns the files read, and words for any that could not be (gone,
 * too large), to show once.
 */
fun readPicked(context: Context, uris: List<Uri>, keyboard: List<String>? = null): Pair<List<OutgoingFile>, String?> {
    val resolver = context.contentResolver
    val read = mutableListOf<OutgoingFile>()
    val skipped = mutableListOf<String>()
    var held = 0L
    // A share has no count of its own: held to the picker's.
    if (uris.size > MAX_PICKED) skipped += "Only the first $MAX_PICKED files were added."
    for (uri in uris.take(MAX_PICKED)) {
        var name: String? = null
        var size: Long? = null
        runCatching {
            resolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE), null, null, null)?.use { row ->
                if (row.moveToFirst()) {
                    name = row.getString(0)
                    if (!row.isNull(1)) size = row.getLong(1)
                }
            }
        }
        val shown = name ?: uri.lastPathSegment ?: "File"
        val limit = minOf(MAX_FILE_BYTES, MAX_TOTAL_BYTES - held)
        if ((size ?: 0) > limit) { skipped += "$shown is too large to send from here."; continue }
        val bytes = runCatching { resolver.openInputStream(uri)?.use { input -> readCapped(input, size, limit) } }.getOrNull()
        if (bytes == null) { skipped += "$shown couldn't be read, or is too large to send from here."; continue }
        held += bytes.size
        // A picture is labelled by its own first bytes, whatever its provider says (a keyboard's provider can name none, or name a GIF otherwise), so a
        // GIF goes as a GIF, as the PC tells one (ForwardContent); anything else keeps its provider's type.
        val provider = resolver.getType(uri)
        var type = typeByContent(provider, bytes)
        var sent = bytes
        if (keyboard != null) {
            // A moving WebP from the keyboard is drawn again as a GIF, the moving picture every service animates (KeyboardContent).
            val began = android.os.SystemClock.uptimeMillis()
            val gif = if (type == PictureKind.Webp.type && isAnimated(bytes, PictureKind.Webp)) runCatching { webpAsGif(bytes) }.getOrNull() else null
            if (gif != null) { sent = gif; type = PictureKind.Gif.type; held += gif.size - bytes.size }
            // Only a line for logcat: a picture it cannot read leaves the line out, never the picture.
            runCatching { keyboardLine(provider, keyboard, bytes, type, gif != null, sent.size, android.os.SystemClock.uptimeMillis() - began) }
                .getOrNull()?.let { android.util.Log.i("MessageLink", it) }
        }
        // The name's ending follows the type it goes as: a service can take the type from it.
        val sentName = PictureKind.entries.firstOrNull { it.type == type }?.let { withExtension(shown, it) } ?: shown
        val shape = if (type.startsWith("image/")) pictureSize(sent) else null
        val thumbnail = if (type.startsWith("video/")) com.natvlabs.messagelink.live.VideoFrames.of(sent) else null
        read += OutgoingFile(sentName, type, sent, shape?.first, shape?.second, thumbnail = thumbnail)
    }
    return read to skipped.takeIf { it.isNotEmpty() }?.let { if (it.size == 1) it[0] else "${it.size} files couldn't be added." }
}

// A picture's width and height as it is shown: the camera's turn applied, so a photo held upright is taller than wide.
private fun pictureSize(bytes: ByteArray): Pair<Int, Int>? = runCatching {
    val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
    BitmapFactory.decodeByteArray(bytes, 0, bytes.size, bounds)
    if (bounds.outWidth <= 0 || bounds.outHeight <= 0) return null
    val turn = ExifInterface(ByteArrayInputStream(bytes)).getAttributeInt(ExifInterface.TAG_ORIENTATION, ExifInterface.ORIENTATION_NORMAL)
    val sideways = turn in setOf(ExifInterface.ORIENTATION_ROTATE_90, ExifInterface.ORIENTATION_ROTATE_270, ExifInterface.ORIENTATION_TRANSPOSE, ExifInterface.ORIENTATION_TRANSVERSE)
    if (sideways) bounds.outHeight to bounds.outWidth else bounds.outWidth to bounds.outHeight
}.getOrNull()

// Read straight into an array of the size the provider reported, rather than into one that doubles as it grows (an 80 MB video would need twice that
// for a moment). A provider that reports no size, or less than it holds, is held to [limit] while reading.
private fun readCapped(input: java.io.InputStream, size: Long?, limit: Long): ByteArray? {
    if (size == null || size !in 1..limit) return drain(input, java.io.ByteArrayOutputStream(), limit)
    val bytes = ByteArray(size.toInt())
    var at = 0
    while (at < bytes.size) {
        val count = input.read(bytes, at, bytes.size - at)
        if (count < 0) return bytes.copyOf(at)
        at += count
    }
    val next = input.read()
    if (next < 0) return bytes
    val out = java.io.ByteArrayOutputStream(bytes.size + 64 * 1024)
    out.write(bytes)
    out.write(next)
    return drain(input, out, limit)
}

private fun drain(input: java.io.InputStream, out: java.io.ByteArrayOutputStream, limit: Long): ByteArray? {
    val buffer = ByteArray(64 * 1024)
    var total = out.size().toLong()
    while (true) {
        val count = input.read(buffer)
        if (count < 0) break
        total += count
        if (total > limit) return null
        out.write(buffer, 0, count)
    }
    return out.toByteArray()
}

// [name] with the ending of the picture it is, when it names another or none: "image.webp" drawn again as a GIF goes as "image.gif".
internal fun withExtension(name: String, kind: PictureKind): String {
    val dot = name.lastIndexOf('.')
    val ending = if (dot > 0) name.substring(dot + 1).lowercase() else ""
    if (ending == kind.extension || (kind == PictureKind.Jpeg && ending == "jpeg")) return name
    return (if (dot > 0) name.substring(0, dot) else name) + "." + kind.extension
}
