package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Test
import java.time.Instant
import java.time.LocalDateTime
import java.util.TimeZone

/** A message's shown time follows the phone's zone when it is mapped, and a message mapped again in another zone is a new row, not the one already drawn. */
class MessageClockTest {
    @Test
    fun aMessageMappedAgainInAnotherZoneIsANewRow() {
        val line = ChatMessage(id = "m", chatId = "google-direct:1", timestamp = Instant.parse("2026-11-20T17:00:00Z"), text = "Sample")
        val zone = TimeZone.getDefault()
        try {
            TimeZone.setDefault(TimeZone.getTimeZone("America/New_York"))
            val east = messageOf(line, null)!!
            TimeZone.setDefault(TimeZone.getTimeZone("America/Los_Angeles"))
            val west = messageOf(line, null)!!
            assertEquals(LocalDateTime.of(2026, 11, 20, 12, 0), east.time)
            assertEquals(LocalDateTime.of(2026, 11, 20, 9, 0), west.time)
            // The live inbox keeps a row it already drew when the new one equals it, so an equal one would keep the old zone's time on screen.
            assertNotEquals(east, west)
        } finally {
            TimeZone.setDefault(zone)
        }
    }
}
