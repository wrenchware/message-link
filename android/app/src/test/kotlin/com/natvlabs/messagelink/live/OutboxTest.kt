package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Status
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.MessageAttachment
import com.natvlabs.messagelink.protocol.MessageDelivery
import org.junit.Assert.assertEquals
import org.junit.Test
import java.time.Duration
import java.time.Instant

/** The outbox's matching, rule by rule: each row is the sends, the server's copies and the aliases held, and which copy each send gets. */
class OutboxTest {
    private val chat = "google:sample"
    private val at: Instant = Instant.parse("2026-11-21T12:00:00Z")
    private val window: Duration = Duration.ofMinutes(2)

    private fun words(local: String, text: String = "hi", receipt: String? = null, status: Status = Status.Sending, known: Set<String> = emptySet(), asked: Boolean = true) =
        OutboxSend(local, chat, text, at, status, receiptId = receipt, asked = asked, known = known)
    private fun copy(id: String, text: String? = "hi", seconds: Long = 1, pending: String? = null, out: Boolean = true, chatId: String = chat,
                     attachments: List<MessageAttachment> = emptyList(), deleted: Boolean = false, sendState: String? = null) =
        ChatMessage(id = id, chatId = chatId, timestamp = at.plusSeconds(seconds), text = text, isOutgoing = out, pendingId = pending, attachments = attachments,
            isDeleted = deleted, delivery = MessageDelivery(sendState = sendState))
    private fun photos(n: Int) = List(n) { MessageAttachment(name = "p$it.jpg", type = "img", id = "a$it", mimeType = "image/jpeg") }

    private class Case(val name: String, val sends: List<OutboxSend>, val server: List<ChatMessage>, val expected: Map<String, String?>,
                       val aliases: Map<String, String> = emptyMap())

