package com.natvlabs.messagelink.push

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ServerWatchTest {
    private val hour = 3_600_000L
    private val start = 1_000_000_000L
    private val armed = ServerWatch.armed(ServerWatch.State(), true, start).first

    // A phone keeps no deadline on a server that sends no heartbeat (below 36, or without pushes): it would raise the notice three hours after every connection.
    @Test fun nothingIsWatchedUntilTheServerSendsHeartbeats() {
        assertEquals(ServerWatch.Next.Idle, ServerWatch.next(ServerWatch.State(), start + 10 * hour, enabled = true))
        assertEquals(ServerWatch.Next.Wait(start + ServerWatch.DEADLINE_MS), ServerWatch.next(armed, start, enabled = true))
    }

    @Test fun eachHeartbeatPushOrConnectionMovesTheDeadline() {
        val heard = ServerWatch.heard(armed, start + 2 * hour).first
        assertEquals(ServerWatch.Next.Wait(start + 2 * hour + ServerWatch.DEADLINE_MS), ServerWatch.next(heard, start + 4 * hour, enabled = true))
        // A heartbeat Firebase held and delivers late counts from when the server sent it, and never moves the deadline back.
        assertEquals(heard, ServerWatch.heard(heard, start + hour).first)
    }

    @Test fun pastTheDeadlineThePhoneChecksOnceThenSaysSo() {
        assertEquals(ServerWatch.Next.Check, ServerWatch.next(armed, start + ServerWatch.DEADLINE_MS, enabled = true))
        val (quiet, notice) = ServerWatch.checked(armed, reached = false, now = start + ServerWatch.DEADLINE_MS)
        assertEquals(ServerWatch.Notice.Quiet, notice)
        // Said once: the phone waits for the server's next heartbeat, with no check loop.
        assertEquals(ServerWatch.Next.Idle, ServerWatch.next(quiet, start + 10 * hour, enabled = true))
        assertNull(ServerWatch.checked(quiet, reached = false, now = start + 10 * hour).second)
    }

    // A heartbeat that came while the check ran (it failed on a flaky network meanwhile) says the server is up.
    @Test fun aFailedCheckRaisesNothingOnceTheServerWasHeardMeanwhile() {
        val heard = ServerWatch.heard(armed, start + 3 * hour).first
        assertEquals(heard to null, ServerWatch.checked(heard, reached = false, now = start + 3 * hour + 60_000))
    }

    @Test fun aCheckThatReachesTheServerRaisesNothing() {
        val (state, notice) = ServerWatch.checked(armed, reached = true, now = start + 4 * hour)
        assertNull(notice)
        assertEquals(ServerWatch.Next.Wait(start + 4 * hour + ServerWatch.DEADLINE_MS), ServerWatch.next(state, start + 4 * hour, enabled = true))
    }

    @Test fun theServerBackReplacesTheNoticeOnce() {
        val quiet = ServerWatch.checked(armed, reached = false, now = start + 3 * hour).first
        val (back, notice) = ServerWatch.heard(quiet, start + 5 * hour)
        assertEquals(ServerWatch.Notice.Back, notice)
        assertFalse(back.quiet)
        assertNull(ServerWatch.heard(back, start + 6 * hour).second)
    }

    // A message Firebase held from before the outage, delivered after the notice, says nothing of now: no "reachable again" while the server is still down.
    @Test fun aPushSentBeforeTheServerWentQuietLeavesTheNotice() {
        val quiet = ServerWatch.checked(armed, reached = false, now = start + 4 * hour).first
        val (still, notice) = ServerWatch.heard(quiet, start + 2 * hour)
        assertNull(notice)
        assertTrue(still.quiet)
        assertEquals(ServerWatch.Notice.Back, ServerWatch.heard(still, start + 4 * hour + 1).second)
    }

    @Test fun theSwitchOffWatchesNothing() {
        assertEquals(ServerWatch.Next.Idle, ServerWatch.next(armed, start + 10 * hour, enabled = false))
    }

    // Turned off during an outage and on again in the same one: the phone checks afresh rather than waiting on a notice it took down.
    @Test fun theSwitchOnAgainDuringAnOutageChecks() {
        val quiet = ServerWatch.checked(armed, reached = false, now = start + 4 * hour).first
        val again = ServerWatch.switched(ServerWatch.switched(quiet, false), true)
        assertEquals(ServerWatch.Next.Check, ServerWatch.next(again, start + 5 * hour, enabled = true))
    }

    // Arming again on every connection keeps what was heard; a server that stops sending them (pushes turned off) takes the notice down.
    @Test fun armingIsKeptAndDisarmingClears() {
        val heard = ServerWatch.heard(armed, start + hour).first
        assertEquals(heard, ServerWatch.armed(heard, true, start + 2 * hour).first)
        val quiet = ServerWatch.checked(heard, reached = false, now = start + 5 * hour).first
        val (off, clear) = ServerWatch.armed(quiet, false, start + 6 * hour)
        assertFalse(off.armed)
        assertTrue(clear)
        assertFalse(ServerWatch.armed(off, false, start + 7 * hour).second)
    }
}
