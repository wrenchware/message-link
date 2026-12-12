package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.Service
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.LocalDateTime

/** What the full-screen viewer pages through: the photos sent, then those of messages kept to send later, as the thread draws them. */
class ViewerPhotosTest {
    private val start = LocalDateTime.of(2026, 11, 30, 12, 0)
    private val startAt = start.atZone(java.time.ZoneId.systemDefault()).toInstant()

    private fun photo(id: String, video: Boolean = false) =
        Message(id, true, null, Service.Messenger, null, Body.Photo(1, video = video), startAt)

    private fun file(id: String) = Message(id, true, null, Service.Messenger, null, Body.File("notes.txt", 1024), startAt)

    private fun text(id: String) = Message(id, true, null, Service.Messenger, null, Body.Text("hi"), startAt)

    private fun kept(id: String, vararg parts: Message) =
        Message(id, true, null, Service.Messenger, null, Body.Text(""), startAt, scheduledFor = start.plusDays(1), scheduledFiles = parts.toList())

    private fun chat(vararg messages: Message) = Chat("messenger:a", "Sample", emptyList(), emptyList(), messages = messages.toList())

    @Test
    fun keptPhotosFollowTheSentOnesInTheThreadsOrder() {
        val photos = viewerPhotos(chat(
            photo("a"), text("b"), file("c"), photo("d", video = true),
            kept("k1", photo("k1#0"), file("k1#1"), photo("k1#2")),
            kept("k2", photo("k2#0")),
        ))
        assertEquals(listOf("a", "d", "k1#0", "k1#2", "k2#0"), photos.all.map { it.id })
    }

    @Test
    fun onlyKeptPhotosAreKept() {
        val photos = viewerPhotos(chat(photo("a"), kept("k1", photo("k1#0"))))
        assertFalse(photos.kept(photos.all[0]))
        assertTrue(photos.kept(photos.all[1]))
        // The header says when it goes, from the row it goes with.
        assertEquals(null, photos.keptIn(photos.all[0])?.id)
        assertEquals("k1", photos.keptIn(photos.all[1])?.id)
    }

    @Test
    fun earlierPhotosAreOnlyThoseOfAnEarlierPage() {
        // Open on the first kept photo with no sent photo loaded; meanwhile a message kept for sooner is scheduled before it, and no page came.
        assertEquals(-1, viewerPhotos(chat(kept("k0", photo("k0#0")), kept("k1", photo("k1#0")))).earlierThan("k1#0"))
        // A page brought sent photos: the newest of them, past the kept one scheduled meanwhile.
        assertEquals(1, viewerPhotos(chat(photo("a"), photo("b"), kept("k0", photo("k0#0")), kept("k1", photo("k1#0")))).earlierThan("k1#0"))
        assertEquals(0, viewerPhotos(chat(photo("a"), photo("b"))).earlierThan("b"))
        assertEquals(-1, viewerPhotos(chat(photo("a"))).earlierThan("a"))
    }
}
