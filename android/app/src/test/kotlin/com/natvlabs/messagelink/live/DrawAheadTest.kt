package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.*
import org.junit.Assert.assertEquals
import org.junit.Test
import java.time.LocalDateTime

class DrawAheadTest {
    private fun row(id: String) = Message(id, true, null, Service.Messenger, null, Body.Text(id), java.time.Instant.parse("2026-10-22T12:00:00Z"))
    private fun chat(vararg rows: Message) = Chat("chat", "Sample", emptyList(), emptyList(), messages = rows.toList())

    @Test fun twoQuickSendsSurviveAnUnrelatedInboxUpdate() {
        val ahead = DrawAhead()
        val inbox = listOf(chat(row("old")))
        ahead.add("chat", listOf(row("first")), 0)
        assertEquals(listOf("old", "first"), ahead.over(inbox, 1).single().messages.map { it.id })
        ahead.add("chat", listOf(row("second")), 2)
        repeat(3) { assertEquals(listOf("old", "first", "second"), ahead.over(inbox, 3).single().messages.map { it.id }) }
    }

    @Test fun eachRowHandsOverAloneAndTheRestExpire() {
        val ahead = DrawAhead(100)
        val later = row("scheduled").copy(scheduledFor = LocalDateTime.of(2026, 10, 23, 12, 0))
        ahead.add("chat", listOf(row("photo"), row("words")), 0)
        val inbox = listOf(chat(row("old"), row("photo").copy(status = Status.Delivered), later))
        val drawn = ahead.over(inbox, 99).single().messages
        assertEquals(listOf("old", "photo", "words", "scheduled"), drawn.map { it.id })
        assertEquals(Status.Delivered, drawn[1].status)
        assertEquals(inbox, ahead.over(inbox, 100))
    }
}
