package com.natvlabs.messagelink.live

import android.content.Context
import java.io.File
import java.security.MessageDigest

/**
 * The faces the list last drew, in the app's own no-backup folder (which Android keeps private to it), each under the conversation and person it belongs to
 * with the source it came from. The kept one shows at once the next time, and is replaced only when the service's source has changed: Google names the
 * same face differently in every session, and without this every launch would draw initials and then pop photos in (the PC's ProviderAvatarReader
 * keeps them the same way). A push's notification and the car's list draw them too, with no connection to read them again.
 *
 * Not in the cache folder: Android empties an app's cache when it wants the space, the apps furthest over their cache quota first, and this app's cache
 * holds its photos and clips. Notifications would then draw initials until the list had read each face again. Kept to [LIMIT] files, the least
 * recently drawn going first, trimmed when one is opened.
 */
class FaceCache(context: Context) {
    private val folder = File(context.noBackupFilesDir, "faces").apply { mkdirs() }

    init {
        moveFrom(File(context.cacheDir, "faces"))
        trim()
    }

    /** The face kept for [keepAs]: the source it came from and its bytes; null for none. */
    fun read(keepAs: String): Pair<String, ByteArray>? = try {
        val file = fileOf(keepAs)
        val bytes = file.readBytes()
        // Drawn now: the last to be let go when the folder is trimmed. At most once a day, so drawing the list is not a write per face.
        val now = System.currentTimeMillis()
        if (now - file.lastModified() > DAY_MS) file.setLastModified(now)
        val split = bytes.indexOf('\n'.code.toByte())
        if (split < 0) null else String(bytes, 0, split, Charsets.UTF_8) to bytes.copyOfRange(split + 1, bytes.size)
    } catch (e: Exception) {
        null
    }

    fun write(keepAs: String, source: String, bytes: ByteArray) {
        runCatching {
            val file = fileOf(keepAs)
            val temporary = File(folder, file.name + ".tmp")
            temporary.writeBytes(source.replace('\n', ' ').toByteArray(Charsets.UTF_8) + '\n'.code.toByte() + bytes)
            if (!temporary.renameTo(file)) { file.delete(); temporary.renameTo(file) }
        }
    }

    /** How many faces are kept: a push's diary line says so when it found none for its conversation. */
    fun count(): Int = folder.list()?.count { !it.endsWith(".tmp") } ?: 0

    fun forget() {
        folder.listFiles()?.forEach { it.delete() }
    }

    // Past the limit, back to nine tenths of it.
    private fun trim() {
        val files = folder.listFiles()?.filter { it.isFile && !it.name.endsWith(".tmp") } ?: return
        if (files.size <= LIMIT) return
        files.sortedBy { it.lastModified() }.take(files.size - LIMIT * 9 / 10).forEach { it.delete() }
    }

    // Faces found in the cache folder, moved once (the same file system, so each is a rename), so an update that changes the folder keeps them.
    private fun moveFrom(old: File) {
        if (!old.isDirectory) return
        runCatching {
            old.listFiles()?.forEach { file ->
                val moved = File(folder, file.name)
                if (file.name.endsWith(".tmp") || moved.exists() || !file.renameTo(moved)) file.delete()
            }
            old.delete()
        }
    }

    // A one-way name: the folder says nothing of who is in it.
    private fun fileOf(keepAs: String) =
        File(folder, MessageDigest.getInstance("SHA-256").digest(keepAs.toByteArray()).joinToString("") { "%02x".format(it) })

    private companion object {
        // Faces are a few kilobytes each: some thousands of them are a few megabytes, a list of 2,000 conversations and a group's members.
        const val LIMIT = 4000
        const val DAY_MS = 24L * 60 * 60 * 1000
    }
}
