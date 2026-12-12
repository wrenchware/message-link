package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.live.LiveInbox.Companion.ANSWER_UNKNOWN
import com.natvlabs.messagelink.live.LiveInbox.Companion.ARCHIVE_UNKNOWN
import com.natvlabs.messagelink.live.LiveInbox.Companion.COULD_NOT_ANSWER
import com.natvlabs.messagelink.live.LiveInbox.Companion.COULD_NOT_ARCHIVE
import com.natvlabs.messagelink.live.LiveInbox.Companion.COULD_NOT_CHANGE_SPAM
import com.natvlabs.messagelink.live.LiveInbox.Companion.COULD_NOT_CREATE_GROUP
import com.natvlabs.messagelink.live.LiveInbox.Companion.COULD_NOT_DELETE
import com.natvlabs.messagelink.live.LiveInbox.Companion.COULD_NOT_DELETE_CHAT
import com.natvlabs.messagelink.live.LiveInbox.Companion.COULD_NOT_EDIT
import com.natvlabs.messagelink.live.LiveInbox.Companion.COULD_NOT_REACT
import com.natvlabs.messagelink.live.LiveInbox.Companion.COULD_NOT_START
import com.natvlabs.messagelink.live.LiveInbox.Companion.COULD_NOT_START_OVER
import com.natvlabs.messagelink.live.LiveInbox.Companion.DELETE_CHAT_UNKNOWN
import com.natvlabs.messagelink.live.LiveInbox.Companion.DELETE_UNKNOWN
import com.natvlabs.messagelink.live.LiveInbox.Companion.EDIT_UNKNOWN
import com.natvlabs.messagelink.live.LiveInbox.Companion.FIRST_MESSAGE_UNKNOWN
import com.natvlabs.messagelink.live.LiveInbox.Companion.GROUP_UNKNOWN
import com.natvlabs.messagelink.live.LiveInbox.Companion.REPEAT_CANCEL_UNKNOWN
import com.natvlabs.messagelink.live.LiveInbox.Companion.REPEAT_CREATE_UNKNOWN
import com.natvlabs.messagelink.live.LiveInbox.Companion.REPEAT_NOT_CANCELLED
import com.natvlabs.messagelink.live.LiveInbox.Companion.REPEAT_NOT_MADE
import com.natvlabs.messagelink.live.LiveInbox.Companion.SPAM_UNKNOWN
import com.natvlabs.messagelink.live.LiveInbox.Companion.START_OVER_UNKNOWN
import com.natvlabs.messagelink.live.LiveInbox.Companion.START_UNKNOWN
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.MessageActionOptions
import com.natvlabs.messagelink.protocol.MessageIdParams
import com.natvlabs.messagelink.protocol.Methods
import com.natvlabs.messagelink.protocol.OutcomeUnknown
import com.natvlabs.messagelink.protocol.paramsOf
import com.natvlabs.messagelink.protocol.ProtocolError
import com.natvlabs.messagelink.protocol.ProtocolSession
import com.natvlabs.messagelink.protocol.ServerRefused
import kotlinx.coroutines.CancellationException
import kotlinx.serialization.DeserializationStrategy
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.JsonObject

/** The server's side of a conversation or message action (the inbox's session; a scripted server in the checks). */
internal interface ActionPort {
    /** One change under its operation. */
    suspend fun <T> change(operationId: String, method: String, params: JsonObject, answer: DeserializationStrategy<T>): T
    /** A read that changes nothing. */
    suspend fun <T> read(method: String, params: JsonObject, answer: DeserializationStrategy<T>): T
}

/** Where a conversation's Archive is kept: nowhere (not offered), on its service, or on the person's devices alone (a merge's row, Instagram's). */
enum class ArchivePlace { None, OnService, KeptHere }

/** What a conversation offers of the changes [ConversationActions] runs, as the PC's ConversationOffers. */
data class ConversationOffers(val archive: ArchivePlace, val delete: Boolean, val block: Boolean, val notSpam: Boolean) {
    val canArchive get() = archive != ArchivePlace.None

    companion object {
        val None = ConversationOffers(ArchivePlace.None, delete = false, block = false, notSpam = false)
    }
}

/** What became of one action, and the words a person is told of it. */
internal sealed interface ActionOutcome<out T> {
    /** What a person is told; null for one made. */
    val words: String?

