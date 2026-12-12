package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatCapabilities
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatParticipant
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.MessageAttachment
import com.natvlabs.messagelink.protocol.RowJson
import com.natvlabs.messagelink.protocol.WireJson
import com.natvlabs.messagelink.ui.common.scheduledWords
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.io.File
import java.time.Instant

/**
 * Every kind of shared row the phone writes, made from fixed inputs and held against tests/MessageLink.ContractTests/Fixtures/android-shared-rows.json,
 * which the PC's harness reads with the PC's own types (AndroidSharedRowsChecks): so a row the phone writes is one the PC reads. Test-Protocol.ps1 names the
 * file; -WriteFixture writes it afresh after a deliberate change.
 */
class SharedRowsFixtureTest {
    private val now = Instant.parse("2026-10-16T16:00:00Z")

    private fun summary(id: String, title: String) = ChatSummary(
        id = id, accountId = "google-direct:paired", title = title, network = "Google Messages", type = "single", lastActivity = now, unreadCount = 2,
        capabilities = ChatCapabilities(reply = 1, reaction = 1), participants = listOf(ChatParticipant("p:$id", title, isSelf = false), ChatParticipant("me", "Me", isSelf = true)),
        participantCount = 2, expectedTransport = "RCS",
    )

    private fun rows(): JsonObject {
        val dad = "google-direct:dad"
        val merged = "merged:00112233445566778899aabbccddeeff"
        val merge = MergeEdits.create(null, merged, "Dad", listOf(MergeEdits.snapshot(summary(dad, "Dad")), MergeEdits.snapshot(summary("google-direct:dad2", "Dad (work)"))))
        val archived = MergeEdits.set(merge, merged, mapOf("Archived" to kotlinx.serialization.json.JsonPrimitive(true)), now)
        val labels = LabelEdits.merge(LabelEdits.create(null, "0123456789abcdef0123456789abcdef", "Errands", "teal", dad), merged, listOf(dad))
        return JsonObject(linkedMapOf<String, JsonElement>(
            "merges" to archived,
            "labels" to labels,
            "pinned" to PreferenceRows.on(),
            "unpinned" to PreferenceRows.off(),
            "mutedUntil" to PreferenceRows.on(until = now.plusSeconds(3600).toEpochMilli()),
            "serviceMuteSetAside" to PreferenceRows.off(setAside = -1),
            "archivedHere" to PreferenceRows.on(at = now.toEpochMilli()),
            "pinnedOrder" to PreferenceRows.pinnedOrder(null, dad, true),
            "snooze" to PreferenceRows.snooze("0A1B2C", dad, now.plusSeconds(1800)),
            "draft" to DraftRows.value("Pick up milk")!!,
            "readHere" to ReadHereEdits.mark(null, dad, now),
            // A merged conversation pinned to one service ("Always send with"), then the pin taken off: the choice stays.
            "pinnedRoute" to MergeEdits.pinRoute(archived, merged, dad, now),
            "unpinnedRoute" to MergeEdits.unpinRoute(MergeEdits.pinRoute(archived, merged, dad, now), merged, now.plusSeconds(60), emptyList()),
            "chosenRoute" to MergeEdits.chooseRoute(archived, merged, "google-direct:dad2", now, emptyList()),
            "labelEdited" to LabelEdits.recolour(LabelEdits.rename(labels, "0123456789abcdef0123456789abcdef", "Chores"), "0123456789abcdef0123456789abcdef", "pink"),
            "labelDeleted" to LabelEdits.delete(labels, "0123456789abcdef0123456789abcdef"),
            "readHereSettled" to ReadHereEdits.drop(ReadHereEdits.mark(null, dad, now), mapOf(dad to now)),
            // A draft with the message it answers, and a reply chosen before any words: the PC keeps both (ComposerViewModel.IsEmpty).
            "draftReply" to DraftRows.value("On my way", "dad-m1", DraftRows.replyPreview(message("dad-m1", "Running late?\nSee you at 6\n")))!!,
            "draftReplyOnly" to DraftRows.value("", "dad-m2", DraftRows.replyPreview(message("dad-m2", photo)))!!,
            // Not rows: the reply's line as the phone words it, each beside the message, which the harness words with the PC's own PreviewText.
            "replyPreviews" to JsonArray(previewed().map { m ->
                JsonObject(mapOf("message" to WireJson.encodeToJsonElement(ChatMessage.serializer(), m), "preview" to JsonPrimitive(DraftRows.replyPreview(m))))
            }),
            // Nor these: each status the server writes on a scheduled row, as the phone reads the row and words it, which the harness reads and words with
            // the PC's own ScheduledRowJson and ScheduledSendRows.Describe. A message on its way is drawn as a send on the PC, and a moved one exists only there.
            "scheduledWords" to JsonArray(scheduledStatuses.map { (state, reason) ->
                val row = ScheduledRow("host:scheduled:words", "google-direct:dad", "On my way", Instant.parse("2026-10-16T20:00:00Z"), state = state, reason = reason)
                JsonObject(mapOf("row" to RowJson.encodeToJsonElement(ScheduledRow.serializer(), row), "words" to JsonPrimitive(scheduledWords(row.status, "8:00 PM"))))
            }),
            // Star: saved messages as the phone writes them, each beside its key; the harness reads them with SavedMessages and lists them as the PC does.
            "savedRows" to JsonArray(savedMade().map { (key, row) -> JsonObject(mapOf("key" to JsonPrimitive(key), "row" to row)) }),
            // Photos: each conversation beside the id the phone files its photo under, which the harness asks the PC's AvatarOverrideIdentity for, and
            // the key of that id under a profile; then a photo's row and the row that shows the service's picture again.
            "avatarIds" to JsonArray(photoChats().map { chat ->
                JsonObject(mapOf("chat" to WireJson.encodeToJsonElement(ChatSummary.serializer(), chat), "id" to JsonPrimitive(AvatarRows.idOf(chat)),
                    "key" to JsonPrimitive(AvatarRows.key("0A1B2C", AvatarRows.idOf(chat)))))
            }),
            "avatarPhoto" to AvatarRows.value(byteArrayOf(0x89.toByte(), 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)),
            "avatarService" to AvatarRows.value(null),
            // Names: filed under the photos' ids (NameRows); a name's key under a profile and its row, which the harness reads with SharedRows.ReadName.
            "nameKey" to JsonPrimitive(NameRows.key("0A1B2C", "contact:google voice:p:dad")),
            "nameRow" to NameRows.value("  Dad's cell  ")!!,
            // Nor these: whether the phone takes two conversations for one Google Voice person (the merges it refuses), which the harness asks the PC's
            // own SameVoicePerson.
            "voicePeople" to JsonArray(voicePairs().map { (member, candidate) ->
                JsonObject(mapOf(
                    "member" to WireJson.encodeToJsonElement(ChatSummary.serializer(), member),
                    "candidate" to WireJson.encodeToJsonElement(ChatSummary.serializer(), candidate),
                    "same" to JsonPrimitive(MergeEdits.sameVoicePerson(member, candidate)),
                ))
            }),
        ))
    }

