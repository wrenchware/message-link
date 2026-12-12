package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Status
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.MessageAttachment
import com.natvlabs.messagelink.protocol.MessageDelivery
import com.natvlabs.messagelink.protocol.OutcomeUnknown
import com.natvlabs.messagelink.protocol.ProtocolError
import com.natvlabs.messagelink.protocol.SendReceipt
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.double
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.time.Duration
import java.time.Instant

/**
 * The window's cases for which copy is a send's own (Fixtures/send-copies.json) and how a send's answer reads (Fixtures/send-answers.json), written by the
 * harness's SendCasesChecks: the phone's Outbox.match and SendReading give the same answers, so a change to either side's rule fails until both agree. Gradle
 * runs unit tests from the module's folder (android/app).
 */
class SendCasesTest {
    private val chat = "google-direct:cases"
    private val at: Instant = Instant.parse("2026-12-04T12:00:00Z")

    private fun fixture(name: String): JsonObject {
        val file = File("../../tests/MessageLink.ContractTests/Fixtures/$name")
        assertTrue("the fixture $name is missing", file.isFile)
        return Json.parseToJsonElement(file.readText()).jsonObject
    }

    private fun JsonElement?.text() = if (this == null || this is JsonNull) null else jsonPrimitive.contentOrNull

    private fun attachments(row: JsonObject, id: String): List<MessageAttachment> = when (row["file"].text()) {
        "photo" -> List(row["photos"]!!.jsonPrimitive.int) { MessageAttachment(name = "$id$it.jpg", type = "img", id = "$id$it", mimeType = "image/jpeg") }
        "document" -> listOf(MessageAttachment(name = "$id.pdf", type = "file", id = id, mimeType = "application/pdf"))
        else -> emptyList()
    }

    @Test
    fun matchesEveryCopyAsTheWindowDoes() {
        val table = fixture("send-copies.json")
        assertEquals(Outbox.EARLY.seconds, table["earlySeconds"]!!.jsonPrimitive.int.toLong())
        assertEquals(LiveInbox.MATCH_WINDOW.seconds, table["windowSeconds"]!!.jsonPrimitive.int.toLong())
        val cases = table["cases"]!!.jsonArray
        assertTrue(cases.size > 15)
        for (element in cases) {
            val case = element.jsonObject
            val name = case["name"].text()
            val sends = case["sends"]!!.jsonArray.map { it.jsonObject }.map { send ->
                val id = send["id"].text()!!
                val file = send["file"].text()
                val photos = send["photos"]!!.jsonPrimitive.int
                OutboxSend(
                    "local:$id", chat, send["words"].text()!!, at,
                    when (send["state"].text()) {
                        "unconfirmed" -> Status.Unconfirmed
                        "unknown" -> Status.Unknown
                        "refused" -> Status.Failed
                        else -> Status.Sending
                    },
                    receiptId = send["receipt"].text(),
                    albumSize = if (file == "photo" && photos > 1) photos else null,
                    fileKind = when { file == "photo" && photos == 1 -> "image"; file == "document" -> "application"; else -> null },
                    asked = true,
                    known = send["held"]!!.jsonArray.map { it.text()!! }.toSet(),
                )
            }
            val server = case["copies"]!!.jsonArray.map { it.jsonObject }.map { copy ->
                val id = copy["id"].text()!!
                ChatMessage(id = id, chatId = chat, timestamp = at.plusMillis((copy["at"]!!.jsonPrimitive.double * 1000).toLong()), text = copy["words"].text(),
                    isOutgoing = copy["own"]!!.jsonPrimitive.boolean, pendingId = copy["pendingId"].text(), attachments = attachments(copy, id),
                    delivery = MessageDelivery(sendState = "SUCCESS"))
            }
            val found = Outbox.match(sends, server, emptyMap(), LiveInbox.MATCH_WINDOW).matches.associate { it.localId.removePrefix("local:") to it.copy?.id }
            for ((send, copy) in case["matches"]!!.jsonObject) assertEquals("case $name, send $send", copy.text(), found[send])
        }
    }

    @Test
    fun readsEveryAnswerAsTheWindowDoes() {
        val table = fixture("send-answers.json")
        assertEquals(LiveInbox.UNCONFIRMED_AFTER_MS / 1000, table["notConfirmedAfterSeconds"]!!.jsonPrimitive.int.toLong())
        val sendChat = table["chatId"].text()!!
        val cases = table["cases"]!!.jsonArray
        assertTrue(cases.size > 15)
        for (element in cases) {
            val case = element.jsonObject
            val receipt = case["receipt"] as? JsonObject
            val error = case["error"] as? JsonObject
            val reading = when {
                receipt != null -> SendReading.of(sendChat, SendReceipt(receipt["chatId"].text()!!, receipt["pendingMessageId"].text()!!,
                    (receipt["pendingMessageIds"] as? kotlinx.serialization.json.JsonArray)?.map { it.text()!! }))
                error != null -> SendReading.of(ProtocolError(error["code"].text()!!, "Synthetic refusal", done = error["done"]!!.jsonPrimitive.boolean,
                    outcomeUnknown = error["outcomeUnknown"]!!.jsonPrimitive.boolean))
                case["unreadable"]!!.jsonPrimitive.boolean -> SendReading.of(kotlinx.serialization.SerializationException("Synthetic unreadable answer"))!!
                else -> SendReading.of(OutcomeUnknown("synthetic-operation"))!!
            }
            assertEquals("answer ${case["name"].text()}", case["reads"].text(), reading.kind.name.lowercase())
        }
    }

    @Test
    fun aFailureThatIsNotTheServersAnswerIsNotRead() {
        assertEquals(null, SendReading.of(IllegalStateException("not an answer")))
        assertEquals(Duration.ofMinutes(2), LiveInbox.MATCH_WINDOW)
    }
}
