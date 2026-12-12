package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.TypingParticipant
import com.natvlabs.messagelink.protocol.TypingUpdate
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant

/** Typing notes both ways (Typing), with a clock and connections of the check's own. */
class TypingTest {
    private class Line(val name: String) : TypingLine {
        val notes = ArrayList<String>()
        val activities = ArrayList<String>()
        var open = true
        /** Held until completed: the activity's answer still on its way. */
        var answer: CompletableDeferred<Unit>? = null
        override suspend fun activity(chatId: String) { activities += chatId; answer?.await() }
        override suspend fun typing(chatId: String, wanted: () -> Boolean) { if (open && wanted()) notes += chatId }
    }

    private class Port : TypingPort {
        var line: Line? = Line("first")
        var now = 10_000L
        val quiet = HashSet<String>()
        override fun openNow() = line
        override fun withheld(chatId: String) = chatId in quiet
        override fun clock() = now
    }

    private val port = Port()
    private val typing = Typing(port).apply { canSend = true }

    @Test fun aNoteGoesOnceAConversationEveryFiveSecondsAndTheActivityEveryTwo() = runBlocking {
        val line = port.line!!
        typing.composing("a", "a", "H")
        port.now += 1_000
        typing.composing("a", "a", "He")
        assertEquals(listOf("a"), line.notes)
        assertEquals(listOf("a"), line.activities)
        port.now += 1_500
        typing.composing("a", "a", "Hel")
        assertEquals(listOf("a", "a"), line.activities)
        port.now += 2_600
        typing.composing("a", "a", "Hell")
        assertEquals(listOf("a", "a"), line.notes)
        // Empty words, a conversation read privately, or no connection: the activity only, or nothing.
        typing.composing("b", "b", " ")
        port.quiet += "c"
        typing.composing("c", "c", "Hi")
        port.line = null
        typing.composing("d", "d", "Hi")
        assertEquals(listOf("a", "a"), line.notes)
        // Empty words take no turn: the first real keystroke after them still goes.
        port.line = line
        typing.composing("b", "b", "Hi")
        assertEquals(listOf("a", "a", "b"), line.notes)
        // The host's state said typing is not sent.
        typing.canSend = false
        port.now += 6_000
        typing.composing("a", "a", "Hello")
        assertEquals(listOf("a", "a", "b"), line.notes)
    }

    @Test fun aNoteNeverCrossesAReconnect() = runBlocking {
        val first = port.line!!
        first.answer = CompletableDeferred()
        // Decided on the first connection, waiting on the activity's answer as that connection ends and another opens.
        val note = launch(start = CoroutineStart.UNDISPATCHED) { typing.composing("a", "a", "Hello") }
        first.open = false
        val second = Line("second").also { port.line = it }
        first.answer!!.complete(Unit)
        note.join()
        assertTrue("the note was asked again on the next connection", second.notes.isEmpty() && first.notes.isEmpty())
    }

    @Test fun aClearedComposerSendsNoNote() = runBlocking {
        val line = port.line!!
        line.answer = CompletableDeferred()
        val note = launch(start = CoroutineStart.UNDISPATCHED) { typing.composing("a", "a", "Hello") }
        typing.cleared("a")
        line.answer!!.complete(Unit)
        note.join()
        assertTrue("a typing note went after the composer was emptied", line.notes.isEmpty())
    }

    @Test fun typingGoesOnAfterALostConnection() = runBlocking {
        typing.composing("a", "a", "Hello")
        // A resumed feed brings no State: what the last one said stands.
        val next = Line("second").also { port.line = it }
        typing.composing("b", "b", "Hello")
        assertEquals(listOf("b"), next.notes)
    }

    private fun typer(id: String, until: Instant) = TypingParticipant(id, id, until)

    @Test fun aPersonTypingInTwoMembersOfAMergeIsNamedOnce() {
        val now = Instant.parse("2026-11-30T12:00:00Z")
        typing.heard(TypingUpdate("a", listOf(typer("ann", now.plusSeconds(10)))), now)
        typing.heard(TypingUpdate("b", listOf(typer("ann", now.plusSeconds(10)), typer("bo", now.plusSeconds(10)))), now)
        assertEquals(listOf("ann", "bo"), typing.shown(listOf(ChatSummary(id = "a"), ChatSummary(id = "b")), now).map { it.who.userId })
    }

    @Test fun aStopLingersAMomentAndTheirMessageEndsItSooner() {
        val now = Instant.parse("2026-11-30T12:00:00Z")
        val chat = ChatSummary(id = "c")
        assertEquals(now.plusSeconds(10), typing.heard(TypingUpdate("c", listOf(typer("ann", now.plusSeconds(10)), typer("bo", now.plusSeconds(20)))), now))
        assertEquals(listOf("ann", "bo"), typing.shown(listOf(ChatSummary(id = "x"), chat), now).map { it.who.userId })
        // They stopped: shown a moment more, the time their message's row takes.
        val until = typing.heard(TypingUpdate("c"), now)
        assertEquals(now.plusMillis(Typing.LINGER_MS), until)
        assertEquals(listOf("ann", "bo"), typing.shown(listOf(chat), now.plusMillis(Typing.LINGER_MS - 1)).map { it.who.userId })
        assertEquals(emptyList<Typing.Typer>(), typing.shown(listOf(chat), until!!))
        // Typing again, then Ann's message lands: Bo still is.
        typing.heard(TypingUpdate("c", listOf(typer("ann", now.plusSeconds(10)), typer("bo", now.plusSeconds(20)))), now)
        typing.landed("c", listOf(ChatMessage(id = "m", chatId = "c", senderId = "ann")))
        assertEquals(listOf("bo"), typing.shown(listOf(chat), now).map { it.who.userId })
        // One without a sender takes everyone typing there.
        typing.landed("c", listOf(ChatMessage(id = "n", chatId = "c")))
        assertEquals(emptyList<Typing.Typer>(), typing.shown(listOf(chat), now))
        assertNull(typing.heard(TypingUpdate("c"), now))
    }
}
