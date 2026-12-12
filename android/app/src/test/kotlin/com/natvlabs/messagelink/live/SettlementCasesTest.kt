package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.OpState
import com.natvlabs.messagelink.protocol.OpStatus
import com.natvlabs.messagelink.protocol.ProtocolError
import com.natvlabs.messagelink.protocol.SendReceipt
import com.natvlabs.messagelink.protocol.WireJson
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File

/**
 * The window's cases for how the server's journal settles an operation whose answer was lost (Fixtures/settlement-cases.json), written by the harness's
 * SettlementCasesChecks: the phone's Journal gives the same verdicts, so a change to either side's rule fails until both agree. Gradle runs unit tests from
 * the module's folder (android/app).
 */
class SettlementCasesTest {
    private fun JsonElement?.text() = if (this == null || this is JsonNull) null else jsonPrimitive.contentOrNull

    private fun status(case: JsonObject): OpStatus {
        val error = case["error"] as? JsonObject
        return OpStatus(
            when (case["state"].text()) { "done" -> OpState.Done; "failed" -> OpState.Failed; "running" -> OpState.Running; else -> OpState.Unknown },
            if (case["result"]!!.jsonPrimitive.boolean) WireJson.encodeToJsonElement(SendReceipt.serializer(), SendReceipt("google-direct:cases", "m1")) else null,
            error?.let {
                ProtocolError(it["code"].text()!!, "Synthetic refusal", done = it["done"]!!.jsonPrimitive.boolean, outcomeUnknown = it["outcomeUnknown"]!!.jsonPrimitive.boolean)
            },
        )
    }

    private fun Journaled.word() = when (this) {
        is Journaled.Done -> "done"
        is Journaled.Refused -> "failed"
        Journaled.Unknown -> "unknown"
    }

    @Test
    fun settlesEveryCaseAsTheWindowDoes() = runBlocking {
        val file = File("../../tests/MessageLink.ContractTests/Fixtures/settlement-cases.json")
        assertTrue("the fixture settlement-cases.json is missing", file.isFile)
        val cases = Json.parseToJsonElement(file.readText()).jsonObject["cases"]!!.jsonArray
        assertTrue(cases.size > 15)
        for (element in cases) {
            val case = element.jsonObject
            val name = case["name"].text()
            val status = status(case)
            when (val verdict = case["verdict"].text()) {
                // Asked again on the caller's schedule: the answer after it is the one taken.
                "waits" -> {
                    var asked = 0
                    val said = Journal({ asked++; if (asked == 1) status else OpStatus(OpState.Done) }, {}).ask("op", listOf(0L, 1L))
                    assertEquals("case $name", "done", said.word())
                    assertEquals("case $name, asked again", 2, asked)
                }
                else -> {
                    val said = status.journaled()
                    assertEquals("case $name", verdict, said.word())
                    if (case["result"]!!.jsonPrimitive.boolean) assertEquals("case $name, its answer", "m1", (said as Journaled.Done).answer(SendReceipt.serializer())?.pendingMessageId)
                }
            }
        }
    }
}
