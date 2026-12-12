package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ChatSummary
import com.natvlabs.messagelink.protocol.FeedPosition
import com.natvlabs.messagelink.protocol.HistoryFeedResult
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** The rows the phone holds and where they stand in the server's feed (RowList), fed answers directly. */
class RowListTest {
    private fun row(id: String, title: String = id) = ChatSummary(id = id, title = title)
    private fun answer(vararg rows: ChatSummary, removed: List<String> = emptyList(), revision: String = "r1", reset: Boolean = false) =
        HistoryFeedResult(revision, reset, rows.toList(), removed)
    private fun listed() = RowList().apply { recalled(); listed() }

    @Test fun aLocalChangeNewerThanAPageWinsAndIsOwedARead() {
        val list = listed()
        val began = list.version()
        list.changedHere("a", row("a", "sent here"))
        val left = ArrayList<String>()
        list.take(answer(row("a", "older page"), row("b")), began, left::add)
        assertEquals("sent here", list["a"]?.title)
        assertEquals("b", list["b"]?.id)
        // The feed's revision moves past it: read as it is now.
        assertEquals(listOf("a"), list.owed())
        // Nor does a page read before a deletion here take the row away again, or bring it back.
        list.changedHere("b", null)
        list.take(answer(row("b"), removed = listOf("a")), began, left::add)
        assertNull(list["b"])
        assertEquals("sent here", list["a"]?.title)
        assertTrue(left.isEmpty())
    }

    @Test fun aRowReadBackGoesInUnlessChangedHereSince() {
        val list = listed()
        val asked = list.version()
        list.owe("a"); list.owe("b"); list.owe("c")
        list.changedHere("a", row("a", "here"))
        list.readBack("a", row("a", "read"), asked)
        list.readBack("b", row("b", "read"), asked)
        // Refused at the service: nothing more owed, nothing put in.
        list.readBack("c", null, asked)
        assertEquals("here", list["a"]?.title)
        assertEquals("read", list["b"]?.title)
        assertNull(list["c"])
        assertTrue(list.owed().isEmpty())
        // A read in order always goes in.
        list.readBack("a", row("a", "in order"), asked = null)
        assertEquals("in order", list["a"]?.title)
    }

    @Test fun aStartOverForgetsWhatItDidNotListUnlessChangedHereSince() {
        val list = listed()
        list.take(answer(row("a"), row("b"), row("c")), list.version()) {}
        val began = list.version()
        list.changedHere("c", row("c", "new chat"))
        val left = ArrayList<String>()
        list.take(answer(row("a"), reset = true), began, left::add)
        list.finish("r2", setOf("a"), began, left::add)
        assertEquals(listOf("a", "c"), list.keys.toList())
        assertEquals(listOf("b"), left)
        assertEquals("r2", list.revision)
    }

    @Test fun positionIsKeptOnlyWhileNoWholeReadIsOwed() {
        val list = RowList()
        list.changedHere("a", row("a"))
        assertNull("only the kept head is back", list.toKeep(emptyList()))
        list.recalled()
        list.acted(FeedPosition("e", 7))
        assertEquals(FeedPosition("e", 7), list.toKeep(emptyList())?.feed)
        list.want(RowList.Read.Whole)
        assertTrue(list.wholeOwed)
        assertNull(list.toKeep(emptyList())!!.feed)
        // A whole read asked for again while one runs: the one that ends first does not settle it.
        assertEquals(RowList.Read.Whole, list.nextRead())
        list.want(RowList.Read.Whole)
        list.listed()
        assertNull(list.toKeep(emptyList())!!.feed)
        assertEquals(RowList.Read.Whole, list.nextRead())
        assertNull(list.nextRead())
        list.listed()
        assertEquals(FeedPosition("e", 7), list.toKeep(listOf("r"))?.feed)
        // An event cut off owes a whole read again.
        list.cutOff()
        assertNull(list.toKeep(emptyList())!!.feed)
        assertEquals(RowList.Read.Whole, list.nextRead())
    }

    @Test fun whatIsOwedIsKeptWithReadsUnderWay() {
        val list = listed()
        list.owe("a")
        list.owe("b")
        assertEquals(listOf("a", "b", "c"), list.toKeep(listOf("b", "c"))?.owed)
        // A row that left owes no read.
        list.changedHere("a", null)
        assertEquals(listOf("b"), list.owed())
    }

    @Test fun aSkippedPushReadCommitsNothingAndHoldsNoLaterOneBack() {
        val list = listed()
        list.finish("r1", null, list.version()) {}
        // A push read from r1 whose first answer was not taken: its last answer commits nothing.
        list.take(answer(row("a")), list.version()) {}
        var version = list.pushRead()
        list.pushSkipped("r1", last = false)
        // A start-over that listed nothing: not taken, it forgets no row either.
        list.pushDone("r1", "r2", emptySet(), version) {}
        assertEquals("r1", list.revision)
        assertEquals(setOf("a"), list.keys)
        // One cut off before its last answer holds back no later read from the same place.
        version = list.pushRead()
        list.pushSkipped("r1", last = false)
        version = list.pushRead()
        list.take(answer(row("a")), version) {}
        list.pushDone("r1", "r2", null, version) {}
        assertEquals("r2", list.revision)
    }

    @Test fun aSkipFromNoRevisionIsNotNoSkip() {
        val list = listed()
        val version = list.pushRead()
        list.pushSkipped(null, last = false)
        list.pushDone(null, "r1", null, version) {}
        assertNull(list.revision)
        list.pushDone(null, "r1", null, list.pushRead()) {}
        assertEquals("r1", list.revision)
    }

    @Test fun theKeptHeadGivesWayToTheWholeCopyButNotToChangesHere() {
        val list = RowList()
        list.changedHere("fed", row("fed", "fed"))
        assertTrue(list.recall(Remembered(listOf(row("a"), row("gone"), row("fed", "kept"))), whole = false))
        assertTrue(list.recall(Remembered(listOf(row("a"), row("b")), listRevision = "r9", owed = listOf("b")), whole = true))
        assertEquals(setOf("fed", "a", "b"), list.keys)
        assertEquals("fed", list["fed"]?.title)
        assertEquals("r9", list.revision)
        list.recalled()
        list.listed()
        // A list read: nothing kept goes back in, nor its revision.
        assertTrue(!list.recall(Remembered(listOf(row("old")), listRevision = "r0"), whole = true))
        assertNull(list["old"])
        assertEquals("r9", list.revision)
    }
}
