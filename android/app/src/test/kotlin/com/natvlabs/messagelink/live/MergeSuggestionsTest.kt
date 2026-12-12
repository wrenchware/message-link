package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatParticipant
import com.natvlabs.messagelink.protocol.ChatSummary
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.time.Instant

/**
 * The phone's merge suggestions held to the table the PC's MergeSuggestionChecks also reads
 * (tests/MessageLink.ContractTests/Fixtures/merge-suggestion-cases.json): the same rows give the same candidates, hints, words, cautions and
 * nicknames, so the phone never suggests differently.
 */
class MergeSuggestionsTest {
    private val at = Instant.parse("2026-09-20T12:00:00Z")
    // Gradle runs unit tests from the app module's folder.
    private val table = Json.parseToJsonElement(File("../../tests/MessageLink.ContractTests/Fixtures/merge-suggestion-cases.json").readText()).jsonObject

    @Test
    fun theTableOfCasesGivesThePcsSuggestions() {
        val cases = table.getValue("cases").jsonArray.map { it.jsonObject }
        assertTrue("the table is there", cases.size >= 30)
        for (case in cases) {
            val name = case.getValue("name").jsonPrimitive.content
            val anchor = chats(case, "anchor")
            val merged = case["merged"]?.jsonArray?.map { it.jsonPrimitive.content }?.toSet() ?: emptySet()
            // The picker's own steps (LiveInbox.mergeOptions), Google's saved rows being accounts.google.knownConversations.
            val candidates = MergeSuggestions.candidates(anchor, chats(case, "loaded"), merged, chats(case, "saved"))
            val expect = case.getValue("expect").jsonObject
            assertEquals(name, expect.getValue("candidates").jsonArray.map { it.jsonPrimitive.content }.sorted(), candidates.map { it.id }.sorted())
            assertEquals(name, expect.getValue("suggestions").jsonArray.map { it.jsonObject }.map {
                "${it.getValue("id").jsonPrimitive.content} ${it.getValue("kind").jsonPrimitive.content} ${it.getValue("score").jsonPrimitive.int}"
            }, MergeSuggestions.find(anchor, candidates).map { "${it.chat.id} ${it.kind} ${it.score}" })
        }
    }

    @Test
    fun namesAsWordsAndNumberCautionsAreThePcs() {
        for (case in table.getValue("tokens").jsonArray.map { it.jsonObject }) {
            val name = case.getValue("name").jsonPrimitive.content
            assertEquals(name, case.getValue("expect").jsonArray.map { it.jsonPrimitive.content }, MergeSuggestions.tokens(name))
        }
        for (case in table.getValue("cautions").jsonArray.map { it.jsonObject })
            assertEquals(case.getValue("name").jsonPrimitive.content, case.getValue("expect").jsonPrimitive.boolean,
                MergeSuggestions.phonesCaution(chats(case, "merge"), chats(case, "chosen")))
    }

    @Test
    fun nicknamesAreThePcs() {
        val families = table.getValue("givenNames").jsonArray.map { family -> family.jsonArray.map { it.jsonPrimitive.content } }
        assertEquals(families, MergeSuggestions.nicknameFamilies.map { it.toList() })
    }

    // A row of the table: its counterpart is one person named by its title unless it lists people.
    private fun chats(item: JsonObject, property: String) = item[property]?.jsonArray?.map { row(it.jsonObject) } ?: emptyList()
    private fun row(row: JsonObject): ChatSummary {
        val id = row.getValue("id").jsonPrimitive.content
        val title = row.getValue("title").jsonPrimitive.content
        val callKind = text(row, "callKind")
        val people = row["people"]?.jsonArray?.map { it.jsonObject }?.map {
            ChatParticipant(id = it.getValue("id").jsonPrimitive.content, displayName = it.getValue("name").jsonPrimitive.content,
                isSelf = it["self"]?.jsonPrimitive?.boolean, phone = text(it, "phone"))
        } ?: listOf(ChatParticipant(id = "person:$id", displayName = title))
        return ChatSummary(
            id = id, accountId = text(row, "account") ?: "account", title = title, network = text(row, "network") ?: "Messenger",
            type = text(row, "type") ?: "single", lastActivity = row["minutes"]?.jsonPrimitive?.int?.let { at.plusSeconds(it * 60L) },
            preview = callKind?.let { ChatMessage(id = "call", chatId = id, senderId = "sender", timestamp = at, type = "system", callKind = it) },
            participants = people, participantCount = people.size, isArchived = flag(row, "archived"), isSpam = flag(row, "spam"), isCallHistory = flag(row, "callHistory"),
        )
    }
    private fun text(item: JsonObject, name: String) = item[name]?.jsonPrimitive?.contentOrNull
    private fun flag(item: JsonObject, name: String) = item[name]?.jsonPrimitive?.boolean ?: false
}
