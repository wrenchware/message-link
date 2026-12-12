package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatSummary
import java.time.Instant

/**
 * A merged conversation's row as the list, its counts and the car show it: its unread [count], whether it is [counted] among the unread conversations,
 * and its time ([lastActivity]). The rule is the table of cases in tests/MessageLink.ContractTests/Fixtures/merged-row-cases.json, which the PC's
 * MergedConversations (MergedRowChecks) and this (MergedRowTest, CarConversationsTest) are held to. Whether the row is marked unread is
 * ConversationPreferences.ofMerge's.
 */
data class MergedRow(val count: Int, val counted: Boolean, val lastActivity: Instant?) {
    /** One member as the list shows it: its row, its own verdict ([shown], with every read and its mark taken in), and whether the list holds its row. */
    class Member(val chat: ChatSummary, val shown: ShownUnread, val listed: Boolean = true)

    companion object {
        /** [own]: the merge's own mark as unread; [marked]: whether the row shows marked unread (ConversationPreferences.ofMerge). */
        fun of(members: List<Member>, own: Boolean, marked: Boolean): MergedRow {
            val through = readThrough(members.filter { it.listed }.map { it.chat to it.shown.count })
            val unread = members.filter { counts(it, through) }.sumOf { it.shown.count }
            val count = maxOf(if (own) 1 else 0, unread)
            // Messenger dates a thread with no messages by its activity and gives it no snippet, so a newer empty member does not date the row.
            val newest = members.sortedWith(compareByDescending<Member> { shows(it) }.thenByDescending { it.chat.lastActivity }.thenBy { it.chat.id }).firstOrNull()
            return MergedRow(count, ShownUnread.countsShown(count, marked, spam = false, quietCall = false), newest?.chat?.lastActivity)
        }

        /**
         * How far the merge is read: the newest activity of a text member whose shown count (the second of each pair) is none. A call record no newer
         * than this is not counted ([settled]): the merged history shows only its newest page, so a call from weeks back is never on screen to be read.
         */
        fun readThrough(members: List<Pair<ChatSummary, Int>>): Instant? =
            members.filter { (chat, count) -> !chat.isCallHistory && !chat.isSpam && count <= 0 }.mapNotNull { it.first.lastActivity }.maxOrNull()

        /** A call record that a read of the texts through [through] has put behind it. */
        fun settled(chat: ChatSummary, through: Instant?): Boolean = chat.isCallHistory && ShownUnread.covers(chat.lastActivity, through)

        // Never spam (never marked read from a merge), nor an answered call, which leaves nothing to do.
        private fun counts(member: Member, through: Instant?) =
            member.shown.count > 0 && !member.chat.isSpam && !ShownUnread.quietCall(member.chat) && !settled(member.chat, through)

        // A preview the row can draw (Meta AI's reply with no words draws as its notice), or unread a service gave no snippet for.
        private fun shows(member: Member): Boolean {
            if (member.shown.count > 0) return true
            val message = member.chat.preview ?: return false
            return message.isDeleted || message.isHidden || !message.text.isNullOrBlank() || message.attachments.isNotEmpty() || message.callKind != null ||
                message.approval != null || DraftRows.metaAiReply(message)
        }
    }
}
