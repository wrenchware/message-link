package com.natvlabs.messagelink.push

import com.natvlabs.messagelink.live.KeptReminder
import org.junit.Assert.assertEquals
import org.junit.Test
import java.time.Instant

class RemindersTest {
    private val now = Instant.parse("2026-11-01T12:00:00Z")

    // The list names only what is still to come. One it stops naming at its time still fires; one it stops naming before then was called off.
    @Test fun oneReachingItsTimeIsKeptToFireAndOneCalledOffIsNot() {
        val reached = KeptReminder("a", "A", now.minusSeconds(1))
        val calledOff = KeptReminder("b", "B", now.plusSeconds(600))
        val moved = KeptReminder("c", "C", now.plusSeconds(60))
        val later = moved.copy(at = now.plusSeconds(900))
        assertEquals(listOf(later, reached), Reminders.merged(listOf(reached, calledOff, moved), listOf(later), now))
    }

    @Test fun onlyWhatHasComeDueFires() {
        val past = KeptReminder("a", "A", now.minusSeconds(60))
        val exactly = KeptReminder("b", "B", now)
        val later = KeptReminder("c", "C", now.plusSeconds(60))
        val (due, waiting) = Reminders.due(listOf(past, exactly, later), now)
        assertEquals(listOf(past, exactly), due)
        assertEquals(listOf(later), waiting)
    }
}
