package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.RowJson
import com.natvlabs.messagelink.protocol.ServiceMute
import com.natvlabs.messagelink.protocol.SharedKeys
import com.natvlabs.messagelink.ui.common.clockTime
import com.natvlabs.messagelink.ui.common.unmuteWords
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.time.Instant
import java.time.LocalDateTime
import java.time.ZoneId

/**
 * How a row shows pin, mute, archive, marked unread and Remind me later, held to the table of cases (tests/MessageLink.ContractTests/Fixtures/
 * conversation-preferences-cases.json) the harness's ConversationPreferenceCaseChecks holds the PC to, and the rows a change writes.
 */
class ConversationPreferencesTest {
    private val profile = SharedKeys.profileOf("local")!!

    @Test
    fun theTableOfCasesGivesWhatThePcShows() {
        // Gradle runs unit tests from the app module's folder.
        val file = Json.parseToJsonElement(File("../../tests/MessageLink.ContractTests/Fixtures/conversation-preferences-cases.json").readText()).jsonObject
        val now = Instant.parse(file.getValue("now").jsonPrimitive.content)
        val cases = file.getValue("cases").jsonArray.map { it.jsonObject }
        assertTrue("the table is there", cases.size >= 30)
        for (case in cases) {
            val name = case.getValue("name").jsonPrimitive.content
            val rows = HashMap<String, JsonElement>()
            case["preferences"]?.jsonObject?.forEach { (chatId, settings) ->
                settings.jsonObject.forEach { (setting, value) -> rows[PreferenceRows.key(profile, chatId, setting)] = value }
            }
            case["snoozes"]?.jsonObject?.forEach { (chatId, until) ->
                val id = if (chatId == "merge") MERGE else chatId
                rows[SharedKeys.Snooze.keyOf(profile, id)] = PreferenceRows.snooze(profile, id, Instant.parse(until.jsonPrimitive.content))
            }
            val shown = case["merge"]?.jsonObject?.let { merge ->
                val members = merge.getValue("members").jsonArray.map { it.jsonObject }
                val chats = members.map(::chatOf)
                rows[SharedKeys.Merges.keyOf(profile)] = JsonArray(listOf(JsonObject(mapOf(
                    "Id" to JsonPrimitive(MERGE), "Title" to JsonPrimitive("Synthetic merge"),
                    "Members" to JsonArray(chats.map { RowJson.encodeToJsonElement(ChatSummary.serializer(), it) }),
                ) + merge.getValue("fields").jsonObject)))
                val view = SharedView(rows, profile)
                val row = view.merges.single()
                val listed = chats.filterIndexed { i, _ -> members[i]["listed"]?.jsonPrimitive?.boolean != false }.associateBy { it.id }
                MergedConversation.of(row, listed).preferences(view, now)
            } ?: ConversationPreferences.of(chatOf(case.getValue("chat").jsonObject), SharedView(rows, profile), now)
            val expect = case.getValue("expect").jsonObject
            fun flag(name: String) = expect.getValue(name).jsonPrimitive.boolean
            fun moment(name: String) = expect[name]?.jsonPrimitive?.contentOrNull?.let(Instant::parse)
            val want = ConversationPreferences.Shown(flag("pinned"), flag("muted"), moment("mutedUntil"), flag("archived"), flag("markedUnread"), moment("snoozedUntil"))
            assertEquals(name, want, shown)
        }
    }

    // The menu's Unmute names a timed mute's end in the PC's words: today's time, or the weekday and time; none for a mute until turned off.
    @Test
    fun theUnmuteCasesGiveThePcsWords() {
        val file = Json.parseToJsonElement(File("../../tests/MessageLink.ContractTests/Fixtures/conversation-preferences-cases.json").readText()).jsonObject
        val now = LocalDateTime.parse(file.getValue("unmuteNow").jsonPrimitive.content)
        val cases = file.getValue("unmute").jsonArray.map { it.jsonObject }
        assertTrue("the unmute cases are there", cases.size >= 3)
        for (case in cases) {
            val until = case.getValue("mutedUntil").jsonPrimitive.contentOrNull?.let(LocalDateTime::parse)
            val want = case.getValue("expect").jsonPrimitive.content.replace("{clock}", until?.let(::clockTime) ?: "")
            assertEquals(case.getValue("name").jsonPrimitive.content, want, unmuteWords(until?.atZone(ZoneId.systemDefault())?.toInstant(), now))
        }
    }

