package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.OutgoingFile
import com.natvlabs.messagelink.model.Picture
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.MediaChunk
import com.natvlabs.messagelink.protocol.MediaReadParams
import com.natvlabs.messagelink.protocol.MessageAttachment
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant

/** The phone's own pixels (OwnPixels), through its calls alone: an in-memory media.read, no inbox. Run by android/Test-Protocol.ps1. */
class OwnPixelsTest {
    private val chat = "gmessages:sam"
    private val at = Instant.parse("2026-11-30T12:00:00Z")
    private val photo = OutgoingFile("garden.jpg", "image/jpeg", ByteArray(64) { 7 }, 640, 480)

    /** The server's media, each attachment by id: read [chunk] bytes at a time, with every read it was asked. */
    private class Media(val files: Map<String, ByteArray>, val chunk: Int = 16, val total: (ByteArray) -> Long = { it.size.toLong() }) : MediaRead {
        val asked = ArrayList<MediaReadParams>()
        override suspend fun read(params: MediaReadParams): MediaChunk {
            asked += params
            val bytes = files[params.attachment.id] ?: ByteArray(0)
            val part = bytes.copyOfRange(minOf(params.offset.toInt(), bytes.size), minOf(params.offset.toInt() + chunk, bytes.size))
            return MediaChunk(java.util.Base64.getEncoder().encodeToString(part), total(bytes))
        }
    }

    private fun send(local: String, file: OutgoingFile? = null, album: List<Pair<String, OutgoingFile>>? = null) =
        PendingSend(local, chat, "", null, at, "op-$local", file = file, album = album)

    private fun copy(id: String, vararg attachments: MessageAttachment) = ChatMessage(id = id, chatId = chat, isOutgoing = true, attachments = attachments.toList())

    private fun img(id: String, name: String? = null, preview: Boolean = true) =
        MessageAttachment(name = name, type = "img", mimeType = "image/jpeg", id = id, availability = if (preview) "preview" else null)

    /** A sent photo's copy, its key renamed as Google's upload settles, keeps the phone's sharp pixels under each key and never reads as a preview. */
    @Test
    fun aKeyRenamedAsTheUploadSettlesStaysSharp() {
        val pixels = OwnPixels(Media(emptyMap()))
        pixels.hold("local:1", photo)
        pixels.matched(send("local:1", photo), OutboxMatch("local:1", copy("m1", img("k1"))))
        assertArrayEquals(photo.bytes, pixels.bytesOf("k1"))
        assertNull(pixels.dressed(copy("m1", img("k1"))).attachments.single().availability)
        val renamed = pixels.dressed(copy("m1", img("k2")))
        assertNull("the second key is drawn from the phone too", renamed.attachments.single().availability)
        assertArrayEquals(photo.bytes, pixels.bytesOf("k2"))
        assertArrayEquals(photo.bytes, pixels.bytesOf("k2#inline"))
    }

    /**
     * A file kept on the shelf (a refused Send later's) is read from it each time its row is drawn or opened, never from the server: a photo's
     * bytes, a clip's still and never the clip whole for drawing, the whole file to open. Its row gone, nothing more is read.
     */
    @Test
    fun aShelvedFileIsReadFromTheShelfWhenNeeded() = runBlocking {
        val media = Media(emptyMap())
        val pixels = OwnPixels(media)
        val clip = OutgoingFile("walk.mp4", "video/mp4", ByteArray(96) { 3 }, 1280, 720, thumbnail = ByteArray(8) { 1 })
        var files = 0
        var stills = 0
        fun shelf(file: OutgoingFile) = object : ShelvedFile {
            override suspend fun file(): OutgoingFile { files++; return file }
            override suspend fun still(): ByteArray? { stills++; return file.thumbnail }
        }
        pixels.shelve("local:photo", shelf(photo))
        pixels.shelve("local:clip", shelf(clip))
        assertNull("nothing held in memory", pixels.own(Picture("local:photo", img("local:photo"))))
        assertArrayEquals(photo.bytes, pixels.picture(Picture("local:photo", img("local:photo")), inline = true))
        val still = MessageAttachment(name = "walk.mp4", type = "video", mimeType = "video/mp4", id = "local:clip")
        assertArrayEquals(clip.thumbnail, pixels.picture(Picture("local:clip", still), inline = true))
        val into = java.io.File.createTempFile("shelved", ".mp4")
        try {
            assertTrue(pixels.download(Picture("local:clip", still), into, save = true))
            assertArrayEquals(clip.bytes, into.readBytes())
        } finally { into.delete() }
        assertEquals("the photo drawn and the clip opened read whole; the clip drawn read only its still", listOf(2, 1), listOf(files, stills))
        assertTrue("never asked of the server", media.asked.isEmpty())
        pixels.forget(send("local:clip", clip))
        val gone = java.io.File.createTempFile("shelved", ".mp4")
        try { assertFalse(pixels.download(Picture("local:clip", still), gone, save = true)) } finally { gone.delete() }
        assertEquals(listOf(2, 1), listOf(files, stills))
    }

