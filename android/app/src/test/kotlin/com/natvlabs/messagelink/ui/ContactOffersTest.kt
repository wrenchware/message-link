package com.natvlabs.messagelink.ui

import com.natvlabs.messagelink.model.Chat
import com.natvlabs.messagelink.model.Member
import com.natvlabs.messagelink.model.Service
import org.junit.Assert.assertEquals
import org.junit.Test

// Synthetic numbers and names only.
class ContactOffersTest {
    private fun chat(title: String, vararg members: Member, group: Boolean = false, callOnly: List<Member> = emptyList()) =
        Chat(id = "chat", title = title, people = emptyList(), members = members.toList(), group = group, callOnly = callOnly, messages = emptyList())

    /** A merge member named in Message Link is offered, with that name for the form, though the merge itself is not named. */
    @Test fun aNamedMemberOfAMergeIsOfferedWithItsName() {
        val merge = chat(
            "Synthetic merged",
            Member(Service.GoogleMessages, chatId = "a", title = "Given first", phone = "+1 555 010 0001", customName = true),
            Member(Service.GoogleVoice, chatId = "b", title = "Synthetic Person", phone = "+15550100002"),
            Member(Service.GoogleVoice, chatId = "c", title = "(555) 010-0003", phone = "5550100003"),
            Member(Service.Messenger, chatId = "d", title = "Synthetic Person"),
        )
        assertEquals(listOf(ContactOffer("+1 555 010 0001", "Given first"), ContactOffer("5550100003", null)), contactOffers(merge))
    }

    /** One number in two members, only the second named: offered once, with the name. */
    @Test fun aSharedNumberKeepsTheNameEitherMemberWasGiven() {
        val merge = chat(
            "Synthetic merged",
            Member(Service.GoogleMessages, chatId = "a", title = "5550100001", phone = "5550100001"),
            Member(Service.GoogleVoice, chatId = "b", title = "42", phone = "+15550100001", customName = true),
        )
        assertEquals(listOf(ContactOffer("+15550100001", "42")), contactOffers(merge))
    }

    @Test fun aNamedOneToOneFillsTheFormWithItsName() {
        val named = chat("Given name", Member(Service.GoogleMessages, chatId = "a", title = "Given name", phone = "+15550100001", customName = true))
        assertEquals(listOf(ContactOffer("+15550100001", "Given name")), contactOffers(named))
    }

    @Test fun oneNumberWrittenTwoWaysIsOfferedOnceAndAGroupNever() {
        val twice = chat(
            "Synthetic merged",
            Member(Service.GoogleMessages, chatId = "a", title = "5550100001", phone = "5550100001"),
            Member(Service.GoogleVoice, chatId = "b", title = "+1 555-010-0001", phone = "+1 555-010-0001"),
        )
        assertEquals(listOf(ContactOffer("5550100001", null)), contactOffers(twice))
        val group = chat("5550100001", Member(Service.GoogleMessages, chatId = "a", title = "5550100001", phone = "5550100001"), group = true)
        assertEquals(emptyList<ContactOffer>(), contactOffers(group))
    }
}
