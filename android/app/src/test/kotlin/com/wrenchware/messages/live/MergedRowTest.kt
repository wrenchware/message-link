package com.wrenchware.messages.live

import com.wrenchware.messages.protocol.ChatMessage
import com.wrenchware.messages.protocol.ChatParticipant
import com.wrenchware.messages.protocol.ChatSummary
import com.wrenchware.messages.protocol.RowJson
import com.wrenchware.messages.protocol.SharedKeys
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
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
 * The phone's merged row held to the PC's table of cases (tests/MessageLink.ContractTests/Fixtures/merged-row-cases.json, which the harness's
 * MergedRowChecks holds the PC's MergedConversations to): the same members give the same count, counted and time.
 */
class MergedRowTest {
    @Test
    fun theTableOfCasesGivesThePcsRow() {
        val cases = MergedRowCases.load()
        assertTrue("the table is there", cases.size >= 20)
        for (case in cases) {
            val inbox = OfflineInbox(case.kept)
            val merge = inbox.mergeRows.single()
            val row = inbox.mergedRow(merge, MergeEdits.displayMembers(merge, inbox.byId))
            assertEquals(case.name, MergedRow(case.count, case.counted, case.lastActivity), row)
        }
    }

    /** Opening a merge marks its texts read, so a call record older than all of them is not marked on Google Voice, and spam never is. */
    @Test
    fun openingAMergeMarksNoCallItsTextsReadThrough() {
        val now = Instant.parse("2026-11-29T12:00:00Z")
        fun chat(id: String, minutes: Long, call: Boolean = false, spam: Boolean = false) =
            ChatSummary(id = id, network = if (call) "Google Voice" else "Google Messages", unreadCount = 1, lastActivity = now.plusSeconds(minutes * 60),
                isCallHistory = call, isSpam = spam)
        val read = chat("google-direct:read", 0)
        val unreadText = chat("gvoice:me:t.text", -1)
        val oldCall = chat("gvoice:me:c1", -60, call = true)
        val sameMoment = chat("gvoice:me:c2", 0, call = true)
        val newCall = chat("gvoice:me:c3", 1, call = true)
        val spam = chat("gvoice:me:spam", 2, spam = true)
        assertEquals(listOf(read.id, unreadText.id, newCall.id), MergeEdits.toMarkRead(listOf(read, unreadText, oldCall, sameMoment, newCall, spam)).map { it.id })
    }
}

/** merged-row-cases.json, each case as the phone keeps it: the members' rows, the merge's row and the marks on any device. */
object MergedRowCases {
    class Case(val name: String, val kept: Remembered, val count: Int, val counted: Boolean, val lastActivity: Instant?)

    private val at = Instant.parse("2026-11-29T12:00:00Z")
    val profile = SharedKeys.profileOf("merged-row-cases")!!

    fun load(): List<Case> {
        // Gradle runs unit tests from the app module's folder.
        val file = File("../../tests/MessageLink.ContractTests/Fixtures/merged-row-cases.json")
        return Json.parseToJsonElement(file.readText()).jsonObject.getValue("cases").jsonArray.map { it.jsonObject }.map { case ->
            val sources = case.getValue("members").jsonArray.map { it.jsonObject }
            val members = sources.map(::memberOf)
            val rows = HashMap<String, JsonElement>()
            val merge = JsonObject(mapOf(
                "Id" to JsonPrimitive("merged:case"), "Title" to JsonPrimitive("Synthetic merge"),
                "Members" to JsonArray(members.map { RowJson.encodeToJsonElement(ChatSummary.serializer(), it.copy(isMarkedUnread = false)) }),
                "MarkedUnread" to JsonPrimitive(case["merge"]?.jsonObject?.let { flag(it, "markedUnread") } ?: false),
            ))
            rows[SharedKeys.Merges.keyOf(profile)] = JsonArray(listOf(merge))
            for ((i, source) in sources.withIndex()) {
                if (flag(source, "markedUnread")) rows[PreferenceRows.key(profile, members[i].id, "MarkedUnread")] = PreferenceRows.on()
                time(source, "readHere")?.let { rows[ReadHereEdits.key(profile)] = ReadHereEdits.mark(rows[ReadHereEdits.key(profile)], members[i].id, it) }
            }
            val expect = case.getValue("expect").jsonObject
            Case(case.getValue("name").jsonPrimitive.content, Remembered(members, shared = rows, profile = profile),
                expect.getValue("count").jsonPrimitive.int, flag(expect, "counted"), time(expect, "lastActivity"))
        }
    }

    // As MergedRowChecks makes each member: a text on Google Messages, a call record on Google Voice, Meta AI's reply in Messenger.
    private fun memberOf(source: JsonObject): ChatSummary {
        val name = source.getValue("name").jsonPrimitive.content
        val call = source["call"]?.jsonPrimitive?.contentOrNull
        val shape = source["preview"]?.jsonPrimitive?.contentOrNull
        val (id, network) = when {
            call != null -> "gvoice:case:c.$name" to "Google Voice"
            shape == "metaAi" -> "messenger:case:$name" to "Messenger"
            else -> "google-direct:case-$name" to "Google Messages"
        }
        val activity = if (source["at"] is JsonNull) null else time(source, "at") ?: at
        val outgoing = flag(source, "outgoingLast")
        val sender = if (shape == "metaAi") "fb:156025504001094" else if (outgoing) "me" else "person-$name"
        val text = if (shape == "blank" || shape == "metaAi" || call != null) null else "Synthetic words"
        val preview = ChatMessage(id = "m-$name", chatId = id, senderId = sender, timestamp = activity ?: at, sortKey = "0001", text = text,
            type = if (call == null) "text" else "system", isOutgoing = outgoing, isDeleted = shape == "deleted", callKind = call)
        return ChatSummary(id = id, accountId = "case", title = "Synthetic $name", network = network, type = "single", lastActivity = activity,
            unreadCount = source["unreadCount"]?.jsonPrimitive?.int ?: 0, isSpam = flag(source, "spam"), isCallHistory = call != null, preview = preview,
            participants = listOf(ChatParticipant("person-$name", "Synthetic $name")), participantCount = 1)
    }

    private fun flag(item: JsonObject, name: String) = item[name]?.jsonPrimitive?.boolean ?: false
    private fun time(item: JsonObject, name: String) = item[name]?.jsonPrimitive?.contentOrNull?.let(Instant::parse)
}
