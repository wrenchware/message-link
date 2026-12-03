package com.wrenchware.messages.live

import com.wrenchware.messages.protocol.ChatParticipant
import com.wrenchware.messages.protocol.ChatSummary
import com.wrenchware.messages.protocol.Methods
import com.wrenchware.messages.protocol.RowJson
import com.wrenchware.messages.protocol.SharedKeys
import com.wrenchware.messages.protocol.SharedRow
import com.wrenchware.messages.protocol.SharedWriteResult
import com.wrenchware.messages.protocol.StateGetParams
import com.wrenchware.messages.protocol.StateGetResult
import com.wrenchware.messages.protocol.StatePutParams
import com.wrenchware.messages.protocol.StatePutResult
import com.wrenchware.messages.protocol.WireJson
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant

/** Mark as read from a notification or the car clears the mark as unread and the reminder, as reading in the open inbox does. */
class ReadClearsTest {
    private val now = Instant.parse("2026-11-26T12:00:00Z")
    private val me = "sample"

    private fun chat(id: String, network: String, person: String) = ChatSummary(
        id = id, accountId = network, title = person, network = network, type = "single", lastActivity = now,
        participants = listOf(ChatParticipant(person, person, isSelf = false), ChatParticipant("me", "Me", isSelf = true)), participantCount = 2,
    )

    private val momTexts = chat("google-direct:mom", "Google Messages", "p:mom")
    private val momMessenger = chat("messenger:mom", "Messenger", "p:mom")
    private val dad = chat("google-direct:dad", "Google Messages", "p:dad")
    private val chats = listOf(momTexts, momMessenger, dad).associateBy { it.id }
    private val merge = "merged:00112233445566778899aabbccddeeff"
    private val mergesKey = SharedKeys.keyOf(me, SharedKeys.Merges, SharedKeys.MergesRow)
    private fun marked(id: String) = PreferenceRows.key(me, id, "MarkedUnread")
    private fun snoozed(id: String) = PreferenceRows.snoozeKey(me, id)

    private fun mergedRow(fields: Map<String, JsonElement>): JsonElement {
        val made = MergeEdits.create(null, merge, "Mom", listOf(momTexts, momMessenger).map(MergeEdits::snapshot))
        return MergeEdits.set(made, merge, fields, now)
    }

    /**
     * Answers state.get and state.put as the server's store does: a write with ifRev only while the row is at that rev, else "conflict" with the row.
     * [before] runs ahead of each conditional put, as another device writing first.
     */
    private class Store(seed: Map<String, JsonElement>) {
        val rows = HashMap<String, Pair<Long, JsonElement?>>().apply { seed.forEach { (k, v) -> put(k, 1L to v) } }
        var before: (Store) -> Unit = {}
        var conditional = 0

        fun value(key: String) = rows[key]?.second

        fun write(key: String, value: JsonElement?) {
            val rev = rows[key]?.first ?: 0
            rows[key] = rev + 1 to value
        }

        val call = ReadClears.Call { method, params, _ ->
            when (method) {
                Methods.StateGet -> {
                    val keys = WireJson.decodeFromJsonElement(StateGetParams.serializer(), params).keys
                    WireJson.encodeToJsonElement(StateGetResult.serializer(), StateGetResult(keys.mapNotNull { k ->
                        rows[k]?.let { (rev, v) -> SharedRow(k, rev, v, v == null) }
                    }))
                }
                Methods.StatePut -> {
                    val put = WireJson.decodeFromJsonElement(StatePutParams.serializer(), params)
                    val results = put.writes.map { w ->
                        if (w.ifRev != null) { conditional++; before(this) }
                        val (rev, v) = rows[w.key] ?: (0L to null)
                        if (w.ifRev != null && w.ifRev != rev) SharedWriteResult(w.key, "conflict", current = SharedRow(w.key, rev, v, v == null))
                        else { rows[w.key] = rev + 1 to w.value; SharedWriteResult(w.key, "written", rev + 1) }
                    }
                    WireJson.encodeToJsonElement(StatePutResult.serializer(), StatePutResult(results.maxOf { it.rev }, results))
                }
                else -> error("unexpected $method")
            }
        }
    }

    private fun mergeOf(store: Store): MergeRow =
        RowJson.decodeFromJsonElement(ListSerializer(MergeRow.serializer()), store.value(mergesKey)!!).single { it.id == merge }

    private fun isOff(store: Store, key: String) = RowJson.decodeFromJsonElement(PreferenceRow.serializer(), store.value(key)!!).value == false

    @Test
    fun aConversationReadLosesItsMarkAndReminder() = runBlocking {
        val store = Store(mapOf(
            marked(dad.id) to PreferenceRows.on(),
            snoozed(dad.id) to PreferenceRows.snooze(me, dad.id, now.plusSeconds(3600)),
            // Another conversation's mark stays.
            marked(momTexts.id) to PreferenceRows.on(),
        ))
        val outcome = ReadClears.clear(store.call, me, chats, dad.id, now)
        assertEquals(ReadClears.Outcome(2), outcome)
        assertTrue(isOff(store, marked(dad.id)))
        assertNull(store.value(snoozed(dad.id)))
        assertFalse(isOff(store, marked(momTexts.id)))
        assertEquals(0, store.conditional)
    }

