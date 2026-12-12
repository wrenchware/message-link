package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.MessageDelivery
import com.natvlabs.messagelink.protocol.RowJson
import com.natvlabs.messagelink.protocol.SharedKeys
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.put
import java.security.MessageDigest
import java.time.Instant

/**
 * Saved messages (src/MessageLink.Presentation/Services/SavedMessages.cs), the phone's Star: one row a message, filed by the account's one-way scope
 * (HostIdentity.SavedScopes, as the PC's App.SavedMessageScopeAsync picks it) rather than by profile, under `saved:<sha(scope)>:<sha(["chat","message"])>`.
 * The row is the PC's Envelope(1, SavedMessage): the scope, a snapshot of the conversation and the message as the PC's Snapshot cuts them, the moment it was
 * saved, and the reminder's two times (none from here). Saving is create-only and unsaving deletes (SharedWriter.create, set to null).
 */
object SavedRows {
    /** The PC's words when a save or unsave cannot be made (MessageBubble.Actions). */
    const val FAILED = "Could not update Saved messages. Check that the original account is still signed in and try again."
    /** SavedMessages.Validate's, for a message taken back or hidden since. */
    const val GONE = "This message is no longer available to save."

    /** A saved message as a row holds it. [key] is the row's own, which Unstar deletes. */
    data class Saved(val key: String, val scope: String, val chat: ChatSummary, val message: ChatMessage, val savedAt: Instant, val remindAt: Instant?)

    fun prefix(scope: String) = SharedKeys.Saved.prefix + hash(scope) + ":"

    fun key(scope: String, chatId: String, messageId: String) = prefix(scope) + hash(dotnetJson(listOf(chatId, messageId)))

    /**
     * The scope a message of [chat] is saved under, or null when its account has none now (App.SavedMessageScopeAsync): a Messenger conversation that
     * names its own signed-in person must be that account's, so a row seen before an account switch is never filed under the next account.
     */
    fun scopeFor(chat: ChatSummary, scopes: Map<String, String>): String? {
        val scope = scopes[chat.accountId] ?: return null
        val self = chat.participants.firstOrNull { it.isSelf == true }
        if (chat.accountId == MESSENGER_ACCOUNT && self != null && scope != "messenger:" + hash(self.id)) return null
        return scope
    }

    /** Why [message] of [chat] cannot be saved (SavedMessages.Validate), or null when it can. */
    fun refusal(scope: String, chat: ChatSummary, message: ChatMessage): String? = when {
        scope.isBlank() || chat.accountId.isEmpty() || chat.id != message.chatId || chat.id.startsWith("merged:") || message.id.isEmpty() -> FAILED
        message.isDeleted || message.isHidden -> GONE
        else -> null
    }

    // Every property written, as the PC's own JSON writes it: the PC reads the lists without checking for null.
    private val SnapshotJson = Json(RowJson) { explicitNulls = true }

    /** The row, as SavedMessages.Snapshot makes it: the conversation without its preview, people, picture or merge, the message without reactions or receipts. */
    fun value(scope: String, chat: ChatSummary, message: ChatMessage, savedAt: Instant): JsonElement {
        val snapshotChat = chat.copy(preview = null, participants = emptyList(), avatarUrl = null, memberChatIds = emptyList(), defaultMemberChatId = null,
            mergedIntoChatId = null)
        val snapshotMessage = message.copy(reactions = emptyList(), delivery = MessageDelivery())
        return buildJsonObject {
            put("Version", 1)
            put("Value", buildJsonObject {
                put("Scope", scope)
                put("Chat", SnapshotJson.encodeToJsonElement(ChatSummary.serializer(), snapshotChat))
                put("Message", SnapshotJson.encodeToJsonElement(ChatMessage.serializer(), snapshotMessage))
                put("SavedAt", savedAt.toString())
                put("RemindAt", JsonNull)
                put("RemindedAt", JsonNull)
            })
        }
    }

    /**
     * The saved message [value] holds, read as the PC's store of its scope reads one (SavedMessages.Parse, SavedMessagesDialog): version 1, a scope that is
     * the current one of the conversation's account, the message of that conversation, and filed under the key its own ids give it. Null otherwise.
     */
    fun read(key: String, value: JsonElement, scopes: Map<String, String>): Saved? = parse(key, value)?.takeIf { current(it, scopes) }

