package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatSummary
import java.time.Instant

/**
 * Unread as the list shows a provider conversation, for the phone's list (LiveInbox) and the car's (CarConversations) alike, so the two never disagree.
 * [readHere] is the caller's own marks held in memory before any shared row says them: the phone's reads not yet told, the car's Mark as read and replies.
 * A mark as unread is ConversationPreferences'.
 */
object ListState {
    /** The unread count alone ([ShownUnread] without a mark as unread): read here (in memory, or on any device while private) until something newer arrives, and none when the newest is the user's own. */
    fun unreadCount(chat: ChatSummary, view: SharedView?, readHere: Map<String, Instant>): Int = ShownUnread.of(chat, false, read(chat, view, readHere)).count

    /** Unread as the list shows it: the count, and one for a conversation marked unread with nothing else unread. */
    fun unread(chat: ChatSummary, view: SharedView?, readHere: Map<String, Instant>): Int = shown(chat, view, readHere).count

    /** The whole verdict (ShownUnread): the count as the list shows it, and whether it is marked unread. */
    fun shown(chat: ChatSummary, view: SharedView?, readHere: Map<String, Instant>): ShownUnread =
        ShownUnread.of(chat, ConversationPreferences.markedUnread(chat, view), read(chat, view, readHere))

    // The latest read the service was not told of: this caller's own, or a read-here mark from any device.
    private fun read(chat: ChatSummary, view: SharedView?, readHere: Map<String, Instant>): Instant? =
        listOfNotNull(readHere[chat.id], view?.readHere?.get(chat.id)).maxOrNull()
}