    /** A copy that arrives without its shape takes the one measured when the photo was picked. */
    @Test
    fun aCopyWithoutItsShapeTakesThePhonesMeasure() {
        val pixels = OwnPixels(Media(emptyMap()))
        pixels.hold("local:1", photo)
        pixels.matched(send("local:1", photo), OutboxMatch("local:1", copy("m1", img("k1", preview = false))))
        val shown = pixels.dressed(copy("m1", img("k1", preview = false))).attachments.single()
        assertEquals(640.0, shown.width)
        assertEquals(480.0, shown.height)
    }

    /** Only the last eight sends keep their pixels by copy id: the oldest goes first, and its photo come back under a new key is the service's. */
    @Test
    fun recentSendsKeepTheirPixelsOldestGoingFirst() {
        val pixels = OwnPixels(Media(emptyMap()))
        for (i in 0..OwnPixels.RECENT_SENDS) {
            pixels.hold("local:$i", photo)
            pixels.matched(send("local:$i", photo), OutboxMatch("local:$i", copy("m$i", img("k$i"))))
        }
        assertEquals("preview", pixels.dressed(copy("m0", img("k0-renamed"))).attachments.single().availability)
        assertNull(pixels.bytesOf("k0-renamed"))
        assertNull(pixels.dressed(copy("m1", img("k1-renamed"))).attachments.single().availability)
    }

    /** At most [OwnPixels.SENT_KEYS] keys are remembered as the phone's own: past that, the oldest reads as the service says again. */
    @Test
    fun theKeysDrawnFromThePhoneAreCapped() {
        val pixels = OwnPixels(Media(emptyMap()))
        val file = OutgoingFile("a.jpg", "image/jpeg", ByteArray(1))
        for (i in 0..OwnPixels.SENT_KEYS) { pixels.hold("s$i", file); pixels.release("s$i", file) }
        assertEquals("preview", pixels.dressed(copy("x", img("s0"))).attachments.single().availability)
        assertNull(pixels.dressed(copy("y", img("s1"))).attachments.single().availability)
    }

    /** An album's photos are matched by name, in order: renamed by the service, none is guessed. */
    @Test
    fun anAlbumIsMatchedByName() {
        val second = OutgoingFile("pond.jpg", "image/jpeg", ByteArray(32) { 9 })
        val album = listOf("local:1" to photo, "local:1#2" to second)
        val pixels = OwnPixels(Media(emptyMap()))
        pixels.matched(send("local:1", photo, album), OutboxMatch("local:1", copy("m1", img("a", "garden.jpg"), img("b", "pond.jpg"))))
        assertArrayEquals(photo.bytes, pixels.bytesOf("a"))
        assertArrayEquals(second.bytes, pixels.bytesOf("b"))
        val renamed = OwnPixels(Media(emptyMap()))
        renamed.matched(send("local:1", photo, album), OutboxMatch("local:1", copy("m1", img("a", "IMG_1.jpg"), img("b", "IMG_2.jpg"))))
        assertNull(renamed.bytesOf("a"))
        assertNull(renamed.bytesOf("b"))
    }

    /** A recording's still is the frame made while it was picked: drawn for its row, and under the copy's key once matched; its bytes are never drawn as a picture. */
    @Test
    fun aRecordingsPosterIsItsStill() {
        val still = ByteArray(8) { 1 }
        val clip = OutgoingFile("walk.mp4", "video/mp4", ByteArray(96) { 3 }, 1280, 720, thumbnail = still)
        val pixels = OwnPixels(Media(emptyMap()))
        pixels.hold("local:1", clip)
        val video = MessageAttachment(name = "walk.mp4", type = "video", mimeType = "video/mp4", id = "v1")
        assertArrayEquals(still, pixels.own(Picture("local:1", video)))
        assertArrayEquals(still, pixels.posterOf("local:1", clip.bytes))
        pixels.matched(send("local:1", clip), OutboxMatch("local:1", copy("m1", video)))
        assertArrayEquals(still, pixels.bytesOf("v1"))
        pixels.forget(send("local:1", clip))
        assertNull(pixels.own(Picture("local:1", video)))
    }

    /** A picture read from the server comes a chunk at a time, and once read is kept: the second draw asks nothing. */
    @Test
    fun aPictureIsReadInChunksAndKept() = runBlocking {
        val bytes = ByteArray(40) { it.toByte() }
        val media = Media(mapOf("p" to bytes))
        val pixels = OwnPixels(media)
        val picture = Picture("p", img("p"))
        assertArrayEquals(bytes, pixels.picture(picture, inline = true))
        assertEquals(listOf(0L, 16L, 32L), media.asked.map { it.offset })
        assertTrue(media.asked.all { it.inline && !it.save })
        assertArrayEquals(bytes, pixels.picture(picture, inline = true))
        assertEquals(3, media.asked.size)
    }

