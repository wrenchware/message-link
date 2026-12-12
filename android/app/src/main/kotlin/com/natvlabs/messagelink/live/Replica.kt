package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.Methods
import com.natvlabs.messagelink.protocol.ProtocolSession
import com.natvlabs.messagelink.protocol.SharedChange
import com.natvlabs.messagelink.protocol.SharedKeys
import com.natvlabs.messagelink.protocol.SharedPosition
import com.natvlabs.messagelink.protocol.SharedRow
import com.natvlabs.messagelink.protocol.StateGetParams
import com.natvlabs.messagelink.protocol.StateGetResult
import com.natvlabs.messagelink.protocol.StateSyncParams
import com.natvlabs.messagelink.protocol.StateSyncResult
import com.natvlabs.messagelink.protocol.paramsOf
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.serialization.json.JsonElement

/**
 * The phone's copy of the server's shared state (ReplicatedStateStore on the PC): merges, labels, drafts, the private reading choice and the
 * rest are drawn from it. Read with `state.sync` from the position held, page by page, and kept current by the `shared` events, each applied only when it
 * is the very next commit of the same space; a gap, a resync or another space reads again. Each row's rev is kept, which a conditional write names
 * (SharedWriter), and the phone's own changes sit over the server's rows until the server has them, as the PC's pending rows do. Held in memory and kept
 * with the list between runs (InboxCache): a phone that opens with no copy reads a snapshot.
 */
class Replica(private val call: suspend (String, kotlinx.serialization.json.JsonObject?) -> JsonElement) {
    constructor(session: ProtocolSession) : this({ method, params -> session.read(method, params) })
    // The background catch-up's own connection (PushRefresh), which applies the feed's shared changes as the screens do.
    constructor(connection: com.natvlabs.messagelink.protocol.Connection) : this({ method, params -> connection.call(method, params) })

    private suspend fun <T> read(method: String, params: kotlinx.serialization.json.JsonObject?, result: kotlinx.serialization.DeserializationStrategy<T>): T =
        com.natvlabs.messagelink.protocol.WireJson.decodeFromJsonElement(result, call(method, params))

    private val gate = Mutex()
    private val rows = HashMap<String, JsonElement>()
    private val revs = HashMap<String, Long>()
    /** The phone's changes not yet confirmed, over [rows]: a null value is a row deleted here. */
    private val local = HashMap<String, JsonElement?>()
    @Volatile private var position: SharedPosition? = null

    /** Moves on with every change to the rows as [snapshot] gives them, so a view of them can be kept until they change ([versioned]). */
    @Volatile var version = 0L
        private set

    /** The rows by key as this phone sees them: the server's, with its own changes over them. */
    fun snapshot(): Map<String, JsonElement> = synchronized(rows) {
        HashMap(rows).also { all -> for ((key, value) in local) if (value == null) all.remove(key) else all[key] = value }
    }

    /** [snapshot] with the [version] it is as of. */
    fun versioned(): Pair<Long, Map<String, JsonElement>> = synchronized(rows) { version to snapshot() }

    operator fun get(key: String): JsonElement? = synchronized(rows) { if (key in local) local[key] else rows[key] }

    /** The rev the server's row is at, as far as this phone knows; 0 when it has none. */
    fun rev(key: String): Long = synchronized(rows) { revs[key] ?: 0 }

    /** The space's epoch, which a conditional write carries; null before any read. */
    val epoch: String? get() = position?.epoch

    /** The position the rows are as of; null before any read. */
    val held: SharedPosition? get() = position

    /** The server's own row, under any change of this phone's: what a change is replayed over after a conflict. */
    fun hostRow(key: String): JsonElement? = synchronized(rows) { rows[key] }

    /**
     * Starts from what the phone kept from its last run (InboxCache), before anything is read: the next [sync] reads only what changed since. A copy kept
     * before protocol 35 holds the server's refused sends under their older name ([SharedKeys.RefusedBefore]); they take the new one here, with the same
     * rev, as the server renamed its own, so the position kept still describes what is held.
     */
    fun seed(kept: Map<String, JsonElement>, at: SharedPosition?, keptRevs: Map<String, Long> = emptyMap()) {
        if (position != null) return
        synchronized(rows) { rows.clear(); rows.putAll(renamed(kept)); revs.clear(); revs.putAll(renamed(keptRevs)); version++ }
        position = at
    }

    private fun named(row: SharedRow): SharedRow = namedKey(row.key).let { if (it == row.key) row else row.copy(key = it) }

    private fun <T> renamed(kept: Map<String, T>): Map<String, T> {
        val before = SharedKeys.RefusedBefore + ":"
        if (kept.keys.none { it.startsWith(before) }) return kept
        return kept.mapKeys { (key, _) -> if (key.startsWith(before)) SharedKeys.Refused.prefix + key.substring(before.length) else key }
    }

    /** The revs of the rows held, kept with the list so a conditional write after a restart still names the right one. */
    fun revsSnapshot(): Map<String, Long> = synchronized(rows) { HashMap(revs) }

    /** A change of this phone's, shown at once; the server's answer settles it ([settle]) or replaces it ([replace]). */
    fun putLocal(key: String, value: JsonElement?) = synchronized(rows) { local[key] = value; version++ }

    /** Lets go of this phone's change to [key]: the server's row is what shows. */
    fun dropLocal(key: String) = synchronized(rows) { local.remove(key); version++ }

