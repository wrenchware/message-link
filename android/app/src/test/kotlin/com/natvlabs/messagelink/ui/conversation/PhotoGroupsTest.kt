package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.Person
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.model.Status
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.LocalDateTime

/** Which photos the thread draws as one block (photos sent together), and the block's tiles. */
class PhotoGroupsTest {
    private val start = LocalDateTime.of(2026, 10, 17, 12, 0)
    private val kim = Person("kim", "Kim Lee", 0)
    private val tess = Person("tess", "Tess Morgan", 1)
    private var next = 0

    private fun photo(from: Person?, seconds: Long, caption: String? = null, video: Boolean = false, status: Status? = null, replyTo: String? = null,
        service: Service = Service.Messenger) =
        Message("m${next++}", from == null, from, service, null, Body.Photo(1, caption, video = video), start.plusSeconds(seconds).atZone(java.time.ZoneId.systemDefault()).toInstant(),
            status = status, replyTo = replyTo)

    private fun text(from: Person?, seconds: Long) =
        Message("m${next++}", from == null, from, Service.Messenger, null, Body.Text("hi"), start.plusSeconds(seconds).atZone(java.time.ZoneId.systemDefault()).toInstant())

    private fun sizes(messages: List<Message>) = photoRuns(messages).map { it.size }

    @Test
    fun photosSentTogetherAreOneRun() {
        // Three within seconds, a text, then two more a minute apart each, then one after a longer pause.
        val thread = listOf(photo(kim, 0), photo(kim, 3), photo(kim, 6), text(kim, 10), photo(kim, 20), photo(kim, 80), photo(kim, 200))
        assertEquals(listOf(3, 1, 2, 1), sizes(thread))
    }

    @Test
    fun anotherSenderOrSideStartsAnew() {
        assertEquals(listOf(1, 1, 2), sizes(listOf(photo(kim, 0), photo(tess, 2), photo(null, 4), photo(null, 5))))
    }

    @Test
    fun oneCaptionAGroup() {
        // The phone sends a set with its words on the first photo; a second caption starts another group.
        assertEquals(listOf(3, 1), sizes(listOf(photo(null, 0, caption = "From the crag"), photo(null, 1), photo(null, 2), photo(null, 3, caption = "And this"))))
    }

    @Test
    fun googleMessagesPhotosStandAlone() {
        // As on the PC: Google draws each photo on its own, so the phone does too.
        val google = Service.GoogleMessages
        assertEquals(listOf(1, 1, 1), sizes(listOf(photo(kim, 0, service = google), photo(kim, 1, service = google), photo(kim, 2, service = google))))
    }

    @Test
    fun clipsRepliesAndFailuresStandAlone() {
        assertEquals(listOf(1, 1, 1, 1), sizes(listOf(photo(null, 0), photo(null, 1, video = true), photo(null, 2, status = Status.Failed), photo(null, 3, replyTo = "x"))))
        // Sending and delivered are no reason to split.
        assertEquals(listOf(2), sizes(listOf(photo(null, 0, status = Status.Delivered), photo(null, 1, status = Status.Sending))))
    }

    @Test
    fun aRefusedAlbumStaysOneCollageWithOneRowOfActions() {
        fun refused(send: String, seconds: Long, album: Boolean) = photo(null, seconds, status = Status.Failed)
            .copy(notSent = com.natvlabs.messagelink.model.NotSent("No.", canRetry = true, canEdit = false, sendId = send, album = album))
        // An album's tiles together, and only with each other: not with a photo sent before it, nor with another refused album.
        assertEquals(listOf(1, 3, 2), sizes(listOf(photo(null, 0), refused("a", 1, true), refused("a", 1, true), refused("a", 1, true), refused("b", 2, true), refused("b", 2, true))))
        // Refused photos sent one at a time each keep their own Retry.
        assertEquals(listOf(1, 1), sizes(listOf(refused("c", 0, false), refused("d", 1, false))))
    }

    @Test
    fun theBannerSaysWhatTheServerKeptInThePcsWords() {
        val now = LocalDateTime.of(2026, 11, 19, 15, 0)
        val at = now.withHour(14).withMinute(5).atZone(java.time.ZoneId.systemDefault()).toInstant()
        fun note(refused: Boolean, scheduled: Boolean = false) = com.natvlabs.messagelink.model.SendNote("op", at, refused, scheduled)
        val words = com.natvlabs.messagelink.ui.common.SendNoteWords
        val time = com.natvlabs.messagelink.ui.common.clockTime(now.withHour(14).withMinute(5))
        assertEquals("Message not sent", words.title(listOf(note(true))))
        assertEquals("A message sent at $time was turned down by its service, so nothing was sent. You can send it again.", words.text(listOf(note(true)), now))
        assertEquals("Messages not sent", words.title(listOf(note(true), note(true))))
        assertEquals("2 messages were turned down by their service, so nothing was sent. You can send them again.", words.text(listOf(note(true), note(true)), now))
        // One whose outcome is unknown is never called not sent.
        assertEquals("Message may not have sent", words.title(listOf(note(true), note(false))))
        assertEquals("A scheduled message sent at $time may not have gone through. Check the conversation before sending it again.", words.text(listOf(note(false, scheduled = true)), now))
        assertEquals("yesterday at $time", words.sentWhen(now.minusDays(1).withHour(14).withMinute(5), now))
    }

    @Test
    fun lookAheadUsesSmallerTileStepsAndNarrowBubbleSizes() {
        val single = com.natvlabs.messagelink.ui.common.photoSpace(675, 4f / 3f)
        assertEquals(675, single.width)
        assertEquals(506, single.height)
        assertEquals(768, com.natvlabs.messagelink.ui.common.bucketOf(single.width))
        val tiles = tileLayout(4, single.width, 6)
        assertTrue(tiles.all { com.natvlabs.messagelink.ui.common.bucketOf(it.width) == 384 && com.natvlabs.messagelink.ui.common.bucketOf(it.height) == 384 })
        // A narrow split pane and a tall photo use the same clamp as their actual bubbles.
        val narrow = com.natvlabs.messagelink.ui.common.photoSpace(180, 0.4f)
        assertEquals(180, narrow.width)
        assertEquals(225, narrow.height)
    }

    @Test
    fun tilesFillTheBlockWithEvenGaps() {
        val width = 630
        val gap = 5
        for (count in 2..7) {
            val tiles = tileLayout(count, width, gap)
            assertEquals(minOf(count, MaxTiles), tiles.size)
            val height = tiles.maxOf { it.y + it.height }
            for (tile in tiles) {
                assertTrue(tile.x >= 0 && tile.y >= 0 && tile.x + tile.width <= width && tile.y + tile.height <= height)
                assertEquals(tile.x == 0, tile.start)
                assertEquals(tile.x + tile.width == width, tile.end)
                assertEquals(tile.y == 0, tile.top)
                assertEquals(tile.y + tile.height == height, tile.bottom)
            }
            // No two overlap, and side by side or one above the other they are one gap apart.
            for (a in tiles) for (b in tiles) if (a !== b) {
                val apart = a.x + a.width + gap == b.x || a.y + a.height + gap == b.y || b.x + b.width + gap == a.x || b.y + b.height + gap == a.y
                assertTrue("tiles of $count overlap or sit unevenly: $a $b", apart)
            }
        }
        // Three: one large beside two small.
        val three = tileLayout(3, width, gap)
        assertTrue(three[0].height == three.maxOf { it.y + it.height } && three[0].width > three[1].width)
    }
}
