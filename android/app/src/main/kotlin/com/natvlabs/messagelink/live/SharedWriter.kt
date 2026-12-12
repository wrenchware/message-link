package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.ErrorCodes
import com.natvlabs.messagelink.protocol.Methods
import com.natvlabs.messagelink.protocol.ProtocolSession
import com.natvlabs.messagelink.protocol.ServerRefused
import com.natvlabs.messagelink.protocol.SharedRow
import com.natvlabs.messagelink.protocol.SharedWrite
import com.natvlabs.messagelink.protocol.StatePutParams
import com.natvlabs.messagelink.protocol.StatePutResult
import com.natvlabs.messagelink.protocol.paramsOf
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonElement

/**
 * Writes this phone's shared rows (`state.put`), as the PC's ReplicatedStateStore does: a change shows at once (Replica.putLocal) and goes to the server
 * behind it, one row per put, in order. Each put has an id the server answers at most once, so one whose answer was lost, or that could not be sent, is
 * sent again unchanged under the same id. Changes to a row not yet sent fold into one; one already sent is never changed. Last-writer-wins rows
 * (preferences, drafts, reminders) cannot conflict. The rows two devices edit as a whole (merges, labels, read-here marks) are written only while the
 * server's row is the one the change was made over; when another device's came first, the change is made again over it, up to [REPLAYS] times in a row,
 * then it waits ([parked]) a while, longer each time, or until the row moves. A change that no longer applies is let go with [CHANGED_ELSEWHERE], and its
 * [Change.dropped] is told (a merge that could not be made hands its labels back). Only a per-row refusal drops a write; anything else waits for later.
 * On a row written both ways (private reading), the person's last word decides how it goes: a plain write after a change goes whatever the server
 * holds, even when the change before it is refused, and a change after a plain write still goes only over the row it was made from.
 *
 * Confined: every call is made on the inbox's one thread.
 */
