package com.wrenchware.messages.push

import com.wrenchware.messages.protocol.ChatSummary
import com.wrenchware.messages.protocol.PushMessage

/**
 * Showing a conversation's notifications and taking them away, decided in one place. Every read path ends in [read] or
 * [rowsSeen]: the phone's own read, opening the conversation, the server's read push, the shade's and the car's Mark as
 * read, and a push's catch-up. A read anywhere takes away the notifications of every member of its merge: the car, the
 * shade and other devices name only one member, and clearing only that one would leave a merged conversation read there
 * with its other members' notifications up. Mark as unread never keeps or brings one back; it only bolds the row.
 */
internal class ConversationNotifications(private val shade: Shade, private val merges: Merges, private val onScreen: (String) -> Boolean = { false }) {
    enum class Posted { Shown, OnScreen, Off }

    /** [push]'s message added to its conversation's notification, unless the conversation is open on screen or its category is turned off. */
    fun posted(push: PushMessage): Posted {
        // Open on screen in front: the message shows there and is read, so nothing goes in the shade.
        if (onScreen(push.chatId)) return Posted.OnScreen
        val kind = Kind.of(push)
        if (!shade.allows(kind)) return Posted.Off
        shade.post(push, kind)
        return Posted.Shown
    }

    /** [chatId] (a member or a merge) was read: every member's notifications go, its messages', calls', voicemail's, reminder and held scheduled message. */
    fun read(chatId: String) {
        for (id in merges.of(chatId)) for (tag in ALL_TAGS) shade.cancel(NotificationIdentity.tag(tag, id))
    }

    /**
     * Takes away the message, missed-call and voicemail notifications of conversations the server's [rows] now say have
     * nothing unread: read at a PC while a push's catch-up was still connected. The server's own "read" push goes at normal
     * priority, which Android can hold for 3 to 5 minutes while the person reads at the PC. A notification is believed read
     * only once a read row's time reaches the newest message it shows: a row from just before a message arrived never takes
     * it away. A read row reads its merge's other members as far as its own time only where their own
     * row, here or else as the phone [kept] it, has nothing unread either: one member's row is read again by every message sent from it, and says nothing of
     * whether the others were read. Never a reminder or a held scheduled message, which belong to a conversation read or not. Returns how many conversations
     * lost one.
     */
    fun rowsSeen(rows: List<ChatSummary>, kept: Map<String, ChatSummary> = emptyMap()): Int {
        val read = rows.filter { it.unreadCount == 0 && it.lastActivity != null }
        if (read.isEmpty()) return 0
        val showing = shade.showing()
        if (showing.isEmpty()) return 0
        val known = kept + rows.associateBy { it.id }
        val through = HashMap<String, Long>()
        for (row in read) for (id in merges.of(row.id))
            if (id == row.id || known[id]?.unreadCount == 0) through.merge(id, row.lastActivity!!.toEpochMilli(), ::maxOf)
        var cleared = 0
        for ((id, mark) in through) {
            var any = false
            for (kind in Kind.entries) {
                val tag = NotificationIdentity.tag(kind.tag, id)
                val newest = showing[tag] ?: continue
                if (mark < newest) continue
                shade.cancel(tag)
                any = true
            }
            if (any) cleared++
        }
        return cleared
    }

    companion object {
        const val REMINDER_TAG = "reminder"
        const val SCHEDULED_TAG = "scheduled"
        private val ALL_TAGS = Kind.entries.map { it.tag } + REMINDER_TAG + SCHEDULED_TAG
    }
}

/**
 * Android's notification shade, behind a port so the decisions above are tested over a fake. Notifications are told apart by tag ([NotificationIdentity]).
 */
internal interface Shade {
    /** The notifications showing, by tag, each with the newest message time it shows; none for one whose messages can't be read. */
    fun showing(): Map<String, Long>
    fun cancel(tag: String)
    /** Whether Android lets the app show [kind]: its notifications allowed, and that category not turned off in Android's settings. */
    fun allows(kind: Kind): Boolean
    fun post(push: PushMessage, kind: Kind)
}

/**
 * Which conversations each merge holds, from the shared rows the phone already has: a merge's id or any member's gives the merge and all its members. The
 * merge's own id is among them: a reminder is posted under the id the list shows, which for a merge is its own.
 */
class Merges internal constructor(private val members: Map<String, List<String>>) {
    fun of(id: String): List<String> =
        members.entries.firstOrNull { (merge, ids) -> id == merge || id in ids }?.let { (listOf(it.key) + it.value).distinct() } ?: listOf(id)

    companion object {
        val none = Merges(emptyMap())
        fun of(view: com.wrenchware.messages.live.SharedView, chats: Map<String, ChatSummary>) =
            Merges(view.merges.associate { merge -> merge.id to com.wrenchware.messages.live.MergeEdits.displayMembers(merge, chats).map { it.id } })
    }
}

/**
 * The categories a person can set apart in Android's settings (its notification channels): messages, missed calls and voicemail.
 * A call record has a notification of its own beside its conversation's messages ([tag]), so each keeps its own category's sound.
 */
internal enum class Kind(val channel: String, val title: String, val description: String, val tag: String?, val fallback: String) {
    Message(Notifications.CHANNEL, "Messages", "New messages in your conversations", null, ""),
    Missed("missed-calls", "Missed calls", "Calls you missed", "missed", "Missed call"),
    Voicemail("voicemail", "Voicemail", "New voicemail", "voicemail", "Voicemail");

    companion object {
        fun of(push: PushMessage) = when (push.callKind) { "missed" -> Missed; "voicemail" -> Voicemail; else -> Message }
    }
}