    private val photo = MessageAttachment(type = "img", mimeType = "image/jpeg", id = "p1")

    // A photo with words, its reactions and receipts (which a saved copy leaves out), from a Google conversation; and a Google Voice message whose ids hold
    // every kind of character the PC's JSON escapes, so the key is proved byte for byte. Saved a minute apart, the Voice one last.
    private fun savedMade(): List<Pair<String, JsonElement>> {
        val google = "google:0A1B2C"
        val dadPhoto = message("dad-m3", "Look at this", photo).copy(
            reactions = listOf(com.natvlabs.messagelink.protocol.MessageReaction("like", "p:google-direct:dad")),
            delivery = com.natvlabs.messagelink.protocol.MessageDelivery(sendState = "SUCCESS", seen = true, seenBy = mapOf("p:google-direct:dad" to true)),
        )
        val voiceScope = "gvoice:5a4d91e0c3b2f817"
        val voiceChat = "gvoice:5a4d91e0c3b2f817:t.+15550100"
        val voiceId = buildString { append("vm \"1\" <b>&'`\\/ "); append(0xE9.toChar()); appendCodePoint(0x1F600); append('\n'); append(0x7F.toChar()) }
        val voice = ChatSummary(id = voiceChat, accountId = "gvoice:5a4d91e0c3b2f817", title = "Grandma", network = "Google Voice", lastActivity = now,
            participants = listOf(ChatParticipant("p:+15550100", "Grandma", isSelf = false)), participantCount = 2)
        val voicemail = ChatMessage(id = voiceId, chatId = voiceChat, senderId = "p:+15550100", senderName = "Grandma", timestamp = now, sortKey = "0001",
            text = "Call me back", type = "text", callKind = "voicemail",
            attachments = listOf(MessageAttachment(type = "audio", mimeType = "audio/mpeg", id = "gvoice-media:vm1", durationSeconds = 12.5)))
        return listOf(
            SavedRows.key(google, "google-direct:dad", dadPhoto.id) to SavedRows.value(google, summary("google-direct:dad", "Dad"), dadPhoto, now),
            SavedRows.key(voiceScope, voiceChat, voiceId) to SavedRows.value(voiceScope, voice, voicemail, now.plusSeconds(60)),
        )
    }

