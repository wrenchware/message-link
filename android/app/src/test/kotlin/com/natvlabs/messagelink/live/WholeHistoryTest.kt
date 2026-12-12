package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.HistoryChange
import com.natvlabs.messagelink.protocol.HistorySyncResult
import com.natvlabs.messagelink.protocol.MessageReaction
import java.time.Instant
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive

// How a copy follows the server's whole history (protocol 24): changes put in by id, removals taken out, nothing older than the copy's oldest taken in,
// and a reset replacing the copy.
class WholeHistoryTest {
    // The one rule for whether a copy takes a change, held to the PC's table of cases (tests/MessageLink.ContractTests/Fixtures/thread-copy-cases.json, which the
    // harness's ThreadRevisionChecks holds ThreadRevision to), so the phone and the PC never disagree.
    @Test
    fun followsTheSharedTableOfCases() {
        val table = Json.parseToJsonElement(File("../../tests/MessageLink.ContractTests/Fixtures/thread-copy-cases.json").readText()).jsonObject
        val changes = table.getValue("changes").jsonArray.map { it.jsonObject }
        assertTrue("the table is there", changes.size >= 15)
        for (case in changes) {
            val name = case.getValue("name").jsonPrimitive.content
            val copy = case.getValue("copy").let { if (it is JsonNull) null else it.jsonPrimitive.content }
            val c = case.getValue("change").jsonObject
            val change = HistoryChange(chatId = "c", from = c.getValue("from").jsonPrimitive.content, to = c.getValue("to").jsonPrimitive.content,
                reset = c["reset"]?.jsonPrimitive?.booleanOrNull ?: false, truncated = c["truncated"]?.jsonPrimitive?.booleanOrNull ?: false)
            val take = when { WholeHistory.follows(copy, change) -> "follows"; WholeHistory.holds(copy, change) -> "holds"; else -> "behind" }
            assertEquals(name, case.getValue("take").jsonPrimitive.content, take)
            if (take == "follows") assertEquals(name, case.getValue("after").jsonPrimitive.content, WholeHistory.after(copy, change))
        }
        for (case in table.getValue("answers").jsonArray.map { it.jsonObject }) {
            val copy = case.getValue("copy").let { if (it is JsonNull) null else it.jsonPrimitive.contentOrNull }
            assertEquals(case.getValue("name").jsonPrimitive.content, case.getValue("ahead").jsonPrimitive.boolean,
                WholeHistory.ahead(copy, case.getValue("answer").jsonPrimitive.content))
        }
    }

    private val order = WholeHistory.order
    private fun m(id: String, minute: Long, text: String = id) = ChatMessage(id = id, chatId = "c", timestamp = Instant.ofEpochSecond(minute * 60), text = text)

    /** What a change brought that arrived: newer than the newest held. An edit, and older messages another device paged in, are not. */
    @Test
    fun onlyMessagesNewerThanTheNewestHeldArrive() {
        val held = listOf(m("a", 1), m("b", 5))
        val change = listOf(m("old", 3), m("b", 5, text = "edited"), m("c", 6), m("d", 7))
        assertEquals(listOf("c", "d"), WholeHistory.arrived(held, change).map { it.id })
        assertEquals("nothing held: everything is new", listOf("x"), WholeHistory.arrived(emptyList(), listOf(m("x", 1))).map { it.id })
    }

    @Test
    fun changesGoInByIdAndRemovalsComeOut() {
        val copy = listOf(m("a", 1), m("b", 2), m("c", 3))
        val reacted = m("b", 2).copy(reactions = listOf(MessageReaction("❤", "p")))
        val next = WholeHistory.applied(copy, listOf(reacted, m("d", 4)), listOf("a"), order)
        assertEquals(listOf("b", "c", "d"), next.map { it.id })
        assertEquals(1, next.first { it.id == "b" }.reactions.size)
    }

    @Test
    fun aChangeOlderThanTheCopyIsLeftForItsOlderPage() {
        val copy = listOf(m("c", 3), m("d", 4))
        assertEquals(listOf("c", "d"), WholeHistory.applied(copy, listOf(m("a", 1)), emptyList(), order).map { it.id })
    }

    @Test
    fun nothingChangedIsTheSameCopy() {
        val copy = listOf(m("a", 1))
        assertSame(copy, WholeHistory.applied(copy, emptyList(), emptyList(), order))
    }

    @Test
    fun aResetReplacesTheCopy() {
        val copy = listOf(m("a", 1), m("b", 2))
        val result = HistorySyncResult(revision = "e.9", reset = true, messages = listOf(m("x", 9), m("w", 8)))
        assertEquals(listOf("w", "x"), WholeHistory.synced(copy, result, order).map { it.id })
        assertEquals(listOf("a", "c"), WholeHistory.synced(listOf(m("a", 1)), HistorySyncResult(revision = "e.2", messages = listOf(m("c", 3))), order).map { it.id })
    }

    @Test
    fun aCopyTakesAChangeFromItsStartUpToItsEnd() {
        val change = HistoryChange(chatId = "c", from = "e.4", to = "e.9", messages = listOf(m("d", 4)))
        assertTrue("at its start", WholeHistory.follows("e.4", change))
        assertTrue("between its start and end: what it took is put in again by id", WholeHistory.follows("e.7", change))
        assertFalse("behind its start", WholeHistory.follows("e.3", change))
        assertFalse("at its end: an older version would come back", WholeHistory.follows("e.9", change))
        assertTrue(WholeHistory.holds("e.9", change) && WholeHistory.holds("e.12", change) && !WholeHistory.holds("e.8", change))
        assertFalse("another run of the store", WholeHistory.follows("f.5", change))
        assertFalse(WholeHistory.follows(null, change))
        assertFalse(WholeHistory.follows("e.4", change.copy(truncated = true)))
        assertFalse(WholeHistory.follows("e.4", change.copy(reset = true)))
        assertEquals("e.9", WholeHistory.after("e.5", change))
    }

    @Test
    fun aSyncAnswerOlderThanTheCopyIsNotTaken() {
        assertTrue("the copy took a change while the answer was on its way", WholeHistory.ahead("e.9", "e.7"))
        assertFalse("the same place", WholeHistory.ahead("e.7", "e.7"))
        assertFalse("behind the answer", WholeHistory.ahead("e.5", "e.7"))
        assertFalse("the server's store began again: the answer is taken", WholeHistory.ahead("e.9", "f.2"))
        assertFalse("nothing held", WholeHistory.ahead(null, "e.7"))
    }

    /** The same fingerprint as the server's (HistoryDigest.cs; WholeHistoryChecks holds the same vector): ids, times, edits, reactions, never words. */
    @Test
    fun theFingerprintIsTheServers() {
        val messages = listOf(
            m("b", 2, "héllo 👋").copy(reactions = listOf(MessageReaction("👍", "p2"), MessageReaction("❤", "p1")), editedAt = Instant.ofEpochMilli(200_123)),
            m("a", 1).copy(isDeleted = true),
        )
        assertEquals(DIGEST_VECTOR, HistoryDigest.of(messages))
    }

    private companion object {
        const val DIGEST_VECTOR = "329214b40657cc5174139257f6e5a2a9"
    }
}
