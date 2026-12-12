package com.natvlabs.messagelink.protocol

import kotlinx.serialization.KSerializer
import kotlinx.serialization.SerializationException
import kotlinx.serialization.descriptors.PrimitiveKind
import kotlinx.serialization.descriptors.PrimitiveSerialDescriptor
import kotlinx.serialization.descriptors.SerialDescriptor
import kotlinx.serialization.encoding.Decoder
import kotlinx.serialization.encoding.Encoder
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNamingStrategy
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.longOrNull
import kotlinx.serialization.json.put
import java.time.Instant
import java.time.OffsetDateTime
import java.time.ZoneOffset

// The protocol's wire, as src/MessageLink.Protocol speaks it (ProtocolJson.cs, Frames.cs): one JSON object per WebSocket text frame,
// its "t" naming the kind; camelCase names, enums as camelCase strings, null members left out, unknown members ignored.

/**
 * 25 adds the one ordered feed (history.feed) and the copy check (history.verify). It is also the floor: the phone has no way of
 * its own to judge a server's list or pages, so a server below 25 is not supported.
 * 27: the phone answers the server page's test push (push.testShown) and signs up when the `push` account signal says pushes changed. It
 * reads no account signal else, so 26's backup signal is passed over. 28 changed nothing a phone calls.
 * 29: Save contacts from your PC, phonebook.offer, take and done, and the `phoneContacts` signal (contacts/PhoneContacts.kt).
 * 30 changed nothing a phone calls. 31: Hermes threads, their state, New conversation, the typing status and the server's repeats.
 * 32: Hermes's approvals, a command Hermes holds drawn as a card (ChatMessage.approval) and answered with accounts.hermes.answerApproval.
 * 33 changed nothing a phone calls. 34: a sync answered from what the server holds alone (HistorySyncParams.heldOnly), with which the
 * phone keeps the list's newest conversations ahead of opening them (LiveInbox.keepAhead).
 * 35: the server files its record of a refused send under refused: rather than outbox:, so "outbox" means only sends on their way; the
 * inbox cache from an earlier run is renamed as it is read back (Replica.seed), and a server below 35, which still names them outbox:, is read under the
 * new name (Replica.apply).
 * 36: the server's hourly heartbeat push, asked for in push.register (heartbeat), by which the phone tells a server gone
 * quiet from one with nothing to say (push/ServerWatch.kt).
 * 37: Send later carries photos and files, uploaded as a send's are and named by scheduled.create (ScheduledCreateParams.files);
 * a row names them (ScheduledRow.files), each read by media.read under ScheduledFiles.idOf, and an edit says which it took back (ScheduledText.files).
 * 38: a scheduled row names its state and reason ("notSent", "late") where they were numbers (ScheduledRow.status); the server writes its saved rows again
 * with names once, and server, PC and phone update together.
 * 39: a create-only state.put write may carry if: neverHeld, which holds only where the server never kept the row; the phone sends none
 * (a PC moving its old preference files does), so nothing here changes.
 */
const val PROTOCOL = 39
/** The first protocol whose Send later carries photos and files: below it the composer keeps files for a send now. */
const val SCHEDULED_FILES = 37
/** The first protocol whose server sends the heartbeat a phone asks for: below it none comes, and a deadline would only raise false notices. */
const val HEARTBEAT = 36
/** The first protocol that answers a sync from what the server holds alone: a server below it would read the service for one it has not filled. */
const val HELD_SYNC = 34
/** The first protocol that answers an older page from what the server holds alone (history.older heldOnly): a server below it reads on from the service. */
const val HELD_HISTORY = 33
/** The first protocol that answers Hermes's approvals. */
const val HERMES_APPROVALS = 32
/** The first protocol with contacts saved through the phone (phonebook.*). */
const val PHONE_CONTACTS = 29
/** The first protocol whose server keeps every conversation whole (history.sync, history.older, history.changes and the history event). */
const val WHOLE_HISTORY = 24
const val FEED = 25
const val MIN_PROTOCOL = 25

/** What the client calls itself in its hello, so the server's logs can tell a phone from a PC. */
const val CLIENT = "android"

