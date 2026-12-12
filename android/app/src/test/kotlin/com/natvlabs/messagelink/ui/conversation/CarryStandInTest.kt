package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.Service
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.LocalDateTime

/** The message that takes the place of the service's line keeps that line's row, so it changes in place. */
class CarryStandInTest {
    private val at = LocalDateTime.of(2026, 10, 27, 21, 0)
    private fun m(id: String, seconds: Long, outgoing: Boolean = false) =
        Message(id, outgoing, null, Service.GoogleMessages, null, Body.Text("Sample"), at.plusSeconds(seconds).atZone(java.time.ZoneId.systemDefault()).toInstant())

    @Test fun theMessageThatReplacesTheStandInTakesItsRow() {
        val standIn = arrayOfNulls<Message>(1)
        val carried = HashMap<String, String>()
        carryStandIn(listOf(m("google-direct:preview:c1", 3)), standIn, carried)
        carryStandIn(listOf(m("google-direct:m1", 0), m("google-direct:m2", 2)), standIn, carried)
        assertEquals(mapOf("google-direct:m2" to "google-direct:preview:c1"), carried)
        // Instagram's stand-in ends ":preview".
        val ig = arrayOfNulls<Message>(1)
        val igCarried = HashMap<String, String>()
        carryStandIn(listOf(m("instagram:c1:preview", 0, outgoing = true)), ig, igCarried)
        carryStandIn(listOf(m("instagram:m9", 1, outgoing = true)), ig, igCarried)
        assertEquals(mapOf("instagram:m9" to "instagram:c1:preview"), igCarried)
    }

    /** Rows built off the main thread with each message's own id take the stand-in's key where the screen carried it: its bubble, and its when-line. */
    @Test fun rowsBuiltElsewhereTakeTheCarriedKey() {
        val chat = com.natvlabs.messagelink.model.Chat("c", "Sample", emptyList(), emptyList(), messages = listOf(m("google-direct:m1", -7200), m("google-direct:m2", 2)))
        val rows = buildRows(chat)
        assertTrue(keyedFrom(rows, emptyMap()) === rows)
        val keyed = keyedFrom(rows, mapOf("google-direct:m2" to "google-direct:preview:c1"))
        assertEquals(listOf("when-google-direct:m1", "google-direct:m1", "when-google-direct:preview:c1", "google-direct:preview:c1"), keyed.map { it.key })
    }

    @Test fun anotherMessageIsItsOwn() {
        // The other side, or a message well apart from the line's time: not the message the line stood for.
        for (replacement in listOf(m("google-direct:m2", 2, outgoing = true), m("google-direct:m3", 600))) {
            val standIn = arrayOfNulls<Message>(1)
            val carried = HashMap<String, String>()
            carryStandIn(listOf(m("google-direct:preview:c1", 3)), standIn, carried)
            carryStandIn(listOf(replacement), standIn, carried)
            assertTrue(carried.isEmpty())
        }
        // A stand-in still there after the copy (the stretch between them not read yet) gives nothing away.
        val standIn = arrayOfNulls<Message>(1)
        val carried = HashMap<String, String>()
        carryStandIn(listOf(m("google-direct:preview:c1", 3)), standIn, carried)
        carryStandIn(listOf(m("google-direct:m1", -900), m("google-direct:preview:c1", 3)), standIn, carried)
        assertTrue(carried.isEmpty())
    }
}
