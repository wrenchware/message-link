package com.wrenchware.messages.live

import com.wrenchware.messages.protocol.ChatParticipant
import com.wrenchware.messages.protocol.ChatSummary
import org.junit.Assert.assertEquals
import org.junit.Test

class FacesTest {
    // Google lists the person of some one-to-one conversations twice; the conversation's own picture is the only one it gives them.
    @Test fun oneToOneListingItsPersonTwiceWearsTheConversationsPicture() {
        val chat = ChatSummary(
            id = "google-direct:sample", title = "Sample Person", avatarUrl = "google-avatar:google-direct:sample",
            participants = listOf(ChatParticipant("a", "Sample Person"), ChatParticipant("b", "Sample Person"), ChatParticipant("me", "Me", isSelf = true)),
        )
        assertEquals("google-avatar:google-direct:sample", peopleOf(chat).first().face?.source)
    }

    // Listed twice, the person is the row with their number, so the conversation keeps its Call and Meet buttons.
    @Test fun oneToOneListingItsPersonTwiceKeepsTheirNumber() {
        val chat = ChatSummary(
            id = "google-direct:sample", title = "Sample Person",
            participants = listOf(ChatParticipant("a", "Sample Person", phone = "(555) 010-0199"), ChatParticipant("b", "Sample Person"), ChatParticipant("me", "Me", isSelf = true)),
        )
        assertEquals("(555) 010-0199", memberOf(chat)?.phone)
    }

    // One face that cannot be read gives way to the next: the conversation's picture first, then the person's own.
    @Test fun aLonePersonTriesTheConversationsPictureThenTheirOwn() {
        val chat = ChatSummary(id = "messenger:sample", title = "Sample", avatarUrl = "chat-picture",
            participants = listOf(ChatParticipant("a", "Sample", avatarUrl = "own-picture")))
        val face = peopleOf(chat).single().face!!
        assertEquals(listOf("chat-picture", "own-picture"), generateSequence(face) { it.next }.map { it.source }.toList())
    }

    // A group's snippet names nobody (Messenger's already begins "David: "): no sender, never the title's first name. A message that names its sender, or
    // a one-to-one's, keeps one.
    @Test fun aGroupSnippetHasNoSenderGuessedFromTheTitle() {
        val people = listOf(ChatParticipant("j", "Jeff Sample"), ChatParticipant("d", "David Sample"))
        val group = ChatSummary(id = "messenger:group", title = "Jeff Sample, David Sample", type = "group", participants = people)
        fun said(senderId: String, senderName: String? = null) = com.wrenchware.messages.protocol.ChatMessage(id = "m", chatId = group.id,
            senderId = senderId, senderName = senderName, timestamp = java.time.Instant.EPOCH, text = "David: Whatever", isOutgoing = false)
        val snippet = messageOf(said(""), group)!!
        assertEquals(null, snippet.sender)
        assertEquals("David: Whatever", com.wrenchware.messages.ui.common.previewOf(snippet, group = true))
        assertEquals("David", com.wrenchware.messages.ui.common.previewOf(messageOf(said("d"), group)!!, group = true).substringBefore(':'))
        // A snippet the server names (Google's previewSender) says who wrote it, as the message itself will once read.
        assertEquals("David", com.wrenchware.messages.ui.common.previewOf(messageOf(said("", "David"), group)!!, group = true).substringBefore(':'))
        assertEquals("Jeff Sample", messageOf(said(""), group.copy(type = "single", title = "Jeff Sample"))!!.sender?.name)
    }

    // A group wears its own picture when it has one, else up to four members' faces, each once and never this account's, placed as the PC places them.
    @Test fun aGroupShowsItsPictureOrUpToFourMembers() {
        val people = listOf("a", "b", "b", "c", "d", "e").map { ChatParticipant(it, "Person $it", avatarUrl = "face-$it") } + ChatParticipant("me", "Me", isSelf = true)
        val group = ChatSummary(id = "messenger:group", title = "Group", type = "group", avatarUrl = "group-picture", participants = people)
        assertEquals("group-picture", groupPictureOf(group)?.source)
        assertEquals(null, groupPictureOf(group.copy(type = "single")))
        val shown = com.wrenchware.messages.ui.common.GroupFaces.shown(peopleOf(group))
        assertEquals(listOf("a", "b", "c", "d"), shown.map { it.id })
        // Every face of every arrangement lies inside the avatar's square, and the circle drawn around them holds them all.
        for (count in 2..4) {
            val spots = com.wrenchware.messages.ui.common.GroupFaces.spots(count)
            assertEquals(count, spots.size)
            spots.forEach { assert(it.x - it.diameter / 2 >= 0f && it.x + it.diameter / 2 <= 1f && it.y - it.diameter / 2 >= 0f && it.y + it.diameter / 2 <= 1f) }
            assert(com.wrenchware.messages.ui.common.GroupFaces.reach(count) in 0.5f..0.6f)
        }
    }
}
