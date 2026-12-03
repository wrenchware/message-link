package com.wrenchware.messages.live

import com.wrenchware.messages.protocol.ChatSummary
import com.wrenchware.messages.protocol.SharedKeys
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonPrimitive

/**
 * The names people give a conversation or a person, shared with the PC (src/MessageLink.Client/ReplicaRows.cs, ReplicaContactNames;
 * src/MessageLink.Protocol/SharedRows.cs, NameValue): one row an id, `name:<H(profile, id)>`, holding the name as a JSON string. The ids are the photos'
 * (AvatarRows): a person's name follows them into each of their one-to-one conversations and above what they write in a group; a group has its own.
 * No row is no name: the conversation shows what the service calls it.
 */
object NameRows {
    /** The longest name kept, as the PC keeps one (LocalContactNameStore.MaxNameLength). */
    const val MAX = 128

    fun key(profile: String, id: String) = SharedKeys.keyOf(profile, SharedKeys.ContactName, id)

    /** The row for [name], trimmed; null (no row) for a blank one, which gives the conversation back the service's name. */
    fun value(name: String?): JsonElement? = name?.trim()?.takeIf { it.isNotEmpty() }?.take(MAX)?.let(::JsonPrimitive)

    /** What a row says: a name of 1 to [MAX] characters, or none (the PC reads anything else as no name). */
    fun nameOf(row: JsonElement?): String? =
        (row as? JsonPrimitive)?.takeIf { it.isString }?.content?.takeIf { it.length in 1..MAX }

    /**
     * [chat] with the names given on any device, as the PC's LocalPreferenceChatReader.NameAsync: its title, and each person's name, so a message in a
     * group from someone named carries that name. The same object when nothing in it is named.
     */
    fun named(chat: ChatSummary, view: SharedView): ChatSummary {
        if (!view.hasNames) return chat
        var people: MutableList<com.wrenchware.messages.protocol.ChatParticipant>? = null
        chat.participants.forEachIndexed { i, person ->
            if (person.isSelf == true || person.id.isBlank()) return@forEachIndexed
            val local = view.name(AvatarRows.personId(chat.network, person.id)) ?: return@forEachIndexed
            val list = people ?: chat.participants.toMutableList().also { people = it }
            list[i] = person.copy(displayName = local)
        }
        val title = view.name(AvatarRows.idOf(chat))
        if (title == null && people == null) return chat
        return chat.copy(title = title ?: chat.title, participants = people ?: chat.participants)
    }
}
