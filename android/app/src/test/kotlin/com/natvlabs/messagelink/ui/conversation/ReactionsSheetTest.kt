package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.Person
import com.natvlabs.messagelink.model.ReactionBy
import com.natvlabs.messagelink.model.Service
import org.junit.Assert.assertEquals
import org.junit.Test
import java.time.LocalDateTime

class ReactionsSheetTest {
    private val sam = Person("sam", "Sam", 0)
    private val kim = Person("kim", "Kim", 0)

    private fun message(reactions: List<String>, by: List<ReactionBy>, id: String = "m") =
        Message(id, false, sam, Service.Messenger, null, Body.Text("hi"), LocalDateTime.of(2026, 11, 1, 12, 0).atZone(java.time.ZoneId.systemDefault()).toInstant(), reactions = reactions, reactedBy = by)

    @Test fun thisAccountComesFirst() {
        val rows = reactionRows(listOf(message(listOf("👍", "❤️"), listOf(ReactionBy("👍", sam), ReactionBy("❤️", null)))))
        assertEquals(listOf(null, sam), rows.map { it.person })
    }

    // A reaction just made shows on the bubble before the service says who made it; the sheet says the same.
    @Test fun oneJustMadeIsThisAccounts() {
        val rows = reactionRows(listOf(message(listOf("👍", "👍"), listOf(ReactionBy("👍", sam)))))
        assertEquals(listOf(null, sam), rows.map { it.person })
    }

    // One taken away has gone from the bubble: the sheet does not go on naming this account beside it.
    @Test fun oneJustTakenAwayIsGone() {
        val rows = reactionRows(listOf(message(listOf("👍"), listOf(ReactionBy("👍", null), ReactionBy("👍", sam)))))
        assertEquals(listOf(sam), rows.map { it.person })
    }

    // The photos behind "+N" have their reactions on the tile that shows them.
    @Test fun aTileListsThePhotosBehindIt() {
        val rows = reactionRows(listOf(message(listOf("👍"), listOf(ReactionBy("👍", sam))), message(listOf("🔥"), listOf(ReactionBy("🔥", kim)))))
        assertEquals(setOf("👍", "🔥"), rows.map { it.emoji }.toSet())
    }

    // A tile's earlier photo carries Kim's 👍 and a later one this account's: taking this account's away goes to the later photo alone,
    // never to the earlier one, where react() would add a 👍 of this account's to Kim's photo.
    @Test fun takingOneAwayGoesToTheMessageItIsOn() {
        val theirs = message(listOf("👍"), listOf(ReactionBy("👍", kim)), id = "first")
        val mine = message(listOf("👍"), listOf(ReactionBy("👍", null)), id = "second")
        val removable = mapOf("first" to emptySet(), "second" to setOf("👍"))
        val placed = reactionRowsOn(listOf(theirs, mine))
        val own = placed.single { it.second.person == null }
        assertEquals("second", own.first)
        assertEquals(listOf("second"), placed.filter { (id, row) -> canRemoveReaction(id, row, removable) }.map { it.first })
        // Offered on the other photo only (the service lists a 👍 there to take away): this account's row here is still not removable through it.
        assertEquals(false, canRemoveReaction("second", own.second, mapOf("first" to setOf("👍"))))
    }

    @Test fun filtersCountEachEmojiCommonestFirst() {
        val rows = listOf(ReactionBy("❤️", sam), ReactionBy("👍", kim), ReactionBy("👍", null))
        assertEquals(listOf("👍" to 2, "❤️" to 1), reactionFilters(rows))
    }
}
