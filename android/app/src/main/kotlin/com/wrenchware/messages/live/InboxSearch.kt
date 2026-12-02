package com.wrenchware.messages.live

import com.wrenchware.messages.model.*
import com.wrenchware.messages.protocol.SearchHit
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive

data class MessageMatch(val chat: Chat, val message: Message, val source: SearchHit? = null) {
    val key get() = "${message.chatId ?: chat.id}\n${message.sourceId ?: message.id}"
}

object InboxSearch {
    fun inView(chat: Chat, view: InboxView, searching: Boolean) = when (view) {
        // A Voice call answered, made or not picked up has no row of its own; searching finds it, the phone having no Calls view.
        InboxView.All -> !chat.spam && (searching || !chat.archived && !chat.quietCall)
        InboxView.Unread -> !chat.archived && !chat.spam && !chat.quietCall && chat.unread > 0
        InboxView.Voicemail -> chat.messages.any { (it.body as? Body.Call)?.kind == CallKind.Voicemail }
        InboxView.Reminders -> chat.snoozed
        InboxView.Scheduled -> chat.messages.any { it.scheduledFor != null }
        InboxView.Drafts -> chat.draft != null
        InboxView.Saved -> false
        InboxView.Spam -> chat.spam
        InboxView.Archive -> chat.archived && !chat.spam && (searching || !chat.quietCall)
        is InboxView.OfLabel -> !chat.archived && !chat.spam && !chat.quietCall && chat.labels.any { it.name == view.label.name }
    }

    suspend fun messages(chats: List<Chat>, query: String, view: InboxView, service: Service?, remote: List<SearchHit>): List<MessageMatch> {
        val matcher = SearchText.Matcher(query)
        val local = chats.filter { inView(it, view, searching = true) }.flatMap { chat ->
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
                picture = groupPictureOf(hit.chat),
            ) } ?: return@mapNotNull null
            if (!inView(chat, view, searching = true)) return@mapNotNull null
            val shown = messageOf(message, hit.chat)?.takeIf { (!it.note || it.body is Body.Call) && (service == null || it.service == service) } ?: return@mapNotNull null
            MessageMatch(chat, shown, hit)
        }
        return (local + fromServer).distinctBy { it.key }.sortedByDescending { it.message.time }
    }
}