    /** The caps that keep the phone's pixels in bounds: eight recent sends, five hundred keys, a picture cache of 48 MiB keeping nothing over a sixth of it. */
    @Test
    fun theCapsAreTheOnesFixedUnder() {
        assertEquals(8, OwnPixels.RECENT_SENDS)
        assertEquals(500, OwnPixels.SENT_KEYS)
        assertEquals(48L shl 20, OwnPixels.PICTURE_CACHE_BYTES)
    }

    /** A picture over a sixth of the cache is not kept, and the least recently drawn go once the rest pass its bound: each is read again. */
    @Test
    fun theCacheKeepsWithinItsBound() = runBlocking {
        val sixth = (OwnPixels.PICTURE_CACHE_BYTES / 6).toInt()
        val files = mapOf("big" to ByteArray(sixth + 1)) + (0..6).associate { "p$it" to ByteArray(sixth) }
        val media = Media(files, chunk = OwnPixels.MEDIA_CHUNK)
        val pixels = OwnPixels(media)
        fun reads(id: String) = media.asked.count { it.attachment.id == id && it.offset == 0L }
        pixels.picture(Picture("big", img("big")), inline = false)
        pixels.picture(Picture("big", img("big")), inline = false)
        assertEquals("over a sixth: read each time", 2, reads("big"))
        for (i in 0..6) pixels.picture(Picture("p$i", img("p$i")), inline = false)
        pixels.picture(Picture("p6", img("p6")), inline = false)
        assertEquals("the newest kept", 1, reads("p6"))
        pixels.picture(Picture("p0", img("p0")), inline = false)
        assertEquals("the oldest gone past 48 MiB", 2, reads("p0"))
    }

    /** A total past MEDIA_LIMIT stops after the first chunk: a picture draws what came, a download of it is no file. */
    @Test
    fun aTotalPastTheLimitStopsAfterOneChunk() = runBlocking {
        val bytes = ByteArray(40) { it.toByte() }
        val huge = Media(mapOf("f" to bytes), total = { OwnPixels.MEDIA_LIMIT + 1 })
        assertArrayEquals(bytes.copyOf(16), OwnPixels(huge).picture(Picture("f", img("f")), inline = false))
        assertEquals(1, huge.asked.size)
        val dir = java.nio.file.Files.createTempDirectory("pixels").toFile()
        try {
            val into = java.io.File(dir, "f.bin")
            assertFalse(OwnPixels(Media(mapOf("f" to bytes), total = { OwnPixels.MEDIA_LIMIT + 1 })).download(Picture("f", img("f")), into, save = true))
            assertFalse(into.exists() || java.io.File(into.path + ".part").exists())
        } finally { dir.deleteRecursively() }
    }

    /** A read that fails is no picture and leaves no file. */
    @Test
    fun aFailedReadIsNothing() = runBlocking {
        val failing = MediaRead { throw java.io.IOException("lost") }
        assertNull(OwnPixels(failing).picture(Picture("f", img("f")), inline = false))
        assertNull(OwnPixels(failing).readWhole(img("f")))
        val dir = java.nio.file.Files.createTempDirectory("pixels").toFile()
        try {
            val into = java.io.File(dir, "f.bin")
            assertFalse(OwnPixels(failing).download(Picture("f", img("f")), into, save = true))
            assertFalse(into.exists() || java.io.File(into.path + ".part").exists())
        } finally { dir.deleteRecursively() }
    }

    /** A scheduled file and a download need every byte: an empty chunk or a short total is no file, and a download leaves nothing behind. */
    @Test
    fun aWholeReadIsWholeOrNothing() = runBlocking {
        val bytes = ByteArray(40) { it.toByte() }
        val whole = Media(mapOf("f" to bytes))
        assertArrayEquals(bytes, OwnPixels(whole).readWhole(img("f")))
        assertTrue(whole.asked.all { it.save })
        assertNull("a chunk that came empty", OwnPixels(Media(mapOf("f" to bytes), total = { 64 })).readWhole(img("f")))
        val dir = java.nio.file.Files.createTempDirectory("pixels").toFile()
        try {
            val into = java.io.File(dir, "f.bin")
            assertTrue(OwnPixels(Media(mapOf("f" to bytes))).download(Picture("f", img("f")), into, save = true))
            assertArrayEquals(bytes, into.readBytes())
            val short = java.io.File(dir, "short.bin")
            assertFalse(OwnPixels(Media(mapOf("f" to bytes), total = { 64 })).download(Picture("f", img("f")), short, save = true))
            assertFalse(short.exists() || java.io.File(short.path + ".part").exists())
        } finally { dir.deleteRecursively() }
    }
}
