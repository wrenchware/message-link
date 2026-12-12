package com.natvlabs.messagelink.tailnet

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.advanceTimeBy
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

@OptIn(ExperimentalCoroutinesApi::class)
class TailnetHoldsTest {
    /** The node as the holds see it: up until a stop nothing keeps it for, and on the tailnet once [signedIn]. */
    private class FakeNode : TailnetHolds.Node {
        var up = true
        var signedIn = false
        override suspend fun stopUnless(keep: () -> Boolean) { if (!keep()) up = false }
        override suspend fun running() = up && signedIn
    }

    private class World(scope: TestScope) {
        val node = FakeNode()
        var front = false
        var returned = 0
        val holds = TailnetHolds(node, { front }, scope.backgroundScope)
    }

    @Test
    fun workAloneStopsTheNodeWhenItEnds() = runTest {
        val world = World(this)
        world.holds.holding { assertTrue(world.node.up) }
        assertFalse(world.node.up)
    }

    @Test
    fun workEndingKeepsTheNodeForTheScreensOrTheFront() = runTest {
        val world = World(this)
        world.holds.screensReturned()
        world.holds.holding { }
        assertTrue("the screens' grace still holds it", world.node.up)
        world.front = true
        world.holds.screensLeft()
        assertTrue("a screen in front holds it", world.node.up)
        world.front = false
        world.holds.holding { }
        assertFalse(world.node.up)
    }

    @Test
    fun theGraceEndingKeepsTheNodeForWorkStillRunning() = runTest {
        val world = World(this)
        world.holds.screensReturned()
        val going = CompletableDeferred<Unit>()
        val job = launch { world.holds.holding { going.await() } }
        runCurrent()
        world.holds.screensLeft()
        assertTrue(world.node.up)
        going.complete(Unit)
        job.join()
        assertFalse(world.node.up)
    }

    @Test
    fun theScreensGoneLetGo() = runTest {
        val world = World(this)
        world.holds.screensReturned()
        world.holds.screensGone()
        runCurrent()
        assertFalse(world.node.up)
    }

    @Test
    fun aSignInKeepsTheNodePastTheGraceAndBringsTheAppBack() = runTest {
        val world = World(this)
        world.holds.screensReturned()
        world.holds.followSignIn { world.returned++ }
        world.holds.screensLeft()
        advanceTimeBy(60_000)
        assertTrue("the key being signed in lives only in the running node", world.node.up)
        world.node.signedIn = true
        advanceTimeBy(TailnetHolds.POLL_MS + 1)
        assertEquals(1, world.returned)
        assertTrue("a moment to come back over the browser", world.node.up)
        advanceTimeBy(TailnetHolds.SIGN_IN_RETURN_MS)
        assertFalse("not back: the grace that ended under the sign-in is done", world.node.up)
    }

    @Test
    fun comingBackAfterASignInKeepsTheNewGraceWhole() = runTest {
        val world = World(this)
        world.holds.followSignIn { world.returned++ }
        world.holds.screensLeft()
        world.node.signedIn = true
        advanceTimeBy(TailnetHolds.POLL_MS + 1)
        world.holds.screensReturned()
        advanceTimeBy(TailnetHolds.SIGN_IN_RETURN_MS + 1)
        assertTrue("the sign-in's end does not end the screens' new grace", world.node.up)
        world.holds.screensLeft()
        assertFalse(world.node.up)
    }

    @Test
    fun aLaterSignInIsNotLetGoByTheEarliersEnd() = runTest {
        val world = World(this)
        world.holds.followSignIn { }
        advanceTimeBy(TailnetHolds.SIGN_IN_WAIT_MS - 1_000)
        world.holds.followSignIn { }
        world.holds.screensLeft()
        advanceTimeBy(2_000)
        assertTrue("the earlier follow's time ran out, the later one's did not", world.node.up)
        advanceTimeBy(TailnetHolds.SIGN_IN_WAIT_MS)
        assertFalse("a sign-in never finished lets go when its time runs out", world.node.up)
    }

    @Test
    fun anEndedSignInHoldsNothing() = runTest {
        val world = World(this)
        world.holds.followSignIn { world.returned++ }
        world.holds.endSignIn()
        world.node.signedIn = true
        advanceTimeBy(TailnetHolds.POLL_MS * 4)
        assertEquals(0, world.returned)
        world.holds.holding { }
        assertFalse(world.node.up)
    }
}
