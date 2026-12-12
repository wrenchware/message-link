@file:OptIn(kotlinx.serialization.ExperimentalSerializationApi::class)

package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.FeedPosition
import com.natvlabs.messagelink.protocol.WireJson
import kotlinx.serialization.json.decodeFromStream
import kotlinx.serialization.json.encodeToStream
import org.junit.Assert.assertEquals
import org.junit.Assert.assertSame
import org.junit.Test
import java.io.ByteArrayOutputStream
import java.time.Instant
import java.util.zip.GZIPInputStream
import java.util.zip.GZIPOutputStream

/** What a push keeps in the head alone, and how the whole copy reads it back (InboxCache.keepPushed). Run by android/Test-Protocol.ps1. */
class KeptHeadTest {
    private fun row(id: String, at: String, unread: Int = 0) = ChatSummary(
        id = id, accountId = "google-direct:sample", title = "Synthetic $id", lastActivity = Instant.parse(at), unreadCount = unread,
        preview = ChatMessage(id = "message-$id", chatId = id, senderId = "someone", timestamp = Instant.parse(at), text = "Words $id"),
    )

    private val whole = Remembered(
        listOf(row("a", "2026-10-26T10:00:00Z"), row("b", "2026-10-25T10:00:00Z"), row("c", "2026-10-01T10:00:00Z")),
        feed = FeedPosition("e", 10), listRevision = "r1", copy = "copy-1",
    )

    /** Cutting a head, pushing onto it and reading it back over the whole copy carry every field they do not change themselves. */
    @Test
    fun everyFieldIsCarried() {
        val full = whole.copy(
            shared = mapOf("k" to kotlinx.serialization.json.JsonPrimitive(1)), position = com.natvlabs.messagelink.protocol.SharedPosition("s", 2), profile = "p",
            messengerScope = "m", revs = mapOf("k" to 2L), owed = listOf("b"), savedScopes = mapOf("a" to "s"),
        )
        val head = InboxMemory.headOf(full)
        assertEquals(full.copy(chats = head.chats), head)
        val pushed = InboxMemory.pushedOnto(head, row("d", "2026-10-27T10:00:00Z"))
        assertEquals(head.copy(chats = pushed.chats, pushed = listOf("d")), pushed)
        val read = InboxMemory.overlaid(full, pushed)
        assertEquals(pushed.copy(chats = read.chats, pushed = emptyList()), read)
    }

    /** A pushed row is newest in the head, and comes back over the whole copy's own row as the copy's own. */
    @Test
    fun aPushedRowComesBackOverTheWholeCopy() {
        val pushed = row("c", "2026-10-26T12:00:00Z", unread = 1)
        val head = InboxMemory.pushedOnto(InboxMemory.headOf(whole), pushed)
        assertEquals(listOf("c", "a", "b"), head.chats.map { it.id })
        assertEquals(listOf("c"), head.pushed)
        assertEquals("copy-1", head.copy)

        val read = InboxMemory.overlaid(whole, head)
        assertEquals(listOf("a", "b", "c"), read.chats.map { it.id })
        assertEquals(1, read.chats.single { it.id == "c" }.unreadCount)
        assertEquals(emptyList<String>(), read.pushed)
        assertEquals("r1", read.listRevision)
    }

    /**
     * The head holds the rows the list shows first, which go by the list's time (InboxOrder): a conversation whose list time is newest stays in it,
     * though its preview is older than every other row's.
     */
    @Test
    fun theHeadKeepsTheNewestByTheListsTime() {
        val rows = (1..InboxMemory.HEAD_ROWS).map { row("r$it", Instant.parse("2026-10-01T00:00:00Z").plusSeconds(it * 60L).toString()) }
        val newest = row("newest", "2026-11-01T00:00:00Z").let { it.copy(preview = it.preview!!.copy(timestamp = Instant.parse("2026-09-01T00:00:00Z"))) }
        val head = InboxMemory.headOf(Remembered(rows + newest))
        assertEquals(InboxMemory.HEAD_ROWS, head.chats.size)
        assertEquals("newest", head.chats.first().id)
        assertEquals("newest", InboxMemory.pushedOnto(head, rows.last()).chats.first().id)
    }