    /**
     * The server wrote this phone's change at [rev]. A newer row already held (another device wrote after it, and that came first) stands: it was made
     * over this one or wins after it, and putting this phone's older value back beside the newer rev would let the next change undo the other device's.
     */
    fun settle(key: String, rev: Long, value: JsonElement?, stillLocal: Boolean) = synchronized(rows) {
        if (rev >= (revs[key] ?: 0)) {
            if (value == null) rows.remove(key) else rows[key] = value
            revs[key] = rev
        }
        if (!stillLocal) local.remove(key)
        version++
    }

    /** The server's rows only, without this phone's unconfirmed changes: what is kept as the server's between runs (the changes are kept apart). */
    fun serverSnapshot(): Map<String, JsonElement> = synchronized(rows) { HashMap(rows) }

    /** The server's row (or no row) replaces this phone's change: refused, or lost to another device's. */
    fun replace(row: SharedRow?, key: String, dropLocal: Boolean = true) = synchronized(rows) {
        if (row == null || row.deleted) rows.remove(key) else row.value?.let { rows[key] = it }
        if (row != null) revs[key] = row.rev else revs.remove(key)
        if (dropLocal) local.remove(key)
        version++
    }

    /** Reads what changed since the position held (all of it with none), until the server has no more. */
    suspend fun sync() = gate.withLock {
        var since = position
        var snapshot = false
        while (true) {
            val page = read(Methods.StateSync, paramsOf(StateSyncParams(since, snapshot = snapshot)), StateSyncResult.serializer())
            if (page.reset && !snapshot) synchronized(rows) { rows.clear(); revs.clear(); version++ }
            apply(page.rows)
            since = SharedPosition(page.epoch, page.rev)
            position = since
            if (!page.more) break
            snapshot = snapshot || page.reset
        }
    }

    /** One commit from the feed. False when it could not be applied (another space, or past the next commit): the caller syncs. One already held is true. */
    suspend fun apply(change: SharedChange): Boolean = gate.withLock {
        val held = position ?: return@withLock false
        // Already held (a replay overlapping what a sync read): nothing to do, and no reason for the caller to read the whole space again.
        if (change.epoch == held.epoch && change.rev <= held.rev) return@withLock true
        if (change.epoch != held.epoch || change.rev != held.rev + 1) return@withLock false
        apply(change.rows)
        position = SharedPosition(change.epoch, change.rev)
        true
    }

    /**
     * The rows named, whole, as the server has them now (state.get). An answer has a byte budget, so a row past it comes by size only again: those are
     * asked for again, fewer at a time, until each has come whole (the PC's CompleteAsync). Throws if one never does. A refused send's key is asked under
     * both its names, since a call can go to a server of either side of protocol 35 (a reconnect between the sync and this read): the answers are taken
     * under this build's name, the newest rev of the two, and a key neither answers for has no row.
     */
    suspend fun fetch(keys: List<String>): List<SharedRow> {
        val whole = ArrayList<SharedRow>()
        var waiting = keys.map { namedKey(it) }.distinct()
        var batch = GET_KEYS
        while (waiting.isNotEmpty()) {
            val asked = waiting.flatMap { spellings(it) }
            val answered = asked.chunked(batch).flatMap { chunk -> read(Methods.StateGet, paramsOf(StateGetParams(chunk)), StateGetResult.serializer()).rows }
                .map { named(it) }.groupBy { it.key }.mapValues { (_, rows) -> rows.maxWith(compareBy<SharedRow>({ it.rev }, { !it.sizeOnly })) }
            val still = answered.values.filter { it.sizeOnly }.map { it.key }.toSet()
            whole += answered.values.filter { !it.sizeOnly }
            // A key the server did not answer for at all has no row there now.
            whole += waiting.filter { it !in answered }.map { SharedRow(key = it, rev = 0, deleted = true) }
            if (still.isEmpty()) break
            if (batch == 1 && still.size == waiting.size) throw java.io.IOException("A shared row would not come whole.")
            waiting = waiting.filter { it in still }
            batch = maxOf(1, batch / 4)
        }
        return whole
    }

    private fun namedKey(key: String): String {
        val before = SharedKeys.RefusedBefore + ":"
        return if (key.startsWith(before)) SharedKeys.Refused.prefix + key.substring(before.length) else key
    }

    private fun spellings(key: String): List<String> {
        val now = SharedKeys.Refused.prefix
        return if (key.startsWith(now)) listOf(key, SharedKeys.RefusedBefore + ":" + key.substring(now.length)) else listOf(key)
    }

    // A row that came as its size only is read whole with state.get; a deleted one goes. A rev is only ever kept with the value it belongs to: a rev
    // beside an older value (or none) would let a change made over that value be written over the server's newer row, wiping another device's merges.
    // A server below protocol 35 names its refused sends outbox: (one of 35 never does): taken under this build's name, tombstones too, so a dismissal made
    // there removes the row held here. A row that came by size is read under both names ([fetch]).
    private suspend fun apply(changed: List<SharedRow>) {
        val missing = changed.filter { it.sizeOnly }.map { it.key }
        val fetched = if (missing.isEmpty()) emptyList() else fetch(missing)
        synchronized(rows) {
            for (row in (changed.filter { !it.sizeOnly } + fetched).map { named(it) }) {
                when {
                    row.deleted -> { rows.remove(row.key); if (row.rev > 0) revs[row.key] = row.rev else revs.remove(row.key) }
                    row.value != null -> { rows[row.key] = row.value; revs[row.key] = row.rev }
                }
            }
            version++
        }
    }

    private companion object {
        const val GET_KEYS = 256
    }
}
