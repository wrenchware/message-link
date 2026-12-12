package com.natvlabs.messagelink.push

import com.natvlabs.messagelink.live.KeptNotificationReply
import com.natvlabs.messagelink.protocol.OpStatus
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * The notification replies kept on the phone between the receiver and the jobs (ReplyQueue): words certainly not sent go to the draft exactly once, from
 * whoever takes their reply off the list, and never while a job could still send it; a list that could not be read is not taken as none.
 */
class ReplyQueueTest {
    private class FakePort(var kept: List<KeptNotificationReply>? = emptyList()) : ReplyQueue.Port {
        var writeFails = false
        /** Fails only the writes this picks. */
        var failWrite: (List<KeptNotificationReply>) -> Boolean = { false }
        var restoreFails = false
        var enqueueFails = false
        /** Runs where WorkManager would be waited for: the job, begun all the same, getting there first. */
        var meanwhile: (() -> Unit)? = null
        val restored = mutableListOf<String>()
        var writes = 0

        override fun read() = kept

        override fun write(kept: List<KeptNotificationReply>) {
            if (writeFails || failWrite(kept)) throw IllegalStateException("not kept")
            writes++
            this.kept = kept
        }

        override fun enqueue(actionId: String) {
            meanwhile?.invoke()
            if (enqueueFails) throw IllegalStateException("not known")
        }

        override fun restore(reply: KeptNotificationReply): String? {
            if (restoreFails) return null
            restored += reply.text
            return " Your words are in its draft."
        }
    }

    private fun reply(action: String = "action", state: String = ReplyRun.QUEUED) =
        KeptNotificationReply(action, "operation-$action", "chat", "words $action", "device", "00", 1_000_000L, state)

    @Test fun queuedHasAJobAndTheWordsStay() {
        val port = FakePort()
        var said = 0
        assertEquals(ReplyQueue.Begun.Queued, ReplyQueue(port).queue(reply()) { said++ })
        assertEquals(listOf("action"), port.kept!!.map { it.actionId })
        assertEquals(1, said)
        assertTrue(port.restored.isEmpty())
    }

    // The first write failing must not throw past everything, leaving the receiver to say Not sent with the words gone.
    @Test fun aWriteThatFailsPutsTheWordsInTheDraft() {
        val port = FakePort().apply { writeFails = true }
        val begun = ReplyQueue(port).queue(reply())
        assertTrue(begun is ReplyQueue.Begun.NotQueued)
        assertEquals(listOf("words action"), port.restored)
    }

    // Taken as none, the new reply would be written alone over replies kept and being sent, and a job asking about one
    // would read it as gone.
    @Test fun anUnreadableListIsNotTakenAsNone() {
        val port = FakePort(kept = null)
        val queue = ReplyQueue(port)
        assertTrue(queue.queue(reply()) is ReplyQueue.Begun.NotQueued)
        assertEquals(0, port.writes)
        assertEquals(listOf("words action"), port.restored)
        assertEquals(ReplyQueue.Found.Unreadable, queue.find("action"))
        assertEquals(ReplyQueue.Released.Unreadable, queue.release("action", restore = true))
        assertEquals(listOf("words action"), port.restored)
    }

    // WorkManager not answered in time, with the job begun all the same and holding the reply already (read, not yet sent): the receiver takes it off
    // the list and puts its words back; the job, finding it gone, sends nothing and puts nothing back.
    @Test fun aReplyWithdrawnUnderItsJobIsPutBackOnce() {
        val port = FakePort()
        val queue = ReplyQueue(port)
        var held: KeptNotificationReply? = null
        port.enqueueFails = true
        port.meanwhile = { held = (queue.find("action") as ReplyQueue.Found.Kept).reply }
        assertTrue(queue.queue(reply()) is ReplyQueue.Begun.NotQueued)
        assertEquals(ReplyRun.QUEUED, held!!.state)
        assertEquals(false, queue.isKept("action"))
        // Its may_have_left can't be written, so it never leaves.
        assertTrue(runCatching { queue.keep(held!!.copy(state = ReplyRun.MAY_HAVE_LEFT)) }.isFailure)
        assertEquals(ReplyQueue.Released.Withdrawn, queue.release("action", restore = true))
        assertEquals(listOf("words action"), port.restored)
    }