    private val cases = listOf(
        Case("receipt id", listOf(words("local:1", receipt = "r1")), listOf(copy("r1", text = "other words", seconds = 900)), mapOf("local:1" to "r1")),
        Case("pendingId names the receipt", listOf(words("local:1", receipt = "p1")), listOf(copy("real", text = null, pending = "p1")), mapOf("local:1" to "real")),
        Case("receipt even when Failed", listOf(words("local:1", receipt = "r1", status = Status.Failed)), listOf(copy("r1")), mapOf("local:1" to "r1")),
        Case("receipt before words", listOf(words("local:1", receipt = "r1")), listOf(copy("words"), copy("r1")), mapOf("local:1" to "r1")),
        Case("words, 5 s before", listOf(words("local:1")), listOf(copy("c", seconds = -5)), mapOf("local:1" to "c")),
        Case("words, more than 5 s before", listOf(words("local:1")), listOf(copy("c", seconds = -6)), mapOf("local:1" to null)),
        Case("words, just inside the window", listOf(words("local:1")), listOf(copy("c", seconds = 119)), mapOf("local:1" to "c")),
        Case("words, at the window's end", listOf(words("local:1")), listOf(copy("c", seconds = 120)), mapOf("local:1" to "c")),
        Case("words, past the window's end", listOf(words("local:1")), listOf(copy("c", seconds = 121)), mapOf("local:1" to null)),
        Case("words must be the same", listOf(words("local:1")), listOf(copy("c", text = "hello")), mapOf("local:1" to null)),
        Case("words: incoming never", listOf(words("local:1")), listOf(copy("c", out = false)), mapOf("local:1" to null)),
        Case("words: another conversation never", listOf(words("local:1")), listOf(copy("c", chatId = "google:other")), mapOf("local:1" to null)),
        Case("words: Failed never", listOf(words("local:1", status = Status.Failed)), listOf(copy("c")), mapOf("local:1" to null)),
        Case("words: not asked yet", listOf(words("local:1", asked = false)), listOf(copy("c")), mapOf("local:1" to null)),
        Case("words: held before Send", listOf(words("local:1", known = setOf("c"))), listOf(copy("c")), mapOf("local:1" to null)),
        Case("words: shown as another send's", listOf(words("local:1")), listOf(copy("c")), mapOf("local:1" to null), aliases = mapOf("c" to "local:0")),
        Case("words: shown as its own", listOf(words("local:1")), listOf(copy("c")), mapOf("local:1" to "c"), aliases = mapOf("c" to "local:1")),
        Case("words: shown as another's by pendingId", listOf(words("local:1")), listOf(copy("c", pending = "p")), mapOf("local:1" to null), aliases = mapOf("p" to "local:0")),
        Case("one copy never claimed twice", listOf(words("local:1"), words("local:2")), listOf(copy("c")), mapOf("local:1" to "c", "local:2" to null)),
        Case("two sends, two copies, in order", listOf(words("local:1"), words("local:2")), listOf(copy("c1"), copy("c2")), mapOf("local:1" to "c1", "local:2" to "c2")),
        Case("a receipt's claim stops later words", listOf(words("local:1", receipt = "c"), words("local:2")), listOf(copy("c")), mapOf("local:1" to "c", "local:2" to null)),
        // An album or a file goes by its receipt only: never by its photos or its kind of file.
        Case("album, no receipt: never by as many photos", listOf(OutboxSend("local:1", chat, "", at, Status.Sending, albumSize = 3, asked = true)),
            listOf(copy("c", text = null, attachments = photos(3))), mapOf("local:1" to null)),
        Case("album: too few photos", listOf(OutboxSend("local:1", chat, "", at, Status.Sending, albumSize = 3, asked = true)),
            listOf(copy("c", text = null, attachments = photos(2))), mapOf("local:1" to null)),
        Case("album: Failed never", listOf(OutboxSend("local:1", chat, "", at, Status.Failed, albumSize = 2, asked = true)),
            listOf(copy("c", text = null, attachments = photos(2))), mapOf("local:1" to null)),
        Case("album: another send's receipt excluded", listOf(OutboxSend("local:1", chat, "", at, Status.Sending, albumSize = 2, asked = true), words("local:2", receipt = "c")),
            listOf(copy("c", text = null, attachments = photos(2))), mapOf("local:1" to null, "local:2" to "c")),
        Case("album: another send's receipt by pendingId excluded", listOf(OutboxSend("local:1", chat, "", at, Status.Sending, albumSize = 2, asked = true), words("local:2", receipt = "p", status = Status.Failed)),
            listOf(copy("c", text = null, pending = "p", attachments = photos(2))), mapOf("local:1" to null, "local:2" to "c")),
        Case("album receipt: waits for every photo", listOf(OutboxSend("local:1", chat, "", at, Status.Sending, receiptId = "r", albumSize = 3)),
            listOf(copy("r", text = null, attachments = photos(2))), mapOf("local:1" to null)),
        Case("album receipt: complete", listOf(OutboxSend("local:1", chat, "", at, Status.Sending, receiptId = "r", albumSize = 3)),
            listOf(copy("r", text = null, attachments = photos(3))), mapOf("local:1" to "r")),
        Case("album receipt: a failed copy ends it", listOf(OutboxSend("local:1", chat, "", at, Status.Sending, receiptId = "r", albumSize = 3)),
            listOf(copy("r", text = null, attachments = photos(1), sendState = "failed_generic")), mapOf("local:1" to "r")),
        Case("album receipt: a deleted copy ends it", listOf(OutboxSend("local:1", chat, "", at, Status.Sending, receiptId = "r", albumSize = 3)),
            listOf(copy("r", text = null, deleted = true)), mapOf("local:1" to "r")),
        Case("file, no receipt: never by the same kind", listOf(OutboxSend("local:1", chat, "", at, Status.Sending, fileKind = "video", asked = true)),
            listOf(copy("c", text = null, attachments = listOf(MessageAttachment(type = "video", mimeType = "video/mp4")))), mapOf("local:1" to null)),
        // The same cases as the PC's outbox checks.
        Case("an Unknown album beside another device's larger album", listOf(OutboxSend("local:1", chat, "", at, Status.Unknown, albumSize = 2, asked = true)),
            listOf(copy("c", text = null, attachments = photos(3))), mapOf("local:1" to null)),
        Case("an Unknown file beside an outgoing file of the same kind", listOf(OutboxSend("local:1", chat, "", at, Status.Unknown, fileKind = "image", asked = true)),
            listOf(copy("c", text = null, attachments = photos(1))), mapOf("local:1" to null)),
        Case("an album matched by its journal receipt settles", listOf(OutboxSend("local:1", chat, "", at, Status.Sending, receiptId = "r", albumSize = 2, asked = true)),
            listOf(copy("r", text = null, attachments = photos(2))), mapOf("local:1" to "r")),
        Case("identical words sent twice show twice", listOf(words("local:1"), words("local:2")), listOf(copy("c")), mapOf("local:1" to "c", "local:2" to null)),
        Case("words matching a row held before Send are not taken", listOf(words("local:1", known = setOf("c"))), listOf(copy("c")), mapOf("local:1" to null)),
        Case("file: another kind", listOf(OutboxSend("local:1", chat, "", at, Status.Sending, fileKind = "video", asked = true)),
            listOf(copy("c", text = null, attachments = photos(1))), mapOf("local:1" to null)),
        Case("file: not by words", listOf(OutboxSend("local:1", chat, "hi", at, Status.Sending, fileKind = "image", asked = true)),
            listOf(copy("c")), mapOf("local:1" to null)),
        Case("file: Failed never", listOf(OutboxSend("local:1", chat, "", at, Status.Failed, fileKind = "image", asked = true)),
            listOf(copy("c", text = null, attachments = photos(1))), mapOf("local:1" to null)),
        Case("file: outside the window", listOf(OutboxSend("local:1", chat, "", at, Status.Sending, fileKind = "image", asked = true)),
            listOf(copy("c", text = null, seconds = 120, attachments = photos(1))), mapOf("local:1" to null)),
        Case("file: another send's receipt excluded", listOf(OutboxSend("local:1", chat, "", at, Status.Sending, fileKind = "image", asked = true), words("local:2", receipt = "c", status = Status.Failed)),
            listOf(copy("c", text = null, attachments = photos(1))), mapOf("local:1" to null, "local:2" to "c")),
    )

