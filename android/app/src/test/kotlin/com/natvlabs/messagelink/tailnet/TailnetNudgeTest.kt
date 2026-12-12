package com.natvlabs.messagelink.tailnet

import com.natvlabs.messagelink.protocol.OpenFailure
import com.natvlabs.messagelink.protocol.TailnetUnavailable
import com.natvlabs.messagelink.protocol.TailnetUnavailable.Reason
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** When the phone's node is handed its networks again (TailnetNudge): two door failures in a row, in front, at most every two minutes. */
class TailnetNudgeTest {
    private var clock = 0L
    private val nudge = TailnetNudge { clock }
    private fun door(reason: Reason) = OpenFailure.Unreachable(TailnetUnavailable(reason))

    @Test fun twoDoorFailuresInARow() {
        assertFalse(nudge.due(door(Reason.NoConnection), inFront = true))
        assertTrue(nudge.due(door(Reason.NoDevice), inFront = true))
    }

    @Test fun anythingElseStartsTheCountOver() {
        assertFalse(nudge.due(door(Reason.NoConnection), inFront = true))
        assertFalse(nudge.due(null, inFront = true))
        assertFalse(nudge.due(door(Reason.NoConnection), inFront = true))
        assertFalse(nudge.due(door(Reason.SignedOut), inFront = true))
        assertFalse(nudge.due(OpenFailure.Unreachable(java.net.SocketTimeoutException()), inFront = true))
        assertFalse(nudge.due(door(Reason.NoConnection), inFront = true))
    }

    @Test fun onlyInFront() {
        assertFalse(nudge.due(door(Reason.NoConnection), inFront = false))
        assertFalse(nudge.due(door(Reason.NoConnection), inFront = false))
    }

    @Test fun atMostEveryTwoMinutes() {
        nudge.due(door(Reason.NoConnection), inFront = true)
        assertTrue(nudge.due(door(Reason.NoConnection), inFront = true))
        nudge.nudged()
        clock += TailnetNudge.SPACING_MS - 1
        nudge.due(door(Reason.NoConnection), inFront = true)
        assertFalse(nudge.due(door(Reason.NoConnection), inFront = true))
        clock += 1
        nudge.due(door(Reason.NoConnection), inFront = true)
        assertTrue(nudge.due(door(Reason.NoConnection), inFront = true))
    }
}
