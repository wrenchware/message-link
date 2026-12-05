package com.wrenchware.messages.live

import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.time.Instant
import java.time.LocalDateTime
import java.time.ZoneOffset

/**
 * The phone's list order held to the PC's table of cases (tests/MessageLink.ContractTests/Fixtures/inbox-order-cases.json, which the harness's
 * InboxOrderChecks holds the PC's InboxOrder to): the same conversations come out in the same order on both.
 */
class InboxOrderTest {
    @Test
    fun theTableOfCasesGivesThePcsOrder() {
        // Gradle runs unit tests from the app module's folder.
        val file = File("../../tests/MessageLink.ContractTests/Fixtures/inbox-order-cases.json")
        val cases = Json.parseToJsonElement(file.readText()).jsonObject.getValue("cases").jsonArray.map { it.jsonObject }
        assertTrue("the table is there", cases.size >= 10)
        for (case in cases) {
            val name = case.getValue("name").jsonPrimitive.content
            val rows = case.getValue("rows").jsonArray.map { it.jsonObject }.map { row ->
                val time = row.getValue("time")
                InboxOrder.Place(row.getValue("id").jsonPrimitive.content, row["pinned"]?.jsonPrimitive?.boolean ?: false,
                    row["pinRank"]?.jsonPrimitive?.int ?: Int.MAX_VALUE,
                    if (time is JsonNull) null else LocalDateTime.ofInstant(Instant.parse(time.jsonPrimitive.content), ZoneOffset.UTC))
            }
            val promoted = case["promoted"]?.jsonPrimitive?.content
            val expect = case.getValue("expect").jsonArray.map { it.jsonPrimitive.content }
            assertEquals(name, expect, InboxOrder.of(rows, promoted) { it }.map { it.id })
        }
    }
}
