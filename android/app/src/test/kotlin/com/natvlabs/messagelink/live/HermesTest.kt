package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.ApprovalState
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatParticipant
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.HostState
import com.natvlabs.messagelink.protocol.MessageAttachment
import com.natvlabs.messagelink.protocol.RepeatAnswer
import com.natvlabs.messagelink.protocol.RepeatCreateParams
import com.natvlabs.messagelink.protocol.SharedKeys
import com.natvlabs.messagelink.protocol.TypingParticipant
import com.natvlabs.messagelink.protocol.TypingUpdate
import com.natvlabs.messagelink.protocol.WireJson
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant
import java.time.LocalTime
import java.util.Locale

// Hermes threads on the phone (protocol 31), from the shapes the server writes (HermesBackend.Map, ServerRepeats): local fixtures, so these hold without a
// Hermes on the sample server.
class HermesTest {
    private val chat = ChatSummary(
        id = "hermes:default", accountId = "hermes:default:account", title = "Hermes", network = "Hermes",
        participants = listOf(ChatParticipant("hermes:default:agent", "Hermes", isSelf = false), ChatParticipant("hermes:default:me", "You", isSelf = true)),
    )

    private fun said(text: String?, type: String? = null, outgoing: Boolean = false, attachments: List<MessageAttachment> = emptyList()) = ChatMessage(
        id = "hermes:default:0123456789abcdef", chatId = chat.id, senderId = if (outgoing) "hermes:default:me" else "hermes:default:agent",
        senderName = if (outgoing) null else "Hermes", timestamp = Instant.parse("2026-11-14T12:00:00Z"), text = text, type = type, isOutgoing = outgoing,
        attachments = attachments,
    )

    @Test fun aHermesThreadIsItsOwnService() {
        assertEquals(Service.Hermes, serviceOf("hermes:default"))
        assertEquals(Service.Hermes, serviceOf("hermes:work:0123456789abcdef"))
        assertEquals("Hermes", Service.Hermes.title)
        assertEquals(Service.Hermes, memberOf(chat)?.service)
        // After every other service, as the services are ordered.
        assertEquals(Service.entries.last(), Service.Hermes)
        assertTrue(isHermes("hermes:default"))
        assertFalse(isHermes("messenger:1"))
        assertFalse(isHermes(null))
    }

    // Hermes is told of no read or typing, so private reading never holds it back, and Settings leaves it out.
    @Test fun privateReadingDoesNotApply() {
        assertFalse(Service.Hermes.privateReading)
        assertTrue(Service.entries.filter { it != Service.Hermes }.all { it.privateReading })
        assertFalse(SharedView(emptyMap(), SharedKeys.profileOf("local"), null).readsPrivately(wordOf(Service.Hermes)))
        assertFalse(SharedView(emptyMap(), null, null).readsPrivately(wordOf(Service.Hermes)))
        // Every other service with no row is still read privately.
        assertTrue(SharedView(emptyMap(), SharedKeys.profileOf("local"), null).readsPrivately(wordOf(Service.Messenger)))
        // So an open, visible Hermes thread is read at once (LiveInbox's markReadNow), never held as a private read, even under a stray row naming it.
        val profile = SharedKeys.profileOf("local")!!
        val stray = SharedKeys.keyOf(profile, SharedKeys.Preferences, SharedKeys.PrivateReadingRowPrefix + wordOf(Service.Hermes))
        assertFalse(SharedView(mapOf(stray to kotlinx.serialization.json.JsonPrimitive(true)), profile, null).readsPrivately(wordOf(Service.Hermes)))
        assertFalse(wordOf(Service.Hermes) in SharedKeys.PrivateReadingWords)
    }

    // No device archives a Hermes conversation: the phone offers no Archive, and an archive row another build left on one is ignored.
    @Test fun isNeverArchived() {
        assertFalse(Service.Hermes.archivesHere)
        assertFalse(ConversationActions.offers("hermes:a").canArchive)
        assertTrue(ConversationActions.offers("instagram:a").canArchive && ConversationPreferences.archivesHere("instagram:a"))
        assertFalse(ConversationPreferences.archivesHere("messenger:a"))
    }

