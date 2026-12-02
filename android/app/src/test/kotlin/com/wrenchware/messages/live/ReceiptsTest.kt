package com.wrenchware.messages.live

import com.wrenchware.messages.model.Status
import com.wrenchware.messages.protocol.ChatCapabilities
import com.wrenchware.messages.protocol.ChatMessage
import com.wrenchware.messages.protocol.ChatParticipant
import com.wrenchware.messages.protocol.ChatSummary
import com.wrenchware.messages.protocol.MessageDelivery
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

/** A sent message's words, by the PC's ReceiptRules: what the service says, never more. */
class ReceiptsTest {
    private val me = ChatParticipant("me", "Me", isSelf = true)
    private val dad = ChatParticipant("dad", "Dad")
    private val kim = ChatParticipant("kim", "Kim")
    private val direct = ChatSummary("google-direct:dad", type = "single", participants = listOf(me, dad), participantCount = 2)
    private val crew = ChatSummary("messenger:crew", type = "group", participants = listOf(me, dad, kim), participantCount = 3)

    private fun sent(state: String?, delivered: Int? = null, seen: Boolean? = null, seenBy: Map<String, Boolean?> = emptyMap()) =
        ChatMessage("m1", senderId = "me", isOutgoing = true, delivery = MessageDelivery(state, delivered, seen = seen, seenBy = seenBy))

    @Test
    fun saysWhatTheServiceSays() {
        assertEquals(Status.Sending, statusOf(sent("PENDING"), direct))
        // Still on its way even where someone is named as having read an earlier state: sending comes first, as on the PC.
        assertEquals(Status.Sending, statusOf(sent("PENDING", seen = true), direct))
        assertEquals(Status.Failed, statusOf(sent("FAIL_PERMANENT"), direct))
        assertEquals(Status.Sent, statusOf(sent("SUCCESS"), direct))
        assertEquals(Status.Delivered, statusOf(sent("SUCCESS", delivered = 1), direct))
        assertEquals(Status.Read, statusOf(sent("SUCCESS", seen = true), direct))
        assertNull(statusOf(sent(null), direct))
    }

    @Test
    fun readsAGroupAsReadOnlyWhenEveryoneHas() {
        assertEquals(Status.Delivered, statusOf(sent("SUCCESS", seenBy = mapOf("dad" to true)), crew))
        assertEquals(Status.Read, statusOf(sent("SUCCESS", seenBy = mapOf("dad" to true, "kim" to true)), crew))
        // This account and the sender never count as readers.
        assertEquals(Status.Sent, statusOf(sent("SUCCESS", seenBy = mapOf("me" to true)), crew))
        // A member list the service did not give in full never stands in for everyone.
        assertEquals(Status.Delivered, statusOf(sent("SUCCESS", seenBy = mapOf("dad" to true, "kim" to true)), crew.copy(participantCount = 5)))
    }

    @Test
    fun neverSaysReadWhereTheServiceHasNoReceipts() {
        val voice = direct.copy(id = "google-voice:dad", capabilities = ChatCapabilities(readReceipts = false))
        assertEquals(Status.Sent, statusOf(sent("SUCCESS", seen = true), voice))
        assertEquals(Status.Delivered, statusOf(sent("SUCCESS", delivered = 1, seen = true), voice))
    }

    private fun at(id: String, second: Long, from: String = "me", seenBy: Map<String, Boolean?> = emptyMap(), mark: List<String>? = null, chat: String = crew.id) =
        ChatMessage(id, chat, senderId = from, timestamp = java.time.Instant.ofEpochSecond(second), isOutgoing = from == "me",
            delivery = MessageDelivery(seenBy = seenBy, readMark = mark))

    private fun faces(vararg messages: ChatMessage, chat: ChatSummary = crew) =
        readFacesOf(messages.toList(), mapOf(chat.id to chat)).mapValues { (_, people) -> people.map { it.name } }

    @Test
    fun putsEachReaderOnTheNewestMessageTheyHaveRead() {
        // Only who has read each: each reader sits on the newest naming them, never on their own message, and this account is nobody's reader.
        assertEquals(
            mapOf("m2" to listOf("Dad", "Kim")),
            faces(at("m1", 1, seenBy = mapOf("dad" to true, "kim" to true)), at("m2", 2, seenBy = mapOf("dad" to true, "kim" to true, "me" to true))),
        )
        assertEquals(
            mapOf("m1" to listOf("Kim"), "m2" to listOf("Dad")),
            faces(at("m1", 1, seenBy = mapOf("dad" to true, "kim" to true)), at("m2", 2, seenBy = mapOf("dad" to true, "kim" to false)),
                at("m3", 3, from = "kim", seenBy = mapOf("kim" to true))),
        )
        // A service that marks where each stopped keeps its marks, the newest of each, even on the reader's own message; seenBy places nobody there.
        assertEquals(
            mapOf("m2" to listOf("Kim"), "m3" to listOf("Dad")),
            faces(at("m1", 1, seenBy = mapOf("kim" to true), mark = listOf("kim", "dad")), at("m2", 2, mark = listOf("kim")),
                at("m3", 3, from = "dad", mark = listOf("dad")), at("m4", 4, seenBy = mapOf("kim" to true))),
        )
        // Somebody the conversation no longer lists still read it.
        assertEquals(mapOf("m1" to listOf("Someone")), faces(at("m1", 1, seenBy = mapOf("lee" to true))))
    }

    @Test
    fun drawsNoFacesOutsideAGroupWithReceipts() {
        assertEquals(emptyMap<String, List<String>>(), faces(at("m1", 1, seenBy = mapOf("dad" to true), chat = direct.id), chat = direct))
        val voice = crew.copy(id = "google-voice:crew", capabilities = ChatCapabilities(readReceipts = false))
        assertEquals(emptyMap<String, List<String>>(), faces(at("m1", 1, seenBy = mapOf("dad" to true), chat = voice.id), chat = voice))
    }
}
