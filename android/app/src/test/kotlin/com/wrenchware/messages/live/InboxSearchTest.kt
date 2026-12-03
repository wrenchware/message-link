package com.wrenchware.messages.live

import com.wrenchware.messages.model.*
import com.wrenchware.messages.protocol.*
import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Test
import java.time.Instant
import java.time.LocalDateTime

class InboxSearchTest {
    private fun message(id: String, body: Body, service: Service = Service.Messenger, chatId: String? = null) = Message(
        id, false, null, service, null, body, LocalDateTime.of(2026, 10, 18, 10, 0), chatId = chatId)
    private fun chat(id: String = "messenger:a", messages: List<Message> = emptyList()) = Chat(id, "José Reed", emptyList(), listOf(Member(Service.Messenger, chatId = id)), messages = messages)
    private fun hit(id: String, chatId: String = "messenger:a") = SearchHit(ChatSummary(id = chatId, title = "Server name"),
        ChatMessage(id = id, chatId = chatId, text = "Café reservation", timestamp = Instant.parse("2026-10-17T12:00:00Z")))

    @Test fun matchesWordsInAnyOrderAccentsUsernamesAndFormattedNumbers() {
        assertTrue(SearchText.matches("rest caf", listOf("Café restaurant")))
        assertFalse(SearchText.matches("rest missing", listOf("Café restaurant")))
        assertTrue(SearchText.names(chat().copy(searchNames = listOf("jose_work")), "work jos"))
        assertTrue(SearchText.names(chat().copy(searchPhones = listOf("+1 (202) 555-0100")), "202-555"))
        assertFalse(SearchText.names(chat(), "123456"))
        assertTrue(SearchText.matches("🎉", listOf("See you 🎉")))
    }

    @Test fun searchesAllWrittenBodyTypesAndRespectsServiceInsideMerge() = runBlocking {
        val bodies = listOf(Body.Text("reservation"), Body.Photo(0, caption = "reservation"), Body.Link("", "reservation", "example", 0),
            Body.File("reservation.pdf", 1), Body.Code("reservation", "1234"), Body.Call(CallKind.Voicemail, "", "reservation"))
        val rows = bodies.mapIndexed { i, body -> message("m$i", body) } + message("instagram", Body.Text("reservation"), Service.Instagram)
        val merge = chat("merged:a", rows).copy(members = listOf(Member(Service.Messenger), Member(Service.Instagram)))
        assertEquals(6, InboxSearch.messages(listOf(merge), "res", InboxView.All, Service.Messenger, emptyList()).size)
    }

    @Test fun archivedIsSearchableFromAllButSpamRequiresItsOwnView() = runBlocking {
        val archived = chat(messages = listOf(message("m", Body.Text("reservation")))).copy(archived = true)
        assertFalse(InboxSearch.inView(archived, InboxView.All, false))
        assertEquals(1, InboxSearch.messages(listOf(archived), "res", InboxView.All, null, emptyList()).size)
        assertTrue(InboxSearch.messages(listOf(archived.copy(spam = true)), "res", InboxView.All, null, emptyList()).isEmpty())
        assertEquals(1, InboxSearch.messages(listOf(archived.copy(spam = true)), "res", InboxView.Spam, null, emptyList()).size)
    }

    @Test fun serverHitsMapToMergeAndLoadedEditedOrDeletedRowsWin() = runBlocking {
        val merge = chat("merged:a", listOf(message("edited", Body.Text("different"), chatId = "messenger:a"),
            message("deleted", Body.Text("removed"), chatId = "messenger:a").copy(note = true))).copy(sourceChatIds = listOf("messenger:a"))
        val hits = listOf(hit("old"), hit("old"), hit("edited"), hit("deleted"), hit("hidden").let { it.copy(message = it.message!!.copy(isHidden = true)) })
        val found = InboxSearch.messages(listOf(merge), "reservation", InboxView.All, null, hits)
        assertEquals(listOf("old"), found.map { it.message.id })
        assertEquals("merged:a", found.single().chat.id)
        assertEquals("messenger:a", found.single().message.chatId)
    }

    @Test fun serverCanFindAConversationNeverLoadedOnPhone() = runBlocking {
        val results = InboxSearch.messages(emptyList(), "reservation", InboxView.All, null, listOf(hit("old")))
        assertEquals("messenger:a", results.single().chat.id)
        assertNotNull(results.single().source)
    }

    @Test fun voicemailTranscriptsRemainSearchableWhenProviderCallsThemSystemRows() = runBlocking {
        val voicemail = message("vm", Body.Call(CallKind.Voicemail, "", "Café reservation"), Service.GoogleVoice).copy(note = true)
        assertEquals(1, InboxSearch.messages(listOf(chat(messages = listOf(voicemail))), "caf res", InboxView.All, null, emptyList()).size)
    }

    @Test fun aSendKeptUnderItsOriginalRowIdDoesNotAppearTwice() = runBlocking {
        val local = message("local-row", Body.Text("reservation"), chatId = "messenger:a").copy(sourceId = "provider-id")
        val results = InboxSearch.messages(listOf(chat(messages = listOf(local))), "res", InboxView.All, null, listOf(hit("provider-id")))
        assertEquals(listOf("local-row"), results.map { it.message.id })
    }
}
