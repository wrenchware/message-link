package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Message

/** Sends drawn on the pressing thread until the inbox holds each row. Only the inbox's own list acknowledges them, never a list already drawn over. */
internal class DrawAhead(private val keptMillis: Long = 5_000L) {
    private data class Waiting(val listId: String, val messages: List<Message>, val at: Long)
    private val waiting = ArrayList<Waiting>()

    fun add(listId: String, messages: List<Message>, now: Long) { waiting += Waiting(listId, messages, now) }
    fun clear() { waiting.clear() }

    fun over(list: List<Chat>, now: Long): List<Chat> {
        val byId = list.associateBy { it.id }
        val rest = waiting.mapNotNull { send ->
            val chat = byId[send.listId] ?: return@mapNotNull null
            if (now - send.at >= keptMillis) return@mapNotNull null
            val held = chat.messages.mapTo(HashSet()) { it.id }
            send.copy(messages = send.messages.filter { it.id !in held }).takeIf { it.messages.isNotEmpty() }
        }
        waiting.clear(); waiting.addAll(rest)
        if (rest.isEmpty()) return list
        return list.map { chat ->
            val mine = rest.filter { it.listId == chat.id }.flatMap { it.messages }.distinctBy { it.id }
            if (mine.isEmpty()) chat else {
                val (scheduled, messages) = chat.messages.partition { it.scheduledFor != null }
                chat.copy(messages = messages + mine + scheduled, draft = null, draftReply = null)
            }
        }
    }
}
