package com.wrenchware.messages.live

import com.wrenchware.messages.model.Chat
import java.time.Instant

/**
 * Where each conversation sits in the list: the PC's InboxOrder, held to the same table of cases (tests/MessageLink.ContractTests/Fixtures/inbox-order-cases.json,
 * InboxOrderTest), so the phone and the PC never list the same conversations differently. Pinned first, in the order the person gave them ([Chat.pinRank],
 * Int.MAX_VALUE when none was saved), then the conversation New chat opened, then the newest activity first with none last, and equal times by id compared as
 * plain characters.
 */
object InboxOrder {
    private class Place(val chat: Chat, val time: Instant?)

    /** [chats] in list order; [promoted] is the list id of the conversation New chat opened, while it stays first. */
    fun of(chats: List<Chat>, promoted: String?): List<Chat> {
        val order = compareByDescending<Place> { it.chat.pinned }.thenBy { if (it.chat.pinned) it.chat.pinRank else Int.MAX_VALUE }
            .thenByDescending { it.chat.id == promoted }.thenByDescending(nullsFirst()) { it.time }.thenBy { it.chat.id }
        // Each conversation's activity worked out once, not at every comparison: it looks through the messages.
        return chats.map { Place(it, it.activity) }.sortedWith(order).map { it.chat }
    }
}
