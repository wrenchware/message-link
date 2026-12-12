package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.SharedChange
import com.natvlabs.messagelink.protocol.SharedPosition
import com.natvlabs.messagelink.protocol.SharedRow
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** The shared rows' replica taking the feed's commits, without a server. */
class ReplicaTest {
    private var asked = 0
    private val replica = Replica { _, _ -> asked++; throw java.io.IOException("no server here") }

    // A commit the replica already holds (a replay overlapping what a sync read) is taken as done: false would make the caller read the whole space again.
    @Test
    fun aCommitAlreadyHeldIsDone() = runBlocking {
        replica.seed(mapOf("a" to JsonPrimitive(1)), SharedPosition("e1", 5))
        assertTrue(replica.apply(SharedChange("e1", 5, listOf(SharedRow("a", 5, JsonPrimitive(9))))))
        assertTrue(replica.apply(SharedChange("e1", 3)))
        assertEquals("a held commit changes nothing", JsonPrimitive(1), replica["a"])
        assertTrue(replica.apply(SharedChange("e1", 6, listOf(SharedRow("a", 6, JsonPrimitive(2))))))
        assertEquals(JsonPrimitive(2), replica["a"])
        assertFalse("a gap is read again", replica.apply(SharedChange("e1", 8)))
        assertFalse("another space is read again", replica.apply(SharedChange("e2", 7)))
        assertEquals("nothing here asks the server", 0, asked)
    }

    // Each change to the rows moves the version on, so a view kept of them (LiveInbox.shared) is made again.
    @Test
    fun theVersionMovesWithTheRows() = runBlocking {
        replica.seed(emptyMap(), SharedPosition("e1", 1))
        val seeded = replica.version
        replica.putLocal("b", JsonPrimitive(true))
        assertTrue(replica.version > seeded)
        val (version, rows) = replica.versioned()
        assertEquals(replica.version, version)
        assertEquals(JsonPrimitive(true), rows["b"])
        replica.apply(SharedChange("e1", 2, listOf(SharedRow("c", 2, JsonPrimitive(3)))))
        assertTrue(replica.version > version)
    }

    // An inbox cache from before protocol 35 holds the server's refused sends as outbox:; they come back as refused:, rev and all, beside the rest unchanged.
    @Test
    fun theInboxCacheTakesTheRefusedName() = runBlocking {
        val digest = "A".repeat(64)
        replica.seed(mapOf("outbox:$digest" to JsonPrimitive(1), "draft:$digest" to JsonPrimitive(2)), SharedPosition("e1", 4), mapOf("outbox:$digest" to 3L, "draft:$digest" to 4L))
        assertEquals(JsonPrimitive(1), replica["refused:$digest"])
        assertEquals(3L, replica.rev("refused:$digest"))
        assertEquals(null, replica["outbox:$digest"])
        assertEquals(JsonPrimitive(2), replica["draft:$digest"])
        assertEquals(4L, replica.rev("draft:$digest"))
    }

    // A row that came by size is read under both names, so a reconnect to a server on the other side of 35 still finds it; the newest rev of the two answers.
    @Test
    fun aRefusedRowIsFetchedUnderBothNames() = runBlocking {
        val digest = "D".repeat(64)
        val asked = ArrayList<String>()
        val fetching = Replica { _, params ->
            val keys = params!!["keys"]!!.jsonArray.map { it.jsonPrimitive.content }
            asked += keys
            val rows = keys.mapNotNull { key ->
                when (key) {
                    "outbox:$digest" -> SharedRow(key, 7, JsonPrimitive(1))
                    "refused:$digest" -> SharedRow(key, 5, JsonPrimitive(0))
                    else -> null
                }
            }
            com.natvlabs.messagelink.protocol.WireJson.encodeToJsonElement(com.natvlabs.messagelink.protocol.StateGetResult.serializer(), com.natvlabs.messagelink.protocol.StateGetResult(rows))
        }
        val got = fetching.fetch(listOf("outbox:$digest", "draft:$digest"))
        assertEquals(setOf("refused:$digest", "outbox:$digest", "draft:$digest"), asked.toSet())
        assertEquals(SharedRow("refused:$digest", 7, JsonPrimitive(1)), got.single { it.key == "refused:$digest" })
        assertTrue("a key no server answered for has no row", got.single { it.key == "draft:$digest" }.deleted)
        assertEquals(2, got.size)
    }

    // A server below 35 names the refused sends outbox:: a row it writes and the tombstone of one it dismisses both land on this build's name.
    @Test
    fun anOlderServersRefusedRowsAreReadUnderTheNewName() = runBlocking {
        val digest = "B".repeat(64)
        replica.seed(mapOf("refused:$digest" to JsonPrimitive(1)), SharedPosition("e1", 4), mapOf("refused:$digest" to 3L))
        assertTrue(replica.apply(SharedChange("e1", 5, listOf(SharedRow("outbox:$digest", 5, deleted = true)))))
        assertEquals("the dismissal reached the cached row", null, replica["refused:$digest"])
        assertEquals(5L, replica.rev("refused:$digest"))
        assertTrue(replica.apply(SharedChange("e1", 6, listOf(SharedRow("outbox:${"C".repeat(64)}", 6, JsonPrimitive(2))))))
        assertEquals(JsonPrimitive(2), replica["refused:${"C".repeat(64)}"])
        assertEquals(null, replica["outbox:${"C".repeat(64)}"])
    }
}
