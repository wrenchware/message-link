package com.wrenchware.messages.live

import com.wrenchware.messages.model.*
import com.wrenchware.messages.protocol.ChatMessage
import com.wrenchware.messages.protocol.MessageAttachment
import org.junit.Assert.*
import org.junit.Test
import java.time.LocalDateTime

class AlbumCopiesTest {
    private fun copy(id: String, pending: String? = null) = ChatMessage(id = id, chatId = "messenger:sample", isOutgoing = true, pendingId = pending)
    private fun part(id: String) = Message(id, true, null, Service.Messenger, null, Body.Photo(0), LocalDateTime.of(2026, 10, 22, 12, 0))

    @Test fun receiptOrderWinsOverArrivalOrderAndPendingIdsCount() {
        val one = copy("real-one", "pending-one")
        val two = copy("real-two", "pending-two")
        assertEquals(listOf(one, two), albumCopies(one.chatId, listOf("pending-one", "pending-two"), listOf(two, one), emptySet()))
        assertEquals(listOf(null, two), albumCopies(one.chatId, listOf("pending-one", "pending-two"), listOf(two, one), setOf(one.id)))
    }

    @Test fun oneCopyCannotCompleteTwoTilesOrComeFromAnotherConversation() {
        val one = copy("one", "two")
        assertEquals(listOf(one, null), albumCopies(one.chatId, listOf("one", "two"), listOf(one), emptySet()))
        assertEquals(listOf(null), albumCopies("messenger:other", listOf("one"), listOf(one), emptySet()))
        assertEquals(listOf(null), albumCopies(one.chatId, listOf("one"), listOf(one.copy(isOutgoing = false)), emptySet()))
    }

    @Test fun aPartialAlbumRevealsConfirmedPhotosAtTheLastLookup() {
        val parts = listOf(part("first"), part("second"))
        val copies = listOf(null, copy("two"))
        assertEquals(parts, albumWaiting(parts, copies, unconfirmed = false))
        assertEquals(listOf(parts[0]), albumWaiting(parts, copies, unconfirmed = true))
        assertEquals(parts, albumWaiting(parts, listOf(null, null), unconfirmed = true))
        assertTrue(albumWaiting(parts, listOf(copy("one"), copy("two")), unconfirmed = true).isEmpty())
    }

    @Test fun repeatedNamesDoNotProveWhichPixelsBelongToWhichPhoto() {
        val one = OutgoingFile("IMG_0001.jpg", "image/jpeg", byteArrayOf(1))
        val two = OutgoingFile("IMG_0001.jpg", "image/jpeg", byteArrayOf(2))
        val photos = listOf(MessageAttachment(name = one.name, type = "img", id = "second"), MessageAttachment(name = two.name, type = "img", id = "first"))
        assertTrue(albumPictureFiles(listOf(one, two), photos).isEmpty())
        val named = OutgoingFile("other.jpg", "image/jpeg", byteArrayOf(2))
        val ordered = listOf(photos[0], photos[1].copy(name = named.name))
        assertEquals(listOf(ordered[0] to one, ordered[1] to named), albumPictureFiles(listOf(one, named), ordered))
        assertTrue(albumPictureFiles(listOf(one, named), ordered.reversed()).isEmpty())
    }
}
