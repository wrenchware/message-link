package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.OutcomeUnknown
import com.natvlabs.messagelink.protocol.ProtocolError
import com.natvlabs.messagelink.protocol.ServerRefused
import com.natvlabs.messagelink.protocol.WireJson
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.DeserializationStrategy
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test
import java.io.File

/**
 * The changes a person makes to a conversation or a message (ConversationActions), through its interface: what each conversation offers, held to the
 * table of cases (tests/MessageLink.ContractTests/Fixtures/conversation-offers-cases.json) the harness's ConversationActionsChecks holds the PC to, and
 * every action over a scripted server that answers, refuses, refuses marked done, loses its answer, cuts it short or answers what can't be read.
 */
class ConversationActionsTest {

    @Test
    fun theTableOfCasesGivesWhatThePcOffers() {
        // Gradle runs unit tests from the app module's folder.
        val file = Json.parseToJsonElement(File("../../tests/MessageLink.ContractTests/Fixtures/conversation-offers-cases.json").readText()).jsonObject
        val cases = file.getValue("cases").jsonArray.map { it.jsonObject }
        assertTrue("the table is there", cases.size >= 30)
        for (case in cases) {
            val name = case.getValue("name").jsonPrimitive.content
            val row = case.getValue("chat").jsonObject
            fun flag(key: String) = row[key]?.jsonPrimitive?.boolean ?: false
            val chat = ChatSummary(
                id = row.getValue("id").jsonPrimitive.content, network = row.getValue("network").jsonPrimitive.content,
                type = row["type"]?.jsonPrimitive?.content ?: "single", isSpam = flag("spam"), isArchived = flag("archived"), isCallHistory = flag("callHistory"),
            )
            val expect = case.getValue("expect").jsonObject
            val archive = when (val place = expect.getValue("archive").jsonPrimitive.content) {
                "onService" -> ArchivePlace.OnService
                "keptHere" -> ArchivePlace.KeptHere
                "none" -> ArchivePlace.None
                else -> error("\"$name\" names no archive place $place")
            }
            val wanted = ConversationOffers(archive, expect.getValue("delete").jsonPrimitive.boolean, expect.getValue("block").jsonPrimitive.boolean, expect.getValue("notSpam").jsonPrimitive.boolean)
            assertEquals(name, wanted, ConversationActions.offers(chat))
        }
    }

    @Test
    fun anIdAloneIsTakenAsOnePersonOutOfSpam() {
        // Where the list holds no row: archive and delete follow the service, and it is taken as a one-person conversation out of Spam.
        assertEquals(ConversationOffers(ArchivePlace.OnService, delete = true, block = true, notSpam = false), ConversationActions.offers("google-direct:a"))
        assertEquals(ConversationOffers(ArchivePlace.KeptHere, delete = false, block = false, notSpam = false), ConversationActions.offers("merged:a"))
        assertEquals(ConversationOffers.None, ConversationActions.offers("hermes:a"))
    }

    /** What the scripted server does with the one change it is asked. */
    private sealed interface Answer {
        data object Answers : Answer
        data class Refuses(val words: String, val done: Boolean = false) : Answer
        data class Loses(val serverWords: String?) : Answer
        data object CutShort : Answer
        data object Unreadable : Answer
        data object Breaks : Answer
    }

    private class Server(private val answer: Answer, private val events: MutableList<String> = mutableListOf()) : ActionPort {
        val asked = mutableListOf<Pair<String, JsonObject>>()
        val read = mutableListOf<JsonObject>()
        override suspend fun <T> read(method: String, params: JsonObject, answer: DeserializationStrategy<T>): T {
            read += params
            if (this.answer != Answer.Answers) throw IllegalStateException("not connected")
            return WireJson.decodeFromJsonElement(answer, Json.parseToJsonElement("""{"canReply":true,"addReactions":["👍"]}"""))
        }
        override suspend fun <T> change(operationId: String, method: String, params: JsonObject, answer: DeserializationStrategy<T>): T {
            asked += operationId to params
            events += "ask"
            return when (val a = this.answer) {
                Answer.Answers -> WireJson.decodeFromJsonElement(answer, JsonObject(mapOf("ok" to JsonPrimitive(true))))
                is Answer.Refuses -> throw ServerRefused(ProtocolError("refused_here", a.words, done = a.done))
                is Answer.Loses -> throw OutcomeUnknown(operationId, a.serverWords?.let { ServerRefused(ProtocolError("outcome_unknown", it, outcomeUnknown = true)) })
                Answer.CutShort -> throw CancellationException("closed")
                Answer.Unreadable -> throw SerializationException("unreadable")
                Answer.Breaks -> throw IllegalStateException("the phone's own failure")
            }
        }
    }

