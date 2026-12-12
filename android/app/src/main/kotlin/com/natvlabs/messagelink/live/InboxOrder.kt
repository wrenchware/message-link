package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.Chat

/**
 * Where each conversation sits in the list: the PC's InboxOrder, held to the same table of cases (tests/MessageLink.ContractTests/Fixtures/inbox-order-cases.json,
 * InboxOrderTest), so the phone and the PC never list the same conversations differently. Pinned first, in the order the person gave them ([Chat.pinRank],
 * Int.MAX_VALUE when none was saved), then the conversation New chat opened, then the newest by the conversation list's time ([Chat.lastActivity], the time
 * the row shows) with none last, and equal times by id compared as plain characters. The messages this phone holds never place a row: the list can be
 * ahead of them or behind, and a send that did not go never moves it.
 */
object InboxOrder {
    /** [chats] in list order; [promoted] is the list id of the conversation New chat opened, while it stays first. */
    fun of(chats: List<Chat>, promoted: String?): List<Chat> =
        chats.sortedWith(compareByDescending<Chat> { it.pinned }.thenBy { if (it.pinned) it.pinRank else Int.MAX_VALUE }
            .thenByDescending { it.id == promoted }.thenByDescending(nullsFirst()) { it.lastActivity }.thenBy { it.id })
}
