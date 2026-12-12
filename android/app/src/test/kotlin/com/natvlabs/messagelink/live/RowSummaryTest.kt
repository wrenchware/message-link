package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.NotSent
import com.natvlabs.messagelink.model.Person
import com.natvlabs.messagelink.model.Service
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.time.Instant
import java.time.LocalDateTime

/**
 * What a row's second line says and which time it shows, held to the PC's table of cases (tests/MessageLink.ContractTests/Fixtures/row-summary-cases.json,
 * which the harness's RowSummaryChecks holds the PC's RowSummary to).
 */
class RowSummaryTest {
    @Test
    fun theTableOfCasesGivesThePcsLine() {
        // Gradle runs unit tests from the app module's folder.
        val file = File("../../tests/MessageLink.ContractTests/Fixtures/row-summary-cases.json")
        val cases = Json.parseToJsonElement(file.readText()).jsonObject.getValue("cases").jsonArray.map { it.jsonObject }
        assertTrue("the table is there", cases.size >= 15)
        for (case in cases) {
            val name = case.getValue("name").jsonPrimitive.content
            val group = case.flag("group")
            val self = case["self"]?.jsonPrimitive?.content
            val members = case["members"]?.jsonArray?.map { it.jsonPrimitive.content }.orEmpty()
            // A row's people leave out this account's own, as peopleOf does; its member names keep it, as memberNamesOf does.
            val people = members.filter { it != self }.mapIndexed { i, it -> Person("p$i", it, 0) }
            val messages = case.getValue("messages").jsonArray.map { messageOf(it.jsonObject) }
            val typing = case["typing"]?.jsonArray?.mapIndexed { i, it -> Person("typing$i", it.jsonPrimitive.content, 0) }.orEmpty()
            val chat = Chat("google-direct:case", "Sample", people, emptyList(), group = group, messages = messages, memberNames = members,
                typing = typing, draft = case["draft"]?.jsonPrimitive?.content, lastActivity = case.time("lastActivity"))
            val line = RowSummary.of(chat)
            val expect = case.getValue("expect").jsonObject
            assertEquals(name, expect.getValue("kind").jsonPrimitive.content, line.kind.name.lowercase())
            assertEquals(name, expect.getValue("words").jsonPrimitive.content, line.words)
            assertEquals(name, expect.time("time"), line.time)
        }
    }

    @Test
    fun aRowsMemberNamesKeepThisAccountsOwn() {
        val group = com.natvlabs.messagelink.protocol.ChatSummary(id = "google-direct:group", title = "Group", type = "group", participants = listOf(
            com.natvlabs.messagelink.protocol.ChatParticipant("me", "Alex Moore", isSelf = true), com.natvlabs.messagelink.protocol.ChatParticipant("c", "Alex Chen")))
        assertEquals(listOf("Alex Moore", "Alex Chen"), memberNamesOf(group))
        assertEquals(listOf("Alex Chen"), peopleOf(group).map { it.name })
    }

    @Test
    fun aHermesPromptKeptForLaterShowsWithoutItsMarkdownInScheduled() {
        val prompt = Message("p", outgoing = true, sender = null, service = Service.Hermes, route = null, body = Body.Text("**check** the build"),
            at = Instant.parse("2026-12-01T10:00:00Z"), scheduledFor = LocalDateTime.of(2026, 12, 2, 9, 0))
        val chat = Chat("hermes:default", "Hermes", emptyList(), emptyList(), messages = listOf(prompt))
        val words = RowSummary.of(chat, com.natvlabs.messagelink.model.InboxView.Scheduled).words
        assertTrue(words, words.endsWith(": check the build"))
    }

    private fun JsonObject.flag(name: String) = this[name]?.jsonPrimitive?.boolean ?: false

    private fun JsonObject.time(name: String) = this[name]?.takeUnless { it is JsonNull }?.jsonPrimitive?.content?.let(Instant::parse)

    private fun messageOf(row: JsonObject): Message {
        val id = row.getValue("id").jsonPrimitive.content
        val sender = row["sender"]?.jsonPrimitive?.content?.let { Person("sender:$id", it, 0) }
        return Message(id, outgoing = row.flag("outgoing"), sender = sender, service = if (row.flag("hermes")) Service.Hermes else Service.GoogleMessages,
            route = null, body = Body.Text(row.getValue("text").jsonPrimitive.content), at = Instant.parse(row.getValue("at").jsonPrimitive.content),
            notSent = if (row.flag("notSent")) NotSent(null, canRetry = true, canEdit = true, sendId = "send:$id") else null,
            scheduledFor = if (row.flag("scheduled")) LocalDateTime.of(2026, 12, 2, 9, 0) else null)
    }
}
