package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Status
import com.natvlabs.messagelink.protocol.ChatCapabilities
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatParticipant
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.MessageDelivery
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.booleanOrNull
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
 * The phone's receipts held to the PC's table of cases (tests/MessageLink.ContractTests/Fixtures/receipt-cases.json, which the harness's
 * ReceiptCaseChecks holds the PC's ReceiptRules and MessageRow to): the same messages give the same status and the same readers' faces.
 */
class ReceiptsTest {
    private val at = Instant.parse("2026-11-29T12:00:00Z")

    @Test
    fun theTableOfCasesGivesWhatThePcClaims() {
        // Gradle runs unit tests from the app module's folder.
        val file = Json.parseToJsonElement(File("../../tests/MessageLink.ContractTests/Fixtures/receipt-cases.json").readText()).jsonObject
        val chats = file.getValue("chats").jsonObject.mapValues { (name, chat) -> chatOf(name, chat.jsonObject) }
        val cases = file.getValue("cases").jsonArray.map { it.jsonObject }
        assertTrue("the table is there", cases.size >= 25)
        for (case in cases) {
            val name = case.getValue("name").jsonPrimitive.content
            val chat = chats.getValue(case.getValue("chat").jsonPrimitive.content)
            val messages = case.getValue("messages").jsonArray.mapIndexed { i, m -> messageOf(chat, m.jsonObject, i) }
            val faces = Receipts.readFacesOf(messages, mapOf(chat.id to chat))
            val expect = case.getValue("expect").jsonObject
            for (message in messages) {
                val want = expect.getValue(message.id).jsonObject
                // The phone draws a status only on its own messages (messageOf), as the PC's row does.
                val status = if (message.isOutgoing) Receipts.statusOf(message, chat) else null
                assertEquals("$name ${message.id}", want["status"]?.jsonPrimitive?.contentOrNull, status?.name?.lowercase())
                assertEquals("$name ${message.id} faces", want.getValue("readBy").jsonArray.map { it.jsonPrimitive.content }, faces[message.id].orEmpty().map { it.id }.sorted())
            }
        }
    }

    /** A staler copy of a sent message never takes its words back a step once it is Sent, and Not sent and the uncertain words show as they come. */
    @Test
    fun aSentMessageNeverStepsBack() {
        val steps = Receipts.Steps()
        assertEquals(Status.Sending, steps.shown("m", Status.Sending))
        assertEquals(Status.Delivered, steps.shown("m", Status.Delivered))
        assertEquals(Status.Delivered, steps.shown("m", Status.Sent))
        assertEquals(Status.Delivered, steps.shown("m", null))
        assertEquals(Status.Read, steps.shown("m", Status.Read))
        assertEquals(Status.Failed, steps.shown("m", Status.Failed))
        assertEquals(Status.Unconfirmed, steps.shown("m", Status.Unconfirmed))
        // Sending… alone holds nothing back: a copy that says nothing after it shows nothing.
        assertEquals(Status.Sending, steps.shown("n", Status.Sending))
        assertEquals(null, steps.shown("n", null))
    }

    private fun chatOf(name: String, source: JsonObject): ChatSummary {
        val people = source.getValue("participants").jsonArray.map { it.jsonObject }.map { p ->
            ChatParticipant(p.getValue("id").jsonPrimitive.content, p.getValue("name").jsonPrimitive.content, isSelf = if (flag(p, "self")) true else null)
        }
        return ChatSummary("case:$name", accountId = "case", type = source.getValue("type").jsonPrimitive.content, participants = people,
            participantCount = source["participantCount"]?.jsonPrimitive?.int ?: people.size,
            capabilities = ChatCapabilities(readReceipts = source["readReceipts"]?.jsonPrimitive?.booleanOrNull))
    }

    private fun messageOf(chat: ChatSummary, source: JsonObject, index: Int): ChatMessage {
        val from = source["from"]?.jsonPrimitive?.content ?: "me"
        val delivery = MessageDelivery(source["sendState"]?.jsonPrimitive?.contentOrNull, source["delivered"]?.jsonPrimitive?.int,
            seen = source["seen"]?.jsonPrimitive?.booleanOrNull,
            seenBy = source["seenBy"]?.jsonObject?.mapValues { it.value.jsonPrimitive.booleanOrNull }.orEmpty(),
            readMark = source["readMark"]?.jsonArray?.map { it.jsonPrimitive.content })
        return ChatMessage(source.getValue("id").jsonPrimitive.content, chat.id, senderId = from, timestamp = at.plusSeconds(index.toLong()),
            sortKey = "%04d".format(index), text = "Synthetic words", type = source["type"]?.jsonPrimitive?.content ?: "text", isOutgoing = from == "me",
            isDeleted = flag(source, "deleted"), delivery = delivery)
    }

    private fun flag(item: JsonObject, name: String) = item[name]?.jsonPrimitive?.boolean ?: false
}
