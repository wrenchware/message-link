package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.model.*
import org.junit.Assert.*
import org.junit.Test

class FileChecksTest {
    @Test fun aLateRefusalCannotRemoveFilesFromAnotherRouteOrSend() {
        val photo = OutgoingFile("photo.jpg", "image/jpeg", byteArrayOf(1))
        val first = Member(Service.GoogleMessages, chatId = "google-direct:first")
        val next = Member(Service.Messenger, chatId = "messenger:next")
        val refused = listOf(photo to "Too large")
        assertTrue(currentFileRefusals(first, next, listOf(photo), refused).isEmpty())
        assertTrue(currentFileRefusals(first, first.copy(chatId = "google-direct:other"), listOf(photo), refused).isEmpty())
        assertTrue(currentFileRefusals(first, first, emptyList(), refused).isEmpty())
        assertEquals(refused, currentFileRefusals(first, first, listOf(photo), refused))
    }
}
