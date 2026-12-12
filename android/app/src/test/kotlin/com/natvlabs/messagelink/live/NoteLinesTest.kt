package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class NoteLinesTest {
    private val chat = ChatSummary(id = "google-direct:sample", title = "Sample")
    private fun said(text: String?, type: String, callKind: String? = null, deleted: Boolean = false) = messageOf(
        ChatMessage(id = "m", chatId = chat.id, senderId = "a", timestamp = java.time.Instant.EPOCH, text = text, type = type, callKind = callKind, isOutgoing = false, isDeleted = deleted),
        chat,
    )!!

    // "RCS chat with …" is from no one: a line, not a bubble. A call keeps its card and a deleted message its bubble.
    @Test fun onlyAServicesWordsAreALine() {
        assertTrue(said("RCS chat with Sample", "system").line)
        assertFalse(said("Hello", "text").line)
        assertFalse(said("Missed call", "system", callKind = "missed").line)
        assertFalse(said("RCS chat with Sample", "system", deleted = true).line)
    }
}