/**
 * The wire's JSON. A member a record gives a default may be missing, and reads as that default, as .NET reads a missing value; one the server
 * sends that this client does not know is skipped, and an enum word it does not know reads as the member's default rather than failing the frame.
 * Value members are always written, since the server reads a missing one as its default and that can change what is asked.
 */
val WireJson = Json {
    ignoreUnknownKeys = true
    explicitNulls = false
    encodeDefaults = true
    coerceInputValues = true
}

/**
 * The JSON of a shared row's value. Rows are written by the PC with .NET's default options (PrivateState.cs), not the wire's: PascalCase names and
 * nulls written out. The same records read both: names are matched with their first letter in capitals.
 */
@OptIn(kotlinx.serialization.ExperimentalSerializationApi::class)
val RowJson = Json {
    ignoreUnknownKeys = true
    explicitNulls = false
    encodeDefaults = true
    coerceInputValues = true
    namingStrategy = object : JsonNamingStrategy {
        override fun serialNameForJson(descriptor: SerialDescriptor, elementIndex: Int, serialName: String) =
            serialName.replaceFirstChar { it.uppercaseChar() }
    }
}

/** ISO-8601 with an offset, as .NET writes a DateTimeOffset ("2026-10-16T07:07:57.418+00:00", up to seven decimals). */
object InstantSerializer : KSerializer<Instant> {
    override val descriptor = PrimitiveSerialDescriptor("Instant", PrimitiveKind.STRING)
    override fun deserialize(decoder: Decoder): Instant = try {
        OffsetDateTime.parse(decoder.decodeString()).toInstant()
    } catch (e: java.time.format.DateTimeParseException) {
        throw SerializationException("Not a date: ${e.message}")
    }
    override fun serialize(encoder: Encoder, value: Instant) = encoder.encodeString(OffsetDateTime.ofInstant(value, ZoneOffset.UTC).toString())
}

/** An error the server answered with (ProtocolError.cs). [code] is one of the fixed words; [message] is the server's sentence and is never logged. */
@kotlinx.serialization.Serializable
data class ProtocolError(
    val code: String = "",
    val message: String = "",
    val transient: Boolean = false,
    val done: Boolean = false,
    val outcomeUnknown: Boolean = false,
) {
    /**
     * Whether this answer leaves a change's fate open, as the PC reads it (ProtocolClient.Outcome): said so, an internal failure, or a code this build does
     * not know (a newer server). Never when the server says it was done.
     */
    val uncertain: Boolean get() = !done && (outcomeUnknown || code == ErrorCodes.OutcomeUnknown || code == ErrorCodes.Internal || code !in ErrorCodes.Known)
}

object ErrorCodes {
    const val AccountFailed = "account_failed"
    const val Forbidden = "forbidden"
    const val NotSupported = "not_supported"
    const val OutcomeUnknown = "outcome_unknown"
    const val FirstMessageRequired = "first_message_required"
    const val ProtocolUnsupported = "protocol_unsupported"
    const val Unavailable = "unavailable"
    const val NotReady = "not_ready"
    const val Internal = "internal"
    const val InvalidRequest = "invalid_request"

    // Every code the PC knows (ProtocolErrors.IsKnown: its BackendFailure names and its own words); any other says nothing certain about a change.
    val Known = setOf("unavailable", "authentication_required", "forbidden", "unsupported", "rate_limited", "invalid_response", "server_error", "not_ready",
        "send_failed", OutcomeUnknown, FirstMessageRequired, NotSupported, "cancelled", AccountFailed, InvalidRequest, "unknown_method", ProtocolUnsupported, Internal)
}

/** The server refused a call. Whether the thing was done is the server's to say ([ProtocolError.outcomeUnknown], [ProtocolError.done]). */
class ServerRefused(val error: ProtocolError) : Exception("The server refused: ${error.code}")

/** The connection ended before the call's answer. For a change, whether it was made is unknown: it is asked about, never made again. */
open class ConnectionLost(message: String = "The connection to the server was lost.", cause: Throwable? = null) : java.io.IOException(message, cause)

/** The request was never handed to the connection (it had ended): nothing reached the server, so a change can be sent on the next one. */
class NotSent : ConnectionLost("The request could not be handed to the connection.")

