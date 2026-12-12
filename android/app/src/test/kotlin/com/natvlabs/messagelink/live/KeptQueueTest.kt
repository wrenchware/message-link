package com.natvlabs.messagelink.live

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.asCoroutineDispatcher
import kotlinx.coroutines.async
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import java.util.Collections
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.test.StandardTestDispatcher
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.advanceUntilIdle
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** The phone's copy of the shared writes' queue (KeptQueue): the last list on disk is always the newest taken, and Kept means on disk. */
@OptIn(ExperimentalCoroutinesApi::class)
class KeptQueueTest {
    private fun kept(key: String) = listOf(SharedWriter.Kept(key, opId = key))

    @Test
    fun anOlderListQueuedBeforeAKeepIsNeverWrittenAfterIt() = runBlocking {
        val threads = Executors.newFixedThreadPool(4)
        val io = threads.asCoroutineDispatcher()
        val scope = CoroutineScope(SupervisorJob() + io)
        try {
            val written = Collections.synchronizedList(mutableListOf<List<SharedWriter.Kept>>())
            val writing = CountDownLatch(1)
            val release = CountDownLatch(1)
            val queue = KeptQueue(scope, io) {
                if (it == kept("first")) { writing.countDown(); release.await() }
                written.add(it)
            }
            // The background writer is in the middle of a list, and an older one than the draft's waits behind it...
            queue.later(kept("first"))
            assertTrue(writing.await(5, TimeUnit.SECONDS))
            queue.later(kept("old"))
            // ...when words coming back must be on disk now.
            val keep = async(io) { queue.now(kept("draft")) }
            delay(200)
            release.countDown()
            assertTrue(withTimeout(5_000) { keep.await() })
            delay(200)
            assertEquals("the older list is not written over the draft's", kept("draft"), written.last())
        } finally {
            scope.cancel()
            threads.shutdown()
        }
    }

    /** Two keeps whose writes reach the disk out of order: the one taken first never lands over the one taken after. */
    @Test
    fun aKeepDelayedOnItsWayIsNotWrittenOverALaterOne() = runBlocking {
        val written = mutableListOf<List<SharedWriter.Kept>>()
        // Holds the first thing sent to it until let go, and runs the rest where they are sent.
        val io = object : kotlinx.coroutines.CoroutineDispatcher() {
            var held: Runnable? = null
            var first = true
            override fun dispatch(context: kotlin.coroutines.CoroutineContext, block: Runnable) {
                if (first) { first = false; held = block } else block.run()
            }
        }
        val queue = KeptQueue(CoroutineScope(io), io) { written.add(it) }
        val first = launch(kotlinx.coroutines.Dispatchers.Unconfined) { assertTrue(queue.now(kept("first"))) }
        assertTrue(queue.now(kept("second")))
        io.held!!.run()
        first.join()
        assertEquals("the later list stays on disk", kept("second"), written.last())
    }

    @Test
    fun aNewerListStillGoesAfterAKeep() = runTest {
        val written = mutableListOf<List<SharedWriter.Kept>>()
        val io = StandardTestDispatcher(testScheduler)
        val queue = KeptQueue(TestScope(io), io) { written.add(it) }
        assertTrue(queue.now(kept("draft")))
        queue.later(kept("newer"))
        advanceUntilIdle()
        assertEquals(kept("newer"), written.last())
    }

    @Test
    fun aKeepThatCouldNotWriteSaysSo() = runTest {
        val io = StandardTestDispatcher(testScheduler)
        val queue = KeptQueue(TestScope(io), io) { error("disk full") }
        assertFalse(queue.now(kept("draft")))
    }
}
