package com.wrenchware.messages.live

import java.time.LocalDateTime

/**
 * Where each conversation sits in the list: the PC's InboxOrder, held to the same table of cases (tests/MessageLink.ContractTests/Fixtures/inbox-order-cases.json,
 * InboxOrderTest), so the phone and the PC never list the same conversations differently. Pinned first, in the order the person gave them ([Place.pinRank],
 * Int.MAX_VALUE when none was saved), then the conversation New chat opened, then the newest activity first with none last, and equal times by id compared as
 * plain characters.
 */
object InboxOrder {
    class Place(val id: String, val pinned: Boolean, val pinRank: Int, val time: LocalDateTime?)

    /** [rows] in list order; [promoted] is the list id of the conversation New chat opened, while it stays first. */
    fun <T> of(rows: List<T>, promoted: String?, place: (T) -> Place): List<T> {
        val order = compareByDescending<Place> { it.pinned }.thenBy { if (it.pinned) it.pinRank else Int.MAX_VALUE }
            .thenByDescending { it.id == promoted }.thenByDescending(nullsFirst()) { it.time }.thenBy { it.id }
        // Each row's place worked out once, not at every comparison.
        return rows.map { it to place(it) }.sortedWith(compareBy(order) { it.second }).map { it.first }
    }
}
