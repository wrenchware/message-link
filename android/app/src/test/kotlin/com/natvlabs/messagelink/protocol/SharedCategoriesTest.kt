package com.natvlabs.messagelink.protocol

import com.natvlabs.messagelink.live.AvatarRows
import com.natvlabs.messagelink.live.SharedView
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.io.File

/**
 * The phone's catalogue of shared rows ([SharedKeys.all]) is the PC's: the harness writes its own (SharedCategories.All) into
 * tests/MessageLink.ContractTests/Fixtures/shared-categories.json (ProtocolSharedCatalogChecks), and Test-Protocol.ps1 names the file.
 */
class SharedCategoriesTest {
    @Test
    fun catalogueIsThePcs() {
        val path = System.getenv("MESSAGES_CATEGORY_FIXTURE")
        assumeTrue("MESSAGES_CATEGORY_FIXTURE names no fixture; run android/Test-Protocol.ps1", path != null)
        val pc = Json.parseToJsonElement(File(path!!).readText()).jsonObject.getValue("categories").jsonArray.map { entry ->
            val fields = entry.jsonObject
            SharedCategory(
                category = fields.getValue("category").jsonPrimitive.content,
                row = fields.getValue("row").jsonPrimitive.contentOrNull,
                since = fields.getValue("since").jsonPrimitive.int,
                compareAndSet = fields.getValue("policy").jsonPrimitive.content == "compareAndSet",
                hostOwned = fields.getValue("hostOwned").jsonPrimitive.booleanOrNull == true,
            )
        }
        val order = compareBy<SharedCategory>({ it.category }, { it.row ?: "" })
        assertEquals(pc.sortedWith(order), SharedKeys.all.sortedWith(order))
    }

    /**
     * One row of each category as the PC or the server writes it (the fixture's rows), read by the phone's own reader. The phone reads no quick replies and
     * no draft owners.
     */
    @Test
    fun thePcsRowsReadHere() {
        val path = System.getenv("MESSAGES_CATEGORY_FIXTURE")
        assumeTrue("MESSAGES_CATEGORY_FIXTURE names no fixture; run android/Test-Protocol.ps1", path != null)
        val samples = Json.parseToJsonElement(File(path!!).readText()).jsonObject.getValue("rows").jsonArray.map { it.jsonObject }
        val rows: Map<String, JsonElement> = samples.associate { it.getValue("key").jsonPrimitive.content to it.getValue("value") }
        val read = samples.map { it.getValue("category").jsonPrimitive.content to it.getValue("row").jsonPrimitive.contentOrNull }.toSet()
        assertEquals(SharedKeys.all.map { it.category to it.row }.toSet(), read)
        val view = SharedView(rows, PROFILE)
        assertEquals(listOf(CHAT), view.pinnedOrder)
        assertNotNull(view.preference(CHAT, "Muted")?.until)
        assertEquals("Dad's cell", view.name("contact:google voice:p:dad"))
        assertNotNull(view.snooze(CHAT))
        assertEquals(listOf(CHAT, "google-voice:dad"), view.merges.single().members.map { it.id })
        assertEquals(listOf(CHAT), view.labels.assignments.keys.toList())
        assertTrue(CHAT in view.readHere)
        for (word in SharedKeys.PrivateReadingWords) assertFalse(word, view.readsPrivately(word))
        assertEquals("Pick up milk", view.draft(CHAT)?.text)
        assertEquals(listOf("notSent" to "late"), view.scheduled.map { it.second.state to it.second.reason })
        assertEquals(listOf("op-sample"), view.unsettled.map { it.operationId })
        assertEquals(listOf("repeat-sample"), view.repeats.map { it.second.id })
        assertTrue(view.avatar("chat:$CHAT") is AvatarRows.Choice.Photo)
        assertEquals(listOf("dad-m1"), view.saved(mapOf("google-direct:paired" to "google-direct:")).map { it.message.id })
    }

    @Test
    fun anEntryFilesKeysUnderItsOwnPrefix() {
        val key = SharedKeys.Snooze.keyOf("p", "chat")
        assertEquals(SharedKeys.keyOf("p", "snooze", "chat"), key)
        assertTrue(SharedKeys.Snooze.holds(key))
        assertFalse(SharedKeys.Snooze.holds("snoozed:" + key.removePrefix("snooze:")))
    }

    private companion object {
        const val PROFILE = "0A1B2C"
        const val CHAT = "google-direct:dad"
    }
}
