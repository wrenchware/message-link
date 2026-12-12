package com.natvlabs.messagelink.ui.common

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import java.time.LocalDateTime

class ClockCaughtUpTest {
    private val nine = LocalDateTime.of(2026, 10, 27, 9, 0)

    // A tick a minute on is the clock keeping time; one further on says how many minutes the screens never showed.
    @Test fun saysOnlyMinutesSkipped() {
        assertNull(clockCaughtUp(nine, nine.plusMinutes(1), inFront = true))
        assertNull(clockCaughtUp(nine, nine, inFront = true))
        assertEquals("clock caught up behind_min=1", clockCaughtUp(nine, nine.plusMinutes(2), inFront = true))
        assertEquals("clock caught up behind_min=4", clockCaughtUp(nine, nine.plusMinutes(5), inFront = true))
        assertEquals("clock caught up behind_min=179", clockCaughtUp(nine, nine.plusHours(3), inFront = true))
    }

    // A clock set back (or a time zone left westward) is not a catch-up.
    @Test fun saysNothingForAClockSetBack() {
        assertNull(clockCaughtUp(nine, nine.minusMinutes(30), inFront = true))
    }

    // Behind other apps the screens move on where no one sees them (a push thawing the process runs the overdue tick): nothing to say.
    @Test fun saysNothingOutOfFront() {
        assertNull(clockCaughtUp(nine, nine.plusHours(3), inFront = false))
        assertNull(clockCaughtUp(nine, nine.plusMinutes(2), inFront = false))
    }
}