    /** A conversation the whole copy never held is added, and a catch-up's place in the feed, kept in the head alone, is the one read back. */
    @Test
    fun theHeadAddsNewRowsAndItsPlaceInTheFeed() {
        val head = InboxMemory.headOf(whole).let { Remembered(it.chats, feed = FeedPosition("e", 14), copy = it.copy) }
        val read = InboxMemory.overlaid(whole, InboxMemory.pushedOnto(head, row("new", "2026-10-26T13:00:00Z", unread = 1)))
        assertEquals(listOf("a", "b", "c", "new"), read.chats.map { it.id })
        assertEquals(FeedPosition("e", 14), read.feed)
    }

    /** A head cut from another copy (a write cut off between the two files) and a head with nothing pushed change nothing. */
    @Test
    fun aHeadOfAnotherCopyAddsNothing() {
        val other = Remembered(whole.chats, whole.shared, whole.position, feed = FeedPosition("e", 99), copy = "copy-0")
        assertSame(whole, InboxMemory.overlaid(whole, InboxMemory.pushedOnto(other, row("c", "2026-10-26T12:00:00Z", unread = 1))))
        assertSame(whole, InboxMemory.overlaid(whole, Remembered(whole.chats)))
        assertSame(whole, InboxMemory.overlaid(whole, null))
        assertSame(whole.chats, InboxMemory.overlaid(whole, InboxMemory.headOf(whole)).chats)
    }

    /**
     * A catch-up finds each row without opening the whole copy while it is the copy the catch-up began from (InboxCache.keepRefreshed): the head's own
     * row, a pushed one, or the basis's for a row outside the head. Written again since, or with no basis, only the whole copy can say.
     */
    @Test
    fun aCatchUpFindsRowsOutsideTheHeadInItsBasis() {
        val head = Remembered(whole.chats.take(2), copy = "copy-1")
        val basis = InboxMemory.overlaid(whole, head)
        assertEquals(whole.chats[0], InboxMemory.rowOf(head, basis, "a")!!.row)
        assertEquals(whole.chats[2], InboxMemory.rowOf(head, basis, "c")!!.row)
        assertEquals(null, InboxMemory.rowOf(head, basis, "never")!!.row)
        // A push meanwhile puts the row in the head: the catch-up sees it is newer than what it read.
        val pushed = row("c", "2026-10-26T12:00:00Z", unread = 1)
        assertEquals(pushed, InboxMemory.rowOf(InboxMemory.pushedOnto(head, pushed), basis, "c")!!.row)
        // The screens wrote the whole copy again, or a head from before copies were marked: the whole copy is read.
        assertEquals(null, InboxMemory.rowOf(Remembered(head.chats, copy = "copy-2"), basis, "c"))
        assertEquals(null, InboxMemory.rowOf(Remembered(head.chats), basis, "c"))
        assertEquals(null, InboxMemory.rowOf(head, null, "c"))
        assertEquals(whole.chats[1], InboxMemory.rowOf(head, null, "b")!!.row)
    }

    /** The whole copy, written and read through the zip as it is encoded (InboxCache.seal and open), comes back the same; one written as text still reads. */
    @Test
    fun theStreamedCopyReadsBack() {
        val big = Remembered((0 until 15_000).map { row("chat-$it", "2026-10-26T10:00:00Z") }, feed = FeedPosition("e", 3), copy = "copy-2")
        val streamed = ByteArrayOutputStream().also { out -> GZIPOutputStream(out).use { WireJson.encodeToStream(Remembered.serializer(), big, it) } }.toByteArray()
        val back = GZIPInputStream(streamed.inputStream()).use { WireJson.decodeFromStream(Remembered.serializer(), it) }
        assertEquals(big.chats, back.chats)
        assertEquals("copy-2", back.copy)

        val text = ByteArrayOutputStream().also { out -> GZIPOutputStream(out).use { it.write(WireJson.encodeToString(Remembered.serializer(), big).toByteArray()) } }.toByteArray()
        val old = GZIPInputStream(text.inputStream()).use { WireJson.decodeFromStream(Remembered.serializer(), it) }
        assertEquals(big.chats, old.chats)
    }
}
