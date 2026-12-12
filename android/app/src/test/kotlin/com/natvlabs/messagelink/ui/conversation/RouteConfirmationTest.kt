package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.live.MergeRow
import com.natvlabs.messagelink.live.MergedRoute
import com.natvlabs.messagelink.live.MergedSending
import com.natvlabs.messagelink.live.PinnedRoute
import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Member
import com.natvlabs.messagelink.model.Route
import com.natvlabs.messagelink.model.Service
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.MessageDelivery
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Test
import java.time.Instant

/** Send's change-of-service card in a merged conversation: when it asks, as the PC's RouteConfirmationChecks pin it. */
class RouteConfirmationTest {
    private val at = Instant.parse("2026-11-30T12:00:00Z")
    private val rcs = Member(Service.GoogleMessages, Route.Rcs, chatId = "google:rcs", phone = "+15550100100")
    private val sms = Member(Service.GoogleMessages, Route.Sms, chatId = "google:sms", phone = "+15550100100")
    private val work = Member(Service.GoogleMessages, Route.Rcs, chatId = "google:work", phone = "+15550100200")
    private val messenger = Member(Service.Messenger, chatId = "messenger:alex")
    private val voice = Member(Service.GoogleVoice, chatId = "gvoice:alex")

    private fun said(via: Member, id: String, minute: Long) = ChatMessage(id, via.chatId!!, "alex", null, at.plusSeconds(60 * minute), "", "hi", "text",
        transport = via.route?.let { if (it == Route.Rcs) "RCS" else "SMS" })
    private fun sent(via: Member, id: String, minute: Long) = said(via, id, minute).copy(senderId = "self", isOutgoing = true)
    private fun going(via: Member, minute: Long, refused: Boolean = false) = MergedSending(via.chatId!!, at.plusSeconds(60 * minute), refused)
    // The conversation as LiveInbox draws a merge: its members, and the route's answer over the messages read and this phone's sends on their way.
    private fun chat(vararg messages: ChatMessage, members: List<Member> = listOf(rcs, messenger, voice), pinned: String? = null, pinnedAt: Instant? = null,
        sending: List<MergedSending> = emptyList()) = Chat("merged:alex", "Alex", emptyList(), members, messages = emptyList(), pinnedRoute = pinned, pinnedAt = pinnedAt,
        route = MergedRoute.of(MergeRow(id = "merged:alex", pinnedRoute = pinned?.let { PinnedRoute(it, pinnedAt) }), members.map { ChatSummary(id = it.chatId!!) },
            { false }, messages.toList(), sending))
    private fun ask(chat: Chat, via: Member, replying: Boolean = false, seen: (String) -> Boolean = { false }) = RouteConfirmation.ask(chat, via, replying, seen)

    @Test fun asksWhenTheNextMessageLeavesByAnotherServiceThanTheLastSent() {
        // Nothing sent here yet: nothing to set the route against.
        assertNull(ask(chat(said(rcs, "in", 1)), messenger))
        val change = ask(chat(sent(rcs, "out", 1), said(messenger, "in", 2)), messenger)!!
        assertEquals(RouteAskKind.Change, change.kind)
        assertEquals(messenger, change.route)
        assertEquals(rcs, change.other)
        assertNull(change.reminderKey)
        val shown = chat(sent(rcs, "out", 1))
        assertEquals("Messenger", routeWords(shown, change.route, change.route.route))
        assertEquals("Google Messages · RCS", routeWords(shown, change.other, change.otherRoute))
        // The same route as the last sent asks nothing; the newest sent decides.
        assertNull(ask(chat(sent(rcs, "a", 1), sent(messenger, "b", 2)), messenger))
        assertEquals(RouteAskKind.Change, ask(chat(sent(messenger, "b", 1), sent(rcs, "a", 2)), messenger)?.kind)
    }

    @Test fun neverForAReplyOrOneRoute() {
        assertNull(ask(chat(sent(rcs, "out", 1)), messenger, replying = true))
        assertNull(ask(chat(sent(rcs, "out", 1), members = listOf(messenger)), messenger))
        assertNull(ask(chat(sent(rcs, "out", 1)), Member(Service.Instagram, chatId = "instagram:gone")))
    }