    // The job wrote may_have_left before the receiver's wait gave up: it is the job's, which may have sent it, so nothing goes to the draft.
    @Test fun aReplyAJobMayHaveSentIsNotWithdrawn() {
        val port = FakePort()
        val queue = ReplyQueue(port)
        port.enqueueFails = true
        port.meanwhile = { queue.keep(reply().copy(state = ReplyRun.MAY_HAVE_LEFT)) }
        assertEquals(ReplyQueue.Begun.Queued, queue.queue(reply()))
        assertTrue(port.restored.isEmpty())
        assertEquals(true, queue.isKept("action"))
    }

    // The job settled it (certainly not sent) before the receiver's wait gave up: the job put the words back, and the receiver does not again.
    @Test fun aReplyItsJobSettledIsPutBackByTheJobAlone() {
        val port = FakePort()
        val queue = ReplyQueue(port)
        port.enqueueFails = true
        port.meanwhile = { assertTrue(queue.release("action", restore = true) is ReplyQueue.Released.Owned) }
        assertEquals(ReplyQueue.Begun.Queued, queue.queue(reply()))
        assertEquals(listOf("words action"), port.restored)
    }

    // Withdrawing writes the list without it: that write failing leaves it kept with a job that may run, so its words do not go to the draft.
    @Test fun aWithdrawalNotWrittenMayStillGo() {
        val port = FakePort()
        val queue = ReplyQueue(port)
        port.enqueueFails = true
        port.meanwhile = { port.writeFails = true }
        assertEquals(ReplyQueue.Begun.Unsure, queue.queue(reply()))
        assertTrue(port.restored.isEmpty())
    }

    // The words put back and the record's removal failing: left queued, the next start's job would send words the
    // notification said were not sent. It stays not_sent, which nothing sends, and the next start only puts its words back
    // again (once per action id).
    @Test fun aNotSentReplyNotLetGoIsNeverSent() = kotlinx.coroutines.runBlocking {
        val port = FakePort(kept = listOf(reply()))
        val queue = ReplyQueue(port)
        port.failWrite = { it.none { kept -> kept.actionId == "action" } }
        assertTrue(queue.release("action", restore = true) is ReplyQueue.Released.Owned)
        assertEquals(listOf("words action"), port.restored)
        assertEquals(listOf(ReplyRun.NOT_SENT), port.kept!!.map { it.state })
        assertEquals(false, queue.isKept("action"))
        assertTrue(runCatching { queue.keep(port.kept!!.single().copy(state = ReplyRun.MAY_HAVE_LEFT)) }.isFailure)
        // The next start, within the reply's minute.
        var handed = 0
        val run = ReplyRun(object : ReplyRun.Port {
            override fun now() = 1_005_000L
            override fun keep(reply: KeptNotificationReply) = queue.keep(reply)
            override suspend fun send(reply: KeptNotificationReply, until: Long, leaving: () -> Boolean): ReplyRun.Answer {
                if (!leaving()) return ReplyRun.Answer.NotLeft
                handed++
                return ReplyRun.Answer.Sent
            }
            override suspend fun status(operationId: String): OpStatus? = null
            override suspend fun pause(ms: Long) {}
        })
        assertEquals(ReplyRun.Outcome.NotSent, run.run(port.kept!!.single()))
        assertEquals(0, handed)
        port.failWrite = { false }
        assertTrue(queue.release("action", restore = true) is ReplyQueue.Released.Owned)
        assertEquals(emptyList<KeptNotificationReply>(), port.kept)
    }

    // not_sent not written: kept as it was, its words not put back (a queued one may still go at the next start, so it is not said as Not sent).
    @Test fun aNotSentThatCannotBeWrittenIsHeld() {
        val port = FakePort(kept = listOf(reply()))
        port.writeFails = true
        assertEquals(ReplyQueue.Released.Held, ReplyQueue(port).release("action", restore = true))
        assertTrue(port.restored.isEmpty())
        assertEquals(listOf(ReplyRun.QUEUED), port.kept!!.map { it.state })
    }

