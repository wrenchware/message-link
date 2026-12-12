package com.natvlabs.messagelink.live

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** When an automatic read may fire (ReadGate): open and in front, on the visit that decided it, not held by another app's link, its copy caught up. */
class ReadGateTest {
    private val merge = "merged:becca"
    private val gate = ReadGate { id -> if (id == merge) listOf("google:becca", "instagram:becca") else listOf(id) }

    @Test
    fun aConversationOpenInFrontIsReadAndShownReadEarly() {
        gate.open("dad")
        assertTrue(gate.inFront("dad"))
        assertTrue(gate.readsEarly("dad"))
        assertTrue(gate.onScreen("dad"))
        assertTrue(gate.stillLooking("dad")())
        assertEquals("dad", gate.inFrontWhile { true })
        assertNull("one the read no longer wants", gate.inFrontWhile { false })
        assertFalse("another conversation", gate.inFront("tommy"))
        assertFalse(gate.onScreen("tommy"))
        assertFalse(gate.stillLooking("tommy")())
    }

    @Test
    fun nothingIsReadBeforeAnythingOpens() {
        assertNull(gate.visible)
        assertTrue(gate.foreground)
        assertFalse(gate.inFront("dad"))
        assertFalse(gate.onScreen("dad"))
        assertNull(gate.inFrontWhile { true })
        assertFalse(gate.stillLooking("dad")())
    }

    @Test
    fun aMergeIsOnScreenThroughEachMember() {
        gate.open(merge)
        assertTrue(gate.onScreen("google:becca"))
        assertTrue(gate.onScreen("instagram:becca"))
        assertFalse("the merge's own id names no member", gate.onScreen(merge))
        assertTrue(gate.inFront(merge))
        assertFalse(gate.inFront("google:becca"))
    }

    @Test
    fun withTheAppBehindNothingIsReadUntilItComesBack() {
        gate.open("dad")
        val looking = gate.stillLooking("dad")
        gate.setForeground(false)
        assertFalse(gate.inFront("dad"))
        assertFalse(gate.readsEarly("dad"))
        assertFalse(gate.onScreen("dad"))
        assertNull(gate.inFrontWhile { true })
        assertFalse(looking())
        assertEquals("still open behind", "dad", gate.visible)
        gate.setForeground(true)
        assertTrue("the same visit, back in front", looking())
        assertTrue(gate.inFront("dad"))
    }

    @Test
    fun openedBehindItIsNotShownReadEarly() {
        gate.setForeground(false)
        gate.open("dad")
        assertFalse(gate.readsEarly("dad"))
        assertFalse(gate.stillLooking("dad")())
    }

    @Test
    fun aConversationLeftIsNotRead() {
        gate.open("dad")
        val looking = gate.stillLooking("dad")
        assertFalse("another conversation left", gate.close("tommy"))
        assertTrue(looking())
        assertTrue(gate.close("dad"))
        assertNull(gate.visible)
        assertFalse(looking())
        assertFalse(gate.inFront("dad"))
        assertFalse(gate.onScreen("dad"))
        assertFalse("left twice", gate.close("dad"))
    }

    @Test
    fun aReadDecidedOnOneVisitIsNotMadeOnTheNext() {
        gate.open("dad")
        val first = gate.stillLooking("dad")
        gate.close("dad")
        gate.open("dad")
        assertFalse("decided on the first visit", first())
        assertTrue(gate.stillLooking("dad")())
        // Opened again without leaving (another app's link to the one on screen): a visit of its own too.
        val second = gate.stillLooking("dad")
        gate.open("dad")
        assertFalse(second())
        // Another conversation between: the first one's check never comes back.
        val third = gate.stillLooking("dad")
        gate.open("tommy")
        gate.open("dad")
        assertFalse(third())
    }

    @Test
    fun aConversationAnotherAppOpenedIsReadOnlyOnceTouched() {
        gate.hold("dad")
        gate.open("dad")
        assertTrue(gate.holds("dad"))
        assertTrue(gate.heldBack("dad", explicit = false))
        assertFalse("asked for by name", gate.heldBack("dad", explicit = true))
        assertFalse(gate.readsEarly("dad"))
        assertTrue("in front, as the screen shows it", gate.inFront("dad"))
        gate.setForeground(false)
        gate.setForeground(true)
        assertTrue("back in front", gate.heldBack("dad", explicit = false))
        assertFalse("a touch elsewhere", gate.touched("tommy"))
        assertTrue(gate.heldBack("dad", explicit = false))
        assertTrue(gate.touched("dad"))
        assertFalse(gate.holds("dad"))
        assertFalse(gate.heldBack("dad", explicit = false))
        assertTrue(gate.readsEarly("dad"))
        assertFalse("touched again", gate.touched("dad"))
    }

    @Test
    fun aHoldLastsForTheVisitItOpened() {
        gate.hold("dad")
        gate.open("dad")
        gate.close("dad")
        assertTrue("left, until the next visit", gate.holds("dad"))
        gate.open("dad")
        assertFalse("opened again", gate.holds("dad"))
        assertFalse(gate.heldBack("dad", explicit = false))
    }

    @Test
    fun aHoldEndsWhenAnotherConversationOpens() {
        gate.hold("dad")
        gate.open("tommy")
        assertFalse(gate.holds("dad"))
        assertFalse(gate.holds("tommy"))
        gate.open("dad")
        assertFalse(gate.heldBack("dad", explicit = false))
    }

    @Test
    fun aHoldSetOnTheOneOnScreenHoldsItsNextVisit() {
        gate.open("dad")
        gate.hold("dad")
        assertTrue(gate.heldBack("dad", explicit = false))
        gate.open("dad")
        assertTrue("the visit the link opened", gate.heldBack("dad", explicit = false))
        gate.open("dad")
        assertFalse(gate.heldBack("dad", explicit = false))
    }

    @Test
    fun aHeldConversationHoldsNoOther() {
        gate.hold("dad")
        gate.open("dad")
        assertFalse(gate.heldBack("tommy", explicit = false))
        assertFalse(gate.touched("tommy"))
    }

    @Test
    fun aReadWaitsForEachMemberWhoseCopyIsBehind() {
        gate.open(merge)
        val stale = setOf("instagram:becca")
        assertEquals(1, gate.waiting(merge, explicit = false, stale::contains) { emptyList() })
        assertEquals("one with no copy yet, on screen", 2, gate.waiting(merge, explicit = false, stale::contains) { listOf("google:becca") })
        assertEquals("counted once", 1, gate.waiting(merge, explicit = false, stale::contains) { listOf("instagram:becca") })
        assertEquals("asked for by name", 0, gate.waiting(merge, explicit = true, stale::contains) { listOf("google:becca") })
        assertEquals(0, gate.waiting(merge, explicit = false, { false }) { emptyList() })
    }

    @Test
    fun oneWithNoCopyYetWaitsOnlyWhileOnScreen() {
        gate.open("dad")
        var asked = false
        assertEquals("not the one open", 0, gate.waiting("tommy", explicit = false, { false }) { asked = true; listOf("tommy") })
        assertFalse("its copy not asked after", asked)
        assertEquals(1, gate.waiting("tommy", explicit = false, { it == "tommy" }) { listOf("tommy") })
        gate.setForeground(false)
        assertEquals("open behind still waits", 1, gate.waiting("dad", explicit = false, { false }) { listOf("dad") })
    }
}
