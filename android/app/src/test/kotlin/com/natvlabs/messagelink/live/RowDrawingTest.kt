package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.NotSent
import com.natvlabs.messagelink.model.SendNote
import com.natvlabs.messagelink.model.Status
import com.natvlabs.messagelink.protocol.ChatMessage
import com.natvlabs.messagelink.protocol.ChatParticipant
import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.MessageDelivery
import com.natvlabs.messagelink.protocol.MessageReaction
import com.natvlabs.messagelink.protocol.SharedKeys
import kotlinx.serialization.json.JsonElement
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant

/** The rows drawn from one snapshot, with every other module's part given as plain values: no server, no inbox. */
class RowDrawingTest {
    private val now = Instant.parse("2026-11-29T12:00:00Z")
    private val profile = SharedKeys.profileOf("row-drawing")!!

    private fun chat(id: String, minute: Long, unread: Int = 0) = ChatSummary(id = id, accountId = "a", title = id, network = "Google Messages", type = "single",
        lastActivity = now.plusSeconds(minute * 60), unreadCount = unread, preview = message(id, "$id-last", minute),
        participants = listOf(ChatParticipant("me", "Me", isSelf = true), ChatParticipant("p-$id", "Person $id")), participantCount = 2)

    private fun message(chat: String, id: String, minute: Long, outgoing: Boolean = false, state: String? = null, reactions: List<String> = emptyList()) =
        ChatMessage(id = id, chatId = chat, senderId = if (outgoing) "me" else "p-$chat", timestamp = now.plusSeconds(minute * 60), sortKey = "%04d".format(minute),
            text = id, isOutgoing = outgoing, delivery = MessageDelivery(sendState = state), reactions = reactions.map { MessageReaction(it, "p-$chat") })

    // Every other module's part: each conversation's thread is its [copies] (else its preview), nothing pending, nothing drafted or typed.
    private class Parts(val copies: Map<String, List<ChatMessage>> = emptyMap(), val pending: List<PendingSend> = emptyList()) : RowDrawing.Parts {
        override fun copy(chats: List<ChatSummary>, merge: Boolean) = RowDrawing.Copy(
            ThreadCopy.Drawn(chats.flatMap { copies[it.id] ?: listOfNotNull(it.preview) }, emptySet(), loaded = true, fresh = true, olderAvailable = false),
            OutboxMatches(emptyList(), emptyMap(), emptySet()))
        override fun pending() = pending
        override fun readBackTo(ids: List<String>): Instant? = null
        override fun dressed(message: ChatMessage) = message
        override fun route(merge: MergeRow, routes: List<ChatSummary>): MergedRoute? = null
        override fun routeWait(mergeId: String, route: MergedRoute?, members: List<String>): com.natvlabs.messagelink.model.RouteWait? = null
        override fun draft(id: String, view: SharedView, members: List<String>) = ShownDraft(null, null)
        override fun typers(chats: List<ChatSummary>, now: Instant) = emptyList<Typing.Typer>()
        override fun shown(chat: ChatSummary, view: SharedView) = ShownUnread.of(chat, false, null)
        override fun notes(ids: List<String>, view: SharedView) = emptyList<SendNote>()
        override fun notSent(send: PendingSend): NotSent? = null
        override fun scheduled(ids: List<String>, rows: List<ScheduledRow>) = emptyList<StandIn>()
    }

    private fun snapshot(chats: List<ChatSummary>, shared: Map<String, JsonElement> = emptyMap(), aliases: Map<String, String> = emptyMap(),
        reacting: Map<String, Reacting> = emptyMap(), started: Set<String> = emptySet()) =
        RowDrawing.Snapshot(SharedView(shared, profile), chats.associateBy { it.id }, aliases, emptyMap(), started, reacting, now)

    private fun merged(vararg members: ChatSummary) = mapOf(SharedKeys.Merges.keyOf(profile) to MergeEdits.create(null, "merged:m", "Merged", members.map(MergeEdits::snapshot)))