    /** Each action's words as a person reads them today: refused without the service's words, unknown, and whether either takes the server's. */
    private class Words(val action: Action, val refused: String, val unknown: String, val serverSaysUnknown: Boolean, val failureUnknown: Boolean)

    private val every = listOf(
        Words(ConversationActions.Archive, LiveInbox.COULD_NOT_ARCHIVE, LiveInbox.ARCHIVE_UNKNOWN, serverSaysUnknown = true, failureUnknown = false),
        Words(ConversationActions.DeleteChat, LiveInbox.COULD_NOT_DELETE_CHAT, LiveInbox.DELETE_CHAT_UNKNOWN, serverSaysUnknown = true, failureUnknown = false),
        Words(ConversationActions.Spam, LiveInbox.COULD_NOT_CHANGE_SPAM, LiveInbox.SPAM_UNKNOWN, serverSaysUnknown = true, failureUnknown = false),
        Words(ConversationActions.Edit, LiveInbox.COULD_NOT_EDIT, LiveInbox.EDIT_UNKNOWN, serverSaysUnknown = true, failureUnknown = false),
        Words(ConversationActions.DeleteMessage, LiveInbox.COULD_NOT_DELETE, LiveInbox.DELETE_UNKNOWN, serverSaysUnknown = true, failureUnknown = false),
        Words(ConversationActions.React, LiveInbox.COULD_NOT_REACT, "", serverSaysUnknown = false, failureUnknown = true),
        Words(ConversationActions.StartDirect, LiveInbox.COULD_NOT_START, LiveInbox.START_UNKNOWN, serverSaysUnknown = false, failureUnknown = false),
        Words(ConversationActions.FirstMessage, LiveInbox.COULD_NOT_START, LiveInbox.FIRST_MESSAGE_UNKNOWN, serverSaysUnknown = false, failureUnknown = true),
        Words(ConversationActions.CreateGroup, LiveInbox.COULD_NOT_CREATE_GROUP, LiveInbox.GROUP_UNKNOWN, serverSaysUnknown = false, failureUnknown = true),
        Words(ConversationActions.HermesStartOver, LiveInbox.COULD_NOT_START_OVER, LiveInbox.START_OVER_UNKNOWN, serverSaysUnknown = false, failureUnknown = false),
        Words(ConversationActions.HermesApproval, LiveInbox.COULD_NOT_ANSWER, LiveInbox.ANSWER_UNKNOWN, serverSaysUnknown = false, failureUnknown = false),
        Words(ConversationActions.RepeatCreate, LiveInbox.REPEAT_NOT_MADE, LiveInbox.REPEAT_CREATE_UNKNOWN, serverSaysUnknown = false, failureUnknown = false),
        Words(ConversationActions.RepeatCancel, LiveInbox.REPEAT_NOT_CANCELLED, LiveInbox.REPEAT_CANCEL_UNKNOWN, serverSaysUnknown = false, failureUnknown = false),
    )

    private fun run(words: Words, answer: Answer, shown: ShownAhead? = null, server: Server = Server(answer)): ActionOutcome<JsonElement> = runBlocking {
        val outcome = ConversationActions(server) {}.run(words.action, "synthetic.change", { operation -> JsonObject(mapOf("clientOpId" to JsonPrimitive(operation))) }, JsonElement.serializer(), shown)
        // Asked once, under an operation of its own, which goes in what is asked.
        assertEquals(words.action.kind, 1, server.asked.size)
        assertEquals(words.action.kind, server.asked[0].first, server.asked[0].second.getValue("clientOpId").jsonPrimitive.content)
        outcome
    }