/** One frame from the server. */
sealed interface Incoming {
    data class Hello(val protocol: Int, val app: String, val server: String?, val error: ProtocolError?) : Incoming
    data class Response(val id: String, val result: JsonElement?, val error: ProtocolError?) : Incoming
    /** [kind] is one of [EventKinds]; [seq] 0 is outside the host's sequence (typing, progress). */
    data class Event(val seq: Long, val epoch: String, val kind: String, val payload: JsonElement?) : Incoming
}

object EventKinds {
    const val Realtime = "realtime"
    const val Resync = "resync"
    const val State = "state"
    const val Account = "account"
    const val Progress = "progress"
    const val Typing = "typing"
    const val CaughtUp = "caughtUp"
    const val Shared = "shared"
    /** A change to the server's whole copy of one conversation ([HistoryChange]), just after the realtime event that caused it (protocol 24). */
    const val History = "history"
    /** A conversation's list row as the server keeps it now (HistoryRowChange, protocol 25): its last message from the server's copy. */
    const val Row = "row"
}

/**
 * What this phone runs, said in the hello for the server page's list of devices only ("Android 17", "Samsung SM-S948U"). Filled by the application at start;
 * the protocol code itself stays free of Android classes so its checks run on a plain JVM.
 */
object ClientDevice {
    @Volatile var os: String? = null
    @Volatile var osVersion: String? = null
    @Volatile var model: String? = null
}

object Frames {
    fun hello(app: String, protocol: Int = PROTOCOL, minProtocol: Int = MIN_PROTOCOL): String = buildJsonObject {
        put("t", "hello")
        put("protocol", protocol)
        put("minProtocol", minProtocol)
        put("app", app)
        put("client", CLIENT)
        ClientDevice.os?.let { put("os", it) }
        ClientDevice.osVersion?.let { put("osVersion", it) }
        ClientDevice.model?.let { put("model", it) }
    }.toString()

    fun request(id: String, method: String, params: JsonObject?): String = buildJsonObject {
        put("t", "req")
        put("id", id)
        put("method", method)
        if (params != null) put("params", params)
    }.toString()

    fun cancel(id: String): String = buildJsonObject {
        put("t", "cancel")
        put("id", id)
    }.toString()

    /** One frame, or null for one this client cannot read (a kind it does not know, or a frame without what its kind needs). */
    fun parse(text: String): Incoming? {
        val frame = try { WireJson.parseToJsonElement(text).jsonObject } catch (e: Exception) { return null }
        fun string(name: String) = (frame[name] as? JsonPrimitive)?.contentOrNull
        fun error(name: String) = frame[name]?.takeIf { it !is JsonNull }?.let {
            try { WireJson.decodeFromJsonElement<ProtocolError>(it) } catch (e: SerializationException) { ProtocolError(ErrorCodes.Internal) }
        }
        return when (string("t")) {
            "hello" -> Incoming.Hello((frame["protocol"] as? JsonPrimitive)?.intOrNull ?: 0, string("app") ?: "", string("server"), error("error"))
            "res" -> {
                val id = string("id") ?: return null
                val result = frame["result"]
                val error = error("error")
                if ((result == null) == (error == null)) return null
                Incoming.Response(id, result, error)
            }
            "event" -> {
                val seq = (frame["seq"] as? JsonPrimitive)?.longOrNull ?: return null
                Incoming.Event(seq, string("epoch") ?: return null, string("kind") ?: return null, frame["payload"]?.takeIf { it !is JsonNull })
            }
            else -> null
        }
    }
}

/** A JSON object of a record's members, for a request's params. */
inline fun <reified T> paramsOf(value: T): JsonObject = WireJson.encodeToJsonElement(kotlinx.serialization.serializer<T>(), value).jsonObject

/** The string a hello's error or a refusal carries, for a code word an account_failed error uses (the join words). */
fun ProtocolError.word(): String? = if (code == ErrorCodes.AccountFailed) message else null

internal fun JsonElement.stringOrNull(): String? = (this as? JsonPrimitive)?.contentOrNull

internal fun JsonObject.long(name: String): Long? = this[name]?.jsonPrimitive?.longOrNull