    // A note of the server's is a line; a prompt a repeat sent is a small "Scheduled:" label, not a bubble; Hermes's reply is a bubble.
    @Test fun notesAndScheduledPromptsAreLines() {
        val note = messageOf(said("Hermes isn't reachable.", "system"), chat)!!
        assertTrue(note.line); assertTrue(note.note)
        assertEquals("Hermes isn't reachable.", (note.body as Body.Text).text)

        val prompt = messageOf(said("Morning brief", "scheduled", outgoing = true), chat)!!
        assertTrue(prompt.line); assertTrue(prompt.note)
        assertEquals("Scheduled: Morning brief", (prompt.body as Body.Text).text)
        assertEquals("Scheduled: Morning brief", hermesLineOf(said("  Morning brief\n", "scheduled", outgoing = true)))
        assertEquals(1 + "Scheduled: ".length + 119, hermesLineOf(said("x".repeat(2000), "scheduled", outgoing = true))!!.length)

        val reply = messageOf(said("The time is 12:00 UTC."), chat)!!
        assertFalse(reply.line); assertFalse(reply.note); assertFalse(reply.outgoing)
        assertEquals("Hermes", reply.sender?.name)
        // A reply that mentions a code and a number is words, not a sign-in code.
        assertTrue(messageOf(said("Exit code 1234 from the build."), chat)!!.body is Body.Text)

        val asked = messageOf(said("What time is it?", outgoing = true), chat)!!
        assertFalse(asked.line); assertTrue(asked.outgoing)

        // The same types anywhere else keep their own rules: a "scheduled" type is Hermes's alone.
        val other = ChatMessage(id = "m", chatId = "messenger:1", senderId = "a", timestamp = Instant.EPOCH, text = "Hi", type = "scheduled")
        assertNull(hermesLineOf(other))
        assertFalse(messageOf(other, null)!!.line)
    }

    @Test fun aPictureFromHermesIsAPhoto() {
        val picture = MessageAttachment(type = "img", mimeType = "image/png", id = "hermes-media:0123456789abcdef0123456789abcdef",
            sourceUrl = "hermes-media:0123456789abcdef0123456789abcdef", width = 400.0, height = 200.0)
        val shown = messageOf(said(null, "img", attachments = listOf(picture)), chat)!!
        val photo = shown.body as Body.Photo
        assertEquals("hermes-media:0123456789abcdef0123456789abcdef", photo.picture?.key)
        assertEquals(2f, photo.aspect)
    }

    // A file deleted on the server's page stays in its message as the server writes it: its name, nothing to fetch it by, and availability "deleted".
    @Test fun aFileDeletedOnTheServerSaysSo() {
        val gone = WireJson.decodeFromString(ChatMessage.serializer(),
            """{"id":"hermes:default:0123456789abcdef","chatId":"hermes:default","senderId":"hermes:default:agent","timestamp":"2026-11-14T12:00:00Z",""" +
                """"attachments":[{"name":"report.pdf","type":"file","mimeType":null,"size":null,"id":null,"sourceUrl":null,"availability":"deleted"}]}""")
        val file = messageOf(gone, chat)!!.body as Body.File
        assertTrue(file.deleted)
        assertEquals("report.pdf", file.name)
        assertNull(file.media)
        assertEquals("File deleted", com.natvlabs.messagelink.ui.common.messageWords(messageOf(gone, chat)!!))
        // Its words stay what the preview shows; the files Hermes still has are files as before.
        assertEquals("Here it is.", com.natvlabs.messagelink.ui.common.messageWords(messageOf(gone.copy(text = "Here it is."), chat)!!))
        val kept = MessageAttachment(name = "report.pdf", type = "file", mimeType = "application/pdf", size = 2048, id = "hermes-media:0123456789abcdef0123456789abcdef")
        val still = messageOf(said(null, attachments = listOf(kept)), chat)!!.body as Body.File
        assertFalse(still.deleted)
        assertEquals("hermes-media:0123456789abcdef0123456789abcdef", still.media?.key)
        assertEquals("File: report.pdf", com.natvlabs.messagelink.ui.common.messageWords(messageOf(said(null, attachments = listOf(kept)), chat)!!))
    }

