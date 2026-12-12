package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.live.routeOf
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Member
import com.natvlabs.messagelink.model.Route
import com.natvlabs.messagelink.model.Service
import java.security.MessageDigest

/** Why Send asks first in a merged conversation. */
enum class RouteAskKind {
    /** The message would leave by another service than the last one sent here. */
    Change,
    /** "Always use" holds the route, and the person's last message came by another service. Asked once per pin, on each device. */
    PinReminder,
}

/**
 * What Send asks before a merged conversation's message goes: the route it would take, and the one it is set against: the route of the last
 * message sent ([RouteAskKind.Change]), or of the person's last message ([RouteAskKind.PinReminder]), with Google's RCS or SMS that message went by.
 * [reminderKey]: for a reminder, the one-way tag its seen state is kept under on this phone.
 */
data class RouteAsk(val kind: RouteAskKind, val route: Member, val other: Member, val otherRoute: Route?, val reminderKey: String?)

/**
 * Whether Send asks before a merged conversation's message goes: the PC's RouteConfirmation, in the phone's terms. The screen only
 * shows the card and carries the answer back.
 */
object RouteConfirmation {
    /**
     * [via]: the route the message would go by. [replying]: a reply's route is the quoted message's, and is never asked about. [reminderSeen]: whether this
     * phone has had a reminder confirmed already. Who wrote last and what was sent last are the merge's route's ([Chat.route]), where a send still on its
     * way counts as sent, so two quick sends ask once.
     */
    fun ask(chat: Chat, via: Member, replying: Boolean, reminderSeen: (String) -> Boolean): RouteAsk? {
        if (replying || !chat.merged || chat.members.size < 2) return null
        val route = chat.members.firstOrNull { it.chatId != null && it.chatId == via.chatId } ?: return null
        val facts = chat.route ?: return null
        if (chat.pinnedRoute == route.chatId) {
            // Pinned, the route moves only when the person moves it: no change to ask about. Once per pin, though, it says the person wrote by another
            // service (another of the same service's numbers is not that; Google's RCS and SMS are one service).
            val heard = facts.heard ?: return null
            val from = memberOf(chat, heard.chatId) ?: return null
            val key = reminderKey(chat.id, route.chatId!!, chat.pinnedAt)
            return if (from.service == route.service || reminderSeen(key)) null else RouteAsk(RouteAskKind.PinReminder, route, from, routeOf(heard.transport), key)
        }
        val sent = facts.lastSent ?: return null
        val last = memberOf(chat, sent.chatId) ?: return null
        return if (sameRoute(last, route)) null else RouteAsk(RouteAskKind.Change, route, last, sent.message?.let { routeOf(it.transport) }, null)
    }

    /**
     * One route for this rule: the same conversation, or two of Google's at one known number (its RCS and SMS threads), between which the phone decides.
     * A number not known is not taken to be the same one: that asks.
     */
    fun sameRoute(a: Member, b: Member): Boolean = a.chatId == b.chatId ||
        a.service == Service.GoogleMessages && b.service == Service.GoogleMessages && a.phone != null && a.phone == b.phone

    /** The one-way tag a pin's reminder is kept under: the conversation, the pinned route and when it was pinned, so pinning again asks again. */
    fun reminderKey(chatId: String, pinned: String, pinnedAt: java.time.Instant?): String =
        MessageDigest.getInstance("SHA-256").digest("$chatId\n$pinned\n${pinnedAt?.toEpochMilli() ?: 0}".toByteArray())
            .take(8).joinToString("") { "%02x".format(it) }

    private fun memberOf(chat: Chat, chatId: String) = chat.members.firstOrNull { it.chatId == chatId }
}

/** A route in the card's words: Google's with the RCS or SMS the message goes (or went) by, the rest by service, then what tells it from a twin. */
fun routeWords(chat: Chat, member: Member, route: Route?): String {
    val way = (route ?: member.route)?.takeIf { it != Route.Unknown && member.service == Service.GoogleMessages }
    return member.service.title + (way?.let { if (it == Route.Rcs) " · RCS" else " · SMS" } ?: "") + routeDetail(chat, member)?.suffix.orEmpty()
}
