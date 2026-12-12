package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import java.time.Instant

/** Why a merged conversation's text goes through the member it does, strongest first. */
enum class MergedRouteBasis {
    /** "Always send with" this member, and its service is there. */
    Pinned,
    /** The pinned member's service waits on the user, and no other member can take a text: sending waits for it. */
    PinnedOnly,
    /** The member chosen in Send using, which no newer incoming message has ended. */
    Chosen,
    /** The member the person's newest loaded message came through. */
    Answered,
    /** The only member that can take a text. */
    Only,
    /** The member whose list preview is the person's, newer than anything else any member shows. */
    Previewed,
    /** The member with the person's newest list preview, while another member shows something newer, behind which theirs could sit. */
    NewestPreview,
    /** No member's preview is the person's: the most recently active one. */
    MostRecent,
}

/** A send of this phone's not settled yet: one on its way counts as sent, one its service [refused] does not. */
data class MergedSending(val chatId: String, val at: Instant, val refused: Boolean)

/** The last message sent through a merged conversation's routes; [message] is null for a send of this phone's still on its way. */
data class MergedSent(val chatId: String, val at: Instant, val message: ChatMessage?)

/**
 * The member a merged conversation's text goes through, and the facts around it: the PC's MergedRoute (src/MessageLink.Presentation/Services/MergedRoute.cs),
 * the same rule, so the phone and the window pick the same member from the same facts. [chatId]: the member; [waitingPin]: the pinned
 * member passed over while its service waits on the user; [heard]: the person's newest incoming message on any route, loaded, else a list preview;
 * [lastSent]: the newest message sent on any route, a send on its way included; [choice]: the Send using choice behind [MergedRouteBasis.Chosen].
 */
