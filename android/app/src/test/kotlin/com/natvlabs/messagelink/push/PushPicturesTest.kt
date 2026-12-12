package com.natvlabs.messagelink.push

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.HistoryChange
import com.natvlabs.messagelink.protocol.HistoryFeedResult
import com.natvlabs.messagelink.protocol.MessageAttachment
import org.junit.Assert.assertEquals
import org.junit.Test

class PushPicturesTest {
    private fun photo(id: String, type: String = "img", availability: String? = null, link: String? = null, mime: String? = "image/jpeg") =
        MessageAttachment(type = type, id = id, availability = availability, link = link, mimeType = mime)

    private fun change(chatId: String, vararg messages: ChatMessage) = HistoryChange(chatId = chatId, messages = messages.toList())

    // A photo that came by push is read ahead, so its conversation does not open on a grey tile.
    @Test fun someoneElsesPhotosAreReadAhead() {
        val result = HistoryFeedResult(changes = listOf(
            change("google-direct:1", ChatMessage(attachments = listOf(photo("a"), photo("b")))),
            change("messenger:2", ChatMessage(attachments = listOf(photo("c")))),
            change("gvoice:3", ChatMessage(attachments = listOf(photo("d")))),
        ))
        assertEquals(listOf("a", "b", "c", "d"), PushPictures.wanted(result).map { it.id })
    }

    @Test fun whatIsNotAPhotoOfSomeoneElsesIsLeft() {
        val result = HistoryFeedResult(changes = listOf(
            // Instagram's background reads are budgeted.
            change("instagram:1", ChatMessage(attachments = listOf(photo("ig")))),
            change("google-direct:1",
                ChatMessage(isOutgoing = true, attachments = listOf(photo("mine"))),
                ChatMessage(isDeleted = true, attachments = listOf(photo("gone"))),
                ChatMessage(attachments = listOf(
                    photo("clip", type = "video"), photo("gif-clip", mime = "video/mp4"), photo("preview", availability = "preview"),
                    photo("card", link = "https://example.com/"), photo("voice", type = "audio"), MessageAttachment(type = "img"),
                )),
            ),
        ))
        assertEquals(emptyList<String>(), PushPictures.wanted(result).map { it.id })
    }

    @Test fun aFewAtMostAndEachOnce() {
        val many = (1..10).map { photo("p$it") }
        val result = HistoryFeedResult(changes = listOf(change("google-direct:1", ChatMessage(attachments = many), ChatMessage(attachments = many))))
        assertEquals((1..6).map { "p$it" }, PushPictures.wanted(result).map { it.id })
    }
}
