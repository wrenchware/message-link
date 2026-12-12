package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.model.RouteWait
import com.natvlabs.messagelink.protocol.ChatMessage
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import java.time.Instant

/** When a merge's route waits on its look-back before it is one to send by (as the PC waits). Run by android/Test-Protocol.ps1. */
class RouteLooksTest {
    private fun minute(m: Int) = Instant.parse("2026-12-01T10:00:00Z").plusSeconds(m * 60L)
    private val guess = MergedRoute("google:pat", MergedRouteBasis.MostRecent)
    private val heardAt5 = ChatMessage(id = "in", chatId = "messenger:pat", senderId = "pat", timestamp = minute(5))
    private val answered = MergedRoute("messenger:pat", MergedRouteBasis.Answered, heard = heardAt5)

    private fun RouteLooks.waits(route: MergedRoute?, wholeFrom: Instant? = null, canLook: Boolean = true) = wait("merged:pat", route, wholeFrom, canLook)

    @Test fun aGuessWaitsUntilTheVisitsLookBackEnds() {
        val looks = RouteLooks()
        assertEquals("opened, nothing looked yet: waiting from the first frame", RouteWait.Looking, looks.waits(guess))
        val visit = looks.began("merged:pat")
        assertEquals(RouteWait.Looking, looks.waits(guess))
        looks.ended("merged:pat", visit, RouteLooks.Outcome.Unsettled)
        assertEquals("ended unsettled: the person picks", RouteWait.Unchecked, looks.waits(guess))
        val again = looks.began("merged:pat")
        assertEquals("a retry looks again", RouteWait.Looking, looks.waits(guess))
        looks.ended("merged:pat", visit, RouteLooks.Outcome.Settled)
        assertEquals("an earlier visit ending late changes nothing", RouteWait.Looking, looks.waits(guess))
        looks.ended("merged:pat", again, RouteLooks.Outcome.Settled)
        assertNull("settled: the route stands even from the previews (every member read to its start)", looks.waits(guess))
        looks.left("merged:pat")
        assertEquals("left: the next visit waits from its first frame", RouteWait.Looking, looks.waits(guess))
        assertEquals("the server not reachable, it can't look yet: the person picks", RouteWait.Unchecked, looks.waits(guess, canLook = false))
    }

    /** A look the person cut short by leaving (the app went behind) asks them to choose while away and looks again when they are back; no other does. */
    @Test fun aLookCutShortByLeavingLooksAgainOnReturn() {
        val looks = RouteLooks()
        assertNull("nothing to resume before a look", looks.resume("merged:pat"))
        val visit = looks.began("merged:pat")
        looks.ended("merged:pat", visit, RouteLooks.Outcome.Interrupted)
        assertEquals(RouteWait.Unchecked, looks.waits(guess))
        val again = looks.resume("merged:pat")!!
        assertEquals("back in front: looking again", RouteWait.Looking, looks.waits(guess))
        assertNull("one resume per cut-short look", looks.resume("merged:pat"))
        looks.ended("merged:pat", again, RouteLooks.Outcome.Unsettled)
        assertNull("one that could not tell is not looked at again by itself", looks.resume("merged:pat"))
        assertEquals(RouteWait.Unchecked, looks.waits(guess))
    }

    @Test fun onlyAGuessOlderPagesCanChangeWaits() {
        val looks = RouteLooks()
        assertNull("where the person last wrote is loaded, every member read past it", looks.waits(answered, wholeFrom = minute(4)))
        assertEquals("found below where every member is read: another member's unread stretch may hold a newer one", RouteWait.Looking,
            looks.waits(answered, wholeFrom = minute(10)))
        assertNull("a pin waiting on its service moves at once, not after a read", looks.waits(guess.copy(waitingPin = "voice:pat")))
        assertNull("a choice keeps sending while older pages are read, as on the PC",
            looks.waits(MergedRoute("google:pat", MergedRouteBasis.Chosen, choice = RouteChoice("google:pat", minute(1))), wholeFrom = minute(10)))
        assertNull("no member takes a text", looks.waits(null))
    }
}
