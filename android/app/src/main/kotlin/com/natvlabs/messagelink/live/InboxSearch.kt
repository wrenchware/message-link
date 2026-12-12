package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.*
import com.natvlabs.messagelink.protocol.SearchHit
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive

data class MessageMatch(val chat: Chat, val message: Message, val source: SearchHit? = null) {
    val key get() = "${message.chatId ?: chat.id}\n${message.sourceId ?: message.id}"
}

object InboxSearch {
    suspend fun messages(chats: List<Chat>, query: String, view: InboxView, service: Service?, remote: List<SearchHit>): List<MessageMatch> {
        val matcher = SearchText.Matcher(query)
        val local = chats.filter { InboxViews.lists(it, view, searching = true) }.flatMap { chat ->
            currentCoroutineContext().ensureActive()
            chat.messages.filter {
                currentCoroutineContext().ensureActive()
                (!it.note || it.body is Body.Call) && it.scheduledFor == null && (service == null || it.service == service) &&
                    matcher.matches(listOf(SearchText.text(it.body)))
            }.map { MessageMatch(chat, it) }
        }
        // The phone's loaded copy wins even when deleted or edited so it no longer matches the server's saved copy.
        val held = chats.flatMap { chat -> chat.messages.map { (it.chatId ?: chat.id) to (it.sourceId ?: it.id) } }.toSet()
        val bySource = chats.flatMap { chat -> (chat.sourceChatIds + chat.members.mapNotNull { it.chatId } + chat.id).map { it to chat } }.toMap()
        val fromServer = remote.mapNotNull { hit ->
            currentCoroutineContext().ensureActive()
            val message = hit.message?.takeIf { !it.isDeleted && !it.isHidden } ?: return@mapNotNull null
            if ((hit.chat.id to message.id) in held) return@mapNotNull null
            val chat = bySource[hit.chat.id] ?: memberOf(hit.chat)?.let { member -> Chat(
                hit.chat.id, hit.chat.title, peopleOf(hit.chat), listOf(member), messages = emptyList(), archived = hit.chat.isArchived, spam = hit.chat.isSpam, group = hit.chat.isGroup,
                picture = groupPictureOf(hit.chat), offers = ConversationActions.offers(hit.chat),
            ) } ?: return@mapNotNull null
            if (!InboxViews.lists(chat, view, searching = true)) return@mapNotNull null
            val shown = messageOf(message, hit.chat)?.takeIf { (!it.note || it.body is Body.Call) && (service == null || it.service == service) } ?: return@mapNotNull null
            MessageMatch(chat, shown, hit)
        }
        return (local + fromServer).distinctBy { it.key }.sortedByDescending { it.message.time }
    }
}