    // Hermes's tool progress, as the typing frame carries it ("status", left out when null).
    @Test fun typingCarriesWhatHermesIsDoing() {
        val frame = WireJson.decodeFromString(TypingUpdate.serializer(),
            """{"chatId":"hermes:default","participants":[{"userId":"hermes:default:agent","displayName":"Hermes","expiresAt":"2026-11-14T12:00:30+00:00","status":"Using terminal: date -u"}]}""")
        val typer = frame.participants.single()
        assertEquals("Using terminal: date -u", typingLine(typer))
        val plain = WireJson.decodeFromString(TypingUpdate.serializer(),
            """{"chatId":"messenger:1","participants":[{"userId":"a","displayName":"A","expiresAt":"2026-11-14T12:00:30+00:00"}]}""")
        assertNull(plain.participants.single().status)
        assertNull(typingLine(plain.participants.single()))
        assertNull(typingLine(TypingParticipant(status = "  \n ")))
        assertEquals("Reading a file", typingLine(TypingParticipant(status = "\n  Reading a file  \nmore")))
        assertEquals(80, typingLine(TypingParticipant(status = "y".repeat(300)))!!.length)
    }

    @Test fun theHostSaysWhatHermesIsAndWhetherItRepeats() {
        // An older server still sends canConfigure, always false; the phone reads past it.
        val state = WireJson.decodeFromString(HostState.serializer(),
            """{"scopes":[{"scope":"hermes:","connected":true,"configured":true}],"limits":{"firesScheduled":true,"repeats":true},
               "hermes":{"address":"http://hermes:8642","agents":[{"name":"default","title":"hermes-4","status":"connected","hasKey":true},
               {"name":"work","status":"key_rejected","hasKey":true}],"canConfigure":false}}""")
        assertTrue(state.limits!!.repeats)
        assertEquals(listOf("default", "work"), state.hermes!!.agents.map { it.name })
        assertEquals("key_rejected", state.hermes!!.agents[1].status)
        assertNull(state.hermes!!.agents[1].title)
        // A host from before 31 says neither.
        val older = WireJson.decodeFromString(HostState.serializer(), """{"scopes":[],"limits":{"firesScheduled":true}}""")
        assertFalse(older.limits!!.repeats)
        assertNull(older.hermes)
    }

    // The wire's names for repeats.create and its answer, as ProtocolMethods.Hermes.cs has them.
    @Test fun repeatsGoAsTheServerReadsThem() {
        val params = WireJson.encodeToJsonElement(RepeatCreateParams.serializer(), RepeatCreateParams("op", "hermes:default", "Morning brief", 0b011_1110, 420)).jsonObject
        assertEquals(setOf("clientOpId", "chatId", "text", "days", "minute"), params.keys)
        assertEquals(62, params["days"]!!.jsonPrimitive.content.toInt())
        val answer = WireJson.decodeFromString(RepeatAnswer.serializer(), """{"status":"refused","message":"Repeats are for Hermes conversations only."}""")
        assertEquals("refused", answer.status)
        assertEquals("Repeats are for Hermes conversations only.", answer.message)
    }

    // A repeat: row as the server writes it, with .NET's default options (PascalCase, nulls written out).
    @Test fun repeatRowsAreReadAsTheServerWritesThem() {
        val profile = SharedKeys.profileOf("local")!!
        fun row(json: String): JsonElement = Json.parseToJsonElement(json)
        val mine = row("""{"Id":"r1","ChatId":"hermes:default","Text":"Morning brief","Days":62,"Minute":420,"CreatedAt":"2026-11-14T08:00:00-05:00",
            "NextDue":"2026-11-16T07:00:00-05:00","LastAt":null,"LastOutcome":null}""")
        val evening = row("""{"Id":"r2","ChatId":"hermes:default","Text":"Evening wrap-up\nwith details","Days":127,"Minute":1230,"CreatedAt":"2026-11-14T08:00:00-05:00",
            "NextDue":"2026-11-14T20:30:00-05:00","LastAt":"2026-11-13T20:30:00-05:00","LastOutcome":"sent"}""")
        val view = SharedView(mapOf(
            SharedKeys.Repeat.keyOf(profile, "r1") to mine,
            SharedKeys.Repeat.keyOf(profile, "r2") to evening,
            // Another profile's row, or one filed under another id, is not this one's.
            SharedKeys.Repeat.keyOf("OTHER", "r3") to mine,
            SharedKeys.Repeat.keyOf(profile, "r9") to mine,
        ), profile, null)
        val repeats = view.repeats.map { it.second }.sortedBy { it.minute }
        assertEquals(listOf("r1", "r2"), repeats.map { it.id })
        val first = repeats[0]
        assertEquals("hermes:default", first.chatId)
        assertEquals(LocalTime.of(7, 0), first.time)
        assertEquals(Instant.parse("2026-11-16T12:00:00Z"), first.nextDue)
        assertNull(first.lastOutcome)
        assertEquals("sent", repeats[1].lastOutcome)
        assertEquals(LocalTime.of(20, 30), repeats[1].time)
        val clock = { t: LocalTime -> "%d:%02d".format(t.hour, t.minute) }
        assertEquals("Weekdays at 7:00 · Morning brief", first.summary(clock))
        assertEquals("Every day at 20:30 · Evening wrap-up", repeats[1].summary(clock))
    }