class SharedWriter(
    private val session: ProtocolSession,
    private val replica: Replica,
    private val scope: CoroutineScope,
    private val log: (String) -> Unit,
    private val notice: (String) -> Unit,
    private val saved: (List<Kept>) -> Unit,
) {
    /**
     * A write waiting, as kept on the phone across a restart. [cas]: written only over the row it was made from (its [ifRev], or, behind another write
     * to the same row, the rev that one lands at). Its replays are not kept, so one lost after a restart takes the server's row.
     */
    @Serializable
    data class Kept(
        val key: String, val value: JsonElement? = null, val ifRev: Long? = null, val epoch: String? = null, val opId: String,
        val sent: Boolean = false, val cas: Boolean = false,
        /** Written only while the server has no row (ifRev 0); another device's row there counts as done. */
        val create: Boolean = false,
    )

    /** One change to a row edited as a whole: made again over another device's row; [dropped] is told if it no longer applies. */
    class Change(val make: (JsonElement?) -> JsonElement?, val dropped: () -> Unit = {})

    private class Pending(
        val key: String,
        var value: JsonElement?,
        /** The last word folded in decides: a [set] makes it plain, a [change] over a plain one makes it conditional. */
        var cas: Boolean,
        /** For [cas]: the rev it was made over, 0 for no row; null while behind a write to the same row still on its way. */
        var ifRev: Long?,
        var epoch: String?,
        var opId: String,
        val changes: MutableList<Change>,
        var sent: Boolean = false,
        var losses: Int = 0,
        /** Create only: sent with ifRev 0 and no epoch, and a row already there is taken as done. */
        var create: Boolean = false,
    )

    // Per key, in order: the first may be on its way; anything behind it is one write waiting.
    private val queue = LinkedHashMap<String, ArrayDeque<Pending>>()
    private var flushing = false
    /** Rows whose change lost [REPLAYS] times in a row, waiting until a timer or the row moving; the wait doubles each time, to [PARK_MAX_MS]. */
    private val parked = HashSet<String>()
    private val parkWait = HashMap<String, Long>()

    /**
     * Last writer wins: [value] (null deletes the row) becomes the row, whatever the server holds and whatever this phone wrote to it before. A write
     * not sent yet becomes this one; one on its way that the server refuses never takes this one with it ([lost]).
     */
    fun set(key: String, value: JsonElement?) {
        refusals.remove(key)
        replica.putLocal(key, value)
        val waiting = queue[key]?.lastOrNull()?.takeIf { !it.sent }
        if (waiting != null) {
            waiting.value = value
            // A create or a change not sent yet becomes this plain write: the person's latest word on the row stands, whatever the server holds. A change
            // folded in is written over whole, so it no longer waits on the row it was made from and is not made again (nor dropped: the person's own
            // later word replaced it, not another device's). Private reading's "private" after its "not private" is the one key written both ways.
            waiting.cas = false; waiting.create = false; waiting.ifRev = null; waiting.epoch = null; waiting.changes.clear(); waiting.losses = 0
            waiting.opId = refolded()
            // One parked after its losses goes now: a plain write cannot lose.
            if (parked.remove(key)) parkWait.remove(key)
        } else queue.getOrPut(key) { ArrayDeque() }.addLast(Pending(key, value, false, null, null, ProtocolSession.newOperationId(), mutableListOf()))
        changed()
    }

    /**
     * Create only, as the PC's SavedMessages.SaveAsync writes a saved message (ifRev 0, no epoch): [value] becomes the row only while the server has none.
     * A row this phone already holds, or another device's that the server answers with, counts as done and is what shows; nothing is said of it.
     */
    fun create(key: String, value: JsonElement) {
        if (replica[key] != null) return
        replica.putLocal(key, value)
        val list = queue.getOrPut(key) { ArrayDeque() }
        // A write not sent yet (an unsave a moment ago) gives way: the server's row is still as it was before either.
        if (list.lastOrNull()?.sent == false) list.removeLast()
        list.addLast(Pending(key, value, false, 0, null, ProtocolSession.newOperationId(), mutableListOf(), create = true))
        changed()
    }

    /**
     * A change to a row two devices edit as a whole: [make] makes the new row from the row as this phone sees it, and is made again over another device's
     * if that came first. It may throw to say it no longer applies (a label gone, a conversation already merged); [dropped] is told when it stops applying
     * after it was made here.
     */
    fun change(key: String, dropped: () -> Unit = {}, make: (JsonElement?) -> JsonElement?) {
        val next = make(replica[key])
        replica.putLocal(key, next)
        val change = Change(make, dropped)
        val waiting = queue[key]?.lastOrNull()?.takeIf { !it.sent }
        if (waiting != null) {
            waiting.value = next
            if (!waiting.cas && !waiting.create) {
                // A plain write not sent yet ("private" a moment ago) now goes only over the row this change was made from, as the change alone would: what
                // this phone holds from the server, or, behind its own write on its way, the rev that one lands at. Its value is in [next].
                waiting.cas = true
                waiting.ifRev = if (queue[key]!!.size == 1) replica.rev(key) else null
                waiting.epoch = replica.epoch
            }
            waiting.opId = refolded()
            waiting.changes += change
        } else {
            // Over the row this phone holds from the server; behind this phone's own change still on its way, over the rev that one lands at.
            val base = if (queue[key].isNullOrEmpty()) replica.rev(key) else null
            queue.getOrPut(key) { ArrayDeque() }.addLast(Pending(key, next, true, base, replica.epoch, ProtocolSession.newOperationId(), mutableListOf(change)))
        }
        changed()
    }

    /**
     * The id a write not sent yet goes under once another is folded into it. Not sent in this run, but one restored as unsent may have reached the server
     * before the run that sent it ended (the kept list is written behind the send): the server answers a known id with another shape as an invalid
     * request, and that would drop the newer word. Under a new id, a plain write already made is only made again, and a change finds its row moved.
     */
    private fun refolded() = ProtocolSession.newOperationId()

    /** Whether a change of this phone's to [key] is still on its way. */
    fun pending(key: String) = !queue[key].isNullOrEmpty()

    private val refusals = HashSet<String>()
    /** Whether the server refused this phone's last write of [key], so its row does not hold what was written. */
    fun refused(key: String) = key in refusals

    /**
     * Puts back, in order, what a previous run left unsent (InboxCache). A row already written in this run (before the list was read back) holds the
     * person's newer word, made over what the screen showed then: the older writes to it are let go rather than sent after it, where a "not private"
     * from the last run would land over a "private" made since.
     */
    fun restore(kept: List<Kept>) {
        val since = queue.keys.toSet()
        for (k in kept) {
            if (k.key in since) continue
            replica.putLocal(k.key, k.value)
            queue.getOrPut(k.key) { ArrayDeque() }.addLast(Pending(k.key, k.value, k.cas, k.ifRev, k.epoch, k.opId, mutableListOf(), k.sent, create = k.create))
        }
    }

    /** What waits, as kept on the phone. */
    fun keep(): List<Kept> = queue.values.flatten().map { Kept(it.key, it.value, it.ifRev, it.epoch, it.opId, it.sent, it.cas, it.create) }

    /** A connection subscribed: try what waits, parked changes too. */
    suspend fun resume() {
        unpark(parked.toList())
        flush()
    }

    /** The server's rows [keys] changed (a `shared` event): a change parked behind another device's is tried again over the new row. */
    suspend fun moved(keys: Collection<String>) {
        val woke = keys.filter { it in parked }
        if (woke.isEmpty()) return
        unpark(woke)
        flush()
    }

    // Tried once more, as the PC does: a further loss parks it again, for longer.
    private fun unpark(keys: Collection<String>) {
        for (key in keys) {
            parked.remove(key)
            queue[key]?.firstOrNull()?.let { it.losses = REPLAYS - 1 }
        }
    }

    private fun changed() {
        saved(keep())
    }

    /** Sends what waits, one row at a time, until the queue is empty or the server cannot take it now; a later call carries on. */
    suspend fun flush() {
        if (flushing) return
        flushing = true
        try {
            while (true) {
                val next = queue.entries.firstOrNull { (key, list) -> key !in parked && list.isNotEmpty() }?.value?.first() ?: break
                if (next.cas && next.ifRev == null) { next.ifRev = replica.rev(next.key); next.epoch = replica.epoch }
                next.sent = true
                saved(keep())
                val write = SharedWrite(next.key, next.value, next.ifRev)
                val answer = try {
                    session.read(Methods.StatePut, paramsOf(StatePutParams(next.opId, listOf(write), next.epoch.takeIf { next.cas })), StatePutResult.serializer())
                } catch (e: ServerRefused) {
                    if (e.error.code == ErrorCodes.InvalidRequest) {
                        // Not a put the server will ever take (its shape, or this id was used for another): the server's row stands.
                        log("shared put refused code=${e.error.code}")
                        readBack(next.key)
                        continue
                    }
                    // Unavailable, busy or failing for now: sent again, unchanged and under the same id, on a later connection.
                    log("shared put waiting code=${e.error.code}")
                    return
                } catch (e: java.io.IOException) {
                    // Not reached, or the answer was lost: sent again, unchanged and under the same id, on the next connection.
                    log("shared put waiting reason=${e.javaClass.simpleName}")
                    return
                }
                val result = answer.results.firstOrNull { it.key == next.key }
                when (result?.status) {
                    "written" -> written(next, result.rev)
                    "conflict" -> lost(next, result.current)
                    "refused" -> {
                        log("shared put refused key_kind=${kindOf(next.key)}")
                        refusals += next.key
                        readBack(next.key)
                    }
                    // An answer that says nothing of this row: asked again later.
                    else -> {
                        log("shared put unanswered")
                        return
                    }
                }
            }
        } finally {
            flushing = false
        }
    }

    private fun written(done: Pending, rev: Long) {
        val list = queue[done.key] ?: return
        list.removeFirstOrNull()
        parkWait.remove(done.key)
        val behind = list.firstOrNull()
        // A change waiting behind it is made over this one, now at [rev].
        if (behind != null && behind.cas) { behind.ifRev = rev; behind.epoch = replica.epoch }
        replica.settle(done.key, rev, done.value, stillLocal = behind != null)
        if (list.isEmpty()) queue.remove(done.key)
        saved(keep())
    }

    // Another device's row came first. A change made over a row is made again over the server's; anything else takes the server's row.
    private suspend fun lost(failed: Pending, current: SharedRow?) {
        val host = try {
            when {
                current == null -> null
                current.sizeOnly -> replica.fetch(listOf(current.key)).firstOrNull()
                else -> current
            }
        } catch (e: java.io.IOException) {
            // The server's row could not be read whole now: tried again, from the start, on a later connection.
            log("shared put lost unread")
            failed.sent = true
            return
        }
        replica.replace(host, failed.key, dropLocal = false)
        val list = queue[failed.key] ?: return
        if (failed.create) {
            // Another device made the row first (it saved the message too): its row stands and this create is done. A write behind it still goes.
            list.removeFirstOrNull()
            if (list.isEmpty()) { queue.remove(failed.key); replica.dropLocal(failed.key) }
            log("shared put taken key_kind=${kindOf(failed.key)}")
            saved(keep())
            return
        }
        if (list.getOrNull(1)?.let { !it.cas && !it.create } == true) {
            // A plain write waits behind it: the person's later word, which goes whatever the server holds (private reading's "private" after a refused
            // "not private"). What this one would have made is written over by it, so it is neither made again nor dropped, and nothing is said.
            list.removeFirst()
            log("shared put lost key_kind=${kindOf(failed.key)} replays=0 behind=set")
            saved(keep())
            return
        }
        val changes = list.flatMap { it.changes }
        if (changes.isEmpty()) {
            // Kept from a previous run, with nothing to make again: the server's row stands.
            log("shared put lost key_kind=${kindOf(failed.key)} replays=0")
            dropAll(failed.key)
            notice(CHANGED_ELSEWHERE)
            return
        }
        var row = host?.takeIf { !it.deleted }?.value
        val kept = ArrayList<Change>()
        for (change in changes) {
            try {
                row = change.make(row)
                kept += change
            } catch (e: Exception) {
                change.dropped()
            }
        }
        if (kept.size < changes.size) notice(CHANGED_ELSEWHERE)
        val losses = failed.losses + 1
        list.clear()
        replica.putLocal(failed.key, row)
        if (kept.isEmpty()) {
            // Nothing of this phone's applies any more: the server's row is what shows.
            queue.remove(failed.key)
            replica.dropLocal(failed.key)
        } else list.addLast(Pending(failed.key, row, true, host?.rev ?: 0, replica.epoch, ProtocolSession.newOperationId(), kept, losses = losses))
        log("shared put lost key_kind=${kindOf(failed.key)} replays=$losses")
        if (kept.isNotEmpty() && losses >= REPLAYS) park(failed.key)
        saved(keep())
    }

    // Waits a while, longer each time (the PC's 5 s doubling to 2 minutes), then is tried once more; the row moving or a new connection wakes it sooner.
    private fun park(key: String) {
        parked += key
        val wait = parkWait[key]?.let { minOf(it * 2, PARK_MAX_MS) } ?: PARK_FIRST_MS
        parkWait[key] = wait
        notice(BUSY_ELSEWHERE)
        scope.launch {
            delay(wait)
            if (key in parked) { unpark(listOf(key)); flush() }
        }
    }

    // Refused for this row: the server's row (or none) is what stands, and nothing of this phone's for it is sent. When the server's row cannot be read
    // now, the replica keeps what it had rather than taking it for gone.
    private suspend fun readBack(key: String) {
        val row = try { replica.fetch(listOf(key)).firstOrNull() } catch (e: Exception) { null }
        if (row != null) replica.replace(row, key)
        dropAll(key)
    }

    private fun dropAll(key: String) {
        queue.remove(key)?.flatMap { it.changes }?.forEach { it.dropped() }
        replica.dropLocal(key)
        saved(keep())
    }

    private fun kindOf(key: String) = key.substringBefore(':')

    companion object {
        /** Losses in a row before a change waits for the server's row to move again (ReplicatedStateStore.ReapplyLimit). */
        const val REPLAYS = 3
        const val PARK_FIRST_MS = 5_000L
        const val PARK_MAX_MS = 120_000L
        // The PC's words (SharedListChanges.cs).
        const val CHANGED_ELSEWHERE = "Changed on another device."
        const val BUSY_ELSEWHERE = "Another device is changing your merged conversations or labels too. Yours will be tried again shortly."
    }
}
