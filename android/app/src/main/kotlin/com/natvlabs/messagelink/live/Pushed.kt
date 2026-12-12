package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.PushMessage
import java.time.Instant

/**
 * What a push puts into the phone's own copy of its inbox, so opening the app shows a message that came while it was closed before
 * any connection: the conversation's row takes it as its newest message, and its kept messages take it only when the push holds the message whole. The
 * server's own copy replaces it, by the same id, as soon as the app reads it (the replay, or a catch-up after the push).
 */
object Pushed {
    /** Serializes handing the cache to the screens with a background job committing its last read. Never held across network calls. */
    val gate = Any()
    /** The screens' live inbox while the app's process has one: a push goes to it rather than to the files it would write over. */
    @Volatile var live: LiveInbox? = null
        private set
    /** How many times screens took an inbox: a push's read that began before the latest ([PushTarget]) writes nothing more. */
    @Volatile var attaches = 0L
        private set

    /** [inbox] becomes the one pushes go to. Off the main thread: a push's catch-up holds the gate across its sealed reads and writes. */
    fun attach(inbox: LiveInbox) { synchronized(gate) { live = inbox; attaches++ } }

    /** [inbox] is no longer the one pushes go to, if it still was. No gate, so the main thread never waits on a push (PushTarget says why none is needed). */
    fun detach(inbox: LiveInbox) { if (live === inbox) live = null }

    /** The pushed message as the server would list it, its sender found among [chat]'s people by name; null for a push without the message's id. */
    fun messageOf(push: PushMessage, chat: ChatSummary?): ChatMessage? {
        val id = push.messageId ?: return null
        val people = chat?.participants.orEmpty().filter { it.isSelf != true }
        val sender = people.singleOrNull { it.displayName == push.sender } ?: people.singleOrNull()?.takeIf { chat?.isGroup == false }
        return ChatMessage(id = id, chatId = push.chatId, senderId = sender?.id.orEmpty(), senderName = push.sender, timestamp = push.at ?: Instant.now(),
            text = push.text, isOutgoing = false)
    }

    /** [chat] with [message] as its newest, one more unread; null when it already shows it or something newer (the same push twice). */
    fun rowWith(chat: ChatSummary, message: ChatMessage): ChatSummary? {
        val shown = chat.preview
        if (shown != null && (shown.id == message.id || shown.timestamp > message.timestamp)) return null
        val last = chat.lastActivity
        return chat.copy(preview = message, lastActivity = if (last == null || last < message.timestamp) message.timestamp else last, unreadCount = chat.unreadCount + 1)
    }

    /** [chat] read on another device (a quiet push): no longer unread here either. Null when it already shows so. */
    fun rowRead(chat: ChatSummary): ChatSummary? = if (chat.unreadCount == 0 && !chat.isMarkedUnread) null else chat.copy(unreadCount = 0, isMarkedUnread = false)

    /** [remembered] with [chat]'s row replaced by [row], everything else as it was, to be written as a new copy (its mark and pushed rows go). */
    fun replacing(remembered: Remembered, row: ChatSummary): Remembered = remembered.copy(
        chats = remembered.chats.map { if (it.id == row.id) row else it }.let { if (it.none { c -> c.id == row.id }) it + row else it },
        copy = null, pushed = emptyList(),
    )
}