    @Test
    fun aMergeIsOneRowOfItsMembersInReadingOrder() {
        val a = chat("google-direct:a", 1, unread = 2)
        val b = chat("google-direct:b", 3, unread = 1)
        val c = chat("google-direct:c", 2)
        val frame = RowDrawing().frame(snapshot(listOf(a, b, c), merged(a, b)), Parts(mapOf(a.id to listOf(message(a.id, "a1", 0), a.preview!!))))
        val rows = frame.all()
        assertEquals(listOf("merged:m", c.id), rows.map { it.id })
        val merge = rows.first()
        assertEquals(listOf("a1", "${a.id}-last", "${b.id}-last"), merge.messages.map { it.id })
        // Its count and time are MergedRow's, held to merged-row-cases.json.
        assertEquals(3, merge.unread)
        assertEquals(b.lastActivity, merge.lastActivity)
        assertEquals(listOf(a.id, b.id), merge.sourceChatIds)
        assertEquals("merged:m", frame.listIdOf(a.id))
        assertNull(frame.row(a.id))
        assertEquals(c.id, frame.row(c.id)?.id)
    }

    @Test
    fun aConversationWithNothingToShowIsListedOnlyWhereItStarts() {
        val empty = chat("google-direct:e", 1).copy(preview = null)
        assertEquals(emptyList<String>(), RowDrawing().frame(snapshot(listOf(empty)), Parts()).all().map { it.id })
        assertEquals(listOf(empty.id), RowDrawing().frame(snapshot(listOf(empty), started = setOf(empty.id)), Parts()).all().map { it.id })
    }

    /** What the inbox keeps from a drawing comes back to it: the drawing changes nothing it is handed. */
    @Test
    fun whatTheInboxKeepsComesBackRatherThanBeingWritten() {
        val a = chat("google-direct:a", 1)
        val sent = message(a.id, "server-id", 2, outgoing = true, state = "SUCCESS", reactions = listOf("👍"))
        val aliases = mapOf("server-id" to "local:1")
        val asked = Reacting("❤", remove = false, before = emptyList())
        val reacting = mapOf("server-id" to asked)
        val frame = RowDrawing().frame(snapshot(listOf(a), aliases = aliases, reacting = reacting), Parts(mapOf(a.id to listOf(sent, sent.copy()))))
        val row = frame.all().single()
        // Shown under its send's id, and never twice under one id.
        assertEquals(listOf("local:1"), row.messages.map { it.id })
        assertEquals(mapOf("local:1" to "server-id"), frame.effects.shownAs)
        assertEquals(listOf("send"), frame.effects.repeated)
        // The copy's reactions moved on from those the reaction was asked over: the copy is believed, and the inbox is told to let it go.
        assertEquals(listOf("👍"), row.messages.single().reactions)
        assertEquals(mapOf("server-id" to asked), frame.effects.reactionsMoved)
        assertEquals(mapOf("server-id" to asked), reacting)
    }

    /** The drawing remembers how far each sent message got, so a staler copy drawn later never takes its words back a step. */
    @Test
    fun aSentMessageDrawnAgainFromAStalerCopyKeepsItsStep() {
        val a = chat("google-direct:a", 1)
        val drawing = RowDrawing()
        fun drawn(state: String?) = drawing.frame(snapshot(listOf(a)), Parts(mapOf(a.id to listOf(message(a.id, "m", 1, outgoing = true, state = state).let {
            if (state == "READ") it.copy(delivery = MessageDelivery(sendState = "SUCCESS", seen = true)) else it
        })))).all().single().messages.single().status
        assertEquals(Status.Read, drawn("READ"))
        assertEquals(Status.Read, drawn("SUCCESS"))
        assertTrue(RowDrawing().frame(snapshot(listOf(a)), Parts(mapOf(a.id to listOf(message(a.id, "m", 1, outgoing = true, state = "SUCCESS"))))).all()
            .single().messages.single().status == Status.Sent)
    }
}
