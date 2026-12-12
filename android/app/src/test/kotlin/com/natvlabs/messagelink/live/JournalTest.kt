package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ErrorCodes
import com.natvlabs.messagelink.protocol.OpState
import com.natvlabs.messagelink.protocol.OpStatus
import com.natvlabs.messagelink.protocol.ProtocolError
import com.natvlabs.messagelink.protocol.SendReceipt
import com.natvlabs.messagelink.protocol.WireJson
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** What the server's journal says of a lost answer, read one way (Journal): through its status port alone, every wait over at once. Run by android/Test-Protocol.ps1. */
class JournalTest {
    private val waits = listOf(0L, 2000L, 5000L)

    /** A journal that says [answers] in turn (null: not reached; a throw: the same), then not known; with each ask and wait it was given. */
    private class Server(vararg says: OpStatus?) {
        private val answers = ArrayDeque(says.toList())
        val asked = ArrayList<String>()
        val slept = ArrayList<Long>()
        val journal = Journal({ op -> asked += op; if (answers.isEmpty()) OpStatus(OpState.Unknown) else answers.removeFirst() ?: throw java.io.IOException("lost") }, { slept += it })
    }

    private fun failed(code: String, done: Boolean = false, message: String = "Not allowed here.") = OpStatus(OpState.Failed, error = ProtocolError(code, message, done = done))

    @Test
    fun doneCarriesItsAnswer() = runBlocking {
        val server = Server(OpStatus(OpState.Done, WireJson.encodeToJsonElement(SendReceipt.serializer(), SendReceipt("sms:1", "r-1"))))
        val said = server.journal.ask("op", waits)
        assertTrue(said is Journaled.Done)
        assertEquals("r-1", (said as Journaled.Done).answer(SendReceipt.serializer())!!.pendingMessageId)
        assertEquals(listOf("op"), server.asked)
        assertEquals("the first ask is at once", emptyList<Long>(), server.slept)
    }

    /** A failure the server marks done went, whatever its code: the server's word that the change happened. */
    @Test
    fun aFailureMarkedDoneWent() = runBlocking {
        val said = Server(failed(ErrorCodes.Forbidden, done = true)).journal.ask("op", waits)
        assertTrue(said is Journaled.Done)
        assertNull((said as Journaled.Done).result)
        assertTrue(Server(failed(ErrorCodes.OutcomeUnknown, done = true)).journal.ask("op", waits) is Journaled.Done)
    }

    @Test
    fun aCertainFailureIsRefusedWithTheServersWords() = runBlocking {
        val said = Server(failed(ErrorCodes.Forbidden)).journal.ask("op", waits)
        assertEquals("Not allowed here.", (said as Journaled.Refused).message)
    }

    /** An uncertain failure, or one with no error, is final and says nothing: not asked again. */
    @Test
    fun anUncertainFailureIsUnknownAndFinal() = runBlocking {
        for (status in listOf(failed(ErrorCodes.OutcomeUnknown), failed(ErrorCodes.Internal), failed("a_newer_code"), OpStatus(OpState.Failed))) {
            val server = Server(status)
            assertEquals(Journaled.Unknown, server.journal.ask("op", waits))
            assertEquals(1, server.asked.size)
        }
    }

    /** Running, not known and not reached are asked again on the schedule; a journal that never answers is unknown after the last. */
    @Test
    fun runningAndUnreachableAreAskedAgain() = runBlocking {
        val settles = Server(null, OpStatus(OpState.Running), OpStatus(OpState.Done))
        assertTrue(settles.journal.ask("op", waits) is Journaled.Done)
        assertEquals(listOf(2000L, 5000L), settles.slept)
        val never = Server(null, null, null)
        assertEquals(Journaled.Unknown, never.journal.ask("op", waits))
        assertEquals(3, never.asked.size)
    }

    /** Nothing waiting for the answer any more: unknown at once, and an answer read after that is not taken. */
    @Test
    fun stillTurningFalseStops() = runBlocking {
        var waiting = true
        val server = Server(OpStatus(OpState.Running), OpStatus(OpState.Done))
        val gone = Journal({ op -> server.asked += op; waiting = false; OpStatus(OpState.Done) }, {})
        assertEquals("gone while it was asked", Journaled.Unknown, gone.ask("op", waits) { waiting })
        assertEquals(Journaled.Unknown, server.journal.ask("op", waits) { false })
        assertEquals("only the one read", 1, server.asked.size)
    }

    /** first: the journal's first word once reached, not known included; null when it never could be reached. */
    @Test
    fun firstTakesTheFirstWord() = runBlocking {
        assertEquals(Journaled.Unknown, Server(null, OpStatus(OpState.Running), OpStatus(OpState.Done)).journal.first("op", waits))
        assertTrue(Server(failed(ErrorCodes.Forbidden, done = true)).journal.first("op", waits) is Journaled.Done)
        assertNull(Server(null, null, null).journal.first("op", waits))
    }
}