    @Test fun daysAreNamedAsTheServerNamesThem() {
        assertEquals("Every day", RepeatDays.text(RepeatDays.EVERY_DAY))
        assertEquals("Weekdays", RepeatDays.text(RepeatDays.WEEKDAYS))
        assertEquals("Weekends", RepeatDays.text(RepeatDays.WEEKENDS))
        // Bit 0 is Sunday, as .NET's DayOfWeek counts; listed Monday first.
        assertEquals(1, RepeatDays.bitOf(java.time.DayOfWeek.SUNDAY))
        assertEquals(2, RepeatDays.bitOf(java.time.DayOfWeek.MONDAY))
        assertEquals(64, RepeatDays.bitOf(java.time.DayOfWeek.SATURDAY))
        assertEquals("Mon, Wed, Sun", RepeatDays.text(0b000_1011, Locale.US))
        assertEquals(RepeatDays.EVERY_DAY, RepeatDays.week.sumOf { RepeatDays.bitOf(it) })
    }

    // Kept apart from every other conversation: never merged or suggested.
    @Test fun aHermesThreadIsNeverMerged() {
        assertFalse(MergeEdits.canMerge(chat))
        val person = ChatSummary(id = "messenger:1", title = "Hermes", participants = listOf(ChatParticipant("fb:1", "Hermes")))
        assertTrue(MergeEdits.canMerge(person))
        assertTrue(MergeSuggestions.candidates(listOf(person), listOf(person, chat), emptySet()).none { it.id == chat.id })
    }

    // A server that runs Hermes with no profile set up gives no Hermes thread, so the drawer offers no Hermes filter.
    @Test fun noHermesFilterWithoutAProfile() {
        val google = com.natvlabs.messagelink.model.Chat("google-direct:1", "Sample", emptyList(), listOf(com.natvlabs.messagelink.model.Member(Service.GoogleMessages, chatId = "google-direct:1")), messages = emptyList())
        val hermes = com.natvlabs.messagelink.model.Chat("hermes:default", "Hermes Agent", emptyList(), listOf(com.natvlabs.messagelink.model.Member(Service.Hermes, chatId = "hermes:default")), messages = emptyList())
        assertFalse(Service.Hermes in com.natvlabs.messagelink.model.servicesShown(listOf(google), null))
        assertTrue(Service.Hermes in com.natvlabs.messagelink.model.servicesShown(listOf(google, hermes), null))
        assertTrue(Service.Hermes in com.natvlabs.messagelink.model.servicesShown(emptyList(), Service.Hermes))
        assertEquals(Service.entries.size - 1, com.natvlabs.messagelink.model.servicesShown(emptyList(), null).size)
    }

