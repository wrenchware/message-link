package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonNull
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
 * The phone's shown-unread rule held to the PC's table of cases (tests/MessageLink.ContractTests/Fixtures/shown-unread-cases.json, which the harness's
 * ShownUnreadChecks holds the PC's ShownUnread to): the same rows give the same count, mark and counted, so the phone never counts differently.
 */
class ShownUnreadTest {
    private val at = Instant.parse("2026-11-29T12:00:00Z")

    @Test
    fun theTableOfCasesGivesThePcsVerdicts() {
        // Gradle runs unit tests from the app module's folder.
        val file = File("../../tests/MessageLink.ContractTests/Fixtures/shown-unread-cases.json")
        val cases = Json.parseToJsonElement(file.readText()).jsonObject.getValue("cases").jsonArray.map { it.jsonObject }
        assertTrue("the table is there", cases.size >= 20)
        for (case in cases) {
            val name = case.getValue("name").jsonPrimitive.content
            val source = case.getValue("chat").jsonObject
            val call = source["call"]?.jsonPrimitive?.contentOrNull
            val chat = ChatSummary(
                id = "google-direct:$name", title = name, network = "Google Messages",
                lastActivity = if (source["lastActivity"] is JsonNull) null else at,
                unreadCount = source["unreadCount"]?.jsonPrimitive?.int ?: 0,
                isMuted = flag(source, "muted"), isArchived = flag(source, "archived"), isSpam = flag(source, "spam"), isCallHistory = call != null,
                preview = ChatMessage(id = "m", chatId = "google-direct:$name", senderId = "someone", timestamp = at, sortKey = "0001",
                    type = if (call == null) "text" else "system", isOutgoing = flag(source, "outgoingLast"), callKind = call),
            )
            val read = listOfNotNull(time(case, "readHere"), time(case, "readLocally")).maxOrNull()
            val verdict = ShownUnread.of(chat, flag(source, "markedUnread"), read, flag(case, "countsSpam"))
            val expect = case.getValue("expect").jsonObject
            assertEquals(name, ShownUnread(expect.getValue("count").jsonPrimitive.int, expect.getValue("marked").jsonPrimitive.boolean,
                expect.getValue("counted").jsonPrimitive.boolean), verdict)
        }
    }

    private fun flag(item: JsonObject, name: String) = item[name]?.jsonPrimitive?.boolean ?: false
    private fun time(item: JsonObject, name: String) = item[name]?.jsonPrimitive?.contentOrNull?.let(Instant::parse)
}