    @Test
    fun nothingMarkedWritesNothing() = runBlocking {
        val store = Store(mapOf(marked(dad.id) to PreferenceRows.off(), mergesKey to mergedRow(emptyMap())))
        assertEquals(ReadClears.Outcome(0), ReadClears.clear(store.call, me, chats, dad.id, now))
        assertEquals(1L, store.rows[marked(dad.id)]!!.first)
        assertEquals(1L, store.rows[mergesKey]!!.first)
    }

    /** A member's notification read clears the whole merge: its own fields and reminder, and each member's mark, so the merge is no longer bold. */
    @Test
    fun aMembersReadClearsTheWholeMerge() = runBlocking {
        val store = Store(mapOf(
            mergesKey to mergedRow(mapOf("MarkedUnread" to JsonPrimitive(true), "SnoozedUntil" to JsonPrimitive(now.plusSeconds(60).toString()))),
            snoozed(merge) to PreferenceRows.snooze(me, merge, now.plusSeconds(60)),
            marked(momMessenger.id) to PreferenceRows.on(),
        ))
        val outcome = ReadClears.clear(store.call, me, chats, momTexts.id, now)
        assertEquals(ReadClears.Outcome(3), outcome)
        val row = mergeOf(store)
        assertFalse(row.markedUnread)
        assertNull(row.snoozedUntil)
        assertNull(store.value(snoozed(merge)))
        assertTrue(isOff(store, marked(momMessenger.id)))
    }

    /** Another device wrote the merges row first: the clear is made again over its row, keeping what it wrote. */
    @Test
    fun aLostMergeWriteIsMadeAgainOverTheNewerRow() = runBlocking {
        val store = Store(mapOf(mergesKey to mergedRow(mapOf("MarkedUnread" to JsonPrimitive(true)))))
        var once = true
        store.before = { s ->
            if (once) {
                once = false
                s.write(mergesKey, MergeEdits.set(s.value(mergesKey), merge, mapOf("Pinned" to JsonPrimitive(true)), Instant.parse("2026-11-26T12:00:00Z")))
            }
        }
        assertEquals(ReadClears.Outcome(1), ReadClears.clear(store.call, me, chats, merge, now))
        assertEquals(2, store.conditional)
        val row = mergeOf(store)
        assertFalse(row.markedUnread)
        assertTrue(row.pinned)
    }

    /** Losing every time, it stops after the inbox writer's replays and is let go, never sent later. */
    @Test
    fun aMergeRowThatKeepsMovingIsLetGo() = runBlocking {
        val store = Store(mapOf(mergesKey to mergedRow(mapOf("MarkedUnread" to JsonPrimitive(true)))))
        var n = 0
        store.before = { s -> s.write(mergesKey, MergeEdits.set(s.value(mergesKey), merge, mapOf("Title" to JsonPrimitive("Mom ${n++}")), now)) }
        assertEquals(ReadClears.Outcome(0, "busy"), ReadClears.clear(store.call, me, chats, momTexts.id, now))
        assertEquals(SharedWriter.REPLAYS + 1, store.conditional)
        assertTrue(mergeOf(store).markedUnread)
    }

    /** Another device cleared it or took the merge apart meanwhile: nothing more is written. */
    @Test
    fun aMergeClearedElsewhereIsDone() = runBlocking {
        val store = Store(mapOf(mergesKey to mergedRow(mapOf("MarkedUnread" to JsonPrimitive(true)))))
        store.before = { s -> if (s.conditional == 1) s.write(mergesKey, mergedRow(mapOf("MarkedUnread" to JsonPrimitive(false)))) }
        assertEquals(ReadClears.Outcome(0), ReadClears.clear(store.call, me, chats, merge, now))
        assertEquals(1, store.conditional)

        val apart = Store(mapOf(mergesKey to mergedRow(mapOf("MarkedUnread" to JsonPrimitive(true)))))
        apart.before = { s -> if (s.conditional == 1) s.write(mergesKey, JsonArray(emptyList())) }
        assertEquals(ReadClears.Outcome(0, "merge_gone"), ReadClears.clear(apart.call, me, chats, merge, now))
    }

    /** The open inbox's rule: a run-out reminder is left, a merge's own reminder row goes whenever the merge names one. */
    @Test
    fun thePlanIsTheInboxsRule() {
        val rows = mapOf(
            snoozed(dad.id) to PreferenceRows.snooze(me, dad.id, now.minusSeconds(60)),
            marked(dad.id) to PreferenceRows.on(),
        )
        val plan = ReadClears.plan(SharedView(rows, me), me, dad.id, null, listOf(dad.id), now)
        assertEquals(listOf(marked(dad.id)), plan.off)
        assertEquals(emptyList<String>(), plan.unsnooze)
        assertTrue(plan.mergeFields.isEmpty())

        val group = RowJson.decodeFromJsonElement(ListSerializer(MergeRow.serializer()), mergedRow(mapOf("SnoozedUntil" to JsonPrimitive(now.minusSeconds(5).toString())))).single()
        val merged = ReadClears.plan(SharedView(emptyMap(), me), me, merge, group, listOf(momTexts.id, momMessenger.id), now)
        assertEquals(listOf(snoozed(merge)), merged.unsnooze)
        assertEquals(mapOf<String, JsonElement>("SnoozedUntil" to JsonNull), merged.mergeFields)
        assertTrue(merged.off.isEmpty())
    }
}
