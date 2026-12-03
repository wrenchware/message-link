package com.wrenchware.messages.live

import com.wrenchware.messages.protocol.ChatSummary
import java.time.Instant

/**
 * Unread and archived as the list shows a provider conversation, for the phone's list (LiveInbox) and the car's (CarConversations) alike, so the two
 * never disagree. [readHere] is the caller's own marks held in memory before any shared row says them: the phone's reads not yet told, the car's Mark as
 * read and replies.
 */
object ListState {
    /** The unread count alone ([ShownUnread] without a mark as unread): read here (in memory, or on any device while private) until something newer arrives, and none when the newest is the user's own. */
    fun unreadCount(chat: ChatSummary, view: SharedView?, readHere: Map<String, Instant>): Int = ShownUnread.of(chat, false, read(chat, view, readHere)).count

    /** Marked unread: by the service, or on a device (the PC's MarkedUnread setting). */
    fun markedUnread(chat: ChatSummary, view: SharedView?): Boolean =
        chat.isMarkedUnread || view?.preference(chat.id, "MarkedUnread")?.value == true

    /** Unread as the list shows it: the count, and one for a conversation marked unread with nothing else unread. */
    fun unread(chat: ChatSummary, view: SharedView?, readHere: Map<String, Instant>): Int = ShownUnread.of(chat, markedUnread(chat, view), read(chat, view, readHere)).count

    // The latest read the service was not told of: this caller's own, or a read-here mark from any device.
    private fun read(chat: ChatSummary, view: SharedView?, readHere: Map<String, Instant>): Instant? =
        listOfNotNull(readHere[chat.id], view?.readHere?.get(chat.id)).maxOrNull()

    /**
     * Archived as the PC decides it: the service's own archive, or for a service that cannot archive from here (Instagram, Hermes) the archive here row,
     * held until something arrives after it.
     */
    fun archived(chat: ChatSummary, view: SharedView): Boolean {
        if (chat.isArchived) return true
        if (serviceOf(chat.id)?.archivesHere != true) return false
        val row = view.preference(chat.id, "Archived")?.takeIf { it.value } ?: return false
        return row.at?.let { !arrivedSince(chat, it) } ?: true
    }

    /** Whether someone else's message came after [archivedAt] (Unix ms), which lifts an archive here. */
    fun arrivedSince(chat: ChatSummary, archivedAt: Long): Boolean =
        chat.preview?.takeIf { !it.isOutgoing && !it.isHidden && !it.isDeleted && it.type != "system" }?.timestamp?.isAfter(Instant.ofEpochMilli(archivedAt)) == true
}