    // A command Hermes holds for approval (protocol 32), as HermesBackend.Map writes it: a card with the command, only on Hermes's own incoming message of
    // type "approval"; the answer's record as ProtocolMethods.Hermes.cs has it.
    @Test fun aHeldCommandIsACardWithItsAnswer() {
        val wire = WireJson.decodeFromString(ChatMessage.serializer(),
            """{"id":"hermes:default:0123456789abcdef","chatId":"hermes:default","senderId":"hermes:default:agent","senderName":"Hermes","timestamp":"2026-11-16T12:00:00+00:00",
               "sortKey":"1","text":"Hermes needs your approval to run a command.","type":"approval","isOutgoing":false,"isDeleted":false,"isHidden":false,"attachments":[],"reactions":[],
               "delivery":{"readBy":{}},"approval":{"command":"rm -rf /tmp/x","description":"recursive delete","state":"pending","expires":"2026-11-16T12:05:00+00:00","advised":true}}""")
        val approval = wire.approval!!
        assertEquals("rm -rf /tmp/x", approval.command)
        assertTrue(approval.pending && approval.advised)
        assertEquals(Instant.parse("2026-11-16T12:05:00Z"), approval.expires)
        val shown = messageOf(wire, chat)!!
        assertEquals(approval, shown.approval)
        assertFalse(shown.line); assertFalse(shown.outgoing)
        assertTrue(com.natvlabs.messagelink.ui.conversation.Approvals.answerable(approval, Instant.parse("2026-11-16T12:04:59Z")))
        assertFalse(com.natvlabs.messagelink.ui.conversation.Approvals.answerable(approval, Instant.parse("2026-11-16T12:05:00Z")))
        assertFalse(com.natvlabs.messagelink.ui.conversation.Approvals.answerable(approval.copy(state = ApprovalState.Approved), Instant.parse("2026-11-16T12:00:00Z")))
        assertTrue(com.natvlabs.messagelink.ui.conversation.Approvals.answerable(approval.copy(state = ApprovalState.Unknown), Instant.parse("2026-11-16T12:00:00Z")))
        // A command cut short is answered only with Deny; one with no deadline waits until the server says otherwise.
        assertFalse(approval.cut)
        assertFalse(com.natvlabs.messagelink.ui.conversation.Approvals.approvable(approval.copy(cut = true), Instant.parse("2026-11-16T12:00:00Z")))
        assertTrue(com.natvlabs.messagelink.ui.conversation.Approvals.answerable(approval.copy(cut = true), Instant.parse("2026-11-16T12:00:00Z")))
        assertTrue(com.natvlabs.messagelink.ui.conversation.Approvals.answerable(approval.copy(expires = null), Instant.parse("2030-01-01T00:00:00Z")))
        assertTrue(WireJson.decodeFromString(com.natvlabs.messagelink.protocol.AgentApproval.serializer(), """{"command":"x","state":"pending","cut":true}""").cut)
        assertEquals("Hermes wants to run a command", com.natvlabs.messagelink.ui.conversation.Approvals.title("Hermes"))
        assertEquals("Reason: recursive delete", com.natvlabs.messagelink.ui.conversation.Approvals.reason(approval))
        assertEquals("Denied. Hermes didn't run it.", com.natvlabs.messagelink.ui.conversation.Approvals.status(approval.copy(state = ApprovalState.Denied)))
        assertNull(com.natvlabs.messagelink.ui.conversation.Approvals.outcome(ApprovalState.Approved))
        assertEquals("Hermes was no longer waiting for an answer.", com.natvlabs.messagelink.ui.conversation.Approvals.outcome(ApprovalState.Closed))
        // Elsewhere, or on an ordinary message, it is no card.
        assertNull(messageOf(wire.copy(type = null), chat)!!.approval)
        assertNull(messageOf(wire.copy(chatId = "messenger:1", id = "m"), null)!!.approval)
        // The computed flag is never written.
        assertFalse(WireJson.encodeToString(com.natvlabs.messagelink.protocol.AgentApproval.serializer(), approval).contains("pending\":"))
        val params = WireJson.encodeToString(com.natvlabs.messagelink.protocol.HermesApprovalParams.serializer(),
            com.natvlabs.messagelink.protocol.HermesApprovalParams("op-1", "hermes:default", "hermes:default:0123456789abcdef", true))
        assertEquals("""{"clientOpId":"op-1","chatId":"hermes:default","messageId":"hermes:default:0123456789abcdef","approve":true}""", params)
        assertEquals(ApprovalState.Denied, WireJson.decodeFromString(com.natvlabs.messagelink.protocol.HermesApprovalAnswer.serializer(), """{"state":"denied"}""").state)
        assertEquals("accounts.hermes.answerApproval", com.natvlabs.messagelink.protocol.Methods.HermesAnswerApproval)
    }
}
