package com.natvlabs.messagelink.live

import com.natvlabs.messagelink.protocol.HistoryFeedResult
import com.natvlabs.messagelink.protocol.HistorySyncResult

/** The inbox cache's side of a push's read (InboxCache on the phone, a memory one in the JVM checks): each takes what it is given by its own rule. */
interface KeptFeed {
    fun keepFed(result: HistoryFeedResult, done: Pair<String, Set<String>?>?)
    fun keepAdvanced(expected: Remembered?, change: (Remembered) -> Remembered): Boolean
    fun aheadSince(chatId: String): String?
    fun keepAhead(chatId: String, since: String?, result: HistorySyncResult): Boolean
}

/**
 * Where one push's read goes (PushCatchUp): the screens' inbox when the process holds one as the read begins, the copy kept on the phone otherwise. Chosen
 * once, and kept to the end of the read: chosen again for each answer, a read begun from the screens' place in the feed could put its later answers into
 * the inbox cache, and move the kept feed past answers the closing inbox dropped. Each copy takes an answer by its own rule (the inbox skips rows
 * touched since the read began and takes start-overs; the inbox cache refuses start-overs and paged answers, which would mean writing it whole).
 *
 * Every write first checks, under [Pushed.gate], that the read's copy is still the current one for the same server; once it is not, the rest of the read
 * is let go, and the next push or the screens' own connection reads it again. Screens attaching count (Pushed.attaches), so opening and closing the app
 * during one read, whose inbox wrote its own list over the kept files, also ends it. Detaching takes no gate (the main thread never waits on a push's disk
 * write): a closed inbox's work is cancelled with it, and nothing of the read falls through to the inbox cache.
 */
class PushTarget private constructor(
    private val live: LiveInbox?, private val kept: KeptFeed, private val attach: Long, private val sameServer: () -> Boolean, private val version: Long,
) {
    /** The diary's word for the copy. */
    val into get() = if (live != null) "live" else "kept"
    val toLive get() = live != null

    // Sticky: a read whose copy stopped being current never writes again, even should it seem current once more.
    @Volatile private var lost = false

    // Only under Pushed.gate.
    private fun current(): Boolean {
        if (!lost && !(Pushed.attaches == attach && Pushed.live === live && sameServer())) lost = true
        return !lost
    }

    /** Where the feed is read on from: the screens' list when they hold it, the kept list's ([keptRevision]) otherwise. */
    suspend fun feedSince(keptRevision: String?): String? = if (live != null) live.feedRevision() else keptRevision

    /** One feed answer, read from [from], into the read's copy; false when the copy is no longer current and nothing was taken. */
    suspend fun take(result: HistoryFeedResult, from: String?, done: Pair<String, Set<String>?>?): Boolean {
        val taking = synchronized(Pushed.gate) {
            if (!current()) return false
            if (live != null) live.fedByPush(result, version, from, done) else { kept.keepFed(result, done); null }
        }
        taking?.join()
        return true
    }

    /**
     * The inbox cache's place in the feed moved on, when the read went into the inbox cache and it is still current: the screens' copy is the newer, and their
     * replay moves it. The diary's word: "advanced", "owner" (not the inbox cache's read, or no longer current) or "moved" (the head is not where it began).
     */
    fun advance(expected: Remembered?, change: (Remembered) -> Remembered): String = synchronized(Pushed.gate) {
        if (live != null || !current()) "owner" else if (kept.keepAdvanced(expected, change)) "advanced" else "moved"
    }

    /** What reading [chatId] ahead of its opening starts from in the read's copy; null for its newest. */
    suspend fun aheadSince(chatId: String): String? = if (live != null) live.aheadSince(chatId) else kept.aheadSince(chatId)

    /** [chatId] read from [since] into the read's copy (ThreadCopy.readAhead, ThreadCopy.syncedKept); null when the copy is no longer current. */
    suspend fun readAhead(chatId: String, since: String?, result: HistorySyncResult): Boolean? {
        val inbox = synchronized(Pushed.gate) {
            if (!current()) return null
            live ?: return kept.keepAhead(chatId, since, result)
        }
        // The inbox's own context, which a gate cannot be held across. Closed meanwhile, its copies still take the read only from the start they gave it
        // (ThreadCopy.readAhead).
        return inbox.readAhead(chatId, since, result)
    }

    companion object {
        /** The copy a push's read goes into, chosen as it begins. [sameServer]: still joined to the server the read began on. */
        suspend fun choose(kept: KeptFeed, sameServer: () -> Boolean): PushTarget {
            val (live, attach) = synchronized(Pushed.gate) { Pushed.live to Pushed.attaches }
            return PushTarget(live, kept, attach, sameServer, live?.pushReadVersion() ?: 0L)
        }
    }
}
