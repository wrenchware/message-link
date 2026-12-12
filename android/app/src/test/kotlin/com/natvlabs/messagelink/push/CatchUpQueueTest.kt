package com.natvlabs.messagelink.push

import org.junit.Assert.*
import org.junit.Test

class CatchUpQueueTest {
    private class Held : CatchUpQueue.State {
        override var sequence = 0L
        override var urgent = false
        override var linger = false
        override var owed = emptyList<String>()
    }

    // Stand-ins for sealed pushes: "message:<chat>:<n>" opens to its chat; a hint and an unreadable one to none.
    private fun chatOf(sealed: String) = sealed.split(':').takeIf { it[0] == "message" && it[1] != "instagram" }?.get(1)

    private val held = Held()
    private val jobs = mutableListOf<CatchUpQueue.Job>()
    private val queue = CatchUpQueue(held, jobs::add, ::chatOf)

    @Test fun aHintAfterAMessageKeepsItsReadAheadAndLinger() {
        queue.schedule("message:a:1", urgent = true, message = true)
        val hint = queue.schedule("read:1", urgent = false, message = false)
        // The hint replaces the message's job: still expedited, and it still owes the message's conversation and linger.
        assertEquals(listOf("message:a:1", "read:1"), jobs.map { it.sealedPush })
        assertTrue(hint.expedite)
        assertFalse(hint.urgent)
        assertEquals(CatchUpQueue.Owed(listOf("a"), linger = true), queue.owed())
        // Only the newest job's end settles it.
        assertFalse(queue.finished(jobs.first().sequence))
        assertEquals(CatchUpQueue.Owed(listOf("a"), linger = true), queue.owed())
        assertTrue(queue.finished(hint.sequence))
        assertEquals(CatchUpQueue.Owed(emptyList(), linger = false), queue.owed())
        assertFalse(queue.schedule("sync:2", urgent = false, message = false).expedite)
    }

    @Test fun aHintAloneOwesNothing() {
        queue.schedule("sync:1", urgent = true, message = false)
        assertEquals(CatchUpQueue.Owed(emptyList(), linger = false), queue.owed())
    }

    @Test fun aQuietMessageIsReadAheadWithoutALinger() {
        queue.schedule("message:a:1", urgent = false, message = true)
        assertEquals(CatchUpQueue.Owed(listOf("a"), linger = false), queue.owed())
    }

    @Test fun eachConversationOnceNewestFirstAndAtMostThree() {
        listOf("a", "b", "a", "c", "d").forEachIndexed { i, chat -> queue.schedule("message:$chat:$i", urgent = false, message = true) }
        assertEquals(listOf("d", "c", "a"), queue.owed().ahead)
        // The newest push of a conversation is the one kept.
        assertTrue("message:a:2" in held.owed)
    }

    @Test fun oneThatCannotBeReadAheadTakesNoSlotButStillLingers() {
        queue.schedule("message:a:1", urgent = false, message = true)
        queue.schedule("message:instagram:2", urgent = true, message = true)
        assertEquals(CatchUpQueue.Owed(listOf("a"), linger = true), queue.owed())
        assertEquals(1, held.owed.size)
    }
}
