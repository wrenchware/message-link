package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.NotSent
import com.natvlabs.messagelink.model.Status
import com.natvlabs.messagelink.protocol.ChatMessage
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.time.OffsetDateTime
import java.util.TimeZone

/**
 * The phone's list order held to the PC's table of cases (tests/MessageLink.ContractTests/Fixtures/inbox-order-cases.json, which the harness's
 * InboxOrderChecks holds the PC's InboxOrder to): the same conversations come out in the same order on both. Each row is a conversation the server's list
 * dates at the row's time, holding the row's newest message through the server's mapping, on a phone whose clocks fall back an hour in November.
 */
class InboxOrderTest {
    @Test
    fun theTableOfCasesGivesThePcsOrder() {
        // Gradle runs unit tests from the app module's folder.
        val file = File("../../tests/MessageLink.ContractTests/Fixtures/inbox-order-cases.json")
        val cases = Json.parseToJsonElement(file.readText()).jsonObject.getValue("cases").jsonArray.map { it.jsonObject }
        assertTrue("the table is there", cases.size >= 10)
        val zone = TimeZone.getDefault()
        TimeZone.setDefault(TimeZone.getTimeZone("America/New_York"))
        try {
            for (case in cases) {
                val name = case.getValue("name").jsonPrimitive.content
                val chats = case.getValue("rows").jsonArray.map { chatOf(it.jsonObject) }
                val promoted = case["promoted"]?.jsonPrimitive?.content
                val expect = case.getValue("expect").jsonArray.map { it.jsonPrimitive.content }
                assertEquals(name, expect, InboxOrder.of(chats, promoted).map { it.id })
            }
        } finally {
            TimeZone.setDefault(zone)
        }
    }

    private fun chatOf(row: JsonObject): Chat {
        val id = row.getValue("id").jsonPrimitive.content
        val time = row.getValue("time").takeIf { it !is JsonNull }?.let { OffsetDateTime.parse(it.jsonPrimitive.content).toInstant() }
        // The newest message this phone holds, which the list's time may be ahead of or behind.
        val messages = listOfNotNull(row["message"]?.let { at ->
            messageOf(ChatMessage(id = "$id-newest", chatId = "google-direct:$id", timestamp = OffsetDateTime.parse(at.jsonPrimitive.content).toInstant(), text = "Sample"), null) })
        // A send of this phone's that did not go, after the server's messages as the live inbox lists its sends, Not sent on its row.
        val unsent = row["unsent"]?.let { at ->
            messageOf(ChatMessage(id = "local:$id", chatId = "google-direct:$id", timestamp = OffsetDateTime.parse(at.jsonPrimitive.content).toInstant(), text = "Sample",
                isOutgoing = true), null, status = Status.Failed)!!.copy(notSent = NotSent(null, canRetry = true, canEdit = true, sendId = "local:$id"))
        }
        return Chat(id, "Sample", emptyList(), emptyList(), pinned = row["pinned"]?.jsonPrimitive?.boolean ?: false,
            pinRank = row["pinRank"]?.jsonPrimitive?.int ?: Int.MAX_VALUE, messages = messages + listOfNotNull(unsent), lastActivity = time)
    }
}
