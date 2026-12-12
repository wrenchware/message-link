package com.natvlabs.messagelink.live

import android.content.Context
import java.io.File
import java.security.MessageDigest

/**
 * The pictures conversations drew, in the app's own cache folder (which Android keeps private to it) under one-way names, so a conversation seen before
 * draws its photos at once after the app was ended, without reading them from the server again, as the PC's media cache does (30 days there, renewed on
 * each read). At most [LIMIT] bytes: the least recently drawn go first. Android may clear the folder; then pictures are read again.
 */
class PictureFiles(context: Context) {
    private val folder = File(context.cacheDir, "pictures").apply { mkdirs() }
    @Volatile private var since = 0L

    fun read(key: String): ByteArray? = try {
        val file = fileOf(key)
        if (!file.isFile) null else file.readBytes().also { file.setLastModified(System.currentTimeMillis()) }
    } catch (e: Exception) {
        null
    }

    /** Whether a picture is kept under [key], without reading it or counting it as drawn. */
    fun has(key: String): Boolean = runCatching { fileOf(key).isFile }.getOrDefault(false)

    fun write(key: String, bytes: ByteArray) {
        if (bytes.isEmpty() || bytes.size > LIMIT / 16) return
        runCatching {
            val file = fileOf(key)
            val temporary = File(folder, file.name + ".tmp")
            temporary.writeBytes(bytes)
            if (!temporary.renameTo(file)) { file.delete(); temporary.renameTo(file) }
        }
        // Trimmed every few megabytes written, not on every write.
        since += bytes.size
        if (since > TRIM_EVERY) { since = 0; trim() }
    }

    fun forget() {
        folder.listFiles()?.forEach { it.delete() }
    }

    /** What the pictures kept take on the phone. */
    fun size(): Long = folder.listFiles()?.sumOf { it.length() } ?: 0

    private fun trim() {
        val files = folder.listFiles()?.filter { it.isFile } ?: return
        var total = files.sumOf { it.length() }
        if (total <= LIMIT) return
        for (file in files.sortedBy { it.lastModified() }) {
            if (total <= LIMIT * 3 / 4) break
            total -= file.length()
            file.delete()
        }
    }

    private fun fileOf(key: String) =
        File(folder, MessageDigest.getInstance("SHA-256").digest(key.toByteArray()).joinToString("") { "%02x".format(it) })

    private companion object {
        const val LIMIT = 256L * 1024 * 1024
        const val TRIM_EVERY = 8L * 1024 * 1024
    }
}
