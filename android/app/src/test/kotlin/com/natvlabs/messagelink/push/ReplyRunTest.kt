package com.natvlabs.messagelink.push

import com.natvlabs.messagelink.live.KeptNotificationReply
import com.natvlabs.messagelink.protocol.OpState
import com.natvlabs.messagelink.protocol.OpStatus
import com.natvlabs.messagelink.protocol.ProtocolError
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** A notification's reply from its tap to its outcome (ReplyRun): sent at most once, never after its minute, and only asked about once it may have left. */
class ReplyRunTest {
    private class FakePort(var clock: Long, private val answer: ReplyRun.Answer = ReplyRun.Answer.Sent, statuses: List<OpStatus?> = emptyList(),
        private val connectedAt: Long? = null, private val keepFails: Boolean = false, private val isCurrent: Boolean = true,
        private val keepTakesMs: Long = 0) : ReplyRun.Port {
        val kept = mutableListOf<String>()
        var handed = 0
        var asked = 0
        val paused = mutableListOf<Long>()
        private val statuses = ArrayDeque(statuses)

        override fun now() = clock

        override fun keep(reply: KeptNotificationReply) {
            if (keepFails) throw IllegalStateException("not kept")
            kept += reply.state
            clock += keepTakesMs
        }

        override fun current(reply: KeptNotificationReply) = isCurrent

        override suspend fun send(reply: KeptNotificationReply, until: Long, leaving: () -> Boolean): ReplyRun.Answer {
            connectedAt?.let { clock = it }
            if (!leaving()) return ReplyRun.Answer.NotLeft
            // Written down before it was handed over.
            assertEquals(listOf(ReplyRun.MAY_HAVE_LEFT), kept)
            handed++
            return answer
        }

        override suspend fun status(operationId: String): OpStatus? {
            asked++
            return statuses.removeFirstOrNull() ?: OpStatus(OpState.Unknown)
        }

        override suspend fun pause(ms: Long) { paused += ms; clock += ms }
    }

    private fun reply(state: String = ReplyRun.QUEUED, tappedAt: Long = 1_000_000L) =
        KeptNotificationReply("action", "operation", "chat", "words", "device", "00", tappedAt, state)

    @Test fun joinedElsewhereSinceTheTapSendsNothing() = runBlocking {
        val port = FakePort(1_005_000L, isCurrent = false)
        assertEquals(ReplyRun.Outcome.NotSent, ReplyRun(port).run(reply()))
        assertEquals(0, port.handed)
        assertTrue(port.kept.isEmpty())
    }

    @Test fun aClockBeforeTheTapEndsTheMinute() = runBlocking {
        val port = FakePort(999_000L)
        assertEquals(ReplyRun.Outcome.NotSent, ReplyRun(port).run(reply()))
        assertEquals(0, port.handed)
    }

    @Test fun aWriteThatRunsPastTheMinuteSendsNothing() = runBlocking {
        val port = FakePort(1_059_000L, keepTakesMs = 2_000L)
        assertEquals(ReplyRun.Outcome.NotSent, ReplyRun(port).run(reply()))
        assertEquals(0, port.handed)
        // Written may_have_left: a job that ran again would only ask about it.
        assertEquals(listOf(ReplyRun.MAY_HAVE_LEFT), port.kept)
    }

    @Test fun queuedLeavesThenSettles() = runBlocking {
        val port = FakePort(1_005_000L)
        val run = ReplyRun(port)
        assertEquals(ReplyRun.Outcome.Sent, run.run(reply()))
        assertEquals(1, port.handed)
        assertEquals(listOf(ReplyRun.MAY_HAVE_LEFT), port.kept)
        assertTrue(run.left)
        assertEquals(0, port.asked)
    }

    @Test fun anAnswerLostIsAskedAboutAfterAWaitAndNeverSentAgain() = runBlocking {
        val port = FakePort(1_005_000L, ReplyRun.Answer.Lost, listOf(null, OpStatus(OpState.Running), OpStatus(OpState.Done)))
        assertEquals(ReplyRun.Outcome.Sent, ReplyRun(port).run(reply()))
        assertEquals(1, port.handed)
        assertEquals(3, port.asked)
        assertEquals(listOf(ReplyRun.SETTLE_WAIT_MS, ReplyRun.STATUS_SPACING_MS, ReplyRun.STATUS_SPACING_MS), port.paused)
    }

    @Test fun stillUnknownMayNotHaveGone() = runBlocking {
        val port = FakePort(1_005_000L, ReplyRun.Answer.Lost)
        assertEquals(ReplyRun.Outcome.Maybe, ReplyRun(port).run(reply()))
        assertEquals(1, port.handed)
        assertEquals(ReplyRun.STATUS_TRIES, port.asked)
    }

    @Test fun theJournalSaysItFailed() = runBlocking {
        val port = FakePort(1_005_000L, ReplyRun.Answer.Lost, listOf(OpStatus(OpState.Failed, error = ProtocolError("send_failed", "Too long"))))
        val outcome = ReplyRun(port).run(reply())
        assertTrue(outcome is ReplyRun.Outcome.Refused && outcome.message == "Too long")
    }

    // The process ended mid-send: the job that starts again only asks, whatever the clock says.
    @Test fun foundMayHaveLeftOnlyAsks() = runBlocking {
        val port = FakePort(9_000_000L, statuses = listOf(OpStatus(OpState.Done)))
        val run = ReplyRun(port)
        assertEquals(ReplyRun.Outcome.Sent, run.run(reply(ReplyRun.MAY_HAVE_LEFT)))
        assertEquals(0, port.handed)
        assertEquals(1, port.asked)
        assertTrue(run.left)
    }

    @Test fun foundMayHaveLeftAndNeverAnsweredMayNotHaveGone() = runBlocking {
        val port = FakePort(9_000_000L)
        assertEquals(ReplyRun.Outcome.Maybe, ReplyRun(port).run(reply(ReplyRun.MAY_HAVE_LEFT)))
        assertEquals(0, port.handed)
    }

    @Test fun pastItsMinuteNothingIsSent() = runBlocking {
        val port = FakePort(1_000_000L + ReplyRun.CONNECT_MS)
        val run = ReplyRun(port)
        assertEquals(ReplyRun.Outcome.NotSent, run.run(reply()))
        assertEquals(0, port.handed)
        assertFalse(run.left)
        assertTrue(port.kept.isEmpty())
    }

    // A connection that came only after the minute (the app thawed late) takes nothing.
    @Test fun connectedPastItsMinuteNothingIsSent() = runBlocking {
        val port = FakePort(1_010_000L, connectedAt = 1_000_000L + ReplyRun.CONNECT_MS + 1)
        val run = ReplyRun(port)
        assertEquals(ReplyRun.Outcome.NotSent, run.run(reply()))
        assertEquals(0, port.handed)
        assertFalse(run.left)
        assertTrue(port.kept.isEmpty())
    }

    @Test fun aStateNotKeptSendsNothing() = runBlocking {
        val port = FakePort(1_005_000L, keepFails = true)
        val run = ReplyRun(port)
        assertEquals(ReplyRun.Outcome.NotSent, run.run(reply()))
        assertEquals(0, port.handed)
        assertFalse(run.left)
    }

    @Test fun refusedIsSaid() = runBlocking {
        val port = FakePort(1_005_000L, ReplyRun.Answer.Refused("Blocked"))
        val outcome = ReplyRun(port).run(reply())
        assertTrue(outcome is ReplyRun.Outcome.Refused && outcome.message == "Blocked")
        assertEquals(0, port.asked)
    }
}