    // A job that never sent finding the list unreadable at its end: nothing written not_sent, and the queued record can still go at a start within its
    // minute, so the notification says it may not have gone rather than Not sent. A Sent or Maybe is said as it was.
    @Test fun anUnreadableEndIsNotSaidNotSent() {
        val port = FakePort(kept = listOf(reply()))
        val queue = ReplyQueue(port)
        port.kept = null
        val released = queue.release("action", restore = true)
        assertEquals(ReplyQueue.Released.Unreadable, released)
        assertEquals(ReplyRun.Outcome.Maybe, ReplyQueue.said(ReplyRun.Outcome.NotSent, released))
        assertEquals(ReplyRun.Outcome.Maybe, ReplyQueue.said(ReplyRun.Outcome.Refused("no"), released))
        assertEquals(ReplyRun.Outcome.Maybe, ReplyQueue.said(ReplyRun.Outcome.NotSent, ReplyQueue.Released.Held))
        assertEquals(ReplyRun.Outcome.Sent, ReplyQueue.said(ReplyRun.Outcome.Sent, ReplyQueue.Released.Unreadable))
        assertEquals(ReplyRun.Outcome.NotSent, ReplyQueue.said(ReplyRun.Outcome.NotSent, ReplyQueue.Released.Owned("")))
    }

    // The draft write failing must not leave no copy anywhere once the record goes: the not_sent record stays, and the
    // next start puts the words back.
    @Test fun wordsThatCannotGoBackStayKept() {
        val port = FakePort(kept = listOf(reply()))
        val queue = ReplyQueue(port)
        port.restoreFails = true
        assertEquals("", (queue.release("action", restore = true) as ReplyQueue.Released.Owned).draft)
        assertEquals(listOf(ReplyRun.NOT_SENT), port.kept!!.map { it.state })
        port.restoreFails = false
        assertEquals(" Your words are in its draft.", (queue.release("action", restore = true) as ReplyQueue.Released.Owned).draft)
        assertEquals(listOf("words action"), port.restored)
        assertEquals(emptyList<KeptNotificationReply>(), port.kept)
    }

    // The receiver's withdrawal, on both sides of the handoff: its draft write failing keeps the record (not_sent, so the job holding it sends nothing);
    // its removal failing leaves it not_sent, never queued.
    @Test fun aWithdrawalKeepsTheOnlyCopy() {
        for (failing in listOf("draft", "removal")) {
            val port = FakePort()
            val queue = ReplyQueue(port)
            port.enqueueFails = true
            port.meanwhile = {
                if (failing == "draft") port.restoreFails = true else port.failWrite = { it.none { kept -> kept.actionId == "action" } }
            }
            assertTrue(queue.queue(reply()) is ReplyQueue.Begun.NotQueued)
            assertEquals(failing, listOf(ReplyRun.NOT_SENT), port.kept!!.map { it.state })
            assertEquals(failing, false, queue.isKept("action"))
            assertEquals(failing, if (failing == "draft") emptyList() else listOf("words action"), port.restored)
        }
    }

    @Test fun wordsGoBackOncePerAction() {
        val first = com.natvlabs.messagelink.live.KeptReply("chat", "words", actionId = "action")
        val kept = com.natvlabs.messagelink.live.KeptReply.adding(emptyList(), first)
        assertEquals(kept, com.natvlabs.messagelink.live.KeptReply.adding(kept, first))
        val plain = com.natvlabs.messagelink.live.KeptReply("chat", "words")
        assertEquals(3, com.natvlabs.messagelink.live.KeptReply.adding(com.natvlabs.messagelink.live.KeptReply.adding(kept, plain), plain).size)
    }

    // Another reply kept and being sent is left as it was, whatever happens to this one.
    @Test fun otherRepliesStay() {
        val other = reply("other", ReplyRun.MAY_HAVE_LEFT)
        val port = FakePort(kept = listOf(other))
        val queue = ReplyQueue(port)
        port.enqueueFails = true
        assertTrue(queue.queue(reply()) is ReplyQueue.Begun.NotQueued)
        assertEquals(listOf(other), port.kept)
        assertTrue(queue.release("other", restore = false) is ReplyQueue.Released.Owned)
        assertEquals(emptyList<KeptNotificationReply>(), port.kept)
        assertTrue(port.restored == listOf("words action"))
    }
}
