package com.wrenchware.messages.live

import com.wrenchware.messages.protocol.ChatParticipant
import com.wrenchware.messages.protocol.ChatSummary
import org.junit.Assert.*
import org.junit.Test
import java.time.Instant

class MergeSuggestionsTest {
    private fun person(id: String, name: String, network: String = "Messenger", account: String = "account", phone: String? = null) = ChatSummary(
        id = id, title = name, network = network, accountId = account, participants = listOf(ChatParticipant(id = "person:$id", displayName = name, phone = phone)),
    )
    private fun find(anchor: List<ChatSummary>, vararg rows: ChatSummary) = MergeSuggestions.find(anchor, MergeSuggestions.candidates(anchor, rows.toList(), emptySet()))

    @Test fun phoneBeatsNamesAndNormalizesCountryAndPunctuation() {
        val a = person("a", "Alex Reed", "Google Messages", phone = "+1 (202) 555-0100")
        val phone = person("b", "Old contact", "Google Voice", phone = "202.555.0100")
        val name = person("c", "Alex Reed", "Instagram")
        assertEquals(listOf("b", "c"), find(listOf(a), name, phone).map { it.chat.id })
        assertEquals(MergeMatch.SamePhone, find(listOf(a), phone).single().kind)
        assertNull(MergeSuggestions.phoneKey("12345"))
    }

    @Test fun namesUseAccentsAnnotationsNicknamesAndConservativeTypos() {
        assertEquals(MergeMatch.SameName, find(listOf(person("a", "Dr. José O’Brien (work)")), person("b", "Jose OBrien", "Instagram")).single().kind)
        assertEquals(MergeMatch.SimilarName, find(listOf(person("a", "Robert Thompson")), person("b", "Bob Thomson", "Instagram")).single().kind)
        assertTrue(find(listOf(person("a", "Christopher Reed")), person("b", "Christine Reed", "Instagram")).isEmpty())
        assertTrue(find(listOf(person("a", "Al")), person("b", "Alex Reed", "Instagram")).isEmpty())
        assertTrue(find(listOf(person("a", "Alex Reed")), person("b", "Alex Ryan", "Instagram")).isEmpty())
    }

    @Test fun sameServiceNamesakesAreNotSuggestedButOtherAccountsAre() {
        val a = person("a", "Alex Reed")
        assertTrue(find(listOf(a), person("b", "Alex Reed")).isEmpty())
        assertEquals("c", find(listOf(a), person("c", "Alex Reed", account = "other")).single().chat.id)
    }

    @Test fun groupsSpamOwnRowsAndAlreadyMergedRowsAreExcluded() {
        val a = person("a", "Alex Reed")
        val good = person("good", "Alex Reed", "Instagram")
        val rows = listOf(a, good, good.copy(id = "group", type = "group"), good.copy(id = "spam", isSpam = true),
            good.copy(id = "self", participants = listOf(ChatParticipant(displayName = "Alex Reed", isSelf = true))), good.copy(id = "taken"))
        assertEquals(listOf("good"), MergeSuggestions.candidates(listOf(a), rows, setOf("taken")).map { it.id })
    }

    @Test fun selfAndHiddenGoogleRcsParticipantsSupplyNeitherNamesNorPhones() {
        val a = person("a", "Alex Reed", "Google Messages", phone = "2025550100").copy(participants = listOf(
            ChatParticipant(displayName = "My Own Name", isSelf = true, phone = "2025550199"),
            ChatParticipant(displayName = "Hidden Viewer"), ChatParticipant(displayName = "Alex Reed", phone = "2025550100")))
        assertTrue(find(listOf(a), person("b", "My Own Name", "Google Voice", phone = "2025550199"), person("c", "Hidden Viewer", "Instagram")).isEmpty())
        // A numeric Meta id is never interpreted as a phone number.
        assertTrue(find(listOf(a), person("2025550100", "Different Person", "Instagram")).isEmpty())
    }

    @Test fun anyMergeMemberCanSuggestAndOnlyFiveHintsAreRanked() {
        val anchor = listOf(person("a", "Alex Reed"), person("b", "Robert Smith", "Instagram"))
        val rows = (1..7).map { person("c$it", "Bob Smith", "Google Voice", "voice$it").copy(lastActivity = Instant.ofEpochSecond(it.toLong())) }
        assertEquals(listOf("c7", "c6", "c5", "c4", "c3"), find(anchor, *rows.toTypedArray()).map { it.chat.id })
    }

    @Test fun duplicateVoiceCallsOfferOnlyNewestAndAnchorsOwnHistoryNeverAppears() {
        val voice = person("v", "Alex Reed", "Google Voice")
        val call = voice.copy(id = "call", isCallHistory = true, lastActivity = Instant.ofEpochSecond(1))
        val newer = call.copy(id = "newer", lastActivity = Instant.ofEpochSecond(2))
        assertEquals(listOf("newer"), MergeSuggestions.candidates(listOf(person("a", "Alex Reed")), listOf(call, newer), emptySet()).map { it.id })
        assertTrue(MergeSuggestions.candidates(listOf(voice), listOf(call, newer), emptySet()).isEmpty())
    }

    @Test fun differentNumbersWarnButMissingNumbersAndShortCodesDoNot() {
        val a = person("a", "Alex Reed", "Google Messages", phone = "2025550100")
        val b = person("b", "Alex Reed", "Google Voice", phone = "2025550199")
        assertTrue(MergeSuggestions.phonesDiffer(listOf(a, b)))
        assertFalse(MergeSuggestions.phonesDiffer(listOf(a, b.copy(participants = emptyList()))))
        assertFalse(MergeSuggestions.phonesDiffer(listOf(a, person("short", "Code", "Google Voice", phone = "12345"))))
    }
}