    // The row read whole, judged by its own scope: what does not depend on the accounts signed in now.
    private fun parse(key: String, value: JsonElement): Saved? {
        if (!SharedKeys.Saved.holds(key)) return null
        val row = value as? JsonObject ?: return null
        if ((row["Version"] as? JsonPrimitive)?.intOrNull != 1) return null
        val saved = row["Value"] as? JsonObject ?: return null
        val scope = (saved["Scope"] as? JsonPrimitive)?.contentOrNull ?: return null
        val chat = saved["Chat"]?.let { runCatching { RowJson.decodeFromJsonElement(ChatSummary.serializer(), it) }.getOrNull() } ?: return null
        val message = saved["Message"]?.let { runCatching { RowJson.decodeFromJsonElement(ChatMessage.serializer(), it) }.getOrNull() } ?: return null
        val savedAt = timeOf(saved["SavedAt"]) ?: return null
        if (chat.id != message.chatId || key != key(scope, chat.id, message.id)) return null
        return Saved(key, scope, chat, message, savedAt, timeOf(saved["RemindAt"]))
    }

    private fun current(saved: Saved, scopes: Map<String, String>) = saved.scope.isNotBlank() && scopes[saved.chat.accountId] == saved.scope

    /**
     * Reads the saved rows as they change: a row read once is not decoded again while its value is the same (the list is published on every event, and a
     * row is replaced, never changed in place). Used on one thread.
     */
    class Reader {
        private val parsed = HashMap<String, Pair<JsonElement, Saved?>>()

        /** The saved messages among [rows], newest saved first (SavedMessages.ListAsync), of the accounts [scopes] names. */
        fun list(rows: Map<String, JsonElement>, scopes: Map<String, String>): List<Saved> {
            val keys = rows.keys.filter { SharedKeys.Saved.holds(it) }
            parsed.keys.retainAll(keys.toSet())
            if (scopes.isEmpty()) return emptyList()
            return keys.mapNotNull { key ->
                val value = rows.getValue(key)
                val held = parsed[key]?.takeIf { it.first === value }
                (held?.second ?: if (held != null) null else parse(key, value).also { parsed[key] = value to it })?.takeIf { current(it, scopes) }
            }.sortedWith(compareByDescending<Saved> { it.savedAt }.thenBy { it.message.id })
        }
    }

    private fun timeOf(element: JsonElement?): Instant? =
        (element as? JsonPrimitive)?.contentOrNull?.let { runCatching { java.time.OffsetDateTime.parse(it).toInstant() }.getOrNull() }

    /** NotificationIdentity.Hash: SHA-256 of the UTF-8 bytes, in upper-case hex. */
    fun hash(text: String): String =
        com.natvlabs.messagelink.protocol.Hex.upper(MessageDigest.getInstance("SHA-256").digest(text.toByteArray(Charsets.UTF_8)))

    /**
     * An array of strings as .NET's JsonSerializer writes it with its default encoder (measured): a quote as an escape of
     * U+0022, a backslash doubled, the HTML-sensitive `<>&'+` and the backtick, DEL and everything past ASCII as upper-case
     * \uXXXX (a pair for a character past the first plane, U+FFFD for a lone half), and control characters as \b \t \n \f
     * \r or \u00XX. The key's digest is of exactly these bytes.
     */
    fun dotnetJson(strings: List<String>): String = buildString {
        append('[')
        strings.forEachIndexed { index, text ->
            if (index > 0) append(',')
            append('"')
            var i = 0
            while (i < text.length) {
                val c = text[i]
                when {
                    c == '\\' -> append("\\\\")
                    c == '\b' -> append("\\b")
                    c == '\t' -> append("\\t")
                    c == '\n' -> append("\\n")
                    c == '\u000C' -> append("\\f")
                    c == '\r' -> append("\\r")
                    c.isHighSurrogate() && i + 1 < text.length && text[i + 1].isLowSurrogate() -> {
                        escape(c); escape(text[i + 1]); i++
                    }
                    c.isSurrogate() -> escape(0xFFFD.toChar())
                    c.code < 0x20 || c.code >= 0x7F || c in "\"<>&'+`" -> escape(c)
                    else -> append(c)
                }
                i++
            }
            append('"')
        }
        append(']')
    }

    private fun StringBuilder.escape(c: Char) = append("\\u").append("%04X".format(c.code))

    private const val MESSENGER_ACCOUNT = "messenger:me"
}
