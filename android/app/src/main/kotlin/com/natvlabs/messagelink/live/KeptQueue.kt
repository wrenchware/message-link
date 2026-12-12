package com.natvlabs.messagelink.live

import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import java.util.concurrent.atomic.AtomicLong

/**
 * The phone's one copy of the shared writes' queue (InboxMemory.writePending), the only way it is written: lists are numbered as they are taken, and
 * one taken earlier is never written over a later one, so the last list on disk is always the newest. [later] keeps a list in the background as the
 * queue changes; [now] is for words coming back to a draft, whose record goes once this says they are on disk.
 */
internal class KeptQueue(
    private val scope: CoroutineScope,
    private val io: CoroutineDispatcher,
    private val write: (List<SharedWriter.Kept>) -> Unit,
) {
    private class Taken(val number: Long, val list: List<SharedWriter.Kept>)

    private val taken = AtomicLong()
    private val lock = Mutex()
    /** The newest list on disk, by its number; guarded by [lock]. */
    private var written = 0L
    private val waiting = Channel<Taken>(Channel.CONFLATED)
    private var writer: Job? = null

    /** Keeps [list] when the writer next runs, unless a newer one is on disk by then. */
    fun later(list: List<SharedWriter.Kept>) {
        // Numbered and handed over together, so the conflated channel can't keep an older list over a newer one.
        synchronized(this) {
            if (writer == null) writer = scope.launch(io) { for (one in waiting) put(one) }
            waiting.trySend(Taken(taken.incrementAndGet(), list))
        }
    }

    /** Keeps [list] before returning: true once it, or a newer list, is on disk. */
    suspend fun now(list: List<SharedWriter.Kept>): Boolean {
        // Numbered where it was taken, not where it is written: one held up on its way would otherwise take a later number than a list taken after it.
        val one = Taken(taken.incrementAndGet(), list)
        return withContext(io) { put(one) }
    }

    private suspend fun put(one: Taken): Boolean = lock.withLock {
        if (one.number <= written) return@withLock true
        runCatching { write(one.list) }.isSuccess.also { if (it) written = one.number }
    }
}