    private fun message(id: String, text: String? = null, attachment: MessageAttachment? = null) = ChatMessage(
        id = id, chatId = "google-direct:dad", senderId = "p:google-direct:dad", senderName = "Dad", timestamp = now, sortKey = id, text = text, type = "text",
        attachments = listOfNotNull(attachment),
    )

    private fun message(id: String, attachment: MessageAttachment) = message(id, null, attachment)

    // A one-to-one Google conversation (its person's photo), a Messenger one whose own person is not marked, a group, a one-to-one Google lists its person
    // twice in, one whose other person has no id, and a merge (each the conversation's own photo).
    private fun photoChats() = listOf(
        summary("google-direct:dad", "Dad"),
        ChatSummary(id = "messenger:42", accountId = "messenger", title = "Ann", network = "Messenger", participants = listOf(ChatParticipant("fb:42", "Ann"))),
        summary("google-direct:team", "Team").copy(type = "group", participants = listOf(ChatParticipant("p:1", "One"), ChatParticipant("p:2", "Two"),
            ChatParticipant("me", "Me", isSelf = true))),
        summary("google-direct:twice", "Twice").copy(participants = listOf(ChatParticipant("p:a", "A"), ChatParticipant("p:b", "A"))),
        summary("google-direct:noid", "No id").copy(participants = listOf(ChatParticipant(" ", "Nobody"), ChatParticipant("p:x", "X"))),
        summary("merged:00112233445566778899aabbccddeeff", "Dad").copy(memberChatIds = listOf("google-direct:dad", "google-direct:dad2")),
    )