data class MergedRoute(
    val chatId: String, val basis: MergedRouteBasis, val waitingPin: String? = null, val heard: ChatMessage? = null, val lastSent: MergedSent? = null,
    val choice: RouteChoice? = null,
) {
    /** Taken from the list's previews alone: older pages may hold where the person last wrote (the PC's MergedRoute.FromPreviews). */
    val fromPreviews: Boolean get() = basis == MergedRouteBasis.Previewed || basis == MergedRouteBasis.NewestPreview || basis == MergedRouteBasis.MostRecent

    /**
     * Whether older pages can change this answer (the PC's MergedRoute.LooksBack), given [loaded] (what it was judged from) and [wholeFrom] (how far
     * back every member is read, null when to its start): a route from the previews; a choice older than everything read across the members, which a text
     * further back can still have ended; or where the person last wrote found below [wholeFrom], behind which another member's unread stretch may hold a
     * newer one. The PC's pages are whole across its members by construction; the phone's members reach back different distances. Not while a pin waits:
     * the route leaves the stopped service now, not after a read.
     */
    fun looksBack(loaded: List<ChatMessage>, wholeFrom: Instant?): Boolean {
        if (waitingPin != null) return false
        fun whole(at: Instant) = wholeFrom == null || !at.isBefore(wholeFrom)
        return guessed(wholeFrom) || choice != null && loaded.none { whole(it.timestamp) && !it.timestamp.isAfter(choice.chosenAt ?: Instant.MIN) }
    }

    /**
     * Whether this member is only a guess older pages can change, not one to send by while they are looked through (the PC's FromPreviews): a route
     * from the previews, or where the person last wrote found below [wholeFrom], behind which another member's unread stretch may hold a newer one. A
     * choice older than what is read is not: the PC keeps sending by it while it looks. Not while a pin waits on its service.
     */
    fun guessed(wholeFrom: Instant?): Boolean {
        if (waitingPin != null) return false
        return fromPreviews || basis == MergedRouteBasis.Answered && heard != null && wholeFrom != null && heard.timestamp.isBefore(wholeFrom)
    }

    companion object {
        /**
         * [merge]: its pin and Send using choice, read and never changed. [routes]: the members a text can go through (no call record, nothing read-only).
         * [needsSignIn]: a member whose service has stopped and waits on the user. [loaded]: the messages shown for the members, in any order (for a member not
         * opened, its list preview standing in); only those on a route count. [sending]: this phone's sends not settled yet. Null when no member
         * can take a text.
         */
        fun of(merge: MergeRow?, routes: List<ChatSummary>, needsSignIn: (ChatSummary) -> Boolean, loaded: List<ChatMessage>,
            sending: List<MergedSending> = emptyList()): MergedRoute? {
            if (routes.isEmpty()) return null
            val ids = routes.map { it.id }.toSet()
            val rows = loaded.filter { it.chatId in ids }
            val heard = newest(rows.filter(::isIncoming))
                ?: routes.mapNotNull { it.preview }.filter(::isIncoming).sortedWith(compareByDescending<ChatMessage> { it.timestamp }.thenBy { it.chatId }).firstOrNull()
            val sent = lastSentOf(rows, ids, sending)
            fun answer(chat: ChatSummary, basis: MergedRouteBasis, waiting: ChatSummary?) = MergedRoute(chat.id, basis, waiting?.id, heard, sent)

            // A pinned member that is not a route just now is passed over without being forgotten: only the user, its leaving the merge or its service
            // signing out ends a pin. Nowhere else to send from, it stays the route, and sending waits for its service.
            val pinned = merge?.pinnedRoute?.let { pin -> routes.firstOrNull { it.id == pin.chatId } }
            if (pinned != null && !needsSignIn(pinned)) return answer(pinned, MergedRouteBasis.Pinned, null)
            val usable = if (pinned == null) routes else routes.filter { !needsSignIn(it) }
            if (pinned != null && usable.isEmpty()) return answer(pinned, MergedRouteBasis.PinnedOnly, null)
            val usableIds = usable.map { it.id }.toSet()
            // A choice holds until a newer incoming text on a route ends it. The phone writes no end into the merge as the PC does
            // (MergedConversations.ObserveIncomingMessagesAsync), so it judges the end here, and the text that ended it is where the person last wrote.
            val manual = merge?.sendingRoute
            val chosen = manual?.let { m -> usable.firstOrNull { it.id == m.chatId } }
            val ended = manual?.let { m -> newest((rows + usable.mapNotNull { it.preview }).filter { it.chatId in usableIds && endsChoice(it, m) }) }
            if (manual != null && chosen != null && ended == null) return answer(chosen, MergedRouteBasis.Chosen, pinned).copy(choice = manual)
            newest(rows.filter { isIncoming(it) && it.chatId in usableIds } + listOfNotNull(ended))?.let { answered ->
                return answer(usable.first { it.id == answered.chatId }, MergedRouteBasis.Answered, pinned)
            }
            if (usable.size == 1) return answer(usable[0], MergedRouteBasis.Only, pinned)
            // A preview settles it only when it is provably the person's newest incoming message: no other member shows a line of the user's own (or
            // anything else) newer than it, behind which an incoming one could sit.
            val latest = usable.filter { isIncoming(it.preview) }.sortedWith(compareByDescending<ChatSummary> { it.preview!!.timestamp }.thenBy { it.id }).firstOrNull()
            if (latest != null) {
                val at = latest.preview!!.timestamp
                val newer = usable.any { !isIncoming(it.preview) && (it.preview?.timestamp ?: it.lastActivity ?: Instant.MIN).isAfter(at) }
                return answer(latest, if (newer) MergedRouteBasis.NewestPreview else MergedRouteBasis.Previewed, pinned)
            }
            return answer(usable.sortedWith(compareByDescending<ChatSummary, Instant?>(nullsFirst()) { it.lastActivity }.thenBy { it.id }).first(), MergedRouteBasis.MostRecent, pinned)
        }

        /** A real message of the person's (the PC's MergedConversations.IsIncoming): not the user's own, deleted, hidden or a system line. */
        fun isIncoming(message: ChatMessage?): Boolean = message != null && !message.isOutgoing && !message.isDeleted && !message.isHidden && message.type != "system"

        /**
         * Whether [message] ends a Send using [choice]: an incoming text newer than it. The user's own messages, edits and call records never do. A choice
         * with no time (none is written without one) is ended by any.
         */
        fun endsChoice(message: ChatMessage, choice: RouteChoice): Boolean =
            isIncoming(message) && message.callKind == null && message.editedAt == null && message.timestamp.isAfter(choice.chosenAt ?: Instant.MIN)

        /**
         * The time a Send using choice made at [now] carries (the PC's MergedRoute.ChoiceTime): now, or the newest of [seen] that would end it, so nothing
         * shown when the choice was made ends it. A service stamps its messages by its own clock: with one running ahead of the phone's, a text
         * already on screen would end a fresh choice at once. One time for every route: while one service runs ahead, a text through another whose clock is right
         * ends the choice only once it is past the ahead one's newest, seconds for an ordinary skew.
         */
        fun choiceTime(now: Instant, seen: List<ChatMessage>): Instant =
            seen.fold(now) { at, message -> if (endsChoice(message, RouteChoice(message.chatId, at))) message.timestamp else at }

        /**
         * A choice kept while conversations are added at [now] (the PC's MergedRoute.Carried): counted from then ([choiceTime]) over [shown] on the merge's
         * routes and [added] on the new ones, so what they held before they were linked doesn't end it. One a text in [shown] ended already stays as it was:
         * the phone leaves an ended choice in the merge, and counted from past that text it would take the route back from where the person last wrote.
         */
        fun carried(choice: RouteChoice, now: Instant, shown: List<ChatMessage>, added: List<ChatMessage>): RouteChoice {
            if (choice.chosenAt == null || shown.any { endsChoice(it, choice) }) return choice
            val at = choiceTime(now, shown + added)
            return if (choice.chosenAt < at) choice.copy(chosenAt = at) else choice
        }

        private fun newest(messages: List<ChatMessage>): ChatMessage? =
            messages.maxWithOrNull(compareBy<ChatMessage> { it.timestamp }.thenBy { it.sortKey })

        // A message of the user's that went: not one its service says failed. Scheduled messages are the shared rows', never among the loaded. This
        // phone's sends not settled are counted at the moment they were made.
        private fun lastSentOf(rows: List<ChatMessage>, ids: Set<String>, sending: List<MergedSending>): MergedSent? =
            (rows.filter(::isSent).map { MergedSent(it.chatId, it.timestamp, it) } +
                sending.filter { !it.refused && it.chatId in ids }.map { MergedSent(it.chatId, it.at, null) })
                .maxByOrNull { it.at }

        private fun isSent(m: ChatMessage) = m.isOutgoing && !m.isDeleted && !m.isHidden && m.type != "system" &&
            m.delivery.sendState != "FAIL_RETRIABLE" && m.delivery.sendState != "FAIL_PERMANENT"
    }
}