    /** Made. [answer] is null where the server said done with no answer (only what followed failed), or its answer came and could not be read. */
    data class Done<T>(val answer: T?) : ActionOutcome<T> {
        override val words: String? get() = null
    }
    /** Certainly not made: [error] is the server's refusal, null for a failure of the phone's own. */
    data class Refused(val error: ProtocolError?, override val words: String) : ActionOutcome<Nothing>
    /** It may have been made. Never asked again: whatever shows it (the list, the conversation) says what came of it. */
    data class Unknown(override val words: String) : ActionOutcome<Nothing>
}

/** One kind of action: its name in the diary and its words. */
internal class Action(
    val kind: String,
    /** Said when the service refuses without words of its own, and when the phone's own part fails. */
    val refused: String,
    /** Said when the outcome is unknown. */
    val unknown: String,
    /** The server's words, where it gave some ("Messenger didn't confirm the move"), are said over [unknown]. */
    val serverSaysUnknown: Boolean = true,
    /** A failure of the phone's own may come after the change left (a first message, a group, a reaction): unknown, not refused. */
    val failureUnknown: Boolean = false,
)

/** A change drawn before the server answers: put back when it is refused or cut short, and when its outcome is unknown unless [heldWhileUnknown]. */
internal class ShownAhead(val show: () -> Unit, val putBack: () -> Unit, val heldWhileUnknown: Boolean = false)

/**
 * The changes a person makes to a conversation or a message from the phone: archive, delete, spam, edit, delete a message, react, New chat's starts,
 * and Hermes's. What each conversation offers is the table of cases in tests/MessageLink.ContractTests/Fixtures/conversation-offers-cases.json, which
 * the PC's ConversationActions.Offers (ConversationActionsChecks) and [offers] (ConversationActionsTest) are both held to; what a message offers is the
 * server's answer ([messageOffers]). Each change is asked once,
 * under an operation of its own, and never again by itself; done, refused, unknown and cut short come back as one [ActionOutcome] with its words, and a
 * change shown ahead is put back. Pin, mute, unread and Remind me later are [ConversationPreferences]'. LiveInbox says the words and draws the result.
 */
internal class ConversationActions(private val port: ActionPort, private val log: (String) -> Unit) {

    /** What the message menu was last told a message offers, by its real id: a reaction picked from that menu needs no second read before it shows. */
    private val offered = java.util.concurrent.ConcurrentHashMap<String, MessageActionOptions>()

    /**
     * What [messageId] in [chatId] offers (messages.actionOptions): reply, and which reactions can be added or taken away; null when the server can't be
     * asked now. A Hermes thread takes no reply, reaction, edit or delete (the server refuses each by name): nothing is offered, and nothing asked.
     */
    suspend fun messageOffers(chatId: String, messageId: String): MessageActionOptions? {
        if (isHermes(chatId)) return MessageActionOptions()
        return askOffers(chatId, messageId)?.also { offered[messageId] = it }
    }

    /** What a reaction on [messageId] may do: what the menu was last told, taken once, or asked again. Only what it names is offered: unknown is unavailable. */
    suspend fun reactionOffers(chatId: String, messageId: String): MessageActionOptions? =
        offered.remove(messageId) ?: if (isHermes(chatId)) MessageActionOptions() else askOffers(chatId, messageId)

    private suspend fun askOffers(chatId: String, messageId: String): MessageActionOptions? = try {
        port.read(Methods.MessagesActionOptions, paramsOf(MessageIdParams(chatId, messageId)), MessageActionOptions.serializer())
    } catch (e: CancellationException) {
        throw e
    } catch (e: Exception) {
        null
    }

