package com.natvlabs.messagelink.ui.conversation

import com.natvlabs.messagelink.model.Body
import com.natvlabs.messagelink.model.Message
import com.natvlabs.messagelink.model.Service
import org.junit.Assert.assertEquals
import org.junit.Test
import java.time.LocalDateTime

class NewArrivalsTest {
    private val at = LocalDateTime.of(2026, 11, 29, 9, 0)
    private fun message(id: String, minute: Long, outgoing: Boolean = false, deleted: Boolean = false) =
        Message(id, outgoing, null, Service.GoogleMessages, null, Body.Text("Sample"), at.plusMinutes(minute).atZone(java.time.ZoneId.systemDefault()).toInstant(), deleted = deleted)

    private val thread = listOf(message("a", 0), message("b", 1))

    @Test
    fun countsWhatArrivesWhileReadingUpTheThread() {
        val arrivals = NewArrivals()
        assertEquals(0, arrivals.update(thread, live = true, away = true))
        assertEquals(2, arrivals.update(thread + message("c", 2) + message("d", 3), live = true, away = true))
    }

    @Test
    fun anOlderPageTheOwnAndTheKeptCopyBringNone() {
        val arrivals = NewArrivals()
        arrivals.update(thread, live = false, away = true)
        assertEquals("the server's page after the kept copy", 0, arrivals.update(thread + message("c", 2), live = false, away = true))
        assertEquals("an older page", 0, arrivals.update(listOf(message("z", -5)) + thread + message("c", 2), live = true, away = true))
        assertEquals("the person's own", 0, arrivals.update(thread + message("c", 2) + message("mine", 4, outgoing = true), live = true, away = true))
    }

    @Test
    fun theBottomOrADeleteClearsThem() {
        val arrivals = NewArrivals()
        arrivals.update(thread, live = true, away = true)
        assertEquals(1, arrivals.update(thread + message("c", 2), live = true, away = true))
        assertEquals(0, arrivals.update(thread + message("c", 2, deleted = true), live = true, away = true))
        assertEquals(1, arrivals.update(thread + message("c", 2, deleted = true) + message("d", 3), live = true, away = true))
        assertEquals(0, arrivals.update(thread + message("d", 3), live = true, away = false))
        assertEquals(1, arrivals.update(thread + message("d", 3) + message("e", 4), live = true, away = true))
        arrivals.seen()
        assertEquals(0, arrivals.count)
    }
}
