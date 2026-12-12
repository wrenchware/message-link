package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatSummary
import java.time.Instant

/**
 * Whether a conversation is shown unread, and how: the PC's ShownUnread, the one rule the list's rows and counts ask, held to the same table of cases
 * (tests/MessageLink.ContractTests/Fixtures/shown-unread-cases.json, ShownUnreadTest), so the phone and the PC never count differently. Notifying is the
 * server's and the PC's, so the phone's verdict has no say in it.
 *
 * [count] is the service's unread count, none once a read covers the newest activity or the newest message is the person's own, and at least one while
 * [marked] unread. [counted]: counted among the unread conversations, muted and archived ones included, never a call record with
 * nothing to do, nor spam unless the view counts spam.
 */
data class ShownUnread(val count: Int, val marked: Boolean, val counted: Boolean) {
    companion object {
        /** The Voice call kinds that leave nothing to do (Chat.quietCall): every call but a missed one; a voicemail is its own kind. */
        private val QUIET_CALLS = setOf("incoming", "outgoing", "unanswered")

        /** [read]: the latest read that leaves the service unread (this phone's, not yet told, or a read-here mark from any device). */
        fun of(chat: ChatSummary, marked: Boolean, read: Instant?, countsSpam: Boolean = false): ShownUnread {
            val unread = if (covers(chat.lastActivity, read) || chat.preview?.isOutgoing == true) 0 else maxOf(0, chat.unreadCount)
            val count = if (marked) maxOf(1, unread) else unread
            return ShownUnread(count, marked, countsShown(count, marked, chat.isSpam, quietCall(chat), countsSpam))
        }

        /**
         * Counted, for a row whose shown [count] is already known (a merged row's is its members' together, and can be none while the row is [marked]
         * unread): the PC's CountsShown.
         */
        fun countsShown(count: Int, marked: Boolean, spam: Boolean, quietCall: Boolean, countsSpam: Boolean = false): Boolean =
            maxOf(count, if (marked) 1 else 0) > 0 && !quietCall && (countsSpam || !spam)

        /** Whether a read made at [through] covers a conversation whose newest activity is [activity]: an activity not known is not covered. */
        fun covers(activity: Instant?, through: Instant?): Boolean = activity != null && through != null && !activity.isAfter(through)

        /** A Voice call record that leaves nothing to do: listed under Calls alone, never counted. */
        fun quietCall(chat: ChatSummary): Boolean = chat.isCallHistory && chat.preview?.callKind in QUIET_CALLS
    }
}