    /** Asks [method] once under a new operation, with [params] made for it, and says what became of it; [shown] is drawn first, and put back if it must be. */
    suspend fun <T> run(
        action: Action, method: String, params: (operationId: String) -> JsonObject, answer: DeserializationStrategy<T>, shown: ShownAhead? = null,
    ): ActionOutcome<T> {
        val operation = ProtocolSession.newOperationId()
        shown?.show?.invoke()
        val outcome: ActionOutcome<T> = try {
            ActionOutcome.Done(port.change(operation, method, params(operation), answer))
        } catch (e: CancellationException) {
            log("live action kind=${action.kind} outcome=cancelled")
            shown?.putBack?.invoke()
            throw e
        } catch (e: ServerRefused) {
            // Marked done, whatever its code, it went through and must not be offered again (docs/protocol.md).
            if (e.error.done) ActionOutcome.Done(null) else ActionOutcome.Refused(e.error, e.error.message.ifBlank { action.refused })
        } catch (e: OutcomeUnknown) {
            val said = if (action.serverSaysUnknown) (e.cause as? ServerRefused)?.error?.message?.ifBlank { null } else null
            ActionOutcome.Unknown(said ?: action.unknown)
        } catch (e: SerializationException) {
            // The server answered and only its answer could not be read.
            ActionOutcome.Done(null)
        } catch (e: Exception) {
            if (action.failureUnknown) ActionOutcome.Unknown(action.unknown) else ActionOutcome.Refused(null, action.refused)
        }
        log("live action kind=${action.kind} " + when (outcome) {
            is ActionOutcome.Done -> "outcome=done answer=${outcome.answer != null}"
            is ActionOutcome.Refused -> "outcome=refused code=${outcome.error?.code?.takeIf { c -> c.all { it in 'a'..'z' || it == '_' } } ?: "none"}"
            is ActionOutcome.Unknown -> "outcome=unknown"
        })
        if (outcome is ActionOutcome.Refused || (outcome is ActionOutcome.Unknown && shown?.heldWhileUnknown != true)) shown?.putBack?.invoke()
        return outcome
    }

    companion object {
        /**
         * What [chat] offers. Hermes and an id no service owns get none. A merge and Instagram (whose helper changes nothing about a conversation) are
         * archived on the person's devices and offer nothing else. The other services archive and delete on the service; one person's Google Messages
         * conversation blocks its number; Google Messages and Google Voice take a conversation out of spam.
         */
        fun offers(chat: ChatSummary): ConversationOffers = offers(chat.id, chat.network, chat.type, chat.isSpam, chat.isCallHistory)

        /** The same, from the row's parts; for [id] alone where its row is not to hand, as a one-person conversation out of Spam. */
        fun offers(id: String, network: String = "", type: String = "single", spam: Boolean = false, callHistory: Boolean = false): ConversationOffers {
            if (isHermes(id) || network == Service.Hermes.title) return ConversationOffers.None
            if (id.startsWith(MERGED)) return KEPT_HERE
            val service = serviceOf(id) ?: return ConversationOffers.None
            if (service == Service.Hermes) return ConversationOffers.None
            if (service.archivesHere) return KEPT_HERE
            val google = service == Service.GoogleMessages
            return ConversationOffers(
                ArchivePlace.OnService, delete = true,
                block = google && !spam && type == "single" && !callHistory,
                notSpam = spam && (google || service == Service.GoogleVoice),
            )
        }

        private const val MERGED = "merged:"
        private val KEPT_HERE = ConversationOffers(ArchivePlace.KeptHere, delete = false, block = false, notSpam = false)

        val Archive = Action("archive", COULD_NOT_ARCHIVE, ARCHIVE_UNKNOWN)
        val DeleteChat = Action("chat_delete", COULD_NOT_DELETE_CHAT, DELETE_CHAT_UNKNOWN)
        val Spam = Action("spam", COULD_NOT_CHANGE_SPAM, SPAM_UNKNOWN)
        val Edit = Action("edit", COULD_NOT_EDIT, EDIT_UNKNOWN)
        val DeleteMessage = Action("delete", COULD_NOT_DELETE, DELETE_UNKNOWN)
        // A reaction lost on the way is said by the service's copy, not in words.
        val React = Action("react", COULD_NOT_REACT, "", serverSaysUnknown = false, failureUnknown = true)
        val StartDirect = Action("start_direct", COULD_NOT_START, START_UNKNOWN, serverSaysUnknown = false)
        val FirstMessage = Action("first_message", COULD_NOT_START, FIRST_MESSAGE_UNKNOWN, serverSaysUnknown = false, failureUnknown = true)
        val CreateGroup = Action("group", COULD_NOT_CREATE_GROUP, GROUP_UNKNOWN, serverSaysUnknown = false, failureUnknown = true)
        val HermesStartOver = Action("hermes_new_conversation", COULD_NOT_START_OVER, START_OVER_UNKNOWN, serverSaysUnknown = false)
        val HermesApproval = Action("hermes_approval", COULD_NOT_ANSWER, ANSWER_UNKNOWN, serverSaysUnknown = false)
        val RepeatCreate = Action("repeat_create", REPEAT_NOT_MADE, REPEAT_CREATE_UNKNOWN, serverSaysUnknown = false)
        val RepeatCancel = Action("repeat_cancel", REPEAT_NOT_CANCELLED, REPEAT_CANCEL_UNKNOWN, serverSaysUnknown = false)
    }
}
