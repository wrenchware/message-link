package com.natvlabs.messagelink

import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Test

/** A batch of deletes (InboxStore.deleteMessages): asked one after another, and none asked once the inbox it was for has gone. */
class DeleteInTurnTest {
    @Test fun eachIsAskedAndTheRefusedAreCounted() = runBlocking {
        val asked = mutableListOf<String>()
        val tally = deleteInTurn(listOf("a", "b", "c"), still = { true }) { id -> asked += id; id != "b" }
        assertEquals(listOf("a", "b", "c"), asked)
        assertEquals(DeleteTally(failed = 1, notTried = 0), tally)
    }

    // The server forgotten after the first: the rest are not asked (the sample's path would have said each was deleted), and are counted apart.
    @Test fun theRestStopWhenTheInboxGoes() = runBlocking {
        var joined = true
        val asked = mutableListOf<String>()
        val tally = deleteInTurn(listOf("a", "b", "c"), still = { joined }) { id -> asked += id; joined = false; true }
        assertEquals(listOf("a"), asked)
        assertEquals(DeleteTally(failed = 0, notTried = 2), tally)
    }
}
