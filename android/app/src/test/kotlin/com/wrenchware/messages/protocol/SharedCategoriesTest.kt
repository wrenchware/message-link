package com.wrenchware.messages.protocol

import kotlinx.serialization.json.Json
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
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

    @Test
    fun anEntryFilesKeysUnderItsOwnPrefix() {
        val key = SharedKeys.Snooze.keyOf("p", "chat")
        assertEquals(SharedKeys.keyOf("p", "snooze", "chat"), key)
        assertTrue(SharedKeys.Snooze.holds(key))
        assertFalse(SharedKeys.Snooze.holds("snoozed:" + key.removePrefix("snooze:")))
    }
}