    @Test
    fun aMergesMarkAsReadTakesOffItsMembersOwnMarks() {
        val marked = PreferenceRows.key(profile, "messenger:m2", "MarkedUnread")
        val view = SharedView(mapOf(marked to PreferenceRows.on()), profile)
        val read = ConversationPreferences.markUnread(profile, MERGE, false, merge = true, members = listOf("google-direct:m1", "messenger:m2"), view = view)
        assertEquals(mapOf("MarkedUnread" to JsonPrimitive(false)), read.mergeFields)
        assertEquals(listOf(marked to PreferenceRows.off()), read.rows)
        // Marking it unread is the merge's own mark alone.
        val unread = ConversationPreferences.markUnread(profile, MERGE, true, merge = true, members = listOf("google-direct:m1", "messenger:m2"), view = view)
        assertEquals(emptyList<Pair<String, JsonElement?>>(), unread.rows)
    }

    @Test
    fun anArrivalLiftsOnlyAnInstagramArchiveItCameAfter() {
        val at = Instant.parse("2026-12-01T10:00:00Z")
        fun chat(id: String, sent: String) = ChatSummary(id = id, preview = ChatMessage(id = "m", chatId = id, senderId = "p", timestamp = Instant.parse(sent), type = "text"))
        val ids = listOf("instagram:new", "instagram:old", "hermes:new")
        val view = SharedView(ids.associate { PreferenceRows.key(profile, it, "Archived") to PreferenceRows.on(at = at.toEpochMilli()) }, profile)
        val lifted = ConversationPreferences.lifted(profile, listOf(chat("instagram:new", "2026-12-01T11:00:00Z"), chat("instagram:old", "2026-12-01T09:00:00Z"),
            chat("hermes:new", "2026-12-01T11:00:00Z")), view)
        assertEquals(listOf(PreferenceRows.key(profile, "instagram:new", "Archived")), lifted)
    }

    @Test
    fun unmutingTheServicesMuteSetsItAside() {
        val now = Instant.parse("2026-12-01T12:00:00Z")
        val mute = ServiceMute(Instant.parse("2026-12-01T14:00:00Z"))
        val key = PreferenceRows.key(profile, "messenger:a", "Muted")
        assertEquals(listOf(key to PreferenceRows.off(setAside = mute.key)), ConversationPreferences.mute(profile, "messenger:a", false, null, false, mute, now).rows)
        assertEquals(listOf(key to null), ConversationPreferences.mute(profile, "messenger:a", false, null, false, ServiceMute(Instant.parse("2026-12-01T11:00:00Z")), now).rows)
    }

    // A conversation as its service reports it, in the table's words.
    private fun chatOf(chat: JsonObject): ChatSummary {
        val id = chat.getValue("id").jsonPrimitive.content
        fun flag(o: JsonObject, name: String) = o[name]?.jsonPrimitive?.boolean ?: false
        val preview = chat["preview"]?.jsonObject?.let { p ->
            ChatMessage(id = "m-$id", chatId = id, senderId = if (flag(p, "outgoing")) "me" else "p-$id", timestamp = Instant.parse(p.getValue("at").jsonPrimitive.content),
                text = "Synthetic", type = p["type"]?.jsonPrimitive?.content ?: "text", isOutgoing = flag(p, "outgoing"), isDeleted = flag(p, "deleted"),
                isHidden = flag(p, "hidden"), callKind = p["callKind"]?.jsonPrimitive?.content)
        }
        val serviceMute = chat["serviceMute"]?.jsonObject?.let { ServiceMute(it["until"]?.takeIf { u -> u !is JsonNull }?.jsonPrimitive?.content?.let(Instant::parse)) }
        val network = when (id.substringBefore(':')) {
            "google-direct" -> "Google Messages"; "messenger" -> "Messenger"; "gvoice" -> "Google Voice"; "instagram" -> "Instagram"; else -> "Hermes"
        }
        return ChatSummary(id = id, accountId = "a", title = "Synthetic $id", network = network, lastActivity = preview?.timestamp, isMuted = flag(chat, "muted"),
            isPinned = flag(chat, "pinned"), isArchived = flag(chat, "archived"), preview = preview, isMarkedUnread = flag(chat, "markedUnread"),
            isCallHistory = flag(chat, "callHistory"), serviceMute = serviceMute)
    }

    private companion object {
        const val MERGE = "merged:case"
    }
}