    @Test
    fun everyActionComesToOneOutcomeWithItsWords() {
        val serverWords = "Messenger didn't confirm the move."
        for (words in every) {
            val kind = words.action.kind
            assertTrue(kind, run(words, Answer.Answers) is ActionOutcome.Done)
            assertEquals(kind, "The service said no.", run(words, Answer.Refuses("The service said no.")).words)
            assertEquals(kind, words.refused, run(words, Answer.Refuses("")).words)
            // Marked done, it went through: never said as refused, in any action (docs/protocol.md).
            assertEquals(kind, ActionOutcome.Done(null), run(words, Answer.Refuses("The phone didn't answer after it.", done = true)))
            assertEquals(kind, ActionOutcome.Unknown(if (words.serverSaysUnknown) serverWords else words.unknown), run(words, Answer.Loses(serverWords)))
            assertEquals(kind, ActionOutcome.Unknown(words.unknown), run(words, Answer.Loses(null)))
            // An answer that came and could not be read: it was made.
            assertEquals(kind, ActionOutcome.Done(null), run(words, Answer.Unreadable))
            assertEquals(kind, if (words.failureUnknown) ActionOutcome.Unknown(words.unknown) else ActionOutcome.Refused(null, words.refused), run(words, Answer.Breaks))
            try {
                run(words, Answer.CutShort)
                fail("$kind: a cut-short call is not an outcome")
            } catch (e: CancellationException) {
                // Thrown on, as every coroutine's is.
            }
        }
    }

    @Test
    fun aMessageOffersWhatTheServerSaysAndAReactionTakesThatAnswerOnce() = runBlocking {
        val server = Server(Answer.Answers)
        val actions = ConversationActions(server) {}
        // A Hermes thread offers nothing, and nothing is asked.
        assertEquals(com.natvlabs.messagelink.protocol.MessageActionOptions(), actions.messageOffers("hermes:agent:thread", "m1"))
        assertEquals(com.natvlabs.messagelink.protocol.MessageActionOptions(), actions.reactionOffers("hermes:agent:thread", "m1"))
        assertEquals(0, server.read.size)
        val menu = actions.messageOffers("messenger:conv", "m1")
        assertTrue(menu!!.canAdd("👍"))
        // A reaction picked from that menu needs no second read; the next one asks again.
        assertEquals(menu, actions.reactionOffers("messenger:conv", "m1"))
        assertEquals(1, server.read.size)
        assertEquals(menu, actions.reactionOffers("messenger:conv", "m1"))
        assertEquals(2, server.read.size)
        // A server that can't be asked now offers nothing: unknown is unavailable.
        assertEquals(null, ConversationActions(Server(Answer.Breaks)) {}.messageOffers("messenger:conv", "m1"))
    }

    @Test
    fun aChangeShownAheadIsPutBackUnlessItWasMadeOrMayHaveBeen() {
        val words = every.first { it.action == ConversationActions.DeleteMessage }
        fun trace(answer: Answer, held: Boolean = false): List<String> {
            val events = mutableListOf<String>()
            val shown = ShownAhead(show = { events += "show" }, putBack = { events += "back" }, heldWhileUnknown = held)
            try { run(words, answer, shown, Server(answer, events)) } catch (e: CancellationException) { events += "cut" }
            return events
        }
        // Drawn before it is asked.
        assertEquals(listOf("show", "ask"), trace(Answer.Answers))
        assertEquals(listOf("show", "ask"), trace(Answer.Refuses("", done = true)))
        assertEquals(listOf("show", "ask"), trace(Answer.Unreadable))
        assertEquals(listOf("show", "ask", "back"), trace(Answer.Refuses("No.")))
        assertEquals(listOf("show", "ask", "back"), trace(Answer.Breaks))
        assertEquals(listOf("show", "ask", "back"), trace(Answer.Loses(null)))
        assertEquals(listOf("show", "ask", "back", "cut"), trace(Answer.CutShort))
        // A reaction lost on the way stays drawn: the service's copy says whether it went.
        assertEquals(listOf("show", "ask"), trace(Answer.Loses(null), held = true))
        assertEquals(listOf("show", "ask", "back"), trace(Answer.Refuses("No."), held = true))
    }
}