    @Test fun eachRuleMatchesAsTheTableSays() {
        val failures = cases.mapNotNull { case ->
            val result = Outbox.match(case.sends, case.server, case.aliases, window)
            val got = case.sends.associate { send -> send.localId to result.matches.firstOrNull { it.localId == send.localId }?.copy?.id }
            if (got == case.expected) null else "${case.name}: expected ${case.expected}, got $got"
        }
        assertEquals("", failures.joinToString("\n"))
    }

    @Test fun aMatchedCopyIsShownUnderItsSendAndArrives() {
        val result = Outbox.match(listOf(words("local:1", receipt = "p")), listOf(copy("real", pending = "p")), emptyMap(), window)
        assertEquals(mapOf("real" to "local:1", "p" to "local:1"), result.aliases)
        assertEquals(setOf("local:1"), result.arrived)
    }

    @Test fun anAliasAlreadyHeldIsKept() {
        // A copy matched by its receipt keeps the row id it was shown under before (aliases put only where absent).
        val result = Outbox.match(listOf(words("local:1", receipt = "c")), listOf(copy("c")), mapOf("c" to "local:0"), window)
        assertEquals(emptyMap<String, String>(), result.aliases)
        assertEquals(setOf("local:1"), result.arrived)
    }

    private fun perPhoto(status: Status = Status.Sending) = OutboxSend("local:a", "messenger:sample", "", at, status, receiptIds = listOf("r0", "r1", "r2"), albumSize = 3)
    private fun tile(id: String, pending: String? = null) = copy(id, text = null, chatId = "messenger:sample", pending = pending, attachments = photos(1))

    @Test fun aPerPhotoAlbumArrivesOnlyWithEveryPhoto() {
        val partial = Outbox.match(listOf(perPhoto()), listOf(tile("r2"), tile("x0", pending = "r0")), emptyMap(), window)
        val match = partial.matches.single()
        assertEquals(listOf("x0", null, "r2"), match.tiles!!.map { it?.id })
        assertEquals(emptySet<String>(), partial.arrived)
        // Each copy is shown under its tile's id at once, though the album has not arrived.
        assertEquals(mapOf("x0" to "local:a", "r0" to "local:a", "r2" to "local:a${ALBUM_PART}2"), partial.aliases)
        assertEquals(setOf("r0", "r1", "r2"), partial.behind)

        val complete = Outbox.match(listOf(perPhoto()), listOf(tile("r2"), tile("r1"), tile("r0")), emptyMap(), window)
        assertEquals(listOf("r0", "r1", "r2"), complete.matches.single().tiles!!.map { it?.id })
        assertEquals(setOf("local:a"), complete.arrived)
        assertEquals(emptySet<String>(), complete.behind)
    }

    @Test fun aPerPhotoAlbumPastItsLastLookupHidesNothing() {
        val result = Outbox.match(listOf(perPhoto(Status.Unconfirmed)), listOf(tile("r0")), emptyMap(), window)
        assertEquals(emptySet<String>(), result.arrived)
        assertEquals(emptySet<String>(), result.behind)
    }

    @Test fun aPerPhotoAlbumsCopyIsNotTakenByALaterSend() {
        val later = OutboxSend("local:f", "messenger:sample", "", at, Status.Sending, fileKind = "image", asked = true)
        val result = Outbox.match(listOf(perPhoto(), later), listOf(tile("r0")), emptyMap(), window)
        assertEquals(null, result.matches.firstOrNull { it.localId == "local:f" })
    }

    @Test fun aPerPhotoAlbumOverwritesAnAliasHeld() {
        val result = Outbox.match(listOf(perPhoto()), listOf(tile("r1")), mapOf("r1" to "local:old"), window)
        assertEquals(mapOf("r1" to "local:a${ALBUM_PART}1"), result.aliases)
    }
}