    // Each way the PC words a message it answers: words, words over many lines and too long, a message taken back, and each kind of attachment alone.
    private fun previewed() = listOf(
        message("w1", "Running late?\r\nSee you at 6\n"),
        message("w2", "x".repeat(200)),
        message("w3", "Look at this", photo),
        message("w4").copy(isDeleted = true),
        message("a1", photo),
        message("a2", MessageAttachment(type = "img", mimeType = "image/gif", isGif = true)),
        message("a3", MessageAttachment(type = "img", mimeType = "image/webp", isSticker = true)),
        message("a4", MessageAttachment(type = "audio", mimeType = "audio/ogg", isVoiceNote = true)),
        message("a5", MessageAttachment(type = "video", mimeType = "video/mp4")),
        message("a6", MessageAttachment(name = "Lease.pdf", type = "file", mimeType = "application/pdf")),
        // Recordings that are not voice notes: Messenger's and Instagram's voice message (plain audio named as one), Messenger's other audio, a file
        // somebody attached, Google Messages' identifier for a name, and one with no name.
        message("r1", MessageAttachment(name = "Voice message", type = "audio", mimeType = "audio/mp4")),
        message("r2", MessageAttachment(name = "Audio", type = "audio", mimeType = "audio/ogg")),
        message("r3", MessageAttachment(name = "Band practice.m4a", type = "audio", mimeType = "audio/mp4")),
        message("r4", MessageAttachment(name = "0f8fad5b-d9cb-469f-a165-70867728950e", type = "audio", mimeType = "audio/amr")),
        message("r5", MessageAttachment(type = "audio")),
        // A reply Hermes wrote, read without its Markdown; and the words the user typed to it, as written.
        message("h1", "## Saturday at the lake trail\n\nBring **water** and *sunscreen*:\n\n- Leave at `8:00`\n- Park at the [north lot](https://example.com/lot)\n\n> Rain after 4\n\n---\n\n```\nloop 6.2 mi\n```")
            .copy(chatId = "hermes:default", senderId = "hermes:default", senderName = "Hermes"),
        message("h2", "## not a heading, **as typed**").copy(chatId = "hermes:default", senderId = "me", isOutgoing = true),
        message("s1").copy(type = "system"),
        // Meta AI's reply with nothing the bridge could read.
        message("m1").copy(chatId = "messenger:meta", senderId = "fb:156025504001094"),
    )

    private fun voice(
        id: String, account: String = "gvoice:me", person: String = "p:+15550100", type: String = "single", spam: Boolean = false, network: String = "Google Voice",
    ) =
        ChatSummary(
            id = id, accountId = account, title = "Grandma", network = network, type = type, lastActivity = now, isSpam = spam,
            participants = listOf(ChatParticipant(person, "Grandma", isSelf = false), ChatParticipant("me", "Me", isSelf = true)), participantCount = 2,
        )

    // A person's texts and call records on one account are one history; another account, another person, a group or Google Messages is not; a spam one
    // counts only from the side that is not spam.
    private fun voicePairs() = listOf(
        voice("gvoice:me:texts") to voice("gvoice:me:calls"),
        voice("gvoice:me:texts") to voice("gvoice:work:calls", account = "gvoice:work"),
        voice("gvoice:me:texts") to voice("gvoice:me:other", person = "p:+15550111"),
        voice("gvoice:me:texts") to voice("gvoice:me:group", type = "group"),
        voice("gvoice:me:texts") to voice("google-direct:grandma", network = "Google Messages"),
        voice("gvoice:me:texts") to voice("gvoice:me:spam", spam = true),
        voice("gvoice:me:spam", spam = true) to voice("gvoice:me:texts"),
    )

    private val scheduledStatuses = listOf("waiting" to "none") +
        listOf("none", "closed", "offline", "refused", "late", "account", "unconfirmed").map { "notSent" to it }

    @Test
    fun rowsAreTheOnesThePcReads() {
        val path = System.getenv("MESSAGES_ROW_FIXTURE")
        assumeTrue("MESSAGES_ROW_FIXTURE names no fixture; run android/Test-Protocol.ps1", path != null)
        val file = File(path!!)
        val made = pretty.encodeToString(JsonElement.serializer(), rows()) + "\n"
        if (System.getenv("MESSAGES_ROW_FIXTURE_WRITE") == "1") file.writeText(made)
        assertEquals("The phone's rows changed: if on purpose, run android\\Test-Protocol.ps1 -WriteFixture and the harness's AndroidSharedRowsChecks", file.readText().replace("\r\n", "\n"), made)
    }

    private val pretty = Json { prettyPrint = true }
}
