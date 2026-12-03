package com.wrenchware.messages.live

import com.wrenchware.messages.model.Face
import com.wrenchware.messages.model.Picture
import com.wrenchware.messages.protocol.ChatSummary
import com.wrenchware.messages.protocol.MessageAttachment
import com.wrenchware.messages.protocol.SharedKeys
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import java.util.Base64

/**
 * The photos people choose for a conversation or a person, shared with the PC (src/MessageLink.Presentation/Services/LocalAvatarRows.cs,
 * AvatarOverrideIdentity.cs): one row an id, `avatar-v2:<H(profile, id)>`, holding `{"Bytes": <the picture, Base64>}` or `{"Bytes": null}`, the choice to
 * show the service's picture again (the PC's Remove custom photo). A person's photo follows them into each of their one-to-one conversations; a group and a
 * merged conversation have their own, under the conversation.
 */
object AvatarRows {
    const val CATEGORY = "avatar-v2"
    /** The longest side of a photo chosen here, as the PC keeps one (LocalAvatarStore). */
    const val SIDE = 256
    /** The PC's words when a photo cannot be kept (MainWindow.ChatSettings). */
    const val FAILED = "Could not save this photo. Try a smaller image or check the connection."
    // A face drawn from a row says so in its source, which also carries what changes with the picture, so a new one is drawn again.
    private const val SOURCE = "avatar-row:"

    /** The id [chat]'s own photo is filed under (AvatarOverrideIdentity.ForChat): its one person's, or the conversation's for a group or a merge. */
    fun idOf(chat: ChatSummary): String {
        val others = chat.participants.filter { it.isSelf != true && it.id.isNotBlank() }
        return if (chat.type != "group" && chat.memberChatIds.isEmpty() && others.size == 1) personId(chat.network, others[0].id) else conversationId(chat.id)
    }

    fun personId(network: String, personId: String) = "contact:" + network.lowercase() + ":" + personId
    fun conversationId(chatId: String) = "chat:$chatId"

    fun key(profile: String, id: String) = SharedKeys.keyOf(profile, CATEGORY, id)

    /** The row for [bytes], a picture already cut down; null bytes: the service's picture. */
    fun value(bytes: ByteArray?): JsonElement = buildJsonObject { put("Bytes", bytes?.let { JsonPrimitive(Base64.getEncoder().encodeToString(it)) } ?: JsonNull) }

    /** What a row says: no row, the service's picture, or a photo. */
    sealed interface Choice {
        data object Service : Choice
        data class Photo(val key: String, val source: String) : Choice
    }

    fun choiceOf(key: String, row: JsonElement?): Choice? {
        val bytes = (row as? JsonObject)?.get("Bytes") ?: return null
        val text = (bytes as? JsonPrimitive)?.takeIf { it.isString }?.content ?: return Choice.Service
        if (text.isEmpty()) return Choice.Service
        // The text's own hash, worked out once a string: a row that is not replaced keeps its string, so this costs nothing on every publish.
        return Choice.Photo(key, SOURCE + key + "#" + text.length + "." + Integer.toHexString(text.hashCode()))
    }

    /** The picture of [row]; null for none or one that is not Base64. */
    fun bytesOf(row: JsonElement?): ByteArray? {
        val text = ((row as? JsonObject)?.get("Bytes") as? JsonPrimitive)?.takeIf { it.isString }?.content?.takeIf { it.isNotEmpty() } ?: return null
        return runCatching { Base64.getDecoder().decode(text) }.getOrNull()
    }

    fun isRowSource(source: String) = source.startsWith(SOURCE)
    fun keyOfSource(source: String) = source.removePrefix(SOURCE).substringBefore('#')

    /** [photo] as a face, kept on the phone under [id]; [fallback] is drawn when it cannot be read. */
    fun faceOf(id: String, photo: Choice.Photo, fallback: Face?): Face =
        Face("avatar\n$id", photo.source, Picture(photo.source, MessageAttachment(type = "img")), fallback)
}
