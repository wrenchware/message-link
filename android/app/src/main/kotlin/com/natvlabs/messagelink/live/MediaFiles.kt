package com.natvlabs.messagelink.live

import android.content.Context
import android.webkit.MimeTypeMap
import com.natvlabs.messagelink.model.Picture
import java.io.File
import java.security.MessageDigest

/**
 * Clips, recordings, photographs' originals and files read from the server, in the app's own cache folder (private to it): each in a folder of its own
 * under a one-way name of its key, under the name the sender gave it (cleaned, ReceivedNames), since that is the name an app it is opened in or forwarded
 * to sees. Read once and played or saved from here; the folder is kept under [LIMIT_BYTES], oldest first, and Android may clear it. Forgotten with the server.
 */
class MediaFiles(context: Context) {
    private val folder = File(context.cacheDir, "media").apply { mkdirs() }

    /** Where [media] is kept, with its own ending or the one its type names, so a player or another app knows what it holds. Its folder may not exist yet. */
    fun fileOf(media: Picture, save: Boolean): File {
        val key = MessageDigest.getInstance("SHA-256").digest((media.key + if (save) "\nsave" else "").toByteArray())
            .joinToString("") { "%02x".format(it) }
        return File(File(folder, key), nameOf(media))
    }

    /** Keeps the folder under its limit, the least recently used first, with each file's folder going once it is empty. */
    fun trim() = trim(folder, LIMIT_BYTES)

    /** The bytes kept now. */
    fun size(): Long = folder.walkTopDown().filter { it.isFile }.sumOf { it.length() }

    fun forget() {
        folder.listFiles()?.forEach { it.deleteRecursively() }
    }

    companion object {
        private const val LIMIT_BYTES = 512L shl 20

        internal fun trim(folder: File, limit: Long) {
            // A file straight in the folder (named by its hash alone, with no folder of its own) is one nothing reads.
            folder.listFiles()?.filter { it.isFile }?.forEach { it.delete() }
            val files = folder.walkTopDown().filter { it.isFile }.toList()
            var total = files.sumOf { it.length() }
            for (file in files.sortedBy { it.lastModified() }) {
                if (total <= limit) break
                total -= file.length()
                file.delete()
                // Only an empty folder is deleted: a file read into it meanwhile keeps it.
                file.parentFile?.takeIf { it != folder }?.delete()
            }
        }

        /** The name another app sees for [media]: the sender's, cleaned, "Attachment" for one of the service's identifiers (ReceivedNames). */
        fun nameOf(media: Picture): String = ReceivedNames.saved(media.attachment.name, media.attachment.mimeType, ::extensionOf)

        /** What a file card calls a file: its name, or what sort of file it is when the name is one of the service's identifiers ("ZIP file"). */
        fun shownOf(name: String?, mime: String?): String = ReceivedNames.shown(name, mime, ::extensionOf)

        /** The type to open [file] as: the declared one, or by its ending when the declared one says nothing. */
        fun viewTypeOf(media: Picture, file: File): String? =
            ReceivedNames.viewType(media.attachment.mimeType, file.name) { MimeTypeMap.getSingleton().getMimeTypeFromExtension(it) }

        private fun extensionOf(type: String): String? = MimeTypeMap.getSingleton().getExtensionFromMimeType(type)
    }
}