    @Test fun leavesGooglesRcsAndSmsAtOneNumberToThePhone() {
        val members = listOf(rcs, sms, work, messenger)
        assertNull(ask(chat(sent(rcs, "out", 1), members = members), sms))
        assertNull(ask(chat(sent(sms, "out", 1), members = members), rcs))
        assertEquals(RouteAskKind.Change, ask(chat(sent(rcs, "out", 1), members = members), work)?.kind)
        // A number not known is not taken for the same one.
        assertEquals(RouteAskKind.Change, ask(chat(sent(rcs, "out", 1), members = listOf(rcs.copy(phone = null), sms, messenger)), sms)?.kind)
    }

    @Test fun countsASendOnItsWayButNotARefusedFailedOrDeletedOne() {
        // Newest by time: a send on its way counts at the moment it was made, a newer one from another device after it.
        assertEquals(RouteAskKind.Change, ask(chat(sent(rcs, "other-device", 3), sending = listOf(going(messenger, 2))), messenger)?.kind)
        assertNull(ask(chat(sent(rcs, "out", 1), sending = listOf(going(messenger, 2))), messenger))
        assertEquals(RouteAskKind.Change, ask(chat(sent(rcs, "out", 1), sending = listOf(going(messenger, 2, refused = true))), messenger)?.kind)
        assertEquals(RouteAskKind.Change, ask(chat(sent(rcs, "out", 1), sent(messenger, "failed", 2).copy(delivery = MessageDelivery("FAIL_RETRIABLE"))), messenger)?.kind)
        assertEquals(RouteAskKind.Change, ask(chat(sent(rcs, "out", 1), sent(messenger, "gone", 2).copy(isDeleted = true)), messenger)?.kind)
        assertEquals(RouteAskKind.Change, ask(chat(sent(rcs, "out", 1), sent(messenger, "note", 2).copy(type = "system")), messenger)?.kind)
    }

    @Test fun aPinnedRouteRemindsOncePerPinWhenThePersonWroteElsewhere() {
        val pinnedAt = Instant.parse("2026-11-30T12:00:00Z")
        // The change card never shows while pinned.
        assertNull(ask(chat(sent(messenger, "out", 1), pinned = rcs.chatId, pinnedAt = pinnedAt), rcs))
        val reminder = ask(chat(sent(rcs, "out", 1), said(messenger, "in", 2), pinned = rcs.chatId, pinnedAt = pinnedAt), rcs)!!
        assertEquals(RouteAskKind.PinReminder, reminder.kind)
        assertEquals(messenger, reminder.other)
        assertEquals(RouteConfirmation.reminderKey("merged:alex", "google:rcs", pinnedAt), reminder.reminderKey)
        // Confirmed once on this phone, it doesn't ask again for that pin.
        assertNull(ask(chat(said(messenger, "in", 2), pinned = rcs.chatId, pinnedAt = pinnedAt), rcs, seen = { it == reminder.reminderKey }))
        // Their last message came by the pinned route, or none came: nothing to say.
        assertNull(ask(chat(said(messenger, "in", 1), said(rcs, "in2", 2), pinned = rcs.chatId, pinnedAt = pinnedAt), rcs))
        assertNull(ask(chat(sent(rcs, "out", 1), pinned = rcs.chatId, pinnedAt = pinnedAt), rcs))
        // Pinned again is a new pin.
        assertNotEquals(RouteConfirmation.reminderKey("merged:alex", "google:rcs", pinnedAt),
            RouteConfirmation.reminderKey("merged:alex", "google:rcs", pinnedAt.plusSeconds(60)))
        // Another number of the pinned service is not another service.
        val voiceWork = Member(Service.GoogleVoice, chatId = "gvoice:work", phone = "+15550100300")
        assertNull(ask(chat(said(voiceWork, "in", 2), members = listOf(rcs, voice, voiceWork), pinned = voice.chatId, pinnedAt = pinnedAt), voice))
        // A reply never asks; a pin passed over asks as any other route does.
        assertNull(ask(chat(said(messenger, "in", 2), pinned = rcs.chatId, pinnedAt = pinnedAt), rcs, replying = true))
        assertEquals(RouteAskKind.Change, ask(chat(sent(rcs, "out", 1), pinned = rcs.chatId, pinnedAt = pinnedAt), messenger)?.kind)
    }
}
